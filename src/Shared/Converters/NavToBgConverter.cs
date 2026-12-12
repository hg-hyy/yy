using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class NavToBgConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null || parameter == null)
            return Brushes.Transparent;

        // 比较当前选中的 Nav 名称与按钮传入的参数名
        // 例如：value="Workspace", parameter="Workspace"
        bool isActive = value.ToString().Equals(parameter.ToString(), StringComparison.OrdinalIgnoreCase);

        if (isActive)
        {
            // 返回激活时的深蓝色/紫色背景 (#2D2D4A)
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2D2D4A"));
        }

        return Brushes.Transparent;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}