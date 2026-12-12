using System.Windows;
using System.Windows.Media;

namespace Shared.Helpers;

public class GroupBoxHelper
{
    // 标题背景色
    public static readonly DependencyProperty HeaderBackgroundProperty = DependencyProperty.RegisterAttached(
        "HeaderBackground", typeof(Brush), typeof(GroupBoxHelper), new PropertyMetadata(new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2D2D30"))));

    public static Brush GetHeaderBackground(DependencyObject obj) => (Brush)obj.GetValue(HeaderBackgroundProperty);
    public static void SetHeaderBackground(DependencyObject obj, Brush value) => obj.SetValue(HeaderBackgroundProperty, value);

    // 选中/高亮时的边框色
    public static readonly DependencyProperty SelectedBorderBrushProperty = DependencyProperty.RegisterAttached(
        "SelectedBorderBrush", typeof(Brush), typeof(GroupBoxHelper), new PropertyMetadata(Brushes.DodgerBlue));

    public static Brush GetSelectedBorderBrush(DependencyObject obj) => (Brush)obj.GetValue(SelectedBorderBrushProperty);
    public static void SetSelectedBorderBrush(DependencyObject obj, Brush value) => obj.SetValue(SelectedBorderBrushProperty, value);

    // 是否处于选中/激活状态
    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.RegisterAttached(
        "IsSelected", typeof(bool), typeof(GroupBoxHelper), new PropertyMetadata(false));

    public static bool GetIsSelected(DependencyObject obj) => (bool)obj.GetValue(IsSelectedProperty);
    public static void SetIsSelected(DependencyObject obj, bool value) => obj.SetValue(IsSelectedProperty, value);
}
