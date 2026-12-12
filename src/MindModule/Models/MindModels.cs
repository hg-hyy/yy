using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using MindModule.Layout;

namespace MindModule.Models;

/// <summary>
/// 布局类型。融合 simple-mind-map 的六种经典布局 + drawnix 的自由拖拽布局。
/// </summary>
public enum MindLayoutType
{
    /// <summary>思维导图（根节点居中，子节点左右均衡分布）</summary>
    MindMap = 0,

    /// <summary>逻辑结构图（根节点在左，向右单向展开）</summary>
    LogicalStructure = 1,

    /// <summary>组织结构图（根节点在上，向下展开，兄弟水平排列）</summary>
    OrganizationStructure = 2,

    /// <summary>目录组织图（自上而下的缩进目录树，左对齐）</summary>
    CatalogOrganization = 3,

    /// <summary>时间轴（水平主轴，子节点上下交替）</summary>
    Timeline = 4,

    /// <summary>鱼骨图（水平脊柱 + 斜向鱼刺）</summary>
    Fishbone = 5,

    /// <summary>自由布局（拖拽后保留手工位置）</summary>
    Free = 6,
}

/// <summary>节点形状（参考 simple-mind-map 的主题形状）。</summary>
public enum MindNodeShape
{
    RoundedRectangle = 0,
    Rectangle = 1,
    Ellipse = 2,
    Diamond = 3,
    Parallelogram = 4,
    Capsule = 5,
    Underline = 6,
}

/// <summary>连线样式。</summary>
public enum MindLineStyle
{
    /// <summary>贝塞尔曲线（思维导图默认）</summary>
    Bezier = 0,

    /// <summary>折线（组织结构图默认）</summary>
    Elbow = 1,

    /// <summary>直线</summary>
    Straight = 2,
}

/// <summary>配色主题。</summary>
public enum MindTheme
{
    Ocean = 0,
    Forest = 1,
    Sunset = 2,
    Grape = 3,
    Slate = 4,
    Mono = 5,
}

/// <summary>节点样式。</summary>
public class MindNodeStyle : BindableBase
{
    private MindNodeShape _shape = MindNodeShape.RoundedRectangle;
    public MindNodeShape Shape
    {
        get => _shape;
        set => SetProperty(ref _shape, value);
    }

    private string _fill = "#FFFFFF";
    /// <summary>节点底色（"Transparent" 表示透明）。</summary>
    public string Fill
    {
        get => _fill;
        set
        {
            if (SetProperty(ref _fill, value))
                RaisePropertyChanged(nameof(TextColor));
        }
    }

    private string _borderColor = "#6366F1";
    public string BorderColor
    {
        get => _borderColor;
        set => SetProperty(ref _borderColor, value);
    }

    private double _borderThickness = 1.5;
    public double BorderThickness
    {
        get => _borderThickness;
        set => SetProperty(ref _borderThickness, value);
    }

    private string _fontFamily = "Microsoft YaHei";
    public string FontFamily
    {
        get => _fontFamily;
        set => SetProperty(ref _fontFamily, value);
    }

    private double _fontSize = 13;
    public double FontSize
    {
        get => _fontSize;
        set => SetProperty(ref _fontSize, value);
    }

    private bool _isBold;
    public bool IsBold
    {
        get => _isBold;
        set => SetProperty(ref _isBold, value);
    }

    private bool _isItalic;
    public bool IsItalic
    {
        get => _isItalic;
        set => SetProperty(ref _isItalic, value);
    }

    private double _cornerRadius = 8;
    public double CornerRadius
    {
        get => _cornerRadius;
        set => SetProperty(ref _cornerRadius, value);
    }

    private string _lineColor = "";
    /// <summary>
    /// 该节点「入边」的连线颜色。空字符串表示跟随边框色（默认，保持分支配色）。
    /// </summary>
    public string LineColor
    {
        get => _lineColor;
        set => SetProperty(ref _lineColor, value);
    }

    private string _branchColor = "";
    /// <summary>
    /// 分支配色：该节点所属一级分支的主题色，用于绘制连线。
    /// 与 <see cref="BorderColor"/> 完全解耦——改边框色不会再顺带把连线一起改掉。
    /// </summary>
    public string BranchColor
    {
        get => _branchColor;
        set => SetProperty(ref _branchColor, value);
    }

    private string _textColorOverride = "";
    /// <summary>字体颜色。空字符串表示按底色自动取对比色。</summary>
    public string TextColorOverride
    {
        get => _textColorOverride;
        set
        {
            if (SetProperty(ref _textColorOverride, value))
                RaisePropertyChanged(nameof(TextColor));
        }
    }

