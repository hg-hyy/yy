// ─────────────────────────────────────────────────────────────────────────────
// ExpectedResultHonestyTests —— 「预期输出」不许造假（2026-11-01）
//
// 背景（用户实测）：「测试预期输出全部都是一样：步骤执行成功」。
// 根因是录制链给每一步硬写 ExpectedResult = "步骤执行成功"，
// 于是页面上每步都显示同一句假预期，执行时也没有任何内容可比对 ——
// 用例"绿"了只代表操作能跑完，不代表结果正确。
//
// 本测试锁的契约：
//   · 占位文案（"步骤执行成功"）一律按「未声明」处理，绝不能当预期去比对；
//   · 录制链只给真正的断言步产出可判定预期，动作步留空；
//   · 派生列「预期输出」如实写出「未声明」，不再复读占位文案。
//
// ★ 纯内存，不碰磁盘。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Models;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;

namespace StudioTest;

public class ExpectedResultHonestyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("步骤执行成功")]
    [InlineData("  步骤执行成功  ")]
    public void PlaceholderExpected_ShouldNotCountAsDeclared(string? expected)
        => TestCase.HasMeaningfulExpectation(expected).Should().BeFalse(
            "空值与旧录制链的占位文案都等于「没声明预期」");

    [Theory]
    [InlineData("页面包含「C.D.TAG1」")]
    [InlineData(">90")]
    [InlineData("true")]
    public void RealExpected_ShouldCountAsDeclared(string expected)
        => TestCase.HasMeaningfulExpectation(expected).Should().BeTrue();

    [Fact]
    public void StepDisplay_ShouldSayUndeclared_ForLegacyPlaceholder()
    {
        var step = new TestCaseStep { StepNumber = 1, ExpectedResult = TestCase.PlaceholderExpectedResult };

        step.HasExpectedResult.Should().BeFalse();
        step.ExpectedDisplay.Should().Contain("未声明").And.NotContain("步骤执行成功");
    }

    [Fact]
    public void StepDisplay_ShouldShowRealExpected()
    {
        var step = new TestCaseStep { StepNumber = 1, ExpectedResult = "页面包含「查询成功」" };

        step.HasExpectedResult.Should().BeTrue();
        step.ExpectedDisplay.Should().Be("预期: 页面包含「查询成功」");
    }

    [Fact]
    public void SyncDerivedColumn_ShouldNotRepeatPlaceholder()
    {
        var tc = new TestCase
        {
            Id = "TC-EXP-1",
            Name = "派生列",
            TestCaseItemList =
            {
                new TestCaseItem
                {
                    Id = "ITEM-1",
                    TestCaseSteps =
                    {
                        new TestCaseStep
                        {
                            StepNumber = 1,
                            StepAction = "点击查询",
                            ToolName = "click_by_text",
                            ToolArgs = """{"text":"查询"}""",
                            ExpectedResult = TestCase.PlaceholderExpectedResult,
                        },
                        new TestCaseStep
                        {
                            StepNumber = 2,
                            StepAction = "断言分页可见",
                            ToolName = "assert",
                            ToolArgs = """{"selector":".el-pagination__total","type":"visible","expected":"true"}""",
                            ExpectedResult = "true",
                        },
                    },
                },
            },
        };

        tc.SyncStepsToTestCaseList();

        string column = tc.TestCaseItemList[0].RawData["预期输出"]?.ToString() ?? "";
        column.Should().Contain("未声明", "动作步没有可判定预期，必须如实说破");
        column.Should().Contain("2. true", "断言步的真实预期要原样保留");
        column.Should().NotContain(TestCase.PlaceholderExpectedResult);
    }

    [Fact]
    public void RecordedActionStep_ShouldHaveNoExpectedResult()
    {
        var action = new ToolCallStep
        {
            ToolName = "click_by_text",
            Args = new() { ["text"] = "查询" },
        };

        action.ToExpectedResult().Should().BeEmpty("录制只知道做了什么，不知道结果应该是什么");
    }

    [Fact]
    public void RecordedAssertStep_ShouldCarryItsExpected()
    {
        var assert = new ToolCallStep
        {
            ToolName = "assert",
            IsAssertion = true,
            Args = new()
            {
                ["selector"] = ".el-pagination__total",
                ["type"] = "text",
                ["expected"] = "共 12 条",
            },
        };

        assert.ToExpectedResult().Should().Contain("共 12 条");
    }

    [Fact]
    public void RuntimeOnlyStepFields_ShouldNotBeSerialized()
    {
        var step = new TestCaseStep
        {
            StepNumber = 1,
            StepAction = "原动作",
            ExpectedResult = TestCase.PlaceholderExpectedResult,
        };
        step.EditableStepAction = "临时改过的动作";

        string json = JsonConvert.SerializeObject(step);

        json.Should().NotContain("临时改过的动作", "临时编辑只活在内存里");
        json.Should().NotContain("hasExpectedResult");
        json.Should().NotContain("expectedDisplay");
    }
}
