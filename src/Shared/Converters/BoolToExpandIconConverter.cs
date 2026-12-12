using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

public class BoolToExpandIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 获取参数字符串
        string paramString = parameter as string;
        if (string.IsNullOrEmpty(paramString) || !paramString.Contains("|"))
        {
            // 如果没传参数，返回一个默认值
            return value is true ? "\ueac5" : "\uebb6";
        }

        // 拆分参数: [0] 是 True 时的值, [1] 是 False 时的值
        var parts = paramString.Split('|');
        bool isTrue = value is bool b && b;

        return isTrue ? parts[0] : parts[1];
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
