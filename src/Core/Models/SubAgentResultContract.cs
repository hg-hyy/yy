namespace Core.Models;

/// <summary>
/// ★ 2026-11-14（P2-2）：子 Agent 结果的结构化错误契约。
///
/// <para>旧实现失败时**返回一段普通文本**（不抛异常，这点已经对了），但父级拿到的是
/// 和成功结果一模一样的字符串，只能靠中文里有没有「失败」两个字去猜。模型会把它当事实引用，
/// 或者原样重派一次烧几分钟。现在失败结果的**第一行固定是机器可读头**：
/// <c>[stopReason: error][isError: true]</c>，父级可判定、可转述、可继续走。</para>
///
/// <para>刻意不用 JSON 包整段返回值：工具返回值要直接给人看，塞 JSON 会让 UI / 日志
/// 变得不可读。轻量头部 + 解析器够用，也不影响旧文本（TryParseError 返回 false）。</para>
/// </summary>
public static class SubAgentResultContract
{
    public const string ErrorHeader = "[stopReason: error][isError: true]";

    public static string FormatError(string? body)
        => ErrorHeader + "\n" + (body ?? "").Trim();

    public static bool TryParseError(string? text, out string body)
    {
        body = "";
        if (string.IsNullOrEmpty(text)) return false;

        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith(ErrorHeader, System.StringComparison.Ordinal)) return false;

        body = trimmed[ErrorHeader.Length..].TrimStart('\r', '\n', ' ', '\t');
        return true;
    }

    public static bool IsError(string? text) => TryParseError(text, out _);
}
