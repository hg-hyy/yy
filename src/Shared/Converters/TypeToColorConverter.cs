using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using Core.Models;

namespace Shared.Converters;

public class OsToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 发布主机用蓝色，采集主机用紫色
        if (value is HostOs hostOs)
        {
            var t = value switch
            {
                HostOs.Kylin => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981")),
                HostOs.Euler => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#492d22")),
                HostOs.Win => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#002fa7")),
                _ => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")) // 默认灰色
            };
            return t;
        }
        return Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
public class TypeToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 发布主机用蓝色，采集主机用紫色
        if (value is HostType type)
        {
            return type == HostType.Publish
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#007ACC"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#68217A"));
        }
        return Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class TagToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 发布主机用蓝色，采集主机用紫色
        if (value is HostTag tag)
        {

            var t = value switch
            {
                HostTag.Develop => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981")),
                HostTag.Test => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#492d22")),
                HostTag.Stability => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#002fa7")),
                _ => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")) // 默认灰色
            };
            return t;
        }
        return Brushes.Gray;

    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

