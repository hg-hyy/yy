using System.Globalization;
using Core.Services;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Helpers;
using Core.Models;

namespace Agent.Services;

/// <summary>一次请求的预算观测（从 <c>logs/ContextBudget/yyyyMMdd.log</c> 的一行解析出来）。</summary>
/// <param name="Model">哪一行属于哪个模型（2026-12-02 起日志才带 <c>model=</c>；老行没有 ⇒ null）。</param>
/// <param name="IsRotation">这一行是"提前轮换发生了一次"（<c>ROTATE</c>）。</param>
/// <param name="TurnsDropped">这次轮换转存了几轮（只有 ROTATE 行有）。</param>
/// <param name="Trimmed">提前轮换之后**仍然**撞墙（<c>trim=1</c>）。</param>
public sealed record BudgetObservation(string? Model, bool IsRotation, int TurnsDropped, bool Trimmed);

/// <summary>某个模型在观测窗口内的统计量。</summary>
public sealed record RotationStats(int Fetches, int Rotations, int Trimmed, int TotalTurnsDropped)
{
    /// <summary>每 100 次请求轮换几次（轮换太频繁 = 阈值偏低）。</summary>
    public double RotationRate => Fetches <= 0 ? 0 : (double)Rotations / Fetches;

    /// <summary>还有多少比例的请求在"轮换之后仍然撞墙"（太高 = 阈值偏高）。</summary>
    public double HardTrimRate => Fetches <= 0 ? 0 : (double)Trimmed / Fetches;
}

/// <summary>调参结论。</summary>
/// <param name="Percent">建议值（未改变时等于传入的 current）。</param>
/// <param name="Changed">是否建议改。</param>
/// <param name="Reason">为什么（写进 store，排障时不用重算）。</param>
public sealed record RotationVerdict(int Percent, bool Changed, string Reason, RotationStats Stats);

/// <summary>
/// 按真实观测自动调「主动提前轮换」的触发比例（2026-12-02，C2 的最后一公里）。
///
/// <para><b>为什么需要它</b>：75% 这个默认值是有推导的起点（余量 ≈ 预算 1/4，
/// 与 <c>TrimToBudget</c> 的配对补偿同量级），但"某个模型 + 某个用户的实际轮次长度"
/// 只有观测数据知道。没有它，用户只能靠人翻 <c>ROTATE</c> 日志调 —— 而没人会去翻。</para>
///
/// <para><b>两个信号，方向相反</b>（这是整套逻辑的全部）：</para>
/// <list type="number">
/// <item><b>硬裁率</b>（<c>trim=1</c> 的比例）高 ⇒ 轮换之后还在撞墙 ⇒ 阈值**偏高** ⇒ 提前轮换（−10）；</item>
/// <item><b>轮换率</b>（ROTATE / 请求数）高但硬裁率低 ⇒ 换得太碎（每次只腾一点点，
///   前缀频繁变化、笔记变多）⇒ 阈值**偏低** ⇒ 推迟轮换（+5）。</item>
/// </list>
/// <para>两者同时高时以**硬裁**为准：多存几条笔记是成本，撞墙截断是事故。</para>
///
/// <para><b>三条安全阀</b>：① 样本少于 <see cref="MinSamples"/> 不动（噪声比信号大）；
/// ② 单次调整 ≤ 10 个百分点、夹在 [50,90]（50 以下等于刚开始聊就轮换，90 以上等于没提前）；
/// ③ **用户显式填的 <c>HistoryRotationTriggerPercent</c> 永远优先**，自动调参绝不覆盖人手值。</para>
///
/// <para><b>为什么写文件而不是改 AI 配置</b>：配置是用户资产，自动改它会让人分不清
/// "我填的"和"系统猜的"；存到 <c>logs/rotation-tuning.json</c> 可审计、可删除、可回滚。</para>
/// </summary>
public static class RotationTuning
{
    /// <summary>少于这么多次请求不做判断。</summary>
    public const int MinSamples = 20;

    /// <summary>硬裁率超过它就提前轮换。</summary>
    public const double HardTrimThreshold = 0.10;

    /// <summary>轮换率超过它（且硬裁率不高）就推迟轮换。</summary>
    public const double RotationRateThreshold = 0.35;

    /// <summary>一次最多调这么多（防止振荡）。</summary>
    public const int MaxStep = 10;

