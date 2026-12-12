using Core.Helpers;
using System.Collections.Concurrent;
using System.Text;

namespace Agent.Middlewares;

/// <summary>一条死信:一次"值得重来,但这次不该再试"的工具调用.</summary>
public sealed record DeadLetterEntry(
    string Id,
    string SessionId,
    string Tool,
    string ArgsHash,
    string Args,
    int Attempts,
    string Code,
    string Error,
    DateTime FirstAt,
    DateTime LastAt,
    bool Resolved);

/// <summary>
/// **死信队列**(2026-11-17,审计 P0-1 第二阶段:DLQ + 指数退避).
///
/// <para><b>它解决的具体问题</b>:工具失败从来不会"消失",但会**失去上下文**——
/// 退避完仍失败的只读调用,以及不敢自动重试的副作用调用(超时最典型:命令可能已经跑了),
/// 旧实现只在当轮把一句话回给模型.一旦这一轮结束(用户走开,上下文被压缩,进程重启),
/// "有件事没干成"就没有任何人知道.用户看到的是"它好像忘了".</para>
///
/// <para><b>为什么是队列而不是"自动重投"</b>:这是本项目已经付过学费的一条判据——
/// 静默重放(模型以为干了,其实没干,或者反过来干了两遍)比失败本身更难发现.
/// 所以死信只做三件事:<b>记下来,能被查到,能在同一调用后来成功时自动销账</b>.
/// 真正的"重投"由模型拿着这里的参数重新发起,仍然过一次审批——副作用依旧要人点头.</para>
///
/// <para><b>自动销账</b>:同一工具 + 同一参数(<see cref="ToolEffectStore.ArgsHash"/>)后来成功了,
/// 说明这件事已经办成 ⇒ 老死信自动置为 resolved.这比让模型手工 dismiss 可靠:
/// 它会忘记,而成功的调用不会.</para>
///
/// <para><b>为什么追加写</b>:与副作用账本同一套路(整行追加 + 读时折叠最后状态).
/// 半截 JSON 覆盖整份文件的教训已经有过一次,这里不重复.</para>
/// </summary>
public static class DeadLetterStore
{
    /// <summary>保留天数.死信是"待办",不是审计档案——过期还没人管,说明它也不重要.</summary>
    public const int RetentionDays = 7;

    /// <summary>参数最多存这么多字符(重投只要参数,不需要整份结果).</summary>
    public const int MaxStoredArgsChars = 4_000;

    /// <summary>单个会话最多保留多少条打开的(防止一个坏循环把列表刷成几百条).</summary>
    public const int MaxOpenPerSession = 50;

    private static readonly ConcurrentDictionary<string, SessionDeadLetters> Cache = new(StringComparer.Ordinal);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static int _cleaned;

