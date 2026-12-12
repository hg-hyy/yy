using Core.Models;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 上下位机专属包过滤 + install.env 改写（2026-11-20）。
///
/// <para>钉住三件事：① install.env 的 INSTALL_RADP 不能靠"第 2 行"这种位置假设；
/// ② 文件名按词边界匹配，<c>richisland_upgrade</c> 不能被当成发布端专属；
/// ③ SERVER_NAME 改写要保留换行/引号，缺键时追加。</para>
/// </summary>
public class HostPackageFilterTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-hpf-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string TempFile(string content, string name = "install.env")
    {
        var path = Path.Combine(TempDir(), name);
        File.WriteAllText(path, content);
        return path;
    }

    // ── install.env 判定 ────────────────────────────────

    [Fact]
    public void 环境文件在第7行也能识别()
    {
        var p = TempFile("# comment\nWORKDIR=/opt\n\n\n\n\nexport INSTALL_RADP = 'n'\n");

        HostPackageFilter.MatchInstallEnv(p, HostType.Collect).Should().Be(EnvHostMatch.Match);
        HostPackageFilter.MatchInstallEnv(p, HostType.Publish).Should().Be(EnvHostMatch.Mismatch);
    }

    [Fact]
    public void 无键时返回未知而不是判为不匹配()
    {
        var p = TempFile("WORKDIR=/opt\nOTHER=1\n");

        HostPackageFilter.MatchInstallEnv(p, HostType.Collect).Should().Be(EnvHostMatch.Unknown);
        HostPackageFilter.MatchInstallEnv(p, HostType.Platform).Should().Be(EnvHostMatch.Unknown);
    }

    [Fact]
    public void 引号与空格都能识别()
    {
        var p = TempFile("INSTALL_RADP = \"Y\"\n");
        HostPackageFilter.ReadInstallRadpFlag(p).Should().Be("y");
    }

    [Fact]
    public void 未知内容仍然上传但会记日志()
    {
        var p = TempFile("WORKDIR=/opt\n");
        var logs = new List<string>();

        var files = HostPackageFilter.Filter(
            new HostTarget { Type = HostType.Collect }, new[] { p }, logs.Add);

        files.Should().ContainSingle();
        logs.Should().Contain(l => l.Contains("INSTALL_RADP"));
    }

    [Fact]
    public void 内容不匹配时拦下并说明原因()
    {
        var p = TempFile("INSTALL_RADP=y\n");
        var logs = new List<string>();

        var files = HostPackageFilter.Filter(
            new HostTarget { Type = HostType.Collect }, new[] { p }, logs.Add);

        files.Should().BeEmpty();
        logs.Should().Contain(l => l.Contains("不匹配"));
    }

    // ── 文件名归属 ──────────────────────────────────────

    [Theory]
    [InlineData("richisland_up_V2.3.1.tar.gz", HostType.Publish, true)]
    [InlineData("richisland_up_V2.3.1.tar.gz", HostType.Collect, false)]
    [InlineData("richisland_down_V2.3.1.tar.gz", HostType.Collect, true)]
    [InlineData("richisland_down_V2.3.1.tar.gz", HostType.Publish, false)]
    [InlineData("richisland_dn_V2.3.1.tar.gz", HostType.Collect, true)]
    [InlineData("custom_config.ini", HostType.Publish, true)]
    [InlineData("custom_config.ini", HostType.Collect, false)]
    [InlineData("influxdb-2.7.tar.gz", HostType.Publish, true)]
    [InlineData("influxdb-2.7.tar.gz", HostType.Collect, false)]
    [InlineData("dacq-agent.tar.gz", HostType.Collect, true)]
    [InlineData("dacq-agent.tar.gz", HostType.Platform, false)]
    [InlineData("iotp-core.tar.gz", HostType.Platform, true)]
    [InlineData("install.sh", HostType.Collect, true)]
    public void 专属包归属矩阵(string fileName, HostType type, bool allowed)
    {
        HostPackageFilter.ClassifyByName(fileName, type).Allowed.Should().Be(allowed);
    }

    [Fact]
    public void 升级包不会被误判成发布端专属()
    {
        // 旧实现用 Contains("richisland_up")，会把 richisland_upgrade 当成上位机专属
        var verdict = HostPackageFilter.ClassifyByName("richisland_upgrade-1.0.tar.gz", HostType.Collect);

        verdict.Allowed.Should().BeTrue("upgrade 是通用升级包，不是 richisland_up");
        verdict.Reason.Should().Be(HostPackageFilter.UnknownReason);
    }

    [Fact]
    public void 未命中规则的文件放行但留下提示()
    {
        var p = TempFile("x", "mystery-package.tar.gz");
        var logs = new List<string>();

        var files = HostPackageFilter.Filter(
            new HostTarget { Type = HostType.Collect }, new[] { p }, logs.Add);

        files.Should().ContainSingle();
        logs.Should().Contain(l => l.Contains("未命中任何上下位机规则"));
    }

    // ── install.env 的 SERVER_NAME 改写 ─────────────────

    [Fact]
    public void 改写SERVER_NAME并保留CRLF与引号()
    {
        var dir = TempDir();
        var env = Path.Combine(dir, "install.env");
        File.WriteAllText(env, "WORKDIR=/opt\r\nSERVER_NAME=\"192.168.18.149\"\r\nPORT=8080\r\n");

        var outDir = Path.Combine(dir, "out");
        var rewritten = InstallEnvRewriter.CreateRewrittenCopy(env, "10.1.2.3", outDir, out var oldValue);

        rewritten.Should().NotBeNull();
        oldValue.Should().Be("192.168.18.149");

        var text = File.ReadAllText(rewritten!);
        text.Should().Contain("SERVER_NAME=\"10.1.2.3\"");
        text.Should().Contain("\r\n", "原文件是 CRLF，改写后不能变成 LF");
        text.Should().NotContain("192.168.18.149");

        // 源文件不动
        File.ReadAllText(env).Should().Contain("192.168.18.149");
    }

    [Fact]
    public void 没有SERVER_NAME时追加一行()
    {
        var dir = TempDir();
        var env = Path.Combine(dir, "install.env");
        File.WriteAllText(env, "WORKDIR=/opt\n");

        var rewritten = InstallEnvRewriter.CreateRewrittenCopy(env, "10.1.2.3", Path.Combine(dir, "out"), out var oldValue);

        rewritten.Should().NotBeNull();
        oldValue.Should().BeNull();
        File.ReadAllText(rewritten!).Should().Contain("SERVER_NAME=10.1.2.3");
    }

    [Fact]
    public void 行尾注释保留()
    {
        var dir = TempDir();
        var env = Path.Combine(dir, "install.env");
        File.WriteAllText(env, "SERVER_NAME=192.168.18.149   # 平台地址\n");

        var rewritten = InstallEnvRewriter.CreateRewrittenCopy(env, "10.1.2.3", Path.Combine(dir, "out"), out _);

        var text = File.ReadAllText(rewritten!);
        text.Should().Contain("SERVER_NAME=10.1.2.3");
        text.Should().Contain("# 平台地址");
    }

    [Fact]
    public void 能取到本机IPv4或明确返回null()
    {
        // 环境相关：只要求"要么是合法 IP，要么明确 null"，不能返回空串
        var ip = InstallEnvRewriter.DetectLocalIPv4();
        if (ip != null)
            System.Net.IPAddress.TryParse(ip, out _).Should().BeTrue();
    }
}
