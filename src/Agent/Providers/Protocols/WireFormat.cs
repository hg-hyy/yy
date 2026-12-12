using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Agent.Providers.Protocols;

/// <summary>
/// 原生协议适配层共用的小工具（2026-12-07）。
///
/// <para>只放"两种协议都要做、且做错就静默失效"的那几件事：工具声明抽取、错误封装、SSE 解析。
/// 各协议的 body/响应映射差异太大，刻意不抽公共抽象——那种"万能 message 模型"最后
/// 会变成三份判断堆在一起，比分开写更难查。</para>
/// </summary>
internal static class WireFormat
{
    /// <summary>
    /// 原生协议共用的连接池（进程级）。
    ///
    /// <para><b>为什么共享而不是每个客户端一个</b>：一条 Agent 链上会同时存在主对话、
    /// 摘要、记忆三个客户端，它们可能持有同一个 <see cref="IChatClient"/> 的不同装饰层；
    /// 谁先 Dispose 就 <c>HttpClient.Dispose()</c> 的话，另一条链会在下一次请求上
    /// 抛 <c>ObjectDisposedException</c>（而且只在"压缩/记忆触发时"偶发，极难查）。
    /// 共享实例 + <c>Dispose</c> 空实现，从根上消掉这个失效方式。</para>
    ///
    /// <para>超时口径与 OpenAI 路径一致（5 分钟）：这是**单次请求**上限，
    /// 长推理/长流式响应靠它兜底；流式过程仍受调用方 ct 控制。</para>
    ///
    /// <para>★★★ 2026-12-11（安全）：<b><c>AllowAutoRedirect = false</c></b>。
    /// 默认的 <c>SocketsHttpHandler</c> 会跟随 3xx，而"跟随"意味着把带
    /// <c>Authorization</c>/<c>x-api-key</c> 的请求再发到 <c>Location</c> 指向的地址去。
    /// 实测（<c>McpEnvironmentTests</c>）：同主机换端口的 302 会把 key 原样带过去
    /// （.NET 只按 host 判是否剥认证头，端口/路径变了不算"跨域"）。端点配置写错、
    /// 或者网关被人换成跳转页时，模型密钥就这么被送到别处。
    /// 现在 3xx 一律当错误（<see cref="Error"/> 会给出可操作提示），要换地址请改配置。</para>
    /// </summary>
    public static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    { Timeout = TimeSpan.FromMinutes(5) };

    /// <summary>统一的 JSON 请求内容（UTF-8，无 BOM）。</summary>
    public static StringContent JsonBody(JObject body)
        => new(body.ToString(Formatting.None), Encoding.UTF8, "application/json");

    /// <summary>
    /// 抽工具声明。<paramref name="tools"/> 里除函数以外的工具（如 HostedWebSearchTool）直接跳过——
    /// 原生协议没有对应物，硬塞会 400，静默丢一个工具比整轮失败好。
    /// </summary>
    public static List<(string Name, string Description, JsonElement Schema)> FunctionTools(IEnumerable<AITool>? tools)
    {
        var result = new List<(string, string, JsonElement)>();
        if (tools is null) return result;

        foreach (var tool in tools)
        {
            if (tool is not AIFunctionDeclaration fn) continue;
            if (string.IsNullOrWhiteSpace(fn.Name)) continue;
            result.Add((fn.Name!, fn.Description ?? "", fn.JsonSchema));
        }
        return result;
    }

    /// <summary>JSON Schema 原文；未声明时给一个合法的空对象 schema（Anthropic 要求 input_schema 必填）。</summary>
    public static string SchemaText(JsonElement schema)
        => schema.ValueKind == JsonValueKind.Undefined || schema.ValueKind == JsonValueKind.Null
            ? "{\"type\":\"object\",\"properties\":{}}"
            : schema.GetRawText();

