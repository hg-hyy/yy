using System.Text.Json;
using Core.Helpers;

namespace WeComBot.Guard;

/// <summary>
/// 用量配额：按"群 / 人 / 天"计数，超了就不调模型。
///
/// <para><b>为什么必须有</b>：一个 500 人的群，每句话都触发 agent，一个月能烧掉一台服务器。
/// 文档里那句"成本失控"是真实事故 —— 而配额是唯一在**入口处**就拦住的手段
/// （等模型跑完再算就晚了）。</para>
///
/// <para><b>为什么按天而不是滑动窗口</b>：日配额对用户可解释（"今天用完了，明天再来"），
/// 实现也简单（一个 dayKey）。滑动窗口更精确，但会在"刚好卡在边界"时反复抖动。</para>
/// </summary>
public sealed class QuotaGuard
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _used = new(StringComparer.Ordinal);
    private readonly string? _path;

    /// <param name="path">落盘路径；null = 纯内存（单测用）。</param>
    public QuotaGuard(string? path)
    {
        _path = path;
        Load();
    }

    /// <summary>群聊每日上限（默认 200 次；一个群一天问 200 次已经很多了）。</summary>
    public int GroupDailyLimit { get; init; } = 200;

    /// <summary>单聊每日上限（默认 500 次；一对一属于"正常使用"，给宽一些）。</summary>
    public int DirectDailyLimit { get; init; } = 500;

    /// <summary>
    /// 尝试消耗一次配额。返回 false = 超限，调用方应回一句"今日额度已用完"（而不是静默不回）。
    /// </summary>
    public bool TryConsume(string scope, bool isGroup, DateTimeOffset now)
    {
        var limit = isGroup ? GroupDailyLimit : DirectDailyLimit;
        if (limit <= 0) return true;                       // 0/负数 = 不限制

        var key = $"{now:yyyyMMdd}|{scope}";

        lock (_gate)
        {
            var used = _used.GetValueOrDefault(key, 0);
            if (used >= limit) return false;

            _used[key] = used + 1;
            Save();
            return true;
        }
    }

    /// <summary>某 scope 今天用了多少（面板展示用）。</summary>
    public int UsedToday(string scope, DateTimeOffset now)
    {
        lock (_gate) return _used.GetValueOrDefault($"{now:yyyyMMdd}|{scope}", 0);
    }

    /// <summary>今天所有 scope 的用量快照（WPF 面板用）。</summary>
    public IReadOnlyDictionary<string, int> Snapshot(DateTimeOffset now)
    {
        var prefix = $"{now:yyyyMMdd}|";
        lock (_gate)
        {
            return _used
                .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                .ToDictionary(kv => kv.Key[prefix.Length..], kv => kv.Value, StringComparer.Ordinal);
        }
    }

    private void Load()
    {
        if (_path is null) return;
        try
        {
            var json = AtomicFile.ReadAllTextOrNull(_path);
            if (string.IsNullOrWhiteSpace(json)) return;

            var doc = JsonSerializer.Deserialize<Dictionary<string, int>>(json);
            if (doc is null) return;

            // 只留最近 7 天：文件不该无限长（每天一个 dayKey × scope）
            var keep = Enumerable.Range(0, 7)
                .Select(i => DateTimeOffset.Now.AddDays(-i).ToString("yyyyMMdd") + "|")
                .ToHashSet(StringComparer.Ordinal);

            foreach (var (key, value) in doc)
                if (keep.Any(p => key.StartsWith(p, StringComparison.Ordinal)))
                    _used[key] = value;
        }
        catch
        {
            // 坏文件当空的：配额丢失只会导致"今天可能多用几次"，不该让网关起不来
        }
    }

    private void Save()
    {
        if (_path is null) return;
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(_used));
        }
        catch { /* 落盘失败不阻断 */ }
    }
}
