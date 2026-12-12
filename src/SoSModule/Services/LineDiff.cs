namespace SoSModule.Services;

/// <summary>一行差异的类型</summary>
public enum DiffKind
{
    /// <summary>两边都有且相同</summary>
    Same,
    /// <summary>只在右边（历史版本）有</summary>
    Added,
    /// <summary>只在左边（本地/较新版本）有</summary>
    Removed,
}

/// <summary>
/// 行内的一小段文本。<see cref="Emphasis"/> 为真表示这一段是真正改了的部分，
/// 其余是两边共有的上下文（行内 diff 抓出来的）。
/// </summary>
public sealed class DiffSegment
{
    public string Text { get; init; } = "";
    public bool Emphasis { get; init; }
}

/// <summary>
/// diff 结果的一行。行号用 int? —— 只在一边出现的行，另一边的行号就是空的，
/// UI 上留白比写 0 更容易看懂。
/// </summary>
public sealed class DiffLine
{
    public DiffKind Kind { get; init; }
    public string Text { get; init; } = "";
    public int? LeftNo { get; init; }
    public int? RightNo { get; init; }

    /// <summary>
    /// 行内分段（词级 diff 的结果）。只有被配对上的 Added/Removed 行才有；
    /// 为空表示整行按 <see cref="Text"/> 原样画。由 <see cref="LineDiff.Compute"/> 回填。
    /// </summary>
    public IReadOnlyList<DiffSegment>? Segments { get; internal set; }

    public string LeftText => LeftNo?.ToString() ?? "";
    public string RightText => RightNo?.ToString() ?? "";

    /// <summary>行首的 +/-/空格，和 git diff 一致</summary>
    public string Marker => Kind switch
    {
        DiffKind.Added => "+",
        DiffKind.Removed => "-",
        _ => " ",
    };

    // 颜色写死在这里而不是 XAML 里，是因为 WPF 的隐式 TextBlock 样式会被内联 Style
    // 整体替换（铁律 19）—— 内联样式里也必须显式给 Foreground，否则深色底上会出现黑字。
    public string Background => Kind switch
    {
        DiffKind.Added => "#16351F",
        DiffKind.Removed => "#3B1D1D",
        _ => "Transparent",
    };

    public string Foreground => Kind switch
    {
        DiffKind.Added => "#9BE9A8",
        DiffKind.Removed => "#FF9B9B",
        _ => "#D4D4D4",
    };

    public string MarkerColor => Kind switch
    {
        DiffKind.Added => "#3FB950",
        DiffKind.Removed => "#F85149",
        _ => "#6B7280",
    };

    /// <summary>行内被强调那一段的底色：在行底色上再亮一档，扫一眼就能落到位</summary>
    public string EmphasisBackground => Kind switch
    {
        DiffKind.Added => "#1F6F32",
        DiffKind.Removed => "#7A2A2A",
        _ => "Transparent",
    };

    /// <summary>强调段的字色比行字色更亮，深色底上才压得住背景</summary>
    public string EmphasisForeground => Kind switch
    {
        DiffKind.Added => "#D6FFDC",
        DiffKind.Removed => "#FFD6D6",
        _ => "#D4D4D4",
    };
}

/// <summary>
/// 行级 diff（LCS）。
///
/// 为什么自己写：SOS 只给「某个版本的文件内容」，不给差异 —— 差异必须客户端算。
/// 之前 DiffDialog 只是把本地和远端两个 TextBox 并排放，用户得自己用眼睛对，
/// 这就是"diff 没实现"的真实含义。
///
/// 复杂度 O(n·m)。两个 2000 行的文件就要 400 万格，DP 表 16MB、耗时几百毫秒，
/// 还能接受；再大就走 <see cref="Fallback"/>，直接整块标成删除+新增，
/// 不假装能算（比转圈几十秒然后界面假死强）。
/// </summary>
public static class LineDiff
{
    /// <summary>DP 表上限（格数）。超过就不再求 LCS。</summary>
    private const long MaxCells = 4_000_000;

