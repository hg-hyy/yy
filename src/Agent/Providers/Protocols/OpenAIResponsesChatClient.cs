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
/// OpenAI **Responses** 协议（<c>POST /v1/responses</c>），2026-12-07。
///
/// <para><b>为什么不直接用官方适配器</b>（<c>GetResponsesClient().AsIChatClient()</c>）：
/// 实测它把 <c>response.completed</c> 帧整个丢掉 —— 流式下**拿不到 usage，也拿不到
/// finish_reason**，本仓 <c>TokenMeter</c> 会记成 0（用户报过"流式下的 token 消耗
/// 能不能统计"）。另外这套 API 在 SDK 里标着 <c>OPENAI001</c>"仅供评估、可能被删除"，
/// 严格门禁下直接是编译错误。自己实现能把用量、结束原因、工具分片都补齐，口径与前两家一致。</para>
///
/// <para><b>与 Chat Completions 的差异</b>（照抄 chat 的 body 会 400）：
/// ① 输入叫 <c>input</c> 不是 <c>messages</c>；② 系统提示走顶层 <c>instructions</c>；
/// ③ 工具结果不是消息，而是独立的 <c>function_call_output</c> 项（按 <c>call_id</c> 对应）；
/// ④ 输出上限叫 <c>max_output_tokens</c>；⑤ 工具声明是扁平结构（<c>type:"function"</c> +
/// <c>name/parameters</c>，没有 <c>function:</c> 包一层）。</para>
/// </summary>
internal sealed class OpenAIResponsesChatClient : IChatClient
{
    private const int DefaultMaxTokens = 8192;

    private readonly HttpClient _http;
    private readonly string _url;
    private readonly string _apiKey;
    private readonly string _model;

    public OpenAIResponsesChatClient(string endpoint, string apiKey, string model, HttpClient? http = null)
    {
        _url = BuildUrl(endpoint);
        _apiKey = apiKey ?? "";
        _model = model ?? "";
        _http = http ?? WireFormat.SharedHttp;
    }

    /// <summary>
    /// 端点归一化：认 <c>https://api.openai.com</c>、<c>.../v1</c>、<c>.../v1/responses</c>。
    /// 与 Chat Completions 共用同一个基址写法，只有最后一段不同。
    /// </summary>
    internal static string BuildUrl(string? endpoint)
    {
        var b = (endpoint ?? "").Trim().TrimEnd('/');
        if (b.Length == 0) b = AiProtocols.DefaultEndpoint(AiProtocol.OpenAIResponses);

        if (b.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)) return b;
        if (b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return b + "/responses";
        return b + "/v1/responses";
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var body = BuildBody(messages, options, stream: false);

        using var request = new HttpRequestMessage(HttpMethod.Post, _url)
        {
            Content = WireFormat.JsonBody(body),
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _apiKey);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw WireFormat.Error("OpenAI Responses", response.StatusCode, text);

        return ParseResponse(JObject.Parse(text));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var body = BuildBody(messages, options, stream: true);

        using var request = new HttpRequestMessage(HttpMethod.Post, _url)
        {
            Content = WireFormat.JsonBody(body),
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _apiKey);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(cancellationToken);
            throw WireFormat.Error("OpenAI Responses", response.StatusCode, err);
        }

        string? responseId = null;
        string model = _model;
        var sawToolCall = false;

        // 工具参数按 output_index 累积（delta 是半截 JSON，done 里才是完整串）
        var pending = new Dictionary<int, (string CallId, string Name, StringBuilder Args)>();

