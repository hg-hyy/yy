using SoSModule.Services;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SoSModule.Controls;

/// <summary>
/// 一行 diff 文本。有行内分段（词级 diff 算出来的）就分段上色，
/// 没有就整行一个 Run —— 这样 Same 行和未配对的行都能走同一条渲染路径。
///
/// 为什么做成控件而不是在 DataTemplate 里堆 Run：WPF 的 TextBlock.Inlines
/// 不能直接绑集合，模板里写死几个 Run 又没法接受可变段数。
/// 颜色仍然由 DiffLine 给（铁律 19：内联样式里必须显式给 Foreground）。
/// </summary>
public class DiffTextBlock : TextBlock
{
    private static readonly Dictionary<string, SolidColorBrush> Cache = new();

    public static readonly DependencyProperty LineProperty = DependencyProperty.Register(
        nameof(Line),
        typeof(DiffLine),
        typeof(DiffTextBlock),
        new PropertyMetadata(null, OnLineChanged));

    public DiffLine? Line
    {
        get => (DiffLine?)GetValue(LineProperty);
        set => SetValue(LineProperty, value);
    }

    private static void OnLineChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((DiffTextBlock)d).Rebuild();

    /// <summary>按字符串颜色取刷子；刷子冻结后只读，跨行复用不会踩线程检查</summary>
    private static SolidColorBrush Brush(string hex)
    {
        if (Cache.TryGetValue(hex, out var cached))
            return cached;

        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        Cache[hex] = brush;
        return brush;
    }

    private void Rebuild()
    {
        Inlines.Clear();

        var line = Line;
        if (line is null)
            return;

        var normal = Brush(line.Foreground);

        var segs = line.Segments;
        if (segs is null || segs.Count == 0)
        {
            Inlines.Add(new Run(line.Text) { Foreground = normal });
            return;
        }

        var emphasisFg = Brush(line.EmphasisForeground);
        var emphasisBg = Brush(line.EmphasisBackground);

        foreach (var seg in segs)
        {
            Inlines.Add(seg.Emphasis
                ? new Run(seg.Text) { Foreground = emphasisFg, Background = emphasisBg }
                : new Run(seg.Text) { Foreground = normal });
        }
    }
}
