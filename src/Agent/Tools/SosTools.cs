using Agent.Services;
using Core.Interfaces;
using Core.Models;
using System.ComponentModel;
using System.Text;
using Tools.Services;

namespace Agent.Tools;

/// <summary>
/// 给 Agent 的 SOS 工具集。
///
/// 数据来源是 <see cref="SosCommandResult.Data"/>（协议层解析一次就交出来的结构化行），
/// 这里只负责把行排成模型好读的 Markdown。**不做任何文本反解析**——不再有
/// 「按 3 行一条切文件清单」「数 4 空格缩进算层级」这类启发式。
/// </summary>
public static class SosTools
{
    private static ISosCommandService _sosService;
    private static ISosDbService? _dbService;
    private static SosTextIndexService? _textIndex;

    public static void Init(ISosCommandService sosCommandService,
                            ISosDbService? dbService = null,
                            SosTextIndexService? textIndexService = null)
    {
        _sosService = sosCommandService;
        _dbService = dbService;
        _textIndex = textIndexService;
    }

    private static string NoIndexHint =>
        "正文索引不可用（本地库未就绪或 SQLite 没编 FTS5）。可以先用 `SosSearchFiles` 按文件名找。";

    // ---------- 格式化辅助 ----------

    /// <summary>写命令（签入/签出/加文件…）的统一出口：成功回结论 + 执行过程，失败回错误原因。</summary>
    /// <remarks>
    /// 整项目签入/签出会逐文件打日志，动辄上百行；全塞给模型会白烧上下文。
    /// 超过 <see cref="MaxOutputChars"/> 就掐头留尾，并明确告知省略了多少字。
    /// </remarks>
    private static string FormatResult(SosCommandResult result, string successMsg)
    {
        if (!result.Success)
            return $"命令执行失败：{result.CommandLine}\n错误详情：{result.Error}";

        string text = (result.Output ?? "").Trim();
        if (text.Length == 0) return successMsg;

        const int MaxOutputChars = 3000;
        if (text.Length > MaxOutputChars)
        {
            int omitted = text.Length - 2000 - 800;
            text = text.Substring(0, 2000)
                 + $"\n…（中间省略 {omitted} 字）…\n"
                 + text.Substring(text.Length - 800);
        }

        return $"{successMsg}\n\n{text}";
    }

    /// <summary>Markdown 表格单元格转义：竖线和换行都会破坏表格结构。</summary>
    private static string Cell(string? v)
        => string.IsNullOrEmpty(v) ? "" : v.Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|");

    private static string NodePath(SosTreeNode r)
        => !string.IsNullOrEmpty(r.Path)
            ? r.Path
            : (string.IsNullOrEmpty(r.Parent) ? r.Name : r.Parent.TrimEnd('/') + "/" + r.Name);

    // ---------- 多库（多产品）支持 ----------
    // ★★★ 2026-11-20：用户配了「1.产品研发 / E1.数采网关」两个产品库，同一个路径只在前者 401、
    //   在后者能取到文件。旧实现只有一个活动库（`SosConfig.Alias`），`MultiActiveDatabasesStr`
    //   里那些库**只有 UI 用**，Agent 工具链完全不看 ⇒ 表现成"它说文件不存在"，实际是找错了库。
    //   协议层其实支持按 ini 路径登录（`UsePath=true` + `Database`），这里给工具一条显式的换库路，
    //   并在"库/项目不存在"时按已配置的多库自动重试一次。

    /// <summary>按别名或 ini 路径克隆一份配置（不动物流实例的 Config，避免并发互相改库）。</summary>
    private static SosConfig? CloneForDatabase(string database)
    {
        var cfg = _sosService.Config;
        if (cfg == null) return null;

        var clone = Newtonsoft.Json.JsonConvert.DeserializeObject<SosConfig>(
            Newtonsoft.Json.JsonConvert.SerializeObject(cfg)) ?? new SosConfig();

        var looksLikePath = database.Contains('\\') || database.Contains('/')
                            || database.EndsWith(".ini", StringComparison.OrdinalIgnoreCase);
        if (looksLikePath)
        {
            clone.UsePath = true;
            clone.Database = database;
        }
        else
        {
            clone.UseAlias = true;
            clone.Alias = database;
        }
        return clone;
    }

    /// <summary>给人看的库名：路径取目录名，别名原样。</summary>
    private static string DatabaseLabel(SosConfig cfg)
    {
        if (!cfg.UsePath) return string.IsNullOrWhiteSpace(cfg.Alias) ? "(默认库)" : cfg.Alias;
        var dir = Path.GetDirectoryName(cfg.Database);
        var name = string.IsNullOrEmpty(dir) ? "" : Path.GetFileName(dir);
        return string.IsNullOrEmpty(name) ? cfg.Database : name;
    }