        await foreach (var (evt, data) in WireFormat.ReadSseAsync(response.Content, cancellationToken))
        {
            if (data.Length == 0) continue;

            JObject frame;
            try { frame = JObject.Parse(data); }
            catch { continue; }

            var type = (string?)frame["type"] ?? evt;

            switch (type)
            {
                case "response.created":
                case "response.in_progress":
                    responseId = WireFormat.Str(frame["response"], "id") ?? responseId;
                    model = WireFormat.Str(frame["response"], "model") ?? model;
                    break;

                case "response.output_text.delta":
                    if ((string?)frame["delta"] is string delta && delta.Length > 0)
                        yield return Update(new TextContent(delta));
                    break;

                case "response.refusal.delta":
                    if ((string?)frame["delta"] is string refusal && refusal.Length > 0)
                        yield return Update(new TextContent(refusal));
                    break;

                case "response.reasoning_summary_text.delta":
                    if ((string?)frame["delta"] is string summary && summary.Length > 0)
                        yield return Update(new TextReasoningContent(summary));
                    break;

                case "response.output_item.added":
                {
                    var index = (int?)frame["output_index"] ?? 0;
                    var item = frame["item"];
                    if (WireFormat.Str(item, "type") == "function_call")
                    {
                        pending[index] = (
                            WireFormat.Str(item, "call_id") ?? WireFormat.Str(item, "id") ?? $"call_{index}",
                            WireFormat.Str(item, "name") ?? "",
                            new StringBuilder());
                    }
                    break;
                }

                case "response.function_call_arguments.delta":
                {
                    var index = (int?)frame["output_index"] ?? 0;
                    if (pending.TryGetValue(index, out var entry))
                        entry.Args.Append((string?)frame["delta"] ?? "");
                    break;
                }

                case "response.output_item.done":
                {
                    var index = (int?)frame["output_index"] ?? 0;
                    var item = frame["item"];
                    if (WireFormat.Str(item, "type") != "function_call") break;

                    var callId = WireFormat.Str(item, "call_id") ?? WireFormat.Str(item, "id") ?? $"call_{index}";
                    var name = WireFormat.Str(item, "name") ?? "";
                    var arguments = WireFormat.Str(item, "arguments");

                    if (string.IsNullOrWhiteSpace(arguments) && pending.TryGetValue(index, out var entry))
                        arguments = entry.Args.ToString();

                    pending.Remove(index);
                    sawToolCall = true;
                    yield return Update(new FunctionCallContent(callId, name, ParseArguments(arguments)));
                    break;
                }

                case "response.completed":
                case "response.incomplete":
                {
                    var payload = frame["response"];
                    var usage = ParseUsage(WireFormat.At(payload, "usage"));
                    var finish = MapFinish(payload, sawToolCall);

                    var final = new ChatResponseUpdate(ChatRole.Assistant, [])
                    {
                        ResponseId = WireFormat.Str(payload, "id") ?? responseId,
                        ModelId = WireFormat.Str(payload, "model") ?? model,
                        FinishReason = finish,
                    };
                    if (usage is not null) final.Contents.Add(new UsageContent(usage));
                    yield return final;
                    yield break;
                }

                case "response.failed":
                {
                    var error = WireFormat.At(frame["response"], "error");
                    throw new InvalidOperationException(
                        $"OpenAI Responses 失败：{WireFormat.Str(error, "code")} {WireFormat.Str(error, "message")}");
                }

                case "error":
                    throw new InvalidOperationException(
                        $"OpenAI Responses 流式错误：{(string?)frame["message"] ?? data}");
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

    /// <summary>不持有连接：与另两家共用进程级 <see cref="WireFormat.SharedHttp"/>。</summary>
    public void Dispose() { }

    // ── 请求构造 ────────────────────────────────────────────────────────────

    internal JObject BuildBody(IEnumerable<ChatMessage> messages, ChatOptions? options, bool stream)
    {
        var instructions = new List<string>();
        if (!string.IsNullOrWhiteSpace(options?.Instructions)) instructions.Add(options.Instructions!.Trim());

        var input = new JArray();

        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System)
            {
                var text = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));
                if (!string.IsNullOrWhiteSpace(text)) instructions.Add(text.Trim());
                continue;
            }

            if (message.Role == ChatRole.Tool)
            {
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                {
                    input.Add(new JObject
                    {
                        ["type"] = "function_call_output",
                        ["call_id"] = result.CallId ?? "unknown",
                        ["output"] = result.Exception is not null
                            ? $"Error: {result.Exception.Message}"
                            : WireFormat.ResultText(result.Result),
                    });
                }
                continue;
            }

            var isAssistant = message.Role == ChatRole.Assistant;

            // ③ 工具调用在 Responses 里是**独立输入项**，不是消息里的一段内容
            var calls = message.Contents.OfType<FunctionCallContent>().ToList();
            foreach (var call in calls)
            {
                input.Add(new JObject
                {
                    ["type"] = "function_call",
                    ["call_id"] = call.CallId ?? "unknown",
                    ["name"] = call.Name,
                    ["arguments"] = JsonConvert.SerializeObject(call.Arguments ?? new Dictionary<string, object?>()),
                });
            }

            var parts = new JArray();
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent text when text.Text.Length > 0:
                        // 历史里的 assistant 文本必须标 output_text，user 才是 input_text
                        parts.Add(new JObject
                        {
                            ["type"] = isAssistant ? "output_text" : "input_text",
                            ["text"] = text.Text,
                        });
                        break;

                    // 推理项要带 encrypted_content 才能回传，我们没存 ⇒ 跳过（只影响推理连续性，不影响对话）
                    case TextReasoningContent:
                        break;

