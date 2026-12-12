using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 安装脚本交互应答（2026-11-20）。
///
/// <para>这几条都是"装到一半才发现"的形态：密码提示认不出 ⇒ 3 分钟后被判超时；
/// 备份数字选择写死 0 ⇒ 勾了备份也不备份；未知 [y/n] 一律答 n 却报成功。</para>
/// </summary>
public class InstallInteractionTests
{
    // ── 数据库密码 ──────────────────────────────────────

    [Theory]
    [InlineData("请输入 gaussdb 的密码:")]
    [InlineData("请输入数据库密码：")]                 // 全角冒号
    [InlineData("gaussdb密码:")]
    [InlineData("Please enter the password for gaussdb:")]
    [InlineData("Database password: ")]
    public void 各种密码提示都能识别(string line)
    {
        var d = InstallInteraction.Decide(line, false, false, "P@ssw0rd", 0);

        d.Kind.Should().Be(InstallInteraction.Kind.Password);
        d.Answer.Should().Be("P@ssw0rd");
        d.FailReason.Should().BeNull();
    }

    [Fact]
    public void 没配密码时立刻失败而不是发空行()
    {
        var d = InstallInteraction.Decide("请输入数据库密码:", false, false, "", 0);

        d.Kind.Should().Be(InstallInteraction.Kind.Password);
        d.Answer.Should().BeNull();
        d.FailReason.Should().Contain("数据库密码为空");
    }

    [Fact]
    public void 密码被连续问三次判为密码错()
    {
        // 已答过 3 次又来问 ⇒ 不再发同一个密码（会一直错到超时）
        var d = InstallInteraction.Decide("请输入数据库密码:", false, false, "wrong", 3);

        d.FailReason.Should().Contain("连续询问 3 次");
        d.Answer.Should().BeNull();
    }

    [Theory]
    [InlineData("确认密码强度是否足够")]
    [InlineData("Press any key to continue")]
    public void 不是密码提示的不要误发密码(string line)
    {
        InstallInteraction.Decide(line, false, false, "P@ss", 0).Kind
            .Should().Be(InstallInteraction.Kind.None);
    }

    // ── 备份：必须跟随配置 ───────────────────────────────

    [Theory]
    [InlineData(true, "1")]
    [InlineData(false, "0")]
    public void 备份数字选择跟随AutoBackup(bool autoBackup, string expected)
    {
        var d = InstallInteraction.Decide("请选择(0: 不备份, 1: 备份):", autoBackup, false, null, 0);

        d.Kind.Should().Be(InstallInteraction.Kind.BackupChoice);
        d.Answer.Should().Be(expected, "旧实现写死答 0，勾了备份也不备份");
    }

    [Fact]
    public void 全角冒号与空格也能匹配备份选项()
    {
        var d = InstallInteraction.Decide("请选择（0：不备份，1：备份）：", true, false, null, 0);
        d.Answer.Should().Be("1");
    }

    [Theory]
    [InlineData("请选择(0: 不保留, 1: 保留):", "1")]
    [InlineData("请选择(0: 否-覆盖, 1: 是-保留):", "1")]
    [InlineData("请选择(0: DPDK, 1: USB):", "0")]
    public void 其他数字选择保持原有保守默认(string line, string expected)
    {
        InstallInteraction.Decide(line, false, false, null, 0).Answer.Should().Be(expected);
    }

    // ── 旧配置 / 未知确认 ────────────────────────────────

    [Theory]
    [InlineData(true, "y")]
    [InlineData(false, "n")]
    public void 使用旧配置跟随设置(bool oldConfig, string expected)
    {
        var d = InstallInteraction.Decide("是否使用安装配置 [y/n]", true, oldConfig, null, 0);
        d.Kind.Should().Be(InstallInteraction.Kind.UseOldConfig);
        d.Answer.Should().Be(expected);
    }

    [Fact]
    public void 未知确认答n且判失败不再谎报成功()
    {
        var d = InstallInteraction.Decide("是否继续安装其他组件 [y/n]", false, false, null, 0);

        d.Kind.Should().Be(InstallInteraction.Kind.UnknownConfirm);
        d.Answer.Should().Be("n");
        d.FailReason.Should().Contain("未识别的确认提示");
    }

    [Fact]
    public void 空行不触发任何应答()
    {
        InstallInteraction.Decide("   ", true, true, "pwd", 0).Kind.Should().Be(InstallInteraction.Kind.None);
    }
}
