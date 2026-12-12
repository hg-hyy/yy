using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 凭据卫生 P0（2026-11-18）。
///
/// <para>要证明三件事：
/// ① **新建对象不再自带口令**（旧版本 HostTarget.Password 的默认值是一个真实口令，
/// "添加主机"弹窗一打开就填好了别人的密码）；
/// ② **老配置能被清理**，但只清"仍然是旧默认值"的那几项（用户自己填过的一律不动）；
/// ③ 清理是幂等的（不会每次加载都写盘）。</para>
///
/// <para>⚠ 这组测试里**不出现任何真实口令**：判定名单用 SHA-256 指纹验证，
/// 行为验证用注入的假判定。清理凭据的代码自己变成凭据泄露源是最糟的一种蠢。</para>
/// </summary>
public class CredentialHygieneTests
{
    [Fact]
    public void NewObjectsDoNotCarryPasswords()
    {
        new HostTarget().Password.Should().BeEmpty("旧默认值是真实口令，等于每次新增主机都泄露一次");
        new HostTarget().PrivateKeyPassphrase.Should().BeEmpty();

        new DeployConfig().Password.Should().BeEmpty();
        new DeployConfig().DbPassword.Should().BeEmpty();

        new UserConfig().Password.Should().BeEmpty();

        var wecom = new WeChatConfig();
        wecom.WeComSecret.Should().BeEmpty();
        wecom.WeComAccessToken.Should().BeEmpty();
        wecom.CallbackToken.Should().BeEmpty();
        wecom.CallbackEncodingAesKey.Should().BeEmpty();
    }

    [Fact]
    public void LegacyHashListIsNotEmpty()
        => LegacyCredentialDefaults.KnownCount.Should().BeGreaterThan(0,
            "名单空了 ⇒ 老配置里的旧默认值永远清不掉");

    [Fact]
    public void IsLegacyHash_IscaseInsensitiveAndRejectsJunk()
    {
        // 只验证"名单查询"这件事本身：任一有效条目都该命中（大小写不敏感），垃圾不命中
        LegacyCredentialDefaults.IsLegacyHash("0000000000000000").Should().BeFalse();
        LegacyCredentialDefaults.IsLegacyHash("").Should().BeFalse();
        LegacyCredentialDefaults.IsLegacyHash(null).Should().BeFalse();
        LegacyCredentialDefaults.IsLegacyHash("E134A4E2E7B6AF54").Should()
            .Be(LegacyCredentialDefaults.IsLegacyHash("e134a4e2e7b6af54"), "大小写不敏感");
    }

    [Fact]
    public void IsLegacyDefault_OrdinaryPasswordsAreNotLegacy()
    {
        LegacyCredentialDefaults.IsLegacyDefault("用户自己设的口令").Should().BeFalse();
        LegacyCredentialDefaults.IsLegacyDefault("").Should().BeFalse();
        LegacyCredentialDefaults.IsLegacyDefault(null).Should().BeFalse();
    }

    [Fact]
    public void Scrub_ClearsOnlyMatchingFields()
    {
        var config = new ConfigModel();
        config.HostTargets.Add(new HostTarget { Password = "OLD", PrivateKeyPassphrase = "KEEP" });
        config.DeployConfig.Password = "OLD";
        config.DeployConfig.DbPassword = "KEEP";
        config.UserConfig.Password = "OLD";
        config.WeComConfig.WeComSecret = "OLD";
        config.WeComConfig.CallbackToken = "KEEP";

        int cleared = LegacyCredentialDefaults.Scrub(config, v => v == "OLD");

        cleared.Should().Be(4);
        config.HostTargets[0].Password.Should().BeEmpty();
        config.HostTargets[0].PrivateKeyPassphrase.Should().Be("KEEP", "用户自己填的不许动");
        config.DeployConfig.Password.Should().BeEmpty();
        config.DeployConfig.DbPassword.Should().Be("KEEP");
        config.UserConfig.Password.Should().BeEmpty();
        config.WeComConfig.WeComSecret.Should().BeEmpty();
        config.WeComConfig.CallbackToken.Should().Be("KEEP");
    }

    [Fact]
    public void Scrub_IsIdempotent()
    {
        var config = new ConfigModel();
        config.HostTargets.Add(new HostTarget { Password = "OLD" });

        LegacyCredentialDefaults.Scrub(config, v => v == "OLD").Should().Be(1);
        LegacyCredentialDefaults.Scrub(config, v => v == "OLD").Should().Be(0, "第二次没有可清的 ⇒ 不该触发落盘");
    }

    [Fact]
    public void Scrub_NullConfigIsSafe()
        => LegacyCredentialDefaults.Scrub(null).Should().Be(0);

    [Fact]
    public void Scrub_WithRealList_LeavesNormalConfigAlone()
    {
        var config = new ConfigModel();
        config.HostTargets.Add(new HostTarget { Password = "我的密码" });

        LegacyCredentialDefaults.Scrub(config).Should().Be(0, "真实名单里没有这个值 ⇒ 一个字段都不清");
        config.HostTargets[0].Password.Should().Be("我的密码");
    }
}
