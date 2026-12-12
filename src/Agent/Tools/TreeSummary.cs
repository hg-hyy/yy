// ─────────────────────────────────────────────────────────────────────────────
// TreeSummary —— 目录盘点只回统计（2026-11-15）
//
// 存在理由：实测「盘点工作区资产」那一轮，模型用 RunPythonSandbox 扫了 9 次目录，
// 每次输出被剪枝（8000 字符上限）后只能换目录重扫，一轮对话 24 次请求、31.8 万输入 token。
// 根因不是模型笨，是**没有"只回统计"的取数手段** —— 它只能把 316 个文件名搬进上下文再自己数。
//
// 这个类只做一件事：给一个目录，回"多少文件 / 多大 / 分布如何"。
// ★ 输出必须**与数据量脱钩**（永远 1~2KB）：否则换了个名字的剪枝，问题原样存在。
//
// ★ 口径写死在文案里（"直属，不含子目录"）：含糊的口径会让模型把父子目录相加，
//   得出翻倍的数字还理直气壮。
// ─────────────────────────────────────────────────────────────────────────────

using System.Text;

namespace Agent.Tools;

internal static class TreeSummary
{
    /// <summary>扫描上限。超过就停并明说"数字是截断的"——宁可承认不完整，也不要假装全量。</summary>
    public const int MaxScanned = 200_000;

    /// <summary>默认跳过的目录名：它们是构建产物/版本库元数据，计进去只会让数字失真。</summary>
    public static readonly string[] SkipNames =
    [
        ".git", ".vs", ".idea", "bin", "obj", "node_modules", "__pycache__", ".pytest_cache",
    ];

    public static string Summarize(string root, int depth = 3, int top = 20, string? workspaceRoot = null)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            // ★ 实测：模型会自己猜绝对路径（少猜一级 Workspaces/Test），白跑一轮。
            //   报错必须把"正确起点"和"该怎么传"一起给它，否则它还会猜第二次。
            return $"错误：目录不存在 {root}"
                   + (string.IsNullOrWhiteSpace(workspaceRoot)
                       ? ""
                       : $"\n工作区根是 {workspaceRoot}；path 留空表示工作区根，或传**相对路径**（如 \"应用开发平台/V3.0\"）。");

        depth = Math.Clamp(depth, 1, 6);
        top = Math.Clamp(top, 1, 50);

        long totalFiles = 0, totalBytes = 0, dirCount = 0, emptyDirs = 0, scanned = 0;
        var truncated = false;
        var byDir = new List<(string Path, long Files, long Bytes)>();
        var byExt = new Dictionary<string, (long Files, long Bytes)>(StringComparer.OrdinalIgnoreCase);

        void Walk(string dir, int level)
        {
            if (truncated) return;

            string[] files;
            string[] subs;
            try
            {
                files = Directory.GetFiles(dir);
                subs = Directory.GetDirectories(dir);
            }
            catch { return; }   // 权限/占用：跳过这个目录，不让整次统计失败

            long dirFiles = 0, dirBytes = 0;
            foreach (var f in files)
            {
                if (scanned >= MaxScanned) { truncated = true; break; }
                scanned++;

                try
                {
                    var len = new FileInfo(f).Length;
                    dirFiles++;
                    dirBytes += len;

                    var ext = Path.GetExtension(f);
                    if (string.IsNullOrEmpty(ext)) ext = "(无扩展名)";
                    var prev = byExt.TryGetValue(ext, out var v) ? v : (0L, 0L);
                    byExt[ext] = (prev.Item1 + 1, prev.Item2 + len);
                }
                catch { /* 单个文件读不到就跳过 */ }
            }

            totalFiles += dirFiles;
            totalBytes += dirBytes;
            dirCount++;

            var rel = Path.GetRelativePath(root, dir).Replace('\\', '/');
            byDir.Add((rel == "." ? "(根)" : rel, dirFiles, dirBytes));

            if (level >= depth) return;

            var realSubs = 0;
            foreach (var sub in subs)
            {
                var name = Path.GetFileName(sub);
                if (SkipNames.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;

                // 链接/联接点可能指回上层 ⇒ 会死循环，也可能把同一批文件数两遍
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }

                realSubs++;
                Walk(sub, level + 1);
            }

            if (realSubs == 0 && dirFiles == 0 && level > 0) emptyDirs++;
        }

        Walk(root, 0);

        var sb = new StringBuilder();
        sb.AppendLine($"[汇总] {Path.GetFileName(root.TrimEnd('\\', '/'))}  深度≤{depth}");
        sb.AppendLine($"合计 {totalFiles} 个文件，{Size(totalBytes)}；目录 {dirCount} 个"
                      + (emptyDirs > 0 ? $"（其中空目录 {emptyDirs} 个）" : "")
                      + (truncated ? $"  ← **已达扫描上限 {MaxScanned}，以下数字不完整**" : ""));

        // 目录明细：按体积降序，只列前 top 个（其余给一句"还有 N 个"）
        var listed = byDir.Where(d => d.Files > 0 || d.Path == "(根)")
            .OrderByDescending(d => d.Bytes)
            .ThenBy(d => d.Path, StringComparer.Ordinal)
            .ToList();

        if (listed.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"按目录（直属文件，不含子目录；共 {listed.Count} 个，列前 {Math.Min(top, listed.Count)}）：");
            foreach (var d in listed.Take(top))
                sb.AppendLine($"  {Pad(d.Path, 34)}{d.Files,7} 个 {Size(d.Bytes),9}");

            if (listed.Count > top)
                sb.AppendLine($"  …还有 {listed.Count - top} 个目录未列出（需要就传更深的 path 单独看）");
        }

        if (byExt.Count > 0)
        {
            var exts = byExt.OrderByDescending(kv => kv.Value.Item2).Take(8).ToList();
            sb.AppendLine();
            sb.Append("按类型：");
            sb.AppendLine(string.Join("、", exts.Select(kv => $"{kv.Key} {kv.Value.Item1} 个（{Size(kv.Value.Item2)}）"))
                          + (byExt.Count > exts.Count ? $" 等 {byExt.Count} 种" : ""));
        }

        sb.AppendLine();
        sb.Append($"已跳过：{string.Join("、", SkipNames)}（构建产物/版本库元数据，未计入）");
        sb.AppendLine();
        sb.Append("口径：文件数与体积为**直属**统计；父子目录不重复相加。");

        return sb.ToString();
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / 1024d / 1024 / 1024:F2} GB",
        >= 1024L * 1024 => $"{bytes / 1024d / 1024:F1} MB",
        >= 1024 => $"{bytes / 1024d:F0} KB",
        _ => $"{bytes} B",
    };

    private static string Pad(string s, int width)
        => s.Length >= width ? s + "  " : s.PadRight(width);
}
