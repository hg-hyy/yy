using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class StatusToColorConverter : IValueConverter
{
    public object Convert(object value,
                          Type targetType,
                          object parameter,
                          CultureInfo culture)
    {
        string status = value?.ToString()?.ToLower() ?? "";

        return status switch
        {
            "success" => new SolidColorBrush(Color.FromRgb(34, 197, 94)),
            "passed" => new SolidColorBrush(Color.FromRgb(34, 197, 94)),

            "running" => new SolidColorBrush(Color.FromRgb(59, 130, 246)),

            "warning" => new SolidColorBrush(Color.FromRgb(245, 158, 11)),

            "fail" => new SolidColorBrush(Color.FromRgb(239, 68, 68)),
            "failed" => new SolidColorBrush(Color.FromRgb(239, 68, 68)),
            "error" => new SolidColorBrush(Color.FromRgb(239, 68, 68)),

            _ => new SolidColorBrush(Color.FromRgb(107, 114, 128))
        };
    }

    public object ConvertBack(object value,
                              Type targetType,
                              object parameter,
                              CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}


public class StatusColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string status = value as string;
        if (string.IsNullOrEmpty(status)) return new SolidColorBrush(Color.FromRgb(170, 170, 170)); // 默认灰色 #AAA

        // 1. 成功状态 -> 绿色
        if (status.Contains("成功"))
            return Brushes.LightGreen;

        // 2. 失败/异常状态 -> 红色
        if (status.Contains("失败") || status.Contains("错误") || status.Contains("超时") || status.Contains("不匹配"))
            return new SolidColorBrush(Color.FromRgb(244, 67, 54)); // 红色 #F44336

        // 3. 中间状态/警告 -> 橙色
        if (status.Contains("缺失") || status.Contains("跳过"))
            return Brushes.Orange;

        // 4. 正在执行状态 -> 天蓝色
        if (status.Contains("正在") || status.Contains("清理"))
            return new SolidColorBrush(Color.FromRgb(33, 150, 243)); // 蓝色 #2196F3

        // 默认颜色
        return new SolidColorBrush(Color.FromRgb(170, 170, 170)); // #AAA
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}


public class McpStatusColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 先尝试获取字符串表示（处理枚举或字符串）
        string status = value?.ToString();

        if (string.IsNullOrEmpty(status))
            return Brushes.Gray;

        // 1. 成功/运行状态 (支持枚举名 Running 和 中文字符)
        if (status.Contains("Running") || status.Contains("成功") || status.Contains("运行"))
            return Brushes.LightGreen;

        // 2. 失败/错误状态 (支持枚举名 Error 和 中文字符)
        if (status.Contains("Error") || status.Contains("失败") || status.Contains("错误") || status.Contains("超时"))
            return new SolidColorBrush(Color.FromRgb(244, 67, 54)); // #F44336

        // 3. 正在处理/启动状态 (支持枚举名 Starting 和 中文字符)
        if (status.Contains("Starting") || status.Contains("正在") || status.Contains("启动"))
            return new SolidColorBrush(Color.FromRgb(33, 150, 243)); // #2196F3

        // 4. 警告状态
        if (status.Contains("缺失") || status.Contains("跳过"))
            return Brushes.Orange;

        // 默认颜色 (Stopped 等)
        return new SolidColorBrush(Color.FromRgb(170, 170, 170)); // #AAA
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}