    /// <summary>候选库：指定了就用它；否则当前库 + 配置里"同时加载"的其它库（值可能是别名，也可能是 ini 路径）。</summary>
    internal static List<(string Label, ISosCommandService Service)> DatabaseCandidates(string? database)
    {
        var list = new List<(string, ISosCommandService)>();

        if (!string.IsNullOrWhiteSpace(database))
        {
            var cfg = CloneForDatabase(database!);
            if (cfg != null) list.Add((DatabaseLabel(cfg), new SosCommandService { Config = cfg }));
            return list;
        }

        var baseCfg = _sosService.Config;
        if (baseCfg != null) list.Add((DatabaseLabel(baseCfg), _sosService));

        foreach (var path in baseCfg?.GetMultiActiveDatabases() ?? new List<string>())
        {
            // 与"当前库"同一个就别重复试：MultiActiveDatabasesStr 里可能填的是别名，也可能填的是 ini 路径。
            if (string.Equals(path, baseCfg!.Database, StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, baseCfg.Alias, StringComparison.OrdinalIgnoreCase)) continue;
            var cfg = CloneForDatabase(path);
            if (cfg != null) list.Add((DatabaseLabel(cfg), new SosCommandService { Config = cfg }));
        }
        return list;
    }

    /// <summary>"401 / 文件或项目不存在" = 换库可能有用；其它错误（网络、权限、参数）换库只会更慢。</summary>
    private static bool LooksLikeWrongDatabase(SosCommandResult r)
        => !r.Success && (r.Error?.Contains("401") == true
                          || r.Error?.Contains("不存在") == true
                          || r.Error?.Contains("NotFound", StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>先当前库，失败且像是"库不对"就依次试其它已配置库；返回命中的库名与试过的库。</summary>
    private static async Task<(SosCommandResult Result, string HitLabel, List<string> Tried)> WithDatabaseFallbackAsync(
        Func<ISosCommandService, Task<SosCommandResult>> call, string? database)
    {
        var tried = new List<string>();
        SosCommandResult? first = null;

        foreach (var (label, svc) in DatabaseCandidates(database))
        {
            tried.Add(label);
            var res = await call(svc);
            if (res.Success) return (res, label, tried);
            first ??= res;
            if (!LooksLikeWrongDatabase(res)) break;   // 不是"库不对"，别把同一个错误在别的库重放
        }

        return (first ?? SosCommandResult.Fail(2, "没有可用的数据库配置", "", "SOS"), "", tried);
    }

    /// <summary>给工具返回末尾附一句"在哪找到的 / 还能去哪些库找"，否则用户以为搜的是当前库。</summary>
    private static string DatabaseNote(string hitLabel, List<string> tried, string? database)
    {
        if (!string.IsNullOrEmpty(database)) return $"> 库：{hitLabel}（指定）";

        var others = DatabaseCandidates(null).Select(x => x.Label)
            .Where(l => !l.Equals(hitLabel, StringComparison.OrdinalIgnoreCase)).ToList();

        var sb = new StringBuilder();
        sb.Append($"> 库：**{hitLabel}**");
        if (tried.Count > 1) sb.Append($"（试过：{string.Join(" → ", tried)}）");
        if (others.Count > 0)
            sb.Append($"　其它已配置库：{string.Join(" / ", others)}（传 `database` 参数换库）");
        return sb.ToString();
    }

    // ---------- 读类工具（结构化输出） ----------

    [Description("获取服务器上所有可用的 SourceSafe 数据库列表。")]
    public static async Task<string> SosGetDatabases()
    {
        var res = await _sosService.GetDatabasesAsync();
        if (!res.Success) return FormatResult(res, "");

        var dbs = res.DataAs<List<string>>() ?? new List<string>();
        if (dbs.Count == 0) return "服务器没有返回任何数据库。";

        var sb = new StringBuilder();
        sb.AppendLine("### 可用数据库（服务器）");
        foreach (var d in dbs)
            if (!string.IsNullOrWhiteSpace(d))
                sb.AppendLine($"- {d.Trim()}");

        // ★ 2026-11-20：把"本机配了哪几个产品库"一起给出来。只列服务器路径时，
        //   模型不知道当前只登了其中一个库，会直接回"文件不存在"。
        var cfg = _sosService.Config;
        if (cfg != null)
        {
            sb.AppendLine();
            sb.AppendLine("### 本机配置（Agent 默认只登第一个）");
            sb.AppendLine($"- 当前库：{(cfg.UsePath ? cfg.Database : cfg.Alias)}");
            var multi = cfg.GetMultiActiveDatabases();
            if (multi.Count > 0)
                sb.AppendLine($"- 同时加载：{string.Join(" / ", multi.Select(m => Path.GetFileName(Path.GetDirectoryName(m) ?? m)))}");

            var aliases = cfg.Aliass?.Where(a => !string.IsNullOrWhiteSpace(a)).Take(40).ToList() ?? new();
            if (aliases.Count > 0)
                sb.AppendLine($"- 可用别名：{string.Join("、", aliases)}");

            sb.AppendLine();
            sb.AppendLine("> 找不到文件时，先确认它在哪个库：给 `SosGetFileList` / `SosGetFile` / `SosPullToKnowledgeBase` 传 `database`"
                        + "（别名如 `E1.数采网关`，或 ini 路径）。不传时会按「当前库 + 同时加载」自动换库重试一次。");
        }

        return sb.ToString();
    }

    [Description("获取指定项目的子项目树结构。project 参数如 '$/MyProject'。返回每行一个完整路径，缩进表示层级。"
        + "database 可选：库别名（如 E1.数采网关）或 ini 路径；不填=当前库，找不到会自动换已配置的库重试。")]
    public static async Task<string> SosGetProjectTree(string project, string database = "")
    {
        var (res, hit, tried) = await WithDatabaseFallbackAsync(
            svc => svc.GetProjectTreeAsync(project), database);
        if (!res.Success) return FormatResult(res, "") + TriedNote(tried, database);

        var rows = res.DataAs<List<SosTreeNode>>() ?? new List<SosTreeNode>();
        if (rows.Count == 0) return $"项目 {project} 下没有子项目。" + $"\n{DatabaseNote(hit, tried, database)}";

        // 缩进按路径段数算，不依赖 Depth 的基准值（协议层给的是相对深度，首项未必是 0）
        var paths = rows.Select(NodePath).ToList();
        int baseDepth = paths.Min(p => p.Count(ch => ch == '/'));

        var sb = new StringBuilder();
        sb.AppendLine($"### 项目 {project} 的子项目（共 {rows.Count} 项）　{DatabaseNote(hit, tried, database)}");
        for (int i = 0; i < rows.Count; i++)
        {
            int rel = paths[i].Count(ch => ch == '/') - baseDepth;
            sb.Append(' ', Math.Max(0, rel) * 2).AppendLine($"- {rows[i].Name}　`{paths[i]}`");
        }
        return sb.ToString();
    }

    [Description("列出指定项目路径下的所有文件。database 可选（库别名或 ini 路径）；"
        + "不填=当前库，库/项目不存在时会自动换已配置的其它库重试一次。")]
    public static async Task<string> SosGetFileList(string project, string database = "")
    {
        var (res, hit, tried) = await WithDatabaseFallbackAsync(
            svc => svc.GetFileListAsync(project), database);
        if (!res.Success) return FormatResult(res, "") + TriedNote(tried, database);

        var rows = res.DataAs<List<SosFileRow>>() ?? new List<SosFileRow>();
        if (rows.Count == 0) return $"项目 {project} 下没有文件。\n{DatabaseNote(hit, tried, database)}";

        var sb = new StringBuilder();
        sb.AppendLine($"### 项目 {project} 的文件列表（共 {rows.Count} 个）　{DatabaseNote(hit, tried, database)}");
        sb.AppendLine("| 文件名 | 版本 | 修改时间 | 签出状态 |");
        sb.AppendLine("| :--- | :--- | :--- | :--- |");

        foreach (var r in rows)
        {
            string status = string.IsNullOrEmpty(r.LockedBy) ? "未签出" : $"已签出 ({r.LockedBy})";
            sb.AppendLine($"| {Cell(r.Name)} | {Cell(r.Version)} | {Cell(r.Date)} | {Cell(status)} |");
        }
        return sb.ToString();
    }

    private static string TriedNote(List<string> tried, string? database)
        => tried.Count <= 1 ? "" : $"\n> 试过的库：{string.Join(" → ", tried)}";

    [Description("在 SOS 服务器上按文件名搜索，递归整棵项目树（project 传 '$/' 就是全库搜索）。" +
                 "pattern 支持 * ? 通配符或正则，如 '*报告*'、'*.pdf'、'^PBC_.*'。" +
                 "返回命中文件的完整路径、版本、修改时间、签出人；拿到路径后可直接用 SosGetFile 拉取。" +
                 "database 可选（库别名/ini 路径）：同一路径可能在另一个产品库里。")]
    public static async Task<string> SosSearchFiles(
        [Description("搜索范围：'$/' 表示整个数据库，或 '$/某项目'")] string project,
        [Description("文件名匹配式，支持 * ? 通配符或正则")] string pattern,
        [Description("最多扫描多少个目录，默认 2000；大库可调大但会更慢")] int maxProjects = 2000,
        [Description("库别名（如 E1.数采网关）或 ini 路径；不填=当前库")] string database = "")
    {
        // 命中上限刻意压到 120：再多的表格模型也读不动，只会白烧上下文。
        // 真命中更多时让它用更精确的 pattern 再搜一次，比堆 300 行有用。
        var svc = _sosService;
        if (!string.IsNullOrWhiteSpace(database))
        {
            var cfg = CloneForDatabase(database);
            if (cfg == null) return "错误：没有可用的 SOS 配置，无法按 database 换库。";
            svc = new SosCommandService { Config = cfg };
        }

        var res = await svc.SearchFilesAsync(project, pattern, maxProjects, maxHits: 120);
        if (!res.Success) return FormatResult(res, "");

        var outcome = res.DataAs<SosSearchOutcome>();
        if (outcome == null) return FormatResult(res, "");

        var where = svc.Config == null ? "当前库" : DatabaseLabel(svc.Config);

        var sb = new StringBuilder();
        sb.AppendLine($"### 在 {project} 下搜索文件名 \"{pattern}\"：命中 {outcome.Hits.Count} 个（已扫 {outcome.Scanned}/{outcome.Total} 个目录）　> 库：{where}");

        if (outcome.Hits.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("没有匹配的文件。");
            // ★ 2026-11-20：0 命中 ≠ 服务器上没有 —— 可能只是搜错了产品库
            var others = DatabaseCandidates(null).Select(x => x.Label)
                .Where(l => !l.Equals(where, StringComparison.OrdinalIgnoreCase)).ToList();
            if (string.IsNullOrWhiteSpace(database) && others.Count > 0)
                sb.AppendLine($"> 只在「{where}」里搜了。其它已配置库：{string.Join(" / ", others)}——换库用 `database` 参数再搜一次。");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("| 文件名 | 所在目录 | 版本 | 修改时间 | 签出状态 |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");
            foreach (var h in outcome.Hits)
            {
                string status = string.IsNullOrEmpty(h.LockedBy) ? "未签出" : $"已签出 ({h.LockedBy})";
                sb.AppendLine($"| {Cell(h.File)} | `{Cell(h.Project)}` | {Cell(h.Version)} | {Cell(h.Date)} | {Cell(status)} |");
            }
            sb.AppendLine();
            sb.AppendLine("> 取文件用 `SosGetFile(project: 所在目录, file: 文件名, workdir: 本地目录)`。");
        }

        // 没扫全时必须说清楚，否则「没搜到」会被误当成「服务器上没有」
        if (outcome.ProjectLimitHit)
            sb.AppendLine($"> ⚠ 目录数超过上限，只扫了前 {outcome.Total} 个，结果可能不全（可调大 maxProjects）。");
        if (outcome.TimedOut)
            sb.AppendLine("> ⚠ 时间预算用完，剩余目录没扫，结果可能不全（可缩小 project 范围再搜）。");
        if (outcome.HitLimitHit)
            sb.AppendLine($"> ⚠ 命中数达到上限，只返回了前 {outcome.Hits.Count} 条，请用更精确的 pattern 缩小范围再搜。");
        if (outcome.Errors.Count > 0)
        {
            sb.AppendLine($"> ⚠ {outcome.Errors.Count} 个目录读取失败，结果可能不全：");
            foreach (var e in outcome.Errors.Take(5))
                sb.AppendLine($">   - {Cell(e)}");
        }

        return sb.ToString();
    }

    [Description("在 SOS 的正文索引里搜索文件内容（不是服务器搜索：正文来自本地索引库，需先建索引）。" +
                 "适合「哪份文档提到过 XX」「这个参数是怎么规定的」这类只记得内容、不记得文件名的问题。" +
                 "返回命中文件的完整路径、版本与命中处上下文；要拿到文件本身再用 SosGetFile。")]
    public static async Task<string> SosSearchContent(
        [Description("要搜索的内容关键词，多个词用空格分隔（全部命中才算命中）")] string query,
        [Description("限定目录范围，如 '$/E1.数采网关'；不填则搜全部已索引文件")] string project = "",
        [Description("最多返回多少条，默认 20")] int limit = 20)
    {
        if (_dbService == null) return NoIndexHint;

        if (_textIndex != null) _textIndex.EnsureDb();
        else _dbService.Init(_sosService.Config?.SafeIdentifier ?? "");

        var res = await _dbService.SearchTextAsync(query, project, limit);

        if (!res.FtsReady)
            return "本地 SQLite 没有编译 FTS5，正文搜索不可用。可以先用 `SosSearchFiles` 按文件名找。";

        if (res.IndexedFiles == 0)
            return "正文索引里还没有任何文件。SOS 协议没有服务器端内容搜索，必须先建索引："
                 + "调用 `SosBuildTextIndex`（首次较慢，每个文件都要下载并解析），"
                 + "或者让用户在 SoS 界面点「全文索引」。";

        if (res.Hits.Count == 0)
            return $"已索引 {res.IndexedFiles} 个文件，没有命中 \"{query}\" 的内容。\n"
                 + "> 注意：只覆盖 Office/PDF/文本文件；未建索引、抽不出正文（扫描件）的文件搜不到。";

        var sb = new StringBuilder();
        sb.AppendLine($"### 内容搜索 \"{query}\"：命中 {res.Hits.Count} 个文件（库里共 {res.IndexedFiles} 个文件有正文）");
        sb.AppendLine();

        int n = 0;
        foreach (var h in res.Hits)
        {
            sb.AppendLine($"**{++n}. `{h.Path}`**　v{Cell(h.Version)}　{h.Kind}　{Cell(h.CheckInDate)}");
            if (!string.IsNullOrWhiteSpace(h.Snippet))
                sb.AppendLine($"> {Cell(h.Snippet)}");
            sb.AppendLine();
        }

        sb.AppendLine("> 取文件用 `SosGetFile(project: 所在目录, file: 文件名, workdir: 本地目录)`。");
        return sb.ToString();
    }

    [Description("建/更新 SOS 正文索引：把服务器上的 Office/PDF/文本文件下载下来抽正文，存进本地索引库供内容搜索。" +
                 "首次执行很慢（每个文件都要下载并解析），之后增量执行只补版本变化的文件。")]
    public static async Task<string> SosBuildTextIndex(
        [Description("本轮最多处理多少个文件，默认 200；调大更慢")] int limit = 200,
        [Description("是否忽略版本变化强制重抽全部文件，默认 false")] bool force = false)
    {
        if (_textIndex == null) return NoIndexHint;

        var report = await _textIndex.BuildAsync(limit, force);

        if (!report.Ok) return $"正文索引没跑成：{report.Error}";

        var sb = new StringBuilder();
        sb.AppendLine($"正文索引完成：入库 {report.Indexed} 个，跳过（已最新）{report.Skipped} 个，"
                    + $"失败 {report.Failed} 个，共 {report.Chars} 字，清理失效 {report.Pruned} 个，"
                    + $"耗时 {report.Seconds:F0} 秒。");

        if (report.TimedOut) sb.AppendLine("> ⚠ 时间预算用完，还有文件没抽，再调一次会接着跑。");
        if (report.Candidates > limit)
            sb.AppendLine($"> ⚠ 候选 {report.Candidates} 个超过本轮上限 {limit}，剩下的下次再跑。");

        sb.AppendLine();
        sb.AppendLine("现在可以用 `SosSearchContent` 搜正文了。");
        return sb.ToString();
    }

    [Description("查看文件的历史版本记录（含版本号、操作人、日期、注释、标签）。")]
    public static async Task<string> SosGetFileHistory(string project, string file)
    {
        var res = await _sosService.GetFileHistoryAsync(project, file);
        if (!res.Success) return FormatResult(res, "");

        var rows = res.DataAs<List<SosHistoryRow>>() ?? new List<SosHistoryRow>();
        if (rows.Count == 0) return $"文件 {file} 没有历史版本记录。";

        var sb = new StringBuilder();
        sb.AppendLine($"### 文件 {project}/{file} 的版本历史（共 {rows.Count} 版）");
        sb.AppendLine("| 版本 | 操作人 | 日期 | 注释 | 标签 |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");

        foreach (var r in rows)
            sb.AppendLine($"| {Cell(r.Version)} | {Cell(r.User)} | {Cell(r.Date)} | {Cell(r.Note)} | {Cell(r.Label)} |");

        return sb.ToString();
    }

    [Description("查看文件或项目的详细状态信息（版本、最后修改时间、签出人）。")]
    public static async Task<string> SosGetFileInfo(string project, string file)
    {
        var res = await _sosService.GetFileInfoAsync(project, file);
        if (!res.Success) return FormatResult(res, "");

        var row = res.DataAs<SosFileInfoRow>();
        if (row == null) return FormatResult(res, "");

        var sb = new StringBuilder();
        sb.AppendLine($"### 文件 {project}/{file}");
        sb.AppendLine("| 字段 | 值 |");
        sb.AppendLine("| :--- | :--- |");
        sb.AppendLine($"| 版本 | {Cell(row.Version)} |");
        sb.AppendLine($"| 最后修改 | {Cell(row.Date)} |");
        sb.AppendLine($"| 签出人 | {(string.IsNullOrEmpty(row.LockedBy) ? "未签出" : Cell(row.LockedBy))} |");
        return sb.ToString();
    }

    [Description("查看项目的操作历史（谁在什么时候对哪个子项目做了什么）。project 为 '$/...' 项目路径。")]
    public static async Task<string> SosGetProjectHistory(string project)
    {
        var res = await _sosService.GetProjectHistoryAsync(project);
        if (!res.Success) return FormatResult(res, "");

        var rows = res.DataAs<List<SosProjectHistoryRow>>() ?? new List<SosProjectHistoryRow>();
        if (rows.Count == 0) return $"项目 {project} 没有操作历史。";

        var sb = new StringBuilder();
        sb.AppendLine($"### 项目 {project} 的操作历史");
        sb.AppendLine("| 项目 | 操作人 | 日期 |");
        sb.AppendLine("| :--- | :--- | :--- |");

        foreach (var r in rows)
            sb.AppendLine($"| {Cell(r.Project)} | {Cell(r.User)} | {Cell(r.Date)} |");

        return sb.ToString();
    }

    // ---------- 写类工具 ----------

    [Description("下载(Get)指定文件的特定版本。revision 可选，不填默认为最新。"
        + "database 可选（库别名/ini 路径）；不填=当前库，库/项目不存在时自动换已配置的其它库重试。")]
    public static async Task<string> SosGetFile(string project, string file, string workdir,
        string? revision = null, string database = "")
    {
        var (res, hit, tried) = await WithDatabaseFallbackAsync(
            svc => svc.GetFileAsync(project, file, workdir, revision), database);

        if (!res.Success) return FormatResult(res, "") + TriedNote(tried, database);
        return FormatResult(res, $"成功下载文件 {file} 到 {workdir}（库：{hit}）。");
    }

    /// <summary>
    /// 一次做完"从 SOS 取文档 → 收进知识库 → 建索引"。
    ///
    /// <para><b>为什么不让模型自己串</b>：它得先知道 Docs 的绝对路径（工作区外、带中文产品名），
    /// 再记得调 ReindexKnowledgeBase —— 漏任何一步都是"拉完了却检索不到"，
    /// 而模型会把这种空结果解释成"这份文档里没有"。</para>
    /// </summary>
    [Description("从 SOS 拉取指定文档存进本地知识库（Docs）并立即建索引，之后用 SearchDocs 就能检索到。"
        + "比 SosGetFile 多的就是“落到知识库 + 建索引”这两步。project 是所在目录（如 '$/xx/01测试方案'），file 是文件名。"
        + "database 可选（库别名如 E1.数采网关 / ini 路径）；不填=当前库，找不到会自动换已配置的其它库。")]
    public static async Task<string> SosPullToKnowledgeBase(string project, string file,
        string? revision = null, string database = "")
    {
        if (KnowledgeBaseService.Current == null)
            return "知识库服务未初始化（Agent 还没启动完成）。可先用 SosGetFile 下到工作区。";

        // 先下到临时目录：SOS 客户端要求一个工作目录，直连 Docs 会把服务器目录结构（含子目录）带进来，
        // 索引清单按绝对路径匹配，子目录一多就全变成"新文件"。
        var temp = Path.Combine(Path.GetTempPath(), "TestStudio-kb", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);

        try
        {
            var (res, hit, tried) = await WithDatabaseFallbackAsync(
                svc => svc.GetFileAsync(project, file, temp, revision), database);

            if (!res.Success)
                return $"SOS 下载失败：{res.Error}\n命令：{res.CommandLine}" + TriedNote(tried, database);

            var downloaded = Path.Combine(temp, Path.GetFileName(file));
            if (!File.Exists(downloaded))
            {
                // 有些实现会保留服务器侧子目录；按文件名在临时目录里兜底找一次。
                var found = Directory.GetFiles(temp, "*.*", SearchOption.AllDirectories)
                    .FirstOrDefault(f => Path.GetFileName(f).Equals(Path.GetFileName(file), StringComparison.OrdinalIgnoreCase));
                if (found == null) return $"SOS 报告成功，但临时目录里找不到 {file}（目录：{temp}）。";
                downloaded = found;
            }

            var kb = KnowledgeBaseService.Current;
            var outcomes = await kb.ImportAsync([downloaded]);
            var landed = outcomes.FirstOrDefault(o => o.Copied)?.Target
                         ?? outcomes.FirstOrDefault()?.Target ?? "";

            var sb = new StringBuilder();
            sb.AppendLine($"已从 SOS 取回：{project}/{file}{(string.IsNullOrEmpty(revision) ? "（最新版）" : $"（v{revision}）")}　> 库：{hit}");
            sb.AppendLine($"知识库文件：{landed}");
            if (outcomes.FirstOrDefault()?.Note is { Length: > 0 } note)
                sb.AppendLine($"说明：{note}");

            if (kb.IsReady)
            {
                var report = await kb.ReindexAsync(force: false);
                sb.AppendLine($"索引：{report.Summary()}");
                sb.AppendLine("现在可以用 `SearchDocs(query)` 检索这份文档；需要长期常驻的要点，再调 `CreateKnowledgeSkill` 注册成知识型技能。");
            }
            else
            {
                sb.AppendLine($"索引未建：{kb.NotReadyReason ?? "RAG 未启用"}。文件已在目录里，启用 RAG 后调 ReindexKnowledgeBase 即可。");
            }

            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"拉取到知识库失败：{ex.Message}";
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* 临时目录清不掉不影响结果 */ }
        }
    }

    [Description("下载(Get)整个项目。可指定 label 或是否递归(recursive)。")]
    public static async Task<string> SosGetProject(string project, string? workdir = null, string? label = null, bool recursive = false)
    {
        var res = await _sosService.GetProjectAsync(project, workdir, label, recursive);
        return FormatResult(res, $"项目 {project} 获取成功。");
    }

    [Description("签出(Check Out)单个文件。")]
    public static async Task<string> SosCheckOutFile(string project, string file, string workdir)
    {
        var res = await _sosService.CheckOutFileAsync(project, file, workdir);
        return FormatResult(res, $"文件 {file} 签出成功。");
    }

    [Description("签出(Check Out)整个项目目录。")]
    public static async Task<string> SosCheckOutProject(string project, string? workdir = null, bool recursive = false)
    {
        var res = await _sosService.CheckOutProjectAsync(project, workdir, recursive);
        return FormatResult(res, $"项目 {project} 签出成功。");
    }

    [Description("签入(Check In)单个文件。log 为注释内容。")]
    public static async Task<string> SosCheckInFile(string project, string file, string? workdir = null, string? log = null)
    {
        var res = await _sosService.CheckInFileAsync(project, file, workdir, log);
        return FormatResult(res, $"文件 {file} 签入成功。");
    }

    [Description("签入(Check In)整个项目。log 为注释内容内容。")]
    public static async Task<string> SosCheckInProject(string project, string? workdir = null, bool recursive = false, string? log = null)
    {
        var res = await _sosService.CheckInProjectAsync(project, workdir, recursive, log);
        return FormatResult(res, $"项目 {project} 签入成功。");
    }

    [Description("撤销(Undo)文件的签出状态。")]
    public static async Task<string> SosUndoCheckOut(string project, string file, string? workdir = null)
    {
        var res = await _sosService.UndoCheckOutAsync(project, file, workdir);
        return FormatResult(res, $"文件 {file} 已撤销签出。");
    }

    [Description("向 SOS 添加一个新文件。")]
    public static async Task<string> SosAddFile(string project, string file, string? workdir = null, string? log = null)
    {
        var res = await _sosService.AddFileAsync(project, file, workdir, log);
        return FormatResult(res, $"文件 {file} 已添加到项目 {project}。");
    }

    [Description("向 SOS 添加一个文件夹。")]
    public static async Task<string> SosAddFolder(string project, string workdir, bool recursive = false)
    {
        var res = await _sosService.AddFolderAsync(project, workdir, recursive);
        return FormatResult(res, $"本地目录 {workdir} 已添加到项目 {project}。");
    }

    [Description("在 SOS 中创建一个新项目（文件夹）。")]
    public static async Task<string> SosCreateProject(string project, string? log = null)
    {
        var res = await _sosService.CreateProjectAsync(project, log);
        return FormatResult(res, $"项目 {project} 创建成功。");
    }

    [Description("为项目添加标签(Label)。")]
    public static async Task<string> SosAddLabel(string project, string label, string? log = null)
    {
        var res = await _sosService.AddLabelAsync(project, label, log);
        return FormatResult(res, $"成功为项目 {project} 添加标签: {label}。");
    }

    [Description("删除文件或项目。permanent 为 true 时永久删除。")]
    public static async Task<string> SosDelete(string project, string? file = null, bool permanent = false)
    {
        var res = await _sosService.DeleteAsync(project, file, permanent);
        string target = string.IsNullOrEmpty(file) ? project : file;
        return FormatResult(res, $"目标 {target} 已删除。");
    }

    [Description("重命名项目或文件。fullPath 为完整路径，newName 为新的名称。")]
    public static async Task<string> SosRename(string fullPath, string newName)
    {
        var res = await _sosService.RenameAsync(fullPath, newName);
        return FormatResult(res, $"已成功将 {fullPath} 重命名为 {newName}。");
    }

    // ── 合并入口（2026-12-06）：22 个单动作工具 → 8 个 ─────────────────────────
    //
    // 合并判据：**读写边界保留**（读免审批、写要审批的划分不能混），
    // 只把"同向的细碎动作"收进 action 参数。这与安全扫描按生命周期合并是同一思路：
    // 同一时刻只做一件事，选错的代价小；但绝不把 get 和 delete 塞进同一个工具。
    //
    // 原方法全部保留（内部调用与既有测试仍用），只是不再单独注册给模型。

    [Description("[SOS] 浏览：databases=库列表 / tree=项目树 / projects=项目详情 / filelist=文件列表。")]
    public static async Task<string> SosBrowse(
        [Description("databases / tree / projects / filelist")] string action,
        [Description("项目路径，如 $/E1.数采网关")] string project = "",
        [Description("库别名（如 E1.数采网关）或 ini 路径；不填=当前库")] string database = "",
        [Description("projects 用：工作目录")] string? workdir = null,
        [Description("projects 用：标签过滤")] string? label = null,
        [Description("projects 用：是否递归")] bool recursive = false)
    {
        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "":
            case "databases": return await SosGetDatabases();
            case "tree": return await SosGetProjectTree(project, database);
            case "projects": return await SosGetProject(project, workdir, label, recursive);
            case "filelist": return await SosGetFileList(project, database);
            default: return $"不认识的 action「{action}」。可用：databases / tree / projects / filelist";
        }
    }

