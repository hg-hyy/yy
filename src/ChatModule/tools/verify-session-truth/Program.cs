// ─────────────────────────────────────────────────────────────────────────────
// verify-session-truth —— 会话"双账本"对账（2026-11-15，P0 / P0.5）
//
// 要回答的问题：**日志（JSONL）与向量库（SQLite）到底漂没漂，漂多少。**
//
// ★★★ P0.5（同日）：关联问题解决了，而且**不用改产品代码**。
//   原先两边"对不上号"（日志用 UI 会话 id、库用 provider 的 GUID）只是因为对账程序
//   没查 `Sessions/sessions_index.json`——那张注册表每条 header 同时存 sessionId 与
//   sessionDbKey，本来就是连接表。改成读它之后，17 个会话全部关联成功。
//   于是**放弃**"改 SessionDbKey 生成方式"的方案：那会拆分既有会话的历史（写新键、
//   读旧键），收益只是省一次查表，不值。
//
// 跑法（三选一，路径也能显式给）：
//   dotnet run --project src/ChatModule/tools/verify-session-truth
//   dotnet run --project src/ChatModule/tools/verify-session-truth -- --product "C:\path\to\TestStudio"
//   dotnet run --project src/ChatModule/tools/verify-session-truth -- --db <db> --logs <dir> --index <json>
//
// 只读：DB 以 Mode=ReadOnly 打开，日志只读不写。**不改产品任何文件。**
// ─────────────────────────────────────────────────────────────────────────────

using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Shared.Services;
using Core.Services;

Console.OutputEncoding = Encoding.UTF8;
var cli = Cli.Parse(args);
if (cli.Help) { Cli.PrintUsage(); return 0; }

var product = cli.Product ?? Cli.GuessProductDir();
if (product is null || !Directory.Exists(product))
{
    Console.WriteLine("找不到产品目录。用 --product 指定（含 TestStudio 子目录的那一级）。");
    return 2;
}

var dbPath = cli.Db ?? Path.Combine(product, "TestStudio", "chat_history.db");
var logsDir = cli.Logs ?? Path.Combine(product, "TestStudio", "logs", "sessions");
var indexPath = cli.Index ?? Path.Combine(product, "TestStudio", "Sessions", "sessions_index.json");

Console.WriteLine($"产品目录 : {product}");
Console.WriteLine($"向量库   : {dbPath}{(File.Exists(dbPath) ? "" : "  ← 不存在")}");
Console.WriteLine($"会话日志 : {logsDir}{(Directory.Exists(logsDir) ? "" : "  ← 不存在")}");
Console.WriteLine($"会话注册表: {indexPath}{(File.Exists(indexPath) ? "" : "  ← 不存在")}");
Console.WriteLine();

if (!File.Exists(dbPath) && !Directory.Exists(logsDir))
{
    Console.WriteLine("两边都没有数据，没什么可对账的。");
    return 2;
}

// ── 读三侧 ────────────────────────────────────────────────────────────────
var db = DbSide.Load(dbPath);
var logs = LogSide.Load(logsDir);
var registry = Registry.Load(indexPath);

Console.WriteLine($"会话注册表 : {registry.Headers} 条 header，其中 {registry.NoKey} 条没有 sessionDbKey"
                  + $"（这些会话的库数据在 UI 上不可达）");
Console.WriteLine();

// ★★★ 关联策略（P0.5 的结论）：**不改会话键的生成方式，改用注册表关联**。
//   证据：`sessions_index.json` 的每条 header 同时带 `sessionId` 与 `sessionDbKey`，
//   它本来就是两个账本之间的连接表。改键生成的风险（拆分 17 个既有会话的历史）
//   远大于收益（省一次查表）。
var rows = Join.Build(db, logs, registry, cli.Session);

if (rows.Count == 0)
{
    Console.WriteLine("没有可对账的会话（可能 session id 过滤太严）。");
    return 2;
}

Console.WriteLine($"会话数：{rows.Count}（库 {db.Count} / 日志 {logs.Count} / 注册表 {registry.Headers}）");
Console.WriteLine();

