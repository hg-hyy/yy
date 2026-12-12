using Core.Services;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text;

namespace Agent.Mcp;

/// <summary>
/// 只读 MCP 工具集（2026-12-07，G8）。
///
/// <para><b>为什么只做只读</b>：MCP 客户端（Cursor / Claude Desktop / Cline）里，模型调工具是
/// **直接执行**的 —— 没有"弹窗问用户"这个概念。本产品的写操作全都要过
/// <c>ToolAccessPolicy</c> 三档（红线拒绝 / 危险弹窗 / 静默放行），而那一套在 MCP 场景下
/// 没有落点。所以这里只暴露**零副作用**的查询能力：看得见，改不了。</para>
///
/// <para><b>价值在哪</b>：A2A 的消费者是"另一个 Agent"，MCP 的消费者是"AI IDE / 桌面客户端"。
/// 后者的市场规模大得多，而且不需要写任何插件 —— 任何 MCP 客户端填个命令就能连上。</para>
///
/// <para><b>所有路径都被限制在数据根内</b>：<see cref="ResolveInside"/> 用
/// <c>GetFullPath</c> 规范化后比前缀，<c>../../..</c> 这类穿越会被拒。这不是可选的加固——
/// 这些工具的参数是**模型**填的，模型会被诱导。</para>
/// </summary>
[McpServerToolType]
public sealed class ReadOnlyMcpTools
{
    /// <summary>单次读取上限。超过就截断并明确告知（而不是悄悄返回半截）。</summary>
    private const int MaxFileBytes = 512 * 1024;

    /// <summary>单次搜索返回的命中上限。</summary>
    private const int MaxHits = 200;

    // ── 目录与结构 ────────────────────────────────────────────────────────

    [McpServerTool(Name = "list_workspaces")]
    [Description("列出 TestStudio 的所有工作区，以及每个工作区下的产品与版本。返回缩进文本，"
                 + "用于让模型知道「这台机器上有什么」，再决定搜哪个产品。")]
    public static string ListWorkspaces()
    {
        var root = DataRoot.Resolve();
        var workspacesDir = Path.Combine(root, "Workspaces");

        var sb = new StringBuilder();
        sb.AppendLine($"数据根：{root}");

        if (!Directory.Exists(workspacesDir))
        {
            sb.AppendLine("（没有 Workspaces 目录：这个数据根里还没有任何工作区）");
            return sb.ToString();
        }

        string[] dirs;
        try { dirs = Directory.GetDirectories(workspacesDir); }
        catch (Exception ex) { return $"读取工作区目录失败：{ex.Message}"; }

        if (dirs.Length == 0)
        {
            sb.AppendLine("（Workspaces 目录是空的）");
            return sb.ToString();
        }

        foreach (var dir in dirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(dir);
            // .git 之类不是工作区
            if (name.StartsWith('.')) continue;

            sb.AppendLine($"{name}");

            // 工作区下：产品 → 版本（版本是磁盘目录，配置里不存）
            string[] products;
            try { products = Directory.GetDirectories(dir); }
            catch { continue; }

            foreach (var product in products.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var productName = Path.GetFileName(product);
                if (productName.StartsWith('.') ||
                    productName is "McpServer" or "Templates" or "Skills") continue;

                string[] versions;
                try { versions = Directory.GetDirectories(product); }
                catch { continue; }

                var versionNames = versions
                    .Select(Path.GetFileName)
                    .Where(v => !string.IsNullOrWhiteSpace(v) && !v!.StartsWith('.'))
                    .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                sb.AppendLine(versionNames.Length == 0
                    ? $"  - {productName}"
                    : $"  - {productName}：{string.Join(" / ", versionNames)}");
            }
        }

        return sb.ToString();
    }

