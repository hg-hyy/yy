
using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

/// <summary>
/// 将数值转换为阈值级别字符串，用于进度条颜色切换
/// </summary>
public class ThresholdConverter : IValueConverter
{
    public static readonly ThresholdConverter Instance = new();

    public double WarningThreshold { get; set; } = 70;
    public double DangerThreshold { get; set; } = 90;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double numValue)
        {
            if (value is int intValue)
                numValue = intValue;
            else
                return "Normal";
        }

        if (numValue >= DangerThreshold)
            return "Danger";
        if (numValue >= WarningThreshold)
            return "Warning";
        return "Normal";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

