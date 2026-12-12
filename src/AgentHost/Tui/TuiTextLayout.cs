namespace AgentHost.Tui;

/// <summary>
/// 输入行的排版计算（2026-12-10，P2 多行输入）。纯逻辑，不碰终端。
///
/// <para><b>为什么要自己算换行</b>：多行编辑必须知道"光标在第几行第几列"才能把光标放回去。
/// 如果交给终端自动折行，行数就不可知了（一个长中文行折成几行取决于终端宽度和双宽字符），
/// 光标定位必然错位。所以这里按显示宽度自己切行，终端只负责画。</para>
/// </summary>
internal static class TuiTextLayout
{
    /// <summary>一行的排版结果。</summary>
    public sealed record Result(List<string> Rows, int CursorRow, int CursorCol);

    /// <summary>
    /// 把 <paramref name="prompt"/> + <paramref name="text"/> 按 <paramref name="width"/> 切行，
    /// 并算出光标（位于 text 的第 <paramref name="cursor"/> 个字符之后）落在第几行第几列。
    /// </summary>
    public static Result Wrap(string prompt, string text, int cursor, int width)
    {
        var rows = new List<string>();
        var current = new System.Text.StringBuilder();
        var col = 0;
        var row = 0;
        var cursorRow = 0;
        var cursorCol = 0;

        var safeWidth = Math.Max(8, width);

        void NewRow()
        {
            rows.Add(current.ToString());
            current.Clear();
            col = 0;
            row++;
        }

        void Push(char c, int w)
        {
            // 放不下就折行；折行后这一格从新行开头算
            if (col + w > safeWidth && col > 0) NewRow();
            current.Append(c);
            col += w;
        }

        foreach (var c in prompt) Push(c, TuiStatus.DisplayWidth(c.ToString()));

        for (var i = 0; i < text.Length; i++)
        {
            if (i == cursor) { cursorRow = row; cursorCol = col; }

            var c = text[i];
            if (c == '\n')
            {
                NewRow();
                continue;
            }

            Push(c, TuiStatus.DisplayWidth(c.ToString()));
        }

        if (cursor >= text.Length) { cursorRow = row; cursorCol = col; }

        rows.Add(current.ToString());
        return new Result(rows, cursorRow, cursorCol);
    }
}