    [Description("[SOS] 搜索：files=按文件名 / content=按正文关键词 / index=建正文索引。")]
    public static async Task<string> SosSearch(
        [Description("files / content / index")] string scope,
        [Description("files 用：文件名匹配式，支持 * ? 通配符或正则")] string pattern = "",
        [Description("content 用：关键词，多个空格分隔（全部命中才算）")] string query = "",
        [Description("files/content 用：范围（$/ 或 $/某项目）；content 可留空=全部已索引")] string project = "",
        [Description("content 用：最多返回条数（默认 20）；index 用：本轮最多处理文件数（默认 200）")] int limit = 0,
        [Description("files 用：最多扫描目录数，默认 2000")] int maxProjects = 2000,
        [Description("库别名或 ini 路径；不填=当前库")] string database = "",
        [Description("index 用：忽略版本变化强制重抽")] bool force = false)
    {
        switch ((scope ?? "").Trim().ToLowerInvariant())
        {
            case "files": return await SosSearchFiles(project, pattern, maxProjects, database);
            case "content": return await SosSearchContent(query, project, limit <= 0 ? 20 : limit);
            case "index": return await SosBuildTextIndex(limit <= 0 ? 200 : limit, force);
            default: return $"不认识的 scope「{scope}」。可用：files / content / index";
        }
    }

