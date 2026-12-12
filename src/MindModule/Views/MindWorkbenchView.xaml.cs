using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MindModule.Models;
using MindModule.ViewModels;

namespace MindModule.Views;

/// <summary>
/// 脑图工作台：画布交互（平移 / 缩放 / 拖拽挂接 / 快捷键 / 右键菜单）。
/// 渲染方案参考 TestStudio 既有的 MindMapView，功能对齐 simple-mind-map 与 drawnix。
/// </summary>
public partial class MindWorkbenchView : UserControl
{
    private MindWorkbenchViewModel? Vm => DataContext as MindWorkbenchViewModel;

    // 画布平移
    private bool _isPanning;
    private Point _panStart;
    private double _panOffX, _panOffY;

    // 节点拖拽
    private MindNode? _draggingNode;
    private MindNode? _potentialParent;
    private Point _dragStart;
    private bool _hasDragged;
    private int _dragOriginalZ = 10;
    private DateTime _lastEdgeRefresh = DateTime.MinValue;

    private static readonly string[] FillPresets =
    {
        "#4F46E5", "#2563EB", "#0EA5E9", "#14B8A6", "#22C55E", "#84CC16",
        "#F59E0B", "#EF4444", "#EC4899", "#8B5CF6", "#FFFFFF", "#F1F5F9",
        "#1E293B", "Transparent",
    };

    private static readonly string[] BorderPresets =
    {
        "#6366F1", "#3B82F6", "#22C55E", "#F59E0B", "#EC4899",
        "#8B5CF6", "#14B8A6", "#EF4444", "#94A3B8", "#1E293B",
    };

    private static readonly string[] TextPresets =
    {
        "#1E293B", "#FFFFFF", "#E2E8F0", "#94A3B8", "#FBBF24", "#F59E0B",
        "#EF4444", "#22C55E", "#3B82F6", "#8B5CF6", "#EC4899", "#0F172A",
    };

