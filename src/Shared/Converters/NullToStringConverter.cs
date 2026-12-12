namespace Shared.Converters;

using System;
using System.Globalization;
using System.Windows.Data;

public class NullToStringConverter : IValueConverter
{
    public string NullValue { get; set; } = "";

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value ?? NullValue;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value;
    }
}
