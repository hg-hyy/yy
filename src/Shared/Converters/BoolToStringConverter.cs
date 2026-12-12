using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;



public class BoolToStringConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool v = value is bool b && b;

        // 参数格式：
        // TrueText|FalseText
        // 例如：已连接|未连接

        if (parameter is string str && str.Contains("|"))
        {
            var arr = str.Split('|');

            string trueText = arr.Length > 0 ? arr[0] : "True";
            string falseText = arr.Length > 1 ? arr[1] : "False";

            return v ? trueText : falseText;
        }

        return v ? "True" : "False";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}




/// <summary>
/// 将编辑布尔状态转换为说明文字
/// </summary>
public class BoolToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool isEditing && isEditing)
        {
            return "✏️ Markdown 源码编辑中";
        }
        return "👁️ Markdown 预览模式";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}



/// <summary>
/// 控制切换编辑/预览按钮上的文本
/// </summary>
public class BoolToEditTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool isEditing && isEditing)
        {
            return "👁️ 退出编辑";
        }
        return "✏️ 编辑";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}