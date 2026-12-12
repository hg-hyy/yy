using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

public class IntMinusOneConverter : IValueConverter
{
    // 从 Model 到 UI (1 -> 0)
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int intValue)
        {
            return intValue - 1;
        }
        return 0;
    }

    // 从 UI 到 Model (0 -> 1)
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int intValue)
        {
            return intValue + 1;
        }
        return 1;
    }
}