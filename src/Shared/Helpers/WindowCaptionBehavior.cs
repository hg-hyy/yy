using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Shared.Helpers;

/// <summary>
/// 把弹窗的「系统标题栏」染成与主窗口一致的紫色（主窗口 <c>titleBar.background</c>，默认 #77348B）。
///
/// 背景：主窗口用 WindowStyle=None + 自绘标题栏，所以是紫色；
///       而普通弹窗（PlcAssignmentDialog / TerminalStripDialog / IoListConfirmDialog 等）
///       还是系统标题栏 —— 深色应用里一条惨白/灰的标题栏非常突兀，用户要求统一成紫色。
///
/// 做法：Win11 (build 22000+) 用 DWM 的 DWMWA_CAPTION_COLOR / DWMWA_TEXT_COLOR 直接改绘制色；
///       更老的系统上这些属性不被支持，调用会失败 → **静默忽略，保持系统默认标题栏**，
///       绝不抛异常、绝不改窗口样式（不动 WindowStyle / ResizeMode，不影响缩放与拖拽）。
///
/// 用法（加在 Window 或放在 Prism 对话框里的 UserControl 根元素上即可）：
///   <code>helpers:WindowCaptionBehavior.PurpleCaption="True"</code>
/// </summary>
public static class WindowCaptionBehavior
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;

    // 兜底紫：与 Shared/App.xaml 里 titleBar.background 的默认值一致
    private const uint FallbackCaptionColor = 0xFF77348B;   // ARGB
    private const uint FallbackTextColor = 0xFFE2E8F0;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static readonly DependencyProperty PurpleCaptionProperty =
        DependencyProperty.RegisterAttached(
            "PurpleCaption",
            typeof(bool),
            typeof(WindowCaptionBehavior),
            new PropertyMetadata(false, OnPurpleCaptionChanged));

    public static bool GetPurpleCaption(DependencyObject obj) => (bool)obj.GetValue(PurpleCaptionProperty);

    public static void SetPurpleCaption(DependencyObject obj, bool value) => obj.SetValue(PurpleCaptionProperty, value);

    private static readonly HashSet<Window> Hooked = new();

    private static void OnPurpleCaptionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) return;

        if (d is Window window)
        {
            Hook(window);
            return;
        }

        // UserControl 形态的弹窗内容：等它进了可视化树再找宿主 Window
        if (d is FrameworkElement element)
        {
            if (element.IsLoaded) Hook(Window.GetWindow(element));
            else element.Loaded += (_, _) => Hook(Window.GetWindow(element));
        }
    }

    private static void Hook(Window? window)
    {
        if (window == null || !Hooked.Add(window)) return;

        // HWND 已就绪 → 直接染色；否则等 SourceInitialized（此时 HWND 才存在）
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Apply(window);
        else window.SourceInitialized += (_, _) => Apply(window);

        window.Closed += (_, _) => Hooked.Remove(window);
    }

    /// <summary>对已经拿到 HWND 的窗口应用紫色标题栏（幂等；不支持的平台静默返回）。</summary>
    public static void Apply(Window? window)
    {
        if (window == null) return;
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            var captionRgb = ResolveColor("titleBar.background", FallbackCaptionColor);
            var textRgb = ResolveColor("titleBar.foreground", FallbackTextColor);

            int dark = 1;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            // DWM 要的是 COLORREF：0x00BBGGRR
            int caption = unchecked((int)ToColorRef(captionRgb));
            _ = DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));

            int text = unchecked((int)ToColorRef(textRgb));
            _ = DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
        }
        catch
        {
            // 老系统 / 特殊窗口样式：保持系统默认标题栏，绝不影响窗口可用性
        }
    }

    private static uint ToColorRef(uint argb)
    {
        uint r = (argb >> 16) & 0xFF;
        uint g = (argb >> 8) & 0xFF;
        uint b = argb & 0xFF;
        return (b << 16) | (g << 8) | r;
    }

    private static uint ResolveColor(string resourceKey, uint fallback)
    {
        try
        {
            if (Application.Current?.TryFindResource(resourceKey) is SolidColorBrush brush)
            {
                var c = brush.Color;
                return ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
            }
        }
        catch
        {
            // 忽略：用兜底色
        }
        return fallback;
    }
}
