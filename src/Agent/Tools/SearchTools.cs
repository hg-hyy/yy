using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Agent.Services;
using Microsoft.Extensions.AI;

namespace Agent.Tools;

/// <summary>
/// 用 ripgrep 找文件 / 找内容.<b>只读工具,不需要审批</b>——这也是它能放心跑在后台的前提:
/// <para><b>同步执行(2026-11-17 定版)</b>:常驻内置,不需要勾选,也不需要后台.
/// rg 在大仓上通常 1 秒内返回,走后台反而多一次往返 + 一条通知;真遇到慢盘,45 秒超时会杀掉
/// 并提示缩小范围.后台任务那套设施仍在(<see cref="BackgroundJobService"/>),但不再由搜索触发.</para>
///
/// <para><b>为什么单开一个工具,而不是让模型自己写 <c>rg ...</c> 走 RunShellCommand</b>:
/// ① RunShellCommand 要求人工审批,而搜索是最高频的只读动作,每次弹窗会把交互磨死;
/// ② RunShellCommand 是同步阻塞的,跨盘/大仓搜索几十秒会把整轮卡在那里,超时还被整条杀掉;
/// ③ 结构化输出(路径:行号:正文)比给模型一段原始 stdout 更省 token,也更容易被准确引用.</para>
///
/// <para><b>没有 rg 怎么办</b>:cpp 侧回退到进程内扫描(限定文件数与命中数).回退路径**慢得多**,
/// 所以返回值里会明说用的哪条路径——免得模型以为"没搜到 = 不存在",而其实只是被扫盲区跳过了.</para>
/// </summary>
public sealed class SearchTools
{
    public const string ToolName = "SearchFiles";

    /// <summary>同步搜索的超时.超过就杀掉——比让用户盯着"思考中"强.</summary>
    private const int SyncTimeoutSeconds = 45;

    /// <summary>回退实现最多扫多少个文件(防"扫了整个 C 盘"这种事故).</summary>
    private const int FallbackMaxFiles = 20_000;

    /// <summary>
    /// 仅测试用:强制走进程内回退路径.没有这个钩子,"本机没装 rg"那条分支永远测不到——
    /// 而它恰恰是最容易腐烂的一条(依赖 File.ReadAllLines,glob 匹配,目录跳过).
    /// </summary>
    internal static bool ForceFallbackForTests { get; set; }

    private static readonly string[] SkipDirs =
        ["bin", "obj", ".git", ".vs", "node_modules", "packages", "TestResults", ".workbuddy"];

    private readonly BackgroundJobService _jobs;
    private readonly Func<string?> _sessionId;
    private readonly Action<string, string>? _log;

    public SearchTools(BackgroundJobService jobs, Func<string?> sessionId, Action<string, string>? log = null)
    {
        _jobs = jobs;
        _sessionId = sessionId;
        _log = log;
    }

    public IEnumerable<AIFunction> AsFunctions()
    {
        yield return AIFunctionFactory.Create(SearchFiles);
        yield return AIFunctionFactory.Create(CheckBackgroundJob);
    }

    [Description("查后台任务：不传 jobId 列最近的任务；传了看那一条的进度与结果。"
        + "任务没结束只会告诉你还在跑——不要替它编结果。")]
    public string CheckBackgroundJob(
        [Description("后台任务号（如 bg-1a2b3c4d）；留空 = 列最近任务")] string? jobId = null)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            var recent = _jobs.Recent(_sessionId(), 10);
            if (recent.Count == 0) return "还没有后台任务记录。";

