using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MindModule.Layout;
using MindModule.Models;
using CoreMindMap = Core.Models.MindMap;
using CoreMindNode = Core.Models.MindMapNode;
using CoreMindStyle = Core.Models.MindMapNodeStyle;

namespace MindModule.Services;

/// <summary>
/// JSON 序列化（自有格式），以及与 TestStudio 既有 <see cref="CoreMindMap"/> 的互转。
/// 与 Core 模型互转保证 MindModule 生成的脑图能被资源管理器、Agent 等既有模块识别。
/// </summary>
public static class MindJsonIO
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(MindDocument doc) => JsonSerializer.Serialize(doc, Options);

    public static MindDocument? Deserialize(string json)
    {
        var doc = JsonSerializer.Deserialize<MindDocument>(json, Options);
        doc?.RebuildParentReferences();
        doc?.Root?.Flatten().ToList().ForEach(n => MindLayoutEngine.Measure(n));
        return doc;
    }

    // ══════════════════════════════════════════════════════
    // 与 Core 模型互转
    // ══════════════════════════════════════════════════════

    public static CoreMindMap ToCore(MindDocument doc)
    {
        var core = new CoreMindMap
        {
            Id = doc.Id,
            FilePath = doc.FilePath,
            Title = doc.Title,
            Description = doc.Description,
            ProductName = doc.ProductName,
            Version = doc.Version,
            TestPlanId = doc.TestPlanId,
            CreateBy = doc.CreateBy,
            ImportOrCreatedDate = doc.CreatedAt,
            LastModifiedDate = doc.LastModifiedDate,
            Root = doc.Root == null ? null : ToCoreNode(doc.Root),
        };
        return core;
    }

    private static CoreMindNode ToCoreNode(MindNode node)
    {
        string color = IsTransparent(node.Style.Fill) ? node.Style.BorderColor : node.Style.Fill;

        var core = new CoreMindNode
        {
            Id = node.Id,
            Text = node.Text,
            Note = node.Note,
            Level = node.Level,
            Color = color,
            IsExpanded = !node.IsCollapsed,
            IsLeftSide = node.Direction < 0,
            X = node.X,
            Y = node.Y,
            Style = new CoreMindStyle
            {
                FontSize = node.Style.FontSize,
                FontFamily = node.Style.FontFamily,
                IsBold = node.Style.IsBold,
                IsItalic = node.Style.IsItalic,
                BorderColor = node.Style.BorderColor,
                BorderThickness = node.Style.BorderThickness,
                CornerRadius = node.Style.CornerRadius,
                Width = node.W,
                Height = node.H,
            },
        };

        foreach (var child in node.Children)
        {
            var cc = ToCoreNode(child);
            cc.Parent = core;
            core.Children.Add(cc);
        }
        return core;
    }

    public static MindDocument FromCore(CoreMindMap core)
    {
        var doc = new MindDocument
        {
            Id = string.IsNullOrEmpty(core.Id) ? Guid.NewGuid().ToString("N") : core.Id,
            FilePath = core.FilePath ?? "",
            Title = core.Title,
            Description = core.Description ?? "",
            ProductName = core.ProductName ?? "",
            Version = core.Version ?? "",
            TestPlanId = core.TestPlanId ?? "",
            CreateBy = string.IsNullOrEmpty(core.CreateBy) ? "AI" : core.CreateBy,
            CreatedAt = core.ImportOrCreatedDate ?? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            LastModifiedDate = core.LastModifiedDate,
            Root = core.Root == null ? null : FromCoreNode(core.Root),
        };
        doc.RebuildParentReferences();
        return doc;
    }

    private static MindNode FromCoreNode(CoreMindNode core)
    {
        var node = new MindNode
        {
            Id = string.IsNullOrEmpty(core.Id) ? Guid.NewGuid().ToString("N") : core.Id,
            Text = core.Text ?? "",
            Note = core.Note ?? "",
            Level = core.Level,
            Direction = core.IsLeftSide ? -1 : (core.Level == 0 ? 0 : 1),
            IsCollapsed = !core.IsExpanded,
            X = core.X,
            Y = core.Y,
            Style = new MindNodeStyle
            {
                FontSize = core.Style?.FontSize ?? 13,
                FontFamily = core.Style?.FontFamily ?? "Microsoft YaHei",
                IsBold = core.Style?.IsBold ?? false,
                IsItalic = core.Style?.IsItalic ?? false,
                BorderColor = string.IsNullOrEmpty(core.Style?.BorderColor)
                    ? (core.Color ?? "#6366F1")
                    : core.Style.BorderColor,
                BorderThickness = core.Style?.BorderThickness ?? 1.5,
                CornerRadius = core.Style?.CornerRadius ?? 8,
                Fill = string.IsNullOrEmpty(core.Color) ? "#FFFFFF" : core.Color,
            },
        };

        if (core.Style != null && core.Style.Width > 0) node.W = core.Style.Width;
        if (core.Style != null && core.Style.Height > 0) node.H = core.Style.Height;

        foreach (var child in core.Children)
            node.AddChild(FromCoreNode(child));

        return node;
    }

    private static bool IsTransparent(string? color)
        => string.IsNullOrWhiteSpace(color) ||
           color.Equals("Transparent", StringComparison.OrdinalIgnoreCase);
}
