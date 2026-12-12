using System.Text.Json;
using System.Text.Json.Serialization;

namespace WeComBot.Observability;

/// <summary>一次问答的观测记录（2026-12-10，P4）。</summary>
public sealed record WeComTurnRecord(
    [property: JsonPropertyName("msgid")] string MsgId,
    [property: JsonPropertyName("at")] DateTimeOffset At,
    [property: JsonPropertyName("chat")] string ChatType,
    [property: JsonPropertyName("user")] string UserId,
    [property: JsonPropertyName("in")] int InputChars,
    [property: JsonPropertyName("out")] int OutputChars,
    [property: JsonPropertyName("sec")] double Seconds,
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("err")] string? Error);

/// <summary>某一天的汇总（面板顶部的数字）。</summary>
public sealed record WeComDayStats(
    int Turns,
    int Failures,
    double TotalSeconds,
    long TotalOutputChars)
{
    public double AvgSeconds => Turns == 0 ? 0 : TotalSeconds / Turns;
    public double SuccessRate => Turns == 0 ? 1 : (Turns - Failures) / (double)Turns;
}

/// <summary>
/// 观测：最近 N 条记录 + 当日汇总（2026-12-10，P4）。
///
/// <para><b>为什么必须有</b>：文档里那句"每条请求记 event_id / 耗时 / token / 工具调用 /
/// 失败原因 —— 没有这个，出问题只能靠猜"。上线前最常被问的三个问题是
/// "它今天回了多少条""平均多久""失败的是哪些"，没这张表只能翻日志 grep。</para>
///
/// <para><b>为什么内存 + JSONL 而不是数据库</b>：面板要的是"最近几十条 + 今日汇总"，
/// 全量历史没有查询需求；JSONL 还能直接 <c>grep</c>。真要做多日分析再换库。</para>
///
/// <para><b>为什么进程内而不是跨进程读文件</b>：WPF 面板与 bot 同进程（ImModule 是第二宿主），
/// 直接读内存最快；<c>--wecom</c> 模式下 JSONL 落盘供事后查。两边都能用同一份实现。</para>
/// </summary>
public sealed class WeComMetrics
{
    /// <summary>内存里保留多少条（面板一屏够用，再多也没人看）。</summary>
    public const int RecentCapacity = 200;

    private readonly object _gate = new();
    private readonly LinkedList<WeComTurnRecord> _recent = new();
    private readonly List<WeComTurnRecord> _today = new();
    private readonly string? _jsonlPath;
    private DateOnly _todayKey;

    /// <param name="jsonlPath">追加写入的 JSONL 路径；null = 纯内存（单测用）。</param>
    public WeComMetrics(string? jsonlPath = null)
    {
        _jsonlPath = jsonlPath;
        _todayKey = DateOnly.FromDateTime(DateTime.Now);
    }

    /// <summary>记一笔（线程安全；调用方在问答结束时调）。</summary>
    public void Record(WeComTurnRecord record)
    {
        lock (_gate)
        {
            RollDayIfNeeded(record.At);

            _recent.AddLast(record);
            while (_recent.Count > RecentCapacity) _recent.RemoveFirst();

            _today.Add(record);
        }

        AppendJsonl(record);
    }

    /// <summary>最近若干条（新的在前 —— 面板从上往下看最近的）。</summary>
    public IReadOnlyList<WeComTurnRecord> Recent(int take = 50)
    {
        lock (_gate)
        {
            return _recent.Reverse().Take(Math.Max(0, take)).ToList();
        }
    }

    /// <summary>今日汇总。</summary>
    public WeComDayStats Today(DateTimeOffset? now = null)
    {
        lock (_gate)
        {
            RollDayIfNeeded(now ?? DateTimeOffset.Now);

            var failures = _today.Count(r => !r.Ok);
            return new WeComDayStats(
                Turns: _today.Count,
                Failures: failures,
                TotalSeconds: _today.Sum(r => r.Seconds),
                TotalOutputChars: _today.Sum(r => (long)r.OutputChars));
        }
    }

    /// <summary>
    /// 从 JSONL 恢复"今日"记录（进程重启后面板不至于一片空白）。
    /// <para>只读尾部：文件可能很大，而面板只要今天。</para>
    /// </summary>
    public void LoadToday()
    {
        if (_jsonlPath is null || !File.Exists(_jsonlPath)) return;

        try
        {
            var lines = TailLines(_jsonlPath, 2000);
            var today = DateOnly.FromDateTime(DateTime.Now);

            lock (_gate)
            {
                _todayKey = today;
                _today.Clear();
                _recent.Clear();

                foreach (var line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    WeComTurnRecord? record;
                    try { record = JsonSerializer.Deserialize<WeComTurnRecord>(line); }
                    catch { continue; }

                    if (record is null) continue;
                    if (DateOnly.FromDateTime(record.At.LocalDateTime) != today) continue;

                    _today.Add(record);
                    _recent.AddLast(record);
                    while (_recent.Count > RecentCapacity) _recent.RemoveFirst();
                }
            }
        }
        catch
        {
            // 读不到就当今天没数据：面板显示 0，不该让宿主起不来
        }
    }

    private void RollDayIfNeeded(DateTimeOffset at)
    {
        var day = DateOnly.FromDateTime(at.LocalDateTime);
        if (day == _todayKey) return;

        _todayKey = day;
        _today.Clear();
    }

    private void AppendJsonl(WeComTurnRecord record)
    {
        if (_jsonlPath is null) return;

        try
        {
            var dir = Path.GetDirectoryName(_jsonlPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var line = JsonSerializer.Serialize(record);
            File.AppendAllText(_jsonlPath, line + Environment.NewLine);
        }
        catch
        {
            // 观测落盘失败不能影响回复
        }
    }

    /// <summary>读文件最后 N 行（不把整个文件读进内存）。</summary>
    private static List<string> TailLines(string path, int maxLines)
    {
        var result = new List<string>(maxLines);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);

        var queue = new Queue<string>(maxLines);
        while (reader.ReadLine() is { } line)
        {
            if (queue.Count == maxLines) queue.Dequeue();
            queue.Enqueue(line);
        }

        result.AddRange(queue);
        return result;
    }
}
