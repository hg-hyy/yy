using GitModule.Models;
using System;

namespace GitModule.Views;

/// <summary>
/// Diff 视图桥接：ViewModel 只负责"取到正确的内容"，由视图负责把内容送进 Monaco。
/// 这样 ViewModel 不依赖 WebView2，可以在测试中替换。
/// </summary>
public interface IGitDiffView
{
    /// <summary>展示一次差异结果。content 为 null 表示清空（关闭全部标签、仓库切换等）。</summary>
    void ShowDiff(GitDiffContent? content);

    /// <summary>展示不可渲染的反馈（二进制、超大文件、读取失败、无仓库等）。</summary>
    void ShowNotice(string title, string message);

    /// <summary>跳到上一处 / 下一处差异（direction = -1 / +1），由 Monaco 执行滚动与选中。</summary>
    void NavigateChange(int direction);

    /// <summary>Monaco 计算完差异后回传的 +/− 行数（供标签页显示）。</summary>
    event EventHandler<GitDiffStatsEventArgs>? StatsReady;
}

/// <summary>一次可渲染的差异内容：左右文本 + 语言 + 标签。</summary>
public sealed record GitDiffContent(GitDiffRequest Request, string LeftText, string RightText, string Language, string LeftLabel, string RightLabel, bool Inline);

/// <summary>Monaco 回传的差异统计（+行 / −行）。</summary>
public sealed class GitDiffStatsEventArgs : EventArgs
{
    public GitDiffStatsEventArgs(int addedLines, int removedLines)
    {
        AddedLines = addedLines;
        RemovedLines = removedLines;
    }

    public int AddedLines { get; }
    public int RemovedLines { get; }
}