                    case DataContent data when data.MediaType is { } media
                        && (media.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                            || media.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)):
                    {
                        var dataUrl = $"data:{media};base64,{Convert.ToBase64String(data.Data.Span)}";
                        parts.Add(media.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                            ? new JObject { ["type"] = "input_image", ["image_url"] = dataUrl }
                            : new JObject { ["type"] = "input_file", ["filename"] = data.Name ?? "file.pdf", ["file_data"] = dataUrl });
                        break;
                    }

                    case UriContent uri when uri.HasTopLevelMediaType("image"):
                        parts.Add(new JObject { ["type"] = "input_image", ["image_url"] = uri.Uri.ToString() });
                        break;
                }
            }

            if (parts.Count > 0)
            {
                input.Add(new JObject
                {
                    ["type"] = "message",
                    ["role"] = isAssistant ? "assistant" : "user",
                    ["content"] = parts,
                });
            }
        }

        if (input.Count == 0)
            input.Add(new JObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new JArray(new JObject { ["type"] = "input_text", ["text"] = "…" }),
            });

        var body = new JObject
        {
            ["model"] = _model,
            ["input"] = input,
            // 不落服务端：本产品是本地工具，没有"按 response_id 续聊"的需求，
            // 存着只会把对话内容留在别人机器上（推理模型续推理要 encrypted_content，见类注释）。
            ["store"] = false,
        };

        if (instructions.Count > 0) body["instructions"] = string.Join("\n\n", instructions);

        if (options?.MaxOutputTokens is > 0) body["max_output_tokens"] = options.MaxOutputTokens!.Value;
        else body["max_output_tokens"] = DefaultMaxTokens;

        if (options?.Temperature is { } temperature) body["temperature"] = temperature;
        if (options?.TopP is { } topP) body["top_p"] = topP;
        if (options?.StopSequences is { Count: > 0 } stops) body["stop"] = new JArray(stops);

        var tools = WireFormat.FunctionTools(options?.Tools);
        if (tools.Count > 0 && !ReferenceEquals(options?.ToolMode, ChatToolMode.None))
        {
            body["tools"] = new JArray(tools.Select(t => new JObject
            {
                ["type"] = "function",
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["parameters"] = JToken.Parse(WireFormat.SchemaText(t.Schema)),
            }));

            body["tool_choice"] = options?.ToolMode switch
            {
                RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } =>
                    new JObject { ["type"] = "function", ["name"] = name },
                RequiredChatToolMode => "required",
                _ => "auto",
            };
        }

        if (stream) body["stream"] = true;
        return body;
    }

    private static Dictionary<string, object?> ParseArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, object?>();
        try
        {
            return JObject.Parse(json).ToObject<Dictionary<string, object?>>()
                   ?? new Dictionary<string, object?>();
        }
        catch
        {
            return new Dictionary<string, object?>();
        }
    }

    // ── 响应解析 ────────────────────────────────────────────────────────────

    private ChatResponse ParseResponse(JObject root)
    {
        var contents = new List<AIContent>();
        var sawToolCall = false;

        if (root["output"] is JArray output)
        {
            foreach (var item in output)
            {
                switch (WireFormat.Str(item, "type"))
                {
                    case "message":
                        foreach (var part in item["content"] as JArray ?? new JArray())
                        {
                            var partType = WireFormat.Str(part, "type");
                            if (partType is "output_text" or "text" && WireFormat.Str(part, "text") is { Length: > 0 } text)
                                contents.Add(new TextContent(text));
                            else if (partType == "refusal" && WireFormat.Str(part, "refusal") is { Length: > 0 } refusal)
                                contents.Add(new TextContent(refusal));
                        }
                        break;

                    case "function_call":
                        sawToolCall = true;
                        contents.Add(new FunctionCallContent(
                            WireFormat.Str(item, "call_id") ?? WireFormat.Str(item, "id") ?? $"call_{contents.Count}",
                            WireFormat.Str(item, "name") ?? "",
                            ParseArguments(WireFormat.Str(item, "arguments"))));
                        break;

                    case "reasoning":
                        foreach (var part in item["summary"] as JArray ?? new JArray())
                            if (WireFormat.Str(part, "text") is { Length: > 0 } summaryText)
                                contents.Add(new TextReasoningContent(summaryText));
                        break;
                }
            }
        }

        if (contents.Count == 0) contents.Add(new TextContent(""));

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ResponseId = (string?)root["id"],
            ModelId = (string?)root["model"] ?? _model,
            FinishReason = MapFinish(root, sawToolCall),
            Usage = ParseUsage(root["usage"]),
            RawRepresentation = root,
        };
    }

    private static UsageDetails? ParseUsage(JToken? usage)
    {
        if (usage is not JObject obj) return null;

        var input = WireFormat.Int(obj, "input_tokens") ?? 0;
        var output = WireFormat.Int(obj, "output_tokens") ?? 0;

        var details = new UsageDetails
        {
            InputTokenCount = input,
            OutputTokenCount = output,
            TotalTokenCount = WireFormat.Int(obj, "total_tokens") ?? input + output,
            CachedInputTokenCount = WireFormat.Int(WireFormat.At(obj, "input_tokens_details"), "cached_tokens") ?? 0,
            ReasoningTokenCount = WireFormat.Int(WireFormat.At(obj, "output_tokens_details"), "reasoning_tokens") ?? 0,
        };

        return details;
    }

    private static ChatFinishReason? MapFinish(JToken? response, bool sawToolCall)
    {
        var status = WireFormat.Str(response, "status");
        var reason = WireFormat.Str(WireFormat.At(response, "incomplete_details"), "reason");

        if (status == "incomplete")
        {
            return reason switch
            {
                "max_output_tokens" => ChatFinishReason.Length,
                "content_filter" => ChatFinishReason.ContentFilter,
                _ => ChatFinishReason.Length,
            };
        }

        if (sawToolCall) return ChatFinishReason.ToolCalls;
        return status is "completed" or null ? ChatFinishReason.Stop : null;
    }
}