    [Description("[SOS] 取文件到本地工作目录（下载=有副作用）；infoOnly=true 时只看元信息不下载。")]
    public static async Task<string> SosReadFile(
        [Description("项目路径")] string project,
        [Description("文件名")] string file,
        [Description("下载到哪个本地目录（infoOnly=false 时必填）")] string workdir = "",
        [Description("只取元信息（大小/版本/修改人），不下载")] bool infoOnly = false,
        [Description("指定版本；留空=最新")] string? revision = null,
        [Description("库别名或 ini 路径；不填=当前库")] string database = "")
    {
        if (infoOnly) return await SosGetFileInfo(project, file);
        if (string.IsNullOrWhiteSpace(workdir)) return "错误：下载需要 workdir（本地目录）。只想看元信息请传 infoOnly=true。";
        return await SosGetFile(project, file, workdir, revision, database);
    }

    [Description("[SOS] 历史：file=单文件版本历史 / project=项目历史。")]
    public static async Task<string> SosHistory(
        [Description("file / project")] string scope,
        [Description("项目路径")] string project,
        [Description("scope=file 时必填")] string file = "")
    {
        return (scope ?? "").Trim().ToLowerInvariant() switch
        {
            "file" => await SosGetFileHistory(project, file),
            "project" => await SosGetProjectHistory(project),
            _ => $"不认识的 scope「{scope}」。可用：file / project",
        };
    }

