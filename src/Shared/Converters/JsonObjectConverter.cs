using Newtonsoft.Json;
using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

public class JsonObjectConverter : IValueConverter
{
    // 从对象（List）转为 字符串（UI显示）
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null) return string.Empty;
        // 如果已经是字符串（比如用户正在输入），直接返回
        if (value is string s) return s;

        // 将 List 对象转为带缩进的 JSON 字符串供 UI 显示
        return JsonConvert.SerializeObject(value, Formatting.Indented);
    }

    // 从字符串（UI编辑）转回 对象（写入字典）
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is string s && !string.IsNullOrWhiteSpace(s))
        {
            try
            {
                // 将用户编辑的字符串转回 List 对象
                return JsonConvert.DeserializeObject<System.Collections.Generic.List<Core.Models.TestCaseStep>>(s);
            }
            catch
            {
                return value; // 如果格式错误，暂时返回字符串，防止崩溃
            }
        }
        return value;
    }
}

