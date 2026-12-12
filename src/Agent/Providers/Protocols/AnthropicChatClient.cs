using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Core.Enums;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Agent.Providers.Protocols;

/// <summary>
/// Anthropic Claude 原生协议（<c>POST /v1/messages</c>），2026-12-07。
///
/// <para><b>为什么不走官方"OpenAI 兼容层"</b>：那层被官方标注为仅供测试对比 ——
/// 忽略 <c>response_format</c>（本仓的权限分类器/记忆抽取都依赖它，会静默退化）、
/// 不支持 prompt cache（成本统计恒 0）、不回 thinking、<c>temperature</c> 封顶 1。
/// 原生接口这几件事都能拿到。</para>
///
/// <para><b>三个必须遵守的硬约束</b>（踩了就是 400，且报错指不到本地原因）：
/// ① <c>max_tokens</c> 必填；② 消息必须 user/assistant 交替（连续同角色要自己合并）；
/// ③ <c>tool_result</c> 只能出现在 user 消息里，且 id 必须对应上一轮 assistant 的 <c>tool_use</c>。</para>
/// </summary>
internal sealed class AnthropicChatClient : IChatClient
{
    /// <summary>Anthropic 要求显式版本头；换版本等于换行为，不要跟着 SDK 悄悄升。</summary>
    private const string ApiVersion = "2023-06-01";

    /// <summary>没配输出上限时的兜底（Anthropic 的 max_tokens 是必填项，不能省略）。</summary>
    private const int DefaultMaxTokens = 4096;

    private readonly HttpClient _http;
    private readonly string _messagesUrl;
    private readonly string _apiKey;
    private readonly string _model;

    public AnthropicChatClient(string endpoint, string apiKey, string model, HttpClient? http = null)
    {
        _messagesUrl = BuildMessagesUrl(endpoint);
        _apiKey = apiKey ?? "";
        _model = model ?? "";
        _http = http ?? WireFormat.SharedHttp;
    }

    /// <summary>
    /// 端点归一化：允许填 <c>https://api.anthropic.com</c>、<c>.../v1</c> 或直接贴
    /// <c>.../v1/messages</c>（用户从文档里复制时三种都有）。
    /// </summary>
    internal static string BuildMessagesUrl(string? endpoint)
    {
        var b = (endpoint ?? "").Trim().TrimEnd('/');
        if (b.Length == 0) b = AiProtocols.DefaultEndpoint(AiProtocol.Anthropic);

        if (b.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)) return b;
        if (b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return b + "/messages";
        return b + "/v1/messages";
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var body = BuildBody(messages, options, stream: false);

        using var request = new HttpRequestMessage(HttpMethod.Post, _messagesUrl)
        {
            Content = WireFormat.JsonBody(body),
        };
        AddHeaders(request);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw WireFormat.Error("Anthropic", response.StatusCode, text);

        return ParseResponse(JObject.Parse(text));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var body = BuildBody(messages, options, stream: true);

        using var request = new HttpRequestMessage(HttpMethod.Post, _messagesUrl)
        {
            Content = WireFormat.JsonBody(body),
        };
        AddHeaders(request);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(cancellationToken);
            throw WireFormat.Error("Anthropic", response.StatusCode, err);
        }

        string? responseId = null;
        string model = _model;
        int inputTokens = 0, cacheRead = 0, cacheCreation = 0, outputTokens = 0;
        string? stopReason = null;

        // 工具调用的参数是**逐片 JSON 文本**（input_json_delta），必须按 block index 累积，
        // 等 content_block_stop 才是一次完整的 FunctionCallContent —— 半截 JSON 交给上层解析必炸。
        var toolJson = new Dictionary<int, StringBuilder>();
        var toolMeta = new Dictionary<int, (string Id, string Name)>();

