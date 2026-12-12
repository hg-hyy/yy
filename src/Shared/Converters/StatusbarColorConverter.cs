using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class StatusbarColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 默认颜色（防错）
        Color trueColor = Colors.Green;
        Color falseColor = Colors.Red;

        // 解析参数: 格式要求 "TrueColor|FalseColor" (例如: "#FF0000|#00FF00" 或 "Red|Blue")
        if (parameter is string paramString && paramString.Contains("|"))
        {
            var parts = paramString.Split('|');
            try
            {
                trueColor = (Color)ColorConverter.ConvertFromString(parts[0]);
                falseColor = (Color)ColorConverter.ConvertFromString(parts[1]);
            }
            catch { /* 解析失败则使用默认值 */ }
        }

        bool isTrue = value is bool b && b;
        return new SolidColorBrush(isTrue ? trueColor : falseColor);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}