    [Description("[SOS] 签出（锁定编辑权）：file=单文件 / project=整项目。")]
    public static async Task<string> SosCheckout(
        [Description("file / project")] string scope,
        [Description("项目路径")] string project,
        [Description("scope=file 时必填")] string file = "",
        [Description("工作目录")] string? workdir = null,
        [Description("scope=project 用：是否递归")] bool recursive = false)
    {
        return (scope ?? "").Trim().ToLowerInvariant() switch
        {
            "file" => await SosCheckOutFile(project, file, workdir ?? ""),
            "project" => await SosCheckOutProject(project, workdir, recursive),
            _ => $"不认识的 scope「{scope}」。可用：file / project",
        };
    }

    [Description("[SOS] 签入（提交并解锁）：file=单文件 / project=整项目。")]
    public static async Task<string> SosCheckin(
        [Description("file / project")] string scope,
        [Description("项目路径")] string project,
        [Description("scope=file 时必填")] string file = "",
        [Description("工作目录")] string? workdir = null,
        [Description("scope=project 用：是否递归")] bool recursive = false,
        [Description("签入说明")] string? log = null)
    {
        return (scope ?? "").Trim().ToLowerInvariant() switch
        {
            "file" => await SosCheckInFile(project, file, workdir, log),
            "project" => await SosCheckInProject(project, workdir, recursive, log),
            _ => $"不认识的 scope「{scope}」。可用：file / project",
        };
    }

