using System.Text;
using System.Text.RegularExpressions;

namespace AgentHost.Tui;

/// <summary>
/// 流式 Markdown 渲染（2026-12-09，P3）。
///
/// <para><b>为什么要有它</b>：模型回的是 Markdown，而现在 <c>Console.Write(chunk)</c> 原样吐出去 ——
/// 用户看到的是 `**粗体**`、`- 列表`、``` 围栏这些**源码**，读起来像日志而不是回答。
/// 这是"像不像 Claude Code"差距最大的一层。</para>
///
/// <para><b>为什么按行渲染</b>：Markdown 的结构单位是行（标题/列表/围栏都按行成立）。
/// 逐 token 渲染既做不了围栏配对，也没法判断"这一行到底是不是列表项"。
/// 代价是文字按行出现而不是按字出现 —— Claude Code 也是这个粒度。</para>
///
/// <para><b>代码块为什么只画左边框</b>：右边框要对齐就得算**显示宽度**，而中文/emoji 是
/// 双宽字符，算错就整块错位。只画左边一条竖线就完全绕开宽度问题，视觉上也够用
/// （Claude Code 自己也没画满框）。</para>
///
/// <para><b>为什么不用 Spectre 的 Markup 直接渲染</b>：它要求调用方自己保证转义正确，
/// 而流式场景下"半行"是常态（`**` 可能这一块有、下一块才有）。这里先缓冲整行，
/// 再一次性转成 markup，边界清楚得多。</para>
/// </summary>
internal sealed class TuiMarkdownStream
{
    private readonly Action<string> _emitLine;
    private readonly StringBuilder _line = new();
    private readonly StringBuilder _fenceBody = new();

    /// <summary>管道表格的待渲染行（表头 + 分隔 + 数据）。</summary>
    private readonly List<string> _tableLines = new();

    private bool _inFence;
    private char _fenceChar;
    private string _fenceLang = "";
    private int _fenceMarks;

    /// <param name="emitLine">输出一整行（由调用方负责与状态行协调）。</param>
    public TuiMarkdownStream(Action<string> emitLine) => _emitLine = emitLine;

    /// <summary>喂一段流式文本。完整行立刻渲染，半行留着等后续。</summary>
    public void Write(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return;

        foreach (var ch in chunk)
        {
            if (ch != '\n')
            {
                _line.Append(ch);
                continue;
            }

            var line = _line.ToString();
            _line.Clear();
            HandleLine(line);
        }
    }

    /// <summary>回合结束：把剩下的半行 / 未闭合的围栏吐出去，别让内容烂在缓冲区里。</summary>
    public void Flush()
    {
        if (_line.Length > 0)
        {
            var rest = _line.ToString();
            _line.Clear();
            HandleLine(rest);
        }

        if (_inFence)
        {
            // 模型偶尔忘记闭合围栏。按"围栏到此为止"收尾，总比把后面所有正文都当代码强。
            EmitFenceBody();
            _inFence = false;
        }

        FlushTable();
    }

    private void HandleLine(string line)
    {
        if (TryToggleFence(line)) return;

        if (_inFence)
        {
            _fenceBody.AppendLine(line);
            return;
        }

        // 表格要**攒齐再画**：列宽取决于所有行，边收边画必然错位。
        if (TryCollectTableRow(line)) return;

        EmitBodyLine(line);
    }

    /// <summary>围栏开/合。返回 true 表示这一行被围栏吃掉了，不再当正文渲染。</summary>
    private bool TryToggleFence(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length < 3) return false;

        var ch = trimmed[0];
        if (ch != '`' && ch != '~') return false;

        var marks = 0;
        while (marks < trimmed.Length && trimmed[marks] == ch) marks++;
        if (marks < 3) return false;

        if (!_inFence)
        {
            _inFence = true;
            _fenceChar = ch;
            _fenceMarks = marks;
            _fenceLang = trimmed[marks..].Trim();
            _fenceBody.Clear();
            return true;
        }

        // 只有同种字符、且长度不少于开头，才算闭合（CommonMark 的规则）
        if (ch == _fenceChar && marks >= _fenceMarks)
        {
            EmitFenceBody();
            _inFence = false;
            return true;
        }