    public static List<DiffLine> Compute(string? left, string? right)
    {
        var a = SplitLines(left);
        var b = SplitLines(right);

        if ((long)a.Count * b.Count > MaxCells)
            return Fallback(a, b);

        // 先剥掉公共前后缀：绝大多数"改了几行"的文件靠这一步就只剩几十行要算
        int head = 0;
        while (head < a.Count && head < b.Count && a[head] == b[head]) head++;
        int tail = 0;
        while (tail < a.Count - head && tail < b.Count - head
               && a[a.Count - 1 - tail] == b[b.Count - 1 - tail]) tail++;

        var coreA = a.GetRange(head, a.Count - head - tail);
        var coreB = b.GetRange(head, b.Count - head - tail);

        var body = Lcs(coreA, coreB);

        var result = new List<DiffLine>(a.Count + b.Count);
        for (int i = 0; i < head; i++)
            result.Add(new DiffLine { Kind = DiffKind.Same, Text = a[i], LeftNo = i + 1, RightNo = i + 1 });

        foreach (var line in body)
        {
            // 偏移量：核心区的行号要加上被剥掉的头
            result.Add(new DiffLine
            {
                Kind = line.Kind,
                Text = line.Text,
                LeftNo = line.LeftNo is int l ? l + head : null,
                RightNo = line.RightNo is int r ? r + head : null,
            });
        }

        for (int i = 0; i < tail; i++)
        {
            int la = a.Count - tail + i, lb = b.Count - tail + i;
            result.Add(new DiffLine { Kind = DiffKind.Same, Text = a[la], LeftNo = la + 1, RightNo = lb + 1 });
        }

        PairAndHighlight(result);
        return result;
    }

    /// <summary>
    /// 把「一串 − 行 + 一串 + 行」按上下顺序配起来，再逐对做行内词级 diff。
    ///
    /// 为什么必须配对：只做行级 diff 时，改一个数字会把整行标红/绿，用户还得自己找
    /// 哪个字变了（pbc-tool 那边也是这个毛病，参考 sos 网页版的词级高亮才补上）。
    /// 配对之后两行各自知道"自己这行里哪几个 token 是独有的"，才是真正看得见的差异。
    /// </summary>
    private static void PairAndHighlight(List<DiffLine> rows)
    {
        int i = 0;
        while (i < rows.Count)
        {
            if (rows[i].Kind != DiffKind.Removed) { i++; continue; }

            int r0 = i;
            while (i < rows.Count && rows[i].Kind == DiffKind.Removed) i++;
            int rn = i - r0;

            int a0 = i;
            while (i < rows.Count && rows[i].Kind == DiffKind.Added) i++;
            int an = i - a0;

            int pairs = Math.Min(rn, an);
            for (int k = 0; k < pairs; k++)
            {
                var (ls, rs) = WordDiff(rows[r0 + k].Text, rows[a0 + k].Text);
                rows[r0 + k].Segments = ls;
                rows[a0 + k].Segments = rs;
            }
        }
    }

    /// <summary>行内 LCS 的格数上限，超了就退化成「整段都是改动」，不硬算</summary>
    private const long MaxWordCells = 60_000;

    /// <summary>切 token：汉字/全角按单字，字母数字连写算一个，连续空白并成一个</summary>
    private static List<string> Tokens(string s)
    {
        var list = new List<string>(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            char ch = s[i];
            if (char.IsWhiteSpace(ch))
            {
                int j = i + 1;
                while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
                list.Add(s.Substring(i, j - i));
                i = j;
            }
            else if (IsWordChar(ch))
            {
                int j = i + 1;
                while (j < s.Length && IsWordChar(s[j])) j++;
                list.Add(s.Substring(i, j - i));
                i = j;
            }
            else
            {
                list.Add(ch.ToString());
                i++;
            }
        }
        return list;
    }

