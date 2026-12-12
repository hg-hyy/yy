using Spectre.Console;

namespace AgentHost.Tui;

/// <summary>
/// 终端宽度的单一来源（2026-12-10）。
///
/// <para><b>为什么需要它</b>：TUI 里有两套输出 —— 我们自己用 <c>\r</c> 画的状态行/输入行，
/// 和 Spectre 画的横幅/表格/面板。前者每次绘制都读 <c>Console.WindowWidth</c>，所以
/// **拖窗口立刻生效**；后者读的是 <c>AnsiConsole.Profile.Width</c>，而这个值在**第一次使用时
/// 就被缓存**了，之后不管你怎么拖窗口都不变 —— 表现就是"表格/横幅还是按老宽度换行，
/// 调节 terminal 无效"。</para>
///
/// <para><b>做法</b>：每 120ms（跟着状态行的节拍）比对一次真实宽度，变了就同步给
/// Spectre 的 Profile。这样下一次渲染（下一条 markdown 行、下一张表）就用新宽度。</para>
///
/// <para><b>边界</b>：**已经打印出去的内容不会重排** —— 那是终端自己的语义，任何 CLI
/// 都一样（Claude Code 也是）。能保证的只是"新内容按新宽度画"。</para>
/// </summary>
internal static class TuiTerminal
{
    private static int _synced;

    /// <summary>当前终端宽度（列）。拿不到时给 80，最少 40，避免窄到把布局算崩。</summary>
    public static int Width
    {
        get
        {
            try { return Math.Max(40, Console.WindowWidth); }
            catch { return 80; }
        }
    }

    /// <summary>把真实宽度同步给 Spectre（宽度没变时是空操作，可以高频调用）。</summary>
    public static void SyncSpectreWidth()
    {
        var width = Width;
        if (width == _synced) return;

        _synced = width;
        try { AnsiConsole.Profile.Width = width; }
        catch { /* 某些宿主不允许改，忽略：Spectre 会退回自己的默认值 */ }
    }
}
