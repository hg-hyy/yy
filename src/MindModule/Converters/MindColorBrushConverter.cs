using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace MindModule.Converters;

/// <summary>
/// 颜色字符串 → Brush。
///
/// 为什么不复用 Shared 的 StringToColorConverter：它把 "Transparent" 和空字符串
/// 一律换成 <c>#64748B</c>，解析失败时又换成 <c>#1E293B</c>。
/// 这对 MindModule 是致命的——下划线形状靠 "Transparent" 做透明底，
/// 被它一替换就变成一块不透明深色，正好盖住文字，也就是用户看到的
/// 「下划线形状背景黑色、字体看不清」。边框/连线/字体色也全都被这个转换器污染。
/// 所以这里自己实现，语义严格照原值来。
/// </summary>
public class MindColorBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is Brush brush) return brush;

        string? text = value?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return Brushes.Transparent;
        if (text.Equals("Transparent", StringComparison.OrdinalIgnoreCase)) return Brushes.Transparent;

        try
        {
            var solid = new SolidColorBrush((Color)ColorConverter.ConvertFromString(text));
            solid.Freeze();
            return solid;
        }
        catch
        {
            // 认不出来的颜色就透明，绝不擅自替换成别的可见色
            return Brushes.Transparent;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is SolidColorBrush b ? b.Color.ToString() : "";
}
