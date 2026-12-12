using Core.Models;
using Shared.Services.Canvas;
using ElectricalModule.ViewModels;
using Shared.Services;
using Core.Services;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ElectricalModule.Views;

public partial class ElectricalDesignView : UserControl
{
    private Point _dragStartPoint;
    private bool _isDragging;

    /// <summary>
    /// 画布宿主。★ 本视图退化为**组合根**：只负责把 WebView2 控件包成 ICanvasHost、
    /// 挂到 ViewModel、然后引导一次。环境创建 / 虚拟主机映射 / 缓存绕过 / 导航
    /// 全部下沉到 <see cref="WebView2CanvasHost"/>，视图不再出现 CoreWebView2。
    /// </summary>
    private readonly WebView2CanvasHost _canvasHost;

    public ElectricalDesignView()
    {
        InitializeComponent();
        _canvasHost = new WebView2CanvasHost(DiagramWebView);
        Loaded += ElectricalDesignView_Loaded;
        // 当宿主窗口关闭时，自动持久化当前工作区的所有项目与图纸！
        // ★ 必须先同步导出画布（window.exportDiagramSync）回写 Tab.JsonContent，
        //   再落盘 —— 否则用户画完图直接关窗口，画布内容根本来不及进内存就被序列化。
        Unloaded += async (_, _) =>
        {
            if (DataContext is ElectricalDesignViewModel vm)
            {
                // ★ 退订 AI 助手桥（单例强引用订阅，不退订会泄 VM）
                vm.DetachFromAiBridge();
                await vm.SaveWorkspaceWithCanvasFlushAsync();
            }
        };
    }

    /// <summary>
    /// ★ 只引导一次：Loaded 会在视图每次重激活（如资源管理器双击 → RequestNavigate）时触发，
    ///   重复导航会把刚渲染好的图纸整页撕掉（症状：双击打开空白）。
    ///   该判断现在由宿主内部维护（ICanvasHost.IsBooted），视图无需再持有 _booted 字段。
    /// </summary>
    private async void ElectricalDesignView_Loaded(object sender, RoutedEventArgs e)
    {
        // 先挂宿主再引导：宿主在 InitializeAsync 里才发起导航，
        // 这样 NavigationCompleted 回调到达时 VM 一定已订阅（否则会错过 loadSymbolLibrary 的下发时机）。
        if (DataContext is ElectricalDesignViewModel vm)
        {
            vm.SetCanvasHost(_canvasHost);
            HookProjectTreeScrollGuard(vm);
        }
        else
        {
            LogService.Instance.AddLog("ElectricalDesignView",
                "DataContext 尚未就绪：画布宿主未挂载到 ViewModel（本次导航不会回灌图纸）", "warn");
        }

        if (!await _canvasHost.InitializeAsync())
        {
            LogService.Instance.AddLog("ElectricalDesignView",
                "画布宿主初始化失败（WebView2 运行时或前端目录不可用）", "error");
        }
    }