        return false;   // 别的围栏标记出现在代码里，就是代码内容
    }

    private void EmitFenceBody()
    {
        var lang = _fenceLang.Length > 0 ? $" [grey]{Escape(_fenceLang)}[/]" : "";
        _emitLine($"  [grey]┌─[/]{lang}");

        // ★ 末尾的换行会 split 出一个空元素，不裁掉就会在代码块里多出一行空白（实测踩过）
        var body = _fenceBody.ToString().TrimEnd('\n', '\r');
        foreach (var raw in body.Split('\n'))
        {
            if (raw.Length == 0) { _emitLine("  [grey]│[/]"); continue; }
            // ★ 2026-12-10：语法高亮。分段上色，每段各自转义 —— 不能先整体 Escape
            //   再插 [magenta] 之类标记，否则标记会被当成正文转义（Inline() 踩过这个坑）。
            _emitLine($"  [grey]│[/] {TuiSyntaxHighlight.Format(raw.TrimEnd('\r'), _fenceLang)}");
        }

        _emitLine("  [grey]└─[/]");
        _fenceBody.Clear();
    }

    /// <summary>
    /// 收集管道表格的行（<c>| a | b |</c>）。返回 true 表示这一行属于表格、已缓存。
    ///
    /// <para><b>为什么要攒</b>：列宽取决于**所有行**里最宽的那一格，边收边画必然错位。
    /// 遇到第一条非表格行就整块渲染。</para>
    /// </summary>
    private bool TryCollectTableRow(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith('|'))
        {
            _tableLines.Add(trimmed);
            return true;
        }

        if (_tableLines.Count > 0) FlushTable();
        return false;
    }

    private void FlushTable()
    {
        if (_tableLines.Count == 0) return;

        var rows = _tableLines
            .Select(l => l.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToList())
            .ToList();
        _tableLines.Clear();

        // 少于两行（没有分隔行）就不是表格，按原文吐出去，别硬当表格画
        if (rows.Count < 2 || rows[0].Count == 0)
        {
            foreach (var r in rows) _emitLine(string.Join(" | ", r));
            return;
        }

        var hasHeader = rows[1].All(c => c.Length > 0 && c.All(ch => ch is '-' or ':' or ' '));
        var header = hasHeader ? rows[0] : null;
        var body = hasHeader ? rows.Skip(2).ToList() : rows;

        var cols = rows.Max(r => r.Count);
        if (cols == 0) return;

        var widths = new int[cols];
        foreach (var r in rows.Where(r => !(hasHeader && ReferenceEquals(r, rows[1]))))
        {
            for (var i = 0; i < r.Count; i++)
                widths[i] = Math.Max(widths[i], TuiStatus.DisplayWidth(r[i]));
        }

        // ★ 表格必须收进终端宽度：单元格是长文本时，自然宽度能到两三百列，
        //   终端会直接折断 —— 画出来是一堆错位的横线，比不画还糟（实测踩过）。
        var available = AvailableWidth();
        ShrinkToFit(widths, available);

        string Pad(List<string> cells, int i)
        {
            var cell = i < cells.Count ? cells[i] : "";
            if (TuiStatus.DisplayWidth(cell) > widths[i])
                cell = TuiStatus.TruncateToWidth(cell, Math.Max(1, widths[i] - 1)) + "…";
            var gap = widths[i] - TuiStatus.DisplayWidth(cell);
            return cell + new string(' ', Math.Max(0, gap));
        }

        if (header != null)
        {
            _emitLine("  " + string.Join("  ", Enumerable.Range(0, cols).Select(i => $"[bold]{Inline(Pad(header, i))}[/]")));
            _emitLine("  [grey]" + string.Join("  ", widths.Select(w => new string('─', Math.Max(1, w)))) + "[/]");
        }

        foreach (var r in body)
        {
            if (r.Count == 0 || r.All(string.IsNullOrWhiteSpace)) continue;
            _emitLine("  " + string.Join("  ", Enumerable.Range(0, cols).Select(i => Inline(Pad(r, i)))));
        }
    }

    /// <summary>可用宽度（扣掉两格缩进与分隔空格）；拿不到终端宽度时给保守值。</summary>
    private static int AvailableWidth()
    {
        // 两格缩进 + 列间两个空格，所以比终端窄 4 列
        TuiTerminal.SyncSpectreWidth();
        return Math.Max(40, TuiTerminal.Width - 4);
    }

    /// <summary>
    /// 按比例收窄列宽直到塞得进终端。每轮只砍当前最宽的那一列，直到总宽达标或全部触底。
    /// </summary>
    private static void ShrinkToFit(int[] widths, int available)
    {
        const int minCol = 6;
        var separators = 2 * (widths.Length - 1);
        var total = widths.Sum() + separators;
        if (total <= available) return;

        // 触底也塞不下：所有列都压到 minCol，剩下的只能靠终端折断（列太多时无法避免）
        while (total > available && widths.Any(w => w > minCol))
        {
            var widest = 0;
            for (var i = 1; i < widths.Length; i++)
                if (widths[i] > widths[widest]) widest = i;

            widths[widest]--;
            total--;
        }
    }

    /// <summary>正文行：标题 / 列表 / 引用 / 普通段落。</summary>
    private void EmitBodyLine(string line)
    {
        if (line.Length == 0) { _emitLine(""); return; }

        var indent = line.Length - line.TrimStart().Length;
        var pad = new string(' ', indent);
        var body = line.TrimStart();

        // 标题：### xxx → 加粗高亮（层级越深越暗，视觉上仍有层次）
        var heading = Regex.Match(body, @"^(#{1,6})\s+(.*)$");
        if (heading.Success)
        {
            var level = heading.Groups[1].Length;
            var color = level <= 2 ? "bold aqua" : "bold";
            _emitLine($"{pad}[{color}]{Inline(heading.Groups[2].Value)}[/]");
            return;
        }

        // 无序列表：- / * / + → 圆点（保留缩进，嵌套列表自然分层）
        var bullet = Regex.Match(body, @"^[-*+]\s+(.*)$");
        if (bullet.Success)
        {
            _emitLine($"{pad}[grey]•[/] {Inline(bullet.Groups[1].Value)}");
            return;
        }

        // 有序列表：1. xxx → 序号加粗，正文照常
        var ordered = Regex.Match(body, @"^(\d+[.)])\s+(.*)$");
        if (ordered.Success)
        {
            _emitLine($"{pad}[bold]{ordered.Groups[1].Value}[/] {Inline(ordered.Groups[2].Value)}");
            return;
        }

        // 引用：> xxx → 竖线 + 灰字
        var quote = Regex.Match(body, @"^>\s?(.*)$");
        if (quote.Success)
        {
            _emitLine($"{pad}[grey]│[/] [grey]{Inline(quote.Groups[1].Value)}[/]");
            return;
        }

        _emitLine($"{pad}{Inline(body)}");
    }

    /// <summary>
    /// 行内格式：`code` / **粗体**。
    ///
    /// <para>顺序很重要：**先把 code span 挖走再转义**。反过来的话，code 里的
    /// <c>[</c> 已经被转义成 <c>[[</c>，再插 <c>[teal]</c> 就会跟转义序列搅在一起。</para>
    /// </summary>
    private static string Inline(string text)
    {
        var codes = new List<string>();

        var withPlaceholders = Regex.Replace(text, "`([^`]+)`", m =>
        {
            codes.Add(m.Groups[1].Value);
            return $"\u0000{codes.Count - 1}\u0000";
        });

        var escaped = Escape(withPlaceholders);
        escaped = Regex.Replace(escaped, @"\*\*([^*]+)\*\*", "[bold]$1[/]");

        return Regex.Replace(escaped, "\u0000(\\d+)\u0000",
            m => $"[teal]{Escape(codes[int.Parse(m.Groups[1].Value)])}[/]");
    }

    /// <summary>Spectre 的 markup 用方括号，正文里的 <c>[</c> 必须成对转义。</summary>
    private static string Escape(string text)
        => text.Replace("[", "[[").Replace("]", "]]");
}
