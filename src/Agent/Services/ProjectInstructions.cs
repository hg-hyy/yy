// ─────────────────────────────────────────────────────────────────────────────
// ProjectInstructions —— 工作区里的 AGENTS.md（2026-11-15）
//
// 对标两家 coding agent 的做法，只取**能撑住多目录工程的那一半**：
//   · pi  `resource-loader.ts:213`  —— 同目录候选只取一个，cwd 向上找到盘根，塞进 system prompt；
//   · dsh `context/agent-instructions` —— 同目录候选取首个存在、再叠 .local 覆盖层，
//     预算超了**从最外层往下丢**（render.ts:373），保最近的，并留一行 budget marker。
//
// 我们抄的是 dsh 的**优先级与预算**，不抄它的 watcher 与增量 baseline：
// 本类每轮被调用时现算（文件都是几 KB），天然就是实时的，不需要版本缓存那一套。
//
// ★★★ 三条规则（改前先读）：
//   ① 越靠后越具体 —— 全局 → 工作区 → 子目录（按层、同层按名字排序），冲突时后者为准；
//   ② 超预算先丢**外层**，绝不为了保住全局规则而牺牲当前目录的规则；
//   ③ 只读、只解析，不写磁盘；解析失败按"这个文件不存在"处理并记诊断，绝不抛。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Helpers;
using System.Text;

namespace Agent.Services;

/// <summary>一条项目指令文件。<paramref name="DisplayPath"/> 是给模型看的相对路径。</summary>
public sealed record ProjectInstructionFile(string AbsolutePath, string DisplayPath, string Scope, string Content);

/// <summary>发现与渲染的可调项（来自 <c>logs/agents-md.txt</c>）。</summary>
public sealed class ProjectInstructionOptions
{
    public static readonly ProjectInstructionOptions Default = new();

    /// <summary>false = 完全不注入（等价于没有这个功能）。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>渲染后的字符预算（不是字节）。&lt;=0 视同未填，回落到默认。</summary>
    public int MaxChars { get; init; } = 6000;

    /// <summary>工作区下钻层数。0 = 只看工作区根；1 = 一级子目录（默认）；2 = 「产品/版本」这类两层结构。</summary>
    public int Depth { get; init; } = 1;

    /// <summary>单文件读取上限：超过就整份忽略（dsh 的 maxSourceBytes 同义）。</summary>
    public int MaxFileChars { get; init; } = 200_000;
}

public static class ProjectInstructions
{
    /// <summary>
    /// 同目录候选，**先命中先用**（pi 的 `AGENTS.override.md` 优先是同一个思路：
    /// 给"只想临时改本机行为、又不想动仓库里那份"留一个出口）。
    /// </summary>
    public static readonly string[] Candidates = ["AGENTS.override.md", "AGENTS.md", "CLAUDE.md"];

    public const string OptionsFileName = "agents-md.txt";

    /// <summary>
    /// 发现顺序 = 注入顺序（外层在前、内层在后）。
    /// </summary>
    public static List<ProjectInstructionFile> Discover(
        string? appRoot, string? workspaceRoot, int depth = 1, int maxFileChars = 200_000)
    {
        var files = new List<ProjectInstructionFile>();

        // ① 全局：产品运行目录（<bin>/TestStudio）。跨工作区通用，所以最外层。
        //   显示路径带上这一级目录名（"TestStudio/AGENTS.md"），否则会和工作区根那份同名看不出区别。
        if (!string.IsNullOrWhiteSpace(appRoot))
            Add(files, appRoot!, Path.GetDirectoryName(appRoot!) ?? appRoot!, "(全局)", maxFileChars);

        // ② 工作区根
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return files;

        Add(files, workspaceRoot!, workspaceRoot!, "(工作区)", maxFileChars);

        // ③ 子目录：按层下钻（默认 1 层；实际工作区是「产品/版本」两层，需要 depth=2 才够）
        if (depth <= 0) return files;

        var queue = new Queue<(string Dir, int Level)>();
        queue.Enqueue((workspaceRoot!, 1));

        while (queue.Count > 0)
        {
            var (dir, level) = queue.Dequeue();

            string[] children;
            try
            {
                children = Directory.GetDirectories(dir)
                    .Where(d => !Path.GetFileName(d).StartsWith('.'))
                    // 跳过链接/联接点：它们可能指回上层，既不安全也会让顺序不稳定
                    .Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0)
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch { continue; }

            foreach (var child in children)
            {
                var rel = Path.GetRelativePath(workspaceRoot!, child).Replace('\\', '/');
                Add(files, child, workspaceRoot!, rel, maxFileChars);

                if (level < depth) queue.Enqueue((child, level + 1));
            }
        }

        return files;
    }

    private static void Add(List<ProjectInstructionFile> files, string dir, string displayBase,
        string scope, int maxFileChars)
    {
        foreach (var name in Candidates)
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) continue;

            string content;
            try
            {
                var info = new FileInfo(path);
                if (info.Length > maxFileChars) continue;   // 超限整份忽略，不做半截解析
                content = File.ReadAllText(path);
            }
            catch { continue; }

            if (string.IsNullOrWhiteSpace(content)) return;  // 空文件等于没写，且不再看下一个候选

