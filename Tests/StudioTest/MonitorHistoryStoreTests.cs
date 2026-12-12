using Core.Models;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 监控历史落盘（2026-11-17）.
///
/// <para>改之前历史只活在 <c>HostMonitorService._histories</c> 内存字典里，应用一重启
/// "过去 24 小时趋势"就是空白——而趋势恰恰是监控唯一比单点告警有用的东西。
/// 这里钉住：写进去能读回来、时间范围能过滤、坏 hostId 不进路径、空目录不抛。</para>
/// </summary>
public class MonitorHistoryStoreTests
{
    private readonly string _hostId = "t" + Guid.NewGuid().ToString("N")[..8];

    private static HostMetricsSnapshot Snap(DateTime at, double cpu) => new()
    {
        Timestamp = at,
        CpuUsagePercent = cpu,
        MemoryUsagePercent = cpu + 10,
        NetworkReceiveBytesPerSec = 1,
        NetworkTransmitBytesPerSec = 2,
        LoadAverage1 = 0.5,
        DiskReadBytesPerSec = 3,
        DiskWriteBytesPerSec = 4,
        Disks = [new DiskMetrics { UsagePercent = 42 }],
    };

    [Fact]
    public void Append_ThenLoad_RoundTrips()
    {
        var t0 = DateTime.Now.AddMinutes(-3);
        MonitorHistoryStore.Append(_hostId, Snap(t0, 11.5));
        MonitorHistoryStore.Append(_hostId, Snap(t0.AddMinutes(1), 22.5));

        var loaded = MonitorHistoryStore.Load(_hostId);

        loaded.CpuUsage.Should().HaveCount(2);
        loaded.CpuUsage[0].Value.Should().Be(11.5);
        loaded.CpuUsage[1].Value.Should().Be(22.5);
        loaded.MemoryUsage[0].Value.Should().Be(21.5);
        loaded.DiskUsage[0].Value.Should().Be(42, "磁盘取所有挂载点里最高的那个");
    }

    [Fact]
    public void Load_TimeRange_FiltersOldPoints()
    {
        var old = DateTime.Now.AddHours(-3);
        MonitorHistoryStore.Append(_hostId, Snap(old, 1));
        MonitorHistoryStore.Append(_hostId, Snap(DateTime.Now, 2));

        var recent = MonitorHistoryStore.Load(_hostId, DateTime.Now.AddMinutes(-5));

        recent.CpuUsage.Should().ContainSingle();
        recent.CpuUsage[0].Value.Should().Be(2);
    }

    [Fact]
    public void Load_UnknownHost_ReturnsEmptyHistory_NotThrow()
    {
        var loaded = MonitorHistoryStore.Load("no-such-host");

        loaded.Should().NotBeNull();
        loaded.CpuUsage.Should().BeEmpty("没采过和读失败对调用方是同一件事：没有数据");
    }

    [Fact]
    public void WeirdHostId_DoesNotBreakPath()
    {
        var weird = "a/b:c*d?" + Guid.NewGuid().ToString("N")[..4];

        MonitorHistoryStore.Append(weird, Snap(DateTime.Now, 5));
        MonitorHistoryStore.Load(weird).CpuUsage.Should().HaveCount(1);
    }

    [Fact]
    public void MaxPoints_KeepsNewest()
    {
        var t0 = DateTime.Now.AddMinutes(-30);
        for (int i = 0; i < 20; i++) MonitorHistoryStore.Append(_hostId, Snap(t0.AddMinutes(i), i));

        var loaded = MonitorHistoryStore.Load(_hostId, maxPoints: 5);

        loaded.CpuUsage.Should().HaveCount(5);
        loaded.CpuUsage[^1].Value.Should().Be(19, "裁掉的是最早的，不是最新的");
    }
}
