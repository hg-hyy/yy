using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;


// ── 非空字符串 → Visibility ──────────────────────────
public class NotEmptyToVisConverter : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c)
        => !string.IsNullOrEmpty(v?.ToString()) ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();
}


/// <summary>字符串非空 → Visible，空 → Collapsed（用于阈值错误提示）</summary>
public class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) =>
        !string.IsNullOrEmpty(value as string)
            ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type t, object p, CultureInfo c) =>
        throw new NotSupportedException();
}


/// <summary>
/// 字符串不为空则返回 True，为空则返回 False
/// 用于控制 Visibility 或 Trigger 的 Condition
/// </summary>
public class StringNullOrEmptyToFalseConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 如果 value 是 string 且不为空，返回 true
        if (value is string str)
        {
            return !string.IsNullOrWhiteSpace(str);
        }

        // 如果是 null，返回 false
        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return DependencyProperty.UnsetValue;
    }
}
