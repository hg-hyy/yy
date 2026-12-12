using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace GitModule.Views;

/// <summary>字符串为空 → Visible（用于输入框占位提示）。</summary>
public sealed class EmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.IsNullOrEmpty(value as string) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>bool → 页签选中标记（true 得到 "active"，供 Style 的 DataTrigger 比较）。</summary>
public sealed class BooleanToTabTagConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "active" : "inactive";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
