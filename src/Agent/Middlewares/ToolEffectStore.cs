using Core.Helpers;
using System.Collections.Concurrent;
using System.Text;
using Core.Services;

namespace Agent.Middlewares;

/// <summary>一次工具调用在账本里的快照。</summary>
public sealed record ToolEffectEntry(
    string CallId,
    string Tool,
    string ArgsHash,
    DateTime IntentAt,
    bool HasOutcome,
    bool Executed,
    bool Ok,
    string Result,
    DateTime? OutcomeAt);

/// <summary>
/// 副作用工具的**幂等账本**（2026-11-17，审计 P0-1）。
///
/// <para><b>它解决的具体问题</b>：<c>ToolEffectLedger</c> 只在崩溃恢复时说一句
/// "有副作用就别盲目重放"——那是**劝**，不是**防**。模型核实不了，就只剩两种坏选择：
/// 不重试（任务卡住）或重试（文件写两遍、消息发两次、部署跑两遍）。
/// 这里给每次调用记一本可回放的流水：<b>执行前记 intent，执行后记 outcome</b>。</para>
///
/// <para><b>键怎么定</b>：<c>会话 id + callId</c>。callId 由模型/框架给出，
/// 崩溃重放读的是同一条日志 ⇒ callId 相同 ⇒ 命中同一条账 ⇒ **回放当时的结果，不重跑**。
/// 模型主动换个新 call 再调一次是新意图，账本不拦（那是它的权利）。</para>
///
/// <para><b>为什么是追加写 + 后写覆盖前写</b>：一次写入要么完整要么不写（整行追加），
/// 读的时候按 callId 取最后一条即"最终状态"。这比"读改写整份 JSON"安全得多——
/// 后者半截文件就是静默清空（本项目已经栽过一次）。</para>
///
/// <para><b>三种命中</b>：
/// ① 有 outcome 且执行过 ⇒ 回放结果（幂等）；
/// ② 有 outcome 但没执行（用户没批/被拦） ⇒ 如实说明，让他重新发起；
/// ③ 只有 intent ⇒ **状态未知**（崩在"副作用已发生、结果未落盘"那一刻）⇒
///    既不能重放也不能重跑，指令是"先去核实"。</para>
/// </summary>
public static class ToolEffectStore
{
    /// <summary>保留天数：够排查当天的崩溃重放，又不至于把日志目录塞满。</summary>
    public const int RetentionDays = 7;

    /// <summary>单条结果最多存这么多字符，超了截断并标注（回放时够用，不撑爆磁盘）。</summary>
    public const int MaxStoredResultChars = 64_000;

    private static readonly ConcurrentDictionary<string, SessionLedger> Cache = new(StringComparer.Ordinal);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static int _cleaned;

