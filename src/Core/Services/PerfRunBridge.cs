using Core.Models;

namespace Core.Services;

/// <summary>Agent 发起性能测试时带的参数（2026-11-17）。</summary>
public sealed class PerfRunRequest
{
    /// <summary>超阈值判定（毫秒）。0 表示沿用界面配置。</summary>
    public int ThresholdMs { get; set; }

    /// <summary>只测这些页面（菜单名或 URL 片段，逗号分隔已拆好）；空 = 全部。</summary>
    public List<string> Filters { get; set; } = new();

    /// <summary>
    /// 网络档位（off / 4g / 3g / slow3g）。空 = 沿用界面配置。
    /// ★ 限速会**改变测得的时长**，所以只能由调用方显式要求，不能当默认。
    /// </summary>
    public string NetworkProfile { get; set; } = "";

    /// <summary>是否追加一次 Lighthouse 评分（null = 沿用界面配置，默认关）。</summary>
    public bool? EnableLighthouse { get; set; }

    /// <summary>Lighthouse 评分目标地址；空 = 沿用界面配置，再空 = 自动取最慢页。</summary>
    public string LighthouseUrl { get; set; } = "";
}

/// <summary>一次性能测试的结果摘要——给模型看的是这个，不是 500KB 的报告。</summary>
public sealed class PerfRunSummary
{
    public bool Completed { get; set; }
    public string? Error { get; set; }
    public int ThresholdMs { get; set; }

    public int Total { get; set; }
    public int Passed { get; set; }
    public int Slow { get; set; }
    public int Errors { get; set; }

    public double P50Ms { get; set; }
    public double P95Ms { get; set; }
    public double MaxMs { get; set; }

    public TimeSpan Duration { get; set; }

    /// <summary>本次是否中途停止（浏览器进程死亡 / 内存超限）——此时 Items 只包含已测到的页。</summary>
    public bool Aborted { get; set; }

    /// <summary>中止原因（人读）。<see cref="Aborted"/> 为 false 时为空。</summary>
    public string? AbortReason { get; set; }

    /// <summary>本次用的网络档（off = 不限速）。</summary>
    public string NetworkProfile { get; set; } = "off";

    /// <summary>与上次基线相比变慢超过 10% 的条目；空 = 首次跑或没有回归。</summary>
    public List<PerfRegression> Regressions { get; set; } = new();

    /// <summary>Lighthouse 评分（null = 没跑；跑了但失败会带 <c>Ok=false</c> + 原因）。</summary>
    public LighthouseSummary? Lighthouse { get; set; }

    public List<PerfItemSummary> Items { get; set; } = new();

    /// <summary>最慢的 N 条（默认 5），与 <see cref="Items"/> 同源，便于直接展示。</summary>
    public List<PerfItemSummary> Slowest(int take = 5)
        => Items.Where(i => i.LoadMs > 0).OrderByDescending(i => i.LoadMs).Take(take).ToList();

    /// <summary>
    /// 由运行结果构造摘要。<c>thresholdMs</c> 只用于展示"判定线"，逐条状态仍用日志里的 Status。
    /// </summary>
    public static PerfRunSummary From(PerformanceTestResult result, int thresholdMs, TimeSpan? duration = null)
    {
        var records = result?.Records ?? new List<PerformanceRecord>();
        var ok = records.Where(r => r.Status != PerformanceStatus.Error).ToList();
        var times = ok.Select(r => (double)r.LoadTimeMs).OrderBy(v => v).ToList();

        return new PerfRunSummary
        {
            Completed = true,
            ThresholdMs = thresholdMs,
            Total = records.Count,
            Passed = records.Count(r => r.Status is PerformanceStatus.Excellent or PerformanceStatus.Pass),
            Slow = records.Count(r => r.Status == PerformanceStatus.Slow),
            Errors = records.Count(r => r.Status == PerformanceStatus.Error),
            P50Ms = Percentile(times, 0.50),
            P95Ms = Percentile(times, 0.95),
            MaxMs = times.Count > 0 ? times[^1] : 0,
            Duration = duration ?? (result.EndTime > result.StartTime
                ? result.EndTime - result.StartTime
                : TimeSpan.Zero),
            Items = records.Select(r => new PerfItemSummary
            {
                Name = r.MenuName,
                LoadMs = r.LoadTimeMs,
                Status = r.Status switch
                {
                    PerformanceStatus.Excellent => "优秀",
                    PerformanceStatus.Pass => "通过",
                    PerformanceStatus.Slow => "超阈值",
                    PerformanceStatus.Error => "出错",
                    _ => "未知",
                },
                Remark = r.Remark,
                LcpMs = r.Vitals?.LcpMs ?? 0,
                Cls = r.Vitals?.Cls ?? 0,
                TbtMs = r.Vitals?.TbtMs ?? 0,
            }).ToList(),
        };
    }

