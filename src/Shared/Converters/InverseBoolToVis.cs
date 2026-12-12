using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;

// 如果 IsPlaceholder 为 True，则返回 Collapsed
public class InverseBoolToVis : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return (bool)value ? Visibility.Collapsed : Visibility.Visible;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}