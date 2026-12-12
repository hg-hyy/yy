using Core.Models;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 部署档案（HostTarget）与监控档案（HostConfig）的关联（2026-11-17 打通）.
///
/// <para>关键判据是 <see cref="HostLinkService.StableId"/>：它必须由 ip:port 推导且跨进程稳定，
/// 否则"删掉重加一台机器"就会换 id —— 落盘的历史按 hostId 分目录，一换就全断。</para>
/// </summary>
public class HostLinkServiceTests
{
    private static HostTarget Target(string ip = "10.1.1.5", int monitorPort = 9100, bool enabled = true) => new()
    {
        Ip = ip,
        DeviceName = "kylin-a",
        User = "root",
        Port = 22,
        Os = HostOs.Kylin,
        MonitorEnabled = enabled,
        MonitorPort = monitorPort,
    };

    [Fact]
    public void StableId_IsDeterministic_AndCaseInsensitive()
    {
        HostLinkService.StableId("10.1.1.5", 9100).Should().Be(HostLinkService.StableId("10.1.1.5", 9100));
        HostLinkService.StableId("10.1.1.5", 9100).Should().Be(HostLinkService.StableId(" 10.1.1.5 ", 9100));
        HostLinkService.StableId("10.1.1.5", 9100).Should().NotBe(HostLinkService.StableId("10.1.1.5", 9101));
        HostLinkService.StableId("10.1.1.5", 9100).Should().StartWith("h");
    }

    [Fact]
    public void EnsureMonitorEntry_CreatesWithMappedFields()
    {
        var monitors = new List<HostConfig>();

        var entry = HostLinkService.EnsureMonitorEntry(Target(), monitors);

        monitors.Should().HaveCount(1);
        entry.Host.Should().Be("10.1.1.5");
        entry.Port.Should().Be(9100);
        entry.Name.Should().Be("kylin-a");
        entry.OsType.Should().Be("Linux");
        entry.IsEnabled.Should().BeTrue();
        entry.Id.Should().Be(HostLinkService.StableId("10.1.1.5", 9100), "id 必须可复算，重加才接得上历史");
    }

    [Fact]
    public void EnsureMonitorEntry_DoesNotDuplicate_AndKeepsUserSettings()
    {
        var monitors = new List<HostConfig>();
        var entry = HostLinkService.EnsureMonitorEntry(Target(), monitors);
        entry.ScrapeIntervalSeconds = 60;   // 用户改过的采集间隔
        entry.MonitorMode = MonitorMode.Prometheus;
        entry.PrometheusUrl = "http://prom:9090";

        var again = HostLinkService.EnsureMonitorEntry(Target(monitorPort: 9200), monitors);

        monitors.Should().HaveCount(1, "同一台机器不该出现两条监控条目");
        ReferenceEquals(again, entry).Should().BeTrue();
        again.Port.Should().Be(9200, "端口变了要跟着改");
        again.ScrapeIntervalSeconds.Should().Be(60, "不能把用户配的采集参数覆盖回默认");
        again.MonitorMode.Should().Be(MonitorMode.Prometheus);
    }

    [Fact]
    public void EnsureMonitorEntry_UpdatesEnabledFlag()
    {
        var monitors = new List<HostConfig>();
        HostLinkService.EnsureMonitorEntry(Target(enabled: true), monitors);

        HostLinkService.EnsureMonitorEntry(Target(enabled: false), monitors);

        monitors.Single().IsEnabled.Should().BeFalse("取消勾选'同时监控'要真的停掉");
    }

    [Fact]
    public void FindMonitorEntry_MatchesLegacyRandomIdByIpAndPort()
    {
        // 老数据：id 是随机 8 位，没有稳定 id
        var legacy = new HostConfig { Id = "a1b2c3d4", Host = "10.1.1.5", Port = 9100 };
        var monitors = new List<HostConfig> { legacy };

        HostLinkService.FindMonitorEntry(Target(), monitors).Should().BeSameAs(legacy);
    }

    [Fact]
    public void FindTarget_MatchesByIp()
    {
        var targets = new List<HostTarget> { Target() };
        var monitor = new HostConfig { Host = " 10.1.1.5 ", Port = 9100 };

        HostLinkService.FindTarget(monitor, targets).Should().NotBeNull();
        HostLinkService.FindTarget(new HostConfig { Host = "10.9.9.9" }, targets).Should().BeNull();
    }

    [Fact]
    public void MonitorOsText_MapsWindows()
    {
        HostLinkService.MonitorOsText(HostOs.Win).Should().Be("Windows");
        HostLinkService.MonitorOsText(HostOs.Euler).Should().Be("Linux");
    }
}
