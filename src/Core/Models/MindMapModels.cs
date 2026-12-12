using Core.Enums;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace Core.Models;

public class MindMapNodeStyle : BindableBase
{
    private double _fontSize = 13;
    public double FontSize
    {
        get => _fontSize;
        set => SetProperty(ref _fontSize, value);
    }

    private string _fontFamily = "Microsoft YaHei";
    public string FontFamily
    {
        get => _fontFamily;
        set => SetProperty(ref _fontFamily, value);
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

    private double _borderThickness = 0;
    public double BorderThickness
    {
        get => _borderThickness;
        set => SetProperty(ref _borderThickness, value);
    }

    private double _borderThicknessValue = 1;
    public double BorderThicknessValue
    {
        get => _borderThicknessValue;
        set { if (SetProperty(ref _borderThicknessValue, value)) RefreshThickness(); }
    }

    private bool _borderLeft = true;
    public bool BorderLeft { get => _borderLeft; set { if (SetProperty(ref _borderLeft, value)) RefreshThickness(); } }

    private bool _borderTop = true;
    public bool BorderTop { get => _borderTop; set { if (SetProperty(ref _borderTop, value)) RefreshThickness(); } }

    private bool _borderRight = true;
    public bool BorderRight { get => _borderRight; set { if (SetProperty(ref _borderRight, value)) RefreshThickness(); } }

    private bool _borderBottom = true;
    public bool BorderBottom { get => _borderBottom; set { if (SetProperty(ref _borderBottom, value)) RefreshThickness(); } }

    // 辅助方法：通知 UI 重新读取计算属性
    private void RefreshThickness()
    {
       
    }



    private string _borderColor = "#FFFFFF";
    public string BorderColor
    {
        get => _borderColor;
        set => SetProperty(ref _borderColor, value);
    }

    private double _cornerRadius = 8;
    public double CornerRadius
    {
        get => _cornerRadius;
        set => SetProperty(ref _cornerRadius, value);
    }

    private double _width = 140;
    public double Width
    {
        get => _width;
        set => SetProperty(ref _width, Math.Max(60, value));
    }

    private double _height = 36;
    public double Height
    {
        get => _height;
        set => SetProperty(ref _height, Math.Max(24, value));
    }
}

public class MindMapNode : BindableBase
{
    public bool HasChildren => Children.Count > 0;

    // 在构造时订阅集合变化
    public MindMapNode()
    {
        Children.CollectionChanged += (_, _) =>
            RaisePropertyChanged(nameof(HasChildren));
    }
    public string Id { get; set; } = Guid.NewGuid().ToString();

    private string _text = "新主题";
    public string Text
    {
        get => _text;
        set => SetProperty(ref _text, value);
    }

    private string _note = "";
    public string Note
    {
        get => _note;
        set => SetProperty(ref _note, value);
    }

    private int _zIndex = 10;
    [JsonIgnore]
    public int ZIndex
    {
        get => _zIndex;
        set => SetProperty(ref _zIndex, value);
    }


    private bool _isBeingDragged;
    [JsonIgnore]
    public bool IsBeingDragged // 被拖拽中
    {
        get => _isBeingDragged;
        set
        {

            if (SetProperty(ref _isBeingDragged, value))
            {
                // 确保这些相关的属性也能收到通知
                RaisePropertyChanged(nameof(IsBeingDragged));
                RaisePropertyChanged(nameof(NodeOpacity));
            }

        }
    }

    private bool _isPotentialParent;
    [JsonIgnore]
    public bool IsPotentialParent // 作为潜在父节点
    {
        get => _isPotentialParent;
        set => SetProperty(ref _isPotentialParent, value);
    }

    [JsonIgnore]
    public double NodeOpacity => IsBeingDragged ? 0.6 : 1.0;



    [JsonIgnore]
    private double _x;
    public double X
    {
        get => _x;
        set => SetProperty(ref _x, value);
    }

    [JsonIgnore]
    private double _y;
    public double Y
    {
        get => _y;
        set => SetProperty(ref _y, value);
    }

    // 节点朝向：Root的子节点分左右两侧
    // MindMapNode.cs

    // 移除 [JsonIgnore]，确保方向可以被序列化保存
    private bool _isLeftSide = false;
    public bool IsLeftSide
    {
        get => _isLeftSide;
        set => SetProperty(ref _isLeftSide, value);
    }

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

    private bool _isExpanded = true;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            SetProperty(ref _isExpanded, value);
            RaisePropertyChanged(nameof(CollapseIcon));
        }
    }

    [JsonIgnore]
    public string CollapseIcon => IsExpanded ? "▾" : "▸";



    private string _color = "#6366F1";
    public string Color
    {
        get => _color;
        set
        {
            if (SetProperty(ref _color, value))
                RaisePropertyChanged(nameof(TextColor)); // 必须手动通知，因为 TextColor 是只读计算属性
        }
    }

    // 文字颜色（自动计算对比色）
    [JsonIgnore]
    public string TextColor => GetContrastColor(_color);

    public int Level { get; set; } = 0;

    // 样式
    public MindMapNodeStyle Style { get; set; } = new();

    public ObservableCollection<MindMapNode> Children { get; set; } = new();

    [JsonIgnore]
    public MindMapNode? Parent { get; set; }

    // 计算文字对比色（亮背景返回深色文字，暗背景返回浅色）
    private static string GetContrastColor(string hexColor)
    {
        try
        {
            hexColor = hexColor.TrimStart('#');
            if (hexColor.Length < 6) return "#FFFFFF";
            int r = Convert.ToInt32(hexColor[..2], 16);
            int g = Convert.ToInt32(hexColor[2..4], 16);
            int b = Convert.ToInt32(hexColor[4..6], 16);
            // 相对亮度
            double luminance = (0.299 * r + 0.587 * g + 0.114 * b) / 255;
            return luminance > 0.55 ? "#1E293B" : "#FFFFFF";
        }
        catch { return "#FFFFFF"; }
    }
}

// 连线数据（用于 UI 绑定）
public class MindMapConnection : BindableBase
{
    public string SourceId { get; set; } = "";
    public string TargetId { get; set; } = "";

    private string _path = "";
    public string Path
    {
        get => _path;
        set => SetProperty(ref _path, value);
    }

    private string _color = "#334155";
    public string Color
    {
        get => _color;
        set => SetProperty(ref _color, value);
    }
}

public class MindMap : BindableBase
{
    public string Id { get; set; }
    public string FilePath { get; set; }

    private string _title = "新建思维导图";
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }
    public string Description { get; set; } = string.Empty;

    public DocOrigin Origin = DocOrigin.Generate;

    public TestType Type = TestType.Functional;
    public string ProductName { get; set; } = string.Empty; // 关键：记录所属产品
    public string Version { get; set; } = string.Empty;     // 关键：记录所属版本
    public string TestPlanId { get; set; } = string.Empty;     // 关键：记录所属方案
    public string CreateBy { get; set; } = "AI";
    public string ImportOrCreatedDate { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    public DateTime LastModifiedDate { get; set; }

    public MindMapNode? Root { get; set; }

}
