using Agent.Providers;
using Core.Models;
using FluentAssertions;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace StudioTest;

/// <summary>
/// LogContextProvider 增量注入的回归锁。
///
/// 背景：这个 provider 以前对 Instructions 做「最后一条时间戳|总数」指纹去重，
/// 而 agent 每调一次工具就写一条日志 ⇒ 指纹必变 ⇒ 去重从未命中，
/// 每次触发都把同样几行全量重发。改成游标增量后，风险换成了另一种：
/// **游标算错就会漏报错误**（诊断场景直接瞎掉）。所以这里逐条钉住边界。
/// </summary>
public class LogContextIncrementalTests
{
    private const int FirstBatch = 3;
    private const int MaxFresh = 12;

    private static LogModel L(string stamp, string msg = "-", LogType type = LogType.Info) =>
        new() { Timestamp = stamp, Message = msg, LogType = type };

    private static List<LogModel> Series(int count, string prefix = "00:00:")
    {
        var list = new List<LogModel>(count);
        for (int i = 0; i < count; i++)
            list.Add(L($"{prefix}{i:D3}", $"msg{i}"));
        return list;
    }

    [Fact]
    public void FirstCall_ShouldReturnTailBatch_AndMarkCursorInvalid()
    {
        var logs = Series(10);

        var slice = LogContextProvider.SelectFresh(logs, 0, null, FirstBatch, MaxFresh);

        slice.CursorValid.Should().BeFalse("会话里还没有游标，只能当首次");
        slice.Fresh.Should().HaveCount(FirstBatch);
        slice.Fresh.Select(x => x.Timestamp)
             .Should().Equal(logs.Skip(logs.Count - FirstBatch).Select(x => x.Timestamp),
                             "首次取的是**尾部**，不是头部");
    }

    [Fact]
    public void CursorValid_NoNewLogs_ShouldReturnNothing()
    {
        var logs = Series(10);

        // 上一轮已经注入到第 10 条（logs[9]）
        var slice = LogContextProvider.SelectFresh(logs, 10, logs[9].Timestamp, FirstBatch, MaxFresh);

        slice.CursorValid.Should().BeTrue();
        slice.Fresh.Should().BeEmpty("没有新日志就不该付这份钱");
    }

    [Fact]
    public void CursorValid_WithNewLogs_ShouldReturnOnlyTheNewOnes()
    {
        var before = Series(8);
        int cursor = before.Count;
        string stamp = before[^1].Timestamp;

        var logs = Series(8);
        logs.Add(L("00:00:999", "新错误", LogType.Error));

        var slice = LogContextProvider.SelectFresh(logs, cursor, stamp, FirstBatch, MaxFresh);

        slice.CursorValid.Should().BeTrue();
        slice.Fresh.Should().ContainSingle()
             .Which.Message.Should().Be("新错误", "只发增量，不发已经发过的那 8 条");
    }

    [Fact]
    public void TruncatedFromHead_ShouldFallBackToTail_AndNeverReturnEmpty()
    {
        // 造一条"被 LogService 从头部裁掉 3 条"的日志：下标整体前移
        var full = Series(10);
        int cursor = 5;
        string stamp = full[4].Timestamp;          // 当时第 5 条的时间戳

        var trimmed = full.Skip(3).ToList();        // 裁掉 3 条，Count=7 仍 >= cursor

        var slice = LogContextProvider.SelectFresh(trimmed, cursor, stamp, FirstBatch, MaxFresh);

        slice.CursorValid.Should().BeFalse("下标前移后时间戳对不上，游标必须判失效");
        slice.Fresh.Should().NotBeEmpty("宁可多给，也不可静默漏报错误");
        slice.Fresh.Should().HaveCount(FirstBatch);
    }

    [Fact]
    public void LogsClearedAndRebuilt_ShouldFallBackInsteadOfReturningEmpty()
    {
        var logs = Series(4);   // 比游标小

        var slice = LogContextProvider.SelectFresh(logs, 50, "00:00:999", FirstBatch, MaxFresh);

        slice.CursorValid.Should().BeFalse();
        slice.Fresh.Should().HaveCount(FirstBatch);
    }

    [Fact]
    public void TooManyNewLogs_ShouldCapAtMaxFresh_ButKeepErrors()
    {
        var head = Series(5);
        int cursor = head.Count;
        string stamp = head[^1].Timestamp;

        var logs = new List<LogModel>(head);
        for (int i = 0; i < 20; i++)
            logs.Add(L($"00:01:{i:D3}", $"info{i}"));
        logs.Add(L("00:02:000", "关键错误", LogType.Error));   // 最新的一条是错误

        var slice = LogContextProvider.SelectFresh(logs, cursor, stamp, FirstBatch, MaxFresh);

        slice.Truncated.Should().BeTrue();
        slice.Fresh.Should().HaveCount(MaxFresh);
        slice.Fresh.Should().Contain(x => x.Message == "关键错误",
            "截断时错误优先保留，否则用户问「为什么失败」时恰好没有错误行");
    }

    [Fact]
    public void ErrorPriority_ShouldBeatChronology_WhenTruncating()
    {
        var head = Series(2);
        int cursor = head.Count;
        string stamp = head[^1].Timestamp;

        var logs = new List<LogModel>(head);
        logs.Add(L("00:01:001", "早期错误", LogType.Error));    // 很早，排在新日志之前
        for (int i = 0; i < 30; i++)
            logs.Add(L($"00:02:{i:D3}", $"info{i}"));

        var slice = LogContextProvider.SelectFresh(logs, cursor, stamp, FirstBatch, MaxFresh);

        slice.Truncated.Should().BeTrue();
        slice.Fresh.Should().Contain(x => x.Message == "早期错误",
            "错误优先是按类型挑的，不是简单取最后 N 条");
    }

    [Fact]
    public void EmptyLogs_ShouldReturnNothing_EvenWithStaleCursor()
    {
        LogContextProvider.SelectFresh([], 5, "00:00:001", FirstBatch, MaxFresh)
            .Fresh.Should().BeEmpty();
        LogContextProvider.SelectFresh(null!, 5, "00:00:001", FirstBatch, MaxFresh)
            .Fresh.Should().BeEmpty();
    }

    [Fact]
    public void AppContextProvider_ShouldNotReinjectToolNameList()
    {
        // 旧实现有一行 "[工具] a,b,c…"，数据源是 ChatOptions.Tools 里已经挂上的函数本身，
        // 属于每轮重复付费（全量模式下是上百个名字）。这条守住它不许回来。
        typeof(AppContextProvider).GetProperty("EnabledTools")
            .Should().BeNull("工具名单以函数定义为准，不得再用文本复述一遍");
    }
}
