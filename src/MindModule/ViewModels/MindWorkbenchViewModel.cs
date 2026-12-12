using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using MindModule.Layout;
using MindModule.Models;
using MindModule.Services;

namespace MindModule.ViewModels;

/// <summary>批量替换的集合（避免逐条通知造成的布局抖动）。</summary>
public class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// 脑图工作台视图模型：承载文档、布局、编辑命令、撤销重做、搜索、导入导出。
/// 绘制上沿用 MindMapView 的 Canvas 方案，功能上对齐 simple-mind-map / drawnix。
/// </summary>
public class MindWorkbenchViewModel : BindableBase
{
    private readonly ITestMindService _service;

    public BulkObservableCollection<MindNode> VisibleNodes { get; } = new();
    public BulkObservableCollection<MindEdge> Edges { get; } = new();
    public ObservableCollection<MindNode> OutlineNodes { get; } = new();

    /// <summary>视图请求“自适应画布”时触发。</summary>
    public event Action? FitRequested;

    private readonly Stack<string> _undo = new();
    private readonly Stack<string> _redo = new();
    private const int MaxHistory = 60;

    public MindWorkbenchViewModel(ITestMindService service)
    {
        _service = service;
        _service.DocumentOpened += (_, doc) => AttachDocument(doc);

        NewCommand = new DelegateCommand(OnNew);
        SaveCommand = new DelegateCommand(() => _service.SaveCurrent());
        UndoCommand = new DelegateCommand(Undo, () => _undo.Count > 0);
        RedoCommand = new DelegateCommand(Redo, () => _redo.Count > 0);

        ZoomInCommand = new DelegateCommand(() => CanvasScale = Math.Round(CanvasScale + 0.1, 2));
        ZoomOutCommand = new DelegateCommand(() => CanvasScale = Math.Round(CanvasScale - 0.1, 2));
        ZoomResetCommand = new DelegateCommand(() => { CanvasScale = 1; FitRequested?.Invoke(); });
        FitCommand = new DelegateCommand(() => FitRequested?.Invoke());

        AddChildCommand = new DelegateCommand<MindNode?>(n => AddChild(n, n?.Direction < 0));
        AddChildLeftCommand = new DelegateCommand<MindNode?>(n => AddChildToSide(n, true));
        AddChildRightCommand = new DelegateCommand<MindNode?>(n => AddChildToSide(n, false));
        AddSiblingCommand = new DelegateCommand<MindNode?>(AddSibling);
        DeleteNodeCommand = new DelegateCommand<MindNode?>(DeleteNode);
        ToggleCollapseCommand = new DelegateCommand<MindNode?>(ToggleCollapse);
        SelectNodeCommand = new DelegateCommand<MindNode?>(n => SelectedNode = n);
        RenameCommand = new DelegateCommand<MindNode?>(n => { if (n != null) n.IsEditing = true; });
        ChangeColorCommand = new DelegateCommand<string>(ChangeColor);
        ExpandAllCommand = new DelegateCommand(() => SetCollapseAll(false));
        CollapseAllCommand = new DelegateCommand(() => SetCollapseAll(true));

        if (_service.Current == null)
            _service.Open(_service.CreateNew());
        else
            AttachDocument(_service.Current);
    }

    // ══════════════════════════════════════════════════════
    // 文档
    // ══════════════════════════════════════════════════════

    private MindDocument? _document;
    public MindDocument? Document
    {
        get => _document;
        private set => SetProperty(ref _document, value);
    }

    private void AttachDocument(MindDocument doc)
    {
        Document = doc;
        SelectedNode = null;
        _undo.Clear();
        _redo.Clear();
        RefreshLayout();
        RaisePropertyChanged(nameof(Document));
        RaisePropertyChanged(nameof(Title));
        StatusText = $"已加载《{doc.Title}》 · {doc.NodeCount} 个主题";
        FitRequested?.Invoke();
    }

    public string Title
    {
        get => Document?.Title ?? "";
        set
        {
            if (Document == null) return;
            Document.Title = value;
            RaisePropertyChanged();
        }
    }

