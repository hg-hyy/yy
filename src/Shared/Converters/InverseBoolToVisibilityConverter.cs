using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;

/// <summary>
/// Returns Visible when the bool is TRUE (for user bubbles on the right).
/// Pass ConverterParameter="invert" to flip.
/// </summary>
[ValueConversion(typeof(bool), typeof(Visibility))]
public class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool bVal = value is bool b && b;
        bool invert = parameter is string s && s == "invert";

        bool show = invert ? !bVal : bVal;
        return show ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}


public class StringToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 如果字符串不为 null 且长度大于 0，返回 true
        if (value is string str)
        {
            return !string.IsNullOrWhiteSpace(str);
        }
        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}