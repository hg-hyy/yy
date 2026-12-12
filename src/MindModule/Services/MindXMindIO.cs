using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using MindModule.Models;

namespace MindModule.Services;

/// <summary>
/// XMind（.xmind，本质是 ZIP）读写。
/// 兼容 XMind 2023+ 的 content.json 与 XMind 8 的 content.xml 两种格式。
/// </summary>
public static class MindXMindIO
{
    private static readonly string[] LevelColors =
    {
        "#6366F1", "#3B82F6", "#22C55E", "#F59E0B", "#8B5CF6", "#EC4899",
    };

    private static readonly Dictionary<string, string> StyleColorMap = new()
    {
        { "topic-blue", "#3B82F6" }, { "topic-green", "#22C55E" },
        { "topic-orange", "#F59E0B" }, { "topic-pink", "#EC4899" },
        { "topic-purple", "#8B5CF6" }, { "topic-red", "#EF4444" },
        { "topic-teal", "#14B8A6" },
    };

    // ══════════════════════════════════════════════════════
    // 导入
    // ══════════════════════════════════════════════════════

    public static async Task<MindDocument> ImportAsync(string filePath)
    {
        using var zip = ZipFile.OpenRead(filePath);
        string title = Path.GetFileNameWithoutExtension(filePath);

        var jsonEntry = zip.GetEntry("content.json");
        if (jsonEntry != null)
        {
            using var stream = jsonEntry.Open();
            using var reader = new StreamReader(stream);
            var doc = ParseXMindJson(await reader.ReadToEndAsync(), title);
            doc.RebuildParentReferences();
            return doc;
        }

        var xmlEntry = zip.GetEntry("content.xml");
        if (xmlEntry != null)
        {
            using var stream = xmlEntry.Open();
            using var reader = new StreamReader(stream);
            var doc = ParseXMindXml(await reader.ReadToEndAsync(), title);
            doc.RebuildParentReferences();
            return doc;
        }

        throw new InvalidDataException("无法识别的 XMind 文件：缺少 content.json 或 content.xml");
    }

    private static MindDocument ParseXMindJson(string json, string defaultTitle)
    {
        var doc = new MindDocument { Title = defaultTitle };

        using var jsonDoc = JsonDocument.Parse(json);
        var rootEl = jsonDoc.RootElement;
        var sheet = rootEl.ValueKind == JsonValueKind.Array && rootEl.GetArrayLength() > 0
            ? rootEl[0]
            : rootEl;

        if (sheet.TryGetProperty("title", out var t))
            doc.Title = t.GetString() ?? defaultTitle;

        if (sheet.TryGetProperty("rootTopic", out var rootTopic))
            doc.Root = ParseJsonNode(rootTopic, 0);
        else if (sheet.TryGetProperty("topic", out var topic))
            doc.Root = ParseJsonNode(topic, 0);

        doc.Root ??= new MindNode { Text = doc.Title };
        return doc;
    }

    private static MindNode ParseJsonNode(JsonElement el, int level)
    {
        var node = new MindNode
        {
            Level = level,
            Style = new MindNodeStyle
            {
                BorderColor = level < LevelColors.Length ? LevelColors[level] : LevelColors[^1],
                Fill = level == 0 ? "#4F46E5" : "#FFFFFF",
                FontSize = level == 0 ? 16 : 13,
                IsBold = level <= 1,
            },
        };

        if (el.TryGetProperty("id", out var id))
            node.Id = id.GetString() ?? node.Id;

        if (el.TryGetProperty("title", out var title))
            node.Text = title.GetString() ?? "主题";

        if (el.TryGetProperty("notes", out var notes) &&
            notes.TryGetProperty("plain", out var plain) &&
            plain.TryGetProperty("content", out var content))
            node.Note = content.GetString() ?? "";

        if (el.TryGetProperty("href", out var href))
            node.Hyperlink = href.GetString() ?? "";

        if (el.TryGetProperty("style", out var style) &&
            style.TryGetProperty("properties", out var props))
        {
            if (props.TryGetProperty("fill-color", out var fill) ||
                props.TryGetProperty("svg:fill", out fill))
                node.Style.Fill = fill.GetString() ?? node.Style.Fill;

            if (props.TryGetProperty("border-line-color", out var bc) ||
                props.TryGetProperty("line-color", out bc))
                node.Style.BorderColor = bc.GetString() ?? node.Style.BorderColor;
        }

        if (el.TryGetProperty("children", out var children) &&
            children.TryGetProperty("attached", out var attached))
        {
            foreach (var child in attached.EnumerateArray())
                node.AddChild(ParseJsonNode(child, level + 1));
        }

        return node;
    }

