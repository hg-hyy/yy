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
/// Google Gemini 原生协议（<c>POST /v1beta/models/{model}:generateContent</c>），2026-12-07。
///
/// <para><b>为什么不用它的 OpenAI 兼容层</b>：那层是 beta，且 embedding 走不了同一条路径
/// （<c>/v1beta/openai/embeddings</c> 与本仓 <c>embBase + /v1/embeddings</c> 的拼接规则冲突，
/// 拼出来是 404）。原生接口一次把对话与向量都解决了。</para>
///
/// <para><b>三个必须遵守的硬约束</b>：
/// ① <c>contents</c> 必须 user/model 交替（连续同角色自己合并）；
/// ② 函数响应 <c>functionResponse</c> 必须带 <c>name</c>（Gemini 不认 callId，只认函数名）；
/// ③ <c>parameters</c> 只吃 OpenAPI 子集 —— 多一个 <c>$schema</c> / <c>additionalProperties</c>
/// 就是 400，所以声明前必须过 <see cref="GeminiSchema.Sanitize"/>。</para>
/// </summary>
internal sealed class GeminiChatClient : IChatClient
{
    private const int DefaultMaxTokens = 8192;

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly string _model;

    public GeminiChatClient(string endpoint, string apiKey, string model, HttpClient? http = null)
    {
        _baseUrl = BuildBaseUrl(endpoint);
        _apiKey = apiKey ?? "";
        _model = model ?? "";
        _http = http ?? WireFormat.SharedHttp;
    }

