using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

/// <summary>
/// 脏数据颜色转换器：true -> 金黄色 (#FFCC00), false -> 深灰色 (#858585)
/// </summary>
public class DirtyColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool isDirty && isDirty)
        {
            // 当有未保存的修改时，返回 VS Code 标志性的告警黄
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFCC00"));
        }

        // 默认返回未激活的灰色
        return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#858585"));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}