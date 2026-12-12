// 探针：量化聊天消息「Markdown 渲染」相对「纯文本」多占的高度。
// 目的：判定“高度太高”是否由 Markdown 渲染引起，以及压间距 / 改纯文本各能省多少。
// 只做离线排版测量，不启动窗口、不触碰产品代码。
using System;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using ChatModule.Helpers;
using Markdig.Wpf;
using Shared.Controls;

internal static class Program
{
    private const double Width = 720;   // 典型聊天区可用宽度
    private const double FontSize = 13; // StreamingText 用的字号
    private const double Limit = 360;   // ChatPanel 的 ContentScroll.MaxHeight

    [STAThread]
    private static void Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        _ = new Application(); // 载入 PresentationFramework 主题资源

        Console.WriteLine("=== 1) 隐式段落样式是否生效（40px 极端值判定）===");
        const string probe = "第一段文字。\n\n第二段文字。\n\n第三段文字。";
        var baseline = MeasureMarkdown(probe, null);
        var withStyle = MeasureMarkdown(probe, 40);
        Console.WriteLine($"   默认 {baseline:F1}px ｜ 段落 margin=40 {withStyle:F1}px ｜ Δ={withStyle - baseline:F1}");
        Console.WriteLine($"   ⇒ {(Math.Abs(withStyle - baseline) < 1 ? "不生效：Style.Resources 里的隐式 Paragraph 样式无效" : "生效")}");
        Console.WriteLine();

        Console.WriteLine("=== 2) 各样本高度构成 ===");
        foreach (var (name, md) in Samples())
        {
            var plain = Plainify(md);
            var blocks = Markdig.Markdown.Parse(md).Count;
            var hMd = MeasureMarkdown(md, null);
            var hPlain = MeasurePlainText(plain);
            var hCompact = MeasureMarkdown(md, null, TrimBlocks);

            Console.WriteLine($"── {name}");
            Console.WriteLine($"   markdown {md.Length,5} 字 ｜ 纯文本 {plain.Length,5} 字 ｜ 顶层块 {blocks}");
            Console.WriteLine($"   A 现状（Markdown）       {hMd,7:F1}px");
            Console.WriteLine($"   B 纯文本 TextBlock       {hPlain,7:F1}px   B-A = {hPlain - hMd,7:F1}（{(hPlain - hMd) / hMd * 100,5:F1}%）");
            Console.WriteLine($"   C 紧凑化（压间距）        {hCompact,7:F1}px   C-A = {hCompact - hMd,7:F1}（{(hCompact - hMd) / hMd * 100,5:F1}%）");
            Console.WriteLine(hMd > Limit
                ? $"   ▲ 超过 {Limit} 限高：被裁 {hMd - Limit:F1}px（{100 - Limit / hMd * 100:F0}%），触发内层滚动"
                : $"   ▲ 未超过 {Limit} 限高");
            Console.WriteLine();
        }

        Console.WriteLine("=== 3) 结论口径 ===");
        Console.WriteLine("   纯文本省的只是「块间间距」，与文字量无关；段落越多省得越多，长文占比反而下降。");
        Console.WriteLine("   代价是代码块/标题/表格的结构信息丢失，表格会退化成竖线串。");
        Console.WriteLine();

