using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Core.Models;

namespace Shared.Converters;

// ── string（hex color）→ Color ───────────────────────
public class StringToColorConverter : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c)
    {
        try
        {
            var colorStr = v?.ToString();
            // 如果字符串是透明，或者为空
            if (string.IsNullOrEmpty(colorStr) || colorStr.Equals("Transparent", StringComparison.OrdinalIgnoreCase))
            {
                // 返回连线的默认颜色（例如深蓝色或灰色），而不是透明
                return (Color)ColorConverter.ConvertFromString("#64748B");
            }

            return (Color)ColorConverter.ConvertFromString(colorStr);
        }
        catch
        {
            // 发生错误时，也不要返回透明，返回一个可见色
            return (Color)ColorConverter.ConvertFromString("#1E293B");
        }
    }
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();
}


public class StringToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string colorStr = value?.ToString() ?? "#6366F1";
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(colorStr);
            return new SolidColorBrush(color);
        }
        catch
        {
            return Brushes.Transparent;
        }
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}