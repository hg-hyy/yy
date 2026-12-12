using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Core.Enums;
using Core.Models;


namespace Shared.Converters;

public class ProtocolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not ApiProtocol currentProtocol || parameter == null) return Visibility.Collapsed;

        // 参数支持逗号列表（"HTTP,ProtocolKit"）：同一块 UI 想服务多种协议时不必再各写一个触发器
        foreach (var token in parameter.ToString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse(token, out ApiProtocol target) && currentProtocol == target) return Visibility.Visible;
        }
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
