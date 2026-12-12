using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class StringEqualsConverter : IValueConverter
{
    public static readonly StringEqualsConverter Instance = new();
    public object Convert(object v, Type t, object p, CultureInfo c) => Equals(v?.ToString(), p?.ToString());
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => (bool)v ? p?.ToString() : Binding.DoNothing;
}
public class DoubleEqualsConverter : IValueConverter
{
    public static readonly DoubleEqualsConverter Instance = new();
    public object Convert(object v, Type t, object p, CultureInfo c) => Math.Abs((double)v - double.Parse(p.ToString())) < 0.05;
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => (bool)v ? double.Parse(p.ToString()) : Binding.DoNothing;
}


/// <summary>
/// 错误数量转换背景色：
/// 错误数 > 0 显示高危红色，0 个错误显示安全绿色或深色
/// </summary>
public class ErrorCountToBrushConverter : IValueConverter
{
    public static readonly ErrorCountToBrushConverter Instance = new();

    // 预定义的工业警示画刷（性能最优，避免重复 new）
    private static readonly SolidColorBrush DangerRedBrush = new(Color.FromRgb(239, 68, 68));    // #EF4444 危险红
    private static readonly SolidColorBrush NormalDarkBrush = new(Color.FromRgb(30, 41, 59));   // #1E293B 暗蓝灰
    private static readonly SolidColorBrush SafeGreenBrush = new(Color.FromRgb(34, 197, 94));   // #22C55E 正常绿

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int count)
        {
            if (count > 0)
                return DangerRedBrush;

            // 0 处错误时返回深色背景
            return NormalDarkBrush;
        }

        return NormalDarkBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
