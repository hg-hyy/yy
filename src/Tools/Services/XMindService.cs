using Newtonsoft.Json;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Core.Models;

namespace Tools.Services;

public interface IXMindService
{
    /// <summary>导入 .xmind 文件（ZIP 格式，内含 content.json 或 content.xml）</summary>
    Task<MindMap> ImportAsync(string filePath);

    /// <summary>导出为 .xmind 文件</summary>
    Task ExportAsync(MindMap mindMap, string filePath);

    /// <summary>导出为纯 JSON（内部格式，方便持久化）</summary>
    Task ExportJsonAsync(MindMap mindMap, string filePath);

    /// <summary>从 JSON 导入</summary>
    Task<MindMap> ImportJsonAsync(string filePath);
}

public class XMindService : IXMindService
{
    // XMind 8/2023 的主题颜色映射
    private static readonly Dictionary<string, string> StyleColorMap = new()
    {
        { "topic-blue",   "#3B82F6" },
        { "topic-green",  "#22C55E" },
        { "topic-orange", "#F59E0B" },
        { "topic-pink",   "#EC4899" },
        { "topic-purple", "#8B5CF6" },
        { "topic-red",    "#EF4444" },
        { "topic-teal",   "#14B8A6" },
    };

    private static readonly string[] LevelColors =
    {
        "#6366F1", // 根节点 - 靛蓝
        "#3B82F6", // 一级 - 蓝
        "#22C55E", // 二级 - 绿
        "#F59E0B", // 三级 - 橙
        "#8B5CF6", // 四级 - 紫
        "#EC4899", // 五级+ - 粉
    };

    // ══════════════════════════════════════════
    // 导入
    // ══════════════════════════════════════════

    public async Task<MindMap> ImportAsync(string filePath)
    {
        // .xmind 本质是 ZIP 压缩包
        using var zip = ZipFile.OpenRead(filePath);

        // 优先尝试 XMind 2023+ 的 JSON 格式
        var jsonEntry = zip.GetEntry("content.json");
        if (jsonEntry != null)
        {
            using var stream = jsonEntry.Open();
            using var reader = new StreamReader(stream);
            string json = await reader.ReadToEndAsync();
            return ParseXMindJson(json, System.IO.Path.GetFileNameWithoutExtension(filePath));
        }

        // 兼容 XMind 8 的 XML 格式
        var xmlEntry = zip.GetEntry("content.xml");
        if (xmlEntry != null)
        {
            using var stream = xmlEntry.Open();
            using var reader = new StreamReader(stream);
            string xml = await reader.ReadToEndAsync();
            return ParseXMindXml(xml, System.IO.Path.GetFileNameWithoutExtension(filePath));
        }

        throw new InvalidDataException("无法识别的 XMind 格式，缺少 content.json 或 content.xml");
    }

    // 解析 XMind 2023+ JSON 格式
    private MindMap ParseXMindJson(string json, string defaultTitle)
    {
        var mindMap = new MindMap { Title = defaultTitle };

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // XMind JSON 是数组，第一个元素是第一张图
        var sheet = root.ValueKind == JsonValueKind.Array
            ? root[0]
            : root;

        if (sheet.TryGetProperty("title", out var titleEl))
            mindMap.Title = titleEl.GetString() ?? defaultTitle;

        if (sheet.TryGetProperty("rootTopic", out var rootTopic))
            mindMap.Root = ParseJsonNode(rootTopic, null, 0);

        return mindMap;
    }

    private MindMapNode ParseJsonNode(JsonElement el, MindMapNode? parent, int level)
    {
        var node = new MindMapNode
        {
            Level = level,
            Parent = parent,
            Color = level < LevelColors.Length ? LevelColors[level] : LevelColors[^1]
        };

        if (el.TryGetProperty("id", out var id))
            node.Id = id.GetString() ?? node.Id;

        if (el.TryGetProperty("title", out var title))
            node.Text = title.GetString() ?? "主题";

        // 提取备注
        if (el.TryGetProperty("notes", out var notes)
            && notes.TryGetProperty("plain", out var plain)
            && plain.TryGetProperty("content", out var noteContent))
            node.Note = noteContent.GetString() ?? "";

        // 提取样式颜色
        if (el.TryGetProperty("style", out var style)
            && style.TryGetProperty("properties", out var props)
            && props.TryGetProperty("fill-color", out var fillColor))
            node.Color = fillColor.GetString() ?? node.Color;

        // 递归子节点
        if (el.TryGetProperty("children", out var children)
            && children.TryGetProperty("attached", out var attached))
        {
            foreach (var child in attached.EnumerateArray())
            {
                var childNode = ParseJsonNode(child, node, level + 1);
                node.Children.Add(childNode);
            }
        }

        return node;
    }