var report = new StringBuilder();
int driftSessions = 0, bothSessions = 0, dbOnlySessions = 0, logOnlySessions = 0, legacySessions = 0;
int unexplainedDrift = 0;
int msgSessions = 0;
long totalMessages = 0;
long totalReplayable = 0;
int linkMismatch = 0;
var driftDetail = new List<string>();
int numericIdLog = 0, guidIdDb = 0, linkedRows = 0, unlinkedRows = 0;
long totalCalls = 0, totalDupCalls = 0, totalDanglingLog = 0, totalDanglingDb = 0, totalAnchorHit = 0, totalAnchorAll = 0;

foreach (var row in rows)
{
    var sid = row.Sid;
    var d = row.DbKey is not null && db.TryGetValue(row.DbKey, out var dd) ? dd : DbSide.Session.Empty(sid);
    var l = logs.TryGetValue(sid, out var ll) ? ll : LogSide.Session.Empty(sid);

    if (row.DbKey is not null) linkedRows++; else unlinkedRows++;

    if (l.MessageCount > 0)
    {
        msgSessions++;
        totalMessages += l.MessageCount;
        totalReplayable += l.ReplayableCount;
    }

    if (l.MessageLinkDbKey is not null && row.DbKey is not null
        && !string.Equals(l.MessageLinkDbKey, row.DbKey, StringComparison.Ordinal))
        linkMismatch++;

    var danglingLog = l.DanglingCallIds.Count;
    var danglingDb = d.DanglingCallIds.Count;
    var dupCalls = d.DuplicateCallCount;

    // 只有两边都有数据才谈"漂移"；单边是"根本没对账基础"，性质不同
    var bothSides = d.Rows > 0 && l.Events > 0;
    if (bothSides) bothSessions++;
    else if (d.Rows > 0) dbOnlySessions++;
    else logOnlySessions++;

    var pairingDrift = bothSides && !l.IsLegacyFormat
                       && (danglingLog != danglingDb || l.CallCount != d.DistinctCallCount);
    if (pairingDrift)
    {
        driftSessions++;
        driftDetail.Add($"{Short(sid)}（日志 {l.CallCount} / 库 {d.DistinctCallCount}"
                        + (l.LegacyRecords > 0 ? $"；旧格式 {l.LegacyRecords} 条" : "") + "）");
        if (l.LegacyRecords == 0) unexplainedDrift++;
    }
    if (bothSides && l.IsLegacyFormat) legacySessions++;

    totalCalls += d.DistinctCallCount;
    totalDupCalls += dupCalls;
    // 悬空数只对"双边"有意义：单边会话的悬空是另一侧没数据造成的，凑在一起比会误导
    if (bothSides)
    {
        totalDanglingLog += danglingLog;
        totalDanglingDb += danglingDb;
    }

    if (sid.All(char.IsDigit)) numericIdLog++;
    if (sid.Length == 32 && sid.All(Uri.IsHexDigit)) guidIdDb++;

    var (anchorHit, anchorAll) = AnchorMatch(l.TextHeads, d.AssistantTexts);
    totalAnchorHit += anchorHit;
    totalAnchorAll += anchorAll;

    var kind = bothSides ? "双边" : d.Rows > 0 ? "仅库" : "仅日志";
    report.AppendLine($"── {Short(sid)}  [{kind}]");
    report.AppendLine($"   关联   {row.Describe()}");
    report.AppendLine($"   规模   库 {d.Rows} 行 / 日志 {l.Events} 事件（{l.Turns} 轮，{l.Runs.Count} 个 run）");

    // ★ P1：正文层。link 与注册表不一致 = 日志和库真的指向了不同会话，是最该先修的错。
    var linkNote = l.MessageLinkDbKey is null
        ? (l.MessageCount > 0 ? "缺失（正文有、link 没有）" : "—")
        : Short(l.MessageLinkDbKey)
          + (row.DbKey is null
              ? ""
              : string.Equals(l.MessageLinkDbKey, row.DbKey, StringComparison.Ordinal)
                  ? "（与注册表一致）"
                  : "（**与注册表不一致**）");
    var replayNote = l.MessageCount == 0
        ? ""
        : l.ReplayableCount == l.MessageCount
            ? "；回放=可（全部带 serialized）"
            : $"；回放=不可（{l.MessageCount - l.ReplayableCount} 条缺 serialized，整体落回向量库）";
    report.AppendLine($"   正文   日志消息 {l.MessageCount} 条；link dbKey={linkNote}{replayNote}");
    report.AppendLine($"   工具   日志 call={l.CallCount} result={l.ResultCount}；库 call(去重)={d.DistinctCallCount} 原始={d.RawCallCount} result(去重)={d.DistinctResultCount}");
    report.AppendLine(bothSides
        ? (l.IsLegacyFormat
            ? "   配对   日志是旧格式（只有 turn/end，没有工具事件），不判定"
            : $"   配对   日志悬空={danglingLog}，库悬空={danglingDb}{(pairingDrift ? "   ← 漂移" : "   ← 一致")}"
              + (l.LegacyRecords > 0 ? $"（含 {l.LegacyRecords} 条旧格式记录，少计可能来自那里）" : ""))
        : "   配对   单边会话，不判定（没有可对账的另一侧）");
    report.AppendLine($"   重复   CallId 重复落库 {dupCalls} 处（占库 call 的 {Pct(dupCalls, Math.Max(1, d.RawCallCount))}）"
                      + (d.AdjacentDuplicateTexts > 0 ? $"；相邻同文 {d.AdjacentDuplicateTexts} 行" : ""));
    report.AppendLine($"   顺序   时间戳单调={(d.TimestampMonotonic ? "是" : "否")}；空消息 {d.EmptyRows} 行；system 行 {d.SystemRows}");
    report.AppendLine($"   锚点   日志 textHead 在库中命中 {anchorHit}/{anchorAll}");
    report.AppendLine();
}

