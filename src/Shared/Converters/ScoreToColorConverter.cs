using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters; // 确保命名空间正确

public class ScoreToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null) return Brushes.Black;

        // 1. 将输入转为字符串并尝试提取数字 (防止 AI 返回 "85分" 之类的干扰)
        string input = value.ToString();
        var match = Regex.Match(input, @"\d+");

        if (match.Success && double.TryParse(match.Value, out double score))
        {
            // 在转换器中替换 return 语句
            if (score < 60)
                return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444")); // 柔和红
            else if (score <= 90)
                return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3B82F6")); // 柔和蓝
            else
                return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22C55E")); // 柔和绿
        }

        return Brushes.Black; // 默认黑色
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}