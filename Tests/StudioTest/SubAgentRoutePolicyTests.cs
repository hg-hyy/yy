using System;
using System.Collections.Generic;
using System.Linq;
using Agent.Services;
using Agent.Tools;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// P1「确定性委派路由」的看门人（2026-11-15）。
///
/// 背景：主 Agent 从 3 个定义扩到 6 个之后，靠模型自己从目录里挑人既不准又多一轮推理。
/// SubAgentRoutePolicy 直接复用 ToolRoutingCatalog.MatchGroups + IntentLexicon 的委派词，
/// 零额外 LLM 调用给出「建议派给谁」。这里钉住：覆盖、确定性、不误伤、以及能力过滤。
/// </summary>
public class SubAgentRoutePolicyTests
{
    private static IReadOnlySet<string> Set(params string[] names)
        => new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void EveryDefaultAgent_HasAtLeastOneDeterministicProbe()
    {
        SubAgentRoutePolicy.AllAgentKeys.Should().HaveCount(8);
        SubAgentRoutePolicy.AllAgentKeys.Should().OnlyHaveUniqueItems();
        SubAgentRoutePolicy.KeysWithoutAnyProbe().Should().BeEmpty(
            "新增定义却没接路由 = 它只会出现在全量目录里，等于没接进派发体系");
    }

    [Fact]
    public void Recommend_MapsEachDomain_ToTheRightAgent()
    {
        SubAgentRoutePolicy.Recommend("执行用例：把登录用例集跑一遍")
            .Should().Contain(SubAgentRoutePolicy.TestExecutor);
        SubAgentRoutePolicy.Recommend("帮我生成一批测试用例")
            .Should().Contain(SubAgentRoutePolicy.ArtifactBuilder);
        SubAgentRoutePolicy.Recommend("画一张电气原理图并校验")
            .Should().Contain(SubAgentRoutePolicy.ElectricalDrafting);
        SubAgentRoutePolicy.Recommend("起扫并看扫描报告")
            .Should().Contain(SubAgentRoutePolicy.SecurityScanner);
        SubAgentRoutePolicy.Recommend("ssh 连一下远程主机看看磁盘")
            .Should().Contain(SubAgentRoutePolicy.OpsRunner);
        SubAgentRoutePolicy.Recommend("写一段 PLC 梯形图，配一份 IO 表")
            .Should().Contain(SubAgentRoutePolicy.ControlEngineer);
        SubAgentRoutePolicy.Recommend("分析这份 PRD 的需求，梳理测试点与疑问")
            .Should().Contain(SubAgentRoutePolicy.RequirementsAnalyst);
        SubAgentRoutePolicy.Recommend("读一下系统架构与设计方案，理清模块和接口")
            .Should().Contain(SubAgentRoutePolicy.ArchitectureReader);
    }

    [Fact]
    public void RequirementsAndArchitecture_WordSetsDoNotOverfire()
    {
        // 普通聊天里「这个需求怎么实现」不该触发需求分析师（AND 组拦住单词误报）；
        // 「梳理模块」触发架构阅读，「梳理需求」触发需求分析 —— 词集不重叠。
        SubAgentRoutePolicy.Recommend("这个需求怎么实现")
            .Should().NotContain(SubAgentRoutePolicy.RequirementsAnalyst,
                "单词「需求」不构成委派信号");
        SubAgentRoutePolicy.Recommend("梳理需求里的测试点")
            .Should().Contain(SubAgentRoutePolicy.RequirementsAnalyst);
        SubAgentRoutePolicy.Recommend("梳理一下各模块的依赖")
            .Should().Contain(SubAgentRoutePolicy.ArchitectureReader);
    }

    [Fact]
    public void DraftingAndControl_AreNotConfused()
    {
        // 「出图」走绘图员，「PLC 逻辑」走自控工程师：两个词集不重叠，别派错人
        SubAgentRoutePolicy.Recommend("出一张接线图")
            .Should().Contain(SubAgentRoutePolicy.ElectricalDrafting)
            .And.NotContain(SubAgentRoutePolicy.ControlEngineer);
        SubAgentRoutePolicy.Recommend("整理 IO 表和位号规则")
            .Should().Contain(SubAgentRoutePolicy.ControlEngineer)
            .And.NotContain(SubAgentRoutePolicy.ElectricalDrafting);
    }

    [Fact]
    public void Recommend_IsDeterministic_Deduplicated_AndInStableOrder()
    {
        const string text = "起扫并看扫描报告，顺便生成一批测试用例";
        var a = SubAgentRoutePolicy.Recommend(text);
        var b = SubAgentRoutePolicy.Recommend(text);

        a.Should().Equal(b, "同一句话每轮给出的结论必须逐字一致，否则前缀缓存被打散");
        a.Should().OnlyHaveUniqueItems();
        var positions = a.Select(k => Array.IndexOf(SubAgentRoutePolicy.AllAgentKeys, k)).ToArray();
        positions.Should().BeInAscendingOrder("输出顺序固定取 AllAgentKeys，不跟 HashSet 枚举顺序走");
    }

