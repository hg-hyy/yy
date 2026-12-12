using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

public class LogMessageConverter : IValueConverter
{

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string text || string.IsNullOrEmpty(text)) return "";

        var lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        string param = parameter?.ToString();

        if (param == "FirstLine")
        {
            // 如果有换行，返回第一行
            if (lines.Length > 1) return lines[0];
            // 如果没换行但太长，返回前100个字符加省略号
            if (text.Length > 200) return text.Substring(0, 200) + "... (长文本已折叠)";
            return text;
        }

        if (param == "RemainingLines")
        {
            // 如果有换行，返回除第一行外的部分
            if (lines.Length > 1)
            {
                return string.Join(Environment.NewLine, lines.Skip(1)).TrimStart('\r', '\n');
            }
            // 如果没换行但因为长度折叠，内容区返回全文
            return text;
        }

        return text;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}