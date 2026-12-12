using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;

public class BooleanToGridLengthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        bool isVisible = (bool)value;
        // 如果可见，返回 250 像素（或者参数指定的像素），如果不可见，高度为 0
        return isVisible ? new GridLength(250, GridUnitType.Pixel) : new GridLength(0);
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}
