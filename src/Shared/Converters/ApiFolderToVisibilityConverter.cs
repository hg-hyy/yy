using System.Globalization;
using System.Windows;
using System.Windows.Data;


namespace Shared.Converters;
public class ApiFolderToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int step)
        {
            // 9: Http, 10: Mqtt, 11: Websocket
            if (step == 9 || step == 10 || step == 11)
                return Visibility.Visible;
        }
        return Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => null;
}