
using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class BoolToBrushConverter : IValueConverter
{
    // 默认颜色（符合你 UI 风格的 Tailwind 色系）
    private static readonly SolidColorBrush DefaultTrueBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22C55E")); // 绿色
    private static readonly SolidColorBrush DefaultFalseBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444")); // 红色

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool b = value is bool && (bool)value;

        // 如果传了 Parameter，格式如: "#TrueHex|#FalseHex"
        if (parameter is string paramStr && paramStr.Contains("|"))
        {
            try
            {
                var parts = paramStr.Split('|');
                var brushConverter = new BrushConverter();
                if (b)
                    return (Brush)brushConverter.ConvertFromString(parts[0]);
                else
                    return (Brush)brushConverter.ConvertFromString(parts[1]);
            }
            catch
            {
                // 解析失败则跳过，使用默认值
            }
        }

        return b ? DefaultTrueBrush : DefaultFalseBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

