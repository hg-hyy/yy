using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Services;

namespace Agent.Eval;

/// <summary>
/// 回放题的存储与生成（2026-12-11，第 5 项）。
///
/// <para><b>从台账失败生成题</b>：只取 <c>verdict=fail</c> 且有 cause、有完整 Brief 的记录。
/// 没有题面的旧记录跳过——拿 60 字符 Preview 顶替等于生成残题，比没有题更糟。</para>
///
/// <para><b>为什么按 taskId 去重</b>：一次失败派发就是一道题。同一个任务返工失败三次会记三行，
/// 但那是三道不同的题（cause 可能不同）还是一道题的三次发作？这里按 taskId 去重——
/// 保留首次，因为返工的题面相同，重跑一次足够判定"这类任务现在能不能做成"。</para>
///
/// <para><b>为什么用单文件 + 原子写</b>：题量小（失败才生成），单文件好读好 grep；
/// tmp+Move 保证写到一半崩不会留下半截 JSON 让所有题读不出来。</para>
/// </summary>
public sealed class ReplayCaseStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly object Gate = new();

    /// <summary>数据根下的回放题文件（与 eval/cases 平级，天然在数据根白名单内）。</summary>
    public static string FilePath => Path.Combine(Core.Services.DataRoot.Resolve(), "eval", "replays", "replay-cases.json");

    /// <summary>测试用：把文件指向临时路径。</summary>
    public static string? PathOverride { get; set; }

    private static string ResolvePath() => PathOverride ?? FilePath;

    /// <summary>读所有题（不存在/坏文件返回空表，不让评测起不来）。</summary>
    public List<ReplayCase> Load()
    {
        lock (Gate)
        {
            var path = ResolvePath();
            if (!File.Exists(path)) return [];
            try
            {
                return JsonSerializer.Deserialize<List<ReplayCase>>(File.ReadAllText(path), Options) ?? [];
            }
            catch { return []; }
        }
    }

    /// <summary>整体保存（原子写）。</summary>
    public void Save(IReadOnlyList<ReplayCase> cases)
    {
        lock (Gate)
        {
            var path = ResolvePath();
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(cases, Options), new System.Text.UTF8Encoding(false));
                File.Move(tmp, path, overwrite: true);
            }
            catch { /* 写失败不能影响调用方 */ }
        }
    }

    /// <summary>
    /// 从台账失败记录生成回放题，返回新增的题（已存在的 taskId 跳过）。
    /// <paramref name="force"/> 为 true 时用新题覆盖同 taskId 的旧题（题面被修过时用）。
    /// </summary>
    public List<ReplayCase> GenerateFrom(DelegationLedger ledger, bool force = false)
    {
        var existing = Load();
        var byTask = new Dictionary<string, ReplayCase>(StringComparer.Ordinal);
        foreach (var c in existing)
            if (!string.IsNullOrWhiteSpace(c.TaskId)) byTask[c.TaskId] = c;

        var added = new List<ReplayCase>();
        foreach (var r in ledger.Read(take: 1000))
        {
            if (r.Kind != "turn") continue;
            if (!string.Equals(r.Verdict, "fail", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrWhiteSpace(r.Cause)) continue;
            if (string.IsNullOrWhiteSpace(r.Brief)) continue;       // 旧记录没题面：跳过
            if (string.IsNullOrWhiteSpace(r.TaskId)) continue;

            if (byTask.ContainsKey(r.TaskId) && !force) continue;

            var rc = new ReplayCase
            {
                Id = "R-" + StableId(r.TaskId),
                TaskId = r.TaskId,
                Prompt = r.Brief,
                Cause = r.Cause,
                Gap = r.Gap,
                Child = r.ChildKey,
                At = r.At,
                Origin = $"派发失败（{r.State}）· 原因 {r.Cause}"
                         + (string.IsNullOrWhiteSpace(r.Gap) ? "" : $" · 缺口 {r.Gap}"),
            };
            byTask[r.TaskId] = rc;
            added.Add(rc);
        }

        if (added.Count > 0) Save(byTask.Values.OrderBy(c => c.At).ToList());
        return added;
    }

    /// <summary>taskId 可能含路径/空格，取稳定短哈希当题号后缀（同一 id 每次生成同一题号）。</summary>
    private static string StableId(string taskId)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(taskId));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }
}
