using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Services;

namespace Agent.Services;

/// <summary>
/// 一次派发的记账行（2026-12-11，借鉴 rstack agent-lead 的台账口径）。
///
/// <para><b>为什么按"任务"而不是按"轮次"</b>：一个需求返工三次，按轮次记会变成
/// 「三个一次通过」——这是 rstack DESIGN.md 里点名过的坑。这里 <see cref="TaskId"/>
/// 就是一次派发的主键，返工要靠父 agent 后续用 <c>Note</c> 补 <see cref="Cause"/>。</para>
/// </summary>
public sealed record DelegationRecord
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "turn";
    [JsonPropertyName("taskId")] public string TaskId { get; init; } = "";
    [JsonPropertyName("parent")] public string ParentKey { get; init; } = "";
    [JsonPropertyName("child")] public string ChildKey { get; init; } = "";
    [JsonPropertyName("childName")] public string ChildName { get; init; } = "";
    [JsonPropertyName("at")] public DateTimeOffset At { get; init; }
    [JsonPropertyName("sec")] public double Seconds { get; init; }

    /// <summary>终态：succeeded / failed / timedout / cancelled。</summary>
    [JsonPropertyName("state")] public string State { get; init; } = "";

    /// <summary>结论：pass / fail / unknown（取消与超时算 unknown —— 那不是"它做错了"）。</summary>
    [JsonPropertyName("verdict")] public string Verdict { get; init; } = "unknown";

    /// <summary>工作区改动文件数（非 git 工作区为 0）。</summary>
    [JsonPropertyName("changed")] public int ChangedFiles { get; init; }

    [JsonPropertyName("headMoved")] public bool HeadMoved { get; init; }

    [JsonPropertyName("preview")] public string Preview { get; init; } = "";

    /// <summary>
    /// 完整任务契约（脱敏后，2026-12-11）：生成回放题的题面来源。
    /// <para><b>为什么不能用 Preview</b>：<c>SubAgentTools.Preview</c> 只留 60 字符给 UI 显示，
    /// 拿它当回放题会生成"读一下这个文…"这种没法重跑的残题。这里存脱敏后截断到
    /// <see cref="MaxBriefChars"/> 的全文，足够还原任务。</para>
    /// <para><b>为什么存脱敏后的</b>：台账是落盘流水，回放题会交给模型重跑 —— 两边都不能带 PII。
    /// 复用 <c>PiiRedactor.Redact</c>，与发往模型的消息同一套口径。</para>
    /// </summary>
    [JsonPropertyName("brief")] public string Brief { get; init; } = "";

    /// <summary>题面上限：够还原任务，又不让一条台账行撑爆（JSONL 坏一行只丢一行）。</summary>
    public const int MaxBriefChars = 2000;

    /// <summary>
    /// 失败原因分类（人工/父 agent 补记，可为空）：
    /// <c>brief</c> 契约没写清 / <c>env</c> 环境 / <c>capability</c> 能力不够 / <c>right_stop</c> 该停。
    /// </summary>
    [JsonPropertyName("cause")] public string? Cause { get; init; }

    /// <summary>
    /// 契约缺口（补记）：<c>scope</c> / <c>undecided</c> / <c>fact</c> / <c>external</c> / <c>conflict</c>。
    /// </summary>
    [JsonPropertyName("gap")] public string? Gap { get; init; }
}

/// <summary>按子代理 / 按原因聚合的统计。</summary>
public sealed record DelegationStats(
    int Total,
    int Pass,
    int Fail,
    int Unknown,
    double AvgSeconds,
    IReadOnlyDictionary<string, int> ByChild,
    IReadOnlyDictionary<string, int> ByCause)
{
    /// <summary>通过率。只统计 pass+fail（unknown 不参与 —— 取消不是质量信号）。</summary>
    public double PassRate => Pass + Fail == 0 ? 0 : Pass / (double)(Pass + Fail);
}

/// <summary>
/// 派发台账（2026-12-11）。
///
/// <para><b>它回答什么问题</b>：「这个月派了多少次、通过率多少、哪个子代理最不靠谱、
/// 失败里有多少是契约没写清」。没有这张表，这些问题只能翻聊天记录猜。</para>
///
/// <para><b>为什么是 JSONL 而不是数据库</b>：追加写、可 grep、坏了只丢一行。
/// 台账是"只增不改"的流水，正好适合这种形态。</para>
///
/// <para><b>补记（Note）为什么也追加一行</b>：JSONL 改不动中间行。用
/// <c>kind=note</c> 的事件追加，读取时按 taskId 合并（后写覆盖）—— 这是事件溯源，
/// 比"读全文-改一行-重写全文"安全得多（重写时进程崩就丢整本账）。</para>
/// </summary>
public sealed class DelegationLedger
{
    private static readonly Lazy<DelegationLedger> LazyShared = new(() =>
        new DelegationLedger(Path.Combine(DataRoot.Resolve(), "logs", "delegation-ledger.jsonl")));

