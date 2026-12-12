using System.Text;
using System.Text.Json;
using Core.Models;

namespace Tools.Services;

/// <summary>
/// 监控历史的**落盘**存储：一台主机一个目录，一天一个 JSONL 文件。
///
/// <para><b>为什么必须有它</b>：历史此前只存在 <c>HostMonitorService._histories</c> 里
/// （进程内字典）——应用一重启，CPU/内存/磁盘曲线全部清零，"过去 24 小时"变成空白。
/// 而"趋势"恰恰是监控唯一比告警有用的地方。</para>
///
/// <para><b>为什么是 JSONL 按天分文件</b>：一次采集一行、只追加不重写（不会因为崩溃丢整段），
/// 按天分文件让"只读最近 1 天"不用扫几个月的量；单文件几百 KB，读起来不用索引库。
/// 7 天保留期，启动时顺手清一次。</para>
/// </summary>
public static class MonitorHistoryStore
{
    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static int _cleaned;

    /// <summary>保留天数：够看趋势，又不至于把磁盘塞满（15s 采样 ≈ 5760 点/天）。</summary>
    public const int RetentionDays = 7;

    public static string Root =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "monitor", "history");

    public static string DirectoryOf(string hostId) => Path.Combine(Root, SafeName(hostId));

    /// <summary>追加一个采样点。失败只吞掉——历史丢了不能影响采集本身。</summary>
    public static void Append(string hostId, HostMetricsSnapshot snapshot)
    {
        if (snapshot is null || string.IsNullOrWhiteSpace(hostId)) return;

        try
        {
            var dir = DirectoryOf(hostId);
            Directory.CreateDirectory(dir);

            var dto = new PointDto
            {
                t = snapshot.Timestamp,
                cpu = snapshot.CpuUsagePercent,
                mem = snapshot.MemoryUsagePercent,
                disk = snapshot.Disks.Count > 0 ? snapshot.Disks.Max(d => d.UsagePercent) : 0,
                rx = snapshot.NetworkReceiveBytesPerSec,
                tx = snapshot.NetworkTransmitBytesPerSec,
                la = snapshot.LoadAverage1,
                dr = snapshot.DiskReadBytesPerSec,
                dw = snapshot.DiskWriteBytesPerSec
            };

            string path = Path.Combine(dir, $"{snapshot.Timestamp:yyyyMMdd}.jsonl");
            string line = JsonSerializer.Serialize(dto) + "\n";

            lock (Gate) File.AppendAllText(path, line, Utf8NoBom);

            CleanupOnce();
        }
        catch
        {
            // 磁盘满 / 目录不可写：历史少一个点，采集继续
        }
    }

    /// <summary>
    /// 从磁盘读回历史（默认最近 1 天、最多 20000 点）。没有数据时返回空的历史对象而不是 null，
    /// 这样调用方不用区分"没采过"和"读失败"。
    /// </summary>
    public static HostMetricsHistory Load(string hostId, DateTime? from = null, DateTime? to = null, int maxPoints = 20000)
    {
        var history = new HostMetricsHistory { HostId = hostId, MaxDataPoints = Math.Max(1, maxPoints) };
        if (string.IsNullOrWhiteSpace(hostId)) return history;

        try
        {
            var dir = DirectoryOf(hostId);
            if (!Directory.Exists(dir)) return history;

            var end = to ?? DateTime.Now;
            var start = from ?? end.AddDays(-1);

            var files = Directory.GetFiles(dir, "*.jsonl")
                .Where(f => DayOf(f) >= start.Date && DayOf(f) <= end.Date)
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();

            foreach (var file in files)
            {
                foreach (var line in SafeReadLines(file))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    PointDto? p;
                    try { p = JsonSerializer.Deserialize<PointDto>(line); }
                    catch { continue; }

                    if (p is null || p.t < start || p.t > end) continue;

                    history.CpuUsage.Add(new MetricDataPoint { Timestamp = p.t, Value = p.cpu });
                    history.MemoryUsage.Add(new MetricDataPoint { Timestamp = p.t, Value = p.mem });
                    history.DiskUsage.Add(new MetricDataPoint { Timestamp = p.t, Value = p.disk });
                    history.NetworkReceive.Add(new MetricDataPoint { Timestamp = p.t, Value = p.rx });
                    history.NetworkTransmit.Add(new MetricDataPoint { Timestamp = p.t, Value = p.tx });
                    history.LoadAverage.Add(new MetricDataPoint { Timestamp = p.t, Value = p.la });
                    history.DiskRead.Add(new MetricDataPoint { Timestamp = p.t, Value = p.dr });
                    history.DiskWrite.Add(new MetricDataPoint { Timestamp = p.t, Value = p.dw });
                }
            }

            // 只留最新的 maxPoints（曲线要看最近，不是最早）
            if (history.CpuUsage.Count > maxPoints)
            {
                foreach (var list in AllSeries(history))
                {
                    int skip = list.Count - maxPoints;
                    if (skip > 0) list.RemoveRange(0, skip);
                }
            }
        }
        catch
        {
            // 读失败就当没有历史；调用方拿到的是空曲线而不是异常
        }

        return history;
    }

    /// <summary>删除超过保留期的文件（每进程只做一次，省得每次采样都扫目录）。</summary>
    private static void CleanupOnce()
    {
        if (Interlocked.CompareExchange(ref _cleaned, 1, 0) != 0) return;

        try
        {
            if (!Directory.Exists(Root)) return;
            var cutoff = DateTime.Now.Date.AddDays(-RetentionDays);

            foreach (var dir in Directory.GetDirectories(Root))
                foreach (var file in Directory.GetFiles(dir, "*.jsonl"))
                    if (DayOf(file) < cutoff)
                        try { File.Delete(file); } catch { }
        }
        catch
        {
            // 清理失败无关紧要
        }
    }

    /// <summary>从文件名（yyyyMMdd.jsonl）取日期；认不出来就当作很久以前。</summary>
    private static DateTime DayOf(string file)
    {
        string name = Path.GetFileNameWithoutExtension(file);
        return DateTime.TryParseExact(name, "yyyyMMdd", null,
                   System.Globalization.DateTimeStyles.None, out var d)
            ? d
            : DateTime.MinValue;
    }

    private static IEnumerable<string> SafeReadLines(string file)
    {
        string[] lines;
        try { lines = File.ReadAllLines(file, Utf8NoBom); }
        catch { return []; }
        return lines;
    }

    private static IEnumerable<List<MetricDataPoint>> AllSeries(HostMetricsHistory h)
    {
        yield return h.CpuUsage;
        yield return h.MemoryUsage;
        yield return h.DiskUsage;
        yield return h.NetworkReceive;
        yield return h.NetworkTransmit;
        yield return h.LoadAverage;
        yield return h.DiskRead;
        yield return h.DiskWrite;
    }

    /// <summary>hostId 进文件名前先净化：它来自配置，别让路径分隔符跑进目录。</summary>
    private static string SafeName(string hostId)
    {
        var sb = new StringBuilder(hostId.Length);
        foreach (char c in hostId)
            sb.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
        return sb.ToString();
    }

    /// <summary>落盘格式：一行一个采样点。字段名短，是为了让 7 天的文件也别太胖。</summary>
    private sealed class PointDto
    {
        public DateTime t { get; set; }
        public double cpu { get; set; }
        public double mem { get; set; }
        public double disk { get; set; }
        public double rx { get; set; }
        public double tx { get; set; }
        public double la { get; set; }
        public double dr { get; set; }
        public double dw { get; set; }
    }
}
