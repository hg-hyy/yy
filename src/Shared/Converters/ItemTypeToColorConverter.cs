using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using Core.Models;

namespace Shared.Converters;

public class ItemTypeToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is ExplorerItemType type)
        {
            return type switch
            {
                ExplorerItemType.Folder => new SolidColorBrush(Color.FromRgb(0xD1, 0x9A, 0x66)),
                ExplorerItemType.File => new SolidColorBrush(Color.FromRgb(0x56, 0x9C, 0xD6)),
                _ => Brushes.Gray
            };
        }
        return Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}