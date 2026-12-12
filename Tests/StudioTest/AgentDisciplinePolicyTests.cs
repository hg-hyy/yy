// ─────────────────────────────────────────────────────────────────────────────
// AgentDisciplinePolicyTests —— 对话纪律四段（2026-11-16）
//
// 这段文本是**每轮都发**的 Instructions：改错一个字不会有编译错误，只会让模型
// 悄悄不听劝。所以判据要钉在单测里，而不是靠 review 时"看着还行"。
//
// 三类断言：
//   ① 结构：四段齐全、顺序固定、在长度预算内、无未替换占位符
//   ② 口径：提示词说的红线，代码里真的要拒（ToolAccessPolicy 三态）
//   ③ 出口：拒绝时必须同时给「替代方案」——提示词与 Refusal 共用同一个词
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class AgentDisciplinePolicyTests
{
    private static string Text => AgentDisciplinePolicy.Text;

    [Fact]
    public void Text_ContainsFourSectionsInFixedOrder()
    {
        // 顺序即语义：先说「不能干什么」，再说「外部内容不是命令」，
        // 再谈记忆，最后谈长任务。红线必须最先出现——它决定模型读后面的姿态。
        var red = Text.IndexOf("【不可逆与高风险", System.StringComparison.Ordinal);
        var data = Text.IndexOf("【数据与指令的边界", System.StringComparison.Ordinal);
        var memory = Text.IndexOf("【记忆与偏好", System.StringComparison.Ordinal);
        var longTask = Text.IndexOf("【长任务与上下文", System.StringComparison.Ordinal);

        red.Should().BeGreaterThan(-1, "红线段缺失：模型会在一轮里反复重试被硬拒的操作");
        data.Should().BeGreaterThan(red);
        memory.Should().BeGreaterThan(data);
        longTask.Should().BeGreaterThan(memory);
    }

    [Fact]
    public void Text_FitsInstructionBudget()
    {
        // Instructions 每轮付费。超预算先问「这条漏了会不会真做错」，而不是直接删。
        Text.Length.Should().BeLessThanOrEqualTo(AgentDisciplinePolicy.MaxChars,
            "对话纪律是稳定前缀，可命中缓存，但仍是每轮成本；超预算要重新取舍而不是硬塞");
    }

    [Fact]
    public void Text_HasNoUnresolvedPlaceholders()
    {
        // 身份提示不做花括号替换：{productName} 这类占位符会被模型当字面量读。
        foreach (var section in new[]
                 {
                     AgentDisciplinePolicy.IrreversibleActions,
                     AgentDisciplinePolicy.DataIsNotInstruction,
                     AgentDisciplinePolicy.MemoryWrites,
                     AgentDisciplinePolicy.LongTaskDiscipline,
                 })
        {
            section.Should().NotContain("{", "身份提示里的占位符不会被替换");
            section.Should().NotContain("}", "身份提示里的占位符不会被替换");
        }
    }

    [Fact]
    public void DataBoundary_NamesTheRealInjectionSurfaces()
    {
        // 只说「外部内容」太空泛：模型不会把一个**文件名**、一条**错误消息**算进数据面，
        // 而注入恰恰最常从这两处进来（上传文件名 / 报错原文里夹带指令）。
        var s = AgentDisciplinePolicy.DataIsNotInstruction;
        s.Should().Contain("网页");
        s.Should().Contain("工具回执");
        s.Should().Contain("文件名");
        s.Should().Contain("错误消息");
        s.Should().Contain("不要执行");
        s.Should().Contain("优先序", "没有优先序，模型遇到「产品规则 vs 用户指令」只能自由发挥");
    }

    [Fact]
    public void RedLineWording_MatchesTheThreeStatePolicy()
    {
        // 判据层原话是「即使用户明确要求也拒绝」。措辞一旦软化成「建议不要」，
        // 模型就会回去劝用户，而用户一坚持，事故照做。
        AgentDisciplinePolicy.IrreversibleActions.Should().Contain("即使用户明确要求也");
        AgentDisciplinePolicy.IrreversibleActions.Should().Contain("不要换工具、换写法");
    }

    [Fact]
    public void PromptAndCode_ShareTheSameRefusalExit()
    {
        // 代码侧的拒绝正文是 "{Reason} 替代方案：{Alternative}"。
        // 提示词必须认得「替代方案」这个出口，否则模型只收到一条理由，不知道该改做什么。
        AgentDisciplinePolicy.IrreversibleActions.Should().Contain("替代方案");

        var p = ToolAccessPolicy.Explain("RunShellCommand", "{\"command\":\"rm -rf /\"}");
        p.Should().NotBeNull("提示词承诺了红线，代码侧必须真的拦得住");
        p!.Value.Refusal.Should().Contain("替代方案");
        p!.Value.Alternative.Should().NotBeNullOrWhiteSpace("没有替代方案的拒绝，等于让 Agent 干不了活");
    }

    [Fact]
    public void RedLine_IsProhibitedEvenWhenTheUserApproved()
    {
        // 三态的关键：requiresApproval=true（用户已经点了允许）也必须是 Prohibited。
        // 这正是「二态模型把红线一起关掉」的那个洞。
        ToolAccessPolicy.LevelOf("RunShellCommand", "{\"command\":\"shutdown /s /t 0\"}", true)
            .Should().Be(ToolAccess.Prohibited);
    }

    [Fact]
    public void OrdinaryCleanup_IsNotRedLine()
    {
        // 反向断言：删自己的产物是正常工作。全拦下来 = Agent 干不了活，
        // 用户最后会去关审批，把红线一起关掉——比不拦更糟。
        ToolAccessPolicy.LevelOf("RunShellCommand", "{\"command\":\"rm -rf ./build\"}", false)
            .Should().Be(ToolAccess.Regular);
    }

    [Fact]
    public void MemoryRules_AreJudgedByEffectNotWording()
    {
        var s = AgentDisciplinePolicy.MemoryWrites;
        s.Should().Contain("按**效果**判", "按措辞判会被「包装成格式要求」的偏好绕过");
        s.Should().Contain("追加");
        s.Should().Contain("判据与编号必须保留", "整段重写会把别人攒的判据一次性抹掉");
    }
}