// ── 总结 ──────────────────────────────────────────────────────────────────
Console.WriteLine(report.ToString());

Console.WriteLine("── 汇总");
Console.WriteLine($"   会话总数            : {rows.Count}（双边 {bothSessions} / 仅库 {dbOnlySessions} / 仅日志 {logOnlySessions}）");
Console.WriteLine($"   关联结果            : 注册表命中 {linkedRows} / 无库键 {unlinkedRows}；库孤儿键 {registry.OrphanKeys.Count}");
Console.WriteLine($"   配对漂移的会话      : {driftSessions}（{(rows.Count == 0 ? 0 : driftSessions * 100 / rows.Count)}%）"
                  + (legacySessions > 0 ? $"；另有 {legacySessions} 个会话的日志是旧格式（不参与判定）" : ""));
Console.WriteLine($"   库 call 去重 / 总数 : {totalCalls} / {totalCalls + totalDupCalls}"
                  + $"（重复率 {Pct(totalDupCalls, Math.Max(1, totalCalls + totalDupCalls))}）");
Console.WriteLine($"   悬空调用 日志 / 库  : {totalDanglingLog} / {totalDanglingDb}"
                  + (bothSessions == 0 ? "（无双边会话，两个数来自不同会话集合，不可比）" : ""));
Console.WriteLine($"   textHead 命中率     : {totalAnchorHit}/{totalAnchorAll}（{Pct(totalAnchorHit, Math.Max(1, totalAnchorAll))}）");
Console.WriteLine($"   日志正文覆盖        : {msgSessions} 个会话有正文（共 {totalMessages} 条；其中可回放 {totalReplayable} 条）"
                  + (msgSessions == 0
                      ? "——P1 已就位但还没有正文数据（没跑过新版本），跑一轮带工具的对话后这里应有数"
                      : linkMismatch > 0 ? $"；**{linkMismatch} 个会话的 link 与注册表不一致**" : "；link 与注册表全部一致"));
Console.WriteLine();

