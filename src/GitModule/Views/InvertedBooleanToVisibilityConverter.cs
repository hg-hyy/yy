using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace GitModule.Views;

/// <summary>布尔值反转的可见性转换（true→Collapsed，false→Visible）。</summary>
public sealed class InvertedBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility.Collapsed;
}
