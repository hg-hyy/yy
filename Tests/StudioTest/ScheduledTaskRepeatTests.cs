using Core.Enums;
using Core.Models;
using Xunit;

namespace StudioTest;

/// <summary>
/// 重复任务的触发点计算（2026-11-18）。
///
/// <para>为什么值得单独测：这里有三个"看起来对、实际会出错"的坑，
/// 而且出错时不会报错，只会在几周后才被发现——</para>
/// <list type="number">
/// <item>用"现在 + 间隔"推进 ⇒ 每轮耗时累积成漂移（跑 9 分钟的套件每天晚 9 分钟）；</item>
/// <item>关机期间错过的点全补 ⇒ 一开机连跑好几轮，每轮 9 分钟；</item>
/// <item>间隔小于单轮耗时 ⇒ 死循环。</item>
/// </list>
/// </summary>
public class ScheduledTaskRepeatTests
{
    private static ScheduledTask Make(DateTime first, int interval)
        => new() { Name = "回归", ScheduledTime = first, IntervalMinutes = interval };

    [Fact]
    public void 间隔为零表示单次任务()
    {
        var t = Make(new DateTime(2026, 11, 19, 9, 30, 0), 0);

        Assert.False(t.IsRepeating);
        Assert.Null(t.NextOccurrence(new DateTime(2026, 11, 19, 10, 0, 0)));
    }

    [Fact]
    public void 每天重复按计划时间推进而不漂移()
    {
        var first = new DateTime(2026, 11, 19, 9, 30, 0);
        var t = Make(first, 1440);

        // 这一轮 9:30 开始、9:39 才跑完 —— 下一次仍应是明天 9:30，而不是 9:39+24h
        var next = t.NextOccurrence(new DateTime(2026, 11, 19, 9, 39, 0));
        Assert.Equal(new DateTime(2026, 11, 20, 9, 30, 0), next);

        // 把推进结果写回，再算一次：仍然对齐在 9:30
        t.ScheduledTime = next!.Value;
        Assert.Equal(new DateTime(2026, 11, 21, 9, 30, 0), t.NextOccurrence(new DateTime(2026, 11, 20, 9, 45, 0)));
    }

    [Fact]
    public void 关机多日后跳过错过的点不连补()
    {
        var t = Make(new DateTime(2026, 11, 19, 9, 30, 0), 1440);

        // 六天后才开机：中间 5 个点全部跳过，只要最近的下一个未来时刻
        var next = t.NextOccurrence(new DateTime(2026, 11, 25, 12, 0, 0));
        Assert.Equal(new DateTime(2026, 11, 26, 9, 30, 0), next);
    }

    [Fact]
    public void 间隔小于单轮耗时也不会卡在同一时刻()
    {
        var t = Make(new DateTime(2026, 11, 19, 9, 0, 0), 5);   // 每 5 分钟
        var now = new DateTime(2026, 11, 19, 9, 22, 0);          // 已过 4 个点

        var next = t.NextOccurrence(now);
        Assert.NotNull(next);
        Assert.True(next > now, "必须落在未来，否则会立刻再次触发");
        Assert.Equal(new DateTime(2026, 11, 19, 9, 25, 0), next);
    }

    [Fact]
    public void 上次结果与当前排队状态分开保存()
    {
        // Status 必须回到 Waiting 才会被再次触发，所以"上一轮成功没有"只能另存
        var t = Make(DateTime.Now.AddMinutes(10), 1440);
        t.Status = ScheduledTaskStatus.Completed;
        t.LastStatus = ScheduledTaskStatus.Failed;

        Assert.Equal(ScheduledTaskStatus.Completed, t.Status);
        Assert.Equal(ScheduledTaskStatus.Failed, t.LastStatus);
    }
}