    public static string Root => Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "effects");

    /// <summary>会话 id 归一（空 ⇒ 全局槽，与 <c>AgentPlanMode</c> 同口径）。</summary>
    public static string SessionKey(string? sessionId)
    {
        var raw = (sessionId ?? "").Trim();
        return raw.Length == 0 ? "__global__" : raw;
    }

    public static string PathOf(string? sessionId) =>
        Path.Combine(Root, SafeName(SessionKey(sessionId)) + ".jsonl");

    /// <summary>查这次调用是否已经发生过（返回 null = 头一次见）。</summary>
    public static ToolEffectEntry? Lookup(string? sessionId, string? callId)
    {
        if (string.IsNullOrWhiteSpace(callId)) return null;

        var ledger = LedgerOf(sessionId);
        return ledger.TryGet(callId.Trim(), out var entry) ? entry : null;
    }

    /// <summary>执行前记账。返回 false 表示这条没写进去（磁盘问题等），调用方仍可继续执行。</summary>
    public static bool RecordIntent(string? sessionId, string? callId, string tool, string argsHash)
    {
        if (string.IsNullOrWhiteSpace(callId)) return false;

        try
        {
            var entry = new ToolEffectEntry(
                callId.Trim(), tool ?? "", argsHash ?? "",
                DateTime.Now, HasOutcome: false, Executed: false, Ok: false, Result: "",
                OutcomeAt: null);

            LedgerOf(sessionId).Put(entry);
            Append(sessionId,
                $$"""{"e":"intent","k":{{J(callId)}},"t":{{J(tool)}},"a":{{J(argsHash)}},"at":"{{entry.IntentAt:O}}"}""");
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>执行后记账。**必须在拿到结果的那一刻就写**，否则崩溃窗口依然存在。</summary>
    public static bool RecordOutcome(
        string? sessionId, string? callId, string tool, string argsHash,
        bool executed, bool ok, string? result)
    {
        if (string.IsNullOrWhiteSpace(callId)) return false;

        try
        {
            string stored = Cap(result ?? "");
            var now = DateTime.Now;

            LedgerOf(sessionId).Put(new ToolEffectEntry(
                callId.Trim(), tool ?? "", argsHash ?? "",
                now, HasOutcome: true, Executed: executed, Ok: ok, Result: stored,
                OutcomeAt: now));

            Append(sessionId,
                $$"""{"e":"outcome","k":{{J(callId)}},"t":{{J(tool)}},"a":{{J(argsHash)}},"x":{{(executed ? "true" : "false")}},"ok":{{(ok ? "true" : "false")}},"r":{{J(stored)}},"at":"{{now:O}}"}""");
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 崩溃恢复时的回放文案：上一次这条调用**到底做了什么**，用真实结果告诉模型，
    /// 而不是继续让它"状态未知、自己看着办"。
    /// <para>三种措辞必须分开 —— 把"已经做过"说成"做成功了"、把"没执行"说成"失败了"，
    /// 都会让模型接着做错事。</para>
    /// </summary>
    public static string RecoveredText(ToolEffectEntry entry)
    {
        if (!entry.Executed)
        {
            return "[已恢复] 上次这条调用**没有执行**（用户未批准或被规则拦下）。\n"
                 + "需要执行请重新发起，让用户重新确认一次；不要声明已完成。\n"
                 + (string.IsNullOrWhiteSpace(entry.Result) ? "" : "当时返回：" + entry.Result);
        }

        if (entry.Ok)
        {
            return "[已恢复] 上次这条调用**已经执行完成**，下面是当时的真实结果。\n"
                 + "**不要重复执行**，直接用它继续往下走：\n" + entry.Result;
        }

        return "[已恢复] 上次这条调用**执行失败**：\n" + entry.Result + "\n"
             + "要重试前先确认上次没留下副作用（读文件 / 查列表 / 看进程），再重新调用。";
    }

    /// <summary>同 <see cref="RecoveredText"/>（保留旧名，测试与调用方都在用）。</summary>
    public static string ReplayText(ToolEffectEntry entry) => RecoveredText(entry);

    /// <summary>
    /// 只有 intent 没有 outcome：崩在"副作用已发生、结果未落盘"那一刻。
    /// <para>此时**既不能回放也不能重跑**，唯一正确的指令是"先去核实"。</para>
    /// </summary>
    public static string UnknownStateText(string tool)
        => $"""
           [状态未知] `{tool}` 上一次已经开始执行，但结果没有落盘（进程在中间退出）。
           不要直接重放——有副作用的操作会做第二遍。
           先核实（读文件 / 查列表 / 看进程或日志）：
           - 已生效 ⇒ 直接沿用现有结果继续，不要再调用一次；
           - 未生效 ⇒ 可以重新调用。
           """;

    /// <summary>参数指纹（用于发现"同一 callId 换了参数"这种异常）。</summary>
    public static string ArgsHash(string? argsJson)
    {
        string s = (argsJson ?? "").Trim();
        uint hash = 2166136261;
        foreach (char c in s)
        {
            hash ^= c;
            hash *= 16777619;
        }
        return hash.ToString("x8");
    }

    /// <summary>测试用：清掉内存缓存（不删文件）。</summary>
    public static void ResetCacheForTests()
    {
        Cache.Clear();
        Interlocked.Exchange(ref _cleaned, 0);
    }

    // ── 内部 ─────────────────────────────────────────────────────

    private sealed class SessionLedger
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, ToolEffectEntry> _entries = new(StringComparer.Ordinal);
        private bool _loaded;

        public bool TryGet(string callId, out ToolEffectEntry entry)
        {
            EnsureLoaded();
            lock (_gate) return _entries.TryGetValue(callId, out entry!);
        }

        public void Put(ToolEffectEntry entry)
        {
            EnsureLoaded();
            lock (_gate)
            {
                // intent 与 outcome 分开存：outcome 到达后要保留最初的 intent 时间
                if (_entries.TryGetValue(entry.CallId, out var old) && entry.HasOutcome && old is not null)
                {
                    _entries[entry.CallId] = entry with { IntentAt = old.IntentAt };
                }
                else
                {
                    _entries[entry.CallId] = entry;
                }
            }
        }

        public void EnsureLoaded()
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
                        if (Parse(line) is { } e) _entries[e.CallId] = e;
                    }
                }
                catch
                {
                    // 账本坏了只影响"能不能回放"，绝不能让工具调用本身失败
                }
            }
        }

        public string CurrentPath { get; init; } = "";
    }

    private static SessionLedger LedgerOf(string? sessionId)
    {
        CleanupOnce();

        string key = SessionKey(sessionId);
        return Cache.GetOrAdd(key, k => new SessionLedger { CurrentPath = Path.Combine(Root, SafeName(k) + ".jsonl") });
    }

    private static ToolEffectEntry? Parse(string line)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            var root = doc.RootElement;

            string k = Str(root, "k");
            if (k.Length == 0) return null;

            bool isOutcome = Str(root, "e") == "outcome";
            string at = Str(root, "at");

            return new ToolEffectEntry(
                k,
                Str(root, "t"),
                Str(root, "a"),
                DateTime.TryParse(at, out var iat) ? iat : DateTime.MinValue,
                HasOutcome: isOutcome,
                Executed: isOutcome && Bool(root, "x"),
                Ok: isOutcome && Bool(root, "ok"),
                Result: Str(root, "r"),
                OutcomeAt: isOutcome && DateTime.TryParse(at, out var oat) ? oat : null);
        }
        catch
        {
            return null;
        }
    }

    private static void Append(string? sessionId, string line)
    {
        string path = PathOf(sessionId);
        Directory.CreateDirectory(Root);

        // 追加 + 刷到磁盘：崩溃后能读到"已经执行过"这条，才谈得上不重复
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

    private static string Cap(string s)
        => s.Length <= MaxStoredResultChars
            ? s
            : s[..MaxStoredResultChars] + $"\n…（结果过长，账本只存前 {MaxStoredResultChars} 字符；完整内容在 logs/toolout）";

    private static string J(string? s)
        => System.Text.Json.JsonSerializer.Serialize(s ?? "");

    private static string Str(System.Text.Json.JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    private static bool Bool(System.Text.Json.JsonElement e, string name)
        => e.TryGetProperty(name, out var v)
           && (v.ValueKind == System.Text.Json.JsonValueKind.True
               || (v.ValueKind == System.Text.Json.JsonValueKind.String
                   && bool.TryParse(v.GetString(), out var b) && b));

    private static string SafeName(string s)
    {
        var chars = s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray();
        var name = new string(chars);
        return name.Length == 0 ? "__global__" : name;
    }
}