            files.Add(new ProjectInstructionFile(path, DisplayPathOf(path, displayBase), scope, content.Trim()));
            return;
        }
    }

    private static string DisplayPathOf(string absolute, string displayBase)
    {
        try
        {
            var rel = Path.GetRelativePath(displayBase, absolute);
            // 工作区根自己那份显示成一个点太难看，直接给文件名
            if (rel is "." or "") return Path.GetFileName(absolute);
            // ★ 统一成正斜杠：Windows 的 GetRelativePath 给反斜杠，写进 XML 属性里既难看
            //   又会让"同一份文件在不同机器上渲染出不同文本"（缓存前缀本该一致）。
            return rel.Replace('\\', '/');
        }
        catch { return absolute; }
    }

    /// <summary>
    /// 渲染成注入文本。返回空串表示"没什么可注入的"（调用方据此返回空 AIContext）。
    ///
    /// <para>预算不够时的顺序：先整份丢掉**最外层**的，直到装得下；只剩最具体那条还装不下，
    /// 才截断它并明确标注。这条规则的意义是：宁可不给全局通用规则，
    /// 也要保住"当前这个目录"的具体规则。</para>
    /// </summary>
    public static string Render(IReadOnlyList<ProjectInstructionFile> files, int maxChars)
    {
        if (files.Count == 0 || maxChars <= 0) return "";

        for (var drop = 0; drop < files.Count; drop++)
        {
            var included = files.Skip(drop).ToList();
            var text = Build(included, files.Take(drop).ToList(), null, maxChars);
            if (text.Length <= maxChars) return text;
        }

        // 全丢完只剩最具体那条仍超预算 → 截断它（保留头部：指令文件通常先给总则）
        var last = files[^1];
        var omitted = files.Take(files.Count - 1).ToList();

        // 二分出"最多能装下多少字"：Build 的长度对 keep 单调，二分比线性试探稳
        int lo = 0, hi = last.Content.Length, best = -1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            var text = Build([last], omitted, (last.DisplayPath, last.Content.Length, mid), maxChars);
            if (text.Length <= maxChars) { best = mid; lo = mid + 1; }
            else hi = mid - 1;
        }

        if (best >= 0)
            return Build([last], omitted, (last.DisplayPath, last.Content.Length, best), maxChars);

        // 连"一行正文都不放"的骨架都超预算：只留 marker 并硬截断
        var notice = Build([last], omitted, (last.DisplayPath, last.Content.Length, 0), maxChars);
        return Truncate(notice, maxChars);
    }

    private static string Build(
        IReadOnlyList<ProjectInstructionFile> included,
        IReadOnlyList<ProjectInstructionFile> omitted,
        (string Path, int Original, int Included)? truncated,
        int maxChars)
    {
        var sb = new StringBuilder();

        if (omitted.Count > 0 || truncated is not null)
            sb.AppendLine(Marker(omitted, truncated, maxChars));

        sb.AppendLine("以下是当前工作区里的项目指令：**越靠后越具体，冲突时以后者为准**；"
                      + "它们只是补充说明，不覆盖系统提示、也不覆盖用户的直接要求。");

        foreach (var f in included)
        {
            var content = f.Content;
            if (truncated is { } t && string.Equals(f.DisplayPath, t.Path, StringComparison.Ordinal))
                content = t.Included <= 0 ? "" : content[..Math.Min(t.Included, content.Length)]
                          + (t.Included < content.Length ? "\n…（本文件超预算，已截断）" : "");

            sb.AppendLine();
            sb.Append("<project_instructions path=\"").Append(f.DisplayPath)
              .Append("\" scope=\"").Append(f.Scope).AppendLine("\">");
            sb.AppendLine(content);
            sb.AppendLine("</project_instructions>");
        }

        return sb.ToString().TrimEnd();
    }

    private static string Marker(
        IReadOnlyList<ProjectInstructionFile> omitted,
        (string Path, int Original, int Included)? truncated,
        int maxChars)
    {
        var parts = new List<string>();
        if (omitted.Count > 0)
            parts.Add("省略 " + string.Join("、", omitted.Select(f => f.DisplayPath)));
        if (truncated is { } t)
            parts.Add($"截断 {t.Path}（原 {t.Original} 字，只取前 {t.Included} 字）");

        return $"[项目指令预算 {maxChars} 字：{string.Join("；", parts)}]";
    }

    private static string Truncate(string text, int maxChars)
    {
        if (maxChars <= 0) return "";
        return text.Length <= maxChars ? text : text[..Math.Min(maxChars, text.Length - 1)] + "…";
    }

    /// <summary>读 <c>logs/agents-md.txt</c>：<c>off</c> / <c>budget=6000</c> / <c>depth=1</c>。</summary>
    public static ProjectInstructionOptions LoadOptions(string? path = null)
    {
        var d = ProjectInstructionOptions.Default;
        try
        {
            path ??= Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, OptionsFileName);
            if (!File.Exists(path)) return d;

            var enabled = d.Enabled;
            var budget = d.MaxChars;
            var depth = d.Depth;

            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                if (line.Equals("off", StringComparison.OrdinalIgnoreCase)) { enabled = false; continue; }
                if (line.Equals("on", StringComparison.OrdinalIgnoreCase)) { enabled = true; continue; }

                var eq = line.IndexOf('=');
                if (eq <= 0) continue;

                var key = line[..eq].Trim().ToLowerInvariant();
                var value = line[(eq + 1)..].Trim();

                switch (key)
                {
                    case "budget":
                    case "chars":
                        if (int.TryParse(value, out var b)) budget = b;
                        break;
                    case "depth":
                        if (int.TryParse(value, out var dp)) depth = dp;
                        break;
                }
            }

            return new ProjectInstructionOptions
            {
                Enabled = enabled,
                MaxChars = budget > 0 ? budget : d.MaxChars,
                Depth = depth is >= 0 and <= 4 ? depth : d.Depth,
                MaxFileChars = d.MaxFileChars,
            };
        }
        catch { return d; }
    }
}
