using Core.Models;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TestModule.ViewModels;

namespace TestModule.Views;

public partial class FlowView : UserControl
{
    private FlowViewModel? _vm;

    // 拖拽状态
    private bool _isDraggingNode = false;
    private FlowNode? _draggingNode;
    private Point _dragOffset;
    private Point _lastDragPos;

    // ── 画布平移 ──
    private bool _isPanning;
    private Point _panStart;
    private double _panStartX;
    private double _panStartY;

    // ── 配置列宽 ──
    private const double ConfigPanelWidth = 280;

    public FlowView()
    {
        InitializeComponent();

        this.Loaded += (s, e) =>
        {
            _vm = (FlowViewModel)DataContext;
            if (_vm == null) return;
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.RequestFocusOnNodes = FocusOnNodes;
            _vm.Attach();
        };

        this.Unloaded += (s, e) =>
        {
            if (_vm == null) return;
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.Detach();
            _vm = null;
        };

        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        MainCanvas.Width = 20000;
        MainCanvas.Height = 20000;

        if (_vm != null)
        {
            // 2. 检查是否有节点。如果有，尝试居中到节点群
            FocusOnNodes();

            _vm.RefreshConnectionPoints();
        }

        // 初始同步配置面板列宽
        UpdateConfigColumnWidth(_vm?.ShowConfigPanel == true);
    }

