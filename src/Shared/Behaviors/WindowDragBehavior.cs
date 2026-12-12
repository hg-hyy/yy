
using System.Windows;
using System.Windows.Input;


namespace Shared.Behaviors;
public static class WindowDragBehavior
{
    public static readonly DependencyProperty EnableDragProperty =
        DependencyProperty.RegisterAttached(
            "EnableDrag",
            typeof(bool),
            typeof(WindowDragBehavior),
            new PropertyMetadata(false, OnEnableDragChanged));

    public static bool GetEnableDrag(DependencyObject obj) => (bool)obj.GetValue(EnableDragProperty);
    public static void SetEnableDrag(DependencyObject obj, bool value) => obj.SetValue(EnableDragProperty, value);

    private static void OnEnableDragChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement element)
        {
            if ((bool)e.NewValue)
                element.MouseDown += Element_MouseDown;
            else
                element.MouseDown -= Element_MouseDown;
        }
    }

    private static void Element_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        // 找到该元素所属的 Window
        var window = Window.GetWindow(sender as DependencyObject);
        if (window == null) return;

        // ★ 防御性校验（否则 DragMove 会抛 InvalidOperationException，未捕获即崩程序）：
        //   1) 主键必须仍处于按下状态 —— WebView2 等 HwndHost 会抢走鼠标捕获，
        //      导致进入本回调时按键状态已不是 Pressed；
        //   2) 窗口未激活时先激活，否则 DragMove 也会失败。
        if (Mouse.LeftButton != MouseButtonState.Pressed) return;
        if (!window.IsActive)
        {
            try { window.Activate(); } catch { /* 激活失败不致命，下面仍尝试拖拽 */ }
        }

        try
        {
            window.DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标状态在拖拽开始时已变化（快速点击 / 焦点切换）—— 忽略本次拖拽即可
        }
        catch (Exception)
        {
            // 任何其他异常都不允许冒泡成未处理异常导致进程崩溃
        }
    }
}
