using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;

public class NotNullToVisibilityConverter : IValueConverter
{
    /// <summary>
    /// 当对象不为 null 时返回 Visible，否则返回 Collapsed
    /// </summary>
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 如果 parameter 传入了 "Inverse"，则逻辑反转
        bool isInverse = parameter as string == "Inverse";

        bool isNotNull = value != null;

        // 如果是字符串，额外判断是否为空字符串
        if (value is string str)
        {
            isNotNull = !string.IsNullOrWhiteSpace(str);
        }

        if (isInverse)
        {
            return isNotNull ? Visibility.Collapsed : Visibility.Visible;
        }

        return isNotNull ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