Console.WriteLine("── 结论");
Console.WriteLine($"   0) 关联是否成立：{(linkedRows > 0
        ? $"**成立**——注册表把 {linkedRows} 个会话的日志 id 与库键对上了"
          + (unlinkedRows > 0 ? $"；另有 {unlinkedRows} 个会话没有库键（还没产生历史，或 header 未回写）" : "")
          + "。所以「两份账本无法对账」不成立，缺的只是查表这一步。"
        : "**不成立**——注册表里没有任何 sessionDbKey 可用，此时才需要改键生成。")}");
Console.WriteLine($"   1) 库孤儿键 {registry.OrphanKeys.Count} 个"
                  + (registry.OrphanKeys.Count > 0
                      ? "（" + string.Join("、", registry.OrphanKeys.Take(5).Select(Short)) + "）"
                        + "：库里有行、但没有任何 header 指向它 ⇒ 这段历史在 UI 上永远打不开（用户视角等于丢失）。"
                      : "：库里的每个键都有 header 指向，没有不可达历史。"));
Console.WriteLine($"   2) 日志真源资格：{(msgSessions > 0
        ? $"已有 {msgSessions} 个会话写了正文（{totalMessages} 条 message + 一条 session/link）。"
          + "内容级真源的前提**已满足**——日志现在能回答「模型第 N 轮看到了什么」，也带得动分叉（parentId 是树）。"
          + "下一步才轮到「把回放改成读日志」，那是切换读路径，不是补数据。"
        : "P1 代码已就位，但还没有正文数据（没跑过新版本）。跑一轮对话后回来复验这一项。")}");
Console.WriteLine($"   3) 前缀锚点命中率 {(totalAnchorAll == 0 ? "无数据" : Pct(totalAnchorHit, totalAnchorAll))}"
                  + "：命中高说明 textHead 可以当「日志↔库」的关联键，迁移时可用来校验不丢消息；"
                  + "命中低说明文本归一化口径两边不一致，迁移前要先统一。");
Console.WriteLine($"   4) 重复落库率 {Pct(totalDupCalls, Math.Max(1, totalCalls + totalDupCalls))}："
                  + "大于 0 就说明工具循环里每次 LLM 调用都在重写历史（同一 CallId 被记多行），"
                  + "这会吃掉回放条数上限——正是「聊到后面忘了前面」的其中一个成因。");
Console.WriteLine($"   5) 配对漂移 {driftSessions} 个会话（判定口径：悬空调用数不一致，或两侧 call 数不一致）"
                  + (driftDetail.Count > 0 ? "：" + string.Join("、", driftDetail) + "。" : "。"));
Console.WriteLine($"      其中无法用旧格式记录解释的 {unexplainedDrift} 个"
                  + (unexplainedDrift > 0
                      ? " ⇒ 这些是当前版本真的漏记/多记，值得单独查。"
                      : " ⇒ 漂移全部来自四类事件补齐之前的旧文件，不影响现在的写入。"));
Console.WriteLine();
Console.WriteLine(unexplainedDrift == 0 && totalDupCalls == 0
    ? "建议：P1 的日志侧（message + session/link）已落地并挂在向量库写入路径上。真机跑一轮带工具的对话后，"
      + "上面「日志正文覆盖」应变成 ≥1、link 与注册表一致；确认之后再做「读路径切换」（回放改读日志）与分叉 UI——"
      + "那是切换读路径，不是补数据。"
    : "建议：先查清无法解释的配对漂移与重复落库，再评估真源迁移；不要跳过对账直接改架构。");
Console.WriteLine("         检查表已经打通（注册表关联），以后每次改历史机制都可以跑这一份做回归。");

return 0;

// ── 工具函数 ──────────────────────────────────────────────────────────────
static string Short(string s) => s.Length <= 18 ? s : s[..8] + "…" + s[^6..];

static string Pct(long part, long total) => total <= 0 ? "0%" : (part * 100.0 / total).ToString("F1", CultureInfo.InvariantCulture) + "%";

