using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Agent.Middlewares;
using Agent.Providers;
using Agent.Tools;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 「关键词触发的工作流 SOP」与「按意图动态挂载的工具集」必须同源（2026-11-14）。
///
/// 背景：仓库里早有一整套省 token 机制（OnDemandContextProvider 关键词门禁、
/// WorkflowHintsProvider 按意图注入 SOP 片段、ToolSetPolicy 裁自愈 Agent 的 Playwright 工具）。
/// 它们省的都是 Instructions 或另一个 Agent 的工具；这次新增的 ChatAgent 工具路由
/// 让「SOP 里点名的工具」和「请求里真正带的函数」第一次可能不一致 ——
/// 旧判据用 UI 白名单 effectiveFilter（全量清单），会教模型调一个本轮不存在的函数。
///
/// 这里钉住：① 校验源必须是本轮挂载集；② 路由关闭时回退全量；
/// ③ 关键词门禁本身仍生效（RequiredTools 为空的工作流不受影响）。
/// </summary>
public class WorkflowHintsRoutingTests
{
    private const string HintsFile = "src/Agent/Providers/WorkflowHintsProvider.cs";
    private const string FactoryFile = "src/Agent/Services/AgentFactory.cs";

    private static List<AITool> AllTools() => ToolRoutingCatalog.AllKnownNames()
        .Select(n => (AITool)AIFunctionFactory.Create((string x) => x, n, n + " 的说明"))
        .ToList();

    private static ToolRoutingState State()
    {
        var s = new ToolRoutingState { Enabled = true };
        s.SetAllTools(AllTools());
        return s;
    }

    /// <summary>逐行去 // 注释（记忆铁律：不能整段正则去块注释，会吞掉后续代码）。</summary>
    private static string CodeOnly(string relative)
    {
        var raw = File.ReadAllText(Path.Combine(TestRepo.Root(), relative), Encoding.UTF8);
        return string.Join("\n", raw.Replace("\r\n", "\n").Split('\n')
            .Select(line =>
            {
                var idx = line.IndexOf("//", StringComparison.Ordinal);
                return idx < 0 ? line : line[..idx];
            }));
    }

    [Fact]
    public void MountedNames_FollowsIntent_AndAlwaysKeepsTheSelfRescueTool()
    {
        var s = State();

        var idle = s.MountedNamesFor("你好呀");
        idle.Should().Contain("RequestTools", "RequestTools 是按需加载的唯一出口，永远不能被摘掉");
        idle.Should().NotContain("RunPerformanceTest", "闲聊不该挂性能测试工具");

        var perf = s.MountedNamesFor("帮我做个压测，看看并发");
        perf.Should().Contain("RunPerformanceTest", "命中「性能/压测」关键词就要把工具挂上");
    }

    [Fact]
    public void RoutingDisabled_ReturnsFullToolSet_OldBehaviourPreserved()
    {
        var s = State();
        s.Enabled = false;

        var names = s.MountedNamesFor("你好呀");

        foreach (var n in ToolRoutingCatalog.AllKnownNames())
            names.Should().Contain(n, "logs/tool-routing.txt 写 off 时必须完全回到改造前");
    }

    [Fact]
    public void WorkflowWithMissingTools_IsNotInjected_EvenIfWhitelistSaysEnabled()
    {
        var s = State();
        string[] required = ["GetExecutionStatus", "RunPerformanceTest"];

        // 纯问答：两个工具本轮都没挂 ⇒ SOP 不许注入（旧实现只看白名单会注入）
        var idle = s.MountedNamesFor("随便聊聊");
        WorkflowHintsProvider.IsWorkflowAvailable("帮我看看性能", ["性能"], required, idle)
            .Should().BeFalse("挂载集里没有的工具，SOP 提了就是让模型白跑一轮");

        // 所需工具齐了才注入
        var full = new HashSet<string>(ToolRoutingCatalog.AllKnownNames(), StringComparer.OrdinalIgnoreCase);
        WorkflowHintsProvider.IsWorkflowAvailable("性能", ["性能"], required, full)
            .Should().BeTrue();
    }

    [Fact]
    public void KeywordGateStillWorks_ForWorkflowsThatNeedNoTools()
    {
        var s = State();
        var idle = s.MountedNamesFor("你好呀");

        // 「sos / 禅道」两条 RequiredTools 为空：关键词命中即注入，不受工具路由影响
        WorkflowHintsProvider.IsWorkflowAvailable("查一下 sos 文档", ["文档", "sos"], [], idle)
            .Should().BeTrue("关键词门禁本身仍然生效，不能为了省 token 把它一起关掉");
        WorkflowHintsProvider.IsWorkflowAvailable("你好呀", ["文档", "sos"], [], idle)
            .Should().BeFalse("关键词没命中就不注入 —— 这正是按需 Provider 省 token 的地方");
    }

    [Fact]
    public void Factory_PassesTheSameRoutingState_ToWorkflowHints()
    {
        var code = CodeOnly(FactoryFile);

        code.Should().Contain("new WorkflowHintsProvider(effectiveFilter, toolRouting)",
            "必须是同一个 state 实例，否则 SOP 与请求里的工具集又会各算各的");
        code.Should().Contain("toolRouting.SetAllTools(tools)",
            "工具表要在所有 tools.Add 之后定稿");
    }

    [Fact]
    public void WorkflowHints_UsesMountedNames_NotTheFullWhitelist()
    {
        var code = CodeOnly(HintsFile);

        code.Should().Contain("_routing?.MountedNamesFor(userText)");
        code.Should().Contain("IsWorkflowAvailable(userText, w.Keywords, w.RequiredTools, mounted)");
        code.Should().NotContain("_enabledTools.Contains(t)",
            "别把全量白名单判据加回来：那是「提示词承诺了、工具却不在」的老事故");
        code.Should().Contain("?? new HashSet<string>(_enabledTools",
            "子 Agent 等没有 routing 的装配路径仍要能工作（回退旧判据）");
    }

    [Fact]
    public void DefaultNoWhitelist_KeywordGateUsesMountedSet_NotAnEmptyList()
    {
        // 既有缺陷实录：AgentFactory 未设置工具过滤时 effectiveFilter 为 null，
        // 旧 WorkflowHintsProvider(List<string>) 把它退化成空列表，
        // 9/11 条带 RequiredTools 的工作流 SOP 永远不注入 —— 关键词门禁半瘫。
        // 现在校验源是「本轮挂载集」，命中「执行用例」且三个工具都在 ⇒ 应放行。
        var s = State();
        var mounted = s.MountedNamesFor("执行用例");

        WorkflowHintsProvider.IsWorkflowAvailable("执行用例", ["执行", "用例"],
            ["GetExecutionStatus", "GetAvailableTestCases", "RunSelectedTestCases"], mounted)
            .Should().BeTrue("挂载集来自真实工具表，不是那个空列表");

        var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        WorkflowHintsProvider.IsWorkflowAvailable("执行用例", ["执行", "用例"],
            ["GetExecutionStatus"], empty)
            .Should().BeFalse("空集仍应抑制 SOP —— 这条是旧行为的对照");
    }

}