    public static string Root => Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "deadletters");

    /// <summary>与副作用账本同口径:空会话进全局槽,不另造一套命名.</summary>
    public static string SessionKey(string? sessionId) => ToolEffectStore.SessionKey(sessionId);

    public static string PathOf(string? sessionId) =>
        Path.Combine(Root, SafeName(SessionKey(sessionId)) + ".jsonl");

    /// <summary>死信编号:同一工具 + 同一参数恒得同一个 id(重复失败只会累加次数,不会刷屏).</summary>
    public static string IdFor(string tool, string argsHash)
        => "dl-" + Fnv1a((tool ?? "") + "|" + (argsHash ?? "")).ToString("x8");

    /// <summary>
    /// 记一条死信.<paramref name="attempts"/> 是**本次一共试了几次**(1 = 没试过重试).
    /// 返回 null 表示没写进去(磁盘问题),调用方仍应把失败照常回给模型.
    /// </summary>
    public static DeadLetterEntry? Record(
        string? sessionId, string tool, string argsHash, string? argsJson,
        int attempts, string code, string? error)
    {
        try
        {
            string id = IdFor(tool, argsHash);
            var now = DateTime.Now;
            string storedArgs = Cap(argsJson ?? "");

            var ledger = LedgerOf(sessionId);
            var existing = ledger.TryGet(id);

            var entry = new DeadLetterEntry(
                id, SessionKey(sessionId), tool ?? "", argsHash ?? "", storedArgs,
                Math.Max(attempts, existing?.Attempts ?? 0),
                code ?? "", Cap(error ?? ""),
                existing?.FirstAt ?? now, now,
                Resolved: false);

            ledger.Put(entry);

            Append(sessionId,
                $$"""{"e":"dead","id":{{J(id)}},"t":{{J(tool)}},"a":{{J(argsHash)}},"args":{{J(storedArgs)}},"n":{{entry.Attempts}},"c":{{J(code)}},"m":{{J(entry.Error)}},"at":"{{now:O}}"}""");

            return entry;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 同一工具 + 同一参数后来成功了 ⇒ 销账.返回 true 表示确实关掉了一条(调用方据此打日志).
    /// </summary>
    public static bool TryResolve(string? sessionId, string tool, string argsHash)
    {
        try
        {
            string id = IdFor(tool, argsHash);
            var ledger = LedgerOf(sessionId);
            if (ledger.TryGet(id) is not { Resolved: false } old) return false;

            ledger.Put(old with { Resolved = true, LastAt = DateTime.Now });
            Append(sessionId, $$"""{"e":"resolved","id":{{J(id)}},"at":"{{DateTime.Now:O}}"}""");
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>未销账的死信(新的在前).<paramref name="max"/> 是硬上限——列表要进上下文,不能无限长.</summary>
    public static IReadOnlyList<DeadLetterEntry> ListOpen(string? sessionId, int max = 10)
    {
        try
        {
            return LedgerOf(sessionId).Snapshot()
                .Where(e => !e.Resolved)
                .OrderByDescending(e => e.LastAt)
                .Take(Math.Max(1, max))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>未销账条数(给"有事没干成"这类一句话提示用).</summary>
    public static int OpenCount(string? sessionId)
    {
        try { return LedgerOf(sessionId).Snapshot().Count(e => !e.Resolved); }
        catch { return 0; }
    }

    /// <summary>测试用:清掉内存缓存(不删文件).</summary>
    public static void ResetCacheForTests()
    {
        Cache.Clear();
        Interlocked.Exchange(ref _cleaned, 0);
    }

    // ── 内部 ─────────────────────────────────────────────────────

    private sealed class SessionDeadLetters
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, DeadLetterEntry> _entries = new(StringComparer.Ordinal);
        private bool _loaded;

        public DeadLetterEntry? TryGet(string id)
        {
            EnsureLoaded();
            lock (_gate) return _entries.TryGetValue(id, out var e) ? e : null;
        }

        public void Put(DeadLetterEntry entry)
        {
            EnsureLoaded();
            lock (_gate)
            {
                _entries[entry.Id] = entry;

                // 上限控制在**打开的**那一批:按最后时间留最新的 N 条,老的直接丢掉.
                // 不这么做的话,一个反复失败的循环会把列表刷成几百条,模型读到的前 10 条全是垃圾.
                var open = _entries.Values.Where(e => !e.Resolved).ToList();
                if (open.Count > MaxOpenPerSession)
                {
                    foreach (var stale in open.OrderByDescending(e => e.LastAt).Skip(MaxOpenPerSession))
                        _entries.Remove(stale.Id);
                }
            }
        }

        public List<DeadLetterEntry> Snapshot()
        {
            EnsureLoaded();
            lock (_gate) return _entries.Values.ToList();
        }

        private void EnsureLoaded()
        {
            lock (_gate)
            {
                if (_loaded) return;
                _loaded = true;

                string path = CurrentPath;
                if (!File.Exists(path)) return;

                try
                {
                    foreach (var line in File.ReadLines(path))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        Fold(line);
                    }
                }
                catch
                {
                    // 死信文件坏了只影响"能不能看到失败记录",绝不能让工具调用本身失败
                }
            }
        }

        private void Fold(string line)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                var root = doc.RootElement;

                string kind = Str(root, "e");
                string id = Str(root, "id");
                if (id.Length == 0) return;

                if (kind == "resolved")
                {
                    if (_entries.TryGetValue(id, out var old))
                        _entries[id] = old with { Resolved = true };
                    return;
                }

                var at = DateTime.TryParse(Str(root, "at"), out var parsed) ? parsed : DateTime.MinValue;
                _entries[id] = new DeadLetterEntry(
                    id, SessionKeyFromPath, Str(root, "t"), Str(root, "a"), Str(root, "args"),
                    Int(root, "n"), Str(root, "c"), Str(root, "m"),
                    at, at, Resolved: false);
            }
            catch
            {
                // 单行坏了跳过:死信是辅助记录,不值得为一行坏数据丢掉整份
            }
        }

        public string CurrentPath { get; init; } = "";
        public string SessionKeyFromPath { get; init; } = "__global__";
    }

    private static SessionDeadLetters LedgerOf(string? sessionId)
    {
        CleanupOnce();

        string key = SessionKey(sessionId);
        return Cache.GetOrAdd(key, k => new SessionDeadLetters
        {
            CurrentPath = Path.Combine(Root, SafeName(k) + ".jsonl"),
            SessionKeyFromPath = k,
        });
    }

    private static void Append(string? sessionId, string line)
    {
        string path = PathOf(sessionId);
        Directory.CreateDirectory(Root);

        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        using var writer = new StreamWriter(fs, Utf8NoBom);
        writer.WriteLine(line);
        writer.Flush();
        fs.Flush(flushToDisk: true);
    }

    private static void CleanupOnce()
    {
        if (Interlocked.Exchange(ref _cleaned, 1) == 1) return;

        try
        {
            if (!Directory.Exists(Root)) return;

            var deadline = DateTime.Now.AddDays(-RetentionDays);
            foreach (var file in Directory.GetFiles(Root, "*.jsonl"))
            {
                try { if (File.GetLastWriteTime(file) < deadline) File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private static uint Fnv1a(string s)
    {
        uint hash = 2166136261;
        foreach (char c in s) { hash ^= c; hash *= 16777619; }
        return hash;
    }

    private static string Cap(string s)
        => s.Length <= MaxStoredArgsChars ? s : s[..MaxStoredArgsChars] + "\n…(已截断)";

    private static string J(string? s) => System.Text.Json.JsonSerializer.Serialize(s ?? "");

    private static string Str(System.Text.Json.JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    private static int Int(System.Text.Json.JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number
           && v.TryGetInt32(out var i) ? i : 0;

    private static string SafeName(string s)
    {
        var chars = s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray();
        var name = new string(chars);
        return name.Length == 0 ? "__global__" : name;
    }
}