    public static PerfRunSummary Failed(string error, int thresholdMs = 0) => new()
    {
        Completed = false,
        Error = error,
        ThresholdMs = thresholdMs,
    };

    /// <summary>最近秩法取百分位（样本少时不会插值出"没人达到过"的数）。</summary>
    public static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        if (sorted.Count == 1) return sorted[0];

        int rank = (int)Math.Ceiling(p * sorted.Count);
        int idx = Math.Clamp(rank - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }
}

public sealed class PerfItemSummary
{
    public string Name { get; set; } = "";
    public long LoadMs { get; set; }
    public string Status { get; set; } = "";
    public string Remark { get; set; } = "";

    /// <summary>本次的前端指标（0 = 没采到 / 该页是 SPA 增量，没有 FCP 概念）。</summary>
    public double LcpMs { get; set; }
    public double Cls { get; set; }
    public double TbtMs { get; set; }
}

/// <summary>
/// Agent 与「页面性能测试」视图之间的桥（2026-11-17）。
///
/// <para><b>为什么需要它</b>：<c>RunPerformanceTest</c> 原来只发一个导航事件
/// （<c>PerformanceView|AutoRun=Perf</c>）就返回"已指令系统切换"，模型既不知道测了几页，
/// 也不知道几页超阈值——性能是唯一"只能按开关、读不到数"的测试能力。</para>
///
/// <para><b>握手方式</b>：请求方 <see cref="RequestAsync"/> 建一个 TCS 并发布导航；
/// 视图跑完在报告生成处调 <see cref="Report"/>；超时/异常一律让等待方拿到明确失败，
/// <b>不会静默挂住</b>。</para>
/// </summary>
public static class PerfRunBridge
{
    private static readonly object Gate = new();
    private static TaskCompletionSource<PerfRunSummary>? _pending;

    /// <summary>视图启动时读取：本次要测什么。为空 = 界面上的全量配置。</summary>
    public static PerfRunRequest? PendingRequest { get; private set; }

    /// <summary>最近一次结果（供 <c>GetPerformanceResult</c> 查询）。</summary>
    public static PerfRunSummary? Last { get; private set; }

    public static bool IsWaiting
    {
        get { lock (Gate) return _pending is not null; }
    }

    /// <summary>发起一次测试并等待结果。重复发起会抛（同一时刻只允许一次）。</summary>
    public static Task<PerfRunSummary> RequestAsync(PerfRunRequest request, int timeoutSec = 1800)
    {
        TaskCompletionSource<PerfRunSummary> tcs;

        lock (Gate)
        {
            if (_pending is not null)
                throw new InvalidOperationException(
                    "已有一轮性能测试在等待结果。先等它结束，或用 get_performance_result 查看上一轮结果。");

            tcs = new TaskCompletionSource<PerfRunSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = tcs;
            PendingRequest = request ?? new PerfRunRequest();
        }

        return WaitAsync(tcs.Task, timeoutSec);
    }

    private static async Task<PerfRunSummary> WaitAsync(Task<PerfRunSummary> task, int timeoutSec)
    {
        int seconds = Math.Clamp(timeoutSec, 30, 7200);
        var finished = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds))).ConfigureAwait(false);

        if (finished == task) return await task.ConfigureAwait(false);

        lock (Gate)
        {
            _pending = null;
            PendingRequest = null;
        }

        throw new TimeoutException(
            $"性能测试 {seconds} 秒内没有返回结果。可能原因：页面性能视图没有打开 / 正在跑别的测试 / "
            + "被测系统登录失败。请先确认视图状态，再用 get_performance_result 查上一轮。");
    }

    /// <summary>视图跑完后回报（无论成功、部分失败还是取消）。</summary>
    public static void Report(PerfRunSummary summary)
    {
        TaskCompletionSource<PerfRunSummary>? tcs;

        lock (Gate)
        {
            Last = summary;
            tcs = _pending;
            _pending = null;
            PendingRequest = null;
        }

        tcs?.TrySetResult(summary);
    }

    /// <summary>视图侧异常收尾：让等待方立刻拿到失败，而不是等到超时。</summary>
    public static void Fail(string error)
    {
        PerfRunSummary summary;

        lock (Gate) summary = PerfRunSummary.Failed(error, PendingRequest?.ThresholdMs ?? 0);

        Report(summary);
    }

    /// <summary>单测复位用。</summary>
    public static void ResetForTests()
    {
        lock (Gate)
        {
            _pending = null;
            PendingRequest = null;
            Last = null;
        }
    }
}
