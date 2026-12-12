
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;

/// <summary>
/// 当 Status 为 "进行中" 时显示（用于停止按钮）
/// </summary>
public class RunningToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var status = value as string;
        return status == "扫描中" ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>
/// 当 Status 为 "已停止" 或 "已暂停" 时显示（用于继续按钮）
/// </summary>
public class StoppedToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var status = value as string;
        return status is "已停止" or "已暂停" ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}