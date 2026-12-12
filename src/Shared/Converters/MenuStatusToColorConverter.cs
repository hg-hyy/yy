using Core.Enums;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

/// <summary>
/// MenuTestStatus → 耗时文字颜色
/// </summary>

public class MenuStatusToColorConverter : IValueConverter
{
    private static readonly SolidColorBrush Excellent = new(Color.FromRgb(0x10, 0xB9, 0x81)); // green
    private static readonly SolidColorBrush Pass = new(Color.FromRgb(0xF5, 0x9E, 0x0B)); // amber
    private static readonly SolidColorBrush Slow = new(Color.FromRgb(0xEF, 0x44, 0x44)); // red
    private static readonly SolidColorBrush Muted = new(Color.FromRgb(0x47, 0x55, 0x69)); // gray
    private static readonly SolidColorBrush Running = new(Color.FromRgb(0x63, 0x66, 0xF1)); // indigo

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is MenuTestStatus status)
        {
            return status switch
            {
                MenuTestStatus.Running => Running,
                MenuTestStatus.Failed => Slow,
                MenuTestStatus.Passed => Excellent, // further refinement done in LoadTimeDisplay
                _ => Muted
            };
        }
        return Muted;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();

}