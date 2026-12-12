using Core.Events;
using Shared.Services;
using Core.Services;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using TestStudio.ViewModels;

namespace TestStudio.Views;

public partial class MainWindow
{
    private IRegionManager _regionManager;

    private IEventAggregator _ea;

    private readonly IContainerProvider _container;

    /// <summary>后台任务入口 VM（单例）。关闭窗口时 Dispose 退订服务事件（铁律 12）。</summary>
    private BackgroundTaskIndicatorViewModel? _backgroundTaskVm;

    #region ctor

    public MainWindow(IRegionManager regionManager, IEventAggregator eventAggregator, IContainerProvider containerProvider)
    {
        InitializeComponent();

        // 无边框窗口最大化的几何修正（跨屏 / 混 DPI 都按所在显示器工作区精确贴合）
        BorderlessWindowFix.Attach(this);

        // ★ 2026-11-14：尺寸修正推迟到 SourceInitialized（那时才有 HWND，
        //   才能问到「窗口在哪块屏」）。构造期窗口还没落到任何显示器上，
        //   旧实现在这里用 SystemParameters.WorkArea（= 主屏工作区）去缩放，
        //   多显示器下等于「按主屏尺寸改副屏窗口」，本末倒置。
        SetWindowIcon();

        _ea = eventAggregator;

        _container = containerProvider;

        _regionManager = regionManager;

        Loaded += MainWindow_Loaded;

        this.SourceInitialized += MainWindow_SourceInitialized;

        this.PreviewKeyDown += MainWindow_PreviewKeyDown;

    }
    
    /// <summary>
    /// 按「窗口当前所在显示器」的工作区修正窗口尺寸。
    ///
    /// ★★ 2026-11-14：旧实现用 <c>SystemParameters.WorkArea</c> —— 那是**主屏**工作区，
    /// 在副屏启动/恢复窗口时会拿主屏尺寸去改副屏窗口（本机主屏 2560×1600@150%、
    /// 副屏 1920×1080@100%，正好把窗口撑得比副屏还宽）。
    /// 另外最大化时**不插手**：最大化尺寸由系统按当前显示器工作区通过
    /// WM_GETMINMAXINFO 下发，这里再改只会污染 RestoreBounds（取消最大化后大小莫名）。
    ///
    /// 注意：本方法必须在 HWND 建好之后调用（<see cref="MainWindow_SourceInitialized"/>）。
    /// </summary>
    private void AdjustWindowSizeToScreen()
    {
        if (WindowState == WindowState.Maximized) return;

        // 尚未布局过时 Width/Height 是 NaN（XAML 没写死尺寸）—— 此时没有「太大」可比
        if (double.IsNaN(Width) || double.IsNaN(Height)) return;

        var work = GetCurrentMonitorWorkAreaDips();
        if (work.Width <= 0 || work.Height <= 0) return;

        if (Width > work.Width) Width = work.Width * 0.95;
        if (Height > work.Height) Height = work.Height * 0.95;
    }

