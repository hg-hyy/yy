using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;





public class BoolToColorConverter : IValueConverter
{
    // 1. 预先创建并冻结 (Freeze) 颜色对象，避免重复创建
    private static readonly SolidColorBrush DirtyBrush = CreateBrush("#f00d0d"); // 红色
    private static readonly SolidColorBrush CleanBrush = CreateBrush("#0099CC"); // 默认金黄色

    private static SolidColorBrush CreateBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze(); // 必须冻结，提升性能且防止多线程访问冲突
        return brush;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 2. 简洁的逻辑判断
        // 如果值为 true，返回红色；否则（包括 null 或 false）返回默认色
        bool isDirty = value is bool b && b;
        return isDirty ? DirtyBrush : CleanBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}