    /// <summary>宿主共用的实例（路径落在数据根 logs 下，已在数据根白名单里）。</summary>
    public static DelegationLedger Shared => LazyShared.Value;

    private readonly object _gate = new();
    private readonly string? _path;

    /// <param name="path">JSONL 路径；null = 纯内存（单测用）。</param>
    public DelegationLedger(string? path)
    {
        _path = path;
    }

    /// <summary>记一次派发。</summary>
    public void Record(DelegationRecord record)
    {
        lock (_gate) Append(record);
    }

    /// <summary>补记结论与缺口（父 agent 复核后调）。</summary>
    public void Note(string taskId, string? cause = null, string? gap = null)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        if (cause is null && gap is null) return;

        lock (_gate)
        {
            Append(new DelegationRecord
            {
                Kind = "note",
                TaskId = taskId,
                At = DateTimeOffset.Now,
                Cause = cause,
                Gap = gap,
            });
        }
    }

    /// <summary>读最近若干条（新的在后，与流水一致）。</summary>
    public IReadOnlyList<DelegationRecord> Read(int take = 200)
    {
        var all = LoadAll();
        return all.Count <= take ? all : all.Skip(all.Count - take).ToList();
    }

    /// <summary>统计（默认全部；给 <paramref name="since"/> 就只看那之后）。</summary>
    public DelegationStats Stats(DateTimeOffset? since = null)
    {
        var turns = LoadAll().Where(r => r.Kind == "turn");
        if (since is { } from) turns = turns.Where(r => r.At >= from);

        var list = turns.ToList();
        if (list.Count == 0)
            return new DelegationStats(0, 0, 0, 0, 0,
                new Dictionary<string, int>(), new Dictionary<string, int>());

        var pass = list.Count(r => r.Verdict == "pass");
        var fail = list.Count(r => r.Verdict == "fail");
        var unknown = list.Count - pass - fail;

        var byChild = list
            .GroupBy(r => string.IsNullOrEmpty(r.ChildKey) ? "(未知)" : r.ChildKey)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var byCause = list
            .Where(r => !string.IsNullOrWhiteSpace(r.Cause))
            .GroupBy(r => r.Cause!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        return new DelegationStats(
            Total: list.Count,
            Pass: pass,
            Fail: fail,
            Unknown: unknown,
            AvgSeconds: list.Average(r => r.Seconds),
            ByChild: byChild,
            ByCause: byCause);
    }

    /// <summary>读全部并合并补记（同 taskId 的 note 覆盖 turn 的 cause/gap）。</summary>
    private List<DelegationRecord> LoadAll()
    {
        // ★ 合并逻辑对内存/文件两种模式必须一致 —— 否则单测（内存）会漏掉
        //   "note 凭空造出一条派发"这类 bug，而它在线上（文件）却真的会发生。
        var turns = new List<DelegationRecord>();
        var notes = new Dictionary<string, (string? Cause, string? Gap)>(StringComparer.Ordinal);

        foreach (var r in ReadRaw())
        {
            if (r.Kind == "note")
            {
                notes[r.TaskId] = (r.Cause, r.Gap);
                continue;
            }
            turns.Add(r);
        }

        if (notes.Count > 0)
        {
            turns = turns.Select(t => notes.TryGetValue(t.TaskId, out var n)
                ? t with { Cause = n.Cause ?? t.Cause, Gap = n.Gap ?? t.Gap }
                : t).ToList();
        }

        return turns;
    }

    /// <summary>取原始流水（未合并补记）；坏行在文件模式下跳过。</summary>
    private IEnumerable<DelegationRecord> ReadRaw()
    {
        if (_path is null) return _memory.ToList();

        var list = new List<DelegationRecord>();
        try
        {
            if (!File.Exists(_path)) return list;

            foreach (var line in File.ReadLines(_path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                DelegationRecord? r;
                try { r = JsonSerializer.Deserialize<DelegationRecord>(line); }
                catch { continue; }        // 坏行跳过：一本账里坏一行不该让统计全废

                if (r is not null) list.Add(r);
            }
        }
        catch
        {
            // 读到一半出错：返回已读到的，不整本作废
        }
        return list;
    }

    /// <summary>纯内存模式下没有文件，用这个列表兜住（测试用）。</summary>
    private readonly List<DelegationRecord> _memory = new();

    private void Append(DelegationRecord record)
    {
        if (_path is null)
        {
            _memory.Add(record);
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(_path, JsonSerializer.Serialize(record) + Environment.NewLine);
        }
        catch
        {
            // 记账失败不能影响派发本身
        }
    }
}
