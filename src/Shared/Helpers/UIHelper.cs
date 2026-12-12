using System.Windows;
using System.Windows.Media;

namespace Shared.Helpers;

// 在 Shared.Helpers 命名空间下添加
public static class UIHelper
{
    public static T FindVisualParent<T>(DependencyObject child) where T : DependencyObject
    {
        DependencyObject parentObject = VisualTreeHelper.GetParent(child);
        if (parentObject == null) return null;
        if (parentObject is T parent) return parent;
        return FindVisualParent<T>(parentObject);
    }
}