            var sb = new StringBuilder("最近的后台任务（新的在前）：\n");
            foreach (var j in recent) sb.AppendLine(j.ToMarkdown(200).Replace("\n", " "));
            return sb.ToString().TrimEnd();
        }

        var job = _jobs.Find(jobId);
        return job is null
            ? $"找不到后台任务 [{jobId}]。不传 jobId 调一次可以看最近的任务号。"
            : job.ToMarkdown();
    }

    [Description(
        "用 ripgrep 在本地查找文件或文件内容（只读，无需审批）。" +
        "两种模式：searchContent=true 搜正文（返回 路径:行号:内容）；false 只按文件名匹配。" +
        "需要正则时直接写正则（如 'TODO|FIXME'）。")]
    public async Task<string> SearchFiles(
        [Description("要找的文本或正则；searchContent=false 时按文件名通配匹配（如 report）")] string pattern,
        [Description("搜索根目录（绝对路径或相对工作区）。留空 = TestStudio 工作区")] string path = "",
        [Description("文件过滤，如 *.cs;*.md（分号分隔，多个 glob 取并集）。留空 = 全部")] string glob = "",
        [Description("true=搜正文；false=只匹配文件名")] bool searchContent = true,
        [Description("最多返回多少条命中，默认 40，上限 300")] int maxHits = 40,
        [Description("区分大小写（默认 false）")] bool caseSensitive = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return "错误：pattern 不能为空。";

        var root = ResolveRoot(path);
        if (!Directory.Exists(root))
            return $"错误：目录不存在 - {root}";

        maxHits = Math.Clamp(maxHits, 1, 300);
        var globs = SplitGlobs(glob);

        // ★★★ 2026-11-17:同步路径必须接工具调用的取消令牌.
        //   旧实现写死 CancellationToken.None ⇒ 用户点"停止"后这次搜索还要跑满 45 秒
        //   (rg 子进程与进程内回退都感知不到取消),界面上表现为"停止没反应".
        var result = await RunSearchAsync(root, pattern, globs, searchContent, caseSensitive,
                                          maxHits, SyncTimeoutSeconds, cancellationToken);
        return result.Summary;
    }

    // ── 执行 ──────────────────────────────────────────────────────────────────

    private async Task<BackgroundJobResult> RunSearchAsync(
        string root, string pattern, string[] globs, bool searchContent, bool caseSensitive,
        int maxHits, int timeoutSeconds, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var rg = ForceFallbackForTests ? null : ResolveRg();

        var (summary, full) = rg is null
            ? await FallbackSearchAsync(root, pattern, globs, searchContent, caseSensitive, maxHits, ct)
            : await RgSearchAsync(rg, root, pattern, globs, searchContent, caseSensitive, maxHits,
                                  timeoutSeconds, ct);

        sw.Stop();
        return new BackgroundJobResult(summary.Replace("{elapsed}", $"{sw.Elapsed.TotalSeconds:F1}s"), full);
    }

    private async Task<(string Summary, string? Full)> RgSearchAsync(
        string rg, string root, string pattern, string[] globs, bool searchContent,
        bool caseSensitive, int maxHits, int timeoutSeconds, CancellationToken ct)
    {
        var args = new List<string>();
        if (searchContent)
        {
            args.AddRange(["--json", "--line-number", "--max-columns", "400", "--max-columns-preview"]);
        }
        else
        {
            args.AddRange(["--files"]);
            // ★★★ 2026-11-17:文件名模式**不能把用户 glob 交给 rg**.
            //   rg 的多个 `--glob` 之间是**并集**:`--glob *.cs --glob *report*` 会把仓库里
            //   所有 .cs 都放进结果,等于 `*.cs` 这个过滤条件完全失效(用户看到的是"我只要
            //   名字含 report 的 cs,它给我几千个文件").这里让 rg 只负责"名字含 pattern",
            //   用户 glob 在解析后按**交集**过滤.
            args.Add("--glob");
            args.Add($"*{pattern}*");
        }

        if (!caseSensitive) args.Add("--ignore-case");
        foreach (var g in globs) { args.Add("--glob"); args.Add(g); }
        if (searchContent && !string.IsNullOrWhiteSpace(pattern)) { args.Add("--regexp"); args.Add(pattern); }
        args.Add(".");   // 相对 root 执行 → 输出路径短,省 token

        var (stdout, stderr, timedOut, limitReached) = await RunProcessAsync(
            rg, args, root, timeoutSeconds, countLimited: maxHits, ct);

        if (timedOut)
            return ($"搜索超时（>{timeoutSeconds}s，已终止）。范围太大就缩小 path 或加 glob；"
                    + "仍然很慢就用 RunShellCommand 直接调 rg 并自己控制范围。", null);

        var all = new List<string>();
        var total = 0;

        if (searchContent)
        {
            foreach (var line in stdout)
            {
                if (!TryParseRgMatch(line, out var hit)) continue;
                total++;
                all.Add(hit);
            }
        }
        else
        {
            foreach (var line in stdout)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var rel = line.Replace('\\', '/');
                if (rel.StartsWith("./", StringComparison.Ordinal)) rel = rel[2..];
                // 用户 glob 作交集过滤(见上面 --files 分支的注释)
                if (!MatchesGlobsRel(rel, globs)) continue;
                total++;
                all.Add(line.Trim());
            }
        }

        var shown = all.Count > maxHits ? all.Take(maxHits).ToList() : all;

        if (total == 0)
        {
            var why = string.IsNullOrWhiteSpace(stderr)
                ? "没有命中。"
                : $"没有命中（rg: {stderr.Trim()}）。";
            return ($"{why}搜索根：{root}；工具：rg。", null);
        }

        // limitReached ⇒ 进程是被我们主动杀掉的,`total` 只是"至少这么多",不能当成真值报
        var totalText = limitReached ? $"{total}+" : total.ToString();

        var sb = new StringBuilder();
        sb.AppendLine($"{totalText} 处{(searchContent ? "命中" : "匹配文件")}，显示前 {shown.Count} 条 · 用时 {{elapsed}} · 根 {root}");
        foreach (var hit in shown) sb.AppendLine(hit);

        var summary = sb.ToString().TrimEnd();

        // 完整列表另存:摘要只给前 N 条(省 token),但"搜到多少,文件在哪"不能丢
        var truncated = all.Count > shown.Count || limitReached;
        if (truncated) summary += "\n（命中数超过上限，已在够数时终止扫描；完整列表见结果文件）";

        var full = truncated
            ? $"{totalText} 处{(searchContent ? "命中" : "匹配文件")} · 根 {root}\n" + string.Join("\n", all)
            : null;

        return (summary, full);
    }

    /// <summary>rg --json 的一行 → "相对路径:行号: 正文".</summary>
    internal static bool TryParseRgMatch(string line, out string hit)
    {
        hit = "";
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{') return false;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var rootEl = doc.RootElement;
            if (!rootEl.TryGetProperty("type", out var typeEl) || typeEl.GetString() != "match") return false;

            var data = rootEl.GetProperty("data");
            var path = data.GetProperty("path").GetProperty("text").GetString() ?? "";
            // rg 以 "." 为根时会给 `.\src\a.cs`:去掉前缀,模型拿这个路径去 ReadFile 才不用猜
            if (path.StartsWith(@".\", StringComparison.Ordinal) || path.StartsWith("./", StringComparison.Ordinal))
                path = path[2..];

            var lineNo = data.TryGetProperty("line_number", out var ln) ? ln.GetInt64() : 0;
            var text = data.GetProperty("lines").GetProperty("text").GetString()?.TrimEnd('\r', '\n') ?? "";

            // 长行会在 --max-columns-preview 下退化成"[Omitted long line...]",照原样给模型即可
            hit = $"{path}:{lineNo}: {text.Trim()}";
            return true;
        }
        catch { return false; }
    }

    private async Task<(string Summary, string? Full)> FallbackSearchAsync(
        string root, string pattern, string[] globs, bool searchContent, bool caseSensitive,
        int maxHits, CancellationToken ct)
    {
        var cmp = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var hits = new List<string>();
        var total = 0;
        var scanned = 0;
        var limitReached = false;

        try
        {
            foreach (var file in EnumerateFilesSafe(root))
            {
                ct.ThrowIfCancellationRequested();
                if (++scanned > FallbackMaxFiles) break;
                if (!MatchesGlobs(file, root, globs)) continue;

                var rel = Path.GetRelativePath(root, file);

                if (!searchContent)
                {
                    if (Path.GetFileName(file).Contains(pattern, cmp))
                    {
                        total++;
                        if (hits.Count < maxHits) hits.Add(rel);
                        else { limitReached = true; break; }   // ★ 够数就整体停,别再扫剩下的两万个文件
                    }
                    continue;
                }

                string[] lines;
                try { lines = await File.ReadAllLinesAsync(file, ct); } catch { continue; }

                for (var i = 0; i < lines.Length; i++)
                {
                    if (!lines[i].Contains(pattern, cmp)) continue;
                    total++;
                    if (hits.Count >= maxHits) { limitReached = true; break; }
                    hits.Add($"{rel}:{i + 1}: {lines[i].Trim()}");
                }

                if (limitReached) break;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log?.Invoke("SearchFiles", $"回退搜索出错（返回已找到的）：{ex.Message}"); }

        var note = scanned > FallbackMaxFiles
            ? $"（本机没有 ripgrep，已回退到进程内扫描；只扫了前 {FallbackMaxFiles} 个文件，结果可能不全）"
            : "（本机没有 ripgrep，已回退到进程内扫描）";

        if (total == 0) return ($"没有命中。{note}根：{root}", null);

        var sb = new StringBuilder();
        sb.AppendLine($"{total}{(limitReached ? "+" : "")} 处{(searchContent ? "命中" : "匹配文件")}，显示前 {hits.Count} 条 · 用时 {{elapsed}}");
        sb.AppendLine(note);
        if (limitReached) sb.AppendLine("（已达命中上限，扫描提前停止；这不是全量结果，要更全就加 glob 缩范围或调大 maxHits）");
        foreach (var h in hits) sb.AppendLine(h);

        // ★ 回退路径**没有**完整列表(hits 就是上限那么多条),所以不能像 rg 路径那样
        //   给出一个"完整结果文件"的承诺——那会让模型去读一个与摘要一模一样的文件.
        return (sb.ToString().TrimEnd(), null);
    }

    private static IEnumerable<string> EnumerateFilesSafe(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();

            string[] subDirs;
            try { subDirs = Directory.GetDirectories(dir); } catch { continue; }
            foreach (var sub in subDirs)
                if (!SkipDirs.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase))
                    stack.Push(sub);

            string[] files;
            try { files = Directory.GetFiles(dir); } catch { continue; }
            foreach (var f in files) yield return f;
        }
    }

    private static bool MatchesGlobs(string file, string root, string[] globs)
        => MatchesGlobsCore(Path.GetFileName(file), Path.GetRelativePath(root, file).Replace('\\', '/'), globs);

    /// <summary>已经拿到相对路径(rg 的输出)时的同一套过滤.两处必须共用判据,否则"回退路径能过滤,rg 路径不过滤".</summary>
    private static bool MatchesGlobsRel(string rel, string[] globs)
        => MatchesGlobsCore(Path.GetFileName(rel), rel, globs);

    private static bool MatchesGlobsCore(string name, string rel, string[] globs)
    {
        if (globs.Length == 0) return true;

        foreach (var g in globs)
        {
            var pattern = g.Replace('\\', '/');
            if (pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                if (name.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)) return true;
            }
            else if (pattern.Contains('*') || pattern.Contains('?'))
            {
                if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, rel, ignoreCase: true)
                    || System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true))
                    return true;
            }
            else if (name.Contains(pattern, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    // ── 进程 ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// 跑子进程,边读边数:命中够了就主动杀——否则 rg 会把整个仓库扫完才返回,
    /// 而模型只取前 40 条(这条和"工具结果剪枝"是同一个道理:省的是 IO 与内存,不是 token).
    /// </summary>
    private static async Task<(List<string> Lines, string Error, bool TimedOut, bool LimitReached)> RunProcessAsync(
        string exe, IEnumerable<string> args, string workDir, int timeoutSeconds, int countLimited, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        try { proc.Start(); }
        catch (Exception ex) { return ([], ex.Message, false, false); }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, timeoutSeconds)));

        var lines = new List<string>(countLimited + 16);
        var errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        var limitReached = false;

        try
        {
            string? line;
            // --json 每处命中要占 3 行(begin/match/end),所以按 4 倍留余量;
            // 命中够了就主动杀进程 —— 否则 rg 会把整个仓库扫完才返回,而模型只取前 N 条.
            var softLimit = countLimited * 4 + 128;
            while ((line = await proc.StandardOutput.ReadLineAsync(timeout.Token)) is not null)
            {
                lines.Add(line);
                if (lines.Count >= softLimit)
                {
                    limitReached = true;
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            // ★ 2026-11-17:stderr 的读取任务必须观察掉再返回.
            //   直接 return 会让它挂在已 Dispose 的流上(异常无人观察),
            //   而 Kill 之后它本应立即结束——等 2 秒拿掉比留着更干净.
            try { await errTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            var wasTimeout = !ct.IsCancellationRequested;
            return (lines, wasTimeout ? "timeout" : "cancelled", wasTimeout, limitReached);
        }

        try { await proc.WaitForExitAsync(CancellationToken.None); } catch { }

        var err = "";
        try { err = (await errTask).Trim(); } catch { }
        return (lines, err, false, limitReached);
    }

    // ── 环境 ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// rg 解析链:显式配置 → PATH → 常见安装位置 → 应用目录.
    /// <para>为什么不能只靠 PATH:产品由 explorer 启动时继承的是桌面会话的环境变量,
    /// 用户在终端里加的 PATH 它看不到——"我这儿 rg 明明能用"这类报障多半源于此.</para>
    /// </summary>
    internal static string? ResolveRg()
    {
        var env = Environment.GetEnvironmentVariable("TESTSTUDIO_RG");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

        var exeNames = OperatingSystem.IsWindows() ? new[] { "rg.exe", "rg" } : ["rg"];

        // PATH(用 exists 在 PATH 目录里逐个试,比直接 Process.Start 再 catch 便宜)
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            foreach (var name in exeNames)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            Path.Combine(home, ".hyy", "ripgrep", OperatingSystem.IsWindows() ? "rg.exe" : "rg"),
            Path.Combine(home, ".cargo", "bin", OperatingSystem.IsWindows() ? "rg.exe" : "rg"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ripgrep",
                         OperatingSystem.IsWindows() ? "rg.exe" : "rg"),
            Path.Combine(AppContext.BaseDirectory, "tools", OperatingSystem.IsWindows() ? "rg.exe" : "rg"),
            Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "rg.exe" : "rg"),
        };

        foreach (var c in candidates)
            try { if (File.Exists(c)) return c; } catch { }

        return null;
    }

    private static string ResolveRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return BuiltinTools.WorkspaceRoot;

        // ★★★ 2026-11-17:解析失败**不要**回落到工作区.旧实现在 catch 里返回 WorkspaceRoot,
        //   于是 `SearchFiles(pattern, path: "Z:\\不存在")` 会静默改搜工作区并回一句"没有命中"——
        //   模型据此得出"那里没有这个文件",而实际上它压根没被搜过.
        //   返回原值让调用方的 Directory.Exists 判掉,错误才是可见的.
        try
        {
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(BuiltinTools.WorkspaceRoot, path));
        }
        catch { return path; }
    }

    private static string[] SplitGlobs(string? glob)
        => string.IsNullOrWhiteSpace(glob)
            ? []
            : glob.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Shorten(string path)
        => path.Length <= 60 ? path : "…" + path[^57..];
}