    [Fact]
    public void PlainChat_ProducesNoRecommendation()
    {
        // 派发提示只在命中领域时注入；普通问答必须零成本（空 Instructions）
        SubAgentRoutePolicy.Recommend("").Should().BeEmpty();
        SubAgentRoutePolicy.Recommend("   ").Should().BeEmpty();
        SubAgentRoutePolicy.Recommend("帮我读一下这个项目的配置文件，然后生成一份说明")
            .Should().BeEmpty("泛化词 RouteGeneral / RouteCommand 不许接进派发，否则每轮都劝主 Agent 派活");
    }

    [Fact]
    public void BuildHint_IsEmptyWithoutKeys_AndCarriesTheMarkerOtherwise()
    {
        SubAgentRoutePolicy.BuildHint(Array.Empty<string>()).Should().BeEmpty();
        SubAgentRoutePolicy.BuildHint(null!).Should().BeEmpty();

        var hint = SubAgentRoutePolicy.BuildHint([SubAgentRoutePolicy.SecurityScanner]);
        hint.Should().StartWith(SubAgentRoutePolicy.HintMarker);
        hint.Should().Contain(SubAgentRoutePolicy.SecurityScanner);
        hint.Should().Contain("ListSubAgents", "提示要提醒主 Agent 复核「本次不可用」");
        hint.Should().Contain("别硬派", "建议不是命令，一步能做完的活不许硬派");
    }

    [Fact]
    public void HasUsableTools_RespectsParentWhitelist_AndSpecialTools()
    {
        var descriptor = new AgentDescriptor
        {
            Key = "security-scanner",
            Tools = ["StartSecurityScan", "GetScanReport", "ReadWorkspace", "PostWorkspace"],
        };

        SubAgentRoutePolicy.HasUsableTools(descriptor, Set("StartSecurityScan")).Should().BeTrue();
        SubAgentRoutePolicy.HasUsableTools(descriptor, Set("ReadFile")).Should().BeFalse(
            "黑板一直可用，但只有黑板 = 没有领域能力；目录不误报黑板≠路由该把它算成能力");
        SubAgentRoutePolicy.HasUsableTools(descriptor, Set("GetScanReport")).Should().BeTrue(
            "白名单里有一个真正的领域工具就够了");
        SubAgentRoutePolicy.HasUsableTools(descriptor, Set("TodoRead")).Should().BeFalse(
            "聊天模式一个扫描工具都没勾 → 不该推荐派安全扫描，派了必然空跑");

        var onlyBoard = new AgentDescriptor { Key = "x", Tools = ["ReadWorkspace", "PostWorkspace"] };
        SubAgentRoutePolicy.HasUsableTools(onlyBoard, Set("TodoRead")).Should().BeFalse(
            "只会读写黑板的定义干不了实际的活；目录不误报黑板≠路由该把它算成能力");
        SubAgentRoutePolicy.HasUsableTools(
            new AgentDescriptor { Key = "x", Tools = ["ReadWorkspace", "GetScanReport"] },
            Set("GetScanReport")).Should().BeTrue();
    }

    [Fact]
    public void SpecialTools_IsTheSingleSourceForBothCatalogAndRouting()
    {
        // CatalogForPrompt 判「本次不可用」、委派路由判「能不能派」必须读同一份名单
        AgentRegistry.SpecialTools.Should().Contain("ReadWorkspace").And.Contain("PostWorkspace")
            .And.Contain("RunSubAgent").And.Contain("ListSubAgents");
        AgentRegistry.UnknownTools(
            new AgentDescriptor { Key = "x", Tools = ["StartSecurityScan", "ReadWorkspace"] },
            Set("StartSecurityScan").ToArray())
            .Should().ContainSingle().Which.Should().Be("ReadWorkspace");
    }

    [Fact]
    public void DispatchIntents_AreRoutingHints_NotToolMountingGroups()
    {
        ToolRoutingCatalog.Groups.Should().NotContainKey(IntentLexicon.DispatchControl);
        ToolRoutingCatalog.Groups.Should().NotContainKey(IntentLexicon.DispatchDrafting);
        IntentLexicon.Flat(IntentLexicon.DispatchControl).Should().NotBeEmpty();
        IntentLexicon.Flat(IntentLexicon.DispatchDrafting).Should().NotBeEmpty();
        IntentLexicon.MissingRoutingIntents(ToolRoutingCatalog.Groups.Keys).Should().BeEmpty(
            "新增委派词不许把 24 个工具挂载组的触发词挤掉");
    }

    [Fact]
    public void SecurityScanGroup_AlsoCoversTheThreeRegistryOnlyTools()
    {
        // P0 差集只比 ChatModeCatalog，漏了这三个「注册了但不在模式默认清单」的安全工具。
        // ★ 2026-12-06：18→7 合并后，判据改为"7 个合并入口都归组且在 AllKnownNames 里"。
        var secTools = new[]
        {
            "SecConnect", "SecScan", "SecTargets", "SecReport",
            "SecAnalyze", "SecFalsePositive", "SecThirdParty",
        };
        ToolRoutingCatalog.Groups[IntentLexicon.RouteSecurityScan].Should().Contain(secTools);
        ToolRoutingCatalog.AllKnownNames().Should().Contain(secTools);
    }
}
