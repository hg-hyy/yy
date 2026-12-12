using System;
using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 派发契约的提示词形状（2026-12-11，借鉴 rstack agent-lead 的契约七栏）。
///
/// <para><b>为什么这段值得测</b>：它是"防错得很整齐"的唯一手段 —— 模型对「硬不变量」
/// 不会质疑，所以派活方必须能表达"哪些核实过、哪些还要先验证"。这段文字一旦被
/// 后续重构悄悄删掉，不会有任何报错，只会在某次派发里表现为"它照着一个没核实的假设
/// 一路做到底"。</para>
/// </summary>
public class SubAgentContractPromptTests
{
    [Fact]
    public void Prompt_teaches_how_to_read_the_three_labels()
    {
        var prompt = SubAgentTools.BuildPrompt("把 A 改成 B", "仓库在 D:\\work");

        prompt.Should().Contain("【背景/约束】");
        prompt.Should().Contain("【任务】");
        prompt.Should().Contain("【读法】");

        prompt.Should().Contain("硬不变量", "核实过的事实不能被顺手改");
        prompt.Should().Contain("待核假设", "没验证的要先只读确认");
        prompt.Should().Contain("现场自决", "编号/命名这类别反问");

        prompt.Should().Contain("停下汇报",
            "待核假设不成立时要停，而不是当成事实继续");
    }

    [Fact]
    public void Prompt_says_plain_tasks_are_fine_without_the_labels()
    {
        // 简单任务（"读一下这个文件"）写三栏纯属浪费。必须明确说"没有就按普通任务做"，
        // 否则子代理可能因为找不到小节而反问或空转。
        var prompt = SubAgentTools.BuildPrompt("读一下 README 第一段", null);

        prompt.Should().Contain("没有就按普通任务做");
    }

    [Fact]
    public void Missing_context_does_not_leave_an_empty_header()
    {
        var prompt = SubAgentTools.BuildPrompt("做事", null);

        prompt.Should().NotContain("【背景/约束】", "没背景就别留个空标题让子代理猜");
        prompt.Should().Contain("【任务】");
        prompt.Should().Contain("做事");
    }

    [Fact]
    public void Prompt_still_carries_the_workspace_handoff_instruction()
    {
        // 原有的收尾要求不能被这次改动挤掉：结论/产物路径要写进共享工作区
        var prompt = SubAgentTools.BuildPrompt("做事", "背景");

        prompt.Should().Contain("PostWorkspace");
        prompt.Should().Contain("产物路径");
    }

    [Fact]
    public void Tool_description_guides_the_caller_to_write_sections()
    {
        // 派活方（父 agent）是看 tool Description 决定怎么写的 —— 只改 BuildPrompt
        // 不改这里，父 agent 仍然只会写一句话。
        var src = File.ReadAllText(TestRepo.Root() + "/src/Agent/Tools/SubAgentTools.cs");

        src.Should().Contain("建议分小节写");
        src.Should().Contain("【硬不变量】");
        src.Should().Contain("【待核假设】");
        src.Should().Contain("【现场自决】");
        src.Should().Contain("简单任务不必分", "别把简单任务也逼成七栏");
    }
}
