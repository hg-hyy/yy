using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;

// 比较多个绑定值是否相等
public class EqualityToBooleanConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] == null || values[1] == null) return false;

        // 比较第一个值（CurrentStep）和第二个值（Tag）
        return values[0].ToString() == values[1].ToString();
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}



public class EqualityToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null || parameter == null) return false;
        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 当 RadioButton 被勾选时（value 为 true），将 parameter 解析回对应的目标类型并返回
        if (value is bool isChecked && isChecked && parameter != null)
        {
            if (targetType == typeof(int) && int.TryParse(parameter.ToString(), out int intVal))
            {
                return intVal;
            }

            if (targetType.IsEnum)
            {
                return Enum.Parse(targetType, parameter.ToString()!);
            }

            return parameter;
        }

        // 如果单选框取消选中，不做任何更新
        return Binding.DoNothing;
    }
}
