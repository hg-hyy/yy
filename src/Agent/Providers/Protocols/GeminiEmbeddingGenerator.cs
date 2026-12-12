using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Agent.Providers.Protocols;

/// <summary>
/// Gemini 原生向量接口（<c>:batchEmbedContents</c>），2026-12-07。
///
/// <para><b>为什么不复用 OpenAI 兼容的 <c>OpenAiEmbeddingGenerator</c></b>：那条路把端点
/// 拼成 <c>embBase + /v1/embeddings</c>，而 Gemini 的兼容层基址是
/// <c>…/v1beta/openai</c>，拼出来是 <c>…/v1beta/openai/v1/embeddings</c> —— 404。
/// 原生接口是 <c>…/v1beta/models/{model}:batchEmbedContents</c>，一次到位。</para>
///
/// <para><b>维度</b>：本仓向量表是固定 1024 维（<c>DocumentationChunk.VectorStoreVector</c>）。
/// Gemini 的 embedding 模型默认 3072 维，但支持 <c>outputDimensionality</c> 压到 1024；
/// 个别模型不认这个字段会 400，所以带一次重试：去掉该字段再发一次，让维度探测给出
/// 明确的"需要 1024 维"报错，而不是一个 400 原文。</para>
/// </summary>
internal sealed class GeminiEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private const int TargetDimensions = 1024;

    private readonly string _baseUrl;
    private readonly string _model;
    private readonly string _apiKey;

    public GeminiEmbeddingGenerator(string endpoint, string model, string? apiKey = null)
    {
        _baseUrl = GeminiChatClient.BuildBaseUrl(endpoint);
        _model = model ?? "";
        _apiKey = apiKey ?? "";
        Metadata = new EmbeddingGeneratorMetadata("gemini-native", null, model, TargetDimensions);
    }

    public EmbeddingGeneratorMetadata Metadata { get; }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values as IList<string> ?? values.ToList();
        if (inputs.Count == 0) return new GeneratedEmbeddings<Embedding<float>>([]);

        var url = $"{_baseUrl}/models/{Uri.EscapeDataString(_model)}:batchEmbedContents";

        var result = await SendAsync(url, BuildBody(inputs, withDimensions: true), cancellationToken);
        if (result is null)
            result = await SendAsync(url, BuildBody(inputs, withDimensions: false), cancellationToken)
                     ?? throw new InvalidOperationException("Gemini embedding 调用失败：两次尝试都没有拿到向量");

        return new GeneratedEmbeddings<Embedding<float>>(result);
    }

    /// <summary>返回 null 表示"该重试"（400 且报错提到 outputDimensionality）。</summary>
    private async Task<List<Embedding<float>>?> SendAsync(string url, JObject body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = WireFormat.JsonBody(body),
        };
        request.Headers.TryAddWithoutValidation("x-goog-api-key", _apiKey);

        using var response = await WireFormat.SharedHttp.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            var retryable = (int)response.StatusCode == 400
                && text.Contains("outputDimensionality", StringComparison.OrdinalIgnoreCase);
            if (retryable) return null;

            throw WireFormat.Error("Gemini embedding", response.StatusCode, text);
        }

        var json = JObject.Parse(text);
        if (json["embeddings"] is not JArray embeddings || embeddings.Count == 0)
            throw new InvalidOperationException(
                $"Gemini embedding 响应没有 embeddings：{(text.Length > 300 ? text[..300] : text)}");

        return embeddings
            .Select(e => new Embedding<float>(e["values"]!.Select(v => (float)v).ToArray()))
            .ToList();
    }

    private JObject BuildBody(IList<string> inputs, bool withDimensions)
    {
        var requests = new JArray();
        foreach (var input in inputs)
        {
            var item = new JObject
            {
                ["model"] = $"models/{_model}",
                ["content"] = new JObject
                {
                    ["parts"] = new JArray(new JObject { ["text"] = input }),
                },
            };

            if (withDimensions) item["outputDimensionality"] = TargetDimensions;
            requests.Add(item);
        }

        return new JObject { ["requests"] = requests };
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}
