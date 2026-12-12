using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

public class GreaterThanZeroConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // GridLength.Value 是 double 类型
        if (value is double d)
        {
            return d > 0;
        }
        if (value is int i)
        {
            return i > 0;
        }
        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}