    /// <summary>文字颜色：优先使用显式字体色，否则按底色自动计算对比色。</summary>
    [JsonIgnore]
    public string TextColor => string.IsNullOrWhiteSpace(TextColorOverride)
        ? MindColors.Contrast(Fill, MindColors.TextOnTransparentCanvas)
        : TextColorOverride;

    public MindNodeStyle Clone() => new()
    {
        Shape = Shape,
        Fill = Fill,
        BorderColor = BorderColor,
        BorderThickness = BorderThickness,
        FontFamily = FontFamily,
        FontSize = FontSize,
        IsBold = IsBold,
        IsItalic = IsItalic,
        CornerRadius = CornerRadius,
        LineColor = LineColor,
        BranchColor = BranchColor,
        TextColorOverride = TextColorOverride,
    };
}

/// <summary>思维导图节点（融合 simple-mind-map 的富内容节点）。</summary>
public class MindNode : BindableBase
{
    public MindNode()
    {
        Children.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(HasChildren));
    }

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    private string _text = "新主题";
    public string Text
    {
        get => _text;
        set
        {
            if (SetProperty(ref _text, value))
                RaisePropertyChanged(nameof(DisplayText));
        }
    }

    /// <summary>备注（显示为节点角标，可悬浮查看）。</summary>
    private string _note = "";
    public string Note
    {
        get => _note;
        set
        {
            if (SetProperty(ref _note, value))
                RaisePropertyChanged(nameof(HasNote));
        }
    }

    [JsonIgnore]
    public bool HasNote => !string.IsNullOrWhiteSpace(Note);

    /// <summary>超链接（点击节点跳转）。</summary>
    private string _hyperlink = "";
    public string Hyperlink
    {
        get => _hyperlink;
        set
        {
            if (SetProperty(ref _hyperlink, value))
                RaisePropertyChanged(nameof(HasHyperlink));
        }
    }

    [JsonIgnore]
    public bool HasHyperlink => !string.IsNullOrWhiteSpace(Hyperlink);

    /// <summary>图标（emoji 或短字符，显示在文字前）。</summary>
    private string _icon = "";
    public string Icon
    {
        get => _icon;
        set
        {
            if (SetProperty(ref _icon, value))
            {
                RaisePropertyChanged(nameof(HasIcon));
                RaisePropertyChanged(nameof(DisplayText));
            }
        }
    }

    [JsonIgnore]
    public bool HasIcon => !string.IsNullOrWhiteSpace(Icon);

    /// <summary>图片路径（节点右侧缩略图）。</summary>
    public string ImagePath { get; set; } = "";

    /// <summary>标签集合。</summary>
    public ObservableCollection<string> Tags { get; set; } = new();

    /// <summary>层级（根为 0）。</summary>
    public int Level { get; set; }

    /// <summary>
    /// 方向：0 = 居中（根），1 = 右/上，-1 = 左/下。
    /// 由布局引擎根据布局类型维护。
    /// </summary>
    public int Direction { get; set; }

    /// <summary>
    /// 方向是否被用户显式指定。为 true 时布局不再让该节点继承父分支方向，
    /// 从而支持「在左侧分支上显式添加右侧子主题」。
    /// </summary>
    public bool DirectionLocked { get; set; }

    /// <summary>
    /// 是否已有手工摆放坐标（自由布局下不再自动排布）。
    /// 新建节点与拖拽结束后置为 true；否则自由布局会按父节点自动落位，
    /// 避免所有新主题堆在 (0,0) 同一处。
    /// </summary>
    public bool HasManualPosition { get; set; }

    /// <summary>
    /// 切到下划线形状之前的底色。下划线需要透明底，切回来时用它还原，
    /// 这样来回切换形状不会丢失原来的配色。
    /// </summary>
    public string FillBeforeUnderline { get; set; } = "";

    private bool _isCollapsed;
    public bool IsCollapsed
    {
        get => _isCollapsed;
        set
        {
            if (SetProperty(ref _isCollapsed, value))
                RaisePropertyChanged(nameof(CollapseIcon));
        }
    }

    [JsonIgnore]
    public string CollapseIcon => IsCollapsed ? "▸" : "▾";

    private bool _isSelected;
    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private bool _isEditing;
    [JsonIgnore]
    public bool IsEditing
    {
        get => _isEditing;
        set => SetProperty(ref _isEditing, value);
    }

    private bool _isBeingDragged;
    [JsonIgnore]
    public bool IsBeingDragged
    {
        get => _isBeingDragged;
        set
        {
            if (SetProperty(ref _isBeingDragged, value))
                RaisePropertyChanged(nameof(NodeOpacity));
        }
    }

    [JsonIgnore]
    public double NodeOpacity => IsBeingDragged ? 0.6 : 1.0;

    private bool _isPotentialParent;
    [JsonIgnore]
    public bool IsPotentialParent
    {
        get => _isPotentialParent;
        set => SetProperty(ref _isPotentialParent, value);
    }

    private bool _isMatched;
    /// <summary>搜索命中高亮。</summary>
    [JsonIgnore]
    public bool IsMatched
    {
        get => _isMatched;
        set => SetProperty(ref _isMatched, value);
    }

    // 拖拽时提升层级，保证被拖节点绘制在最上层
    private int _zIndex = 10;
    [JsonIgnore]
    public int ZIndex
    {
        get => _zIndex;
        set => SetProperty(ref _zIndex, value);
    }

    public MindNodeStyle Style { get; set; } = new();

    public ObservableCollection<MindNode> Children { get; set; } = new();

    [JsonIgnore]
    public MindNode? Parent { get; set; }

    [JsonIgnore]
    public bool HasChildren => Children.Count > 0;

    // ── 布局输出（必须可通知，否则拖拽 / 改形状时界面不会刷新） ──
    // X / Y 参与序列化：自由布局的手工坐标需要持久化，撤销重做也要还原位置。
    private double _x;
    public double X { get => _x; set => SetProperty(ref _x, value); }

    private double _y;
    public double Y { get => _y; set => SetProperty(ref _y, value); }

    private double _w = 120;
    [JsonIgnore] public double W { get => _w; set => SetProperty(ref _w, value); }

    private double _h = 36;
    [JsonIgnore] public double H { get => _h; set => SetProperty(ref _h, value); }

    private string _geometryData = "";
    /// <summary>节点形状对应的 SVG Path 数据（供 XAML 直接渲染）。</summary>
    [JsonIgnore]
    public string GeometryData
    {
        get => _geometryData;
        set => SetProperty(ref _geometryData, value);
    }

    [JsonIgnore]
    public string DisplayText => HasIcon ? $"{Icon} {Text}" : Text;

    /// <summary>该节点是否可见（自身可见即代表父链均展开）。</summary>
    [JsonIgnore]
    public bool IsVisible => Parent == null || (Parent.IsVisible && !Parent.IsCollapsed);

    public MindNode AddChild(MindNode child)
    {
        child.Parent = this;
        child.Level = Level + 1;
        Children.Add(child);
        return child;
    }

    /// <summary>深度优先遍历自身与所有后代。</summary>
    public IEnumerable<MindNode> Flatten()
    {
        yield return this;
        foreach (var child in Children)
            foreach (var descendant in child.Flatten())
                yield return descendant;
    }

    public bool IsDescendantOf(MindNode other)
    {
        var p = Parent;
        while (p != null)
        {
            if (ReferenceEquals(p, other)) return true;
            p = p.Parent;
        }
        return false;
    }

    public MindNode Clone(bool withChildren = true)
    {
        var clone = new MindNode
        {
            Id = Id,
            Text = Text,
            Note = Note,
            Hyperlink = Hyperlink,
            Icon = Icon,
            ImagePath = ImagePath,
            Level = Level,
            Direction = Direction,
            DirectionLocked = DirectionLocked,
            HasManualPosition = HasManualPosition,
            FillBeforeUnderline = FillBeforeUnderline,
            IsCollapsed = IsCollapsed,
            X = X,
            Y = Y,
            Style = Style.Clone(),
        };
        foreach (var tag in Tags) clone.Tags.Add(tag);
        if (withChildren)
            foreach (var child in Children)
                clone.AddChild(child.Clone());
        return clone;
    }
}

