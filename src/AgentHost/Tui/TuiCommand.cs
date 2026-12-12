namespace AgentHost.Tui;

/// <summary>
/// TUI 命令的匹配判据（2026-12-11）。
///
/// <para><b>为什么单独抽出来</b>：命令分发此前一律拿**整行**比较
/// （<c>command is "/grill-me"</c>），于是带参数的形式 <c>/grill-me 加个登录</c>
/// 永远匹配不上 —— 静默落到模型，用户以为开了质询其实没开。这类 bug 没有任何报错，
/// 只能靠"把判据抽成纯函数 + 单测钉住"发现。</para>
/// </summary>
internal static class TuiCommand
{
    /// <summary>
    /// 取命令词：整行 trim + 小写后，按第一个空格切开。
    /// 无空格时返回整行（无参命令的行为不变）。
    /// </summary>
    public static string FirstToken(string? line)
    {
        var s = (line ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return "";
        var at = s.IndexOf(' ');
        return at > 0 ? s[..at] : s;
    }
}
