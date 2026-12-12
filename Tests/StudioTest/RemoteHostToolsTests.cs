using Agent.Tools;
using Core.Enums;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 远程主机（SSH）工具的可测部分.
///
/// <para>真连一台机器没法在单测里做，但**最容易出事的那一行**恰好是纯函数：
/// <see cref="RemoteHostTools.FormatHostList"/> 会把 App 配置里的主机原样打给模型，
/// 而 <see cref="HostTarget"/> 上有 Password 字段。这条测试就是钉死"不许漏密码"。</para>
/// </summary>
public class RemoteHostToolsTests
{
    private static HostTarget Host(string ip, string user, string password = "P@ssw0rd-!") => new()
    {
        Ip = ip,
        User = user,
        Password = password,
        Port = 22,
        DeviceName = "kylin-a",
        GroupId = "SCWG_1",
        Os = HostOs.Kylin,
        Type = HostType.Publish,
    };

    [Fact]
    public void FormatHostList_NeverLeaksPassword()
    {
        var text = RemoteHostTools.FormatHostList(new[] { Host("10.1.1.5", "root") });

        text.Should().NotContain("P@ssw0rd-!");
        text.Should().NotContain("P@ss", "密码进上下文就等于进了日志与请求体");
        text.Should().Contain("10.1.1.5");
        text.Should().Contain("root@10.1.1.5:22");
    }

    [Fact]
    public void FormatHostList_ShowsHostKeyState_AndNextStep()
    {
        var untrusted = Host("10.1.1.5", "root");

        var text = RemoteHostTools.FormatHostList(new[] { untrusted });

        text.Should().Contain("首次连接会记录", "主机密钥没记录时要明说，别让模型以为已经信任了");
        text.Should().Contain("RemoteHostExec", "列完主机要指路，否则模型还得猜用哪个工具");
    }

    [Fact]
    public void FormatHostList_Empty_SaysHowToAddHosts()
    {
        RemoteHostTools.FormatHostList(Array.Empty<HostTarget>())
            .Should().Contain("还没有配置任何主机");
    }

    [Fact]
    public void FormatHostList_TrustedFingerprint_SaysVerified()
    {
        var host = Host("10.1.1.6", "root");
        host.HostKeyFingerprint = "SHA256:abc";

        RemoteHostTools.FormatHostList(new[] { host })
            .Should().Contain("已记录")
            .And.NotContain("首次连接会记录");
    }

    // ── 终端镜像（2026-11-17 定版：结构化执行 + 镜像到终端面板）──────────────

    [Fact]
    public void BuildMirrorText_ShowsWhereWhatAndResult()
    {
        var r = new Tools.Services.HostShellResult("10.1.1.5", 22, "root", "df -h", 0,
            "Filesystem Size Used\n/dev/sda1 40G 20G", "", 123);

        var text = RemoteHostTools.BuildMirrorText(r);

        text.Should().Contain("root@10.1.1.5:22", "看得见在哪台机器上执行");
        text.Should().Contain("$ df -h", "看得见执行了什么");
        text.Should().Contain("exit=0", "看得见成败");
        text.Should().Contain("/dev/sda1");
    }

    [Fact]
    public void BuildMirrorText_TruncatesLongOutput_AndMarksStderr()
    {
        var r = new Tools.Services.HostShellResult("10.1.1.5", 22, "root", "cat big.log", 1,
            new string('x', 9000), "permission denied", 10);

        var text = RemoteHostTools.BuildMirrorText(r, maxChars: 100);

        text.Length.Should().BeLessThan(1000, "终端面板是给人看的，不能把 9 万字符全塞进去");
        text.Should().Contain("已截断");
        text.Should().Contain("[stderr]");
        text.Should().Contain("exit=1");
    }

    [Fact]
    public void FormatHostList_PutsNameFirst_AndSaysIpMayBeRedacted()
    {
        var text = RemoteHostTools.FormatHostList(new[] { Host("10.1.1.5", "root") });

        text.Should().Contain("名称：kylin-a", "名称是脱敏后唯一稳定的标识，必须排在最前");
        text.Should().Contain("请用「名称」");
        text.Should().Contain("IP 可能被脱敏");
    }

    [Fact]
    public void FormatHostList_WarnsAboutUnnamedHosts()
    {
        var host = Host("10.1.1.7", "root");
        host.DeviceName = "";

        var text = RemoteHostTools.FormatHostList(new[] { host });

        text.Should().Contain("未命名", "没名字的主机在脱敏后无法指认，必须提示补名称");
        text.Should().Contain("补上名称");
    }

    [Fact]
    public void PlaceholderDetection_RecognizesRedactedIp()
    {
        RemoteHostTools.LooksLikeRedactedPlaceholder("[IP_1]").Should().BeTrue();
        RemoteHostTools.LooksLikeRedactedPlaceholder("[IP_12]").Should().BeTrue();
        RemoteHostTools.LooksLikeRedactedPlaceholder("  [URL_3] ").Should().BeTrue();
        RemoteHostTools.LooksLikeRedactedPlaceholder("kylin-a").Should().BeFalse();
        RemoteHostTools.LooksLikeRedactedPlaceholder("10.1.1.5").Should().BeFalse();
        RemoteHostTools.LooksLikeRedactedPlaceholder("").Should().BeFalse();
    }

    [Fact]
    public void PlaceholderHint_TellsModelToUseName()
    {
        var text = RemoteHostTools.PlaceholderHint("[IP_1]");

        text.Should().Contain("占位符");
        text.Should().Contain("RemoteHostList");
        text.Should().Contain("名称", "只说「找不到」会让模型换个写法重试");
    }
}