/// <summary>连线（供 UI 直接绑定的 Path Data）。</summary>
public class MindEdge : BindableBase
{
    public string SourceId { get; set; } = "";
    public string TargetId { get; set; } = "";

    private string _pathData = "";
    public string PathData
    {
        get => _pathData;
        set => SetProperty(ref _pathData, value);
    }

    private string _color = "#94A3B8";
    public string Color
    {
        get => _color;
        set => SetProperty(ref _color, value);
    }

    private double _thickness = 2;
    public double Thickness
    {
        get => _thickness;
        set => SetProperty(ref _thickness, value);
    }

    private MindLineStyle _lineStyle = MindLineStyle.Bezier;
    public MindLineStyle LineStyle
    {
        get => _lineStyle;
        set => SetProperty(ref _lineStyle, value);
    }

    private bool _isHighlighted;
    public bool IsHighlighted
    {
        get => _isHighlighted;
        set => SetProperty(ref _isHighlighted, value);
    }
}

/// <summary>思维导图文档（可持久化的完整脑图）。</summary>
public class MindDocument : BindableBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FilePath { get; set; } = "";

    private string _title = "新建测试方案脑图";
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public string Description { get; set; } = "";

    private MindLayoutType _layoutType = MindLayoutType.MindMap;
    public MindLayoutType LayoutType
    {
        get => _layoutType;
        set => SetProperty(ref _layoutType, value);
    }

    private MindTheme _theme = MindTheme.Ocean;
    public MindTheme Theme
    {
        get => _theme;
        set => SetProperty(ref _theme, value);
    }

    public MindNode? Root { get; set; }

    // ── 与 TestStudio 业务关联的元数据 ───────────────────────
    public string ProductName { get; set; } = "";
    public string Version { get; set; } = "";
    public string TestPlanId { get; set; } = "";
    public string CreateBy { get; set; } = "AI";
    public string CreatedAt { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    public DateTime LastModifiedDate { get; set; } = DateTime.Now;

    /// <summary>重建父子反向引用（反序列化后调用）。</summary>
    public void RebuildParentReferences()
    {
        if (Root == null) return;
        Root.Parent = null;
        Rebuild(Root, 0);
    }

    private static void Rebuild(MindNode node, int level)
    {
        node.Level = level;
        foreach (var child in node.Children)
        {
            child.Parent = node;
            Rebuild(child, level + 1);
        }
    }

    public int NodeCount => Root?.Flatten().Count() ?? 0;
}