        await foreach (var (evt, data) in WireFormat.ReadSseAsync(response.Content, cancellationToken))
        {
            if (data.Length == 0) continue;

            JObject frame;
            try { frame = JObject.Parse(data); }
            catch { continue; }   // 心跳/非 JSON 帧直接跳过，别让一帧脏数据打断整条流

            var type = (string?)frame["type"] ?? evt;

            switch (type)
            {
                case "message_start":
                {
                    var msg = frame["message"];
                    responseId = WireFormat.Str(msg, "id") ?? responseId;
                    model = WireFormat.Str(msg, "model") ?? model;
                    var usage = WireFormat.At(msg, "usage");
                    inputTokens = WireFormat.Int(usage, "input_tokens") ?? 0;
                    cacheRead = WireFormat.Int(usage, "cache_read_input_tokens") ?? 0;
                    cacheCreation = WireFormat.Int(usage, "cache_creation_input_tokens") ?? 0;
                    break;
                }

                case "content_block_start":
                {
                    var index = (int?)frame["index"] ?? 0;
                    var block = frame["content_block"];
                    var blockType = WireFormat.Str(block, "type");

                    if (blockType == "tool_use")
                    {
                        toolMeta[index] = (WireFormat.Str(block, "id") ?? $"call_{index}", WireFormat.Str(block, "name") ?? "");
                        toolJson[index] = new StringBuilder();

                        // 有些网关会在 start 里就把完整 input 给出来（非流式语义），先收下
                        if (WireFormat.At(block, "input") is JObject initial && initial.HasValues)
                            toolJson[index].Append(initial.ToString(Formatting.None));
                    }
                    else if (blockType == "text" && WireFormat.Str(block, "text") is { Length: > 0 } seed)
                    {
                        yield return Update(new TextContent(seed));
                    }
                    break;
                }

                case "content_block_delta":
                {
                    var index = (int?)frame["index"] ?? 0;
                    var delta = frame["delta"];
                    var deltaType = WireFormat.Str(delta, "type");

                    switch (deltaType)
                    {
                        case "text_delta":
                            if (WireFormat.Str(delta, "text") is string textDelta && textDelta.Length > 0)
                                yield return Update(new TextContent(textDelta));
                            break;

                        case "thinking_delta":
                            if (WireFormat.Str(delta, "thinking") is string thinkingDelta && thinkingDelta.Length > 0)
                                yield return Update(new TextReasoningContent(thinkingDelta));
                            break;

                        case "input_json_delta":
                            if (!toolJson.TryGetValue(index, out var sb))
                                toolJson[index] = sb = new StringBuilder();
                            sb.Append(WireFormat.Str(delta, "partial_json") ?? "");
                            break;
                    }
                    break;
                }

                case "content_block_stop":
                {
                    var index = (int?)frame["index"] ?? 0;
                    if (toolMeta.TryGetValue(index, out var meta))
                    {
                        var json = toolJson.TryGetValue(index, out var sb) ? sb.ToString() : "";
                        yield return Update(new FunctionCallContent(meta.Id, meta.Name, ParseArguments(json)));
                        toolMeta.Remove(index);
                        toolJson.Remove(index);
                    }
                    break;
                }

                case "message_delta":
                {
                    stopReason = WireFormat.Str(frame["delta"], "stop_reason") ?? stopReason;
                    var usage = frame["usage"];
                    if (usage is not null)
                        outputTokens = WireFormat.Int(usage, "output_tokens") ?? outputTokens;
                    break;
                }

                case "error":
                {
                    var errorNode = frame["error"];
                    var message = WireFormat.Str(errorNode, "message") ?? data;
                    var errorType = WireFormat.Str(errorNode, "type") ?? "error";
                    // 走同一套分类器：overloaded_error / rate_limit_error 必须被判可重试
                    throw new HttpRequestException($"Anthropic 流式错误 {errorType}：{message}");
                }

                case "message_stop":
                {
                    var final = new ChatResponseUpdate(ChatRole.Assistant, [])
                    {
                        ResponseId = responseId,
                        ModelId = model,
                        FinishReason = MapStopReason(stopReason),
                        Contents = [new UsageContent(BuildUsage(inputTokens, cacheRead, cacheCreation, outputTokens))],
                    };
                    yield return final;
                    yield break;
                }
            }
        }

        ChatResponseUpdate Update(AIContent content) => new(ChatRole.Assistant, [content])
        {
            ResponseId = responseId,
            ModelId = model,
        };
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <summary>不持有连接：HttpClient 是进程级共享的（见 <see cref="WireFormat.SharedHttp"/>），
    /// 多个 Agent 链共用同一个实例，谁先释放都不会把别人的连接池关掉。</summary>
    public void Dispose() { }

    // ── 请求构造 ────────────────────────────────────────────────────────────

