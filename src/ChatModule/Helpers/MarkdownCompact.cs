using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Documents;
using Markdig.Wpf;

namespace ChatModule.Helpers;

/// <summary>
/// Markdown 排版「紧凑化」附加行为（2026-11-16）。
///
/// <para><b>为什么需要它</b>：实测（<c>tools/probe-md-height</c>）同一条长回复在
/// 默认 Markdig 排版下 578px，压紧段落/代码块间距后 405px（−30%）。而改纯文本只省 2.2%
/// ——因为代码块在 Markdown 里是等宽字体、行数固定，纯文本按比例字体换行反而更多。
/// 所以"高度太高"要治的是间距，不是渲染方式。</para>
///
/// <para><b>为什么必须在代码里压、改 XAML 无效</b>：<c>ChatPanel.xaml</c> 里
/// <c>&lt;Style TargetType="{x:Type Paragraph}"&gt;&lt;Setter Margin="0,0,0,8"/&gt;</c>
/// 这样的<b>隐式</b>段落样式对 Markdig 生成的 FlowDocument <b>不生效</b>。
/// 实测把同一隐式样式的 margin 拉到 40，高度变化 Δ=0.0（三段本该多 120px）。
/// 原因：Markdig.Wpf 只对带 <c>x:Key</c> 的 <c>StyleKey</c> 做显式查找
/// （Heading / CodeBlock / TableCell 那些确实生效），Paragraph 不查 key，
/// 而隐式样式进不了 Document 的查找链。因此只能在渲染完成后改 <see cref="Block"/> 的 local value。</para>
///
/// <para>用法：<c>chat:MarkdownCompact.IsEnabled="True"</c> 挂在 MarkdownViewer 上。
/// 每次 Markdown 变化（一轮回复只变一次，结束态）自动跑一遍，遍历 7~12 个块，成本可忽略。</para>
/// </summary>
public static class MarkdownCompact
{
    /// <summary>正文基准字号。超过它视为标题（项目样式给 H1~H4 设了 20/18/16/14）。</summary>
    private const double BodyFontSize = 13.5;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(MarkdownCompact),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    private static readonly DependencyPropertyDescriptor? MarkdownDescriptor =
        DependencyPropertyDescriptor.FromProperty(MarkdownViewer.MarkdownProperty, typeof(MarkdownViewer));

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MarkdownViewer viewer || MarkdownDescriptor is null) return;

        // 容器会被虚拟化复用，属性可能被多次设置；先摘再挂，避免重复回调。
        MarkdownDescriptor.RemoveValueChanged(viewer, OnMarkdownChanged);

        if (e.NewValue is true)
        {
            MarkdownDescriptor.AddValueChanged(viewer, OnMarkdownChanged);
            Compact(viewer.Document);
        }
    }

    /// <summary>Markdown DP 变更后触发（Markdig 的 metadata 回调先生成新 Document）。</summary>
    private static void OnMarkdownChanged(object? sender, EventArgs e)
    {
        if (sender is MarkdownViewer viewer) Compact(viewer.Document);
    }

    /// <summary>对一份已渲染的 FlowDocument 应用紧凑间距。幂等。</summary>
    public static void Compact(FlowDocument? document)
    {
        if (document is null) return;
        CompactBlocks(document.Blocks);
    }

    private static void CompactBlocks(BlockCollection blocks)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case Paragraph p:
                    ApplyParagraph(p);
                    break;

                case List list:
                    list.Margin = new Thickness(0, 0, 0, 4);
                    foreach (var item in list.ListItems) CompactBlocks(item.Blocks);
                    break;

                case Table table:
                    table.Margin = new Thickness(0, 0, 0, 4);
                    break;

                case Section section:
                    // 引用块：保留左侧 3px 竖线带来的纵向内边距，只收紧块间距
                    section.Margin = new Thickness(0, 0, 0, 4);
                    CompactBlocks(section.Blocks);
                    break;
            }
        }
    }

    private static void ApplyParagraph(Paragraph p)
    {
        // 代码块：项目样式给它设了深色 Background，靠它识别（行内代码在 Run 上，不会误判）
        if (p.Background is not null)
        {
            p.Margin = new Thickness(0, 4, 0, 6);
            p.Padding = new Thickness(6, 4, 6, 4);
            return;
        }

        // 标题：保留上方间距，否则会和上一段黏在一起，层级反而更难读
        if (p.FontSize > BodyFontSize)
        {
            p.Margin = new Thickness(0, 8, 0, 4);
            return;
        }

        p.Margin = new Thickness(0, 0, 0, 4);
    }
}
