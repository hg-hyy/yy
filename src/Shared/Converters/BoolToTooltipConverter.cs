using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

public class BoolToTooltipConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? "全部折叠" : "全部展开";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
