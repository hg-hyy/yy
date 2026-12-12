using Agent.Tools;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 性能测试的「能读数」改造（2026-11-17）.
///
/// <para>改之前 <c>RunPerformanceTest()</c> 只发一个导航事件就返回
/// "已指令系统切换并准备执行性能测试"——模型既不知道测了几页，也不知道几页超阈值。
/// 这条链路补了两件事：把结果摘要回报（<see cref="PerfRunBridge"/>）、以及可查询的上次结果。</para>
/// </summary>
public class PerfRunSummaryTests
{
    private static PerformanceTestResult Sample()
    {
        var r = new PerformanceTestResult { StartTime = new DateTime(2026, 11, 17, 19, 0, 0) };
        r.EndTime = r.StartTime.AddMinutes(2);

        void Add(string name, long ms, PerformanceStatus st) =>
            r.Records.Add(new PerformanceRecord { MenuName = name, LoadTimeMs = ms, Status = st });

        Add("登录", 800, PerformanceStatus.Excellent);
        Add("首页", 1200, PerformanceStatus.Pass);
        Add("报表中心", 6800, PerformanceStatus.Slow);
        Add("工单", 900, PerformanceStatus.Excellent);
        Add("监控大盘", 4100, PerformanceStatus.Slow);
        Add("导出", 0, PerformanceStatus.Error);
        return r;
    }

    [Fact]
    public void From_CountsAndPercentiles()
    {
        var s = PerfRunSummary.From(Sample(), 3000);

        s.Completed.Should().BeTrue();
        s.Total.Should().Be(6);
        s.Passed.Should().Be(3, "优秀 + 通过 都算通过");
        s.Slow.Should().Be(2);
        s.Errors.Should().Be(1);
        s.P50Ms.Should().Be(1200, "最近秩法：5 个有效值里第 3 个");
        s.P95Ms.Should().Be(6800);
        s.MaxMs.Should().Be(6800);
        s.Duration.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void From_Slowest_ExcludesErrorsAndSortsDesc()
    {
        var s = PerfRunSummary.From(Sample(), 3000);

        var top = s.Slowest(3);

        top.Select(x => x.Name).Should().Equal("报表中心", "监控大盘", "首页");
        top.Should().OnlyContain(x => x.LoadMs > 0, "出错的页面没有耗时，不能混进最慢榜");
    }

    [Fact]
    public void Percentile_HandlesEdges()
    {
        PerfRunSummary.Percentile([], 0.5).Should().Be(0);
        PerfRunSummary.Percentile([42], 0.95).Should().Be(42);
        PerfRunSummary.Percentile([10, 20, 30, 40], 0.5).Should().Be(20);
        PerfRunSummary.Percentile([10, 20, 30, 40], 0.95).Should().Be(40);
    }

    [Fact]
    public void Format_ShowsWhatModelNeeds_ToJudge()
    {
        var text = BuiltinTools.FormatPerfSummary(PerfRunSummary.From(Sample(), 3000));

        text.Should().Contain("页面 6 个");
        text.Should().Contain("通过 3");
        text.Should().Contain("超阈值 2");
        text.Should().Contain("P95 6800ms");
        text.Should().Contain("报表中心");
        text.Should().Contain("有页面出错", "出错必须和'慢'分开说，否则模型会按慢去优化");
    }

    [Fact]
    public void Format_FailedRun_SaysWhy()
    {
        var text = BuiltinTools.FormatPerfSummary(PerfRunSummary.Failed("被手动停止"));

        text.Should().Contain("未完成");
        text.Should().Contain("被手动停止");
    }

    [Fact]
    public void GetPerformanceResult_WithoutRun_SaysSo()
    {
        PerfRunBridge.ResetForTests();

        BuiltinTools.GetPerformanceResult().Should().Contain("还没有跑过");
    }

    [Fact]
    public async Task Bridge_ReportCompletesPendingRequest()
    {
        PerfRunBridge.ResetForTests();

        var waiting = PerfRunBridge.RequestAsync(new PerfRunRequest { ThresholdMs = 3000 }, timeoutSec: 60);

        PerfRunBridge.IsWaiting.Should().BeTrue();
        PerfRunBridge.Report(PerfRunSummary.From(Sample(), 3000));

        var summary = await waiting;
        summary.Total.Should().Be(6);
        PerfRunBridge.IsWaiting.Should().BeFalse("回报后必须清掉 pending，否则下一次发起会被自己挡住");
        PerfRunBridge.Last.Should().NotBeNull();
    }

    [Fact]
    public void Bridge_SecondRequest_WhilePending_IsRejected()
    {
        PerfRunBridge.ResetForTests();
        _ = PerfRunBridge.RequestAsync(new PerfRunRequest(), timeoutSec: 60);

        Action act = () => { _ = PerfRunBridge.RequestAsync(new PerfRunRequest(), timeoutSec: 60); };

        act.Should().Throw<InvalidOperationException>().WithMessage("*等待结果*");
        PerfRunBridge.ResetForTests();
    }

    [Fact]
    public async Task Bridge_Fail_DeliversIncompleteSummary()
    {
        PerfRunBridge.ResetForTests();
        var waiting = PerfRunBridge.RequestAsync(new PerfRunRequest(), timeoutSec: 60);

        PerfRunBridge.Fail("视图没打开");

        var summary = await waiting;
        summary.Completed.Should().BeFalse("失败也要回一个明确结论，不能让调用方等到超时");
        summary.Error.Should().Contain("视图没打开");
    }
}
