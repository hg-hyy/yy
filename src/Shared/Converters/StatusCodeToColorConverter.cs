using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class StatusCodeToColorConverter : IValueConverter
{
    public Brush SuccessBrush { get; set; } = new SolidColorBrush(Color.FromRgb(78, 201, 176));   // 绿色
    public Brush RedirectBrush { get; set; } = new SolidColorBrush(Color.FromRgb(220, 220, 170)); // 黄色
    public Brush ClientErrorBrush { get; set; } = new SolidColorBrush(Color.FromRgb(244, 71, 71)); // 红色
    public Brush ServerErrorBrush { get; set; } = new SolidColorBrush(Color.FromRgb(197, 134, 192)); // 紫色
    public Brush DefaultBrush { get; set; } = new SolidColorBrush(Color.FromRgb(212, 212, 212)); // 默认灰

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null)
            return DefaultBrush;

        if (!int.TryParse(value.ToString(), out int statusCode))
            return DefaultBrush;

        if (statusCode >= 200 && statusCode < 300)
            return SuccessBrush;

        if (statusCode >= 300 && statusCode < 400)
            return RedirectBrush;

        if (statusCode >= 400 && statusCode < 500)
            return ClientErrorBrush;

        if (statusCode >= 500)
            return ServerErrorBrush;

        return DefaultBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}


