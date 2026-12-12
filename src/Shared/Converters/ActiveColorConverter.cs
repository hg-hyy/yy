using System.Drawing;
using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

public class ActiveColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return (bool)value ? Brushes.White : Brushes.Gray;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => null;
}