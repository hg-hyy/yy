using System.Collections;
using System.Net;
using System.Text;
using System.Text.Json;
using A2A;
using Agent.Interfaces;
using Microsoft.Extensions.AI;

namespace Agent.Services;

/// <summary>
/// A2A 客户端的纯逻辑层：地址规范化、卡片摘要、安全声明、工具命名、响应格式化。
/// 不碰 HTTP / 配置 / UI，全部可单测；<see cref="A2AService"/> 只负责编排与网络。
///
/// ★ 为什么单独拆：原实现只取 <c>response.Text</c>，远端若只回 Artifact / 结构化 DataPart
/// 会被当成「没返回内容」。这里把 A2A 的 Part / Artifact / AgentTask 与 MEAI 的
/// TextContent / DataContent / UriContent 统一成正文字典序，保证「不丢内容」。
/// </summary>
public static class A2AProtocol
{
    /// <summary>卡片缓存有效期。卡片里的 supportedInterfaces / securitySchemes 会变，不能永久缓存。</summary>
    public static readonly TimeSpan CardCacheTtl = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    // ── 地址 / 绑定 ──────────────────────────────────────────────

    public static Uri NormalizeBaseUri(string? url)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"A2A 地址必须是 http/https 绝对地址，当前值：{url}");
        }

        // 带路径前缀时必须保留结尾斜杠，否则相对拼接会把 .well-known 挂到上一级。
        var builder = new UriBuilder(uri);
        if (!builder.Path.EndsWith('/')) builder.Path += "/";
        return builder.Uri;
    }

    public static Uri CardUrl(Uri baseUri) => new(baseUri, ".well-known/agent-card.json");

    public static string CacheKey(string? url) => NormalizeBaseUri(url).AbsoluteUri;

    public static A2AClientOptions? BuildClientOptions(string? preferred)
        => (preferred ?? "").Trim().ToLowerInvariant() switch
        {
            "http+json" or "http-json" or "httpjson" =>
                new A2AClientOptions { PreferredBindings = [ProtocolBindingNames.HttpJson] },
            "jsonrpc" or "json-rpc" =>
                new A2AClientOptions { PreferredBindings = [ProtocolBindingNames.JsonRpc] },
            // ★ 2026-12-01：gRPC 绑定（官方 A2A.Grpc 卫星包提供 A2AGrpcClient）。
            //   注意它**不是**核心包的一部分：核心 A2A 包不含 Grpc.*，要单独引用 A2A.Grpc，
            //   且必须先 A2AGrpcClientRegistration.Register()（见 A2AService 静态构造）。
            "grpc" or "a2a-grpc" or "http2" =>
                new A2AClientOptions { PreferredBindings = [ProtocolBindingNames.Grpc] },
            _ => null
        };

    // ── 工具名 / 描述 ────────────────────────────────────────────

    public static string BuildToolName(string? basis, string? host, int index, HashSet<string> used)
    {
        string name = string.IsNullOrWhiteSpace(basis) ? (host ?? "agent") : basis!;

        var slug = new StringBuilder();
        foreach (char ch in name)
        {
            if (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
                slug.Append(char.ToLowerInvariant(ch));
            else if (slug.Length > 0 && slug[^1] != '_')
                slug.Append('_');
        }

        string body = slug.ToString().Trim('_');
        if (body.Length == 0) body = $"agent_{index + 1}";
        if (body.Length > 40) body = body[..40].TrimEnd('_');

        string baseName = $"a2a_{body}";
        string candidate = baseName;
        int suffix = 2;
        while (!used.Add(candidate)) candidate = $"{baseName}_{suffix++}";
        return candidate;
    }

    public static string BuildToolDescription(
        string displayName,
        string? description,
        IReadOnlyList<string>? skills,
        IReadOnlyList<string>? security,
        bool streaming)
    {
        var sb = new StringBuilder();
        sb.Append($"把子任务转交给远端 A2A Agent「{displayName}」。");
        if (!string.IsNullOrWhiteSpace(description))
            sb.Append(Clip(description!.Trim(), 400));
        if (skills is { Count: > 0 })
            sb.Append($" 远端能力：{string.Join("、", skills.Take(8))}。");
        if (streaming)
            sb.Append(" 该端点声明支持流式返回。");
        if (security is { Count: > 0 })
            sb.Append($" 注意：远端声明了鉴权（{string.Join("、", security.Take(3))}），需要在 A2A 配置的请求头里提供凭据。");
        sb.Append(" query 传一段完整、自洽的自然语言任务描述；返回值为远端 Agent 的答复文本。");
        return sb.ToString();
    }

    // ── 卡片摘要 / 安全声明 ──────────────────────────────────────

    public static A2ACardInfo ToCardInfo(AgentCard card)
    {
        var skills = card.Skills?
            .Select(s => s?.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToList() ?? new List<string>();

        var bindings = card.SupportedInterfaces?
            .Select(i => i.ProtocolBinding)
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => b!)
            .ToList() ?? new List<string>();

        var interfaces = card.SupportedInterfaces?
            .Select(i => i.Url)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u!)
            .ToList() ?? new List<string>();

        return new A2ACardInfo(
            card.Name ?? "",
            card.Description ?? "",
            card.Version ?? "",
            skills,
            bindings,
            DescribeSecurity(card),
            card.Capabilities?.Streaming == true,
            card.Capabilities?.PushNotifications == true,
            interfaces);
    }

    /// <summary>
    /// 从 AgentCard.securitySchemes 提取人类可读的鉴权声明。
    /// ★ 不直接遍历 SDK 集合类型（protobuf MapField / RepeatedField 形状随版本变），
    ///   先序列化成 JSON 再解析，版本升级也不会崩。
    /// </summary>
    public static IReadOnlyList<string> DescribeSecurity(AgentCard card)
    {
        var result = new List<string>();
        try
        {
            result.AddRange(ParseSecuritySchemes(JsonSerializer.Serialize(card.SecuritySchemes, JsonOptions)));
        }
        catch
        {
            // 卡片带循环引用或 SDK 自定义类型不可序列化：降级到 requirements，不拖垮发现流程。
        }

        if (result.Count == 0 && card.SecurityRequirements is not null)
        {
            try
            {
                string json = JsonSerializer.Serialize(card.SecurityRequirements, JsonOptions);
                if (!string.IsNullOrWhiteSpace(json) && json is not "[]" and not "null")
                    result.Add($"要求鉴权：{Clip(json, 160)}");
            }
            catch
            {
                result.Add("要求鉴权：卡片声明了 securityRequirements（无法展开）");
            }
        }

        return result;
    }

    /// <summary>纯 JSON 解析（可单测）：支持 object 形态的 scheme 字典与 array 形态的 scheme 列表。</summary>
    public static IReadOnlyList<string> ParseSecuritySchemes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json is "null" or "{}" or "[]")
            return Array.Empty<string>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            var result = new List<string>();

            void Walk(JsonElement el)
            {
                if (el.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in el.EnumerateObject())
                    {
                        string kind = prop.Value.ValueKind == JsonValueKind.Object
                            ? FirstString(prop.Value, "case", "type", "scheme", "openIdConnectUrl")
                            : "";
                        result.Add(string.IsNullOrWhiteSpace(kind) ? prop.Name : $"{prop.Name}（{kind}）");
                    }
                }
                else if (el.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in el.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            string name = FirstString(item, "name", "id", "scheme");
                            if (!string.IsNullOrWhiteSpace(name)) result.Add(name);
                        }
                        else if (item.ValueKind == JsonValueKind.String)
                        {
                            result.Add(item.GetString() ?? "");
                        }
                    }
                }
            }

            Walk(doc.RootElement);
            return result.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static string FirstString(JsonElement obj, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString() ?? "";
        }
        return "";
    }

    // ── 错误提示 ────────────────────────────────────────────────

    public static string AuthHint(HttpStatusCode? status)
        => status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                " 远端要求鉴权：请在「AI配置 → A2A 配置」给该端点填 Headers（如 Authorization: Bearer …），具体方案见卡片发现结果里的 securitySchemes。",
            HttpStatusCode.NotFound =>
                " 远端返回 404：通常是没暴露 /.well-known/agent-card.json，或基地址带了错误的路径前缀。",
            _ => ""
        };

    /// <summary>官方 SDK 有时把状态码只写在异常文本里（"HTTP 404: ..."），这里兜底还原。</summary>
    public static HttpStatusCode? ParseStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        if (message.Contains("401") || message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
            return HttpStatusCode.Unauthorized;
        if (message.Contains("403") || message.Contains("Forbidden", StringComparison.OrdinalIgnoreCase))
            return HttpStatusCode.Forbidden;
        if (message.Contains("404") || message.Contains("Not Found", StringComparison.OrdinalIgnoreCase))
            return HttpStatusCode.NotFound;
        return null;
    }

    /// <summary>卡片发现失败时的可排查提示（状态码 + 解析失败 + 鉴权）。</summary>
    public static string CardErrorHint(HttpStatusCode? status, string message)
    {
        if (status is HttpStatusCode.NotFound)
            return "远端返回 404：通常是没有暴露 /.well-known/agent-card.json，或填的基地址带错了路径前缀。";
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return "远端 AgentCard 需要鉴权：请在「AI配置 → A2A 配置」给该端点填 Headers 后再发现。";
        if (message.Contains("parse", StringComparison.OrdinalIgnoreCase))
            return "返回内容不是合法的 AgentCard JSON：请确认该地址确实是 A2A 服务端点。";
        return message;
    }

    // ── 响应格式化：Artifact / DataPart / 任务状态一律不丢 ────────

    /// <summary>把 <c>AgentRunResponse</c> 的消息内容拼成模型可读文本；纯函数，SDK 类型不进签名。</summary>
    public static string FormatResponse(IEnumerable<ChatMessage>? messages, string? fallbackText)
    {
        var sb = new StringBuilder();
        if (messages is not null)
        {
            foreach (var message in messages)
            {
                if (message?.Contents is { Count: > 0 } contents)
                    AppendContents(sb, contents);
            }
        }

        string text = sb.ToString().Trim();
        return text.Length > 0 ? text : (fallbackText ?? "").Trim();
    }

    /// <summary>流式增量：只输出本次 update 新增的内容，不重复拼全文。</summary>
    public static string FormatUpdate(IEnumerable<AIContent>? contents, string? fallbackText)
    {
        var sb = new StringBuilder();
        if (contents is not null)
            AppendContents(sb, contents);
        return sb.Length > 0 ? sb.ToString() : (fallbackText ?? "");
    }

    // ── 任务生命周期（2026-12-01）─────────────────────────────────
    //
    // 为什么需要这一层：message/send 只给"这一刻的答复"，远端真正跑十分钟的活要靠任务 id
    // 后续追踪（tasks/get）、中断（tasks/cancel）、断线续收（tasks/resubscribe）。
    // 这里全部转成 A2ATaskSnapshot / 文本，SDK 类型不泄漏到接口与 UI。

    /// <summary>把 SDK 的 <see cref="AgentTask"/> 转成不含 SDK 类型的快照。</summary>
    public static A2ATaskSnapshot ToSnapshot(AgentTask task)
    {
        var state = task?.Status?.State ?? TaskState.Unspecified;

        var sb = new StringBuilder();
        if (task?.Artifacts is { } artifacts)
        {
            foreach (var artifact in artifacts) AppendArtifact(sb, artifact);
        }

        return new A2ATaskSnapshot(
            TaskId: task?.Id ?? "",
            ContextId: task?.ContextId ?? "",
            State: StateName(state),
            IsTerminal: state.IsTerminal(),
            StatusMessage: TextOfMessage(task?.Status?.Message),
            Text: sb.ToString().Trim(),
            HistoryCount: task?.History?.Count ?? 0);
    }

    /// <summary>快照 → 给模型/控制台看的多行描述。</summary>
    public static string FormatTask(A2ATaskSnapshot snapshot)
    {
        if (snapshot is null) return "";

        var sb = new StringBuilder();
        sb.Append("任务 ").Append(string.IsNullOrEmpty(snapshot.TaskId) ? "(未知)" : snapshot.TaskId)
          .Append(" · ").Append(snapshot.State);
        if (snapshot.IsTerminal) sb.Append("（终态）");
        if (!string.IsNullOrEmpty(snapshot.ContextId)) sb.Append(" · 上下文 ").Append(snapshot.ContextId);
        sb.Append('\n');

        if (!string.IsNullOrWhiteSpace(snapshot.StatusMessage))
            sb.Append("状态说明：").Append(Clip(snapshot.StatusMessage, 400)).Append('\n');

        if (!string.IsNullOrWhiteSpace(snapshot.Text))
            sb.Append("产物：").Append(Clip(snapshot.Text, 2000)).Append('\n');

        if (snapshot.HistoryCount > 0)
            sb.Append("历史消息：").Append(snapshot.HistoryCount).Append(" 条\n");

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 构造 <c>message/send</c> 请求。messageId 必须每次新生成 —— 复用会被远端当重放。
    /// </summary>
    public static SendMessageRequest BuildSendRequest(string text, string? contextId = null)
        => new()
        {
            Message = new Message
            {
                MessageId = "msg-" + Guid.NewGuid().ToString("N")[..12],
                Role = Role.User,
                Parts = [new Part { Text = text }],
                ContextId = string.IsNullOrWhiteSpace(contextId) ? null : contextId,
            },
        };

    /// <summary>把一次 <c>tasks/resubscribe</c> 的流事件翻成一行可读文本；空串表示该事件无内容。</summary>
    public static string FormatStreamEvent(StreamResponse response)
    {
        if (response is null) return "";

        if (response.StatusUpdate is { } status)
        {
            var sb = new StringBuilder("[状态] ").Append(StateName(status.Status?.State ?? TaskState.Unspecified));
            string detail = TextOfMessage(status.Status?.Message);
            if (!string.IsNullOrWhiteSpace(detail)) sb.Append(" — ").Append(Clip(detail, 300));
            return sb.ToString();
        }

        if (response.ArtifactUpdate is { } artifactUpdate && artifactUpdate.Artifact is { } artifact)
        {
            var sb = new StringBuilder("[产物] ");
            AppendArtifact(sb, artifact);
            return sb.ToString().TrimEnd();
        }

        if (response.Message is { } message)
        {
            string text = TextOfMessage(message);
            return string.IsNullOrWhiteSpace(text) ? "" : "[消息] " + Clip(text, 1000);
        }

        if (response.Task is { } task)
            return "[任务] " + FormatTask(ToSnapshot(task)).Replace("\n", " ");

        return "";
    }

    /// <summary>枚举 → 规范串（<c>TASK_STATE_WORKING</c> 这种）。</summary>
    public static string StateName(TaskState state) => state switch
    {
        TaskState.Submitted => "TASK_STATE_SUBMITTED",
        TaskState.Working => "TASK_STATE_WORKING",
        TaskState.Completed => "TASK_STATE_COMPLETED",
        TaskState.Failed => "TASK_STATE_FAILED",
        TaskState.Canceled => "TASK_STATE_CANCELED",
        TaskState.InputRequired => "TASK_STATE_INPUT_REQUIRED",
        TaskState.Rejected => "TASK_STATE_REJECTED",
        TaskState.AuthRequired => "TASK_STATE_AUTH_REQUIRED",
        _ => "TASK_STATE_UNSPECIFIED",
    };

    /// <summary>把一条 A2A Message 的文本部分拼起来（SDK 的 ToString 会给出类型名）。</summary>
    public static string TextOfMessage(Message? message)
    {
        if (message?.Parts is not { Count: > 0 } parts) return "";

        var sb = new StringBuilder();
        foreach (var part in parts) AppendPart(sb, part);
        return sb.ToString().Trim();
    }

    private static void AppendContents(StringBuilder sb, IEnumerable<AIContent> contents)
    {
        foreach (var content in contents)
        {
            if (content is null) continue;
            switch (content)
            {
                case TextContent text:
                    sb.Append(text.Text);
                    break;

                case DataContent data:
                    sb.Append("[数据 ").Append(data.MediaType ?? "application/octet-stream");
                    if (data.Uri is not null)
                    {
                        string uriText = data.Uri.ToString();
                        // SDK 会把 DataPart 变成 data:application/json;base64,...。
                        // 直接把 base64 丢给模型等于没给：文本类 MIME 就地解码，二进制仍保留 URI。
                        string readable = TryDecodeTextDataUri(uriText) ?? Clip(uriText, 800);
                        sb.Append(" · ").Append(Clip(readable, 800));
                    }
                    else if (!data.Base64Data.IsEmpty)
                        sb.Append(" · ").Append(data.Base64Data.Length).Append(" 字符(base64)");
                    sb.Append(']');
                    break;

                case UriContent uri:
                    sb.Append("[链接 ").Append(uri.MediaType ?? "").Append("] ").Append(uri.Uri);
                    break;

                default:
                    // A2A SDK 会把 Part / Artifact / AgentTask 挂在 RawRepresentation 上。
                    // 只看 Text 会把它整块吞掉 —— 这里逐层展开。
                    object? raw = content.RawRepresentation;
                    if (raw is Part part) AppendPart(sb, part);
                    else if (raw is Artifact artifact) AppendArtifact(sb, artifact);
                    else if (raw is AgentTask task) AppendTask(sb, task);
                    else if (raw is not null) AppendOpaque(sb, raw);
                    else sb.Append('[').Append(content.GetType().Name).Append(']');
                    break;
            }
        }
    }

    /// <summary>
    /// 把 <c>data:&lt;mime&gt;;base64,...</c> 里的**文本类**内容解出来给模型直读。
    /// 图片/音频等二进制不解码（解出来是乱码），保留原始 URI 让模型自己决定取用。
    /// </summary>
    public static string? TryDecodeTextDataUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return null;

        const string marker = ";base64,";
        int idx = uri.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;

        string mime = uri[5..idx];
        bool isText = mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                      || mime.Contains("json", StringComparison.OrdinalIgnoreCase)
                      || mime.Contains("xml", StringComparison.OrdinalIgnoreCase)
                      || mime.Contains("yaml", StringComparison.OrdinalIgnoreCase);
        if (!isText) return null;

        try
        {
            byte[] bytes = Convert.FromBase64String(uri[(idx + marker.Length)..]);
            if (bytes.Length is 0 or > 4096) return null;
            return Encoding.UTF8.GetString(bytes);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static void AppendPart(StringBuilder sb, Part part)
    {
        switch (part.ContentCase)
        {
            case PartContentCase.Text:
                sb.Append(part.Text ?? "");
                break;
            case PartContentCase.Data:
                sb.Append("[结构化数据] ").Append(Clip(part.Data.ToString(), 800));
                break;
            case PartContentCase.Url:
                sb.Append("[文件 ").Append(part.Filename ?? part.MediaType ?? "").Append("] ")
                  .Append(part.Url ?? "");
                break;
            case PartContentCase.Raw:
                sb.Append("[二进制 ").Append(part.Filename ?? part.MediaType ?? "").Append("] ")
                  .Append(Clip(part.Raw?.ToString() ?? "", 200));
                break;
            default:
                sb.Append("[未识别 Part]");
                break;
        }
    }

    private static void AppendArtifact(StringBuilder sb, Artifact artifact)
    {
        sb.Append("[产物");
        if (!string.IsNullOrWhiteSpace(artifact.Name)) sb.Append(' ').Append(artifact.Name);
        sb.Append(']');
        if (!string.IsNullOrWhiteSpace(artifact.Description))
            sb.Append(' ').Append(Clip(artifact.Description, 200));
        if (artifact.Parts is IEnumerable parts)
        {
            foreach (var item in parts)
            {
                if (item is Part part)
                {
                    sb.Append(' ');
                    AppendPart(sb, part);
                }
            }
        }
    }

    private static void AppendTask(StringBuilder sb, AgentTask task)
    {
        sb.Append("[任务 ").Append(task.Id ?? "").Append(" · ")
          .Append(task.Status?.State.ToString() ?? "未知状态").Append(']');
        if (!string.IsNullOrWhiteSpace(task.Status?.Message?.ToString()))
            sb.Append(' ').Append(Clip(task.Status!.Message!.ToString(), 200));
        if (task.Artifacts is IEnumerable artifacts)
        {
            foreach (var item in artifacts)
            {
                if (item is Artifact artifact)
                {
                    sb.Append(' ');
                    AppendArtifact(sb, artifact);
                }
            }
        }
    }

    private static void AppendOpaque(StringBuilder sb, object raw)
    {
        string text;
        try { text = JsonSerializer.Serialize(raw, JsonOptions); }
        catch { text = raw.ToString() ?? ""; }
        sb.Append(Clip(text, 800));
    }

    public static string Clip(string? text, int max)
    {
        string value = text ?? "";
        return value.Length <= max ? value : value[..max] + "…";
    }
}
