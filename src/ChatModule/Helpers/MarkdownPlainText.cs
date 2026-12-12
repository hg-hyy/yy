using System.Text;
using System.Text.RegularExpressions;

namespace ChatModule.Helpers;

/// <summary>
/// 流式期间的「可读纯文本」预览（2026-11-15 P0）。
///
/// <para>背景：专题铁律要求流式期间不把正文交给 MarkdownViewer（每 150ms 全量重建
/// FlowDocument = O(n²) 卡顿），但 2026-10-19 曾为了修「运行时满屏 **星号** 源码」
/// 改成全程 Markdown 渲染，把性能铁律覆盖掉了。这里用第三条路：
/// <b>流式期间用 TextBlock 渲染「已剥掉标记的纯文本」</b>，结束时再一次性切回完整排版。</para>
///
/// <para>为什么预览还要限长：TextBlock 整段换行测量同样是 O(n)，只是常数比
/// FlowDocument 小得多。超长回复取「头 + 尾」窗口，让流式期成本与总长度脱钩；
/// 完整内容在结束态由 MarkdownViewer 一次渲染，不丢任何字。</para>
/// </summary>
public static class MarkdownPlainText
{
    /// <summary>超过这个长度就只预览首尾窗口。</summary>
    public const int MaxSourceChars = 12_000;
    private const int HeadChars = 4_000;
    private const int TailChars = 6_000;
    private const string GapNotice = "\n\n…（内容较长，正在生成；完成后显示完整排版）…\n\n";

    private static readonly Regex Link = new(@"!?\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex Strong = new(@"\*\*([^*]+)\*\*|__([^_]+)__", RegexOptions.Compiled);
    private static readonly Regex Emphasis = new(@"(?<!\w)\*([^*\s][^*]*)\*(?!\w)|(?<!\w)_([^_\s][^_]*)_(?!\w)", RegexOptions.Compiled);
    private static readonly Regex InlineCode = new(@"`+([^`]*)`+", RegexOptions.Compiled);
    private static readonly Regex Heading = new(@"^\s{0,3}#{1,6}\s+", RegexOptions.Compiled);
    private static readonly Regex Quote = new(@"^\s{0,3}>\s?", RegexOptions.Compiled);
    private static readonly Regex Fence = new(@"^\s{0,3}(```|~~~)", RegexOptions.Compiled);
    private static readonly Regex RuleOrTableSep = new(@"^\s*(\|\s*)?[:\-\|\s]{3,}\|?\s*$", RegexOptions.Compiled);

    /// <summary>把 Markdown 转成流式期可读的纯文本；null / 空白原样返回。</summary>
    public static string ToReadable(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return markdown ?? string.Empty;

        string source = markdown;
        if (source.Length > MaxSourceChars)
            source = source[..HeadChars] + GapNotice + source[^TailChars..];

        var sb = new StringBuilder(source.Length);
        bool inFence = false;

        foreach (var raw in source.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (Fence.IsMatch(line)) { inFence = !inFence; continue; }
            // 表格分隔行 / 水平线在纯文本里是一串符号，没有阅读价值
            if (!inFence && RuleOrTableSep.IsMatch(line)) continue;

            if (!inFence)
            {
                line = Heading.Replace(line, "");
                line = Quote.Replace(line, "");
                line = Link.Replace(line, "$1");
                line = Strong.Replace(line, m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                line = Emphasis.Replace(line, m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                line = InlineCode.Replace(line, "$1");
            }
            sb.AppendLine(line);
        }

        return sb.ToString().TrimEnd('\r', '\n');
    }
}