    /// <summary>窗口所在显示器的工作区，换算成 DIP（= WPF 的 Width/Height 单位）。</summary>
    private Size GetCurrentMonitorWorkAreaDips()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return new Size(0, 0);

        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero) return new Size(0, 0);

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info)) return new Size(0, 0);

        // ★ 每块屏的 DPI 各不相同（PerMonitorV2 下 GetDpiForWindow 返回本屏真实 DPI）
        var scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0) scale = 1.0;

        return new Size(
            (info.rcWork.right - info.rcWork.left) / scale,
            (info.rcWork.bottom - info.rcWork.top) / scale);
    }

    private void SetWindowIcon()
    {
        try
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            // 格式：程序集名.文件夹.文件名
            using var stream = asm.GetManifestResourceStream(
                "TestStudio.Resources.app_icon.ico");

            if (stream != null)
            {
                Icon = System.Windows.Media.Imaging.BitmapFrame.Create(
                    stream,
                    System.Windows.Media.Imaging.BitmapCreateOptions.None,
                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            }
        }
        catch
        {
            // 图标加载失败不影响主程序运行
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            // 1. 优先加载主内容区（HelloView）
            _regionManager.RequestNavigate("ContentRegion", "HelloView");

            // 2. 稍微延迟加载侧边栏和日志（分摊 CPU 压力）
            await Task.Delay(100);

            //_regionManager.RequestNavigate("ExplorerRegion", "ExplorerPanel");

            await Task.Delay(100);
            _regionManager.RequestNavigate("AiChatRegion", "ChatPanel");

            await Task.Delay(100);
            _regionManager.RequestNavigate("LogRegion", "LogPanel");

            // 4. Git 模块状态栏项（更改数 / 分支）。GitModule 未注册时静默跳过。
            //    显式构造并注入两个单例 VM：状态栏要同时用到
            //    GitStatusIndicatorViewModel（更改数）和 GitViewModel（分支选择器数据源）。
            try
            {
                if (_container.IsRegistered<GitModule.ViewModels.GitStatusIndicatorViewModel>() &&
                    _container.IsRegistered<GitModule.ViewModels.GitViewModel>())
                {
                    GitStatusBarHost.Content = new GitModule.Views.GitStatusBarView(
                        _container.Resolve<GitModule.ViewModels.GitStatusIndicatorViewModel>(),
                        _container.Resolve<GitModule.ViewModels.GitViewModel>());
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("MainWindow", $"Git 状态栏初始化失败: {ex.Message}");
            }

            // 5. 后台任务入口（生成任务的状态查看 / 取消）
            try
            {
                _backgroundTaskVm = _container.Resolve<BackgroundTaskIndicatorViewModel>();
                BackgroundTaskHost.Content = new BackgroundTaskButton(_backgroundTaskVm);
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("MainWindow", $"后台任务入口初始化失败: {ex.Message}");
            }

            // 6. 把当前工作空间的仓库交给 Git 模块接管（幂等：已有仓库只是重新打开，
            //    没有则按"工作空间默认 git 管理"初始化）。
            //    ★ 没有这一步，重启应用后 Git 模块没有打开任何仓库（HasRepository=false），
            //    状态栏的更改数/分支就永远不显示，必须手动在 Git 面板打开仓库才会出现。
            try
            {
                var storage = _container.Resolve<Core.Interfaces.IStorageService>();
                var wsName = storage.CurrentWorkspace?.Name;
                if (!string.IsNullOrEmpty(wsName))
                {
                    _ea.GetEvent<WorkspaceGitInitRequestedEvent>()
                        .Publish(System.IO.Path.Combine(storage.WorkspacesRoot, wsName));
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("MainWindow", $"工作空间 Git 仓库接管失败: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("MainWindow", $"Error initializing: {ex.Message}");
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // 退订后台任务服务事件（单例 → 强引用，不退订会让 VM 与窗口一起被服务钉住）
        _backgroundTaskVm?.Dispose();
        _backgroundTaskVm = null;

        KillWebView2Processes();

        base.OnClosing(e);
    }

    private void KillWebView2Processes()
    {
        try
        {
            var processes = System.Diagnostics.Process.GetProcessesByName("msedgewebview2");
            foreach (var p in processes)
            {
                try { p.Kill(); } catch { }
            }
        }
        catch { }
    }

    #endregion

    #region 工具条

    private DebugToolbar _toolbarWindow;

    public void UpdateToolbarOffset()
    {
        _toolbarOffset = new Point(
            _toolbarWindow.Left - this.Left,
            _toolbarWindow.Top - this.Top
        );
    }

    private void Toobar_Loaded(object sender, RoutedEventArgs e)
    {
        _toolbarWindow = _container.Resolve<DebugToolbar>();
        _toolbarWindow.Owner = this;

        // 定位完成后再显示，避免闪烁
        _toolbarWindow.ContentRendered += (s, args) =>
        {
            SyncToolbarPosition();
            if (this.DataContext is MainWindowViewModel vm && vm.IsDebugToolbarVisible)
            {
                _toolbarWindow.Show();
            }
        };

        // 同步位置监听
        this.LocationChanged += (s, _) => SyncToolbarPosition();
        this.SizeChanged += (s, _) => SyncToolbarPosition();
        this.StateChanged += (s, _) => SyncToolbarPosition();

        if (this.DataContext is MainWindowViewModel vm)
        {
            vm.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(vm.IsDebugToolbarVisible))
                {
                    if (vm.IsDebugToolbarVisible)
                    {
                        SyncToolbarPosition();
                        _toolbarWindow.Show();
                    }
                    else
                    {
                        _toolbarWindow.Hide();
                    }
                }
            };

            // 初始状态需要触发 ContentRendered，先 Show 再立刻 Hide
            if (!vm.IsDebugToolbarVisible)
            {
                _toolbarWindow.Show();
                _toolbarWindow.Hide();
            }
            else
            {
                _toolbarWindow.Show(); // ContentRendered 触发后会定位再显示
            }
        }
    }

    private Point _toolbarOffset = new Point(); // 记录工具条相对主窗口的偏移
    private bool _toolbarPositionInitialized = false;

    private void SyncToolbarPosition()
    {
        if (_toolbarWindow == null) return;
        if (this.WindowState == WindowState.Minimized) return;
        if (ContentRegion.ActualWidth <= 0) return;

        var pos = ContentRegion.PointToScreen(new Point(0, 0));
        var dpi = PresentationSource.FromVisual(this)
                      ?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;

        if (!_toolbarPositionInitialized)
        {
            // 第一次：居中定位并记录偏移
            _toolbarWindow.Left = pos.X / dpi + ContentRegion.ActualWidth / 2 - _toolbarWindow.Width / 2;
            _toolbarWindow.Top = pos.Y / dpi + 10;

            _toolbarOffset = new Point(
                _toolbarWindow.Left - this.Left,
                _toolbarWindow.Top - this.Top
            );

            _toolbarPositionInitialized = true;
        }
        else
        {
            // 后续：主窗口移动时，工具条保持相对偏移跟随
            _toolbarWindow.Left = this.Left + _toolbarOffset.X;
            _toolbarWindow.Top = this.Top + _toolbarOffset.Y;
        }
    }

    #endregion

    #region 标题栏

    private void MainWindow_SourceInitialized(object sender, EventArgs e)
    {
        AdjustWindowSizeToScreen();

        // ★★ 2026-11-14：删掉「Top/Left 为负就归零」的旧逻辑。
        //   副屏摆在主屏左侧/上方时，虚拟桌面坐标系里它就是负值 —— 归零等于
        //   把窗口强行拽回主屏左上角，用户会觉得「拖不过去」。
        //   越界防护由 WM_GETMINMAXINFO（按所在显示器工作区）负责，不需要在这里硬夹。

        // 窗口被拖到缩放不同的显示器时重排浮动工具条（见 OnDpiChanged）
        this.DpiChanged += OnDpiChanged;
    }

    /// <summary>
    /// DPI 变化（窗口跨屏）时重排浮动工具条。
    /// 工具条是独立顶层窗口，位置是按「主窗口 Left/Top + DIP 偏移」推算的；
    /// DPI 变了以后旧的居中偏移不再对应内容区中心，重置一次让它按新 DPI 重新居中。
    /// </summary>
    private void OnDpiChanged(object sender, DpiChangedEventArgs e)
    {
        _toolbarPositionInitialized = false;
        SyncToolbarPosition();
    }

    // 按钮事件
    private void MinimizeBtn_Click(object sender, RoutedEventArgs e)
    {
        // 真正最小化：保留任务栏按钮，用户随时可从任务栏恢复窗口。
        // 历史实现用 this.Hide() 做"最小化到托盘"，但隐藏窗口没有任务栏入口，
        // 仅剩托盘图标一条恢复路径——托盘图标初始化失败、被崩溃清理逻辑移除、
        // 或用户不知情时，应用就表现为"最小化后无法再打开"（导入 CAD 等耗时
        // 操作期间最小化时尤为致命）。托盘恢复路径仍保留（见 TrayService），
        // 但不再是唯一入口。
        this.WindowState = WindowState.Minimized;
    }

    private void MaximizeBtn_Click(object sender, RoutedEventArgs e)
        => this.WindowState = this.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
        => this.Close();

    // P/Invoke 声明
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    /// <summary>本窗口所在显示器的真实 DPI（Win10 1607+；PerMonitorV2 下跨屏会变）。</summary>
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    #endregion

    #region Splitter

    private void TreeSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (ExplorerPanel.ActualWidth > 0)
            _ea.GetEvent<SplitterDragCompletedEvent>().Publish(
                new SplitterDragCompletedPayload
                {
                    Target = "Tree",
                    Size = ExplorerPanel.ActualWidth
                });
    }

    private void AiSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (AiChatPanel.ActualWidth > 0)
            _ea.GetEvent<SplitterDragCompletedEvent>().Publish(
                new SplitterDragCompletedPayload
                {
                    Target = "Ai",
                    Size = AiChatPanel.ActualWidth
                });
    }

    private void LogSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (LogPanel.ActualHeight > 0)
            _ea.GetEvent<SplitterDragCompletedEvent>().Publish(
                new SplitterDragCompletedPayload
                {
                    Target = "Log",
                    Size = LogPanel.ActualHeight
                });
    }

    #endregion

    #region 快捷键

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 检查 Ctrl + Shift + P
        if (e.Key == Key.P &&
           (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (this.DataContext is MainWindowViewModel vm)
            {
                vm.OpenPaletteCommand.Execute();
                e.Handled = true; // 阻止事件传递
            }
        }
        // 检查 Ctrl +alt+ b

        else if (e.Key == Key.B &&
           (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            if (this.DataContext is MainWindowViewModel vm)
            {
                vm.OpenChatPanelCommand.Execute();
                e.Handled = true; 
            }
        }
        // 检查 Ctrl + j

        else if (e.Key == Key.J &&
           (Keyboard.Modifiers & (ModifierKeys.Control)) == (ModifierKeys.Control))
        {
            if (this.DataContext is MainWindowViewModel vm)
            {
                vm.OpenLogPanelCommand.Execute();
                e.Handled = true; 
            }
        }
        // 检查 Ctrl + b

        else if (e.Key == Key.B &&
           (Keyboard.Modifiers & (ModifierKeys.Control)) == (ModifierKeys.Control))
        {
            if (this.DataContext is MainWindowViewModel vm)
            {
                vm.OpenTreePanelCommand.Execute();
                e.Handled = true; 
            }
        }

        // 检查 Ctrl + ,

        else if (e.Key == Key.OemComma &&
           (Keyboard.Modifiers & (ModifierKeys.Control)) == (ModifierKeys.Control))
        {
            if (this.DataContext is MainWindowViewModel vm)
            {
                vm.OpenSettingCommand.Execute();
                e.Handled = true; 
            }
        }


        // 检查 Esc 键关闭面板
        else if (e.Key == Key.Escape)
        {
            if (this.DataContext is MainWindowViewModel vm && vm.IsPaletteOpen)
            {
                vm.IsPaletteOpen = false;
                e.Handled = true;
            }
        }
    }

    #endregion
}