    private static MindDocument ParseXMindXml(string xml, string defaultTitle)
    {
        var doc = new MindDocument { Title = defaultTitle };
        var xdoc = XDocument.Parse(xml);
        XNamespace ns = "urn:xmind:xmap:xmlns:content:2.0";

        var sheet = xdoc.Descendants(ns + "sheet").FirstOrDefault()
                    ?? xdoc.Descendants("sheet").FirstOrDefault();
        if (sheet == null) return doc;

        var titleEl = sheet.Element(ns + "title") ?? sheet.Element("title");
        if (titleEl != null) doc.Title = titleEl.Value;

        var rootTopic = sheet.Element(ns + "topic") ?? sheet.Element("topic");
        if (rootTopic != null) doc.Root = ParseXmlNode(rootTopic, 0, ns);

        doc.Root ??= new MindNode { Text = doc.Title };
        return doc;
    }

    private static MindNode ParseXmlNode(XElement el, int level, XNamespace ns)
    {
        var node = new MindNode
        {
            Level = level,
            Style = new MindNodeStyle
            {
                BorderColor = level < LevelColors.Length ? LevelColors[level] : LevelColors[^1],
                Fill = level == 0 ? "#4F46E5" : "#FFFFFF",
                FontSize = level == 0 ? 16 : 13,
                IsBold = level <= 1,
            },
        };

        node.Id = el.Attribute("id")?.Value ?? node.Id;

        var titleEl = el.Element(ns + "title") ?? el.Element("title");
        node.Text = titleEl?.Value ?? "主题";

        var styleId = el.Attribute("style-id")?.Value ?? "";
        if (StyleColorMap.TryGetValue(styleId, out var mapped)) node.Style.BorderColor = mapped;

        var notesEl = el.Element(ns + "notes") ?? el.Element("notes");
        if (notesEl != null)
        {
            var plainEl = notesEl.Element(ns + "plain") ?? notesEl.Element("plain");
            node.Note = plainEl?.Value ?? "";
        }

        var childrenEl = el.Element(ns + "children") ?? el.Element("children");
        var topicsEl = childrenEl?.Element(ns + "topics") ?? childrenEl?.Element("topics");
        if (topicsEl != null)
        {
            foreach (var child in topicsEl.Elements(ns + "topic").Concat(topicsEl.Elements("topic")))
                node.AddChild(ParseXmlNode(child, level + 1, ns));
        }

        return node;
    }

    // ══════════════════════════════════════════════════════
    // 导出
    // ══════════════════════════════════════════════════════

    public static async Task ExportAsync(MindDocument doc, string filePath)
    {
        string contentJson = BuildXMindJson(doc);

        if (File.Exists(filePath)) File.Delete(filePath);

        using var zip = ZipFile.Open(filePath, ZipArchiveMode.Create);

        var contentEntry = zip.CreateEntry("content.json", CompressionLevel.Optimal);
        await using (var stream = contentEntry.Open())
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            await writer.WriteAsync(contentJson);
        }

        var metaEntry = zip.CreateEntry("metadata.json", CompressionLevel.Optimal);
        await using (var stream = metaEntry.Open())
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            await writer.WriteAsync("""
            {
              "creator": { "name": "MindModule", "version": "1.0" },
              "activeSheetId": "sheet_1",
              "modifier": "MindModule"
            }
            """);
        }
    }

    private static string BuildXMindJson(MindDocument doc)
    {
        var sheet = new
        {
            id = "sheet_1",
            title = doc.Title,
            rootTopic = BuildJsonNode(doc.Root),
        };
        return JsonSerializer.Serialize(new[] { sheet }, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    private static object? BuildJsonNode(MindNode? node)
    {
        if (node == null) return null;
        string fill = string.IsNullOrWhiteSpace(node.Style.Fill) ||
                      node.Style.Fill.Equals("Transparent", StringComparison.OrdinalIgnoreCase)
            ? node.Style.BorderColor
            : node.Style.Fill;

        return new
        {
            id = node.Id,
            title = node.Text,
            notes = string.IsNullOrWhiteSpace(node.Note)
                ? null
                : new { plain = new { content = node.Note } },
            href = string.IsNullOrWhiteSpace(node.Hyperlink) ? null : node.Hyperlink,
            style = new { properties = new { fillColor = fill, borderLineColor = node.Style.BorderColor } },
            children = node.Children.Count > 0
                ? new { attached = node.Children.Select(BuildJsonNode).ToArray() }
                : null,
        };
    }
}
