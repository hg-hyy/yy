using System;
using System.Globalization;
using System.Windows.Data;

namespace Shared.Converters
{
    /// <summary>
    /// 根据定版状态 (bool) 返回对应的 Codicon 图标编码
    /// </summary>
    public class VersionStatusToIconConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is bool isFixed)
            {
                // \uea75 是锁 (Lock), \ueab2 是解锁 (Edit/Unlock)
                return isFixed ? "\uea75" : "\ueab2";
            }
            return "\uea83"; // 默认返回文件夹图标
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }

    /// <summary>
    /// 根据定版状态 (bool) 返回按钮显示的文字
    /// </summary>
    public class VersionStatusToTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is bool isFixed)
            {
                return isFixed ? "解除定版" : "确认定版";
            }
            return "定版";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
}