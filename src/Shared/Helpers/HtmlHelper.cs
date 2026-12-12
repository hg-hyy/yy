
using System.Net;
using System.Text.RegularExpressions;

namespace Shared.Helpers;
public static class HtmlHelper
{
    public static string StripTags(string html)
    {
        if (string.IsNullOrEmpty(html)) return string.Empty;

        // 1. 处理换行：把常用的块级标签替换为换行符
        string text = Regex.Replace(html, @"<(br|p|div|li|tr)[^>]*>", "\n", RegexOptions.IgnoreCase);

        // 2. 去掉所有剩余的标签
        // < 表示匹配左尖括号
        // [^>]* 表示匹配任意不是右尖括号的字符
        // > 表示匹配右尖括号
        text = Regex.Replace(text, @"<[^>]*>", string.Empty);

        // 3. 处理 HTML 转义字符（如 &nbsp; &lt; &quot; 等）
        // WebUtility.HtmlDecode 会把 &nbsp; 变成空格，&lt; 变成 <
        text = WebUtility.HtmlDecode(text);

        // 4. 清理多余的空白行
        text = Regex.Replace(text, @"^\s+$[\r\n]*", string.Empty, RegexOptions.Multiline);

        return text.Trim();
    }
}