    [Description("[SOS] 撤销签出（放弃本地修改并解锁）。")]
    public static Task<string> SosUndoCheckout(
        [Description("项目路径")] string project,
        [Description("文件名")] string file,
        [Description("工作目录")] string? workdir = null)
        => SosUndoCheckOut(project, file, workdir);

    [Description("[SOS] 变更：add-file=加文件 / add-folder=加目录 / create-project=建项目 / " +
                 "add-label=打标签 / delete=删除 / rename=重命名。")]
    public static async Task<string> SosModify(
        [Description("add-file / add-folder / create-project / add-label / delete / rename")] string action,
        [Description("项目路径（rename 用 fullPath）")] string project = "",
        [Description("文件名（add-file / delete 用）")] string file = "",
        [Description("工作目录（add-file / add-folder 用）")] string? workdir = null,
        [Description("add-folder 用：是否递归")] bool recursive = false,
        [Description("操作说明（签入日志）")] string? log = null,
        [Description("add-label 用：标签名")] string label = "",
        [Description("delete 用：是否永久删除（默认进回收）")] bool permanent = false,
        [Description("rename 用：完整路径")] string fullPath = "",
        [Description("rename 用：新名称")] string newName = "")
    {
        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "add-file": return await SosAddFile(project, file, workdir, log);
            case "add-folder": return await SosAddFolder(project, workdir ?? "", recursive);
            case "create-project": return await SosCreateProject(project, log);
            case "add-label": return await SosAddLabel(project, label, log);
            case "delete": return await SosDelete(project, string.IsNullOrWhiteSpace(file) ? null : file, permanent);
            case "rename": return await SosRename(fullPath, newName);
            default:
                return $"不认识的 action「{action}」。可用：add-file / add-folder / create-project / add-label / delete / rename";
        }
    }
}
