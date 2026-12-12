using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class CountToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int count && count > 0)
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A599E9")); // 有选中时的颜色
        return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#475569")); // 0 选中时的颜色
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}
