using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace MindModule.Converters;

/// <summary>bool → FontStyle（斜体开关）。</summary>
public class BoolToFontStyleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? FontStyles.Italic : FontStyles.Normal;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is FontStyle fs && fs == FontStyles.Italic;
}