/// <summary>颜色工具（对比色 + 主题色板）。</summary>
public static class MindColors
{
    /// <summary>画布是深色底：节点无底色（透明）时文字用浅色，否则会“黑字看不见”。</summary>
    public const string TextOnTransparentCanvas = "#E2E8F0";

    /// <summary>导出到白底图片时，无底色节点的文字色。</summary>
    public const string TextOnTransparentWhite = "#1E293B";

    /// <summary>根据背景色返回可读的文字色；背景透明/非法时使用 <paramref name="fallback"/>。</summary>
    public static string Contrast(string? background, string fallback = TextOnTransparentWhite)
    {
        var hex = (background ?? "").Trim().TrimStart('#');
        if (hex.Length < 6 ||
            !hex.All(Uri.IsHexDigit) ||
            background!.Trim().Equals("Transparent", StringComparison.OrdinalIgnoreCase))
            return fallback;

        try
        {
            int r = Convert.ToInt32(hex[..2], 16);
            int g = Convert.ToInt32(hex[2..4], 16);
            int b = Convert.ToInt32(hex[4..6], 16);
            double luminance = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
            return luminance > 0.6 ? "#1E293B" : "#FFFFFF";
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>各主题下按层级递进的调色板。</summary>
    public static string[] Palette(MindTheme theme) => theme switch
    {
        MindTheme.Forest => new[] { "#15803D", "#16A34A", "#22C55E", "#4ADE80", "#86EFAC", "#BBF7D0" },
        MindTheme.Sunset => new[] { "#B91C1C", "#EA580C", "#F59E0B", "#FBBF24", "#FCD34D", "#FDE68A" },
        MindTheme.Grape => new[] { "#6D28D9", "#7C3AED", "#8B5CF6", "#A78BFA", "#C4B5FD", "#DDD6FE" },
        MindTheme.Slate => new[] { "#0F172A", "#334155", "#475569", "#64748B", "#94A3B8", "#CBD5E1" },
        MindTheme.Mono => new[] { "#111827", "#374151", "#4B5563", "#6B7280", "#9CA3AF", "#D1D5DB" },
        _ => new[] { "#4F46E5", "#2563EB", "#0EA5E9", "#14B8A6", "#22C55E", "#84CC16" },
    };

    /// <summary>分支常用色（一级节点循环取色，保证相邻分支不撞色）。</summary>
    public static readonly string[] BranchColors =
    {
        "#3B82F6", "#22C55E", "#F59E0B", "#EF4444",
        "#8B5CF6", "#EC4899", "#14B8A6", "#F97316",
    };
}