/// <summary>把日志里的 textHead 前缀拿去库里找 assistant 正文，衡量"日志能否当锚点"。</summary>
/// <para>★ 2026-11-15 修正：日志侧的 textHead 是**归一化过**的（换行/连续空白压成单空格），
/// 库里是原始 Markdown（<c>\n\n---\n\n</c>）。直接 <c>Contains</c> 必然 0 命中——那不是
/// "两边内容不一致"，是比对口径没对齐。两侧都先归一化再比。</para>
static (int Hit, int All) AnchorMatch(IReadOnlyList<string> heads, IReadOnlyList<string> texts)
{
    if (heads.Count == 0) return (0, 0);

    static string Norm(string s)
        => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    var normedTexts = texts.Select(Norm).ToList();
    var hit = 0;
    foreach (var head in heads)
    {
        if (string.IsNullOrWhiteSpace(head)) continue;
        var n = Norm(head);
        if (normedTexts.Any(t => t.StartsWith(n, StringComparison.OrdinalIgnoreCase)
                                 || t.Contains(n, StringComparison.OrdinalIgnoreCase)))
            hit++;
    }
    return (hit, heads.Count);
}

// ── 注册表（两个账本之间的连接表）─────────────────────────────────────────
/// <summary>
/// 读 <c>Sessions/sessions_index.json</c>。这是产品自己的会话注册表：每条 header 同时带
/// <c>sessionId</c>（日志用）与 <c>sessionDbKey</c>（向量库用）——**映射本来就落盘了**。
/// 因此"两份账本对不上号"不是设计缺口，而是对账程序此前没查这张表。
/// </summary>
internal sealed class Registry
{
    public int Headers { get; private set; }
    public int NoKey { get; private set; }
    public Dictionary<string, string> SidToKey { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> KeyToSid { get; } = new(StringComparer.Ordinal);
    public List<string> OrphanKeys { get; } = [];

    public string? TryGetDbKey(string sid)
        => SidToKey.TryGetValue(sid, out var k) && !string.IsNullOrWhiteSpace(k) ? k : null;

    public static Registry Load(string path)
    {
        var r = new Registry();
        if (!File.Exists(path)) return r;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return r;

            foreach (var h in doc.RootElement.EnumerateArray())
            {
                r.Headers++;
                var sid = Get(h, "sessionId");
                var key = Get(h, "sessionDbKey");
                if (string.IsNullOrWhiteSpace(sid)) continue;

                if (string.IsNullOrWhiteSpace(key))
                {
                    r.NoKey++;
                    continue;
                }

                r.SidToKey[sid] = key;
                r.KeyToSid.TryAdd(key, sid);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"读取会话注册表失败（按无注册表继续）：{ex.Message}");
        }

        return r;
    }