    private void FocusOnNodes()
    {
        if (_vm == null) return;

        double viewW = CanvasContainer.ActualWidth > 0 ? CanvasContainer.ActualWidth : 800;
        double viewH = CanvasContainer.ActualHeight > 0 ? CanvasContainer.ActualHeight : 600;

        if (!_vm.Graph.Nodes.Any())
        {
            _vm.CanvasScale = 1.0;
            _vm.CanvasOffsetX = viewW / 2;
            _vm.CanvasOffsetY = viewH / 2;
            return;
        }

        var minX = _vm.Graph.Nodes.Min(n => n.X);
        var minY = _vm.Graph.Nodes.Min(n => n.Y);
        var maxX = _vm.Graph.Nodes.Max(n => n.X + n.Width);
        var maxY = _vm.Graph.Nodes.Max(n => n.Y + n.Height);

        double nodesW = maxX - minX + 120;   // 左右各 60px 留白
        double nodesH = maxY - minY + 120;

        // 计算恰好放入视口的缩放比，最大不超过 1.0（不强制放大）
        double scale = Math.Clamp(Math.Min(viewW / nodesW, viewH / nodesH), 0.3, 1.0);
        _vm.CanvasScale = scale;

        double centerX = (minX + maxX) / 2.0;
        double centerY = (minY + maxY) / 2.0;

        // 变换公式：screenX = canvasX * scale + offsetX
        // 令 centerX * scale + offsetX = viewW / 2 → offsetX = viewW/2 - centerX*scale
        _vm.CanvasOffsetX = viewW / 2.0 - centerX * scale;
        _vm.CanvasOffsetY = viewH / 2.0 - centerY * scale;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            // 修复3：配置面板真正隐藏（通过列宽为0实现）
            case nameof(FlowViewModel.ShowConfigPanel):
                Dispatcher.Invoke(() =>
                    UpdateConfigColumnWidth(_vm?.ShowConfigPanel == true));
                break;
        }
    }

    private void UpdateConfigColumnWidth(bool show)
    {
        if (ConfigCol == null) return;
        ConfigCol.Width = show
            ? new GridLength(ConfigPanelWidth)
            : new GridLength(0);
    }

    // 画布鼠标事件
    private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;

        foreach (var c in _vm.Graph.Connections)
            c.IsSelected = false;

        if (e.Source == MainCanvas)
        {
            _vm.DeselectAllCommand.Execute();   // 现已调用 ClearAllSelection，正确清除多选
            _isPanning = true;
            _panStart = e.GetPosition(CanvasContainer);
            _panStartX = _vm.CanvasOffsetX;
            _panStartY = _vm.CanvasOffsetY;
            MainCanvas.CaptureMouse();
            e.Handled = true;
        }
    }

    private void Canvas_MouseMove111(object sender, MouseEventArgs e)
    {
        if (_vm == null) return;

        // 优先级 1：连线拖拽
        if (_vm.IsConnecting)
        {
            _vm.UpdateConnectionDrag(e.GetPosition(MainCanvas));
            return;
        }

        // 优先级 2：节点拖拽（支持多选同步移动）
        if (_isDraggingNode && _draggingNode != null && e.LeftButton == MouseButtonState.Pressed)
        {
            var pos = e.GetPosition(MainCanvas);

            if (_vm.SelectedNodes.Count > 1 && _vm.SelectedNodes.Contains(_draggingNode))
            {
                // ── 多选：所有选中节点按鼠标增量同步移动 ──
                double dx = pos.X - _lastDragPos.X;
                double dy = pos.Y - _lastDragPos.Y;
                foreach (var node in _vm.SelectedNodes)
                {
                    node.X += dx;
                    node.Y += dy;
                }
            }
            else
            {
                // ── 单选：绝对坐标定位 ──
                _draggingNode.X = pos.X - _dragOffset.X;
                _draggingNode.Y = pos.Y - _dragOffset.Y;
            }

            _lastDragPos = pos;                 // ← 更新增量基准
            _vm.RefreshConnectionPoints();
            return;
        }

        // 优先级 3：画布平移
        if (_isPanning && e.LeftButton == MouseButtonState.Pressed)
        {
            var curr = e.GetPosition(CanvasContainer);
            _vm.CanvasOffsetX = _panStartX + (curr.X - _panStart.X);
            _vm.CanvasOffsetY = _panStartY + (curr.Y - _panStart.Y);
        }
    }

    private void Canvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_vm == null) return;

        // 优先级 1：连线拖拽
        if (_vm.IsConnecting)
        {
            _vm.UpdateConnectionDrag(e.GetPosition(MainCanvas));
            return;
        }

        // 优先级 2：节点拖拽
        if (_isDraggingNode && _draggingNode != null && e.LeftButton == MouseButtonState.Pressed)
        {
            // ✅ 统一用逻辑坐标
            var posInContainer = e.GetPosition(CanvasContainer);
            var logicX = (posInContainer.X - _vm.CanvasOffsetX) / _vm.CanvasScale;
            var logicY = (posInContainer.Y - _vm.CanvasOffsetY) / _vm.CanvasScale;

            if (_vm.SelectedNodes.Count > 1 && _vm.SelectedNodes.Contains(_draggingNode))
            {
                // 多选：按逻辑坐标增量移动
                double dx = logicX - _lastDragPos.X;
                double dy = logicY - _lastDragPos.Y;
                foreach (var node in _vm.SelectedNodes)
                {
                    node.X += dx;
                    node.Y += dy;
                }
            }
            else
            {
                // 单选：绝对逻辑坐标定位
                _draggingNode.X = logicX - _dragOffset.X;
                _draggingNode.Y = logicY - _dragOffset.Y;
            }

            _lastDragPos = new Point(logicX, logicY);
            _vm.RefreshConnectionPoints();
            return;
        }

        // 优先级 3：画布平移（不变）
        if (_isPanning && e.LeftButton == MouseButtonState.Pressed)
        {
            var curr = e.GetPosition(CanvasContainer);
            _vm.CanvasOffsetX = _panStartX + (curr.X - _panStart.X);
            _vm.CanvasOffsetY = _panStartY + (curr.Y - _panStart.Y);
        }
    }


    // ── Canvas 鼠标左键抬起 ──
    private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;

        if (_vm.IsConnecting)
        {
            MainCanvas.ReleaseMouseCapture();
            //var posInCanvas = e.GetPosition(MainCanvas);


            // Canvas_MouseLeftButtonUp 里
            var posInContainer = e.GetPosition(CanvasContainer);
            var logicX = (posInContainer.X - _vm.CanvasOffsetX) / _vm.CanvasScale;
            var logicY = (posInContainer.Y - _vm.CanvasOffsetY) / _vm.CanvasScale;
            var posInCanvas = new Point(logicX, logicY);

            var targetId = FindNodeAtPoint(posInCanvas);
            // ... 后续 FindNodeAtPoint 和 ShowQuickAddMenu 用 posInCanvas

            string sourceNodeId = _vm.ConnectingFromNode;
            string sourcePortId = _vm.ConnectingFromPort;

            if (!string.IsNullOrEmpty(targetId) && targetId != sourceNodeId)
                _vm.FinishConnection(targetId);
            else
            {
                _vm.CancelConnection();
                ShowQuickAddMenu(posInCanvas, sourceNodeId, sourcePortId);
            }
            e.Handled = true;
            return;
        }

        if (_isDraggingNode)
        {
            _isDraggingNode = false;
            _draggingNode = null;
            MainCanvas.ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (_isPanning)
        {
            _isPanning = false;
            MainCanvas.ReleaseMouseCapture();
            e.Handled = true;
        }
    }


    private void Connection_Click(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return; // ✅ 加这行
        if (sender is FrameworkElement fe && fe.DataContext is FlowConnection conn)
        {
            bool isCtrl = Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl);

            if (isCtrl)
            {
                // ✅ Ctrl+Click 多选，切换选中状态
                conn.IsSelected = !conn.IsSelected;
            }
            else
            {
                // 单击：取消所有连线选中，只选当前
                foreach (var c in _vm.Graph.Connections)
                    c.IsSelected = false;

                // 同时取消节点选中
                _vm.ClearAllSelection();

                conn.IsSelected = true;
            }

            e.Handled = true;
        }
    }




    // 增加参数接收起始节点和端口 ID
    private void ShowQuickAddMenu(Point pos, string fromNodeId, string fromPortId)
    {
        if (_vm == null) return;

        var menu = new ContextMenu();

        foreach (var template in _vm.NodeTemplates)
        {
            var item = new System.Windows.Controls.MenuItem
            {
                Header = $"{template.Icon} {template.Name}",
                Padding = new Thickness(5, 8, 15, 8)
            };

            item.Click += (s, e) =>
            {
                // 1. 创建新节点
                var newNode = _vm.QuickAddNodeAt(template, pos.X - 90, pos.Y - 22);

                // 2. ✅ 手动建立连线（因为此时 VM 里的 IsConnecting 已经是 false 了）
                if (newNode != null)
                {
                    _vm.ManualConnect(fromNodeId, fromPortId, newNode.Id);
                }
            };
            menu.Items.Add(item);
        }

        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void Canvas_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_vm == null) return;

        // 以鼠标位置为缩放中心
        var mouseInContainer = e.GetPosition(CanvasContainer);
        var delta = e.Delta > 0 ? 0.1 : -0.1;
        var oldScale = _vm.CanvasScale;
        var newScale = Math.Clamp(oldScale + delta, 0.3, 3.0);
        var ratio = newScale / oldScale;

        _vm.CanvasOffsetX = mouseInContainer.X - ratio * (mouseInContainer.X - _vm.CanvasOffsetX);
        _vm.CanvasOffsetY = mouseInContainer.Y - ratio * (mouseInContainer.Y - _vm.CanvasOffsetY);
        _vm.CanvasScale = newScale;

        e.Handled = true;
    }

    private void Canvas_RightClick(object sender, MouseButtonEventArgs e) { }

    // 节点鼠标事件
    private void NodeGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is FlowNode node)
        {
            node.ActualRenderHeight = e.NewSize.Height;
            _vm?.UpdateConnectionPoints(node);
        }
    }

    private void Node_MouseLeftButtonDown111(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        if (e.OriginalSource is System.Windows.Shapes.Ellipse) return;

        if (sender is FrameworkElement fe && fe.DataContext is FlowNode node)
        {
            bool isCtrl = Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl);

            if (isCtrl)
            {
                // Ctrl + 单击：切换选中状态（追加或取消）
                _vm.ToggleSelection(node);
                e.Handled = true;
                return;
            }

            // 普通单击：如果点到的节点不在已选集合中，先全部清除
            if (!_vm.SelectedNodes.Contains(node))
                _vm.ClearAllSelection();

            node.IsSelected = true;
            if (!_vm.SelectedNodes.Contains(node))
                _vm.SelectedNodes.Add(node);

            _vm.SelectedNode = node;
            _vm.ShowConfigPanel = true;
            _vm.NotifyMultiSelectChanged();

            // 启动拖拽
            this.Focus();
            _isDraggingNode = true;
            _draggingNode = node;

            var pos = e.GetPosition(MainCanvas);
            _dragOffset = new Point(pos.X - node.X, pos.Y - node.Y);
            _lastDragPos = pos;                 // ← 初始化增量基准

            MainCanvas.CaptureMouse();
            e.Handled = true;
        }
    }

    private void Node_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        if (e.OriginalSource is System.Windows.Shapes.Ellipse) return;

        if (sender is FrameworkElement fe && fe.DataContext is FlowNode node)
        {
            bool isCtrl = Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl);

            if (isCtrl)
            {
                _vm.ToggleSelection(node);
                e.Handled = true;
                return;
            }

            if (!_vm.SelectedNodes.Contains(node))
                _vm.ClearAllSelection();

            node.IsSelected = true;
            if (!_vm.SelectedNodes.Contains(node))
                _vm.SelectedNodes.Add(node);

            _vm.SelectedNode = node;
            _vm.ShowConfigPanel = true;
            _vm.NotifyMultiSelectChanged();

            this.Focus();
            _isDraggingNode = true;
            _draggingNode = node;

            // ✅ 从 CanvasContainer 取坐标，反算逻辑坐标
            var posInContainer = e.GetPosition(CanvasContainer);
            var logicX = (posInContainer.X - _vm.CanvasOffsetX) / _vm.CanvasScale;
            var logicY = (posInContainer.Y - _vm.CanvasOffsetY) / _vm.CanvasScale;

            _dragOffset = new Point(logicX - node.X, logicY - node.Y);
            _lastDragPos = new Point(logicX, logicY); // 多选增量基准也用逻辑坐标

            MainCanvas.CaptureMouse();
            e.Handled = true;
        }
    }


    private void Node_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // 统一由 Canvas_MouseLeftButtonUp 处理
    }

    private void Node_MouseMove(object sender, MouseEventArgs e)
    {
        // 统一由 Canvas_MouseMove 处理
    }

    private static Style CreateElementStyle()
    {
        var style = new Style(typeof(System.Windows.Controls.MenuItem));
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(5)));
        return style;
    }

    private void Node_RightClick111(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        if (sender is FrameworkElement fe && fe.DataContext is FlowNode node)
        {
            var menu = new ContextMenu();

            var del = new System.Windows.Controls.MenuItem { Header = "🗑 删除节点", Style = CreateElementStyle() };
            del.Click += (_, _) => _vm.DeleteNodeCommand.Execute(node);
            menu.Items.Add(del);

            var cfg = new System.Windows.Controls.MenuItem { Header = "⚙ 配置节点" };
            cfg.Click += (_, _) => _vm.SelectNodeCommand.Execute(node);
            menu.Items.Add(cfg);

            fe.ContextMenu = menu;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }


    private void Node_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        if (sender is FrameworkElement fe && fe.DataContext is FlowNode node)
        {
            var menu = new ContextMenu();

            // ✅ 判断是否多选
            int selectedCount = _vm.SelectedNodes.Count;
            bool isMulti = selectedCount > 1 && _vm.SelectedNodes.Contains(node);

            if (isMulti)
            {
                // 多选状态：显示批量操作
                var delAll = new System.Windows.Controls.MenuItem
                {
                    Header = $"🗑 删除选中的 {selectedCount} 个节点",
                    Style = CreateElementStyle()
                };
                delAll.Click += (_, _) => _vm.DeleteCommand.Execute();
                menu.Items.Add(delAll);

                menu.Items.Add(new Separator());

                // 对齐菜单
                var alignMenu = new System.Windows.Controls.MenuItem { Header = "⊞ 对齐" };
                alignMenu.Items.Add(MakeAlignItem("↑ 顶部对齐", "Top"));
                alignMenu.Items.Add(MakeAlignItem("↓ 底部对齐", "Bottom"));
                alignMenu.Items.Add(MakeAlignItem("← 左对齐", "Left"));
                alignMenu.Items.Add(MakeAlignItem("→ 右对齐", "Right"));
                alignMenu.Items.Add(MakeAlignItem("— 水平居中", "CenterH"));
                alignMenu.Items.Add(MakeAlignItem("| 垂直居中", "CenterV"));
                alignMenu.Items.Add(new Separator());
                alignMenu.Items.Add(MakeAlignItem("⇔ 横向等间距", "DistH"));
                alignMenu.Items.Add(MakeAlignItem("⇕ 纵向等间距", "DistV"));
                menu.Items.Add(alignMenu);
            }
            else
            {
                // 单选状态
                var del = new System.Windows.Controls.MenuItem
                {
                    Header = "🗑 删除节点",
                    Style = CreateElementStyle()
                };
                del.Click += (_, _) => _vm.DeleteNodeCommand.Execute(node);
                menu.Items.Add(del);

                var cfg = new System.Windows.Controls.MenuItem { Header = "⚙ 配置节点" };
                cfg.Click += (_, _) => _vm.SelectNodeCommand.Execute(node);
                menu.Items.Add(cfg);
            }

            fe.ContextMenu = menu;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    // ✅ 辅助方法：生成对齐菜单项
    private System.Windows.Controls.MenuItem MakeAlignItem(string header, string param)
    {
        var item = new System.Windows.Controls.MenuItem { Header = header };
        item.Click += (_, _) => _vm?.AlignCommand.Execute(param);
        return item;
    }



    private void OutputPort_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        if (sender is FrameworkElement fe && fe.DataContext is NodePort port)
        {
            // ✅ 核心修复：直接使用端口 UI 元素的中心点作为连线起点
            // 这比手动计算索引更准确，因为它考虑了 UI 的实际渲染位置
            Point centerInEllipse = new Point(fe.ActualWidth / 2, fe.ActualHeight / 2);
            Point startPointInCanvas = fe.TranslatePoint(centerInEllipse, MainCanvas);

            _vm.BeginConnection(port.OwnerNodeId, port.Id, startPointInCanvas);

            MainCanvas.CaptureMouse();
            e.Handled = true;
        }
    }

    private void InputPort_MouseDown(object sender, MouseButtonEventArgs e) { }

    private string FindNodeAtPoint(Point posInCanvas)
    {
        foreach (var node in _vm!.Graph.Nodes)
        {
            // 判定范围：节点本体
            var hitRect = new Rect(node.X, node.Y, node.Width, node.Height);

            // 稍微扩充一点点边缘便于触发 (例如 5 像素)
            hitRect.Inflate(5, 5);

            if (hitRect.Contains(posInCanvas))
                return node.Id;
        }
        return "";
    }

    // 连线右键
    private void Connection_RightClick111(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        if (sender is FrameworkElement fe && fe.DataContext is FlowConnection conn)
        {
            var menu = new ContextMenu();
            var del = new System.Windows.Controls.MenuItem { Header = "🗑 删除连线" };
            del.Click += (_, _) => _vm.DeleteConnectionCommand.Execute(conn);
            menu.Items.Add(del);
            fe.ContextMenu = menu;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    private void Connection_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        if (sender is FrameworkElement fe && fe.DataContext is FlowConnection conn)
        {
            var menu = new ContextMenu();

            // ✅ 判断是否有多条连线选中
            int selectedCount = _vm.Graph.Connections.Count(c => c.IsSelected);
            bool isMulti = selectedCount > 1 && conn.IsSelected;

            if (isMulti)
            {
                // 多选：批量删除
                var delAll = new System.Windows.Controls.MenuItem
                {
                    Header = $"🗑 删除选中的 {selectedCount} 条连线"
                };
                delAll.Click += (_, _) => _vm.DeleteSelectedConnections();
                menu.Items.Add(delAll);
            }
            else
            {
                // 单选：删除当前连线
                var del = new System.Windows.Controls.MenuItem { Header = "🗑 删除连线" };
                del.Click += (_, _) => _vm.DeleteConnectionCommand.Execute(conn);
                menu.Items.Add(del);
            }

            fe.ContextMenu = menu;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    // 日志面板按钮
    private void CloseLog_Click(object sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.ShowLogPanel = false;
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.RunLog = "";
    }

    // 1. 当用户在工具箱按下鼠标并移动时，启动拖拽
    private void ToolboxItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is NodeTemplate template)
        {
            // 包装数据
            DataObject data = new DataObject(typeof(NodeTemplate), template);

            // 启动拖放操作
            DragDrop.DoDragDrop(fe, data, DragDropEffects.Copy);
        }
    }

    private void CanvasContainer_Drop111(object sender, DragEventArgs e)
    {
        if (_vm == null) return;

        if (e.Data.GetDataPresent(typeof(NodeTemplate)))
        {
            var template = e.Data.GetData(typeof(NodeTemplate)) as NodeTemplate;
            if (template == null) return;

            // 1. 获取鼠标相对于 MainCanvas 的准确位置 (已处理缩放和平移)
            Point dropPoint = e.GetPosition(MainCanvas);

            // 2. 计算居中坐标 
            // 假设节点默认宽度 180，高度 80 (与你重构后的模型一致)
            double targetX = dropPoint.X - 90;
            double targetY = dropPoint.Y - 40;

            // 3. 调用我们定义的辅助方法 (见下方)
            AddNodeAtPosition(template, targetX, targetY);

            e.Handled = true;
        }
    }

    private void CanvasContainer_Drop(object sender, DragEventArgs e)
    {
        if (_vm == null) return;

        if (e.Data.GetDataPresent(typeof(NodeTemplate)))
        {
            var template = e.Data.GetData(typeof(NodeTemplate)) as NodeTemplate;
            if (template == null) return;

            // ✅ 从 CanvasContainer 取坐标，反算逻辑坐标
            var posInContainer = e.GetPosition(CanvasContainer);
            var logicX = (posInContainer.X - _vm.CanvasOffsetX) / _vm.CanvasScale;
            var logicY = (posInContainer.Y - _vm.CanvasOffsetY) / _vm.CanvasScale;

            AddNodeAtPosition(template, logicX - 90, logicY - 40);
            e.Handled = true;
        }
    }


    // 在 View 中定义的辅助方法，负责桥接 View 的坐标和 ViewModel 的逻辑
    private void AddNodeAtPosition(NodeTemplate template, double x, double y)
    {
        // 调用 ViewModel 中新封装的“带坐标添加”方法
        _vm.AddNodeAt(template, x, y);
    }

    private void UserControl_PreviewKeyDown111(object sender, KeyEventArgs e)
    {
        if (_vm == null) return;

        // 文本框获焦时不拦截（允许正常编辑）
        if (Keyboard.FocusedElement is TextBox) return;

        switch (e.Key)
        {
            // ── Delete：批量删除选中节点 ──
            case Key.Delete:
                _vm.DeleteCommand.Execute();
                e.Handled = true;
                break;

            // ── Escape：取消全部选中 ──
            case Key.Escape:
                _vm.ClearAllSelection();
                e.Handled = true;
                break;

            // ── Ctrl + A：全选所有节点 ──
            case Key.A when Keyboard.Modifiers == ModifierKeys.Control:
                _vm.ClearAllSelection();                        // 先清空，避免重复添加
                foreach (var node in _vm.Graph.Nodes)
                {
                    node.IsSelected = true;
                    _vm.SelectedNodes.Add(node);
                }
                _vm.SelectedNode = _vm.Graph.Nodes.LastOrDefault();
                _vm.ShowConfigPanel = _vm.SelectedNode != null;
                _vm.NotifyMultiSelectChanged();
                e.Handled = true;
                break;
        }
    }


    private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm == null) return;

        // 文本框获焦时不拦截
        if (Keyboard.FocusedElement is TextBox) return;

        switch (e.Key)
        {
            case Key.Delete:
                // ✅ 先判断有没有选中的连线
                bool hasSelectedConn = _vm.Graph.Connections.Any(c => c.IsSelected);
                if (hasSelectedConn)
                {
                    _vm.DeleteSelectedConnections();
                    e.Handled = true;
                }
                else
                {
                    // 没有选中连线，走节点删除
                    _vm.DeleteCommand.Execute();
                    e.Handled = true;
                }
                break;

            case Key.Escape:
                // ✅ 同时取消连线和节点选中
                foreach (var c in _vm.Graph.Connections)
                    c.IsSelected = false;
                _vm.ClearAllSelection();
                e.Handled = true;
                break;

            case Key.A when Keyboard.Modifiers == ModifierKeys.Control:
                _vm.ClearAllSelection();
                foreach (var node in _vm.Graph.Nodes)
                {
                    node.IsSelected = true;
                    _vm.SelectedNodes.Add(node);
                }
                _vm.SelectedNode = _vm.Graph.Nodes.LastOrDefault();
                _vm.ShowConfigPanel = _vm.SelectedNode != null;
                _vm.NotifyMultiSelectChanged();
                e.Handled = true;
                break;
        }
    }


}
