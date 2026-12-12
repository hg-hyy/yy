using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class FileNameToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType,
        object parameter, CultureInfo culture)
    {
        var fileName = value?.ToString()?.ToLower() ?? "";

        if (fileName.EndsWith(".sh"))
            return Brushes.Orange;

        if (fileName.EndsWith(".ini"))
            return Brushes.LimeGreen;

        if (fileName.EndsWith(".tar.gz"))
            return Brushes.DeepSkyBlue;

        if (fileName.Contains(".tar.xz"))
            return Brushes.Gold;

        if (fileName.Contains(".env"))
            return Brushes.MediumPurple;

        return Brushes.White;
    }

    public object ConvertBack(object value, Type targetType,
        object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
