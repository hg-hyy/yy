using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Documents;
using Markdig.Wpf;

namespace ChatModule.Helpers;

/// <summary>
/// Markdown 字号缩放附加行为（2026-11-29）。
///
/// <para><b>为什么必须遍历文档而不能只改 XAML</b>：跟 <see cref="MarkdownCompact"/> 同一个原因——
/// Markdig.Wpf 只对带 <c>x:Key</c> 的样式做显式查找，标题(17/15/14/13)、引用块(12)是样式里的
/// 显式字号，正文靠继承。隐式样式/外部 FontSize 进不了生成文档的查找链，所以只能在渲染完成后
/// 逐个 <see cref="TextElement"/> 改 local value。</para>
///
/// <para><b>幂等设计</b>：每个元素首次处理时把当前字号记为「设计字号」(<see cref="DesignFontSizeProperty"/>)。
/// 之后每次都按 <c>设计字号 × Scale</c> 重算，因此反复拖动不会累乘。刻意<b>不</b>改
/// <see cref="MarkdownViewer.FontSize"/>——文档重建后新元素继承到的是干净的设计基准，捕获才准确。</para>
///
/// <para>用法：<c>chat:MarkdownFontScale.Scale="{Binding ...}"</c> 挂在 MarkdownViewer 上。</para>
/// </summary>
public static class MarkdownFontScale
{
    /// <summary>未捕获标记的哨兵值（有效字号恒 &gt; 0）。</summary>
    private const double NotCaptured = -1;

    public static readonly DependencyProperty ScaleProperty = DependencyProperty.RegisterAttached(
        "Scale",
        typeof(double),
        typeof(MarkdownFontScale),
        new PropertyMetadata(1.0, OnScaleChanged));

    public static readonly DependencyProperty DesignFontSizeProperty = DependencyProperty.RegisterAttached(
        "DesignFontSize",
        typeof(double),
        typeof(MarkdownFontScale),
        new PropertyMetadata(NotCaptured));

    public static void SetScale(DependencyObject element, double value) => element.SetValue(ScaleProperty, value);
    public static double GetScale(DependencyObject element) => (double)element.GetValue(ScaleProperty);

    private static double GetDesign(TextElement e) => (double)e.GetValue(DesignFontSizeProperty);
    private static void SetDesign(TextElement e, double v) => e.SetValue(DesignFontSizeProperty, v);

    private static readonly DependencyPropertyDescriptor? MarkdownDescriptor =
        DependencyPropertyDescriptor.FromProperty(MarkdownViewer.MarkdownProperty, typeof(MarkdownViewer));

    private static void OnScaleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MarkdownViewer viewer || MarkdownDescriptor is null) return;

        // 容器会被虚拟化复用，属性可能被多次设置；先摘再挂，避免重复回调。
        MarkdownDescriptor.RemoveValueChanged(viewer, OnMarkdownChanged);
        MarkdownDescriptor.AddValueChanged(viewer, OnMarkdownChanged);
        Apply(viewer);
    }

    private static void OnMarkdownChanged(object? sender, EventArgs e)
    {
        if (sender is MarkdownViewer viewer) Apply(viewer);
    }

    /// <summary>按当前缩放重设整份文档的字号。幂等。</summary>
    public static void Apply(MarkdownViewer? viewer)
    {
        if (viewer is null) return;
        var scale = GetScale(viewer);
        if (scale <= 0) return;
        // ★ scale=1 也必须走一遍：把之前缩小过的元素按「设计字号 × 1」还原。
        //   若在此提前返回，从 0.85 调回 1.0 时字号会停在缩小态。
        ApplyBlocks(viewer.Document?.Blocks, scale);
    }

    private static void ApplyBlocks(BlockCollection? blocks, double scale)
    {
        if (blocks is null) return;
        foreach (var block in blocks)
        {
            ApplyElement(block, scale);
            switch (block)
            {
                case Paragraph p:
                    ApplyInlines(p.Inlines, scale);
                    break;
                case List list:
                    foreach (var item in list.ListItems) ApplyBlocks(item.Blocks, scale);
                    break;
                case Section section:
                    ApplyBlocks(section.Blocks, scale);
                    break;
                case Table table:
                    foreach (var group in table.RowGroups)
                        foreach (var row in group.Rows)
                            foreach (var cell in row.Cells)
                                ApplyBlocks(cell.Blocks, scale);
                    break;
            }
        }
    }

    private static void ApplyInlines(InlineCollection? inlines, double scale)
    {
        if (inlines is null) return;
        foreach (var inline in inlines)
        {
            ApplyElement(inline, scale);
            // Span（含 Bold/Italic/Hyperlink/Run 之外的容器）可能再嵌一层。
            if (inline is Span span) ApplyInlines(span.Inlines, scale);
        }
    }

    /// <summary>对单个文本元素按「设计字号 × scale」重设，首次处理时捕获设计字号。</summary>
    private static void ApplyElement(TextElement e, double scale)
    {
        var design = GetDesign(e);
        if (design <= 0)
        {
            design = e.FontSize;
            if (design <= 0) return;
            SetDesign(e, design);
        }
        var target = design * scale;
        if (Math.Abs(e.FontSize - target) > 0.01) e.FontSize = target;
    }

    /// <summary>供预览 TextBlock 用的字号换算（预览基准 13）。</summary>
    public static double PreviewFontSize(double scale) => 13.0 * (scale <= 0 ? 1.0 : scale);
}
