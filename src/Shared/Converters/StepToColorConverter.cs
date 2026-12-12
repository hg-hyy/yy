using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class StepToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 获取当前的步骤值 (1, 2, 3, 4, 5)
        string step = value?.ToString();

        return step switch
        {
            "9" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F43F5E")), // 需求：玫瑰红
            "10" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0EA5E9")), // 方案：天蓝
            "11" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981")), // 用例：翡翠绿
            "4" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6366F1")), // 调试：靛青
            "5" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8B5CF6")), // 报告：紫罗兰
            _ => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6366F1"))   // 默认
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => null;
}
