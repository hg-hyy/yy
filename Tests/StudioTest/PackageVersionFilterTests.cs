using FluentAssertions;
using Tools.Services;

namespace StudioTest.DeployModuleTests;

/// <summary>
/// 仓库“只取最新版本目录”依赖的版本号解析与比较。
/// </summary>
public class PackageVersionFilterTests
{
    [Theory]
    [InlineData("V2.3.1", "wlw.tar.xz", "2.3.1")]
    [InlineData("v1.0", "pkg.zip", "1.0")]
    [InlineData("", "wlw-1.10.2.tar.xz", "1.10.2")]
    [InlineData("物联网开发平台V2.38.261012", "", "2.38.261012")]
    [InlineData("2024.10.31", "pkg.tar.xz", null)]
    [InlineData("", "install.sh", null)]
    public void ExtractVersionText_ShouldPickVersion(string directory, string fileName, string? expected)
    {
        RemotePathHelper.ExtractVersionText(directory, fileName).Should().Be(expected);
    }

    [Fact]
    public void CompareVersionText_ShouldCompareNumerically()
    {
        RemotePathHelper.CompareVersionText("1.10.2", "1.9.9").Should().BePositive();
        RemotePathHelper.CompareVersionText("2.3", "2.3.0").Should().Be(0);
        RemotePathHelper.CompareVersionText(null, "1.0").Should().BeNegative();
    }

    [Fact]
    public void CompareVersionText_ShouldHandleSixDigitDateSegment()
    {
        // 仓库版本目录形如 V2.38.261012，第三段是 6 位日期；旧正则只解析到 2.38，导致所有版本并列
        RemotePathHelper.CompareVersionText("2.38.261012", "2.38.260915").Should().BePositive();
        RemotePathHelper.CompareVersionText("2.38.260915", "2.38.261012").Should().BeNegative();
        RemotePathHelper.CompareVersionText("2.38.261012", "2.38.261012").Should().Be(0);
    }

    [Fact]
    public void SelectLatestVersionDirectoryName_ShouldPickNewestVersionDirectory()
    {
        var candidates = new[]
        {
            ("物联网开发平台V2.38.260915", new DateTime(2026, 9, 15, 0, 0, 0, DateTimeKind.Utc)),
            ("物联网开发平台V2.38.261012", new DateTime(2026, 10, 12, 0, 0, 0, DateTimeKind.Utc)),
            ("docx", new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc)),
            ("2024.10.31", new DateTime(2026, 10, 25, 0, 0, 0, DateTimeKind.Utc))
        };

        RemotePathHelper.SelectLatestVersionDirectoryName(candidates)
            .Should().Be("物联网开发平台V2.38.261012");
    }

    [Fact]
    public void SelectLatestVersionDirectoryName_ShouldPreferNewerModifiedTimeWhenVersionTied()
    {
        var older = ("物联网开发平台V2.38.261012", new DateTime(2026, 10, 12, 1, 0, 0, DateTimeKind.Utc));
        var newer = ("物联网开发平台V2.38.261012-重打包", new DateTime(2026, 10, 13, 1, 0, 0, DateTimeKind.Utc));

        RemotePathHelper.SelectLatestVersionDirectoryName(new[] { older, newer })
            .Should().Be("物联网开发平台V2.38.261012-重打包");
    }

    [Fact]
    public void SelectLatestVersionDirectoryName_ShouldReturnNullWhenNoVersionDirectory()
    {
        var candidates = new[]
        {
            ("linux", DateTime.UtcNow),
            ("windows", DateTime.UtcNow),
            ("docx", DateTime.UtcNow)
        };

        RemotePathHelper.SelectLatestVersionDirectoryName(candidates).Should().BeNull();
    }
}
