using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class StepNumberToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int step)
        {
            return step switch
            {
                9 => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3280FC")), // Http 蓝
                10 => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FF9D00")), // Mqtt 橙
                12 => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4EC9B0")), // Scenario 绿
                _ => new SolidColorBrush(Colors.Transparent)
            };
        }
        return new SolidColorBrush(Colors.Transparent);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => null;
}
