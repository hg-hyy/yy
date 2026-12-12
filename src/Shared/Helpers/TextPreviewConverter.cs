using System;
using System.Globalization;
using System.Text;
using System.Windows.Data;

namespace Shared.Helpers;

/// <summary>
/// 把消息内容压成「导航条 tooltip / 提问列表」用的一行预览。
/// ★ 空白压缩 + 截断（默认 120 字符）——长提问在 tooltip 里全文显示既难读也费渲染。
/// </summary>
public class TextPreviewConverter : IValueConverter
{
    public int MaxLength { get; set; } = 120;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // ★ 2026-11-14：XAML 的 ConverterParameter 是**字符串**（ConverterParameter="60"
        //   传进来的是 "60" 不是 int）——旧写法只认 int，参数被静默忽略，
        //   tooltip 与列表都用同一个 120 长度，短预览形同虚设。
        var length = parameter switch
        {
            int n when n > 0 => n,
            string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                           && parsed > 0 => parsed,
            _ => MaxLength
        };

        var text = value as string;
        if (string.IsNullOrWhiteSpace(text)) return "(空)";

        var sb = new StringBuilder(text.Length);
        bool lastWasSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && sb.Length > 0) sb.Append(' ');
                lastWasSpace = true;
                continue;
            }
            sb.Append(ch);
            lastWasSpace = false;
            if (sb.Length >= length + 1) break;
        }

        var normalized = sb.ToString().TrimEnd();
        return normalized.Length <= length ? normalized : normalized[..length] + "…";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
