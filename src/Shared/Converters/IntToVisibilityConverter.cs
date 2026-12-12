using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Shared.Converters;


// ConverterParameter=1 表示 SelectedTabIndex==1 时显示（输出Tab）
public class IntToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int index && parameter is string param
            && int.TryParse(param, out int target))
            return index == target ? Visibility.Visible : Visibility.Collapsed;
        return Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}


// 1. 整数转可见性：用于“发现的主机 > 0 时才显示导入按钮”
public class IntToVisConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int count && count > 0)
            return Visibility.Visible;

        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}


public class IntEqualsConverter : IValueConverter
{
    public static readonly IntEqualsConverter Instance = new();
    public object Convert(object v, Type t, object p, CultureInfo c) => v is int val && p != null && val == int.Parse(p.ToString()!);
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => (bool)v && p != null ? int.Parse(p.ToString()!) : Binding.DoNothing;
}

public class IntEqualsToVisConverter : IValueConverter
{
    public static readonly IntEqualsToVisConverter Instance = new();
    public object Convert(object v, Type t, object p, CultureInfo c) => v is int val && p != null && val == int.Parse(p.ToString()!) ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();
}

public class StringEqualsToVisConverter : IValueConverter
{
    public static readonly StringEqualsToVisConverter Instance = new();
    public object Convert(object v, Type t, object p, CultureInfo c) => Equals(v?.ToString(), p?.ToString()) ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();
}


/// <summary>
/// 字符串反向匹配转显隐：value != parameter 时显示 Visible，相等时隐藏 Collapsed
/// </summary>
public class InverseStringEqualsToVisConverter : IValueConverter
{
    public static readonly InverseStringEqualsToVisConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool isMatch = Equals(value?.ToString(), parameter?.ToString());
        // 如果是 Project 则隐藏，其他一切类型 (HigherLevel, Location, DocType, Page) 全部显示！
        return isMatch ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}