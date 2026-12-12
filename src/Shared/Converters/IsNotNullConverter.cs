using System.Globalization;
using System.IO;
using System.Windows.Data;

namespace Shared.Converters;

public class IsNotNullConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 如果 value 不为 null，返回 true，否则返回 false
        return value != null;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

public class IsPhysicalFolderConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 只有当路径不为空，且是一个文件夹时，才允许新建
        if (value is string path && !string.IsNullOrWhiteSpace(path))
        {
            // 进一步检查物理磁盘上是否存在该目录（可选）
            return Directory.Exists(path);
        }
        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}