        VerifyCollapse();
        VerifyCompactBehavior();
        MeasureParseCost();
    }

    /// <summary>
    /// 量化「折叠态不构建 FlowDocument」省下的成本——这正是滚动回看卡顿的来源：
    /// 容器每复用一次就要同步重建一次 FlowDocument。
    /// </summary>
    private static void MeasureParseCost()
    {
        Console.WriteLine();
        Console.WriteLine("=== 6) 一条超长回复的渲染成本（10 次取中位，含解析 + 首次布局）===");

        foreach (var (name, md) in new[] { Samples()[2], Samples()[3] })
        {
            var full = new List<double>();
            var empty = new List<double>();

            // 预热：首次会付 JIT + 字体度量缓存，否则先跑的样本被高估
            for (var w = 0; w < 2; w++)
            {
                var warm = new MarkdownViewer { Markdown = md, Width = Width };
                warm.Measure(new Size(Width, double.PositiveInfinity));
            }

            for (var i = 0; i < 10; i++)
            {
                var sw = Stopwatch.StartNew();
                var v = new MarkdownViewer { Markdown = md, Width = Width };
                v.Measure(new Size(Width, double.PositiveInfinity));
                full.Add(sw.Elapsed.TotalMilliseconds);

                sw.Restart();
                var e = new MarkdownViewer { Markdown = string.Empty, Width = Width };
                e.Measure(new Size(Width, double.PositiveInfinity));
                empty.Add(sw.Elapsed.TotalMilliseconds);
            }

            var f = Median(full);
            var e2 = Median(empty);
            Console.WriteLine($"   {name}");
            Console.WriteLine($"     完整排版 {f,7:F1} ms ｜ 折叠态（空 Markdown）{e2,7:F2} ms ｜ 单次省 {f - e2,7:F1} ms");
            Console.WriteLine($"     ⇒ 连续滚 20 条超长消息，改造前约 {(f - e2) * 20:F0} ms 的 UI 线程阻塞被消除");
        }
    }

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }

    /// <summary>验证折叠容器：折叠按 CollapsedHeight 裁、展开回自然高度、HasOverflow 正确。</summary>
    private static void VerifyCollapse()
    {
        Console.WriteLine("=== 4) CollapsibleContent 运行时行为 ===");

        foreach (var (name, md) in Samples())
        {
            var viewer = new MarkdownViewer { Markdown = md, FontSize = FontSize, Width = Width };
            var host = new CollapsibleContent
            {
                CollapsedHeight = 260,
                Width = Width,
                IsExpanded = false,   // 先测折叠态；展开态下面再测
                Child = viewer,
            };
            host.Measure(new Size(Width, double.PositiveInfinity));
            var collapsed = host.DesiredSize.Height;
            var natural = viewer.DesiredSize.Height;

            host.IsExpanded = true;
            host.Measure(new Size(Width, double.PositiveInfinity));
            var expanded = host.DesiredSize.Height;

            var expectCollapsed = natural > 260.5 ? 260 : natural;
            var ok = Math.Abs(collapsed - expectCollapsed) < 1 && Math.Abs(expanded - natural) < 1
                     && host.HasOverflow == natural > 260.5;

            Console.WriteLine($"   {name}");
            Console.WriteLine($"     自然 {natural,7:F1} ｜ 折叠 {collapsed,7:F1}（应 {expectCollapsed,7:F1}）｜ 展开 {expanded,7:F1} ｜ HasOverflow={host.HasOverflow}  ⇒ {(ok ? "OK" : "不符")}");
        }
        Console.WriteLine();
    }

    /// <summary>
    /// 验证紧凑化行为在 Markdown 变化后真的被触发。
    /// 这是关键时序：Markdig 的 metadata 回调必须先建好 Document，我们才能压它的 Block。
    /// </summary>
    private static void VerifyCompactBehavior()
    {
        Console.WriteLine("=== 5) MarkdownCompact 附加行为（Markdown 变化 → 压间距）===");

        var md = Samples()[2].Md;
        var viewer = new MarkdownViewer { FontSize = FontSize, Width = Width };
        MarkdownCompact.SetIsEnabled(viewer, true);
        viewer.Markdown = md;   // 触发 DP 变化 → 行为回调
        viewer.Measure(new Size(Width, double.PositiveInfinity));

        var margins = new List<double>();
        CollectParagraphMargins(viewer.Document, margins);
        var applied = margins.Count > 0 && margins.All(m => m <= 8.5);

        Console.WriteLine($"   段落数 {margins.Count} ｜ 生效后底边距 {string.Join("/", margins.Select(m => m.ToString("F0")))}");
        Console.WriteLine($"   ⇒ {(applied ? "OK：已压到 ≤8（标题 8 / 正文 4 / 代码块 6）" : "未生效：仍是默认间距")}");

        // 再换一次内容，确认不是「只在首次设置时跑一次」
        viewer.Markdown = "第一段。\n\n第二段。\n\n第三段。";
        var again = new List<double>();
        CollectParagraphMargins(viewer.Document, again);
        Console.WriteLine($"   二次赋值后段落数 {again.Count}，底边距 {string.Join("/", again.Select(m => m.ToString("F0")))} ⇒ {(again.All(m => m <= 8.5) ? "OK" : "未跟上")}");
    }

    private static void CollectParagraphMargins(FlowDocument? doc, List<double> sink)
    {
        if (doc is null) return;
        foreach (var block in doc.Blocks)
        {
            switch (block)
            {
                case Paragraph p:
                    sink.Add(p.Margin.Bottom);
                    break;
                case List list:
                    foreach (var item in list.ListItems) CollectParagraphMargins2(item.Blocks, sink);
                    break;
            }
        }
    }

    private static void CollectParagraphMargins2(BlockCollection blocks, List<double> sink)
    {
        foreach (var block in blocks)
        {
            if (block is Paragraph p) sink.Add(p.Margin.Bottom);
        }
    }

    /// <summary>测量 Markdown 渲染高度；paragraphMargin 非空时注入隐式段落样式，trim 非空时压间距。</summary>
    private static double MeasureMarkdown(string md, double? paragraphMargin, Action<FlowDocument>? trim = null)
    {
        var viewer = new MarkdownViewer { Markdown = md, FontSize = FontSize };
        if (paragraphMargin is { } m)
        {
            var style = new Style(typeof(Paragraph));
            style.Setters.Add(new Setter(Block.MarginProperty, new Thickness(0, 0, 0, m)));
            viewer.Resources.Add(typeof(Paragraph), style);
        }

        if (trim is not null && viewer.Document is { } doc) trim(doc);

        // 用 RichTextBox 承载同一份 FlowDocument 测量：
        // viewer 被测量过就不会因 Document 内部变更而重排（DesiredSize 复用），
        // RichTextBox 每次 Measure 都重新布局内容。
        var host = new RichTextBox
        {
            Document = viewer.Document,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsReadOnly = true,
            Width = Width,
        };
        host.Measure(new Size(Width, double.PositiveInfinity));
        return host.DesiredSize.Height;
    }

    /// <summary>紧凑档：段落底部间距 8→4、代码块内边距 10→4、列表/表格间距收紧。</summary>
    private static void TrimBlocks(FlowDocument doc) => TrimBlocks(doc.Blocks);

    private static void TrimBlocks(BlockCollection blocks)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case Paragraph p:
                    p.Margin = new Thickness(0, 0, 0, 4);
                    if (p.Background is not null) p.Padding = new Thickness(6, 4, 6, 4); // 代码块
                    break;
                case List list:
                    list.Margin = new Thickness(0, 0, 0, 4);
                    foreach (var item in list.ListItems) TrimBlocks(item.Blocks);
                    break;
                case Table table:
                    table.Margin = new Thickness(0, 0, 0, 4);
                    break;
                case Section section:
                    TrimBlocks(section.Blocks);
                    break;
            }
        }
    }

    private static double MeasurePlainText(string plain)
    {
        var tb = new TextBlock
        {
            Text = plain,
            TextWrapping = TextWrapping.Wrap,
            FontSize = FontSize,
            Padding = new Thickness(4, 2, 4, 2),
            Width = Width,
        };
        tb.Measure(new Size(Width, double.PositiveInfinity));
        return tb.DesiredSize.Height;
    }

    // 与 src/ChatModule/Helpers/MarkdownPlainText.cs 的 ToReadable 同源（去窗口裁剪部分）。
    private static readonly Regex Link = new(@"!?\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex Strong = new(@"\*\*([^*]+)\*\*|__([^_]+)__", RegexOptions.Compiled);
    private static readonly Regex Emphasis = new(@"(?<!\w)\*([^*\s][^*]*)\*(?!\w)|(?<!\w)_([^_\s][^_]*)_(?!\w)", RegexOptions.Compiled);
    private static readonly Regex InlineCode = new(@"`+([^`]*)`+", RegexOptions.Compiled);
    private static readonly Regex Heading = new(@"^\s{0,3}#{1,6}\s+", RegexOptions.Compiled);
    private static readonly Regex Quote = new(@"^\s{0,3}>\s?", RegexOptions.Compiled);
    private static readonly Regex RuleOrTableSep = new(@"^\s*(\|\s*)?[:\-\|\s]{3,}\|?\s*$", RegexOptions.Compiled);

    private static string Plainify(string markdown)
    {
        var sb = new StringBuilder(markdown.Length);
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (RuleOrTableSep.IsMatch(line)) continue;
            line = Heading.Replace(line, "");
            line = Quote.Replace(line, "");
            line = Link.Replace(line, "$1");
            line = Strong.Replace(line, m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            line = Emphasis.Replace(line, m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            line = InlineCode.Replace(line, "$1");
            sb.AppendLine(line);
        }
        return sb.ToString().TrimEnd('\r', '\n');
    }

    private static (string Name, string Md)[] Samples() =>
    [
        ("S1 短回复：1 段 2 行",
         "已定位到问题：`ChatPanel.xaml` 里每条消息内嵌了 `MaxHeight=360` 的 ScrollViewer，滚轮会先被它吃掉。建议直接拆掉。"),

        ("S2 中回复：6 段 + 5 项列表",
         """
         改动集中在三处，都在 ChatPanel 里，不动 ViewModel。

         **第一处**是消息模板的内层滚动容器。

         **第二处**是容器复用时的 Markdown 重解析。

         **第三处**是滚轮步进策略。

         建议顺序：

         - 先拆内层滚动，观感立刻改善
         - 再调 CacheLength
         - 最后改步进
         - 前两条互不依赖
         - 第三条要重新实测
         """),

        ("S3 长回复：标题 + 代码块 + 表格（Agent 典型）",
         """
         ## 根因

         滚轮事件被内层滚动区截获，`FindScrollableInner` 一旦命中就设 `e.Handled = true`。

         ## 改法

         把消息模板里的 ScrollViewer 拆掉，让消息自然撑高。虚拟化本身只实例化约 7 个容器，撑得住。

         ```csharp
         // 改前
         <ScrollViewer MaxHeight="360">
             <markdig:MarkdownViewer Markdown="{Binding RenderedMarkdown}" />
         </ScrollViewer>

         // 改后
         <markdig:MarkdownViewer Markdown="{Binding RenderedMarkdown}" />
         ```

         | 方案 | 收益 | 风险 |
         |---|---|---|
         | 拆内层滚动 | 高 | 低 |
         | CacheLength 3 | 中 | 低 |
         | 步进改像素 | 中 | 中 |

         结论：先做第一条。
         """),

        ("S4 超长回复：S3 片段 ×4（模拟长报告）",
         string.Join("\n\n", Enumerable.Repeat(
             """
             ## 结论

             滚轮事件被内层滚动区截获，`FindScrollableInner` 一旦命中就设 `e.Handled = true`。把消息模板里的 ScrollViewer 拆掉，让消息自然撑高。

             ```csharp
             <markdig:MarkdownViewer Markdown="{Binding RenderedMarkdown}" />
             ```
             """, 4)))
    ];
}
