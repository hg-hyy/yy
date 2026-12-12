using System.Collections.Concurrent;

namespace Agent.Tools;

/// <summary>
/// "只读授权"登记表（2026-11-17）：用户对某台主机批准过一次**只读**命令后，
/// 本进程内该主机的后续只读命令不再逐条弹窗。
///
/// <para><b>为什么只放只读</b>：弹窗疲劳是真实的安全风险——点十次"同意"之后，
/// 第十一次不会看内容。把次数花在有副作用的那一类命令上，比均匀分布在每条 `df -h` 上有用。</para>
///
/// <para><b>为什么不落盘</b>：授权是"这次我盯着"的意思，进程重启就该重新确认。
/// 默认 8 小时，覆盖一个工作日里的排查，但不会跨天悄悄继续生效。</para>
/// </summary>
public static class RemoteHostGrantStore
{
    private static readonly ConcurrentDictionary<string, DateTime> Grants = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>授权有效期（默认 8 小时）。</summary>
    public static TimeSpan Ttl { get; set; } = TimeSpan.FromHours(8);

    /// <summary>时钟（单测可注入）。</summary>
    internal static Func<DateTime> Now { get; set; } = () => DateTime.Now;

    /// <summary>授权键：用户 + 主机 + 端口。换用户或换端口都要重新批。</summary>
    public static string Key(string? user, string? host, int port)
        => $"{(user ?? "").Trim()}@{(host ?? "").Trim()}:{(port > 0 ? port : 22)}".ToLowerInvariant();

    public static void Grant(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        Grants[key] = Now() + Ttl;
    }

    public static bool IsGranted(string key)
        => !string.IsNullOrWhiteSpace(key)
           && Grants.TryGetValue(key, out var until)
           && until > Now();

    public static void Revoke(string key) => Grants.TryRemove(key, out _);

    public static void Clear() => Grants.Clear();

    public static int Count => Grants.Count;
}