    /// <summary>
    /// 把 HTTP 失败封成 <see cref="HttpRequestException"/>。
    ///
    /// <para><b>为什么带 StatusCode</b>：<c>ModelRetry</c> 的分类器是**按文本**匹配的
    /// （429 / rate limit / overloaded / 5xx 判可重试），所以错误信息里必须保留状态码和
    /// 服务端原文，否则一次网关抖动会被判成 Unknown 而直接失败。</para>
    /// </summary>
    public static HttpRequestException Error(string provider, HttpStatusCode status, string body)
    {
        var snippet = body ?? "";
        if (snippet.Length > 600) snippet = snippet[..600] + "…";

        // ★ 2026-12-11：3xx 单独给可操作提示。连接池关了自动跟随（见 SharedHttp 注释），
        //   所以这里必须说清"为什么失败、你该做什么"，否则用户只看到"302 Found"。
        var code = (int)status;
        if (code is >= 300 and < 400)
            return new HttpRequestException(
                $"{provider} 接口返回 {code} {status}（重定向）。为避免把 API Key 转发到别的地址，"
                + "本产品不跟随重定向：请把端点改成最终地址（通常是把 http 改成 https，或去掉多余的路径段）。"
                + (snippet.Length > 0 ? $" 服务端原文：{snippet}" : ""), null, status);

        return new HttpRequestException(
            $"{provider} 接口返回 {code} {status}：{snippet}", null, status);
    }

    /// <summary>
    /// 安全取子节点。
    ///
    /// <para><b>为什么必须有它</b>：<c>token?["a"]</c> 在 <c>token</c> 是 **JValue** 时抛
    /// <c>InvalidOperationException: Cannot access child value on JValue</c> —— 而真实服务端
    /// 经常把字段显式写成 <c>null</c>（<c>"incomplete_details": null</c>、<c>"usage": null</c>、
    /// <c>"input_tokens_details": null</c>）。假端点里我们写的是完整对象，所以只有打真接口
    /// 才会炸，而且炸在"解析成功响应"这一步，看着像协议不兼容。</para>
    /// </summary>
    public static JToken? At(JToken? token, string name)
        => token is JObject obj ? obj[name] : null;

    /// <summary>取字符串字段（同样不吃 JValue 异常）。</summary>
    public static string? Str(JToken? token, string name) => (string?)At(token, name);

    /// <summary>取整数字段（同样不吃 JValue 异常）。</summary>
    public static int? Int(JToken? token, string name) => (int?)At(token, name);

    /// <summary>把任意结果对象转成"给模型看的文本"（工具结果回传用）。</summary>
    public static string ResultText(object? result)
    {
        switch (result)
        {
            case null: return "";
            case string s: return s;
            case JsonElement je: return je.ValueKind == JsonValueKind.String ? je.GetString() ?? "" : je.GetRawText();
            default: return JsonConvert.SerializeObject(result);
        }
    }

    /// <summary>
    /// 逐条读 SSE（<c>event:</c> + <c>data:</c> + 空行分隔）。两家协议都是这个形状，
    /// 差异只在 data 里的 JSON 字段，所以解析器可以共用。
    /// </summary>
    public static async IAsyncEnumerable<(string Event, string Data)> ReadSseAsync(
        HttpContent content,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var reader = new System.IO.StreamReader(stream, Encoding.UTF8);

        string? eventName = null;
        var data = new StringBuilder();

        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                // 末尾没有空行也要把最后一条吐出去（有的网关会省掉结尾空行）
                if (data.Length > 0) yield return (eventName ?? "", data.ToString());
                yield break;
            }

            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return (eventName ?? "", data.ToString());
                    data.Clear();
                }
                eventName = null;
                continue;
            }

            if (line.StartsWith(':')) continue;                  // 注释帧（有的网关用来保活）
            if (line.StartsWith("event:", StringComparison.Ordinal))
                eventName = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
                data.Append(line[5..].Trim());
        }
    }
}
