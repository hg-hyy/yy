using Core.Models;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;


namespace Shared.Converters;

public class LogSourceToChineseConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is LogSource source)
        {
            return source switch
            {
                LogSource.All => "全部来源",
                LogSource.Build => "生成",
                LogSource.Test => "测试",
                LogSource.Debug => "调试",
                LogSource.Config => "配置",
                LogSource.System => "系统",
                _ => value.ToString()
            };
        }
        return value;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

public class EnumDescriptionConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value == null) return string.Empty;

        var field = value.GetType().GetField(value.ToString());
        if (field == null) return value.ToString();

        var attributes = (DescriptionAttribute[])field.GetCustomAttributes(typeof(DescriptionAttribute), false);
        return attributes.Length > 0 ? attributes[0].Description : value.ToString();
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value;
    }
}