    private void AddHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", ApiVersion);
    }

    internal JObject BuildBody(IEnumerable<ChatMessage> messages, ChatOptions? options, bool stream)
    {
        var system = new List<string>();
        if (!string.IsNullOrWhiteSpace(options?.Instructions)) system.Add(options.Instructions!.Trim());

        var turns = new List<(string Role, JArray Blocks)>();

        void Append(string role, JArray blocks)
        {
            if (blocks.Count == 0) return;
            if (turns.Count > 0 && turns[^1].Role == role)
            {
                // ② 交替约束：连续同角色合并成一条消息的多个 block
                foreach (var block in blocks) turns[^1].Blocks.Add(block);
                return;
            }
            turns.Add((role, blocks));
        }

        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System)
            {
                var text = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));
                if (!string.IsNullOrWhiteSpace(text)) system.Add(text.Trim());
                continue;
            }

            if (message.Role == ChatRole.Tool)
            {
                // ③ tool_result 必须挂在 user 消息下
                var results = new JArray();
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                {
                    var text = result.Exception is not null
                        ? $"Error: {result.Exception.Message}"
                        : WireFormat.ResultText(result.Result);
                    results.Add(new JObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = result.CallId ?? "unknown",
                        ["content"] = text,
                    });
                }
                Append("user", results);
                continue;
            }

            var isAssistant = message.Role == ChatRole.Assistant;
            var blocksOut = new JArray();

            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent text when text.Text.Length > 0:
                        blocksOut.Add(new JObject { ["type"] = "text", ["text"] = text.Text });
                        break;

                    // 思考块回传必须带 signature（我们没存），宁可丢也不能塞半截 ⇒ 跳过
                    case TextReasoningContent:
                        break;

                    case FunctionCallContent call when isAssistant:
                        blocksOut.Add(new JObject
                        {
                            ["type"] = "tool_use",
                            ["id"] = call.CallId ?? $"call_{Guid.NewGuid():N}"[..12],
                            ["name"] = call.Name,
                            ["input"] = ToJObject(call.Arguments),
                        });
                        break;

                    case DataContent data:
                        if (BuildMediaBlock(data) is { } media) blocksOut.Add(media);
                        break;

                    case UriContent uri when uri.HasTopLevelMediaType("image"):
                        blocksOut.Add(new JObject
                        {
                            ["type"] = "image",
                            ["source"] = new JObject { ["type"] = "url", ["url"] = uri.Uri.ToString() },
                        });
                        break;
                }
            }

            Append(isAssistant ? "assistant" : "user", blocksOut);
        }

        if (turns.Count == 0)
            turns.Add(("user", new JArray(new JObject { ["type"] = "text", ["text"] = "…" })));

        var body = new JObject
        {
            ["model"] = _model,
            ["max_tokens"] = options?.MaxOutputTokens is > 0 ? options.MaxOutputTokens!.Value : DefaultMaxTokens,
            ["messages"] = new JArray(turns.Select(t => new JObject
            {
                ["role"] = t.Role,
                ["content"] = t.Blocks,
            })),
        };

        if (system.Count > 0) body["system"] = string.Join("\n\n", system);

        // ① temperature 上限 1（Claude 不接受 2）；超了直接夹住，别让端点 400
        if (options?.Temperature is { } temperature)
            body["temperature"] = Math.Clamp(temperature, 0d, 1d);

        if (options?.TopP is { } topP) body["top_p"] = Math.Clamp(topP, 0d, 1d);

        if (options?.StopSequences is { Count: > 0 } stops)
            body["stop_sequences"] = new JArray(stops);

        var tools = WireFormat.FunctionTools(options?.Tools);
        if (tools.Count > 0 && !ReferenceEquals(options?.ToolMode, ChatToolMode.None))
        {
            body["tools"] = new JArray(tools.Select(t => new JObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["input_schema"] = JToken.Parse(WireFormat.SchemaText(t.Schema)),
            }));

            body["tool_choice"] = options?.ToolMode switch
            {
                RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } =>
                    new JObject { ["type"] = "tool", ["name"] = name },
                RequiredChatToolMode => new JObject { ["type"] = "any" },
                _ => new JObject { ["type"] = "auto" },
            };
        }

        if (stream) body["stream"] = true;
        return body;
    }

    private static JObject? BuildMediaBlock(DataContent data)
    {
        var mediaType = data.MediaType ?? "image/png";
        var isImage = mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        var isPdf = mediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);
        if (!isImage && !isPdf) return null;   // audio 等类型 Anthropic 不收，丢了比 400 好

        JToken source;
        if (data.Uri is { Length: > 0 } remote && Uri.TryCreate(remote, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            source = new JObject { ["type"] = "url", ["url"] = remote };
        }
        else
        {
            source = new JObject
            {
                ["type"] = "base64",
                ["media_type"] = mediaType,
                ["data"] = Convert.ToBase64String(data.Data.Span),
            };
        }

        return new JObject { ["type"] = isPdf ? "document" : "image", ["source"] = source };
    }

    private static JObject ToJObject(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0) return new JObject();
        var json = JsonConvert.SerializeObject(arguments);
        return JObject.Parse(json);
    }

    private static Dictionary<string, object?> ParseArguments(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, object?>();
        try
        {
            return JObject.Parse(json).ToObject<Dictionary<string, object?>>()
                   ?? new Dictionary<string, object?>();
        }
        catch
        {
            // 参数不是合法 JSON（模型偶尔吐半截）时不要整轮失败：给空参，让工具自己报错
            return new Dictionary<string, object?>();
        }
    }

    // ── 响应解析 ────────────────────────────────────────────────────────────

    private ChatResponse ParseResponse(JObject root)
    {
        var contents = new List<AIContent>();

        if (root["content"] is JArray blocks)
        {
            foreach (var block in blocks)
            {
                switch (WireFormat.Str(block, "type"))
                {
                    case "text":
                        if (WireFormat.Str(block, "text") is { Length: > 0 } text)
                            contents.Add(new TextContent(text));
                        break;

                    case "thinking":
                        if (WireFormat.Str(block, "thinking") is { Length: > 0 } thinking)
                            contents.Add(new TextReasoningContent(thinking));
                        break;

                    case "tool_use":
                        contents.Add(new FunctionCallContent(
                            WireFormat.Str(block, "id") ?? $"call_{Guid.NewGuid():N}"[..12],
                            WireFormat.Str(block, "name") ?? "",
                            WireFormat.At(block, "input") is JObject input
                                ? input.ToObject<Dictionary<string, object?>>()
                                : new Dictionary<string, object?>()));
                        break;
                }
            }
        }

        if (contents.Count == 0) contents.Add(new TextContent(""));

        var usage = WireFormat.At(root, "usage");
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ResponseId = WireFormat.Str(root, "id"),
            ModelId = WireFormat.Str(root, "model") ?? _model,
            FinishReason = MapStopReason(WireFormat.Str(root, "stop_reason")),
            Usage = BuildUsage(
                WireFormat.Int(usage, "input_tokens") ?? 0,
                WireFormat.Int(usage, "cache_read_input_tokens") ?? 0,
                WireFormat.Int(usage, "cache_creation_input_tokens") ?? 0,
                WireFormat.Int(usage, "output_tokens") ?? 0),
            RawRepresentation = root,
        };
    }

    /// <summary>
    /// 用量归一化。**关键口径**：Anthropic 的 <c>input_tokens</c> 不含缓存命中/写入，
    /// 而本仓 <c>TokenMeter</c> 的约定是"Input 已含缓存"（缓存只另标"其中多少命中"）。
    /// 不在这里补，成本会系统性地算少一截。
    /// </summary>
    private static UsageDetails BuildUsage(int input, int cacheRead, int cacheCreation, int output)
    {
        var totalIn = input + cacheRead + cacheCreation;
        var details = new UsageDetails
        {
            InputTokenCount = totalIn,
            OutputTokenCount = output,
            TotalTokenCount = totalIn + output,
            CachedInputTokenCount = cacheRead,
        };

        if (cacheCreation > 0)
        {
            details.AdditionalCounts = new AdditionalPropertiesDictionary<long>
            {
                ["cache_creation_input_tokens"] = cacheCreation,
            };
        }

        return details;
    }

    private static ChatFinishReason? MapStopReason(string? stopReason) => stopReason switch
    {
        "end_turn" or "stop_sequence" or "pause_turn" => ChatFinishReason.Stop,
        "max_tokens" => ChatFinishReason.Length,
        "tool_use" => ChatFinishReason.ToolCalls,
        "refusal" => ChatFinishReason.ContentFilter,
        _ => null,
    };
}
