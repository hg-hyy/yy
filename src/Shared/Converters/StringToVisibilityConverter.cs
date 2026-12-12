using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;




public class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null || parameter == null)
            return Visibility.Collapsed;

        string input = value.ToString().Trim();
        string target = parameter.ToString().Trim();

        // 使用忽略大小写的比较
        bool isMatch = string.Equals(input, target, StringComparison.OrdinalIgnoreCase);

        return isMatch ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}




