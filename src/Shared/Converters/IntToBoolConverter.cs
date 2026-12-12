using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

public class IntToBoolConverter : IValueConverter
{
    /// <summary>
    /// 当输入值 > 0 时返回 true，否则返回 false
    /// </summary>
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int intValue)
        {
            return intValue > 0;
        }
        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}