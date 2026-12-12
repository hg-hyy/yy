using System;
using System.Collections.Generic;
using System.Linq;
using Agent.Tools;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// P2（2026-11-15）子 Agent 独立授权的纯函数单测。
/// 与 verify-subagent 的 T23 分工：这里验**行为**，那边验**三处接线没漂移**。
/// </summary>
public class SubAgentToolGrantTests
{
    private static AgentDescriptor D(string key, params string[] tools)
        => new() { Key = key, Tools = tools };

    private static IReadOnlySet<string> Set(params string[] names)
        => new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void BuildGrantedNames_UnionOfDeclarations_IsDeduplicatedAndCaseInsensitive()
    {
        var granted = SubAgentToolGrant.BuildGrantedNames(
            [D("security-scanner", "StartSecurityScan", "GetScanReport"),
             D("ops-runner", "SendTerminalCommand", "startsecurityscan")],
            null, null);

        granted.Count.Should().Be(3);
        granted.Contains("STARTSecurityScan").Should().BeTrue();
        granted.Contains("SendTerminalCommand").Should().BeTrue();
    }

    [Fact]
    public void BuildGrantedNames_DisabledAgentDoesNotContributeTools()
    {
        var granted = SubAgentToolGrant.BuildGrantedNames(
            [D("a", "ToolA"), D("b", "ToolB")], ["B"], null);

        granted.Should().BeEquivalentTo(new[] { "ToolA" });
    }

    [Fact]
    public void BuildGrantedNames_GlobalDenyWinsOverDeclaration()
    {
        var granted = SubAgentToolGrant.BuildGrantedNames(
            [D("a", "ToolA", "RunShellCommand")], null, ["runshellcommand"]);

        granted.Contains("ToolA").Should().BeTrue();
        granted.Contains("RunShellCommand").Should().BeFalse();
    }

    [Fact]
    public void NormalizeDisabled_NullIsEmptyAndCaseInsensitive()
    {
        SubAgentToolGrant.NormalizeDisabled(null).Should().BeEmpty();
        SubAgentToolGrant.NormalizeDisabled(["RunShellCommand"]).Contains("RUNSHELLCOMMAND").Should().BeTrue();
    }

    [Fact]
    public void IsPoolAllowed_DefinitionDeclares_ButParentWhitelistDoesNot_IsGranted()
    {
        // ★ P2 的核心场景：聊天模式没勾任何领域工具，安全扫描员仍按定义独立授权。
        var granted = Set("StartSecurityScan");
        var parentChat = new List<string> { "ReadFile", "AskUser" };

        SubAgentToolGrant.IsPoolAllowed("StartSecurityScan", granted, parentChat, Set(), false)
            .Should().BeTrue();
        SubAgentToolGrant.IsPoolAllowed("StartSecurityScan", granted, parentChat, Set(), true)
            .Should().BeFalse("strict 开关 = 回到 v1 的父白名单子集语义");
    }

    [Fact]
    public void IsPoolAllowed_StrictMode_StillAllowsParentEnabledTools()
    {
        SubAgentToolGrant.IsPoolAllowed("ReadFile", Set("ReadFile"), ["ReadFile"], Set(), true)
            .Should().BeTrue();
    }

    [Fact]
    public void IsPoolAllowed_UndeclaredOrGloballyDenied_IsRejected()
    {
        var granted = Set("StartSecurityScan", "RunShellCommand");
        var blocked = Set("RunShellCommand");

        SubAgentToolGrant.IsPoolAllowed("GenerateTestPlan", granted, null, blocked, false)
            .Should().BeFalse("没有定义声明 = 不授权，不许「不认识就常挂」");
        SubAgentToolGrant.IsPoolAllowed("RunShellCommand", granted, null, blocked, false)
            .Should().BeFalse("全局否决优先于定义声明");
        SubAgentToolGrant.IsPoolAllowed("", granted, null, blocked, false).Should().BeFalse();
    }

    [Fact]
    public void MayConstruct_ChildDeclarationCannotBeCutByParentWhitelist()
    {
        var granted = Set("StartSecurityScan");
        var parentChat = new List<string> { "ReadFile" };

        SubAgentToolGrant.MayConstruct("StartSecurityScan", parentChat, granted)
            .Should().BeTrue("构造期漏了这一条，独立授权就只是纸面文章");
        SubAgentToolGrant.MayConstruct("SosSomething", parentChat, granted).Should().BeFalse();
        SubAgentToolGrant.MayConstruct("AnythingAtAll", null, granted)
            .Should().BeTrue("空 filterTools 的全量回退（启动竞态防御）不许被 P2 弄丢");
    }

    [Fact]
    public void FilterPoolNames_KeepsOrderAndOnlyGranted()
    {
        var result = SubAgentToolGrant.FilterPoolNames(
            ["ReadFile", "StartSecurityScan", "GenerateTestPlan", "GetScanReport"],
            Set("StartSecurityScan", "GetScanReport"),
            new List<string> { "ReadFile" },
            Set(), false);

        result.Should().Equal("StartSecurityScan", "GetScanReport");
    }

    [Fact]
    public void FilterPoolNames_GlobalDenyAppliesToWholePool()
    {
        SubAgentToolGrant.FilterPoolNames(
            ["StartSecurityScan", "GetScanReport"],
            Set("StartSecurityScan", "GetScanReport"),
            null, Set("startsecurityscan"), false)
            .Should().Equal("GetScanReport");
    }
}
