using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class NavToForegroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null || parameter == null)
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")); // 默认灰蓝

        // 比较当前导航项名与参数名
        bool isActive = value.ToString().Equals(parameter.ToString(), StringComparison.OrdinalIgnoreCase);

        if (isActive)
        {
            // 激活状态：纯白色
            return Brushes.White;
        }

        // 非激活状态：深灰蓝色 (#94A3B8)
        return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8"));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}