    /// <summary>自动调参的上/下限（与 <see cref="AiModelLimits"/> 的合法区间一致，但更保守）。</summary>
    public const int MinPercent = 50;
    public const int MaxPercent = 90;

    private const int WindowDays = 7;

    /// <summary>测试用：换掉日志目录。</summary>
    public static string? LogDirOverride { get; set; }

    /// <summary>测试用：换掉 store 文件路径。</summary>
    public static string? StorePathOverride { get; set; }

    /// <summary>进程内只刷新一次（启动时调，不是每次请求）。</summary>
    private static int _refreshed;

    public static string StorePath =>
        StorePathOverride ?? Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "rotation-tuning.json");

    private static string LogDir =>
        LogDirOverride ?? Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory,
            Agent.Middlewares.ContextBudgetMeter.LogSubDirectory);

    // ── 解析与统计 ─────────────────────────────────────────────────────────

    /// <summary>解析一行预算日志；不认识的行返回 null（绝不抛）。</summary>
    public static BudgetObservation? Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        bool isRotation = line.Contains("ROTATE ", StringComparison.Ordinal);
        if (!isRotation && !line.Contains("fetched=", StringComparison.Ordinal)) return null;

        var model = Field(line, "model=");
        var trimmed = Field(line, "trim=") == "1";
        var turns = int.TryParse(Field(line, "turns="), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 0;

        return new BudgetObservation(model, isRotation, turns, trimmed);
    }

    /// <summary>把观测按模型聚合（<paramref name="model"/> 为 null = 不过滤）。</summary>
    public static RotationStats Aggregate(IEnumerable<BudgetObservation> observations, string? model)
    {
        int fetches = 0, rotations = 0, trimmed = 0, turns = 0;

        foreach (var o in observations)
        {
            if (o is null) continue;
            if (model is not null && !string.Equals(o.Model, model, StringComparison.OrdinalIgnoreCase)) continue;

            if (o.IsRotation)
            {
                rotations++;
                turns += o.TurnsDropped;
                continue;
            }

            fetches++;
            if (o.Trimmed) trimmed++;
        }

        return new RotationStats(fetches, rotations, trimmed, turns);
    }

    /// <summary>根据统计量给出建议（纯函数，规则见类型注释）。</summary>
    public static RotationVerdict Recommend(int currentPercent, RotationStats stats)
    {
        var current = AiModelLimits.ClampRotationTriggerPercent(currentPercent);

        if (stats.Fetches < MinSamples)
            return new RotationVerdict(current, false, $"样本不足（{stats.Fetches}/{MinSamples} 次请求）", stats);

        if (stats.HardTrimRate >= HardTrimThreshold)
        {
            var next = Math.Max(MinPercent, current - MaxStep);
            return new RotationVerdict(next, next != current,
                $"硬裁率 {stats.HardTrimRate:P0}（≥{HardTrimThreshold:P0}）：轮换之后仍在撞墙 ⇒ 提前轮换", stats);
        }

        if (stats.RotationRate >= RotationRateThreshold)
        {
            var next = Math.Min(MaxPercent, current + 5);
            return new RotationVerdict(next, next != current,
                $"轮换率 {stats.RotationRate:P0}（≥{RotationRateThreshold:P0}）：换得太碎 ⇒ 推迟轮换", stats);
        }

        return new RotationVerdict(current, false,
            $"健康（硬裁 {stats.HardTrimRate:P0} / 轮换 {stats.RotationRate:P0}）", stats);
    }

    // ── 落盘与生效 ─────────────────────────────────────────────────────────

    /// <summary>store 里的一条（按模型）。</summary>
    public sealed class Entry
    {
        [JsonPropertyName("percent")] public int Percent { get; set; }
        [JsonPropertyName("at")] public DateTime At { get; set; }
        [JsonPropertyName("samples")] public int Samples { get; set; }
        [JsonPropertyName("reason")] public string Reason { get; set; } = "";
    }

    private sealed class Store
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("models")] public Dictionary<string, Entry> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>读一份 store（坏文件/不存在都返回空，绝不抛）。</summary>
    public static IReadOnlyDictionary<string, Entry> Load()
    {
        try
        {
            var text = AtomicFile.ReadAllTextOrNull(StorePath);
            if (string.IsNullOrWhiteSpace(text)) return new Dictionary<string, Entry>();

            return JsonSerializer.Deserialize<Store>(text, Json)?.Models
                   ?? new Dictionary<string, Entry>();
        }
        catch
        {
            return new Dictionary<string, Entry>();
        }
    }

    /// <summary>当前生效的比例：**用户显式配置 &gt; 自动调参 &gt; 默认 75**。</summary>
    public static int Effective(AiModel? model)
    {
        // 用户显式填了就不许自动改（否则"我明明填了 60"会变成玄学）
        if (model?.HistoryRotationTriggerPercent is > 0)
            return AiModelLimits.HistoryRotationTriggerPercent(model);

        var key = KeyOf(model);
        if (Load().TryGetValue(key, out var entry) && entry.Percent > 0)
            return AiModelLimits.ClampRotationTriggerPercent(entry.Percent);

        return AiModelLimits.DefaultHistoryRotationTriggerPercent;
    }

    /// <summary>
    /// 读最近 <see cref="WindowDays"/> 天的日志、按模型重算并落盘。进程内只做一次。
    /// <para>失败/没数据就保持原样：调参是优化，不能影响启动。</para>
    /// </summary>
    public static void Refresh(string? model)
    {
        try
        {
            var key = KeyOf(new AiModel { Model = model ?? "" });
            var stats = Aggregate(ReadRecentObservations(), model);
            if (stats.Fetches == 0) return;

            var current = Load().TryGetValue(key, out var existing) && existing.Percent > 0
                ? existing.Percent
                : AiModelLimits.DefaultHistoryRotationTriggerPercent;

            var verdict = Recommend(current, stats);
            if (!verdict.Changed) return;

            Write(key, new Entry
            {
                Percent = verdict.Percent,
                At = DateTime.Now,
                Samples = stats.Fetches,
                Reason = verdict.Reason,
            });

            try
            {
                Core.Services.LogService.Instance.AddLog("Agent",
                    $"轮换比例自动调整：{key} {current}% → {verdict.Percent}%（{verdict.Reason}）", "notice");
            }
            catch { }
        }
        catch
        {
            // 调参失败保持原值
        }
    }

    /// <summary>进程内只刷新一次（启动时用）。</summary>
    public static void RefreshOnce(string? model)
    {
        if (Interlocked.Exchange(ref _refreshed, 1) != 0) return;
        Refresh(model);
    }

    /// <summary>测试用：允许再次 RefreshOnce。</summary>
    public static void ResetForTests()
    {
        Interlocked.Exchange(ref _refreshed, 0);
        LogDirOverride = null;
        StorePathOverride = null;
    }

    /// <summary>读窗口内的所有观测行（坏行跳过）。</summary>
    public static IReadOnlyList<BudgetObservation> ReadRecentObservations()
    {
        var list = new List<BudgetObservation>();

        try
        {
            if (!Directory.Exists(LogDir)) return list;

            var from = DateTime.Now.Date.AddDays(-(WindowDays - 1));
            foreach (var file in Directory.EnumerateFiles(LogDir, "*.log"))
            {
                // 文件名就是日期；解析不出来（或太旧）就跳过
                if (!DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyyMMdd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
                if (day < from) continue;

                foreach (var line in File.ReadLines(file))
                {
                    var observation = Parse(line);
                    if (observation is not null) list.Add(observation);
                }
            }
        }
        catch
        {
            // 日志读不动就当没有观测
        }

        return list;
    }

    private static void Write(string modelKey, Entry entry)
    {
        try
        {
            var models = new Dictionary<string, Entry>(Load(), StringComparer.OrdinalIgnoreCase)
            {
                [modelKey] = entry,
            };

            var dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            AtomicFile.WriteAllText(StorePath, JsonSerializer.Serialize(new Store { Models = models }, Json));
        }
        catch
        {
            // 写不进就算了：下次启动会再算
        }
    }

    private static string KeyOf(AiModel? model)
        => string.IsNullOrWhiteSpace(model?.Model) ? "default" : model!.Model.Trim();

    /// <summary>取 <c>key=value</c> 里的值（值到空格为止）。</summary>
    private static string? Field(string line, string key)
    {
        int at = line.IndexOf(key, StringComparison.Ordinal);
        if (at < 0) return null;

        int start = at + key.Length;
        int end = line.IndexOf(' ', start);
        return end < 0 ? line[start..] : line[start..end];
    }
}
