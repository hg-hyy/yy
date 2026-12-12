// Converters/MethodToColorConverter.cs
using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

// 必须确保实现了 IValueConverter
public class MethodToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string method = value?.ToString()?.ToUpper() ?? "GET";

        // 返回 SolidColorBrush 类型
        return method switch
        {
            "GET" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22C55E")),    // 绿
            "POST" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EAB308")),   // 黄
            "PUT" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3B82F6")),    // 蓝
            "DELETE" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444")), // 红
            "PUBLISH" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8B5CF6")),// 紫
            _ => Brushes.White
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}