using Core.Services;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Shared.Services;

/// <summary>
/// 无边框窗口（<c>WindowStyle="None"</c> + <c>WindowChrome</c>）最大化的几何修正。
///
/// ★★★ 为什么需要它（2026-11-14 报障：应用拖到副屏后右侧被截断）
///
/// 1) 没有 <c>WM_GETMINMAXINFO</c> 钩子时，WPF 对无边框窗口的最大化会按「工作区 + 四周缩放边框」
///    撑开窗口。实测副屏（1920×1080 @100%）上窗口变成 **1934×1094**，客户区比屏幕大 14px，
///    右侧/下侧各被切 7px —— 就是用户看到的「右侧被截断」。
/// 2) 只有钩子还不够：进程必须是 PerMonitorV2（见 <c>src/TestStudio/app.manifest</c>）。
///    进程是 System DPI Aware 时，跨屏后拿到的是虚拟化坐标，主屏 150% / 副屏 100% 的组合下
///    窗口实测 3200×1640 而工作区只有 2880×1620（**溢出 320px**）。
/// 3) <c>MINMAXINFO</c> 的单位是**物理像素**，而 <c>Window.MinWidth/MinHeight</c> 是 DIP，
///    必须按当前屏 DPI 换算，否则 150% 屏上最小宽度会被压到 1030px（应 1545px）。
///
/// 实测结论（PerMonitorV2 + 本类）：主屏 2560×1528、副屏 1920×1080 各自最大化，
/// 窗口与工作区**逐像素相等**，客户区完整可见；跨屏往返同样成立。
/// </summary>
public static class BorderlessWindowFix
{
    /// <summary>防止同一个窗口被重复挂钩（重复 AddHook 会叠加回调，白白多跑几遍）。</summary>
    private static readonly ConditionalWeakTable<Window, object> Attached = new();

    private const int WM_GETMINMAXINFO = 0x0024;
    private const uint MONITOR_DEFAULTTONEAREST = 0x0002;

    /// <summary>
    /// 给窗口挂上最大化修正。幂等：重复调用无副作用。
    /// 必须在窗口创建之后调用（构造函数里即可，内部自己等 <c>SourceInitialized</c>）。
    /// </summary>
    public static void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (Attached.TryGetValue(window, out _)) return;
        Attached.Add(window, new object());

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            HookWindow(window);
        else
            window.SourceInitialized += (_, __) => HookWindow(window);
    }

    private static void HookWindow(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        HwndSource.FromHwnd(hwnd)?.AddHook(
            (IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
                => WndProc(window, h, msg, wParam, lParam, ref handled));
    }

    private static IntPtr WndProc(
        Window window, IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;

        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero) return IntPtr.Zero;

        var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return IntPtr.Zero;

        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);

        var work = monitorInfo.rcWork;
        var area = monitorInfo.rcMonitor;

        // ptMaxPosition 是相对「该显示器左上角」的偏移；ptMaxSize 是工作区尺寸（物理像素）
        mmi.ptMaxPosition.x = work.left - area.left;
        mmi.ptMaxPosition.y = work.top - area.top;
        mmi.ptMaxSize.x = work.right - work.left;
        mmi.ptMaxSize.y = work.bottom - work.top;

        // ★ MinWidth/MinHeight 是 DIP，MINMAXINFO 要物理像素。PerMonitorV2 下 GetDpiForWindow
        //   返回的是**本屏**真实 DPI，跨屏后跟着变。
        var scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0) scale = 1.0;

        if (!double.IsNaN(window.MinWidth) && window.MinWidth > 0)
            mmi.ptMinTrackSize.x = (int)Math.Round(window.MinWidth * scale);
        if (!double.IsNaN(window.MinHeight) && window.MinHeight > 0)
            mmi.ptMinTrackSize.y = (int)Math.Round(window.MinHeight * scale);

        Marshal.StructureToPtr(mmi, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
    }
}
