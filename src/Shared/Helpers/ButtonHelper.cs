
using System.Windows;
using System.Windows.Media;

namespace Shared.Helpers;

public  class ButtonHelper
{
    // 普通状态图标 (Codicon 字符码)
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached(
        "Icon", typeof(string), typeof(ButtonHelper), new PropertyMetadata("\uea83")); // 默认图标

    public static string GetIcon(DependencyObject obj) => (string)obj.GetValue(IconProperty);
    public static void SetIcon(DependencyObject obj, string value) => obj.SetValue(IconProperty, value);

    // 忙碌状态图标
    public static readonly DependencyProperty BusyIconProperty = DependencyProperty.RegisterAttached(
        "BusyIcon", typeof(string), typeof(ButtonHelper), new PropertyMetadata("\uea81"));

    public static string GetBusyIcon(DependencyObject obj) => (string)obj.GetValue(BusyIconProperty);
    public static void SetBusyIcon(DependencyObject obj, string value) => obj.SetValue(BusyIconProperty, value);

    // 忙碌状态背景色
    public static readonly DependencyProperty BusyBackgroundProperty = DependencyProperty.RegisterAttached(
        "BusyBackground", typeof(Brush), typeof(ButtonHelper), new PropertyMetadata(Brushes.Red));

    public static Brush GetBusyBackground(DependencyObject obj) => (Brush)obj.GetValue(BusyBackgroundProperty);
    public static void SetBusyBackground(DependencyObject obj, Brush value) => obj.SetValue(BusyBackgroundProperty, value);

    // 普通文字
    public static readonly DependencyProperty NormalTextProperty = DependencyProperty.RegisterAttached(
        "NormalText", typeof(string), typeof(ButtonHelper), new PropertyMetadata("开始"));

    public static readonly DependencyProperty TextSizeProperty = DependencyProperty.RegisterAttached(
          "TextSize", typeof(double), typeof(ButtonHelper), new PropertyMetadata(12.0)); // 默认值设为 double

    public static double GetTextSize(DependencyObject obj) => (double)obj.GetValue(TextSizeProperty);
    public static void SetTextSize(DependencyObject obj, double value) => obj.SetValue(TextSizeProperty, value);

    public static readonly DependencyProperty IconSizeProperty = DependencyProperty.RegisterAttached(
            "IconSize", typeof(double), typeof(ButtonHelper), new PropertyMetadata(12.0));

    public static double GetIconSize(DependencyObject obj) => (double)obj.GetValue(IconSizeProperty);
    public static void SetIconSize(DependencyObject obj, double value) => obj.SetValue(IconSizeProperty, value);

    public static string GetNormalText(DependencyObject obj) => (string)obj.GetValue(NormalTextProperty);
    public static void SetNormalText(DependencyObject obj, string value) => obj.SetValue(NormalTextProperty, value);

    // 忙碌文字
    public static readonly DependencyProperty BusyTextProperty = DependencyProperty.RegisterAttached(
        "BusyText", typeof(string), typeof(ButtonHelper), new PropertyMetadata("进行中"));

    public static string GetBusyText(DependencyObject obj) => (string)obj.GetValue(BusyTextProperty);
    public static void SetBusyText(DependencyObject obj, string value) => obj.SetValue(BusyTextProperty, value);
}

