using System.Windows;

namespace Shared.Helpers;

public static class FocusHelper
{
    // 声明附加属性 IsFocused
    public static readonly DependencyProperty IsFocusedProperty =
        DependencyProperty.RegisterAttached(
            "IsFocused",
            typeof(bool),
            typeof(FocusHelper),
            new UIPropertyMetadata(false, OnIsFocusedChanged));

    public static bool GetIsFocused(DependencyObject obj)
    {
        return (bool)obj.GetValue(IsFocusedProperty);
    }

    public static void SetIsFocused(DependencyObject obj, bool value)
    {
        obj.SetValue(IsFocusedProperty, value);
    }

    private static void OnIsFocusedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var element = d as FrameworkElement;
        if (element == null) return;

        if ((bool)e.NewValue)
        {
            // 关键逻辑：当属性设为 True 时，强制控件获取焦点
            element.Loaded += (s, args) =>
            {
                element.Focus();
                // 如果是 TextBox，顺便把光标移到最后
                if (element is System.Windows.Controls.TextBox tb)
                {
                    tb.SelectAll();
                }
            };

            // 如果已经 Loaded，直接 Focus
            if (element.IsLoaded)
            {
                element.Focus();
            }
        }
    }
}

