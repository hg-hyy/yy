using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Agent.Web;

/// <summary>
/// A2A JSON-RPC 方法名兼容层（2026-12-01）。
///
/// <para><b>为什么需要</b>：A2A 1.0 规范文本里写的是 <c>message/send</c>、<c>tasks/get</c> 这类名字，
/// 而官方 .NET SDK 的 JSON-RPC 传输实际发的是 proto 风格 <c>SendMessage</c>、<c>GetTask</c>。
/// 换成官方 <c>A2AServer</c> 管线后只认后者 —— 于是"照着规范手写 curl / 自己实现客户端"的人会撞上
/// <c>-32601 Method not found</c>，而且这个错误看起来像"服务没实现"，很难往命名上想。</para>
///
/// <para><b>做法</b>：在 <c>MapA2A</c> 端点之前读一遍请求体，把 <c>method</c> 从规范名改写成 proto 名，
/// 其余字段原样保留。已经是 proto 名 / 未知方法 / 解析失败 ⇒ 原样放行（绝不吞请求）。</para>
///
/// <para><b>边界</b>：只处理 <c>POST /a2a</c>、只处理 1MB 以内的 body（A2A 请求本来就很小）。
/// 这不是协议转换层，只是一个名字别名表 —— 参数形状两种命名本来就一致。</para>
/// </summary>
internal static class A2AMethodAliases
{
    /// <summary>规范名 → SDK 认的 proto 名。</summary>
    private static readonly Dictionary<string, string> CanonicalToProto = new(StringComparer.Ordinal)
    {
        ["message/send"] = "SendMessage",
        ["message/stream"] = "SendStreamingMessage",
        ["tasks/get"] = "GetTask",
        ["tasks/list"] = "ListTasks",
        ["tasks/cancel"] = "CancelTask",
        ["tasks/resubscribe"] = "SubscribeToTask",
        ["tasks/pushNotificationConfig/set"] = "CreateTaskPushNotificationConfig",
        ["tasks/pushNotificationConfig/get"] = "GetTaskPushNotificationConfig",
        ["tasks/pushNotificationConfig/list"] = "ListTaskPushNotificationConfigs",
        ["tasks/pushNotificationConfig/delete"] = "DeleteTaskPushNotificationConfig",
        // 扩展卡片：1.0 规范用 getExtendedCard，旧文档里叫 getAuthenticatedExtendedCard
        ["agent/getExtendedCard"] = "GetExtendedAgentCard",
        ["agent/getAuthenticatedExtendedCard"] = "GetExtendedAgentCard",
    };

    /// <summary>body 上限：超过就不改写（避免把大请求整个读进内存）。</summary>
    private const long MaxBodyBytes = 1_048_576;

    public static IApplicationBuilder UseA2AMethodAliases(this IApplicationBuilder app)
        => app.Use(async (ctx, next) =>
        {
            if (!HttpMethods.IsPost(ctx.Request.Method)
                || !ctx.Request.Path.StartsWithSegments(A2AEndpoints.RpcPath)
                || ctx.Request.ContentLength is > MaxBodyBytes)
            {
                await next();
                return;
            }

            string original;
            try
            {
                // ★ 2026-12-05：**有上限**的缓冲。旧实现 `EnableBuffering()` 不带 limit，
                //   而上面的 ContentLength 判断在 chunked（ContentLength 为 null）时不成立
                //   ⇒ 整个 body 被读进内存，上限形同虚设。超限时 FileBufferingReadStream
                //   抛 IOException，这里转成 413，而不是让它冒成 500。
                ctx.Request.EnableBuffering((int)MaxBodyBytes);
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                original = await reader.ReadToEndAsync(ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (IOException)
            {
                ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await ctx.Response.WriteAsJsonAsync(new { error = "A2A 请求体超过 1MB" });
                return;
            }

            // 回退到开头：不管改不改写，下游都要能重新读
            ctx.Request.Body.Position = 0;

            if (!TryRewrite(original, out string rewritten))
            {
                await next();
                return;
            }

            byte[] payload = Encoding.UTF8.GetBytes(rewritten);
            ctx.Request.Body = new MemoryStream(payload);
            ctx.Request.ContentLength = payload.Length;
            await next();
        });

    /// <summary>
    /// 把请求体里的规范方法名改写成 proto 名。返回 false ＝ 不需要改写（下游原样处理）。
    /// <para>支持单个对象与批量数组（JSON-RPC 允许批量，虽然 A2A 不要求）。</para>
    /// </summary>
    internal static bool TryRewrite(string body, out string rewritten)
    {
        rewritten = "";
        if (string.IsNullOrWhiteSpace(body)) return false;

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body);
        }
        catch
        {
            return false;   // 不是合法 JSON：交给下游按 -32700 报错，别在这里吞掉
        }

        if (node is null) return false;
        if (!RewriteNode(node)) return false;

        // ★ 不要用默认 encoder：它会把中文参数转成 \uXXXX（语义等价但体积涨 6 倍，
        //   日志里也没法看）。UnsafeRelaxedJsonEscaping 只影响"怎么转义"，不改 JSON 语义。
        rewritten = node.ToJsonString(new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        return true;
    }

    private static bool RewriteNode(JsonNode node)
    {
        if (node is JsonArray array)
        {
            bool changed = false;
            foreach (var item in array)
            {
                if (item is not null) changed |= RewriteNode(item);
            }
            return changed;
        }

        if (node is JsonObject obj
            && obj.TryGetPropertyValue("method", out var methodNode)
            && methodNode is JsonValue value
            && value.TryGetValue<string>(out var method)
            && CanonicalToProto.TryGetValue(method, out var proto))
        {
            obj["method"] = proto;
            return true;
        }

        return false;
    }
}
