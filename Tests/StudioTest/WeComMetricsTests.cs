using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using WeComBot.Observability;
using Xunit;

namespace StudioTest;

/// <summary>
/// 观测（2026-12-10，P4）。
///
/// <para><b>为什么值得测</b>：这些数字会直接出现在面板上、被用来回答"今天它干了多少活"。
/// 算错不会崩，但会让人做出错误判断（比如平均耗时被失败请求拉高、跨天不清零导致"今天"虚高）。</para>
/// </summary>
public class WeComMetricsTests
{
    private static WeComTurnRecord Turn(
        string msgId = "m1", double seconds = 1.0, bool ok = true,
        int outputChars = 100, string? error = null, DateTimeOffset? at = null)
        => new(
            MsgId: msgId,
            At: at ?? DateTimeOffset.Now,
            ChatType: "single",
            UserId: "u1",
            InputChars: 2,
            OutputChars: outputChars,
            Seconds: seconds,
            Ok: ok,
            Error: error);

    [Fact]
    public void Recent_returns_newest_first()
    {
        var metrics = new WeComMetrics();
        metrics.Record(Turn("a"));
        metrics.Record(Turn("b"));
        metrics.Record(Turn("c"));

        // 面板从上往下看，最近的要在最上面
        metrics.Recent().Select(r => r.MsgId).Should().Equal(new[] { "c", "b", "a" });
    }

    [Fact]
    public void Recent_is_capped()
    {
        var metrics = new WeComMetrics();
        for (var i = 0; i < WeComMetrics.RecentCapacity + 50; i++)
            metrics.Record(Turn($"m{i}"));

        metrics.Recent(1000).Should().HaveCount(WeComMetrics.RecentCapacity,
            "内存里只留一屏够用的量，否则长时间运行会吃内存");
    }

    [Fact]
    public void Today_aggregates_turns_failures_and_time()
    {
        var metrics = new WeComMetrics();
        metrics.Record(Turn("a", seconds: 2, outputChars: 100));
        metrics.Record(Turn("b", seconds: 4, outputChars: 300));
        metrics.Record(Turn("c", seconds: 6, ok: false, outputChars: 0, error: "模型挂了"));

        var today = metrics.Today();

        today.Turns.Should().Be(3);
        today.Failures.Should().Be(1);
        today.TotalSeconds.Should().Be(12);
        today.AvgSeconds.Should().Be(4);
        today.TotalOutputChars.Should().Be(400);
        today.SuccessRate.Should().BeApproximately(2.0 / 3, 0.001);
    }

    [Fact]
    public void Empty_day_is_not_a_division_by_zero()
    {
        var today = new WeComMetrics().Today();

        today.Turns.Should().Be(0);
        today.AvgSeconds.Should().Be(0);
        today.SuccessRate.Should().Be(1, "没数据时不该显示 0% 成功率");
    }

    [Fact]
    public void New_day_resets_today_but_keeps_recent()
    {
        var metrics = new WeComMetrics();
        var yesterday = DateTimeOffset.Now.AddDays(-1);

        metrics.Record(Turn("old", at: yesterday));
        metrics.Today().Turns.Should().Be(0, "昨天的不该算进今天");

        metrics.Record(Turn("new"));   // 今天
        var today = metrics.Today();

        today.Turns.Should().Be(1, "跨天要清零，否则「今天」会一直累加");
        metrics.Recent().Should().HaveCount(2, "最近列表跨天不清 —— 它是流水，不是统计");
    }

    [Fact]
    public void Jsonl_round_trips_through_load_today()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yy-metrics-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "turns.jsonl");

        try
        {
            var first = new WeComMetrics(path);
            first.Record(Turn("a", seconds: 3, outputChars: 50));
            first.Record(Turn("b", seconds: 5, ok: false, error: "x"));

            // 模拟重启：新实例从文件恢复
            var second = new WeComMetrics(path);
            second.LoadToday();

            var today = second.Today();
            today.Turns.Should().Be(2);
            today.Failures.Should().Be(1);
            today.TotalSeconds.Should().Be(8);
            second.Recent().Select(r => r.MsgId).Should().Equal(new[] { "b", "a" });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Corrupt_jsonl_lines_are_skipped_not_fatal()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yy-metrics-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "turns.jsonl");

        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path,
                "{ 这不是合法 json" + Environment.NewLine
                + System.Text.Json.JsonSerializer.Serialize(Turn("ok")) + Environment.NewLine
                + Environment.NewLine);

            var metrics = new WeComMetrics(path);
            metrics.LoadToday();

            metrics.Today().Turns.Should().Be(1, "坏行要跳过，不能让宿主起不来");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Missing_file_is_not_an_error()
    {
        var metrics = new WeComMetrics(Path.Combine(Path.GetTempPath(), "yy-nope-" + Guid.NewGuid().ToString("N"), "x.jsonl"));
        metrics.LoadToday();
        metrics.Today().Turns.Should().Be(0);
    }
}