    /// <summary>
    /// 端点归一化：认 <c>https://generativelanguage.googleapis.com</c>、
    /// <c>.../v1beta</c>、<c>.../v1beta/models</c> 三种写法。
    /// </summary>
    internal static string BuildBaseUrl(string? endpoint)
    {
        var b = (endpoint ?? "").Trim().TrimEnd('/');
        if (b.Length == 0) b = AiProtocols.DefaultEndpoint(AiProtocol.Gemini);

        if (b.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            b = b[..^"/models".Length];

        var last = b[(b.LastIndexOf('/') + 1)..];
        var isVersion = last.Length > 1 && last[0] == 'v' && last[1..].All(char.IsDigit)
                        || last is "v1beta" or "v1alpha" or "v1beta1";

        return isVersion ? b : b + "/v1beta";
    }

    internal static string BuildUrl(string? endpoint, string model, bool stream)
    {
        var verb = stream ? "streamGenerateContent?alt=sse" : "generateContent";
        return $"{BuildBaseUrl(endpoint)}/models/{Uri.EscapeDataString(model)}:{verb}";
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var body = BuildBody(messages, options);
        var url = BuildUrl(_baseUrl, _model, stream: false);

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = WireFormat.JsonBody(body),
        };
        request.Headers.TryAddWithoutValidation("x-goog-api-key", _apiKey);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw WireFormat.Error("Gemini", response.StatusCode, text);

        return ParseResponse(JObject.Parse(text));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var body = BuildBody(messages, options);
        var url = BuildUrl(_baseUrl, _model, stream: true);

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = WireFormat.JsonBody(body),
        };
        request.Headers.TryAddWithoutValidation("x-goog-api-key", _apiKey);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(cancellationToken);
            throw WireFormat.Error("Gemini", response.StatusCode, err);
        }

        await foreach (var (_, data) in WireFormat.ReadSseAsync(response.Content, cancellationToken))
        {
            if (data.Length == 0) continue;

            JObject chunk;
            try { chunk = JObject.Parse(data); }
            catch { continue; }

            var (contents, finish, usage) = ParseChunk(chunk);

            if (contents.Count > 0 || finish is not null || usage is not null)
            {
                var update = new ChatResponseUpdate(ChatRole.Assistant, contents)
                {
                    ModelId = WireFormat.Str(chunk, "modelVersion") ?? _model,
                    FinishReason = finish,
                };
                if (usage is not null) update.Contents.Add(new UsageContent(usage));
                yield return update;
            }
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <summary>不持有连接：HttpClient 是进程级共享的（见 <see cref="WireFormat.SharedHttp"/>），
    /// 多个 Agent 链共用同一个实例，谁先释放都不会把别人的连接池关掉。</summary>
    public void Dispose() { }

    // ── 请求构造 ────────────────────────────────────────────────────────────

    internal JObject BuildBody(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var system = new List<string>();
        if (!string.IsNullOrWhiteSpace(options?.Instructions)) system.Add(options.Instructions!.Trim());

        var turns = new List<(string Role, JArray Parts)>();

        void Append(string role, JArray parts)
        {
            if (parts.Count == 0) return;
            if (turns.Count > 0 && turns[^1].Role == role)
            {
                foreach (var part in parts) turns[^1].Parts.Add(part);
                return;
            }
            turns.Add((role, parts));
        }

        // ③ functionResponse 只认函数名：先扫一遍历史建立 callId → name 映射
        var callNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
            foreach (var call in message.Contents.OfType<FunctionCallContent>())
                if (!string.IsNullOrEmpty(call.CallId) && !string.IsNullOrEmpty(call.Name))
                    callNames[call.CallId!] = call.Name!;

        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System)
            {
                var text = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));
                if (!string.IsNullOrWhiteSpace(text)) system.Add(text.Trim());
                continue;
            }

            var isModel = message.Role == ChatRole.Assistant;
            var partsOut = new JArray();

            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent text when text.Text.Length > 0:
                        partsOut.Add(new JObject { ["text"] = text.Text });
                        break;

                    // 思考内容不回传（Gemini 只在自己的 thoughtSignature 闭环里接受它）
                    case TextReasoningContent:
                        break;

                    case FunctionCallContent call when isModel:
                        partsOut.Add(new JObject
                        {
                            ["functionCall"] = new JObject
                            {
                                ["name"] = call.Name,
                                ["args"] = ToJObject(call.Arguments),
                            },
                        });
                        break;

                    case FunctionResultContent result:
                    {
                        var name = !string.IsNullOrEmpty(result.CallId) && callNames.TryGetValue(result.CallId!, out var found)
                            ? found
                            : "unknown";
                        var payload = result.Exception is not null
                            ? new JObject { ["error"] = result.Exception.Message }
                            : new JObject { ["result"] = ToToken(result.Result) };

                        partsOut.Add(new JObject
                        {
                            ["functionResponse"] = new JObject { ["name"] = name, ["response"] = payload },
                        });
                        break;
                    }

                    case DataContent data:
                        partsOut.Add(new JObject
                        {
                            ["inlineData"] = new JObject
                            {
                                ["mimeType"] = data.MediaType ?? "image/png",
                                ["data"] = Convert.ToBase64String(data.Data.Span),
                            },
                        });
                        break;

                    case UriContent uri:
                        partsOut.Add(new JObject
                        {
                            ["fileData"] = new JObject
                            {
                                ["mimeType"] = uri.MediaType ?? "image/png",
                                ["fileUri"] = uri.Uri.ToString(),
                            },
                        });
                        break;
                }
            }

            Append(isModel ? "model" : "user", partsOut);
        }

        if (turns.Count == 0)
            turns.Add(("user", new JArray(new JObject { ["text"] = "…" })));

        var body = new JObject
        {
            ["contents"] = new JArray(turns.Select(t => new JObject
            {
                ["role"] = t.Role,
                ["parts"] = t.Parts,
            })),
        };

        if (system.Count > 0)
            body["systemInstruction"] = new JObject
            {
                ["parts"] = new JArray(new JObject { ["text"] = string.Join("\n\n", system) }),
            };

        var generation = new JObject();
        if (options?.MaxOutputTokens is > 0) generation["maxOutputTokens"] = options.MaxOutputTokens!.Value;
        else generation["maxOutputTokens"] = DefaultMaxTokens;
        if (options?.Temperature is { } temperature) generation["temperature"] = temperature;
        if (options?.TopP is { } topP) generation["topP"] = topP;
        if (options?.TopK is { } topK) generation["topK"] = topK;
        if (options?.StopSequences is { Count: > 0 } stops) generation["stopSequences"] = new JArray(stops);
        body["generationConfig"] = generation;

        var tools = WireFormat.FunctionTools(options?.Tools);
        if (tools.Count > 0 && !ReferenceEquals(options?.ToolMode, ChatToolMode.None))
        {
            body["tools"] = new JArray(new JObject
            {
                ["functionDeclarations"] = new JArray(tools.Select(t => new JObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = GeminiSchema.Sanitize(t.Schema),
                })),
            });

            var config = new JObject { ["mode"] = options?.ToolMode switch
            {
                RequiredChatToolMode => "ANY",
                _ => "AUTO",
            } };

            if (options?.ToolMode is RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } specific })
                config["allowedFunctionNames"] = new JArray(specific);

            body["toolConfig"] = new JObject { ["functionCallingConfig"] = config };
        }

        return body;
    }

    private static JObject ToJObject(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0) return new JObject();
        return JObject.Parse(JsonConvert.SerializeObject(arguments));
    }

    private static JToken ToToken(object? value) => value switch
    {
        null => JValue.CreateNull(),
        string s => s,
        JToken token => token,
        _ => JToken.FromObject(value),
    };

    // ── 响应解析 ────────────────────────────────────────────────────────────

    private ChatResponse ParseResponse(JObject root)
    {
        var (contents, finish, usage) = ParseChunk(root);

        if (contents.Count == 0)
        {
            var blockReason = WireFormat.Str(WireFormat.At(root, "promptFeedback"), "blockReason");
            if (!string.IsNullOrEmpty(blockReason))
                throw new InvalidOperationException(
                    $"Gemini 拒绝了这次请求（blockReason={blockReason}）：promptFeedback 见响应体");
            contents.Add(new TextContent(""));
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ResponseId = WireFormat.Str(root, "responseId"),
            ModelId = WireFormat.Str(root, "modelVersion") ?? _model,
            FinishReason = finish,
            Usage = usage,
            RawRepresentation = root,
        };
    }

    private static (List<AIContent> Contents, ChatFinishReason? Finish, UsageDetails? Usage) ParseChunk(JObject root)
    {
        var contents = new List<AIContent>();
        ChatFinishReason? finish = null;

        var candidate = (root["candidates"] as JArray)?.FirstOrDefault();
        if (WireFormat.At(WireFormat.At(candidate, "content"), "parts") is JArray parts)
        {
            var callIndex = 0;
            foreach (var part in parts)
            {
                if (WireFormat.Str(part, "text") is { Length: > 0 } text)
                {
                    contents.Add((bool?)WireFormat.At(part, "thought") == true
                        ? new TextReasoningContent(text)
                        : new TextContent(text));
                    continue;
                }

                if (WireFormat.At(part, "functionCall") is JObject call)
                {
                    contents.Add(new FunctionCallContent(
                        $"call_{callIndex++}_{WireFormat.Str(call, "name")}",
                        WireFormat.Str(call, "name") ?? "",
                        WireFormat.At(call, "args") is JObject args
                            ? args.ToObject<Dictionary<string, object?>>()
                            : new Dictionary<string, object?>()));
                    continue;
                }

                if (WireFormat.At(part, "inlineData") is JObject inline && WireFormat.Str(inline, "data") is { Length: > 0 } base64)
                {
                    contents.Add(new DataContent(Convert.FromBase64String(base64),
                        WireFormat.Str(inline, "mimeType") ?? "application/octet-stream"));
                }
            }
        }

        finish = MapFinishReason(WireFormat.Str(candidate, "finishReason"));

        UsageDetails? usage = null;
        if (root["usageMetadata"] is JObject meta)
        {
            var prompt = WireFormat.Int(meta, "promptTokenCount") ?? 0;
            var candidates = WireFormat.Int(meta, "candidatesTokenCount") ?? 0;
            var thoughts = WireFormat.Int(meta, "thoughtsTokenCount") ?? 0;
            var cached = WireFormat.Int(meta, "cachedContentTokenCount") ?? 0;
            var output = candidates + thoughts;

            usage = new UsageDetails
            {
                InputTokenCount = prompt,
                OutputTokenCount = output,
                TotalTokenCount = WireFormat.Int(meta, "totalTokenCount") ?? prompt + output,
                CachedInputTokenCount = cached,
            };
        }

        return (contents, finish, usage);
    }

    private static ChatFinishReason? MapFinishReason(string? reason) => reason switch
    {
        "STOP" => ChatFinishReason.Stop,
        "MAX_TOKENS" => ChatFinishReason.Length,
        "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "IMAGE_SAFETY"
            => ChatFinishReason.ContentFilter,
        _ => null,
    };
}

