using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;

namespace Agent.Rag;

/// <summary>
/// 调 OpenAI 兼容的 <c>/v1/embeddings</c>，把结果包成 MeAI 的 <see cref="IEmbeddingGenerator{TInput,TEmbedding}"/>。
///
/// <para><b>为什么不用官方 SDK 适配器</b>（2026-11-04）：用 <c>OpenAIClient</c> /
/// <c>AsIEmbeddingGenerator()</c> 打远端 llama.cpp 时，同一个 URL、同一个 body（Content-Length 也对、
/// 无 chunked），用 curl 重放全部 200，SDK 却交替返回 404（<c>File Not Found</c>，路由级错误）。
/// 换成裸 HttpClient 后稳定 200 —— 与其猜 SDK 内部做了什么，不如自己控制这一层。</para>
///
/// <para><b>批大小</b>：远端物理批只有 512 token，中文 400 字左右就顶到上限，所以调用方
/// （<see cref="RagIndexer"/>）按块单发；这里按传入的 values 原样发一个数组。</para>
/// </summary>
public sealed class OpenAiEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    // ★ 内网服务必须直连：走系统代理会超时/间歇 404（实测 192.168.18.250 经代理时 embedding 404、rerank 30s 超时）
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(120),
    };

    private readonly string _endpoint;
    private readonly string _model;
    private readonly string _apiKey;

    /// <param name="endpoint">完整的 embeddings 地址，如 http://host:9931/v1/embeddings</param>
    public OpenAiEmbeddingGenerator(string endpoint, string model, string? apiKey = null)
    {
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _model = model;
        _apiKey = apiKey ?? "";
        Metadata = new EmbeddingGeneratorMetadata("openai-compatible-http", null, model);
    }

    public EmbeddingGeneratorMetadata Metadata { get; }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        Microsoft.Extensions.AI.EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values as IList<string> ?? values.ToList();
        if (inputs.Count == 0) return new GeneratedEmbeddings<Embedding<float>>([]);

        var payload = Newtonsoft.Json.JsonConvert.SerializeObject(new { model = _model, input = inputs });

        using var req = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(_apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        using var resp = await Http.SendAsync(req, cancellationToken);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken);

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"embedding 调用失败 {(int)resp.StatusCode}：{(body.Length > 200 ? body[..200] : body)}");

        var jo = JObject.Parse(body);
        if (jo["data"] is not JArray arr || arr.Count == 0)
            throw new InvalidOperationException($"embedding 响应没有 data：{(body.Length > 200 ? body[..200] : body)}");

        var embeddings = arr
            .OrderBy(d => (int?)d["index"] ?? 0)
            .Select(d => new Embedding<float>(d["embedding"]!.Select(t => (float)t).ToArray()))
            .ToList();

        return new GeneratedEmbeddings<Embedding<float>>(embeddings);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}
