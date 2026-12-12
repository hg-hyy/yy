using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class LogForegroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null) return Brushes.Gray;

        string text = value.ToString();
        string textLower = text.ToLower().Trim();

        // 1. 提取所有中括号 [] 内部的内容并合并
        // 使用 Matches 获取所有匹配项，例如 [主页面] [断言失败] 会提取出 "主页面" 和 "断言失败"
        var matches = System.Text.RegularExpressions.Regex.Matches(text, @"\[(.*?)\]");

        // 将所有括号内的文字连在一起，中间加空格，例如变成 "主页面 断言失败"
        string allBracketsContent = string.Join(" ", matches.Cast<System.Text.RegularExpressions.Match>()
                                                           .Select(m => m.Groups[1].Value.ToLower()));

        // --- 核心逻辑切换 ---
        // 如果有括号，目标是所有括号内容的合集；如果没有括号，则匹配全句
        string targetForStatus = string.IsNullOrEmpty(allBracketsContent) ? textLower : allBracketsContent;

        // 2. 判断 BLOCKED (优先级最高)
        if (targetForStatus.Contains("blocked") || textLower.Contains("blocked"))
        {
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F00D0D"));
        }

        // 3. 判断失败/错误关键词 (红色)
        var errorKeywords = new[] {
            "失败", "异常", "fail", "error", "exception", "无法", "尚未",
            "不存在", "✗", "超时", "timeout", "拒绝", "错误"
        };

        if (errorKeywords.Any(k => targetForStatus.Contains(k)))
        {
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444"));
        }

        // 4. 判断成功关键词 (翠绿色)
        var successKeywords = new[] {
            "passed", "success", "finish", "✓", "通过", "成功",
            "已导航", "已切换", "已达到", "已处于", "已保存", "已就绪", "已完成", "就绪", "完成"
        };

        if (successKeywords.Any(k => targetForStatus.Contains(k)))
        {
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"));
        }

        // 5. 默认颜色：淡灰色
        return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#BBBBBB"));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}