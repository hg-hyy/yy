using Core.Events;
using Core.Interfaces;
using Core.Models;
using Microsoft.Win32;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Tools.Services;

namespace TestModule.ViewModels;

public class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
            Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Reset));
    }
}

public class MindMapViewModel : BindableBase
{
    private readonly IXMindService _xMindService;
    private readonly IStorageService _storageService;

    private MindMap _mindMap;
    public MindMap MindMap
    {
        get => _mindMap;
        set
        {
            if (SetProperty(ref _mindMap, value))
            {
                if (_mindMap?.Root != null)
                {
                    RebuildParentReferences(_mindMap.Root);
                }
                RefreshLayout(); // 重新布局
            }
        }
    }


    public ObservableCollection<MindMapNode> VisibleNodes { get; } = new();

    //public ObservableCollection<MindMapConnection> Connections { get; } = new();
    public BulkObservableCollection<MindMapConnection> Connections { get; } = new();

    // 缓冲 List
    private readonly List<MindMapConnection> _connBuffer = new();

    // 拖拽时视觉尺寸常量（与 XAML DataTrigger 保持一致）
    internal const double DragVisualWidth = 80;
    internal const double DragVisualHeight = 32;

    // 可用字体列表
    public List<string> AvailableFonts { get; } = new()
    {
        "Microsoft YaHei", "SimSun", "SimHei", "KaiTi",
        "Arial", "Consolas", "Georgia", "Segoe UI", "Tahoma"
    };

    public bool HasSelectedNode => SelectedNode != null;
    public MindMapNodeStyle? SelectedStyle => SelectedNode?.Style;


    public string SelectedNote
    {
        get => SelectedNode?.Note ?? "";
        set { if (SelectedNode != null) SelectedNode.Note = value; }
    }

    // 画布变换（注意：缩放中心跟随鼠标）
    private double _canvasScale = 1.0;
    public double CanvasScale
    {
        get => _canvasScale;
        set => SetProperty(ref _canvasScale, Math.Clamp(value, 0.1, 4.0));
    }

    private double _canvasOffsetX;
    public double CanvasOffsetX
    {
        get => _canvasOffsetX;
        set => SetProperty(ref _canvasOffsetX, value);
    }

    private double _canvasOffsetY;
    public double CanvasOffsetY
    {
        get => _canvasOffsetY;
        set => SetProperty(ref _canvasOffsetY, value);
    }

    private string _statusText = "就绪  |  Tab=添加子主题  Enter=添加主题  F2=重命名  Del=删除";
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    // 新增：是否处于自由拖拽模式（拖拽后不自动排布）
    private bool _isFreeLayout = false;

    public bool IsFreeLayout => _isFreeLayout;
    public void BeginFreeLayout() => _isFreeLayout = true;
    public void EndFreeLayout()
    {
        _isFreeLayout = false;
        RefreshLayout();  // 结束自由模式时重新排布
    }

    // 公开删除方法（供 Code-behind 直接调用，绕开命令绑定问题）
    public void DeleteSelected()
    {
        var node = SelectedNode;
        if (node == null) return;

        if (node.Parent == null)
        {
            // 如果是根节点，不删除
            if (node.Level == 0) return;

            // 核心修复：如果 Parent 为空，尝试在可见节点中通过 ID 寻找它的父节点
            // 这作为最后一道防线
            LogService.Instance.AddLog("MindMap", $"警告：节点 {node.Text} 丢失父级引用，正在尝试找回...", "warning");
            foreach (var p in VisibleNodes)
            {
                if (p.Children.Contains(node))
                {
                    node.Parent = p;
                    break;
                }
            }
        }

        if (node.Parent != null)
        {
            node.Parent.Children.Remove(node);
            SelectedNode = null;
            RefreshLayout();
        }
    }