    /// <summary>ASCII 字母数字下划线算"词内字符"；CJK 一个字一个 token（中文没有空格分词）</summary>
    private static bool IsWordChar(char ch)
        => ch < 0x2E80 && (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.');

    /// <summary>一对（−行, +行）→ 各自的分段。空列表表示整行统一着色</summary>
    private static (List<DiffSegment> Left, List<DiffSegment> Right) WordDiff(string left, string right)
    {
        var a = Tokens(left);
        var b = Tokens(right);
        var ls = new List<DiffSegment>();
        var rs = new List<DiffSegment>();
        if (a.Count == 0 && b.Count == 0) return (ls, rs);

        int head = 0;
        while (head < a.Count && head < b.Count && a[head] == b[head]) head++;
        int tail = 0;
        while (tail < a.Count - head && tail < b.Count - head
               && a[a.Count - 1 - tail] == b[b.Count - 1 - tail]) tail++;

        int midA = a.Count - head - tail, midB = b.Count - head - tail;
        var keepA = new bool[midA];
        var keepB = new bool[midB];

        if (midA > 0 && midB > 0 && (long)midA * midB <= MaxWordCells)
        {
            var dp = new int[midA + 1, midB + 1];
            for (int x = midA - 1; x >= 0; x--)
                for (int y = midB - 1; y >= 0; y--)
                    dp[x, y] = a[head + x] == b[head + y]
                        ? dp[x + 1, y + 1] + 1
                        : Math.Max(dp[x + 1, y], dp[x, y + 1]);

            int p = 0, q = 0;
            while (p < midA && q < midB)
            {
                if (a[head + p] == b[head + q]) { keepA[p] = keepB[q] = true; p++; q++; }
                else if (dp[p + 1, q] >= dp[p, q + 1]) p++;
                else q++;
            }
        }

        Append(ls, a, keepA, 0, head, common: true);
        Append(ls, a, keepA, head, midA, common: false);
        Append(ls, a, keepA, a.Count - tail, tail, common: true);

        Append(rs, b, keepB, 0, head, common: true);
        Append(rs, b, keepB, head, midB, common: false);
        Append(rs, b, keepB, b.Count - tail, tail, common: true);

        // 两边完全一样（配对误判成一对）时不要给任何强调，否则整行发亮反而像出错
        if (ls.All(s => !s.Emphasis) && rs.All(s => !s.Emphasis))
        {
            ls.Clear(); rs.Clear();
        }
        return (ls, rs);
    }

    /// <summary>把一段 token 拼成 segment：公共段不强调，改动区里"没被 LCS 保住"的 token 才强调</summary>
    private static void Append(List<DiffSegment> segs, List<string> toks, bool[] keep,
                               int from, int count, bool common)
    {
        if (count <= 0) return;
        var sb = new System.Text.StringBuilder();
        bool emph = false;
        bool started = false;

        void Flush()
        {
            if (sb.Length == 0) return;
            segs.Add(new DiffSegment { Text = sb.ToString(), Emphasis = emph });
            sb.Clear();
        }

        for (int i = from; i < from + count; i++)
        {
            // 公共前后缀（common）永远不强调；改动区里只有「没被 LCS 保住」的 token 才强调
            bool cur = !common && !keep[i - from];
            if (!started) { emph = cur; started = true; }
            else if (cur != emph) { Flush(); emph = cur; }
            sb.Append(toks[i]);
        }
        Flush();
    }

    private static List<DiffLine> Lcs(List<string> a, List<string> b)
    {
        int n = a.Count, m = b.Count;
        var dp = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
            for (int j = m - 1; j >= 0; j--)
                dp[i, j] = a[i] == b[j]
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);

        var rows = new List<DiffLine>(n + m);
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y])
            {
                rows.Add(new DiffLine { Kind = DiffKind.Same, Text = a[x], LeftNo = x, RightNo = y });
                x++; y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                rows.Add(new DiffLine { Kind = DiffKind.Removed, Text = a[x], LeftNo = x });
                x++;
            }
            else
            {
                rows.Add(new DiffLine { Kind = DiffKind.Added, Text = b[y], RightNo = y });
                y++;
            }
        }
        while (x < n) { rows.Add(new DiffLine { Kind = DiffKind.Removed, Text = a[x], LeftNo = x }); x++; }
        while (y < m) { rows.Add(new DiffLine { Kind = DiffKind.Added, Text = b[y], RightNo = y }); y++; }
        return rows;
    }

    /// <summary>太大就不算，整块标成「本地全删 + 远端全加」，并让调用方提示原因</summary>
    private static List<DiffLine> Fallback(List<string> a, List<string> b)
    {
        var rows = new List<DiffLine>(a.Count + b.Count);
        for (int i = 0; i < a.Count; i++)
            rows.Add(new DiffLine { Kind = DiffKind.Removed, Text = a[i], LeftNo = i + 1 });
        for (int j = 0; j < b.Count; j++)
            rows.Add(new DiffLine { Kind = DiffKind.Added, Text = b[j], RightNo = j + 1 });
        return rows;
    }

    /// <summary>按行切分。统一 \r\n / \r / \n，末尾换行不算多一行</summary>
    public static List<string> SplitLines(string? text)
    {
        var s = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        if (s.Length == 0) return new List<string>();
        var lines = s.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }
}