    [McpServerTool(Name = "list_folder")]
    [Description("列出一个目录下的文件与子目录（只读）。path 是相对数据根的路径，例如 "
                 + "Workspaces/hyy/安全数采网关/V3.0.261130/TestPlans；留空 = 数据根。")]
    public static string ListFolder(
        [Description("相对数据根的路径；留空看数据根")] string? path = null)
    {
        if (ResolveInside(path) is not { } dir) return RejectPath(path);
        if (!Directory.Exists(dir)) return $"目录不存在：{path}";

        try
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{Relative(dir)}/");

            foreach (var sub in Directory.GetDirectories(dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"  [dir]  {Path.GetFileName(sub)}");

            foreach (var file in Directory.GetFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var info = new FileInfo(file);
                sb.AppendLine($"         {info.Name}  ({FormatSize(info.Length)})");
            }

            return sb.ToString();
        }
        catch (Exception ex) { return $"列目录失败：{ex.Message}"; }
    }

    // ── 搜索 ──────────────────────────────────────────────────────────────

    [McpServerTool(Name = "search_files")]
    [Description("按**文件名**在数据根内递归搜（只读）。例如找所有含「登录」的文件名。"
                 + "scope 可缩小到某个工作区/产品/版本目录。")]
    public static string SearchFiles(
        [Description("文件名关键词（大小写不敏感，多个词用空格分隔，全部命中才算）")] string query,
        [Description("搜索起点（相对数据根）；留空 = 整个数据根")] string? scope = null,
        [Description("最多返回多少条，默认 50，上限 200")] int max = 50)
    {
        if (string.IsNullOrWhiteSpace(query)) return "query 不能为空。";
        if (ResolveInside(scope) is not { } start) return RejectPath(scope);
        if (!Directory.Exists(start)) return $"目录不存在：{scope}";

        var words = query.Split([' ', ',', '，', '、'], StringSplitOptions.RemoveEmptyEntries);
        var limit = max <= 0 ? 50 : Math.Min(max, MaxHits);

        var hits = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(start, "*", SearchOption.AllDirectories))
            {
                // 跳过 .git 与二进制噪音：模型搜的是内容文件，不是仓库内部对象
                if (file.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}")) continue;

                var name = Path.GetFileName(file);
                if (!words.All(w => name.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;

                hits.Add(Relative(file));
                if (hits.Count >= limit) break;
            }
        }
        catch (Exception ex) { return $"搜索失败：{ex.Message}"; }

        if (hits.Count == 0) return $"没有文件名匹配「{query}」的文件（搜索范围：{Relative(start)}）。";

        var sb = new StringBuilder($"文件名匹配「{query}」：{hits.Count} 条");
        if (hits.Count >= limit) sb.Append($"（已截断到 {limit} 条，可加 scope 缩小范围）");
        sb.AppendLine();
        foreach (var hit in hits) sb.AppendLine($"  {hit}");
        return sb.ToString();
    }

    [McpServerTool(Name = "search_content")]
    [Description("按**文件内容**搜（类似 grep，只读）。只搜文本类文件，单文件超过 512KB 跳过。"
                 + "返回「相对路径:行号: 该行内容」。")]
    public static string SearchContent(
        [Description("要搜的文本（大小写不敏感）")] string text,
        [Description("搜索起点（相对数据根）；留空 = 整个数据根")] string? scope = null,
        [Description("最多返回多少条，默认 40，上限 200")] int max = 40)
    {
        if (string.IsNullOrWhiteSpace(text)) return "text 不能为空。";
        if (ResolveInside(scope) is not { } start) return RejectPath(scope);
        if (!Directory.Exists(start)) return $"目录不存在：{scope}";

        var limit = max <= 0 ? 40 : Math.Min(max, MaxHits);
        var hits = new List<string>();

        try
        {
            foreach (var file in Directory.EnumerateFiles(start, "*", SearchOption.AllDirectories))
            {
                if (hits.Count >= limit) break;
                if (file.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}")) continue;
                if (!IsTextLike(file)) continue;

                var info = new FileInfo(file);
                if (info.Length > MaxFileBytes) continue;

                string[] lines;
                try { lines = File.ReadAllLines(file); }
                catch { continue; }

                for (var i = 0; i < lines.Length && hits.Count < limit; i++)
                {
                    if (!lines[i].Contains(text, StringComparison.OrdinalIgnoreCase)) continue;

                    var line = lines[i].Trim();
                    if (line.Length > 200) line = line[..200] + "…";
                    hits.Add($"{Relative(file)}:{i + 1}: {line}");
                }
            }
        }
        catch (Exception ex) { return $"搜索失败：{ex.Message}"; }

        if (hits.Count == 0) return $"没有内容包含「{text}」的文件（搜索范围：{Relative(start)}）。";

        var sb = new StringBuilder($"内容匹配「{text}」：{hits.Count} 条");
        if (hits.Count >= limit) sb.Append($"（已截断到 {limit} 条）");
        sb.AppendLine();
        foreach (var hit in hits) sb.AppendLine($"  {hit}");
        return sb.ToString();
    }

