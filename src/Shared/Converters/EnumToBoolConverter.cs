using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;

public class EnumToBoolConverter : IValueConverter
{
    // 从 ViewModel (Enum) 到 View (bool)
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null || parameter == null)
            return false;

        string enumValue = value.ToString();
        string targetValue = parameter.ToString();

        // 忽略大小写比较字符串是否相等
        return enumValue.Equals(targetValue, StringComparison.InvariantCultureIgnoreCase);
    }

    // 从 View (bool) 到 ViewModel (Enum)
    // 注意：如果是用于 MenuItem 的勾选显示，通常不需要 ConvertBack
    // 如果是用于 RadioButton 的双向绑定，则需要这个
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null || parameter == null || (bool)value == false)
            return Binding.DoNothing;

        try
        {
            // 将参数字符串转换回对应的 Enum 类型
            return Enum.Parse(targetType, parameter.ToString());
        }
        catch
        {
            return Binding.DoNothing;
        }
    }
}

public class EnumToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null || parameter == null)
            return Visibility.Collapsed;

        // 获取当前枚举的字符串形式
        string checkValue = value.ToString();

        // 获取参数字符串（例如 "TestScenario,TestFlow"）
        string targetValue = parameter.ToString();

        // 如果参数包含逗号，说明是多值匹配
        if (targetValue.Contains(","))
        {
            // 拆分并检查是否包含当前枚举值
            var parts = targetValue.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                if (checkValue.Equals(part.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return Visibility.Visible;
                }
            }
            return Visibility.Collapsed;
        }

        // 如果没有逗号，则进行单值匹配
        return checkValue.Equals(targetValue.Trim(), StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}


public class InverseEnumToVisibilityConverter : IValueConverter
{
    /// <summary>
    /// 当枚举值 匹配 参数时，返回 Collapsed；不匹配时返回 Visible
    /// </summary>
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null || parameter == null)
            return Visibility.Visible; // 默认显示

        string currentState = value.ToString();
        string targetStates = parameter.ToString();

        // 拆分参数（支持多值判断）
        var forbiddenList = targetStates.Split(',')
                                        .Select(s => s.Trim());

        // 检查当前状态是否在“禁止显示”的列表中
        bool isMatch = forbiddenList.Any(s => s.Equals(currentState, StringComparison.OrdinalIgnoreCase));

        // 匹配则隐藏，不匹配则显示
        return isMatch ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