    private static string? Get(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

// ── 关联 ──────────────────────────────────────────────────────────────────
internal sealed record LinkRow(string Sid, string? DbKey, string How)
{
    public string Describe()
        => DbKey is null
            ? $"日志 id {Sid} → **无库键**（{How}）"
            : $"日志 id {Sid} → 库键 {Trim(DbKey)}（{How}）";

    private static string Trim(string s) => s.Length <= 10 ? s : s[..8] + "…";
}

internal static class Join
{
    /// <summary>
    /// 把两侧会话按注册表拼成一张表。三种行：
    /// ① 注册表能给出库键 → 正常关联；
    /// ② 有 header 但没有库键 → 会话还没写过历史；
    /// ③ 库里有键、注册表没有任何 header 指向它 → **库孤儿**（UI 打不开那段历史）。
    /// </summary>
    public static List<LinkRow> Build(
        Dictionary<string, DbSide.Session> db,
        Dictionary<string, LogSide.Session> logs,
        Registry registry,
        string? onlySession)
    {
        var rows = new List<LinkRow>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        var sids = logs.Keys.Union(registry.SidToKey.Keys, StringComparer.Ordinal)
            .Union(registry.KeyToSid.Values, StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal);

        foreach (var sid in sids)
        {
            var key = registry.TryGetDbKey(sid);
            var how = key is not null
                ? "注册表"
                : registry.SidToKey.ContainsKey(sid) ? "header 无库键" : "日志有、注册表无此会话";

            if (key is not null) seenKeys.Add(key);
            rows.Add(new LinkRow(sid, key, how));
        }

        foreach (var key in db.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (seenKeys.Contains(key)) continue;
            registry.OrphanKeys.Add(key);
            rows.Add(new LinkRow(key, key, "库孤儿：注册表无 header 指向"));
        }

        if (onlySession is null) return rows;
        return rows.Where(r => string.Equals(r.Sid, onlySession, StringComparison.Ordinal)
                               || string.Equals(r.DbKey, onlySession, StringComparison.Ordinal)).ToList();
    }
}


// ── 命令行 ────────────────────────────────────────────────────────────────
internal sealed record Cli(string? Product, string? Db, string? Logs, string? Index, string? Session, bool Help)
{
    public static Cli Parse(string[] args)
    {
        string? product = null, db = null, logs = null, index = null, session = null;
        var help = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--product" when i + 1 < args.Length: product = args[++i]; break;
                case "--db" when i + 1 < args.Length: db = args[++i]; break;
                case "--logs" when i + 1 < args.Length: logs = args[++i]; break;
                case "--index" when i + 1 < args.Length: index = args[++i]; break;
                case "--session" when i + 1 < args.Length: session = args[++i]; break;
                case "-h" or "--help": help = true; break;
            }
        }
        return new Cli(product, db, logs, index, session, help);
    }

    /// <summary>猜产品目录：先看桌面（当前部署位置），再看 LocalAppData。</summary>
    public static string? GuessProductDir()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "TestStudio"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TestStudio"),
            Path.Combine(Directory.GetCurrentDirectory(), "TestStudio"),
        };

        foreach (var c in candidates)
            if (File.Exists(Path.Combine(c, "TestStudio", "chat_history.db"))
                || Directory.Exists(Path.Combine(c, "TestStudio", "logs", "sessions")))
                return c;

        return candidates.FirstOrDefault(Directory.Exists);
    }

    public static void PrintUsage()
    {
        Console.WriteLine("verify-session-truth [--product <dir>] [--db <path>] [--logs <dir>] [--index <sessions_index.json>] [--session <id>]");
        Console.WriteLine("  只读对账：会话日志(JSONL) vs 向量库(SQLite)，用会话注册表做关联。");
    }
}

// ── 库侧 ──────────────────────────────────────────────────────────────────
internal static class DbSide
{
    internal sealed class Session
    {
        public string Id = "";
        public long Rows, RawCallCount, DistinctCallCount, DistinctResultCount, EmptyRows, SystemRows, AdjacentDuplicateTexts, DuplicateCallCount;
        public bool TimestampMonotonic;
        public List<string> DanglingCallIds = [];
        public List<string> AssistantTexts = [];

        public static Session Empty(string id) => new() { Id = id, TimestampMonotonic = true };
    }

    public static Dictionary<string, Session> BySession { get; } = new(StringComparer.Ordinal);