    public MindWorkbenchView()
    {
        InitializeComponent();
        BuildColorPalette();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;

        Vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(Vm.HasSelectedNode))
                SideCol.Width = new GridLength(Vm.HasSelectedNode ? 250 : 0);
        };

        Vm.FitRequested += FitToView;

        // AI 生成通道由 App 启动时注入（MindModule 不直接依赖 Agent 模块）。
        // 单独跑 MindModule 时没有通道，按钮置灰而不是隐藏——让人知道有这个功能、缺的是什么。
        SyncAiButtonAvailability();

        Dispatcher.BeginInvoke(new Action(FitToView),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>按桥接通道是否就绪，同步「AI 生成」按钮的可用状态与提示。</summary>
    private void SyncAiButtonAvailability()
    {
        bool ok = global::MindModule.Services.MindMapAiBridge.IsAvailable;
        AiGenerateBtn.IsEnabled = ok;
        AiGenerateBtn.ToolTip = ok
            ? "先在左侧资源管理器选中一份「测试方案」，再点这里用 AI 生成思维导图"
            : "AI 生成通道未就绪：请从 TestStudio 主程序启动（Agent 模块加载后会自动接入）";
    }

    // ══════════════════════════════════════════════════════
    // 调色板
    // ══════════════════════════════════════════════════════

    private void BuildColorPalette()
    {
        foreach (var hex in FillPresets)
            FillColors.Children.Add(MakeSwatch(hex, FillSwatch_Click));

        foreach (var hex in BorderPresets)
            BorderColors.Children.Add(MakeSwatch(hex, BorderSwatch_Click));

        foreach (var hex in BorderPresets)
            LineColors.Children.Add(MakeSwatch(hex, LineSwatch_Click));

        // “自动” = 恢复跟随分支配色
        LineColors.Children.Add(MakeAutoSwatch(LineSwatch_Click, "自动（跟随分支配色）"));

        foreach (var hex in TextPresets)
            TextColors.Children.Add(MakeSwatch(hex, TextSwatch_Click));

        // “自动” = 按底色自动取对比色
        TextColors.Children.Add(MakeAutoSwatch(TextSwatch_Click, "自动（按底色取对比色）"));
    }

    private static Button MakeAutoSwatch(RoutedEventHandler handler, string tooltip)
    {
        var btn = new Button
        {
            Width = 18,
            Height = 18,
            Margin = new Thickness(1.5),
            Tag = "",
            Content = "A",
            FontSize = 9,
            Padding = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
        };
        btn.Click += handler;
        return btn;
    }

    private static Button MakeSwatch(string hex, RoutedEventHandler handler)
    {
        bool isTransparent = hex.Equals("Transparent", StringComparison.OrdinalIgnoreCase);

        Brush brush;
        try
        {
            brush = isTransparent
                ? new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        }
        catch
        {
            brush = Brushes.Gray;
        }

        var btn = new Button
        {
            Width = 18,
            Height = 18,
            Margin = new Thickness(1.5),
            Padding = new Thickness(0),
            Background = brush,
            Tag = hex,
            Cursor = Cursors.Hand,
            // 透明色在深色面板上会“消失”，所以画一个带斜杠的方块让人看得见、点得着
            Content = isTransparent ? "╱" : null,
            FontSize = isTransparent ? 11 : 1,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)),
            ToolTip = isTransparent ? "透明（无底色）" : hex,
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
        };
        btn.Click += handler;
        return btn;
    }

    private void FillSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex } && Vm != null)
            Vm.ChangeColor(hex);
    }

    private void BorderSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex } && Vm != null)
            Vm.ChangeBorderColor(hex);
    }

    private void LineSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex } && Vm != null)
            Vm.ChangeLineColor(hex);
    }

    private void TextSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex } && Vm != null)
            Vm.ChangeTextColor(hex);
    }

    // ══════════════════════════════════════════════════════
    // 工具栏 / 面板事件
    // ══════════════════════════════════════════════════════

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Vm != null) await Vm.ImportAsync();
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string kind } && Vm != null)
            await Vm.ExportAsync(kind);
    }

    /// <summary>
    /// AI 生成：拿当前上下文里选中的「测试方案」，让 Agent 生成思维导图。
    /// 生成完成后 GenerateService 会发 SelectMindMapEvent，本工作台会收到并自动切换显示。
    /// </summary>
    private async void AiGenerate_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;

        var runner = global::MindModule.Services.MindMapAiBridge.Runner;
        if (runner == null)
        {
            SyncAiButtonAvailability();
            Vm.StatusText = "AI 生成通道未就绪：请从 TestStudio 主程序启动后再试。";
            MessageBox.Show(
                "AI 生成通道未就绪。\n\n"
                + "该按钮需要 TestStudio 的 Agent 模块提供生成能力。请从 TestStudio 主程序启动，"
                + "或直接在右侧对话里对 AI 助手说：\n「根据当前测试方案生成思维导图」。",
                "AI 生成不可用",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        object? oldContent = AiGenerateBtn.Content;
        AiGenerateBtn.IsEnabled = false;
        AiGenerateBtn.Content = "生成中…";
        Vm.StatusText = "正在让 AI 根据当前选中的测试方案生成思维导图…";

        try
        {
            string message = await runner();
            Vm.StatusText = string.IsNullOrWhiteSpace(message) ? "AI 生成完成。" : message;
        }
        catch (Exception ex)
        {
            Vm.StatusText = "AI 生成失败：" + ex.Message;
            MessageBox.Show(
                "AI 生成失败：\n" + ex.Message,
                "AI 生成",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            AiGenerateBtn.Content = oldContent;
            SyncAiButtonAvailability();
        }
    }

    private void StyleSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        => Vm?.ApplyStyleChange();

    private void StyleToggle_Changed(object sender, RoutedEventArgs e)
        => Vm?.ApplyStyleChange();

    // ══════════════════════════════════════════════════════
    // 快捷键
    // ══════════════════════════════════════════════════════

    private void Root_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Vm == null) return;
        if (Keyboard.FocusedElement is TextBox) return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;

        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.Z: Vm.UndoCommand.Execute(); e.Handled = true; return;
                case Key.Y: Vm.RedoCommand.Execute(); e.Handled = true; return;
                case Key.S: Vm.SaveCommand.Execute(); e.Handled = true; return;
                case Key.OemPlus or Key.Add: Vm.ZoomInCommand.Execute(); e.Handled = true; return;
                case Key.OemMinus or Key.Subtract: Vm.ZoomOutCommand.Execute(); e.Handled = true; return;
                case Key.D0: Vm.ZoomResetCommand.Execute(); e.Handled = true; return;
            }
            return;
        }

        var node = Vm.SelectedNode;
        switch (e.Key)
        {
            case Key.Tab:
                if (node != null) { Vm.AddChildCommand.Execute(node); e.Handled = true; }
                break;
            case Key.Enter:
                if (node != null) { Vm.AddSiblingCommand.Execute(node); e.Handled = true; }
                break;
            case Key.Delete:
            case Key.Back:
                if (node != null) { Vm.DeleteNodeCommand.Execute(node); e.Handled = true; }
                break;
            case Key.F2:
                if (node != null) { node.IsEditing = true; e.Handled = true; }
                break;
            case Key.Space:
                if (node != null) { Vm.ToggleCollapseCommand.Execute(node); e.Handled = true; }
                break;
            case Key.Escape:
                if (node?.IsEditing == true) node.IsEditing = false;
                else Vm.SelectedNode = null;
                e.Handled = true;
                break;
        }
    }

    // ══════════════════════════════════════════════════════
    // 画布平移 / 缩放
    // ══════════════════════════════════════════════════════

    private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (e.Source != CanvasContainer && e.Source != MainCanvas) return;

        _isPanning = true;
        _panStart = e.GetPosition(CanvasContainer);
        _panOffX = Vm?.CanvasOffsetX ?? 0;
        _panOffY = Vm?.CanvasOffsetY ?? 0;
        CanvasContainer.CaptureMouse();

        if (Vm != null) Vm.SelectedNode = null;
        e.Handled = true;
    }

    private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _isPanning = false;
        CanvasContainer.ReleaseMouseCapture();
    }

    private void Canvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning || e.LeftButton != MouseButtonState.Pressed || Vm == null) return;
        var pos = e.GetPosition(CanvasContainer);
        Vm.CanvasOffsetX = _panOffX + (pos.X - _panStart.X);
        Vm.CanvasOffsetY = _panOffY + (pos.Y - _panStart.Y);
    }

    private void Canvas_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Vm == null) return;

        double oldScale = Vm.CanvasScale;
        double delta = e.Delta > 0 ? 0.1 : -0.1;
        double newScale = Math.Clamp(Math.Round(oldScale + delta, 2), 0.1, 4.0);
        if (Math.Abs(newScale - oldScale) < 0.001) { e.Handled = true; return; }

        var mouse = e.GetPosition(CanvasContainer);
        double cx = (mouse.X - Vm.CanvasOffsetX) / oldScale;
        double cy = (mouse.Y - Vm.CanvasOffsetY) / oldScale;

        Vm.CanvasScale = newScale;
        Vm.CanvasOffsetX = mouse.X - cx * newScale;
        Vm.CanvasOffsetY = mouse.Y - cy * newScale;
        e.Handled = true;
    }

    /// <summary>自适应：整张脑图缩放并居中。</summary>
    public void FitToView()
    {
        if (Vm == null || Vm.VisibleNodes.Count == 0) return;

        double vw = CanvasContainer.ActualWidth;
        double vh = CanvasContainer.ActualHeight;
        if (vw <= 1 || vh <= 1) return;

        var bounds = Layout.MindLayoutEngine.Bounds(Vm.VisibleNodes);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        double margin = 60;
        double scale = Math.Min((vw - margin) / bounds.Width, (vh - margin) / bounds.Height);
        scale = Math.Clamp(Math.Round(scale, 2), 0.15, 1.6);

        Vm.CanvasScale = scale;
        Vm.CanvasOffsetX = (vw - bounds.Width * scale) / 2 - bounds.X * scale;
        Vm.CanvasOffsetY = (vh - bounds.Height * scale) / 2 - bounds.Y * scale;
    }

    // ══════════════════════════════════════════════════════
    // 节点交互
    // ══════════════════════════════════════════════════════

    private void Node_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (sender is not FrameworkElement fe || fe.DataContext is not MindNode node || Vm == null) return;

        Vm.SelectNodeCommand.Execute(node);

        _draggingNode = node;
        _dragStart = e.GetPosition(MainCanvas);
        _hasDragged = false;
        _dragOriginalZ = node.ZIndex;
        fe.CaptureMouse();
        e.Handled = true;
    }

    private void Node_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingNode == null || Vm == null || e.LeftButton != MouseButtonState.Pressed) return;

        var pos = e.GetPosition(MainCanvas);

        if (!_hasDragged)
        {
            if (Math.Abs(pos.X - _dragStart.X) < 3 && Math.Abs(pos.Y - _dragStart.Y) < 3) return;
            _hasDragged = true;
            _draggingNode.IsBeingDragged = true;
            _draggingNode.ZIndex = 9999;   // 拖拽时置顶，避免被遮挡而“看起来消失”
        }

        // 以鼠标为中心摆放节点（X/Y 为可通知属性，界面会实时跟随）
        _draggingNode.X = pos.X - _draggingNode.W / 2;
        _draggingNode.Y = pos.Y - _draggingNode.H / 2;

        UpdateSnapTarget(pos);

        // 只就地更新与被拖节点相关的连线，避免整图重建造成的卡顿
        var now = DateTime.UtcNow;
        if ((now - _lastEdgeRefresh).TotalMilliseconds >= 16)
        {
            Vm.RefreshEdgesForDrag(_draggingNode);
            _lastEdgeRefresh = now;
        }

        e.Handled = true;
    }

    private void Node_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe) fe.ReleaseMouseCapture();
        if (Vm == null) { _draggingNode = null; _potentialParent = null; _hasDragged = false; return; }

        var node = _draggingNode;
        var target = _potentialParent;
        bool dragged = _hasDragged;

        // 先清状态，避免后面的重排把鼠标事件又引回来
        _draggingNode = null;
        _potentialParent = null;
        _hasDragged = false;

        if (node != null)
        {
            node.IsBeingDragged = false;
            node.ZIndex = _dragOriginalZ;

            if (target != null)
            {
                target.IsPotentialParent = false;
                Vm.Reparent(node, target);
            }
            else if (dragged)
            {
                // 没有吸附到主题 = 用户只是想把这个主题挪个地方 → 自由摆放。
                // 只把被拖的节点标成手工坐标还不够，EnableFreePlacement 会把全图当前坐标
                // 一次性「认领」下来，所以其余主题不会被重排，只有它停在你放下的位置。
                node.HasManualPosition = true;
                Vm.EnableFreePlacement();
                Vm.StatusText = "已自由摆放（已切到自由布局，可从顶部布局下拉切回自动排布）";
            }
        }

        e.Handled = true;
    }

    private void UpdateSnapTarget(Point mousePos)
    {
        if (Vm == null || _draggingNode == null) return;

        MindNode? best = null;
        double minDist = 110;

        foreach (var node in Vm.VisibleNodes)
        {
            if (ReferenceEquals(node, _draggingNode)) continue;

            // 只能挂到「不是自己后代」的主题上。之前的判断写反了：
            // 它排除了父节点/祖先（正是最常拖回去的对象），却放行了子节点（挂上去立刻成环→卡死）。
            if (node.IsDescendantOf(_draggingNode)) continue;

            double cx = node.X + node.W / 2;
            double cy = node.Y + node.H / 2;
            double d = Math.Sqrt(Math.Pow(cx - mousePos.X, 2) + Math.Pow(cy - mousePos.Y, 2));
            if (d < minDist) { minDist = d; best = node; }
        }

        if (!ReferenceEquals(_potentialParent, best))
        {
            if (_potentialParent != null) _potentialParent.IsPotentialParent = false;
            _potentialParent = best;
            if (_potentialParent != null) _potentialParent.IsPotentialParent = true;
        }
    }

    private void Node_MouseEnter(object sender, MouseEventArgs e)
    {
        // 预留：悬停动效
    }

    private void Node_MouseLeave(object sender, MouseEventArgs e) { }

    private void CollapseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MindNode node } && Vm != null)
        {
            Vm.ToggleCollapseCommand.Execute(node);
            e.Handled = true;
        }
    }

    private void Node_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not MindNode node || Vm == null) return;

        Vm.SelectNodeCommand.Execute(node);

        var menu = new ContextMenu();

        var addRight = new MenuItem { Header = "添加子主题（右）  [Tab]" };
        addRight.Click += (_, _) => Vm.AddChildRightCommand.Execute(node);

        var addLeft = new MenuItem { Header = "添加子主题（左）" };
        addLeft.Click += (_, _) => Vm.AddChildLeftCommand.Execute(node);

        var addSibling = new MenuItem { Header = "添加同级主题  [Enter]" };
        addSibling.Click += (_, _) => Vm.AddSiblingCommand.Execute(node);

        var rename = new MenuItem { Header = "重命名  [F2]" };
        rename.Click += (_, _) => node.IsEditing = true;

        var collapse = new MenuItem { Header = node.IsCollapsed ? "展开子主题  [空格]" : "折叠子主题  [空格]" };
        collapse.Click += (_, _) => Vm.ToggleCollapseCommand.Execute(node);

        var note = new MenuItem { Header = "编辑备注" };
        note.Click += (_, _) => SideCol.Width = new GridLength(250);

        var delete = new MenuItem { Header = "删除主题  [Del]" };
        delete.Click += (_, _) => Vm.DeleteNodeCommand.Execute(node);

        menu.Items.Add(addRight);
        menu.Items.Add(addLeft);
        menu.Items.Add(addSibling);
        menu.Items.Add(new Separator());
        menu.Items.Add(rename);
        menu.Items.Add(collapse);
        menu.Items.Add(note);
        menu.Items.Add(new Separator());
        menu.Items.Add(delete);

        menu.IsOpen = true;
        e.Handled = true;
    }

    // ══════════════════════════════════════════════════════
    // 节点文本编辑
    // ══════════════════════════════════════════════════════

    private void EditBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: MindNode node }) return;
        if (e.Key is Key.Enter or Key.Escape)
        {
            node.IsEditing = false;
            Vm?.CommitEdit(node);
            e.Handled = true;
        }
    }

    private void EditBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: MindNode node })
        {
            node.IsEditing = false;
            Vm?.CommitEdit(node);
        }
    }
}
