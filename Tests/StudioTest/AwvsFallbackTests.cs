using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// AWVS 漏洞取数的两条路径（2026-11-19，对齐另一套部署的实测结论）。
///
/// <para><b>背景</b>：`/scans/{id}/vulnerabilities` 与 `/targets/{id}/vulnerabilities`
/// 在部分 AWVS 版本上**一律 404**，唯一可用的是 `/vulnerabilities?q=target_id:`；
/// 而它返回的是**该目标的历史累积**，不按 last_seen 截断就会把几个月前的旧结果算进本次报告。</para>
///
/// <para>这里测的是截断判据：报多了会被当成"没修"，报少了会被当成"扫干净了" ——
/// 两个方向的错都很贵，所以判据必须显式而非靠直觉。</para>
/// </summary>
public class AwvsFallbackTests
{
    private static readonly DateTime ScanStart = new(2026, 11, 19, 10, 0, 0, DateTimeKind.Local);

    [Fact]
    public void OldFinding_IsExcluded()
    {
        // 三个月前的旧结果：不能算进本次
        AwvsApiService.IsFromThisScan(ScanStart.AddMonths(-3), ScanStart).Should().BeFalse();
        AwvsApiService.IsFromThisScan(ScanStart.AddHours(-1), ScanStart).Should().BeFalse();
    }

    [Fact]
    public void FindingSeenDuringScan_IsKept()
    {
        AwvsApiService.IsFromThisScan(ScanStart, ScanStart).Should().BeTrue();
        AwvsApiService.IsFromThisScan(ScanStart.AddMinutes(30), ScanStart).Should().BeTrue();
    }

    [Fact]
    public void ClockSkew_Within5Minutes_IsTolerated()
    {
        // 扫描机与被扫机时钟差几十秒很常见，死卡 scanStart 会丢掉刚发现的漏洞
        AwvsApiService.IsFromThisScan(ScanStart.AddMinutes(-3), ScanStart).Should().BeTrue();
        AwvsApiService.IsFromThisScan(ScanStart.AddMinutes(-6), ScanStart).Should().BeFalse();
    }

    [Fact]
    public void MissingTimestamp_FailsOpen()
    {
        // 没有时间戳就保留：漏报会被当成"扫干净了"，比多报危险得多
        AwvsApiService.IsFromThisScan(null, ScanStart).Should().BeTrue();
        AwvsApiService.IsFromThisScan(ScanStart.AddDays(-1), null).Should().BeTrue();
    }

    [Fact]
    public void Service_HasBothPaths()
    {
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Tools", "Services", "AwvsApiService.cs"));

        code.Should().Contain("GetVulnerabilitiesByScanAsync", "旧路径要保留（旧版本 AWVS 只认它）");
        code.Should().Contain("/api/v1/vulnerabilities?q=", "新路径用 target 维度");
        code.Should().Contain("last_seen", "历史累积必须按 last_seen 截断");
    }
}
