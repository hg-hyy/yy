using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;





public class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 判断是否为空
        bool isNull = value == null;

        // 特殊处理字符串：空字符串也视为 Null
        if (value is string s) isNull = string.IsNullOrWhiteSpace(s);

        // 如果参数传了 "Inverse"，则逻辑反转（非空显示，空隐藏）
        bool isInverse = parameter?.ToString() == "Inverse";

        if (isInverse)
        {
            return isNull ? Visibility.Collapsed : Visibility.Visible;
        }

        // 默认逻辑：空显示，非空隐藏
        return isNull ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}


public class NullOrEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool isNullOrEmpty = value == null || string.IsNullOrWhiteSpace(value.ToString());
        return isNullOrEmpty ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// 反向判空显隐转换器：
/// 有内容 -> Visible (显示)
/// null 或 空字符串 -> Collapsed (隐藏)
/// </summary>
public class InverseNullOrEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 只要不是空且包含有效文本，就显示
        bool hasContent = value != null && !string.IsNullOrWhiteSpace(value.ToString());
        return hasContent ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}