// ─────────────────────────────────────────────────────────────────────────────
// ChatBridgeToolRegistrationTests —— 桥接工具「界面 = 能力」的护栏（2026-11-01）
//
// 背景：ChatAgentOrchestrationTools 里 14 个工具只有 11 个进了 AgentFactory 的
// _alltools；ForceStepPass / StopAllTests 被 TestBridgeProvider 的失败提示和
// role.md 明确要求模型调用，实际却不存在；RetryCurrentStep 与 ProceedToNextStep
// 语义重叠。聊天面板又是未过滤反射，把死工具照样列成可勾选框 —— 用户勾了不生效。
//
// 这里锁住：注册名单 == 类上带 [Description] 的公开方法，不多不少。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Providers;
using Agent.Tools;
using FluentAssertions;
using System.Reflection;
using Xunit;

namespace StudioTest;

public class ChatBridgeToolRegistrationTests
{
    private static List<string> RegisteredNames()
        => AgentFactoryTools.GetOrchestrationTools(new ChatAgentOrchestrationTools(new TestBridgeProvider()))
            .Select(t => t.Name)
            .ToList();

    private static List<string> DescribedMethodNames()
        => typeof(ChatAgentOrchestrationTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Where(m => m.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>() != null)
            .Select(m => m.Name)
            .ToList();

    [Fact]
    public void RegisteredTools_ShouldMatchEveryToolInTheClass()
    {
        RegisteredNames().Should().BeEquivalentTo(DescribedMethodNames(),
            "带 [Description] 的方法就是模型可见的工具，注册名单必须一个不漏、也不多");
    }

    [Fact]
    public void PromptPromisedTools_ShouldBeRegistered()
    {
        var names = RegisteredNames();

        // TestBridgeProvider.ProvideAIContextAsync 在失败步骤提示里明确让模型调它
        // （方法名必须与模型看到的工具名一致：AIFunctionFactory 会去掉 Async 后缀）
        names.Should().Contain("ForceStepPass");

        // role.md 的「紧急熔断」明确让模型调它
        names.Should().Contain("StopAllTests");
    }

    [Fact]
    public void RetryCurrentStep_ShouldBeGone_NotJustUnregistered()
    {
        // 与 ProceedToNextStep（发 Resume）完全重叠，删干净避免面板再列出
        typeof(ChatAgentOrchestrationTools)
            .GetMethod("RetryCurrentStep", BindingFlags.Public | BindingFlags.Instance)
            .Should().BeNull();

        DescribedMethodNames().Should().NotContain("RetryCurrentStep");
    }

    [Fact]
    public void RegisteredNames_ShouldBeUnique()
    {
        // 同名工具进 _alltools 会让白名单过滤按名字命中多个实例
        RegisteredNames().Should().OnlyHaveUniqueItems();
    }
}