    // 解析 XMind 8 XML 格式
    private MindMap ParseXMindXml(string xml, string defaultTitle)
    {
        var mindMap = new MindMap { Title = defaultTitle };
        var doc = XDocument.Parse(xml);
        XNamespace ns = "urn:xmind:xmap:xmlns:content:2.0";

        var sheet = doc.Descendants(ns + "sheet").FirstOrDefault()
                    ?? doc.Descendants("sheet").FirstOrDefault();
        if (sheet == null) return mindMap;

        var titleEl = sheet.Element(ns + "title") ?? sheet.Element("title");
        if (titleEl != null) mindMap.Title = titleEl.Value;

        var rootTopicEl = sheet.Element(ns + "topic") ?? sheet.Element("topic");
        if (rootTopicEl != null)
            mindMap.Root = ParseXmlNode(rootTopicEl, null, 0, ns);

        return mindMap;
    }

    private MindMapNode ParseXmlNode(XElement el, MindMapNode? parent, int level, XNamespace ns)
    {
        var node = new MindMapNode
        {
            Level = level,
            Parent = parent,
            Color = level < LevelColors.Length ? LevelColors[level] : LevelColors[^1]
        };

        node.Id = el.Attribute("id")?.Value ?? node.Id;

        var titleEl = el.Element(ns + "title") ?? el.Element("title");
        node.Text = titleEl?.Value ?? "主题";

        // 尝试从 styleId 映射颜色
        var styleId = el.Attribute("style-id")?.Value ?? "";
        if (StyleColorMap.TryGetValue(styleId, out var mappedColor))
            node.Color = mappedColor;

        // 提取备注
        var notesEl = el.Element(ns + "notes") ?? el.Element("notes");
        if (notesEl != null)
        {
            var plainEl = notesEl.Element(ns + "plain") ?? notesEl.Element("plain");
            node.Note = plainEl?.Value ?? "";
        }

        // 递归子节点
        var childrenEl = el.Element(ns + "children") ?? el.Element("children");
        if (childrenEl != null)
        {
            var topicsEl = childrenEl.Element(ns + "topics") ?? childrenEl.Element("topics");
            if (topicsEl != null)
            {
                foreach (var child in topicsEl.Elements(ns + "topic").Concat(topicsEl.Elements("topic")))
                {
                    var childNode = ParseXmlNode(child, node, level + 1, ns);
                    node.Children.Add(childNode);
                }
            }
        }

        return node;
    }

    // ══════════════════════════════════════════
    // 导出
    // ══════════════════════════════════════════

    public async Task ExportAsync(MindMap mindMap, string filePath)
    {
        // 生成 XMind 2023 JSON content
        string contentJson = BuildXMindJson(mindMap);

        // 写入 ZIP（.xmind 格式）
        if (File.Exists(filePath)) File.Delete(filePath);

        using var zip = ZipFile.Open(filePath, ZipArchiveMode.Create);

        // content.json
        var contentEntry = zip.CreateEntry("content.json");
        await using var contentStream = contentEntry.Open();
        await using var contentWriter = new StreamWriter(contentStream);
        await contentWriter.WriteAsync(contentJson);

        // metadata.json（XMind 必须有）
        var metaEntry = zip.CreateEntry("metadata.json");
        await using var metaStream = metaEntry.Open();
        await using var metaWriter = new StreamWriter(metaStream);
        await metaWriter.WriteAsync($$"""
        {
          "creator": {
            "name": "TestStudio",
            "version": "1.0"
          },
          "activeSheetId": "sheet_1",
          "modifier": "TestStudio"
        }
        """);
    }

    private string BuildXMindJson(MindMap mindMap)
    {
        var sheet = new
        {
            id = "sheet_1",
            title = mindMap.Title,
            rootTopic = BuildJsonNode(mindMap.Root)
        };

        return JsonConvert.SerializeObject(new[] { sheet });
    }

    private object BuildJsonNode(MindMapNode? node)
    {
        if (node == null) return new { };

        return new
        {
            id = node.Id,
            title = node.Text,
            notes = string.IsNullOrEmpty(node.Note) ? null : new
            {
                plain = new { content = node.Note }
            },
            style = new
            {
                properties = new
                {
                    fillColor = node.Color,
                }
            },
            children = node.Children.Count > 0 ? new
            {
                attached = node.Children.Select(c => BuildJsonNode(c)).ToArray()
            } : null
        };
    }

    // ══════════════════════════════════════════
    // 内部 JSON 格式（持久化用）
    // ══════════════════════════════════════════

    public async Task ExportJsonAsync(MindMap mindMap, string filePath)
    {
        string json = JsonConvert.SerializeObject(mindMap);
        await File.WriteAllTextAsync(filePath, json);
    }

    public async Task<MindMap> ImportJsonAsync(string filePath)
    {
        string json = await File.ReadAllTextAsync(filePath);

        var mindMap = JsonConvert.DeserializeObject<MindMap>(json)
                      ?? new MindMap();

        // 恢复 Parent 引用（JSON 不序列化循环引用）
        if (mindMap.Root != null)
            RestoreParentRefs(mindMap.Root, null);

        return mindMap;
    }

    private void RestoreParentRefs(MindMapNode node, MindMapNode? parent)
    {
        node.Parent = parent;
        foreach (var child in node.Children)
            RestoreParentRefs(child, node);
    }
}