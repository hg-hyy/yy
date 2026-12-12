using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

/// <summary>
/// 将布尔值（IsFixed）转换为易读的状态文本
/// </summary>
public class FixedStatusTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool isFixed)
        {
            // 你可以根据需要调整返回的文字
            return isFixed ? "已定版 (只读)" : "进行中 (可编辑)";
        }
        return "未知状态";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 通常状态显示是单向的，不需要反向转换
        throw new NotImplementedException();
    }
}
