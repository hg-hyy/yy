using System.Windows.Data;

namespace Shared.Converters;

public class DirectionToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        // 假设你定义了枚举：Inbound (输入), Outbound (输出)
        string direction = value?.ToString();
        return direction == "Inbound" ? System.Windows.Media.Brushes.LightGreen : System.Windows.Media.Brushes.SkyBlue;
    }
    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => null;
}