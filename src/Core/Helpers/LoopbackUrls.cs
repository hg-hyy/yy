using System.Net;

namespace Core.Helpers;

/// <summary>
/// 监听地址的**回环判定**（2026-11-29，P0 安全修复）。
///
/// <para><b>为什么必须有它</b>：旧实现用 <c>url.Contains("127.0.0.1")</c> /
/// <c>url.Contains("localhost")</c> 对整串判断——`"http://0.0.0.0:5280;http://127.0.0.1:5281"`
/// 只要含回环片段就判为"本机调试"，于是**跳过强制 Token**，而 Kestrel 仍会绑 0.0.0.0
/// ⇒ 非本机也能驱动 Agent。子串匹配还会把 <c>localhost.evil.com</c> 误判成回环，
/// 把合法的 IPv6 回环 <c>[::1]</c> 误判成非回环。</para>
///
/// <para><b>判定规则（fail-closed）</b>：逐项 <see cref="Uri.TryCreate"/>，规范化 host 后：
/// 能解析成 IP 且 <see cref="IPAddress.IsLoopback"/> 才算回环；否则 host 必须是**精确**
/// `localhost`/`localhost.`（不认子串）。**只要有一项非回环或解析失败，整体就不是回环**
/// —— 宁可多要一次 Token，也不放过一个对外监听项。</para>
/// </summary>
public static class LoopbackUrls
{
    /// <summary>Kestrel 的 <c>--urls</c> 既接受 <c>;</c> 也接受 <c>,</c> 分隔多个地址。</summary>
    private static readonly char[] Separators = [';', ','];

    /// <summary>
    /// 整串监听地址**是否全部**为回环。空串、任一项无法解析、任一项非回环 ⇒ 返回 false。
    /// </summary>
    public static bool AreAllLoopback(string? urls)
    {
        if (string.IsNullOrWhiteSpace(urls)) return false;

        var items = urls.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length == 0) return false;

        foreach (var item in items)
        {
            if (!IsLoopbackUrl(item)) return false;
        }
        return true;
    }

    /// <summary>单个监听地址是否指向回环。解析失败按非回环处理（fail-closed）。</summary>
    public static bool IsLoopbackUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;

        // Kestrel 也接受裸端口（"5290"）或裸 host；补 scheme 再判，避免 TryCreate 空 host
        var candidate = url.Contains("://", StringComparison.Ordinal) ? url : "http://" + url;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)) return false;

        return IsLoopbackHost(uri.Host);
    }

    /// <summary>规范化后的 host 是否回环：IP 走 IsLoopback，其余精确比 localhost。</summary>
    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;

        // Uri.Host 对 IPv6 会带方括号，去掉再解析
        var h = host.Trim();
        if (h.StartsWith('[') && h.EndsWith(']')) h = h[1..^1];

        if (IPAddress.TryParse(h, out var ip)) return IPAddress.IsLoopback(ip);

        // 精确匹配，绝不能子串（localhost.evil.com 不是回环）
        return h.Equals("localhost", StringComparison.OrdinalIgnoreCase)
               || h.Equals("localhost.", StringComparison.OrdinalIgnoreCase);
    }
}
