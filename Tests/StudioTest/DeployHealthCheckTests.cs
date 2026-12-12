using Core.Models;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 安装前后检查的解析与判定（2026-11-20）。
///
/// <para>SSH 探测本身要真机，这里钉住"给定远程输出怎么判"的部分：
/// 端口/服务串解析、阻断项与告警项的区分、日志图标。</para>
/// </summary>
public class DeployHealthCheckTests
{
    [Fact]
    public void 服务串解析去重去空()
    {
        DeployHealthCheck.ParseCsv(" gaussdb, fudao-platform ;; gaussdb ,, ").Should()
            .BeEquivalentTo(["gaussdb", "fudao-platform"]);
    }

    [Fact]
    public void 端口解析过滤非法与越界()
    {
        DeployHealthCheck.ParsePorts("8080, 5432;70000,abc,0,-1,8080").Should()
            .BeEquivalentTo([8080, 5432]);
    }

    [Fact]
    public void 空串返回空列表()
    {
        DeployHealthCheck.ParseCsv(null).Should().BeEmpty();
        DeployHealthCheck.ParsePorts("  ").Should().BeEmpty();
    }

    [Fact]
    public void 阻断项失败才算不通过()
    {
        var report = new DeployHealthReport();
        report.Items.Add(new DeployCheckItem { Name = "磁盘空间", Ok = false, Blocking = true, Detail = "剩余 1MB" });

        report.HasBlockingFailure.Should().BeTrue();
    }

    [Fact]
    public void 只有告警失败不算不通过()
    {
        var report = new DeployHealthReport();
        report.Items.Add(new DeployCheckItem { Name = "端口占用", Ok = false, Blocking = false, Detail = "8080 被占用" });

        report.HasBlockingFailure.Should().BeFalse("端口占用是警告，不该阻断部署");
        report.HasAnyFailure.Should().BeTrue();
    }

    [Fact]
    public void 日志用三种图标区分通过告警阻断()
    {
        var report = new DeployHealthReport();
        report.Items.Add(new DeployCheckItem { Name = "A", Ok = true, Blocking = true, Detail = "ok" });
        report.Items.Add(new DeployCheckItem { Name = "B", Ok = false, Blocking = false, Detail = "warn" });
        report.Items.Add(new DeployCheckItem { Name = "C", Ok = false, Blocking = true, Detail = "bad" });

        var log = report.ToLog();

        log.Should().Contain("✔ A").And.Contain("⚠ B").And.Contain("✘ C");
    }

    [Fact]
    public void 默认配置开启检查且磁盘下限为5GB()
    {
        var cfg = new DeployConfig();

        cfg.PreflightEnabled.Should().BeTrue();
        cfg.PostcheckEnabled.Should().BeTrue();
        cfg.MinFreeDiskGb.Should().Be(5);
        cfg.ScriptIdleTimeoutMinutes.Should().Be(5);
        cfg.HealthCheckServices.Should().BeEmpty("不配就不检查，工具不猜服务名");
    }
}

/// <summary>回滚相关的纯逻辑（2026-11-20）：父目录推算、快照显示。</summary>
public class DeployRollbackTests
{
    [Theory]
    [InlineData("/home/install", "/home")]
    [InlineData("/home/install/", "/home")]
    [InlineData("/install", "/")]
    [InlineData("/a/b/c", "/a/b")]
    public void 父目录按POSIX语义推算(string input, string expected)
    {
        HostDeployService.PosixParent(input).Should().Be(expected);
    }

    [Fact]
    public void 快照大小显示()
    {
        new Core.Models.RemoteBackupInfo { SizeKb = 512 }.SizeDisplay.Should().Be("512 KB");
        new Core.Models.RemoteBackupInfo { SizeKb = 2048 }.SizeDisplay.Should().Be("2 MB");
        new Core.Models.RemoteBackupInfo { SizeKb = 1536 * 1024 }.SizeDisplay.Should().Be("1.5 GB");
    }

    [Fact]
    public void 只有可恢复的阻断项才重试()
    {
        var serviceDown = new DeployHealthReport();
        serviceDown.Items.Add(new DeployCheckItem { Name = "服务状态", Ok = false, Blocking = true, Retryable = true });
        serviceDown.ShouldRetry.Should().BeTrue("服务还在启动中，等一会儿可能就 active 了");

        var emptyDir = new DeployHealthReport();
        emptyDir.Items.Add(new DeployCheckItem { Name = "安装目录内容", Ok = false, Blocking = true, Retryable = false });
        emptyDir.ShouldRetry.Should().BeFalse("目录为空等多久都不会变");

        var onlyWarning = new DeployHealthReport();
        onlyWarning.Items.Add(new DeployCheckItem { Name = "磁盘", Ok = false, Blocking = false, Retryable = true });
        onlyWarning.ShouldRetry.Should().BeFalse("告警项不触发重试");
    }
}