    /// 记录鼠标左键按下的位置。此时不要启动拖拽。
    private void ToolboxItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element)
            return;

        _dragStartPoint = e.GetPosition(null);
        _isDragging = false;
    }

    private void ToolboxItem_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement element)
            return;

        // 没有按住左键，不处理
        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        // 已经开始拖拽，不重复触发
        if (_isDragging)
            return;

        Point currentPoint = e.GetPosition(null);

        Vector diff = currentPoint - _dragStartPoint;

        // 没有达到系统拖拽距离，说明仍然属于普通点击
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _isDragging = true;

        string nodeType = element.Tag?.ToString() ?? "Breaker_3P";

        var dragData = new DataObject(
            DataFormats.Text,
            nodeType);

        try
        {
            DragDrop.DoDragDrop(
                element,
                dragData,
                DragDropEffects.Copy);
        }
        finally
        {
            _isDragging = false;
        }
    }

    private async void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {


        // 捕获 Ctrl + Z (撤销)
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z)
        {
            if (_canvasHost.IsReady)
            {
                await _canvasHost.ExecuteScriptAsync("window.canvasUndo();");
                e.Handled = true;
                return;
            }
        }

        // 捕获 Ctrl + Y (重做)
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Y)
        {
            if (_canvasHost.IsReady)
            {
                await _canvasHost.ExecuteScriptAsync("window.canvasRedo();");
                e.Handled = true;
                return;
            }
        }
        // 当在电气页面按下 Delete 键时
        if (e.Key == Key.Delete)
        {
            if (_canvasHost.IsReady)
            {
                // 无论当前焦点在 WPF 还是网页，强制执行删除选中的图元
                await _canvasHost.ExecuteScriptAsync("window.deleteSelectedCells();");
                e.Handled = true; // 拦截事件，避免触发外层其他逻辑
            }
        }

        // Esc
        if (e.Key == Key.Escape)
        {
            if (_canvasHost.IsReady)
            {
                await _canvasHost.ExecuteScriptAsync(
                    "window.cancelPendingComponent?.();");
            }

            e.Handled = true;
        }
    }

    private void TextScaleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DataContext is ElectricalDesignViewModel vm)
            vm.PreviewTextScale(e.NewValue); // 拖动中：只做前端预览，不落盘
    }

    private void TextScaleSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ElectricalDesignViewModel vm)
            vm.CommitTextScale(); // 松手：真正保存
    }

    private ElectricalDesignViewModel? ViewModel => DataContext as ElectricalDesignViewModel;

    // 回车时让输入框失去焦点，直接触发保存
    private void NodeLabelTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            // 移开焦点
            Keyboard.ClearFocus();
            ViewModel?.UpdateLabelCommand.Execute();
            e.Handled = true;
        }
    }

    private void NodeLabelTextBox_LostFocus(object sender, System.Windows.RoutedEventArgs e)
    {
        ViewModel?.UpdateLabelCommand.Execute();
    }

    private void WireNumberTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Keyboard.ClearFocus();
            ViewModel?.UpdateWireNumberCommand.Execute();
            e.Handled = true;
        }
    }

    private void WireNumberTextBox_LostFocus(object sender, System.Windows.RoutedEventArgs e)
    {
        ViewModel?.UpdateWireNumberCommand.Execute();
    }

    private void NodeLabelTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 当在文本框内按 Backspace 或 Delete 时，明确标记为已处理，
        // 绝不允许按键事件冒泡外溢给 WebView2
        if (e.Key == Key.Back || e.Key == Key.Delete)
        {
            // 允许文本框自身执行退格操作，但禁止事件向外层窗口/WebView2 传播
            e.Handled = false;
        }
    }


    private void ScaleSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ElectricalDesignViewModel vm)
        {
            _ = vm.ExecuteApplyScaleAsync();
        }
    }

    // ★ 板件尺寸 (安装板 / 前面板)：回车即应用宽高
    private void SizeBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (sender is System.Windows.Controls.TextBox tb)
        {
            // 先把正在编辑的文本推回 ViewModel（避免焦点未离开时数据未同步）
            var binding = tb.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty);
            binding?.UpdateSource();
        }
        ViewModel?.ApplyComponentSizeCommand.Execute();
    }


    
    // 导线属性面板：一键赋予工业电缆规格下拉选择事件
    
    private void CablePresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo && combo.SelectedItem is string selectedSpec)
        {
            // 1. 获取当前绑定的 ViewModel 并执行命令
            if (DataContext is ElectricalDesignViewModel vm)
            {
                // 执行快速赋予电缆规格命令
                vm.ApplyQuickCableSpecCommand.Execute(selectedSpec);
            }

            // 2. 清除选中项（复位），方便用户下次重复点击同一规格
            combo.SelectedIndex = -1;
        }
    }

    // ───────────────────────────── 设备导航器（IEC 81346 设备树）─────────────────────────────

    /// <summary>
    /// 设备导航器双击：反查被双击节点的数据对象，交给 LocateDeviceCommand 在画布上
    /// 切页 + 居中 + 金色闪烁高亮。
    /// ★ 为什么判定放在 TreeView 而不是节点模板里：设备节点模板的根是 Border，
    ///   Border 不是 Control，没有 MouseDoubleClick 事件，也没法声明式拿到 ClickCount。
    ///   TreeView 是 Control，有 MouseDoubleClick；从命中的可视元素向上找
    ///   DataContext 为 DeviceTreeNode 的祖先即可精确定位被双击的那一行。
    /// </summary>
    private void DeviceNavigatorTree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ElectricalDesignViewModel vm) return;

        var node = FindDataContext<DeviceTreeNode>(e.OriginalSource as DependencyObject);
        // ★ 可定位的不止「设备」本体：端子排展开出来的端子、母线连接点、电缆芯线
        //   都挂了真实的 (TargetPageId, TargetCellId)，双击它们也要跳到对应图纸高亮。
        //   结构节点（项目 / 高层 / 位置）没有落点，CanLocate 自然为 false。
        if (node == null || !node.CanLocate) return;

        if (vm.LocateDeviceCommand.CanExecute(node))
        {
            vm.LocateDeviceCommand.Execute(node);
        }
        e.Handled = true;
    }

    /// <summary>自下而上查找承载指定类型 DataContext 的可视/逻辑祖先。</summary>
    private static T? FindDataContext<T>(DependencyObject? start) where T : class
    {
        while (start != null)
        {
            if (start is FrameworkElement fe && fe.DataContext is T hit) return hit;
            start = start is System.Windows.Media.Visual || start is System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(start)
                : LogicalTreeHelper.GetParent(start);
        }
        return null;
    }

    /// <summary>
    /// ★ 2026-10-25 修复"树左移、左侧被裁"（第三轮，前两轮无效）：
    ///   根因（Tests/tools/tree-scroll-repro 实证）：本树未设 ScrollViewer.HorizontalScrollBarVisibility
    ///   （默认 Auto）⇒ 节点长标题把 content 撑宽（复现台实测 Extent 386 > 视口 250）⇒
    ///   选中/折叠/双击图纸时 RequestBringIntoView → 内部 ScrollViewer.MakeVisible 水平滚动。
    ///   复现台对照：不拦 offset=4.36（复现）；挂 TreeView / 挂 TreeViewItem 均为 0（都能拦）。
    ///   本处理器是第 ① 层（TreeView 级）；第 ② 层是 ElectricalProjectTreeItemStyle 里的
    ///   TreeViewItem 级 EventSetter（TreeViewItem_RequestBringIntoView）—— 双保险。
    /// </summary>
    private void TreeView_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        e.Handled = true;
        ScrollTreeItemVerticallyOnly(e.TargetObject as DependencyObject ?? sender as DependencyObject);
    }

    /// <summary>
    /// 第 ② 层拦截：挂在每个 TreeViewItem 上（ItemContainerStyle EventSetter）。
    /// 事件在 TreeViewItem 上即被接管，根本冒泡不到 TreeView 模板里的 ScrollViewer。
    /// </summary>
    private void TreeViewItem_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        e.Handled = true;
        ScrollTreeItemVerticallyOnly(sender as DependencyObject ?? e.TargetObject as DependencyObject);
    }

    // ───────── 项目树滚动守卫（2026-11-13：修「双击打开图纸，树跳动 + 滚动条自己滚」）─────────

    /// <summary>项目树整树重建期间禁止"自动补滚"（用户手动拖滚动条是另一条路径，不受影响）。</summary>
    private bool _suppressTreeAutoScroll;

    /// <summary>重建前记下的垂直偏移；<see cref="double.NaN"/> = 当前没有待恢复的偏移。</summary>
    private double _treeOffsetBeforeRebuild = double.NaN;

    private ElectricalDesignViewModel? _treeGuardVm;

    /// <summary>
    /// 挂上项目树滚动守卫：<c>RefreshProjectTree</c> 是 <c>Clear()</c> + 逐项 <c>Add</c>，
    /// 而 <c>Clear()</c> 会让 TreeView 内部 ScrollViewer 的 Extent 立刻塌陷 ⇒ VerticalOffset 被夹到 0；
    /// 重建完又因"选中项必须可见"被拉回选中节点 ⇒ 用户看到的就是跳动 + 滚动条乱跳。
    ///
    /// ★ 不订阅 VM 事件、不改 VM 对外契约：只是旁听 VM 已经公开的 <c>ProjectTreeNodes</c> 集合，
    ///   符合接缝纪律（View 可读 VM 状态，VM 不认识 View）。
    /// </summary>
    private void HookProjectTreeScrollGuard(ElectricalDesignViewModel vm)
    {
        if (ReferenceEquals(_treeGuardVm, vm)) return;
        if (_treeGuardVm != null)
            _treeGuardVm.ProjectTreeNodes.CollectionChanged -= ProjectTreeNodes_CollectionChanged;

        _treeGuardVm = vm;
        vm.ProjectTreeNodes.CollectionChanged += ProjectTreeNodes_CollectionChanged;
    }

    private void ProjectTreeNodes_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            var sv = ResolveProjectTreeScrollViewer();
            // 记下重建前的偏移，并在这轮重建期间禁止任何"自动补滚"
            _treeOffsetBeforeRebuild = sv?.VerticalOffset ?? double.NaN;
            _suppressTreeAutoScroll = true;

            // 兜底：整树被清空且再没有任何 Add（空工程）时，别把自动补滚永久关掉
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_suppressTreeAutoScroll) return;
                _treeOffsetBeforeRebuild = double.NaN;
                _suppressTreeAutoScroll = false;
            }), DispatcherPriority.ApplicationIdle);
            return;
        }

        if (e.Action != NotifyCollectionChangedAction.Add) return;
        if (double.IsNaN(_treeOffsetBeforeRebuild)) return;

        // 重建是一串 Add：统一 post 到布局（Render 优先级）完成之后再恢复偏移。
        // 第一次执行就把待恢复值清空 ⇒ 后续重复 post 全是 no-op。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var offset = _treeOffsetBeforeRebuild;
            _treeOffsetBeforeRebuild = double.NaN;
            if (!double.IsNaN(offset)) ResolveProjectTreeScrollViewer()?.ScrollToVerticalOffset(offset);
            _suppressTreeAutoScroll = false;
        }), DispatcherPriority.Background);
    }

    /// <summary>取项目树内部的 ScrollViewer（TreeView 模板里的那一个），找不到返回 null。</summary>
    private ScrollViewer? ResolveProjectTreeScrollViewer()
        => FindDescendant<ScrollViewer>(ProjectTreeView);

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root == null) return null;
        var n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T hit) return hit;
            var deep = FindDescendant<T>(child);
            if (deep != null) return deep;
        }
        return null;
    }

    /// <summary>
    /// 接管 RequestBringIntoView 后，只手动补垂直滚动（水平彻底放弃，杜绝整树左移）。
    ///
    /// ★★ 2026-11-13：补滚只对**用户操作**有意义。程序化同步（切页跟随高亮、整树重建）
    ///   期间一律不补 —— 否则用户双击树里一个本来就在眼前的节点，代码打完高亮却把视图滚一下，
    ///   表现为「双击打开图纸，项目树跳动、滚动条自己滚」。
    /// </summary>
    private void ScrollTreeItemVerticallyOnly(DependencyObject? target)
    {
        if (_suppressTreeAutoScroll) return;
        if (DataContext is ElectricalDesignViewModel { IsSyncingTreeSelection: true }) return;

        try
        {
            if (target == null) return;
            var item = FindAncestor<TreeViewItem>(target);
            if (item == null) return;
            var sv = FindAncestor<ScrollViewer>(item);
            if (sv == null) return;

            double top = item.TranslatePoint(new Point(), sv).Y;
            double bottom = top + item.ActualHeight;
            if (top < 4) sv.ScrollToVerticalOffset(sv.VerticalOffset + top - 8);
            else if (bottom > sv.ViewportHeight - 4)
                sv.ScrollToVerticalOffset(sv.VerticalOffset + (bottom - sv.ViewportHeight) + 8);
        }
        catch { /* 滚动失败不影响业务 */ }
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        }
        return null;
    }
}
