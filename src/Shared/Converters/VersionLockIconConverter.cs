using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters;

public class VersionLockIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool isFixed)
        {
            // \uea75 是 Codicon 中的 'lock' 图标
            // \uea73 是 Codicon 中的 'edit' 图标 (或用 \ueb60 'record-keys')
            return isFixed ? "\uea75" : "\uea73";
        }
        return "\uea73"; // 默认返回编辑图标
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}

