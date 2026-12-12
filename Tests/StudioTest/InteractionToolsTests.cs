using System.Reflection;
using Agent.Tools;
using ChatModule.ViewModels;
using Core.Enums;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 「Agent 向用户提问」的看门人（2026-11-14，user-questions 通道）。
///
/// 三条核心语义（对话框 UI 本身不测，测它的输入/输出契约）：
///   ① choices 解析：| 分隔、去空、去重、上限 6——选项多到一屏放不下就是反面体验；
///   ② **取消 ≠ 失败**：取消文案绝不能含「失败/未获取」，否则模型会原样重试同一个问题（死循环）；
///   ③ 次数护栏：达到上限后不再弹窗（测试无法真弹 UI，护栏必须在弹窗**之前**生效）。
/// </summary>
public class InteractionToolsTests
{
    [Theory]
    [InlineData("方案 A|方案 B|都不行", new[] { "方案 A", "方案 B", "都不行" })]
    [InlineData(" 甲 | 乙 |甲 ", new[] { "甲", "乙" }, "去空白与去重")]
    [InlineData("a||b", new[] { "a", "b" }, "空项丢弃")]
    public void ParseChoices_SplitsByPipe(string input, string[] expected, string because = "解析规则")
    {
        InteractionTools.ParseChoices(input).Should().BeEquivalentTo(expected, o => o.WithStrictOrdering(), because);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ParseChoices_EmptyMeansFreeText(string? input)
    {
        InteractionTools.ParseChoices(input).Should().BeEmpty();
    }

    [Fact]
    public void ParseChoices_CapsAtSix()
    {
        var parsed = InteractionTools.ParseChoices("1|2|3|4|5|6|7|8|9");
        parsed.Should().HaveCount(6);
    }

    [Fact]
    public void DescribeAnswer_Answer_Prefixed()
    {
        InteractionTools.DescribeAnswer("用方案 B").Should().Be("用户的回答：用方案 B");
        InteractionTools.DescribeAnswer("  带空白的答案  ").Should().Be("用户的回答：带空白的答案");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void DescribeAnswer_Cancelled_NeverLooksLikeFailure(string? answer)
    {
        var text = InteractionTools.DescribeAnswer(answer);

        text.Should().Contain("用户没有回答", "取消必须翻译成『没回答 + 继续的出路』");
        text.Should().Contain("基于现有信息继续", "给模型的是出路，不是错误");
        text.Should().NotContainAny("失败", "✗", "未获取", "重试",
            "★ 这些词会让模型以为提问失败、原样重试同一个问题（死循环）");
    }

    [Fact]
    public async Task AskUser_BlankQuestion_RejectedWithoutDialog()
    {
        var tools = new InteractionTools();
        // 校验在弹窗之前：这里不初始化 MessageBoxEx 也不该抛
        (await tools.AskUser("   ")).Should().Contain("✗ 问题为空");
    }

    [Fact]
    public async Task AskUser_CapReached_NoDialogAndClearHint()
    {
        var tools = new InteractionTools();
        // 反射把计数拨到上限：护栏必须在弹窗之前生效（这里未初始化 MessageBoxEx，弹窗会返回 null）
        typeof(InteractionTools)
            .GetField("_askCount", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(tools, InteractionTools.MaxAsksPerRun);

        var output = await tools.AskUser("这个问题不该被问到");

        output.Should().Contain("提问次数已达上限");
        output.Should().Contain("基于现有信息继续", "护栏拒绝也要给出路，不能像失败");
    }

    [Fact]
    public void AskUser_AreReflectableAndDefaultEnabled()
    {
        var methods = typeof(InteractionTools).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.DeclaringType == typeof(InteractionTools))
            .Where(m => m.GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false).Length > 0)
            .Select(m => m.Name)
            .ToList();

        methods.Should().Contain(nameof(InteractionTools.AskUser));

        var defaults = ChatModeCatalog.DefaultTools(ChatMode.Chat);
        defaults.Should().Contain(nameof(InteractionTools.AskUser));
    }
}