    public static Dictionary<string, Session> Load(string dbPath)
    {
        if (!File.Exists(dbPath)) return BySession;

        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT SessionId, Timestamp, SerializedMessage FROM ChatHistory ORDER BY SessionId, Timestamp";

            var orders = new Dictionary<string, long>(StringComparer.Ordinal);
            var lastTs = new Dictionary<string, string?>(StringComparer.Ordinal);
            var callOccurrences = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            var resultIds = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var allCallIds = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var lastText = new Dictionary<string, (string Role, string Text)>(StringComparer.Ordinal);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var sid = reader.IsDBNull(0) ? "" : reader.GetString(0);
                var ts = reader.IsDBNull(1) ? null : reader.GetValue(1)?.ToString();
                var json = reader.IsDBNull(2) ? null : reader.GetString(2);
                if (string.IsNullOrWhiteSpace(sid) || string.IsNullOrWhiteSpace(json)) continue;

                if (!BySession.TryGetValue(sid, out var s))
                {
                    s = new Session { Id = sid, TimestampMonotonic = true };
                    BySession[sid] = s;
                    callOccurrences[sid] = new(StringComparer.Ordinal);
                    resultIds[sid] = new(StringComparer.Ordinal);
                    allCallIds[sid] = new(StringComparer.Ordinal);
                }

                s.Rows++;
                orders[sid] = orders.TryGetValue(sid, out var o) ? o + 1 : 1;

                if (ts is not null)
                {
                    if (lastTs.TryGetValue(sid, out var prev) && prev is not null
                        && string.CompareOrdinal(prev, ts) > 0)
                        s.TimestampMonotonic = false;
                    lastTs[sid] = ts;
                }

                ChatMessage? msg;
                try
                {
                    msg = JsonSerializer.Deserialize<ChatMessage>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                catch { continue; }

                if (msg is null) continue;

                if (msg.Role == ChatRole.System) s.SystemRows++;

                var text = msg.Text ?? "";
                if (string.IsNullOrWhiteSpace(text)
                    && !msg.Contents.OfType<FunctionCallContent>().Any()
                    && !msg.Contents.OfType<FunctionResultContent>().Any())
                    s.EmptyRows++;

                if (msg.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(text))
                    s.AssistantTexts.Add(text);

                foreach (var call in msg.Contents.OfType<FunctionCallContent>())
                {
                    if (string.IsNullOrWhiteSpace(call.CallId)) continue;
                    s.RawCallCount++;
                    allCallIds[sid].Add(call.CallId);
                    var occ = callOccurrences[sid];
                    occ[call.CallId] = occ.TryGetValue(call.CallId, out var n) ? n + 1 : 1;
                }

                foreach (var result in msg.Contents.OfType<FunctionResultContent>())
                {
                    if (string.IsNullOrWhiteSpace(result.CallId)) continue;
                    if (!resultIds[sid].Add(result.CallId)) { /* 重复结果不单列，靠 call 重复率反映 */ }
                }

                // 相邻同文：判"每轮 LLM 调用是否重写全量历史"
                var key = (msg.Role.Value, text);
                if (text.Length > 0 && lastText.TryGetValue(sid, out var prevText)
                    && prevText.Role == key.Value && prevText.Text == text)
                    s.AdjacentDuplicateTexts++;
                if (text.Length > 0) lastText[sid] = key;
            }

            foreach (var (sid, s) in BySession)
            {
                s.DistinctCallCount = allCallIds[sid].Count;
                s.DistinctResultCount = resultIds[sid].Count;
                s.DuplicateCallCount = callOccurrences[sid].Values.Where(v => v > 1).Sum(v => (long)(v - 1));
                s.DanglingCallIds = allCallIds[sid].Where(id => !resultIds[sid].Contains(id)).ToList();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WARN] 读库失败：{ex.Message}");
        }

        return BySession;
    }
}

// ── 日志侧 ────────────────────────────────────────────────────────────────
internal static class LogSide
{
    internal sealed class Session
    {
        public string Id = "";
        public long Events, Turns, ToolCallEvents, ToolResultEvents;
        public HashSet<string> Runs = new(StringComparer.Ordinal);
        public HashSet<string> CallIds = new(StringComparer.Ordinal);
        public HashSet<string> ResultIds = new(StringComparer.Ordinal);
        public List<string> TextHeads = [];

        public long CallCount => CallIds.Count;
        public long ResultCount => ResultIds.Count;
        public List<string> DanglingCallIds => CallIds.Where(id => !ResultIds.Contains(id)).ToList();

        /// <summary>
        /// ★ 旧格式：四类事件是 2026-11-14 才补齐的，之前的文件只有 turn/end（没有 kind 字段，
        /// 反序列化默认成 turn/end）。这种文件里**没有 turn/start**，拿它判"配对漂移"是假阳性
        /// ——它压根没打算记工具事件。
        /// </summary>
        public bool IsLegacyFormat => Events > 0 && Turns == 0;