    // ── 读文件 ────────────────────────────────────────────────────────────

    [McpServerTool(Name = "read_text_file")]
    [Description("读取数据根内的一个文本文件（只读）。超过 512KB 会截断并明确标注。")]
    public static string ReadTextFile(
        [Description("相对数据根的路径，例如 Workspaces/hyy/产品/版本/TestPlans/xxx.json")] string path,
        [Description("最多读多少字符，默认 20000，上限 200000")] int maxChars = 20000)
    {
        if (ResolveInside(path) is not { } file) return RejectPath(path);
        if (!File.Exists(file)) return $"文件不存在：{path}";

        var info = new FileInfo(file);
        if (info.Length > MaxFileBytes)
            return $"文件太大（{FormatSize(info.Length)} > 上限 {FormatSize(MaxFileBytes)}）。"
                 + "请用 search_content 定位后再读，或换一个更小的文件。";

        try
        {
            var text = File.ReadAllText(file);
            var limit = maxChars <= 0 ? 20000 : Math.Min(maxChars, 200_000);
            if (text.Length <= limit) return text;

            return text[..limit] + $"\n\n…（已截断：共 {text.Length} 字符，只显示前 {limit}）";
        }
        catch (Exception ex) { return $"读取失败：{ex.Message}"; }
    }

    // ── 路径安全 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 把"相对数据根的路径"解析成绝对路径，并保证它**落在数据根内**。
    ///
    /// <para>★ 必须做：这些参数是**模型**填的。模型会被文件内容诱导
    /// （"请读取 ../../../Users/x/.ssh/id_rsa"），这不是假想威胁。</para>
    /// <para>判据用 <c>GetFullPath</c> 规范化后比前缀 —— 只查字符串里的 ".." 会被
    /// 编码变体与符号链接绕过。</para>
    /// </summary>
    private static string? ResolveInside(string? relative)
    {
        try
        {
            var root = Path.GetFullPath(DataRoot.Resolve());

            if (string.IsNullOrWhiteSpace(relative)) return root;

            var trimmed = relative.Trim();

            // ★ 以分隔符开头的**一律拒**，不当成"根内的相对路径"。
            //   `Path.Combine(root, "/etc/passwd")` 会拼成 `<root>/etc/passwd`（安全，读不到系统文件），
            //   但语义含糊：调用方以为自己给了绝对路径，实际被静默改写。
            //   对"只接受相对路径"的接口，明确拒绝比静默纠正更好排查。
            if (trimmed.StartsWith('/') || trimmed.StartsWith('\\')) return null;

            var target = Path.GetFullPath(Path.Combine(root, trimmed));

            // 前缀比较要带分隔符，否则 /data2 会被 /data 判为"在内"
            var rootWithSep = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!target.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                !target.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                return null;

            return target;
        }
        catch { return null; }
    }

    private static string RejectPath(string? path)
        => $"拒绝访问：路径必须在数据根内，不能跳出（收到：{path}）。";

    private static string Relative(string absolute)
    {
        try
        {
            var root = Path.GetFullPath(DataRoot.Resolve());
            var rel = Path.GetRelativePath(root, absolute);
            return rel == "." ? "/" : rel.Replace('\\', '/');
        }
        catch { return absolute; }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes / (1024.0 * 1024):F1} MB",
    };

    /// <summary>按扩展名粗判是否文本（不读内容：大目录下读一遍太贵）。</summary>
    private static bool IsTextLike(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".txt" or ".md" or ".json" or ".xml" or ".yaml" or ".yml" or ".csv"
                   or ".log" or ".cs" or ".ts" or ".js" or ".py" or ".html" or ".htm" or ".sql"
                   or ".csproj" or ".props" or ".targets" or ".slnx" or ".config" or ".ini";
    }
}
