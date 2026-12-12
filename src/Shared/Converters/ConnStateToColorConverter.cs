using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using Core.Enums;
using Core.Models;

namespace Shared.Converters;

public class ConnStateToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is ConnectionState state)
        {
            return state switch
            {
                // 已连接：绿色
                ConnectionState.Connected => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22C55E")),

                // 连接中：黄色/橙色
                ConnectionState.Connecting => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EAB308")),

                // 未连接/断开：红色
                ConnectionState.Disconnected => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444")),

                _ => Brushes.Gray
            };
        }

        return Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}