/// <summary>
/// 把 MEAI 的 JSON Schema 压成 Gemini 能接受的 OpenAPI 子集（2026-12-07）。
///
/// <para><b>为什么必须做</b>：<c>AIFunction.JsonSchema</c> 里带 <c>$schema</c>、
/// <c>additionalProperties</c>、<c>$defs</c> 这些标准字段，Gemini 的
/// <c>FunctionDeclaration.parameters</c> 只要遇到不认识的键就整轮 400
/// （<c>Unknown name "additionalProperties"</c>）——而且报错在服务端，本地完全看不出是
/// 工具 schema 的问题。这里按白名单重建，不认识的键一律丢。</para>
/// </summary>
internal static class GeminiSchema
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "type", "format", "description", "nullable", "enum", "items", "properties", "required",
        "anyOf", "minimum", "maximum", "minItems", "maxItems", "minLength", "maxLength",
        "pattern", "title", "default", "example", "propertyOrdering",
        "minProperties", "maxProperties",
    };

    public static JObject Sanitize(System.Text.Json.JsonElement schema)
    {
        if (schema.ValueKind is System.Text.Json.JsonValueKind.Undefined or System.Text.Json.JsonValueKind.Null)
            return new JObject { ["type"] = "object", ["properties"] = new JObject() };

        JToken parsed;
        try { parsed = JToken.Parse(schema.GetRawText()); }
        catch { return new JObject { ["type"] = "object", ["properties"] = new JObject() }; }

        var result = Visit(parsed) as JObject ?? new JObject();
        if (result["type"] is null && result["properties"] is not null) result["type"] = "object";
        return result;
    }

    private static JToken? Visit(JToken token)
    {
        if (token is not JObject source) return null;

        var target = new JObject();

        foreach (var property in source.Properties())
        {
            var name = property.Name;

            if (name == "type")
            {
                // ["string","null"] ⇒ type:string + nullable:true
                if (property.Value is JArray types)
                {
                    var nullable = types.Any(t => (string?)t == "null");
                    var real = types.Select(t => (string?)t).FirstOrDefault(t => t is not null and not "null");
                    if (real is not null) target["type"] = real;
                    if (nullable) target["nullable"] = true;
                }
                else
                {
                    target["type"] = property.Value.DeepClone();
                }
                continue;
            }

            if (!Allowed.Contains(name)) continue;   // $schema / additionalProperties / $defs / const …

            switch (name)
            {
                case "properties" when property.Value is JObject props:
                {
                    var cleaned = new JObject();
                    foreach (var prop in props.Properties())
                        if (Visit(prop.Value) is { } child)
                            cleaned[prop.Name] = child;
                    target["properties"] = cleaned;
                    break;
                }

                case "items":
                {
                    // 元组形式（数组）Gemini 不支持，取第一个
                    var item = property.Value is JArray array ? array.FirstOrDefault() : property.Value;
                    if (Visit(item) is { } child) target["items"] = child;
                    break;
                }

                case "anyOf" when property.Value is JArray anyOf:
                {
                    var cleaned = new JArray();
                    foreach (var branch in anyOf)
                        if (Visit(branch) is { } child) cleaned.Add(child);
                    if (cleaned.Count > 0) target["anyOf"] = cleaned;
                    break;
                }

                case "enum" when property.Value is JArray values:
                {
                    var cleaned = new JArray(values.Where(v => v.Type != JTokenType.Null));
                    if (cleaned.Count > 0) target["enum"] = cleaned;
                    break;
                }

                case "required" when property.Value is JArray required:
                    target["required"] = new JArray(required.Where(v => v.Type == JTokenType.String));
                    break;

                default:
                    target[name] = property.Value.DeepClone();
                    break;
            }
        }

        return target;
    }
}
