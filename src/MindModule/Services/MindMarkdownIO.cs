using System.Text;
using System.Text.RegularExpressions;
using MindModule.Models;

namespace MindModule.Services;

/// <summary>
/// Markdown ⇄ 思维导图 的互转。
/// 这是 Agent 生成测试方案脑图的核心入口：Agent 输出 Markdown，
/// 这里解析为富结构 <see cref="MindDocument"/>。
/// 支持标题（#）、列表（- / * / + / 1.）、引用（&gt; 备注）、行内链接与加粗。
/// </summary>
public static class MindMarkdownIO
{
    private static readonly Regex ListRegex = new(@"^(\s*)([-*+]|\d+[.)])\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex LinkRegex = new(@"\[(.+?)\]\((https?://[^\s)]+)\)", RegexOptions.Compiled);
    private static readonly Regex BoldRegex = new(@"\*\*(.+?)\*\*", RegexOptions.Compiled);

    /// <summary>解析 Markdown 为脑图文档。</summary>
    public static MindDocument Parse(string markdown, string title)
    {
        var doc = new MindDocument { Title = title };
        if (string.IsNullOrWhiteSpace(markdown)) return doc;

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        MindNode? root = null;
        MindNode? last = null;
        var headingMap = new Dictionary<int, MindNode>();
        var listStack = new Stack<(int indent, int level)>();

        var palette = MindColors.Palette(MindTheme.Ocean);

        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string trimmed = raw.TrimStart();
            int leading = raw.Length - trimmed.Length;

            // 备注（引用行）挂到上一个节点
            if (trimmed.StartsWith(">"))
            {
                if (last != null)
                {
                    string note = CleanInline(trimmed.TrimStart('>').Trim());
                    last.Note = string.IsNullOrEmpty(last.Note) ? note : last.Note + "\n" + note;
                }
                continue;
            }

            MindNode? node = null;
            int level = -1;

            if (trimmed.StartsWith("#"))
            {
                int hashes = 0;
                while (hashes < trimmed.Length && trimmed[hashes] == '#') hashes++;
                level = hashes - 1;
                node = new MindNode { Text = CleanInline(trimmed[hashes..].Trim()) };
                listStack.Clear();
            }
            else if (ListRegex.IsMatch(raw))
            {
                var m = ListRegex.Match(raw);
                string content = m.Groups[3].Value.Trim();
                node = new MindNode { Text = CleanInline(content) };

                int baseLevel = headingMap.Count > 0 ? headingMap.Keys.Max() : -1;
                if (listStack.Count == 0)
                {
                    level = baseLevel + 1;
                    listStack.Push((leading, level));
                }
                else
                {
                    var top = listStack.Peek();
                    if (leading > top.indent)
                    {
                        level = top.level + 1;
                        listStack.Push((leading, level));
                    }
                    else if (leading < top.indent)
                    {
                        while (listStack.Count > 1 && leading < listStack.Peek().indent) listStack.Pop();
                        level = listStack.Peek().level;
                    }
                    else
                    {
                        level = top.level;
                    }
                }
            }

            if (node == null || level < 0) continue;

            node.Level = level;
            ApplyLevelStyle(node, level, palette);

            if (level == 0)
            {
                root ??= node;
                headingMap[0] = node;
            }
            else
            {
                if (headingMap.TryGetValue(level - 1, out var parent))
                {
                    parent.AddChild(node);
                }
                else if (root != null)
                {
                    root.AddChild(node);
                    node.Level = root.Level + 1;
                    ApplyLevelStyle(node, node.Level, palette);
                }

                // 一级分支循环取分支色
                if (node.Level == 1)
                {
                    int idx = Math.Max(0, (root?.Children.Count ?? 1) - 1);
                    node.Style.BorderColor = MindColors.BranchColors[idx % MindColors.BranchColors.Length];
                    node.Style.Fill = node.Style.BorderColor;
                }

                headingMap[level] = node;
            }

            foreach (var key in headingMap.Keys.Where(k => k > node.Level).ToList())
                headingMap.Remove(key);

            last = node;
        }

        root ??= new MindNode { Text = "空方案" };
        ApplyLevelStyle(root, 0, palette);
        root.Style.FontSize = 16;
        root.Style.IsBold = true;

        doc.Root = root;
        doc.RebuildParentReferences();
        AutoAssignDirections(root);
        return doc;
    }

    private static void ApplyLevelStyle(MindNode node, int level, string[] palette)
    {
        string color = level < palette.Length ? palette[level] : palette[^1];
        var style = node.Style;

        switch (level)
        {
            case 0:
                style.FontSize = 16;
                style.IsBold = true;
                style.Fill = "#4F46E5";
                style.BorderColor = "#4F46E5";
                style.BorderThickness = 0;
                style.CornerRadius = 12;
                break;
            case 1:
                style.FontSize = 14;
                style.IsBold = true;
                style.Fill = color;
                style.BorderColor = color;
                style.BorderThickness = 0;
                style.CornerRadius = 10;
                break;
            case 2:
                style.FontSize = 12.5;
                style.IsBold = false;
                style.Fill = "#FFFFFF";
                style.BorderColor = color;
                style.BorderThickness = 1.6;
                style.CornerRadius = 8;
                break;
            default:
                style.FontSize = 12;
                style.IsBold = false;
                style.Fill = "#F8FAFC";
                style.BorderColor = color;
                style.BorderThickness = 1.2;
                style.CornerRadius = 6;
                break;
        }
    }

    /// <summary>根节点的一级子节点按左右均衡分配方向。</summary>
    public static void AutoAssignDirections(MindNode root)
    {
        for (int i = 0; i < root.Children.Count; i++)
        {
            var child = root.Children[i];
            child.Direction = (i % 2 != 0) ? -1 : 1;
            SetDirection(child, child.Direction);
        }
    }

    private static void SetDirection(MindNode node, int dir)
    {
        node.Direction = dir;
        foreach (var c in node.Children) SetDirection(c, dir);
    }

    private static string CleanInline(string text)
    {
        text = LinkRegex.Replace(text, "$1");
        text = BoldRegex.Replace(text, "$1");
        text = text.Replace("`", "");
        return text.Trim();
    }

    /// <summary>导出为 Markdown（前三层用标题，深层用列表）。</summary>
    public static string Serialize(MindDocument doc)
    {
        var sb = new StringBuilder();
        if (doc.Root != null) Write(doc.Root, 0, sb);
        return sb.ToString().TrimEnd() + "\n";
    }

    private static void Write(MindNode node, int depth, StringBuilder sb)
    {
        if (depth < 3)
            sb.Append(new string('#', depth + 1)).Append(' ').Append(node.Text).Append('\n');
        else
            sb.Append(new string(' ', (depth - 3) * 2)).Append("- ").Append(node.Text).Append('\n');

        if (!string.IsNullOrWhiteSpace(node.Note))
        {
            foreach (var line in node.Note.Replace("\r\n", "\n").Split('\n'))
                if (!string.IsNullOrWhiteSpace(line))
                    sb.Append(new string(' ', Math.Min(depth, 6) * 2)).Append("> ").Append(line.Trim()).Append('\n');
        }

        foreach (var child in node.Children) Write(child, depth + 1, sb);
    }

    /// <summary>转成文本大纲（Tab 缩进），用于大纲面板与复制。</summary>
    public static string SerializeOutline(MindDocument doc)
    {
        var sb = new StringBuilder();
        if (doc.Root != null) Outline(doc.Root, 0, sb);
        return sb.ToString();
    }

    private static void Outline(MindNode node, int depth, StringBuilder sb)
    {
        sb.Append(new string(' ', depth * 4)).Append("- ").Append(node.Text).Append('\n');
        foreach (var child in node.Children) Outline(child, depth + 1, sb);
    }
}
