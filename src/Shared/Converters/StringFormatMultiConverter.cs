
using System;
using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;
public class StringFormatMultiConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var format = parameter?.ToString() ?? string.Empty;
        if (string.IsNullOrEmpty(format))
            return string.Empty;

        var args = new object[values.Length];
        for (int i = 0; i < values.Length; i++)
            args[i] = values[i] ?? string.Empty;

        return string.Format(culture, format, args);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
