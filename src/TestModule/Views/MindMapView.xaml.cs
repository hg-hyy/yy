using Core.Models;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TestModule.ViewModels;

namespace TestModule.Views;

public partial class MindMapView : UserControl
{

    private MindMapNode? _potentialParent; // 记录当前悬停的潜在父节点

    // 与 ViewModel 共享常量（或直接写字面量）
    private const double DragVisualWidth = MindMapViewModel.DragVisualWidth;
    private const double DragVisualHeight = MindMapViewModel.DragVisualHeight;

    // 节流时间戳
    private DateTime _lastConnRefresh = DateTime.MinValue;
    private MindMapViewModel Vm => (MindMapViewModel)DataContext;

    // 画布平移状态
    private bool _isPanning;
    private Point _panStart;
    private double _panOffX, _panOffY;

    // 节点拖拽状态
    private MindMapNode? _draggingNode;
    private Point _dragStartInCanvas;  // 鼠标按下时在 Canvas 中的坐标
    private double _nodeOrigX, _nodeOrigY;
    private bool _hasDragged;          // 是否真的发生了拖拽

    public MindMapView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MindMapViewModel vm) return;

        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.HasSelectedNode))
                StyleCol.Width = new GridLength(vm.HasSelectedNode ? 240 : 0);
        };
    }

    private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 编辑框内不拦截（让 TextBox 正常处理 Delete、BackSpace）
        if (Keyboard.FocusedElement is TextBox) return;

        switch (e.Key)
        {
            case Key.Tab:
                if (Vm.SelectedNode != null)
                {
                    Vm.AddChildCommand.Execute(Vm.SelectedNode);
                    e.Handled = true;
                }
                break;

            case Key.Enter:
                if (Vm.SelectedNode != null)
                {
                    Vm.AddSiblingCommand.Execute(Vm.SelectedNode);
                    e.Handled = true;
                }
                break;

            case Key.Delete:
            case Key.Back:
                // 直接调用 ViewModel 的删除，不依赖命令绑定
                Vm.DeleteSelected();
                e.Handled = true;
                break;

            case Key.F2:
                if (Vm.SelectedNode != null)
                {
                    Vm.SelectedNode.IsEditing = true;
                    e.Handled = true;
                }
                break;

            case Key.Escape:
                if (Vm.SelectedNode?.IsEditing == true)
                {
                    Vm.SelectedNode.IsEditing = false;
                    Vm.RefreshLayout();
                }
                else
                {
                    Vm.SelectedNode = null;
                }
                e.Handled = true;
                break;
        }
    }

    private void Node_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        this.Focus(); // 强制获取焦点
        if (sender is not FrameworkElement fe
            || fe.DataContext is not MindMapNode node) return;

        // 选中节点（不触发布局）
        Vm.SelectNodeCommand.Execute(node);

        // 准备拖拽
        _draggingNode = node;

        // 1. 提高 ZIndex，确保在最顶层
        _draggingNode.ZIndex = 999;

        _dragStartInCanvas = e.GetPosition(MainCanvas);
        _nodeOrigX = node.X;
        _nodeOrigY = node.Y;
        _hasDragged = false;

        Vm.BeginFreeLayout();
        fe.CaptureMouse();

        // 不设 e.Handled，让右键菜单等事件继续冒泡
        e.Handled = true;
    }

    private void Node_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingNode == null || e.LeftButton != MouseButtonState.Pressed) return;

        var canvasPos = e.GetPosition(MainCanvas);

        if (!_hasDragged)
        {
            double dx0 = Math.Abs(canvasPos.X - _dragStartInCanvas.X);
            double dy0 = Math.Abs(canvasPos.Y - _dragStartInCanvas.Y);
            if (dx0 < 4 && dy0 < 4) return;

            _hasDragged = true;
            _draggingNode.IsBeingDragged = true;

            // ✅ 让视觉小方块(80x32)的中心对齐鼠标
            _nodeOrigX = canvasPos.X - DragVisualWidth / 2;
            _nodeOrigY = canvasPos.Y - DragVisualHeight / 2;
            _dragStartInCanvas = canvasPos;
        }

        // 方向判断
        var root = Vm.MindMap.Root;
        if (_potentialParent != null)
        {
            _draggingNode.IsLeftSide = _potentialParent.Level == 0
                ? canvasPos.X < (_potentialParent.X + _potentialParent.Style.Width / 2)
                : _potentialParent.IsLeftSide;
        }
        else if (_draggingNode.Level == 1 && root != null)
        {
            _draggingNode.IsLeftSide = canvasPos.X < (root.X + root.Style.Width / 2);
        }
        else if (_draggingNode.Parent != null)
        {
            _draggingNode.IsLeftSide = _draggingNode.Parent.IsLeftSide;
        }

        // 更新坐标：基准是鼠标，节点左上角 = 鼠标 - 半个视觉尺寸
        _draggingNode.X = canvasPos.X - DragVisualWidth / 2;
        _draggingNode.Y = canvasPos.Y - DragVisualHeight / 2;

        // 吸附检测（每帧执行，很轻量）
        DoSnappingCheck(canvasPos);

        // ✅ 节流：16ms 刷新一次连线（约60fps）
        var now = DateTime.UtcNow;
        if ((now - _lastConnRefresh).TotalMilliseconds >= 16)
        {
            Vm.RefreshConnectionsOnly();
            _lastConnRefresh = now;
        }

        e.Handled = true;
    }

    private void DoSnappingCheck(Point mousePos)
    {
        MindMapNode? bestParent = null;
        double minDist = 120;

        foreach (var node in Vm.VisibleNodes)
        {
            if (node == _draggingNode || IsDescendant(_draggingNode!, node)) continue;
            double cx = node.X + node.Style.Width / 2;
            double cy = node.Y + node.Style.Height / 2;
            double d = Math.Sqrt(Math.Pow(cx - mousePos.X, 2) + Math.Pow(cy - mousePos.Y, 2));
            if (d < minDist) { minDist = d; bestParent = node; }
        }

        if (_potentialParent != bestParent)
        {
            if (_potentialParent != null) _potentialParent.IsPotentialParent = false;
            _potentialParent = bestParent;
            if (_potentialParent != null) _potentialParent.IsPotentialParent = true;
        }

        if (_potentialParent != null)
        {
            DragGuideLine.Visibility = Visibility.Visible;

            bool toLeft = mousePos.X < (_potentialParent.X + _potentialParent.Style.Width / 2);
            double startX = toLeft
                ? _potentialParent.X
                : _potentialParent.X + _potentialParent.Style.Width;
            double startY = _potentialParent.Y + _potentialParent.Style.Height / 2;

            // 被拖拽节点的视觉左上角
            double nodeLeft = mousePos.X - DragVisualWidth / 2;
            double nodeMidY = mousePos.Y;   // mousePos 就是视觉中心 Y

            // ✅ 连到被拖拽节点视觉边框的中点
            double endX = toLeft ? nodeLeft + DragVisualWidth : nodeLeft;
            double endY = nodeMidY;

            double dx = Math.Abs(endX - startX);
            double cp = Math.Max(dx * 0.5, 20);

            string pathData = toLeft
                ? $"M {startX:F1},{startY:F1} C {startX - cp:F1},{startY:F1} {endX + cp:F1},{endY:F1} {endX:F1},{endY:F1}"
                : $"M {startX:F1},{startY:F1} C {startX + cp:F1},{startY:F1} {endX - cp:F1},{endY:F1} {endX:F1},{endY:F1}";

            // ✅ 直接赋值给 Data，不操作 Figures，最简单可靠
            try { DragGuideLine.Data = Geometry.Parse(pathData); }
            catch { /* 忽略偶发解析异常 */ }
        }
        else
        {
            DragGuideLine.Visibility = Visibility.Collapsed;
            DragGuideLine.Data = null;
        }
    }

    private void Node_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingNode != null)
        {
            _draggingNode.ZIndex = 10;
            _draggingNode.IsBeingDragged = false;  // ✅ 先恢复状态

            if (_potentialParent != null)
            {
                _potentialParent.IsPotentialParent = false;
                Vm.ReparentNode(_draggingNode, _potentialParent);  // 会触发 EndFreeLayout → RefreshLayout
            }
            // 没有吸附目标：保持当前位置（自由布局模式）
        }

        DragGuideLine.Visibility = Visibility.Collapsed;
        DragGuideLine.Data = null;

        _draggingNode = null;
        _potentialParent = null;

        if (sender is FrameworkElement fe) fe.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void Node_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var addLeft = fe.FindName("AddLeftBtn") as UIElement;
        var addRight = fe.FindName("AddRightBtn") as UIElement;
        FadeButton(addLeft, 1.0);
        FadeButton(addRight, 1.0);
    }

    private void Node_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var addLeft = fe.FindName("AddLeftBtn") as UIElement;
        var addRight = fe.FindName("AddRightBtn") as UIElement;
        FadeButton(addLeft, 0.0);
        FadeButton(addRight, 0.0);
    }

    private static void FadeButton(UIElement? btn, double toOpacity)
    {
        if (btn == null) return;
        var anim = new DoubleAnimation(toOpacity,
            TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        btn.BeginAnimation(OpacityProperty, anim);
    }

    private void AddLeft_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is MindMapNode node)
        {
            // 左侧添加：子节点标记为 IsLeftSide = true
            Vm.AddChildToSide(node, isLeft: true);
            e.Handled = true;
        }
    }

    private void AddRight_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is MindMapNode node)
        {
            Vm.AddChildToSide(node, isLeft: false);
            e.Handled = true;
        }
    }

    private void CollapseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MindMapNode node)
        {
            Vm.ToggleExpandCommand.Execute(node);
            e.Handled = true;
        }
    }

    private void NodeText_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount < 2) return;
        if (sender is FrameworkElement fe && fe.DataContext is MindMapNode node)
        {
            node.IsEditing = true;
            // 让 TextBox 获得焦点
            Dispatcher.BeginInvoke(() =>
            {
                if (fe.FindName("EditBox") is TextBox tb)
                {
                    tb.Focus();
                    tb.SelectAll();
                }
            });
            e.Handled = true;
        }
    }

    private void EditBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: MindMapNode node })
        {
            node.IsEditing = false;
            if (!Vm.IsFreeLayout)
                Vm.RefreshLayout();
        }
    }

    private void EditBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: MindMapNode node }) return;
        if (e.Key is Key.Enter or Key.Escape)
        {
            node.IsEditing = false;
            if (!Vm.IsFreeLayout)
                Vm.RefreshLayout();
            e.Handled = true;
        }
    }

    private void Node_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe
            || fe.DataContext is not MindMapNode node) return;

        Vm.SelectNodeCommand.Execute(node);

        var menu = new ContextMenu();

        var addChildItem = new System.Windows.Controls.MenuItem { Header = "添加子主题（右）  [Tab]" };
        addChildItem.Click += (_, _) => Vm.AddChildToSide(node, false);

        var addChildLeftItem = new System.Windows.Controls.MenuItem { Header = "添加子主题（左）" };
        addChildLeftItem.Click += (_, _) => Vm.AddChildToSide(node, true);

        var addSibItem = new System.Windows.Controls.MenuItem { Header = "添加主题  [Enter]" };
        addSibItem.Click += (_, _) => Vm.AddSiblingCommand.Execute(node);

        var renameItem = new System.Windows.Controls.MenuItem { Header = "重命名  [F2]" };
        renameItem.Click += (_, _) => node.IsEditing = true;

        var deleteItem = new System.Windows.Controls.MenuItem { Header = "删除主题  [Del]" };
        deleteItem.Click += (_, _) =>
        {
            // 直接调用，不走命令绑定
            Vm.DeleteSelected();
        };

        menu.Items.Add(addChildItem);
        menu.Items.Add(addChildLeftItem);
        menu.Items.Add(addSibItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(renameItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(deleteItem);

        menu.IsOpen = true;
        e.Handled = true;
    }

    private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        this.Focus(); // 强制获取焦点，使键盘事件生效
        if (e.Source != CanvasContainer && e.Source != MainCanvas) return;

        _isPanning = true;
        _panStart = e.GetPosition(CanvasContainer);
        _panOffX = Vm.CanvasOffsetX;
        _panOffY = Vm.CanvasOffsetY;
        CanvasContainer.CaptureMouse();

        // 点击空白处：取消选中，并恢复自动布局
        Vm.SelectedNode = null;
        Vm.EndFreeLayout();

        e.Handled = true;
    }

    private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _isPanning = false;
        CanvasContainer.ReleaseMouseCapture();
    }

    private void Canvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(CanvasContainer);
        Vm.CanvasOffsetX = _panOffX + (pos.X - _panStart.X);
        Vm.CanvasOffsetY = _panOffY + (pos.Y - _panStart.Y);
    }

    // 以鼠标位置为缩放中心
    private void Canvas_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        double oldScale = Vm.CanvasScale;
        double delta = e.Delta > 0 ? 0.1 : -0.1;
        double newScale = Math.Clamp(
            Math.Round(oldScale + delta, 1), 0.1, 4.0);

        if (Math.Abs(newScale - oldScale) < 0.001) { e.Handled = true; return; }

        var mouse = e.GetPosition(CanvasContainer);

        // 鼠标下的画布坐标（缩放前）
        double cx = (mouse.X - Vm.CanvasOffsetX) / oldScale;
        double cy = (mouse.Y - Vm.CanvasOffsetY) / oldScale;

        Vm.CanvasScale = newScale;

        // 保持鼠标下的点不动
        Vm.CanvasOffsetX = mouse.X - cx * newScale;
        Vm.CanvasOffsetY = mouse.Y - cy * newScale;

        e.Handled = true;
    }

    // 样式面板变更触发刷新
    private void StyleProp_Changed(object sender, EventArgs e)
    {
        // 只在自动布局模式下重排
        if (!Vm.IsFreeLayout)
            Vm.RefreshLayout();
        else
            Vm.RefreshConnectionsOnly();
    }

    // 防止把父节点移到子节点下
    private bool IsDescendant(MindMapNode parent, MindMapNode target)
    {
        foreach (var child in parent.Children)
        {
            if (child == target) return true;
            if (IsDescendant(child, target)) return true;
        }
        return false;
    }

    private void PresetColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hexColor)
        {
            // 1. 更新 ViewModel 中的绑定值
            if (Vm.SelectedStyle != null)
            {
                Vm.SelectedStyle.BorderColor = hexColor;

                // 2. 触发 UI 刷新（如果需要）
                Vm.RefreshConnectionsOnly();
            }

            // 3. 自动关闭弹窗
            ColorPickerBtn.IsChecked = false;
        }
    }

    private void PresetBgColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string colorStr)
        {
            if (Vm.SelectedNode != null)
            {
                // 如果是透明，SelectedNode.Color 存为 "Transparent"
                Vm.SelectedNode.Color = colorStr;
                Vm.RefreshConnectionsOnly();

            }
            BgColorPickerBtn.IsChecked = false;
        }
    }

    // 在弹窗中增加一个“更多颜色...”按钮，并在后台触发
    private void MoreColors_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new System.Windows.Forms.ColorDialog();
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            var c = dialog.Color;
            string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            if (Vm.SelectedStyle != null) Vm.SelectedStyle.BorderColor = hex;
        }
    }
}