using Core.Enums;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class MessageTypeToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            MessageBoxType.Info => new SolidColorBrush(Color.FromRgb(33, 150, 243)),
            MessageBoxType.Success => new SolidColorBrush(Color.FromRgb(76, 175, 80)),
            MessageBoxType.Warning => new SolidColorBrush(Color.FromRgb(255, 152, 0)),
            MessageBoxType.Error => new SolidColorBrush(Color.FromRgb(244, 67, 54)),
            _ => Brushes.Gray
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
