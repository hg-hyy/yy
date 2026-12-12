namespace AgentHost.Tui;

/// <summary>
/// 工具输出的折叠判据（2026-12-10）。
///
/// <para>终端里工具结果默认只显示一行摘要，完整内容要靠 <c>/last</c> 回看。
/// 原来那行摘要**看不出后面还有多少内容**，用户不知道该不该按 <c>/last</c>。
/// 这里给多行结果加一个可展开提示，并让 <c>/last</c> 支持选第几近的一次。</para>
///
/// <para>判据抽成纯函数是因为它和渲染耦合会很脆：计数逻辑一旦写进 Emit 回调里，
/// 就没法单测"末尾换行多算一行"这类边界。</para>
/// </summary>
internal static class TuiToolOutput
{
    /// <summary>结果文本的行数（末尾换行不额外算一行）。</summary>
    public static int CountLines(string? detail)
    {
        if (string.IsNullOrEmpty(detail)) return 0;
        return detail.Replace("\r", "").TrimEnd('\n').Split('\n').Length;
    }

    /// <summary>多行结果的折叠提示；单行返回空串。</summary>
    public static string FoldHint(string? detail)
    {
        var lines = CountLines(detail);
        return lines > 1 ? $" · {lines} 行 · /last 展开" : "";
    }

    /// <summary>
    /// 解析 <c>/last</c> 的参数。<c>index</c> 是 0 基的"倒数第几个"（0 = 最近一次）。
    /// </summary>
    public static bool TryParseSelection(string? arg, int available, out int index, out bool all)
    {
        index = 0;
        all = false;

        var text = arg?.Trim() ?? "";
        if (text.Length == 0) return available > 0;

        if (text.Equals("all", StringComparison.OrdinalIgnoreCase) || text == "*")
        {
            all = true;
            return available > 0;
        }

        if (!int.TryParse(text, out var n) || n < 1 || n > available) return false;
        index = n - 1;
        return true;
    }
}
