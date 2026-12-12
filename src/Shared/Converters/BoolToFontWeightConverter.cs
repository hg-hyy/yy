using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;

public class BoolToFontWeightConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
        => value is true ? FontWeights.Bold : FontWeights.Normal;
    public object ConvertBack(object v, Type t, object p, CultureInfo c)
        => v is FontWeight fw && fw == FontWeights.Bold;
}


public class BoolToFontStyleConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
        => value is true ? FontStyles.Italic : FontStyles.Normal;
    public object ConvertBack(object v, Type t, object p, CultureInfo c)
        => v is FontStyle fs && fs == FontStyles.Italic;
}
