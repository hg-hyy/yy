using System;
using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

/// <summary>
/// 参数格式: "status1,status2,..."  
/// 当绑定值匹配任一状态时返回 true，否则 false
/// </summary>
public class ScanStatusToEnabledConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var status = value?.ToString()?.ToLowerInvariant() ?? "";
        var allowed = parameter?.ToString()?.ToLowerInvariant().Split(',') ?? Array.Empty<string>();

        foreach (var s in allowed)
        {
            if (status == s.Trim())
                return true;
        }
        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}