        /// <summary>★ P1（2026-11-15）：<c>&lt;sid&gt;.messages.jsonl</c> 里的消息条数。</summary>
        public long MessageCount;
        /// <summary>schema 3：带 serialized（完整消息原文）的条数。全部带 ⇒ 日志可当回放源。</summary>
        public long ReplayableCount;

        /// <summary>消息文件 session/link 声明的库键（日志自描述的关联键）。</summary>
        public string? MessageLinkDbKey;

        /// <summary>
        /// 旧格式记录条数（原始 JSONL 里没有 <c>kind</c> 字段的行）。混在新格式文件里的
        /// 旧记录会让「配对」少计调用——不是丢失，是那一轮压根没记工具事件。
        /// </summary>
        public long LegacyRecords;

        public static Session Empty(string id) => new() { Id = id };
    }

    public static Dictionary<string, Session> BySession { get; } = new(StringComparer.Ordinal);

    public static Dictionary<string, Session> Load(string logsDir)
    {
        if (!Directory.Exists(logsDir)) return BySession;

        foreach (var file in Directory.EnumerateFiles(logsDir, "*.jsonl"))
        {
            // ★ P1 之后同目录多了 <sid>.messages.jsonl（正文文件），它不是「会话」，
            //   否则会多出一个叫 "xxx.messages" 的幽灵会话（实测踩过）。
            if (file.EndsWith(".messages.jsonl", StringComparison.OrdinalIgnoreCase)) continue;

            var sid = Path.GetFileNameWithoutExtension(file);
            var s = new Session { Id = sid };

            List<AgentTurnRecord> events;
            try { events = AgentSessionLog.ReadEvents(sid, logsDir); }
            catch { continue; }

            // 旧格式行数：直接看原始行有没有 kind 字段（反序列化后 turn/end 是默认值，分辨不出）
            try
            {
                foreach (var line in File.ReadLines(file))
                    if (line.Length > 0 && !line.Contains("\"kind\"", StringComparison.Ordinal))
                        s.LegacyRecords++;
            }
            catch { /* 统计失败不影响主流程 */ }

            foreach (var e in events)
            {
                s.Events++;
                if (!string.IsNullOrEmpty(e.RunId)) s.Runs.Add(e.RunId!);
                switch (e.Kind)
                {
                    case AgentLogKind.TurnStart: s.Turns++; break;
                    case AgentLogKind.ToolCall:
                        s.ToolCallEvents++;
                        if (!string.IsNullOrWhiteSpace(e.CallId)) s.CallIds.Add(e.CallId!);
                        break;
                    case AgentLogKind.ToolResult:
                        s.ToolResultEvents++;
                        if (!string.IsNullOrWhiteSpace(e.CallId)) s.ResultIds.Add(e.CallId!);
                        break;
                    case AgentLogKind.TurnEnd:
                        if (!string.IsNullOrWhiteSpace(e.TextHead)) s.TextHeads.Add(e.TextHead!);
                        break;
                }
            }

            // ★ P1：正文文件（独立于结局日志）。没有就是还没跑过新版本，不算错误。
            try
            {
                var msgs = AgentSessionLog.ReadMessages(sid, logsDir);
                s.MessageCount = msgs.Count(r => r.Kind == AgentLogKind.Message);
                // ★ 回放资格（schema 3）：**每条**都带 serialized 才能整体当回放源；
                //   只要有一条缺，就仍然落回向量库（混读会造出配对断裂的 transcript）
                s.ReplayableCount = msgs.Count(r => r.Kind == AgentLogKind.Message
                    && !string.IsNullOrWhiteSpace(r.Serialized));
                s.MessageLinkDbKey = msgs.FirstOrDefault(r => r.Kind == AgentLogKind.SessionLink)?.DbKey;
            }
            catch { /* 正文缺失不影响事件侧判定 */ }

            BySession[sid] = s;
        }

        return BySession;
    }
}
