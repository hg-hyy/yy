using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Core.Enums;
using Core.Models;

namespace Shared.Converters;

// 将测试状态转换为可见性（例如：只有成功才显示图标）
public class StatusToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is TestCaseStatus status && parameter != null)
        {
            // 如果状态匹配参数（如 "Passed"），则显示
            return status.ToString() == parameter.ToString() ? Visibility.Visible : Visibility.Collapsed;
        }
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => null;
}