    // 指定方向添加子节点
    public void AddChildToSide(MindMapNode parent, bool isLeft)
    {
        if (parent == null) return;

        string color = parent.Level + 1 < LevelColors.Length
            ? LevelColors[parent.Level + 1]
            : LevelColors[^1];

        var child = new MindMapNode
        {
            Text = "新子主题",
            Level = parent.Level + 1,
            Color = color,
            Parent = parent,
            // 对于根节点的直接子节点，方向由参数决定
            // 对于其他层级，继承父节点方向
            IsLeftSide = parent.Level == 0 ? isLeft : parent.IsLeftSide,
            Style = new MindMapNodeStyle { Width = 120, Height = 36, FontSize = 13 }
        };

        parent.Children.Add(child);
        parent.IsExpanded = true;
        _isFreeLayout = false;  // 添加节点后恢复自动布局
        RefreshLayout();
        SelectedNode = child;
    }

    // 修改原有 AddChildCommand 调用 AddChildToSide
    private void OnAddChild(MindMapNode? parent)
    {
        if (parent == null) return;
        // 默认右侧，与父节点同方向
        AddChildToSide(parent, parent.IsLeftSide);
    }

    // 修改 SelectedNode setter：不触发 RefreshLayout
    private MindMapNode? _selectedNode;
    public MindMapNode? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (_selectedNode != null) _selectedNode.IsSelected = false;
            SetProperty(ref _selectedNode, value);
            if (value != null) value.IsSelected = true;
            RaisePropertyChanged(nameof(HasSelectedNode));
            RaisePropertyChanged(nameof(SelectedText));
            RaisePropertyChanged(nameof(SelectedNote));
            RaisePropertyChanged(nameof(SelectedStyle));
        }
    }

    // 修改现有属性
    public string SelectedText
    {
        get => SelectedNode?.Text ?? "";
        set
        {
            if (SelectedNode != null)
            {
                SelectedNode.Text = value;
                UpdateNodeSize(SelectedNode); // 文字变了，宽度也要变
                if (!IsFreeLayout) RefreshLayout();
                RaisePropertyChanged();
            }
        }
    }

    // 修改 DeleteNodeCommand 绑定，确保能找到节点
    private void OnDeleteNode(MindMapNode? node)
    {
        if (node == null) return;
        if (node.Parent == null) return; // 根节点不删

        node.Parent.Children.Remove(node);

        if (SelectedNode == node) SelectedNode = null;

        _isFreeLayout = false; // 删除后恢复自动布局
        RefreshLayout();
    }

    // 1. 定义状态属性
    private bool _isNodeTransparent = false;
    public bool IsNodeTransparent
    {
        get => _isNodeTransparent;
        set => SetProperty(ref _isNodeTransparent, value);
    }

    // 2. 定义命令
    public DelegateCommand ToggleNodeTransparentCommand { get; }

    // 命令
    public DelegateCommand ImportXMindCommand { get; }
    public DelegateCommand ExportXMindCommand { get; }
    public DelegateCommand SaveCommand { get; }
    public DelegateCommand NewMapCommand { get; }
    public DelegateCommand ZoomInCommand { get; }
    public DelegateCommand ZoomOutCommand { get; }
    public DelegateCommand ZoomResetCommand { get; }
    public DelegateCommand<MindMapNode> SelectNodeCommand { get; }
    public DelegateCommand<MindMapNode> AddChildCommand { get; }
    public DelegateCommand<MindMapNode> AddSiblingCommand { get; }
    public DelegateCommand<MindMapNode> DeleteNodeCommand { get; }
    public DelegateCommand<MindMapNode> ToggleExpandCommand { get; }
    public DelegateCommand<string> ChangeColorCommand { get; }
    public DelegateCommand RefreshLayoutCommand { get; }

    private IEventAggregator _ea;
    public MindMapViewModel(IXMindService xMindService, IEventAggregator eventAggregator,
        IStorageService storageService)
    {
        _xMindService = xMindService;
        _storageService = storageService;
        _ea = eventAggregator;

        ImportXMindCommand = new DelegateCommand(async () => await OnImport());
        ExportXMindCommand = new DelegateCommand(async () => await OnExport());
        SaveCommand = new DelegateCommand(OnSave);
        NewMapCommand = new DelegateCommand(OnNewMap);

        ZoomInCommand = new DelegateCommand(() => CanvasScale = Math.Round(CanvasScale + 0.1, 1));
        ZoomOutCommand = new DelegateCommand(() => CanvasScale = Math.Round(CanvasScale - 0.1, 1));
        ZoomResetCommand = new DelegateCommand(ResetView);

        SelectNodeCommand = new DelegateCommand<MindMapNode>(node => SelectedNode = node);
        AddChildCommand = new DelegateCommand<MindMapNode>(OnAddChild);
        AddSiblingCommand = new DelegateCommand<MindMapNode>(OnAddSibling);
        DeleteNodeCommand = new DelegateCommand<MindMapNode>(OnDeleteNode);

        ToggleExpandCommand = new DelegateCommand<MindMapNode>(node =>
        {
            if (node == null) return;
            node.IsExpanded = !node.IsExpanded;
            RefreshLayout();
        });

        ChangeColorCommand = new DelegateCommand<string>(color =>
        {
            if (SelectedNode != null && !string.IsNullOrEmpty(color))
            {
                SelectedNode.Color = color;
                RefreshLayout();
            }
        });

        ToggleNodeTransparentCommand = new DelegateCommand(() =>
        {
            IsNodeTransparent = !IsNodeTransparent;
            // 如果需要状态反馈，可以修改 StatusText
            StatusText = IsNodeTransparent ? "节点背景：已切换为透明" : "节点背景：已切换为实色";
        });

        RefreshLayoutCommand = new DelegateCommand(RefreshLayout);

        _ea.GetEvent<SelectMindMapEvent>().Subscribe(OnSelectedMindMap);
        OnNewMap();
    }

    private void OnSelectedMindMap(MindMap mindMap)
    {

        if (mindMap.Root != null)
        {
            MindMap = mindMap;
            SelectedNode = null;
            RefreshLayout();
            ResetView();
            RaisePropertyChanged(nameof(MindMap));
            StatusText = $"已从 Markdown 导入: {mindMap.Title}";
        }

    }

    public void ReparentNode(MindMapNode node, MindMapNode newParent)
    {
        if (node.Parent == newParent)
        {
            EndFreeLayout(); // 如果只是在原来的父节点内挪动，刷一下位置即可
            return;
        }

        // 从旧父节点移除
        node.Parent?.Children.Remove(node);

        // 设置新方向：根据相对于新父节点的水平位置决定
        node.IsLeftSide = (node.X + node.Style.Width / 2) < (newParent.X + newParent.Style.Width / 2);

        // 如果新父节点是 Root，我们保留这个计算的方向。
        // 如果新父节点不是 Root，强制跟随父节点的方向
        if (newParent.Level > 0)
        {
            node.IsLeftSide = newParent.IsLeftSide;
        }

        node.Parent = newParent;
        newParent.Children.Add(node);

        // 递归更新所有子节点的 Level 和颜色
        UpdateSubtreeMetadata(node, newParent.Level + 1);

        newParent.IsExpanded = true;
        EndFreeLayout(); // 触发全自动布局重排
    }

    private void UpdateSubtreeMetadata(MindMapNode node, int newLevel)
    {
        node.Level = newLevel;
        node.Color = newLevel < LevelColors.Length ? LevelColors[newLevel] : LevelColors[^1];
        UpdateNodeSize(node); // 重新计算宽度

        foreach (var child in node.Children)
        {
            child.IsLeftSide = node.IsLeftSide;
            UpdateSubtreeMetadata(child, newLevel + 1);
        }
    }

    // 画布坐标原点（根节点中心）
    private const double CanvasOriginX = 10000;
    private const double CanvasOriginY = 10000;
    private const double XGap = 70;   // 节点水平间距
    private const double YGap = 14;   // 节点垂直间距


    /// 仅刷新连线坐标，不重新布局节点位置（节点拖拽时使用）
    public void RefreshConnectionsOnly()
    {
        _connBuffer.Clear();
        if (MindMap?.Root == null) return;
        CollectConnections(MindMap.Root, _connBuffer);
        Connections.ReplaceAll(_connBuffer);
    }

    private void CollectConnections(MindMapNode node, List<MindMapConnection> list)
    {
        if (!node.IsExpanded || node.Children.Count == 0) return;

        foreach (var child in node.Children)
        {
            // ✅ 关键修复：拖拽中节点的视觉宽高用常量，坐标也必须和视觉一致
            // 被拖拽节点：XAML 把它缩成 80x32，但 X/Y 已经是 mousePos - 40/16
            // 所以锚点用 DragVisualWidth/Height 才能对齐视觉
            double pW = node.IsBeingDragged ? DragVisualWidth : node.Style.Width;
            double pH = node.IsBeingDragged ? DragVisualHeight : node.Style.Height;
            double cW = child.IsBeingDragged ? DragVisualWidth : child.Style.Width;
            double cH = child.IsBeingDragged ? DragVisualHeight : child.Style.Height;

            double srcX = child.IsLeftSide ? node.X : node.X + pW;
            double tgtX = child.IsLeftSide ? child.X + cW : child.X;
            double srcY = node.Y + pH / 2;
            double tgtY = child.Y + cH / 2;

            list.Add(new MindMapConnection
            {
                Color = child.Color,
                Path = BuildBezierPath(srcX, srcY, tgtX, tgtY, child.IsLeftSide)
            });

            CollectConnections(child, list);
        }
    }

    private void AddNodeConnections(MindMapNode node)
    {
        if (node.Children.Count == 0 || !node.IsExpanded) return;

        for (int i = 0; i < node.Children.Count; i++)
        {
            var child = node.Children[i];

            // 获取父子节点当前的实时视觉宽度
            double pW = node.IsBeingDragged ? 80 : node.Style.Width;
            double cW = child.IsBeingDragged ? 80 : child.Style.Width;

            double srcX, tgtX;

            // --- 核心修复逻辑 ---
            if (child.IsLeftSide)
            {
                // 左侧分支：线从父节点的左边出发，连到子节点的右边
                srcX = node.X;
                tgtX = child.X + cW; // 必须加当前宽度，否则线会插在节点左边
            }
            else
            {
                // 右侧分支：线从父节点的右边出发，连到子节点的左边
                srcX = node.X + pW;
                tgtX = child.X;
            }

            double srcY = node.Y + node.Style.Height / 2;
            double tgtY = child.Y + child.Style.Height / 2;


            // --- 🔥 核心修复：防止连线透明 ---
            string lineColor = child.Color;

            // 如果子节点设为了透明，连线不能跟着透明
            if (string.Equals(lineColor, "Transparent", StringComparison.OrdinalIgnoreCase))
            {
                // 逻辑：优先使用父节点的颜色，如果父节点也是透明，则使用默认深灰色
                lineColor = (node.Color != "Transparent") ? node.Color : "#64748B";
            }

            Connections.Add(new MindMapConnection
            {
                Color = lineColor,
                Path = BuildBezierPath(srcX, srcY, tgtX, tgtY, child.IsLeftSide)
            });

            AddNodeConnections(child);
        }
    }

    private string BuildBezierPath(double x1, double y1, double x2, double y2, bool isLeft)
    {
        double dx = Math.Abs(x2 - x1);

        // 改进：根据水平距离动态调整弯曲度，距离越近，线越直
        // dx * 0.5 适合长距离，dx * 0.2 适合短距离
        double cp = dx < 50 ? dx * 0.2 : dx * 0.5;
        cp = Math.Max(cp, 10); // 最小保持 10 的弧度，避免完全直线太死板

        if (isLeft)
            return $"M {x1},{y1} C {x1 - cp},{y1} {x2 + cp},{y2} {x2},{y2}";
        else
            return $"M {x1},{y1} C {x1 + cp},{y1} {x2 - cp},{y2} {x2},{y2}";
    }

    public void RefreshLayout()
    {
        VisibleNodes.Clear();
        Connections.Clear();

        if (MindMap.Root == null) return;

        var root = MindMap.Root;

        // 根节点固定在画布中心
        root.Style.Width = Math.Max(root.Style.Width, 160);
        root.Style.Height = Math.Max(root.Style.Height, 44);
        root.X = CanvasOriginX - root.Style.Width / 2;
        root.Y = CanvasOriginY - root.Style.Height / 2;
        root.IsLeftSide = false;
        VisibleNodes.Add(root);

        if (root.Children.Count == 0) return;

        // 1. 检查是否需要自动平衡（如果所有一级节点方向相同，说明是新导入或未设置方向）
        bool allSameSide = root.Children.Count > 1 &&
                           root.Children.All(c => c.IsLeftSide == root.Children[0].IsLeftSide);

        var leftChildren = new List<MindMapNode>();
        var rightChildren = new List<MindMapNode>();

        for (int i = 0; i < root.Children.Count; i++)
        {
            var child = root.Children[i];

            if (allSameSide)
            {
                // 如果方向全部相同，强制按索引平分
                child.IsLeftSide = (i % 2 != 0);
            }

            if (child.IsLeftSide) leftChildren.Add(child);
            else rightChildren.Add(child);

            // 确保子孙节点跟随父节点方向
            UpdateSubtreeDirection(child, child.IsLeftSide);
        }


        // 布局右侧分支
        double rightStartX = root.X + root.Style.Width + XGap;
        LayoutBranch(rightChildren, rightStartX, root.Y + root.Style.Height / 2, false, root);

        // 布局左侧分支
        double leftStartX = root.X - XGap;
        LayoutBranch(leftChildren, leftStartX, root.Y + root.Style.Height / 2, true, root);

        _isFreeLayout = false;
    }

    // 辅助方法：确保子孙方向一致
    private void UpdateSubtreeDirection(MindMapNode node, bool isLeft)
    {
        foreach (var child in node.Children)
        {
            child.IsLeftSide = isLeft;
            UpdateSubtreeDirection(child, isLeft);
        }
    }

    private void LayoutBranch(List<MindMapNode> nodes, double startX,
        double centerY, bool isLeft, MindMapNode parent)
    {
        if (nodes.Count == 0) return;

        double totalH = CalcGroupHeight(nodes);
        double curY = centerY - totalH / 2;

        foreach (var node in nodes)
        {
            double subH = CalcSubtreeHeight(node);
            double nodeCenterY = curY + subH / 2;

            LayoutNode(node, startX, nodeCenterY, isLeft);

            // 连线：从父节点侧边出发
            double srcX = isLeft
                ? parent.X
                : parent.X + parent.Style.Width;
            double srcY = parent.Y + parent.Style.Height / 2;
            double tgtX = isLeft
                ? node.X + node.Style.Width
                : node.X;
            double tgtY = node.Y + node.Style.Height / 2;

            Connections.Add(new MindMapConnection
            {
                SourceId = parent.Id,
                TargetId = node.Id,
                Color = node.Color,
                Path = BuildBezierPath(srcX, srcY, tgtX, tgtY, isLeft)
            });

            curY += subH + YGap;
        }
    }

    private void LayoutNode(MindMapNode node, double branchX,
        double centerY, bool isLeft)
    {
        node.Style.Width = Math.Max(node.Style.Width, 120);
        node.Style.Height = Math.Max(node.Style.Height, 36);
        node.IsLeftSide = isLeft;

        node.X = isLeft
            ? branchX - node.Style.Width   // 左侧节点：右对齐到 branchX
            : branchX;
        node.Y = centerY - node.Style.Height / 2;

        VisibleNodes.Add(node);

        if (!node.IsExpanded || node.Children.Count == 0) return;

        // 子树的起始X：继续向外扩展
        double childX = isLeft
            ? branchX - node.Style.Width - XGap
            : branchX + node.Style.Width + XGap;

        double totalChildH = CalcGroupHeight(node.Children.ToList());
        double childStartY = centerY - totalChildH / 2;

        foreach (var child in node.Children)
        {
            child.IsLeftSide = isLeft;
            double childH = CalcSubtreeHeight(child);
            double childCenterY = childStartY + childH / 2;

            LayoutNode(child, childX, childCenterY, isLeft);

            // 连线
            double srcX = isLeft ? node.X : node.X + node.Style.Width;
            double tgtX = isLeft ? child.X + child.Style.Width : child.X;

            Connections.Add(new MindMapConnection
            {
                SourceId = node.Id,
                TargetId = child.Id,
                Color = child.Color,
                Path = BuildBezierPath(
                    srcX, node.Y + node.Style.Height / 2,
                    tgtX, child.Y + child.Style.Height / 2,
                    isLeft)
            });

            childStartY += childH + YGap;
        }
    }

    private double CalcSubtreeHeight(MindMapNode node)
    {
        if (!node.IsExpanded || node.Children.Count == 0)
            return node.Style.Height;

        double childrenH = CalcGroupHeight(node.Children.ToList());
        return Math.Max(node.Style.Height, childrenH);
    }

    private double CalcGroupHeight(List<MindMapNode> nodes)
    {
        if (nodes.Count == 0) return 0;
        return nodes.Sum(CalcSubtreeHeight) + (nodes.Count - 1) * YGap;
    }

    public void ResetView()
    {
        CanvasScale = 1.0;
        // 将根节点中心对准视口中心（视口约 800x600）
        CanvasOffsetX = -(CanvasOriginX - 500);
        CanvasOffsetY = -(CanvasOriginY - 300);
    }

    private static readonly string[] LevelColors =
        { "#6366F1", "#3B82F6", "#22C55E", "#F59E0B", "#8B5CF6", "#EC4899" };

    private void OnNewMap()
    {
        var root = MakeNode("中心主题", 0, "#6366F1");
        root.Style.Width = 160;
        root.Style.Height = 50;
        root.Style.FontSize = 15;

        //var c1 = MakeNode("主题一", 1, "#3B82F6");
        //var c2 = MakeNode("主题二", 1, "#22C55E");
        //var c3 = MakeNode("主题三", 1, "#F59E0B");
        //var c4 = MakeNode("主题四", 1, "#8B5CF6");

        //c1.IsLeftSide = false;
        //c2.IsLeftSide = true;
        //c3.IsLeftSide = false;
        //c4.IsLeftSide = true;

        //c1.Children.Add(MakeNode("子主题 1.1", 2, "#93C5FD", c1));
        //c1.Children.Add(MakeNode("子主题 1.2", 2, "#93C5FD", c1));
        //c2.Children.Add(MakeNode("子主题 2.1", 2, "#86EFAC", c2));

        //root.Children.Add(c1);
        //root.Children.Add(c2);
        //root.Children.Add(c3);
        //root.Children.Add(c4);

        MindMap = new MindMap { Title = "新思维导图", Root = root };
        SelectedNode = null;
        RefreshLayout();
        ResetView();
        RaisePropertyChanged(nameof(MindMap));
    }

    private MindMapNode MakeNode(string text, int level, string color,
        MindMapNode? parent = null) => new()
        {
            Text = text,
            Level = level,
            Color = color,
            Parent = parent,
            Style = new MindMapNodeStyle
            {
                Width = level == 0 ? 160 : 120,
                Height = level == 0 ? 44 : 36,
                FontSize = level == 0 ? 15 : 13,
                CornerRadius = 8
            }
        };

    private void OnAddSibling(MindMapNode? node)
    {
        if (node == null) return;

        // 根节点的兄弟 = 在根节点上加一个子节点
        if (node.Parent == null)
        {
            OnAddChild(MindMap.Root);
            return;
        }

        var sibling = new MindMapNode
        {
            Text = "新主题",
            Level = node.Level,
            Color = node.Color,
            Parent = node.Parent,
            IsLeftSide = node.IsLeftSide,
            Style = new MindMapNodeStyle
            {
                Width = node.Style.Width,
                Height = node.Style.Height,
                FontSize = node.Style.FontSize
            }
        };

        int idx = node.Parent.Children.IndexOf(node);
        node.Parent.Children.Insert(idx + 1, sibling);
        RefreshLayout();
        SelectedNode = sibling;
    }

    private async Task OnImport()
    {
        var ofd = new OpenFileDialog
        {
            Filter = "Markdown 文件 (*.md)|*.md|XMind 文件 (*.xmind)|*.xmind|JSON 文件 (*.json)|*.json",
            Title = "导入思维导图"
        };

        if (ofd.ShowDialog() != true) return;

        try
        {
            StatusText = "导入中...";
            string ext = Path.GetExtension(ofd.FileName).ToLower();
            MindMap map;

            if (ext == ".md")
            {
                string content = await File.ReadAllTextAsync(ofd.FileName);
                map = ImportFromMarkdown(content, System.IO.Path.GetFileNameWithoutExtension(ofd.FileName));
            }
            else if (ext == ".json")
            {
                map = await _xMindService.ImportJsonAsync(ofd.FileName);
            }
            else
            {
                map = await _xMindService.ImportAsync(ofd.FileName);
            }

            MindMap = map;
            SelectedNode = null;
            RefreshLayout();
            ResetView();
            RaisePropertyChanged(nameof(MindMap));
            StatusText = $"已从 Markdown 导入: {map.Title}";
        }
        catch (Exception ex)
        {
            StatusText = $"导入失败: {ex.Message}";
        }
    }

    // 更新节点大小
    private double MeasureTextWidth(string text, string fontFamily, double fontSize, bool isBold)
    {
        if (string.IsNullOrEmpty(text)) return 80;

        var typeface = new Typeface(
            new System.Windows.Media.FontFamily(fontFamily),
            FontStyles.Normal,
            isBold ? FontWeights.Bold : FontWeights.Normal,
            FontStretches.Normal);

        // ✅ 固定 DPI=96，避免 new DrawingVisual() 在非UI线程返回错误值
        var ft = new FormattedText(
            text,
            System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            System.Windows.Media.Brushes.Black,
            96.0);   // <-- 关键：固定96，不用 VisualTreeHelper.GetDpi

        return Math.Max(80, ft.Width + 32);
    }

    private void UpdateNodeSize(MindMapNode node)
    {
        node.Style.Width = MeasureTextWidth(
            node.Text, node.Style.FontFamily, node.Style.FontSize, node.Style.IsBold);
        node.Style.Height = node.Level == 0 ? 44 : 36;
    }

    private MindMap ImportFromMarkdown(string content, string defaultTitle)
    {
        var lines = content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        MindMapNode? root = null;

        // levelMap 存储绝对层级对应的节点（Key: Level, Value: Node）
        // 用于确保任何时候都能通过 Level-1 找到父节点
        var levelMap = new Dictionary<int, MindMapNode>();

        // listStack 用于处理列表缩进逻辑 (indent: 空格数, level: 对应的绝对层级)
        var listStack = new Stack<(int indent, int level)>();

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            string trimmedLine = line.TrimStart();
            int leadingSpaces = line.Length - trimmedLine.Length;

            MindMapNode? newNode = null;
            int currentLevel = -1;

            // --- 优先级 1: 严格匹配标题 (#) ---
            // 只要 Trim 后以 # 开头，就是标题，忽略其前面的空格缩进
            if (trimmedLine.StartsWith("#"))
            {
                int hashCount = 0;
                while (hashCount < trimmedLine.Length && trimmedLine[hashCount] == '#')
                    hashCount++;

                currentLevel = hashCount - 1; // # 为 Level 0, ## 为 Level 1...
                string text = trimmedLine.Substring(hashCount).Trim();
                newNode = new MindMapNode { Text = text };

                // 遇到标题，清空之前的列表缩进上下文，防止标题被误认为列表子级
                listStack.Clear();
            }
            // --- 优先级 2: 匹配列表 (- 或 * 或 +) ---
            else if (trimmedLine.StartsWith("- ") || trimmedLine.StartsWith("* ") || trimmedLine.StartsWith("+ "))
            {
                string text = trimmedLine.Substring(2).Trim();
                newNode = new MindMapNode { Text = text };

                if (listStack.Count == 0)
                {
                    // 列表出现在标题之后，其层级为“最后一个标题层级 + 1”
                    int lastHeaderLevel = levelMap.Keys.Count > 0 ? levelMap.Keys.Max() : -1;
                    currentLevel = lastHeaderLevel + 1;
                    listStack.Push((leadingSpaces, currentLevel));
                }
                else
                {
                    var top = listStack.Peek();
                    if (leadingSpaces > top.indent)
                    {
                        // 缩进增加 -> 子级
                        currentLevel = top.level + 1;
                        listStack.Push((leadingSpaces, currentLevel));
                    }
                    else if (leadingSpaces < top.indent)
                    {
                        // 缩进减少 -> 回溯到上层
                        while (listStack.Count > 1 && leadingSpaces < listStack.Peek().indent)
                            listStack.Pop();
                        currentLevel = listStack.Peek().level;
                    }
                    else
                    {
                        // 缩进相等 -> 同级
                        currentLevel = top.level;
                    }
                }
            }

            // --- 节点挂载逻辑 ---
            if (newNode != null && currentLevel != -1)
            {
                // 初始化节点样式和宽度（自适应）
                newNode.Level = currentLevel;
                newNode.Style.FontSize = (currentLevel == 0) ? 15 : 13;
                newNode.Style.IsBold = (currentLevel == 0);
                newNode.Color = currentLevel < LevelColors.Length ? LevelColors[currentLevel] : LevelColors[^1];
                UpdateNodeSize(newNode); // 调用之前定义的文字测量方法

                if (currentLevel == 0)
                {
                    if (root == null) root = newNode;
                    levelMap[0] = newNode;
                }
                else
                {
                    // 寻找父节点：优先找 currentLevel - 1
                    if (levelMap.TryGetValue(currentLevel - 1, out var parent))
                    {
                        newNode.Parent = parent;
                        parent.Children.Add(newNode);
                    }
                    else if (root != null)
                    {
                        // 容错：如果层级跳跃，挂载到根节点
                        newNode.Parent = root;
                        root.Children.Add(newNode);
                        newNode.Level = root.Level + 1;
                    }

                    // 更新层级映射
                    levelMap[currentLevel] = newNode;
                }

                // 清理掉比当前层级更深的旧记录，确保后续同级节点识别正确
                var keysToRemove = levelMap.Keys.Where(k => k > currentLevel).ToList();
                foreach (var k in keysToRemove) levelMap.Remove(k);
            }
        }

        return new MindMap
        {
            Title = root?.Text ?? defaultTitle,
            Root = root ?? MakeNode("未命名主题", 0, LevelColors[0])
        };
    }

    private async Task OnExport()
    {
        var sfd = new SaveFileDialog
        {
            Filter = "Markdown 文件 (*.md)|*.md|JSON 文件 (*.json)|*.json",
            FileName = MindMap.Title,
            Title = "导出思维导图"
        };

        if (sfd.ShowDialog() != true) return;

        try
        {
            StatusText = "导出中...";
            if (Path.GetExtension(sfd.FileName).ToLower() == ".md")
            {
                var content = ConvertToMarkdown(MindMap.Root, 0);
                await File.WriteAllTextAsync(sfd.FileName, content);
            }
            else
            {
                await _xMindService.ExportJsonAsync(MindMap, sfd.FileName);
            }
            StatusText = $"已导出到: {sfd.FileName}";
        }
        catch (Exception ex)
        {
            StatusText = $"导出失败: {ex.Message}";
        }
    }

    private void RebuildParentReferences(MindMapNode node)
    {
        foreach (var child in node.Children)
        {
            child.Parent = node; // 建立反向引用
            RebuildParentReferences(child); // 递归处理孙子节点
        }
    }

    private string ConvertToMarkdown(MindMapNode? node, int depth)
    {
        if (node == null) return "";


        string result = "";

        if (depth < 3) // 前三层用标题
        {
            string prefix = new string('#', depth + 1);
            result = $"{prefix} {node.Text}\n\n";
        }
        else // 深层用列表
        {
            string indent = new string(' ', (depth - 3) * 2);
            result = $"{indent}- {node.Text}\n";
        }


        // 使用 # 或 - 表示层级


        if (!string.IsNullOrEmpty(node.Note))
            result += $"\n> {node.Note}\n\n";

        foreach (var child in node.Children)
        {
            result += ConvertToMarkdown(child, depth + 1);
        }

        return result;
    }

    private void OnSave()
    {
        try
        {
            MindMap.LastModifiedDate = DateTime.Now;
            _storageService.SaveMindMap(MindMap);
            StatusText = "已保存";
        }
        catch (Exception ex)
        {
            StatusText = $"保存失败: {ex.Message}";
        }
    }
}