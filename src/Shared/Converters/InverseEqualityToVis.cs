using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;

public class InverseEqualityToVis : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 如果 value 等于 parameter，说明匹配成功，但我们要的是“反向”，所以隐藏
        if (value?.ToString() == parameter?.ToString())
        {
            return Visibility.Collapsed;
        }

        // 如果不相等，则显示
        return Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
