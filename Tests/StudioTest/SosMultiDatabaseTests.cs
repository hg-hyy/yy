using Agent.Tools;
using Core.Models;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// SOS 多产品库（2026-11-20 报障）：配了「1.产品研发」「E1.数采网关」两个产品库，
/// 同一个路径在前者 401、在后者能取到文件，而旧实现只认 `SosConfig.Alias` 一个库 ⇒
/// Agent 回"文件不存在"，用户以为文档丢了。
///
/// <para>要钉住三件事：① 两个已配置库都进候选；② 显式换库走别名或 ini 路径都行
/// （协议层 `UsePath=true` 才按路径登录，否则只认别名）；③ 换库靠克隆配置，不能改原实例。</para>
/// </summary>
[Collection("SosToolsStatic")]
public class SosMultiDatabaseTests
{
    private static SosConfig TwoProductConfig()
    {
        var cfg = new SosConfig
        {
            Alias = "E1.数采网关",
            Database = @"G:\DataBase\safedevice\srcsafe.ini",
            UseAlias = true,
            UsePath = false,
        };
        cfg.MultiActiveDatabasesStr = "1.产品研发\r\nE1.数采网关";
        return cfg;
    }

    [Fact]
    public void 配了两个产品库_两个都进候选且当前库排第一()
    {
        var cfg = TwoProductConfig();
        SosTools.Init(new SosCommandService { Config = cfg });

        var labels = SosTools.DatabaseCandidates("").Select(x => x.Label).ToList();

        labels.Should().Equal("E1.数采网关", "1.产品研发");
    }

    [Fact]
    public void 显式指定ini路径_走UsePath且标签取库目录名()
    {
        SosTools.Init(new SosCommandService { Config = TwoProductConfig() });

        var list = SosTools.DatabaseCandidates(@"G:\DataBase\jichuchanpin\srcsafe.ini");

        list.Should().ContainSingle();
        list[0].Label.Should().Be("jichuchanpin");
        list[0].Service.Config!.UsePath.Should().BeTrue();
        list[0].Service.Config!.Database.Should().Be(@"G:\DataBase\jichuchanpin\srcsafe.ini");
    }

    [Fact]
    public void 显式指定别名_只换别名且不污染原配置()
    {
        var cfg = TwoProductConfig();
        SosTools.Init(new SosCommandService { Config = cfg });

        var list = SosTools.DatabaseCandidates("1.产品研发");

        list.Should().ContainSingle();
        list[0].Label.Should().Be("1.产品研发");
        list[0].Service.Config!.UseAlias.Should().BeTrue();
        list[0].Service.Config!.Alias.Should().Be("1.产品研发");

        // 原实例必须原样：工具是并发调用的，就地改 Config 会把别的请求也带到新库
        cfg.Alias.Should().Be("E1.数采网关");
        cfg.UsePath.Should().BeFalse();
    }
}

[CollectionDefinition("SosToolsStatic", DisableParallelization = true)]
public class SosToolsStaticCollection { }