    // ══════════════════════════════════════════════════════
    // 画布变换
    // ══════════════════════════════════════════════════════

    private double _canvasScale = 1.0;
    public double CanvasScale
    {
        get => _canvasScale;
        set => SetProperty(ref _canvasScale, Math.Clamp(value, 0.1, 4.0));
    }

    private double _offsetX;
    public double CanvasOffsetX { get => _offsetX; set => SetProperty(ref _offsetX, value); }

    private double _offsetY;
    public double CanvasOffsetY { get => _offsetY; set => SetProperty(ref _offsetY, value); }

    private string _statusText = "就绪 · Tab=子主题  Enter=同级  Del=删除  F2=重命名  空格=折叠";
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    // ══════════════════════════════════════════════════════
    // 选中
    // ══════════════════════════════════════════════════════

    private MindNode? _selectedNode;
    public MindNode? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (_selectedNode != null) _selectedNode.IsSelected = false;
            if (SetProperty(ref _selectedNode, value) && value != null) value.IsSelected = true;
            RaisePropertyChanged(nameof(HasSelectedNode));
            RaisePropertyChanged(nameof(SelectedText));
            RaisePropertyChanged(nameof(SelectedNote));
            RaisePropertyChanged(nameof(SelectedStyle));
            RaisePropertyChanged(nameof(SelectedShape));
        }
    }

    public bool HasSelectedNode => SelectedNode != null;
    public MindNodeStyle? SelectedStyle => SelectedNode?.Style;

    /// <summary>形状下拉框绑定：改形状立即重算几何并刷新。</summary>
    public MindNodeShape SelectedShape
    {
        get => SelectedNode?.Style.Shape ?? MindNodeShape.RoundedRectangle;
        set
        {
            if (SelectedNode == null || SelectedNode.Style.Shape == value) return;
            ApplyShape(value);
        }
    }

    public string SelectedText
    {
        get => SelectedNode?.Text ?? "";
        set
        {
            if (SelectedNode == null) return;
            SelectedNode.Text = value;
            MindLayoutEngine.Measure(SelectedNode);
            RefreshLayout();
        }
    }

    public string SelectedNote
    {
        get => SelectedNode?.Note ?? "";
        set
        {
            if (SelectedNode == null) return;
            SelectedNode.Note = value;
            RaisePropertyChanged();
        }
    }

    public string SelectedHyperlink
    {
        get => SelectedNode?.Hyperlink ?? "";
        set
        {
            if (SelectedNode == null) return;
            SelectedNode.Hyperlink = value;
            RaisePropertyChanged();
        }
    }

    // ══════════════════════════════════════════════════════
    // 布局 / 主题
    // ══════════════════════════════════════════════════════

    public IReadOnlyList<MindLayoutType> LayoutOptions { get; } = new[]
    {
        MindLayoutType.MindMap,
        MindLayoutType.LogicalStructure,
        MindLayoutType.OrganizationStructure,
        MindLayoutType.CatalogOrganization,
        MindLayoutType.Timeline,
        MindLayoutType.Fishbone,
        MindLayoutType.Free,
    };

    public MindLayoutType SelectedLayout
    {
        get => Document?.LayoutType ?? MindLayoutType.MindMap;
        set
        {
            if (Document == null || Document.LayoutType == value) return;
            PushHistory();

            bool leavingFree = Document.LayoutType == MindLayoutType.Free;
            Document.LayoutType = value;

            // 从自动布局切进自由布局：先把当前算出来的坐标“认领”成手工坐标，
            // 否则自由布局会按结构重新排一遍，整张图会突然跳一下。
            if (value == MindLayoutType.Free && !leavingFree) ClaimCurrentPositions();

            RefreshLayout();
            RaisePropertyChanged();
            StatusText = $"布局：{LayoutName(value)}";
        }
    }

    /// <summary>把当前坐标标记为手工坐标（自由布局下不再被自动排布覆盖）。</summary>
    private void ClaimCurrentPositions()
    {
        if (Document?.Root == null) return;
        foreach (var n in Document.Root.Flatten()) n.HasManualPosition = true;
    }

    /// <summary>
    /// 允许自由摆放：切到自由布局，并保留当前所有主题的坐标。
    /// 拖拽后落在空白处时调用，这样用户拖到哪就是哪。
    /// </summary>
    public void EnableFreePlacement()
    {
        if (Document == null) return;
        if (Document.LayoutType == MindLayoutType.Free)
        {
            RefreshLayout();
            return;
        }

        Document.LayoutType = MindLayoutType.Free;
        ClaimCurrentPositions();
        RefreshLayout();
        RaisePropertyChanged(nameof(SelectedLayout));
    }

    public IReadOnlyList<MindTheme> ThemeOptions { get; } = Enum.GetValues<MindTheme>();

    public MindTheme SelectedTheme
    {
        get => Document?.Theme ?? MindTheme.Ocean;
        set
        {
            if (Document == null || Document.Theme == value) return;
            PushHistory();
            Document.Theme = value;
            ApplyTheme(value);
            RefreshLayout();
            RaisePropertyChanged();
        }
    }

    public static string LayoutName(MindLayoutType t) => t switch
    {
        MindLayoutType.MindMap => "思维导图",
        MindLayoutType.LogicalStructure => "逻辑结构图",
        MindLayoutType.OrganizationStructure => "组织结构图",
        MindLayoutType.CatalogOrganization => "目录组织图",
        MindLayoutType.Timeline => "时间轴",
        MindLayoutType.Fishbone => "鱼骨图",
        MindLayoutType.Free => "自由布局",
        _ => t.ToString(),
    };

    private void ApplyTheme(MindTheme theme)
    {
        if (Document?.Root == null) return;
        var palette = MindColors.Palette(theme);
        foreach (var node in Document.Root.Flatten())
        {
            // 下划线形状靠透明底色表达，换主题时不能给它填色
            if (node.Style.Shape == MindNodeShape.Underline) continue;

            if (node.Level == 0)
            {
                node.Style.Fill = palette[0];
                node.Style.BorderColor = palette[0];
                node.Style.BorderThickness = 0;
            }
            else if (node.Level == 1)
            {
                node.Style.Fill = palette[1];
                node.Style.BorderColor = palette[1];
                node.Style.BorderThickness = 0;
            }
            else
            {
                node.Style.BorderColor = node.Level - 2 < palette.Length
                    ? palette[node.Level - 1]
                    : palette[^1];
            }
        }
    }

    // ══════════════════════════════════════════════════════
    // 节点样式
    // ══════════════════════════════════════════════════════

    public IReadOnlyList<MindNodeShape> ShapeOptions { get; } = Enum.GetValues<MindNodeShape>();

    public IReadOnlyList<string> AvailableFonts { get; } = new[]
    {
        "Microsoft YaHei", "SimSun", "SimHei", "KaiTi",
        "Arial", "Consolas", "Georgia", "Segoe UI", "Tahoma",
    };

    /// <summary>
    /// 修改底色。只动底色——不再顺手把边框色/连线色一起改掉。
    /// 一级分支节点额外同步分支配色，这样整条分支的连线会跟着分支颜色走。
    /// </summary>
    public void ChangeColor(string? color)
    {
        if (SelectedNode == null || string.IsNullOrWhiteSpace(color)) return;
        PushHistory();

        var style = SelectedNode.Style;

        // 下划线形状本来就没有“底色”，给它上色等于要求它变成实体形状
        if (style.Shape == MindNodeShape.Underline)
        {
            style.Shape = MindNodeShape.RoundedRectangle;
            if (style.BorderThickness < 1.2) style.BorderThickness = 1.5;
            MindLayoutEngine.Measure(SelectedNode);
            StatusText = "下划线形状没有底色，已自动切回圆角矩形";
            RaisePropertyChanged(nameof(SelectedShape));
        }

        style.Fill = color;

        if (SelectedNode.Level == 1)
            style.BranchColor = color;

        RefreshLayout();
        RaisePropertyChanged(nameof(SelectedStyle));
    }

    /// <summary>修改边框颜色（同时保证边框可见，避免“改了没反应”）。</summary>
    public void ChangeBorderColor(string? color)
    {
        if (SelectedNode == null || string.IsNullOrWhiteSpace(color)) return;
        PushHistory();

        var style = SelectedNode.Style;
        style.BorderColor = color;
        // 根/一级节点默认无边框，选了颜色就把描边打开，否则看起来“改了没反应”
        if (style.BorderThickness < 1.2) style.BorderThickness = 1.5;

        RefreshLayout();
        RaisePropertyChanged(nameof(SelectedStyle));
    }

    /// <summary>修改连线颜色（传空字符串表示恢复“跟随分支配色”）。</summary>
    public void ChangeLineColor(string? color)
    {
        if (SelectedNode == null) return;
        PushHistory();
        SelectedNode.Style.LineColor = color ?? "";
        RefreshLayout();
        RaisePropertyChanged(nameof(SelectedStyle));
    }

    /// <summary>修改字体颜色（传空字符串表示恢复“按底色自动取对比色”）。</summary>
    public void ChangeTextColor(string? color)
    {
        if (SelectedNode == null) return;
        PushHistory();
        SelectedNode.Style.TextColorOverride = color ?? "";
        RefreshLayout();
        RaisePropertyChanged(nameof(SelectedStyle));
    }

    public void ApplyShape(MindNodeShape shape)
    {
        if (SelectedNode == null) return;
        PushHistory();

        var node = SelectedNode;
        var style = node.Style;
        var previous = style.Shape;
        style.Shape = shape;

        if (shape == MindNodeShape.Underline)
        {
            // 下划线就是一根线：底色必须透明、线宽必须够，否则要么看不见、要么变成一块色板。
            // 透明靠 Fill = "Transparent" 表达，由 MindColorBrushConverter 忠实渲染。
            // 原来的底色记在节点自己身上（不是 VM 的字段），否则换节点操作会串味。
            if (previous != MindNodeShape.Underline && !IsTransparent(style.Fill))
                node.FillBeforeUnderline = style.Fill;

            style.Fill = "Transparent";
            if (style.BorderThickness < 2) style.BorderThickness = 2;
        }
        else if (previous == MindNodeShape.Underline && IsTransparent(style.Fill))
        {
            // 从下划线切回来：优先还原原来的底色，没有就按层级补一个可见色
            style.Fill = !IsTransparent(node.FillBeforeUnderline)
                ? node.FillBeforeUnderline
                : node.Level <= 1 && !string.IsNullOrWhiteSpace(style.BranchColor)
                    ? style.BranchColor
                    : "#FFFFFF";
            if (style.BorderThickness < 1.2) style.BorderThickness = 1.5;
        }

        MindLayoutEngine.Measure(node);
        RefreshLayout();
        RaisePropertyChanged(nameof(SelectedShape));
        RaisePropertyChanged(nameof(SelectedStyle));
    }

    private static bool IsTransparent(string? color)
        => string.IsNullOrWhiteSpace(color) ||
           color.Equals("Transparent", StringComparison.OrdinalIgnoreCase);

    public void ApplyStyleChange()
    {
        if (SelectedNode == null) return;
        MindLayoutEngine.Measure(SelectedNode);
        RefreshLayout();
        RaisePropertyChanged(nameof(SelectedStyle));
    }

    // ══════════════════════════════════════════════════════
    // 结构编辑
    // ══════════════════════════════════════════════════════

    /// <summary>添加子主题（Tab / 默认）：跟随父分支方向，根节点下左右均衡。</summary>
    public void AddChild(MindNode? parent, bool left) => AddChildCore(parent, left, explicitSide: false);

    /// <summary>
    /// 在指定一侧添加子主题（右键菜单「左 / 右」）。
    /// 显式指定的一侧会被锁定，布局不会再把它翻到另一边。
    /// </summary>
    public void AddChildToSide(MindNode? parent, bool left) => AddChildCore(parent, left, explicitSide: true);

    private void AddChildCore(MindNode? parent, bool left, bool explicitSide)
    {
        parent ??= Document?.Root;
        if (parent == null) return;

        PushHistory();

        int side = left ? -1 : 1;

        // 根节点且未显式指定：保持左右均衡（右→左→右…），避免全部挤在一侧
        if (!explicitSide && parent.Level == 0)
        {
            int rightCount = parent.Children.Count(c => c.Direction >= 0);
            int leftCount = parent.Children.Count(c => c.Direction < 0);
            side = leftCount < rightCount ? -1 : 1;
        }

        var child = new MindNode
        {
            Text = "新主题",
            Level = parent.Level + 1,
            Direction = side,
            // 用户显式点了“左 / 右”就必须落到那一侧；Tab 新建的仍随分支自动继承
            DirectionLocked = explicitSide,
            Style = parent.Level == 0
                ? LevelOneStyle(parent, side < 0)
                : new MindNodeStyle
                {
                    Fill = "#FFFFFF",
                    BorderColor = parent.Style.BorderColor,
                    BorderThickness = 1.4,
                    FontSize = 12.5,
                    CornerRadius = 8,
                    BranchColor = parent.Style.BranchColor,
                },
        };

        if (parent.Level == 0) child.Style.BranchColor = child.Style.Fill;

        PlaceNear(child, parent, side < 0);
        parent.AddChild(child);
        parent.IsCollapsed = false;
        child.IsEditing = true;
        SelectedNode = child;
        RefreshLayout();
    }

    /// <summary>
    /// 给新节点一个贴着父节点的初始坐标。
    /// 自由布局不会重排坐标，如果没有这一步，新主题会全部堆在 (0,0)。
    /// </summary>
    private static void PlaceNear(MindNode child, MindNode parent, bool left)
    {
        MindLayoutEngine.Measure(child);
        child.X = left
            ? parent.X - MindLayoutEngine.HGap - child.W
            : parent.X + parent.W + MindLayoutEngine.HGap;
        child.Y = parent.Y + (parent.Children.Count + 1) * (child.H + MindLayoutEngine.VGap);
        child.HasManualPosition = true;
    }

    private MindNodeStyle LevelOneStyle(MindNode root, bool left)
    {
        int idx = root.Children.Count;
        string color = MindColors.BranchColors[idx % MindColors.BranchColors.Length];
        return new MindNodeStyle
        {
            Fill = color,
            BorderColor = color,
            BorderThickness = 0,
            FontSize = 14,
            IsBold = true,
            CornerRadius = 10,
            BranchColor = color,
        };
    }

    public void AddSibling(MindNode? node)
    {
        if (node == null) return;
        if (node.Parent == null)
        {
            AddChild(node, false);
            return;
        }

        PushHistory();
        var sibling = new MindNode
        {
            Text = "新主题",
            Level = node.Level,
            Direction = node.Direction,
            DirectionLocked = node.DirectionLocked,
            Style = node.Style.Clone(),
        };
        sibling.Style.Fill = node.Style.Fill;
        sibling.Style.BorderColor = node.Style.BorderColor;

        // 同级主题紧跟在原节点下方，自由布局下也不会堆到原点
        MindLayoutEngine.Measure(sibling);
        sibling.X = node.X;
        sibling.Y = node.Y + node.H + MindLayoutEngine.VGap;
        sibling.HasManualPosition = true;

        int idx = node.Parent.Children.IndexOf(node);
        sibling.Parent = node.Parent;
        node.Parent.Children.Insert(idx + 1, sibling);
        sibling.IsEditing = true;
        SelectedNode = sibling;
        RefreshLayout();
    }

    public void DeleteNode(MindNode? node)
    {
        node ??= SelectedNode;
        if (node == null || node.Parent == null) return;

        PushHistory();
        node.Parent.Children.Remove(node);
        SelectedNode = null;
        RefreshLayout();
    }

    public void ToggleCollapse(MindNode? node)
    {
        if (node == null || node.Children.Count == 0) return;
        node.IsCollapsed = !node.IsCollapsed;
        RefreshLayout();
    }

    private void SetCollapseAll(bool collapsed)
    {
        if (Document?.Root == null) return;
        foreach (var n in Document.Root.Flatten())
            if (n.Children.Count > 0) n.IsCollapsed = collapsed;
        RefreshLayout();
    }

    /// <summary>拖拽结束后重新挂接父节点。</summary>
    public void Reparent(MindNode node, MindNode newParent)
    {
        if (ReferenceEquals(node, newParent)) return;
        if (ReferenceEquals(node.Parent, newParent)) return;

        // 只能挂到「不是自己后代」的节点上。这里必须判断 newParent 是不是 node 的后代，
        // 反了就等于允许把节点挂到自己的子孙上 —— 成环 → 布局无限递归 → 直接卡死。
        if (newParent.IsDescendantOf(node)) return;

        PushHistory();
        node.Parent?.Children.Remove(node);

        // 重新挂接后回归自然方向：根节点下按左右落点决定，其余继承新父分支
        node.DirectionLocked = false;
        node.Direction = newParent.Level == 0
            ? (node.X + node.W / 2 < newParent.X + newParent.W / 2 ? -1 : 1)
            : (newParent.Direction != 0 ? newParent.Direction : 1);

        node.HasManualPosition = true;
        newParent.AddChild(node);
        newParent.IsCollapsed = false;
        UpdateSubtree(node, newParent.Level + 1);

        // 变成一级分支却还是白底的，补一个分支色，避免“白块 + 浅色文字”
        if (newParent.Level == 0 && !IsSolidColor(node.Style.Fill))
        {
            string c = MindColors.BranchColors[
                Math.Abs(node.Id.GetHashCode()) % MindColors.BranchColors.Length];
            node.Style.Fill = c;
            node.Style.BorderColor = c;
            node.Style.BranchColor = c;
        }

        RefreshLayout();
        StatusText = $"已移动到「{newParent.Text}」下";
    }

    private static bool IsSolidColor(string? color)
        => !string.IsNullOrWhiteSpace(color) &&
           !color.Equals("Transparent", StringComparison.OrdinalIgnoreCase) &&
           !color.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase);

    private static void UpdateSubtree(MindNode node, int level)
    {
        node.Level = level;
        foreach (var child in node.Children)
        {
            if (!child.DirectionLocked) child.Direction = node.Direction;
            UpdateSubtree(child, level + 1);
        }
    }

    /// <summary>文本编辑结束时调用（自适应宽度 + 快照）。</summary>
    public void CommitEdit(MindNode? node)
    {
        if (node == null) return;
        PushHistory();
        MindLayoutEngine.Measure(node);
        RefreshLayout();
    }

    // ══════════════════════════════════════════════════════
    // 搜索
    // ══════════════════════════════════════════════════════

    private string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value)) ApplySearch();
        }
    }

    public int MatchCount { get; private set; }

    private void ApplySearch()
    {
        if (Document?.Root == null) return;

        string kw = _searchText.Trim();
        MatchCount = 0;

        foreach (var node in Document.Root.Flatten())
        {
            bool hit = kw.Length > 0 &&
                       ((node.Text?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (node.Note?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false));
            node.IsMatched = hit;
            if (hit)
            {
                MatchCount++;
                ExpandAncestors(node);
            }
        }

        RaisePropertyChanged(nameof(MatchCount));
        RefreshLayout();
        StatusText = kw.Length == 0 ? "就绪" : $"搜索“{kw}”：命中 {MatchCount} 个主题";
    }

    private static void ExpandAncestors(MindNode node)
    {
        var p = node.Parent;
        while (p != null)
        {
            p.IsCollapsed = false;
            p = p.Parent;
        }
    }

    // ══════════════════════════════════════════════════════
    // 撤销 / 重做
    // ══════════════════════════════════════════════════════

    public void PushHistory()
    {
        if (Document?.Root == null) return;
        _undo.Push(Snapshot());
        if (_undo.Count > MaxHistory)
        {
            // 截断最旧记录
            var keep = _undo.Take(MaxHistory).Reverse().ToList();
            _undo.Clear();
            foreach (var s in keep) _undo.Push(s);
        }
        _redo.Clear();
        RaisePropertyChanged(nameof(CanUndo));
        RaisePropertyChanged(nameof(CanRedo));
        UndoCommand.RaiseCanExecuteChanged();
        RedoCommand.RaiseCanExecuteChanged();
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    private void Undo()
    {
        if (_undo.Count == 0 || Document == null) return;
        _redo.Push(Snapshot());
        Restore(_undo.Pop());
        StatusText = "已撤销";
    }

    private void Redo()
    {
        if (_redo.Count == 0 || Document == null) return;
        _undo.Push(Snapshot());
        Restore(_redo.Pop());
        StatusText = "已重做";
    }

    private string Snapshot()
    {
        var clone = new MindDocument
        {
            Title = Document!.Title,
            LayoutType = Document.LayoutType,
            Theme = Document.Theme,
            Root = Document.Root?.Clone(),
        };
        return MindJsonIO.Serialize(clone);
    }

    private void Restore(string json)
    {
        var snapshot = MindJsonIO.Deserialize(json);
        if (snapshot?.Root == null || Document == null) return;

        snapshot.Root.Parent = null;
        Document.Root = snapshot.Root;
        Document.RebuildParentReferences();
        SelectedNode = null;
        RefreshLayout();

        RaisePropertyChanged(nameof(SelectedLayout));
        RaisePropertyChanged(nameof(SelectedTheme));
        RaisePropertyChanged(nameof(CanUndo));
        RaisePropertyChanged(nameof(CanRedo));
        UndoCommand.RaiseCanExecuteChanged();
        RedoCommand.RaiseCanExecuteChanged();
    }

    // ══════════════════════════════════════════════════════
    // 布局刷新
    // ══════════════════════════════════════════════════════

    private bool _isRefreshing;
    private readonly Dictionary<string, MindNode> _nodeById = new();

    public void RefreshLayout()
    {
        if (_isRefreshing || Document?.Root == null) return;
        _isRefreshing = true;
        try
        {
            var nodes = new List<MindNode>();
            var edges = new List<MindEdge>();

            MindLayoutEngine.Apply(Document, nodes, edges);

            _nodeById.Clear();
            foreach (var n in nodes) _nodeById[n.Id] = n;

            VisibleNodes.ReplaceAll(nodes);
            Edges.ReplaceAll(edges);

            OutlineNodes.Clear();
            foreach (var n in Document.Root.Flatten())
                OutlineNodes.Add(n);

            RaisePropertyChanged(nameof(Title));
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    /// <summary>
    /// 拖拽过程中的连线刷新：只就地更新与被拖节点相连的连线，
    /// 不做节点排布、不重建连线集合（避免整图重绘导致的卡顿）。
    /// </summary>
    public void RefreshEdgesForDrag(MindNode node)
    {
        foreach (var edge in Edges)
        {
            if (edge.SourceId == node.Id &&
                _nodeById.TryGetValue(edge.TargetId, out var child))
            {
                bool left = child.Direction < 0;
                double sx = left ? node.X : node.X + node.W;
                double tx = left ? child.X + child.W : child.X;
                edge.PathData = MindLayoutEngine.Bezier(
                    sx, node.Y + node.H / 2, tx, child.Y + child.H / 2, !left);
            }
            else if (edge.TargetId == node.Id &&
                     _nodeById.TryGetValue(edge.SourceId, out var parent))
            {
                bool left = node.Direction < 0;
                double sx = left ? parent.X : parent.X + parent.W;
                double tx = left ? node.X + node.W : node.X;
                edge.PathData = MindLayoutEngine.Bezier(
                    sx, parent.Y + parent.H / 2, tx, node.Y + node.H / 2, !left);
            }
        }
    }

    private void OnNew()
    {
        var doc = _service.CreateNew($"测试方案脑图_{DateTime.Now:MMdd_HHmm}");
        doc.LayoutType = SelectedLayout;
        doc.Theme = SelectedTheme;
        _service.Open(doc);
    }

    // ══════════════════════════════════════════════════════
    // 文件交互
    // ══════════════════════════════════════════════════════

    public const string ImportFilter =
        "脑图文件 (*.testmind.json;*.json;*.md;*.xmind)|*.testmind.json;*.json;*.md;*.markdown;*.xmind|" +
        "Markdown (*.md)|*.md;*.markdown|XMind (*.xmind)|*.xmind|JSON (*.json)|*.json|所有文件 (*.*)|*.*";

    public async Task ImportAsync()
    {
        var ofd = new OpenFileDialog { Filter = ImportFilter, Title = "导入思维导图" };
        if (ofd.ShowDialog() != true) return;

        try
        {
            StatusText = "导入中…";
            var doc = await _service.ImportFileAsync(ofd.FileName);
            _service.Open(doc);
            StatusText = $"已导入 {Path.GetFileName(ofd.FileName)} · {doc.NodeCount} 个主题";
        }
        catch (Exception ex)
        {
            StatusText = $"导入失败：{ex.Message}";
        }
    }

    public async Task ExportAsync(string kind)
    {
        if (Document == null) return;

        string ext = kind switch
        {
            "md" => ".md",
            "json" => ".json",
            "xmind" => ".xmind",
            "png" => ".png",
            "svg" => ".svg",
            _ => ".md",
        };

        var sfd = new SaveFileDialog
        {
            FileName = string.IsNullOrWhiteSpace(Document.Title) ? "测试方案脑图" : Document.Title,
            DefaultExt = ext,
            Filter = ext switch
            {
                ".md" => "Markdown (*.md)|*.md",
                ".json" => "JSON (*.json)|*.json",
                ".xmind" => "XMind (*.xmind)|*.xmind",
                ".png" => "PNG 图片 (*.png)|*.png",
                ".svg" => "SVG 矢量图 (*.svg)|*.svg",
                _ => "所有文件 (*.*)|*.*",
            },
            Title = "导出思维导图",
        };

        if (sfd.ShowDialog() != true) return;

        try
        {
            StatusText = "导出中…";
            await _service.ExportFileAsync(Document, VisibleNodes, Edges, sfd.FileName);
            StatusText = $"已导出：{sfd.FileName}";
        }
        catch (Exception ex)
        {
            StatusText = $"导出失败：{ex.Message}";
        }
    }

    // ══════════════════════════════════════════════════════
    // 命令
    // ══════════════════════════════════════════════════════

    public DelegateCommand NewCommand { get; }
    public DelegateCommand SaveCommand { get; }
    public DelegateCommand UndoCommand { get; }
    public DelegateCommand RedoCommand { get; }
    public DelegateCommand ZoomInCommand { get; }
    public DelegateCommand ZoomOutCommand { get; }
    public DelegateCommand ZoomResetCommand { get; }
    public DelegateCommand FitCommand { get; }
    public DelegateCommand<MindNode?> AddChildCommand { get; }
    public DelegateCommand<MindNode?> AddChildLeftCommand { get; }
    public DelegateCommand<MindNode?> AddChildRightCommand { get; }
    public DelegateCommand<MindNode?> AddSiblingCommand { get; }
    public DelegateCommand<MindNode?> DeleteNodeCommand { get; }
    public DelegateCommand<MindNode?> ToggleCollapseCommand { get; }
    public DelegateCommand<MindNode?> SelectNodeCommand { get; }
    public DelegateCommand<MindNode?> RenameCommand { get; }
    public DelegateCommand<string> ChangeColorCommand { get; }
    public DelegateCommand ExpandAllCommand { get; }
    public DelegateCommand CollapseAllCommand { get; }
}
