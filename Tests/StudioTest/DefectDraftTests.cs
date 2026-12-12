using Core.Enums;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 失败用例 → 缺陷草稿(2026-11-18,L2 第 4 项下).
///
/// <para>要证明四件事:
/// ① <b>只有"值得提"的失败才建单</b>——环境/超时/缺预期建单等于污染缺陷池;
/// ② <b>幂等</b>——同一批失败跑十遍,报告生成五次,都只有一条草稿;
/// ③ <b>草稿身份清楚</b>——IsDraft + [草稿] 前缀 + 疑似来源,人能一眼分辨;
/// ④ <b>判据只有一处</b>——执行期与报告期用同一个构建器,不会一边建一边不建.</para>
/// </summary>
public class DefectDraftTests
{
    private static readonly DateTime T0 = new(2026, 11, 18, 2, 0, 0, DateTimeKind.Local);

    private static TestCaseItem Item(
        string id,
        TestCaseStatus status,
        string? error = null,
        TestFailureCode stepCode = TestFailureCode.None,
        Dictionary<string, object>? raw = null)
    {
        var item = new TestCaseItem
        {
            Id = id,
            Name = "登录-正常登录",
            Status = status,
            ErrorMessage = error ?? string.Empty,
            ActualResult = error ?? string.Empty,
            RawData = raw ?? new Dictionary<string, object>(),
        };

        if (stepCode != TestFailureCode.None)
        {
            item.TestCaseSteps.Add(new TestCaseStep
            {
                StepNumber = 3,
                EditableStepAction = "点击登录",
                Status = TestStepStatus.Blocked,
                FailureCode = stepCode,
            });
        }

        return item;
    }

    private static TestCase Run(string runId, params TestCaseItem[] items) => new()
    {
        Id = runId,
        Name = "[测试结果]登录_261118",
        SourceTestCaseId = "case-1",
        TestPlanId = "plan-1",
        TestCaseItemList = [.. items],
    };

    // ── 建不建 ──────────────────────────────────────────────────────────────

    [Fact]
    public void AssertionFailure_ProducesDraft()
    {
        var item = Item("it-1", TestCaseStatus.Failed, "[断言失败]: 期望 2，实际 0",
            TestFailureCode.AssertionFailed);

        var draft = DefectDraftService.Build(Run("run-1", item), item, "产品A", "V1.0", "tester", T0);

        draft.Should().NotBeNull();
        draft!.IsDraft.Should().BeTrue("自动建的必须先当草稿，人确认后才算正式缺陷");
        draft.Name.Should().StartWith("[草稿]");
        draft.FailureCode.Should().Be(nameof(TestFailureCode.AssertionFailed));
        draft.SuspectSource.Should().Contain("用例问题", "断言失败很可能是用例按旧文档写错了");
        draft.RunId.Should().Be("run-1");
        draft.TestCaseItemId.Should().Be("it-1");
        draft.DiscoveredInVersion.Should().Be("V1.0");
        draft.History.Should().ContainSingle();
    }

    [Theory]
    [InlineData(TestFailureCode.EnvironmentError)]
    [InlineData(TestFailureCode.Timeout)]
    [InlineData(TestFailureCode.MissingExpectation)]
    [InlineData(TestFailureCode.ManualSkipped)]
    [InlineData(TestFailureCode.CircuitBroken)]
    public void NotWorthFiling_ProducesNoDraft(TestFailureCode code)
    {
        var item = Item("it-2", TestCaseStatus.Failed, "失败", code);

        DefectDraftService.Build(Run("run-1", item), item, "产品A", "V1.0", "tester", T0)
            .Should().BeNull("环境/未验证/用例缺陷进缺陷池只会让人不再信缺陷列表");
    }

    [Fact]
    public void PassedItem_ProducesNoDraft()
    {
        var item = Item("it-3", TestCaseStatus.Passed);

        DefectDraftService.Build(Run("run-1", item), item, "产品A", "V1.0", "tester", T0).Should().BeNull();
    }

    [Fact]
    public void FailureCodeFromStep_WinsOverMessageGuess()
    {
        // 文案里写着"超时"(按文本会被归成环境问题),但执行期已判定为断言失败:
        // 以执行期的结构化判定为准,避免两套判据给出相反结论.
        var item = Item("it-4", TestCaseStatus.Failed, "等待超时，随后断言失败", TestFailureCode.AssertionFailed);

        var draft = DefectDraftService.Build(Run("run-1", item), item, "产品A", "V1.0", "tester", T0);

        draft.Should().NotBeNull();
        draft!.FailureCode.Should().Be(nameof(TestFailureCode.AssertionFailed));
    }

    // ── 内容可读性 ──────────────────────────────────────────────────────────

    [Fact]
    public void DraftCarriesEnoughToConfirmOrReject()
    {
        var raw = new Dictionary<string, object>
        {
            ["预期输出"] = "进入首页",
            ["步骤描述"] = "1. 打开登录页\n2. 输入账号密码",
        };
        var item = Item("it-5", TestCaseStatus.Failed, "[断言失败]: 未进入首页",
            TestFailureCode.AssertionFailed, raw);
        item.ScreenshotPath = "C:/shots/a.jpg";

        var draft = DefectDraftService.Build(Run("run-1", item), item, "产品A", "V1.0", "tester", T0)!;

        draft.ExpectedResult.Should().Be("进入首页");
        draft.StepsToReproduce.Should().Contain("打开登录页");
        draft.ScreenshotPath.Should().Be("C:/shots/a.jpg");
        draft.ActualResult.Should().Contain("未进入首页");
    }

    // ── 幂等 ────────────────────────────────────────────────────────────────

    [Fact]
    public void DraftIdIsDeterministic()
    {
        var a = DefectDraftService.DraftId("run-abcdef123456", "item-999");
        var b = DefectDraftService.DraftId("run-abcdef123456", "item-999");

        a.Should().Be(b, "同一批失败重复触发只该覆盖同一个文件");
        a.Should().StartWith("BUG-DRAFT-");
        a.Should().NotContain(":", "Id 会被当文件名用");
    }

    [Fact]
    public void Ensure_DedupesByRunAndItem()
    {
        var item = Item("it-6", TestCaseStatus.Failed, "[断言失败]", TestFailureCode.AssertionFailed);
        var run = Run("run-2", item);

        var existing = new[]
        {
            new TestBug { Id = "BUG-DRAFT-run2-it6", RunId = "run-2", TestCaseItemId = "it-6" },
        };

        var saved = new List<TestBug>();
        var result = DefectDraftService.EnsureCore(existing, [run], "产品A", "V1.0", "tester", T0, saved.Add);

        result.Created.Should().Be(0);
        result.SkippedExisting.Should().Be(1);
        saved.Should().BeEmpty("已有同批次同用例项的草稿，不该再建一条");
    }

    [Fact]
    public void Ensure_CountsNotWorthSeparately()
    {
        var worth = Item("it-7", TestCaseStatus.Failed, "[断言失败]", TestFailureCode.AssertionFailed);
        var env = Item("it-8", TestCaseStatus.Failed, "登录失败", TestFailureCode.EnvironmentError);
        var passed = Item("it-9", TestCaseStatus.Passed);

        var saved = new List<TestBug>();
        var result = DefectDraftService.EnsureCore([], [Run("run-3", worth, env, passed)],
            "产品A", "V1.0", "tester", T0, saved.Add);

        result.Created.Should().Be(1);
        result.SkippedNotWorth.Should().Be(1, "环境问题只计数，不建单");
        saved.Should().ContainSingle().Which.TestCaseItemId.Should().Be("it-7");
    }

    [Fact]
    public void Ensure_SaveFailureIsReportedNotSwallowed()
    {
        var item = Item("it-10", TestCaseStatus.Failed, "[断言失败]", TestFailureCode.AssertionFailed);

        var result = DefectDraftService.EnsureCore([], [Run("run-4", item)], "产品A", "V1.0", "tester", T0,
            _ => throw new IOException("磁盘满了"));

        result.Created.Should().Be(0);
        result.Error.Should().Contain("磁盘满了");
    }

    [Fact]
    public void Ensure_IdempotentAcrossTwoCalls()
    {
        var item = Item("it-11", TestCaseStatus.Failed, "[断言失败]", TestFailureCode.AssertionFailed);
        var run = Run("run-5", item);

        var saved = new List<TestBug>();
        var first = DefectDraftService.EnsureCore([], [run], "产品A", "V1.0", "tester", T0, saved.Add);
        var second = DefectDraftService.EnsureCore(saved, [run], "产品A", "V1.0", "tester", T0, saved.Add);

        first.Created.Should().Be(1);
        second.Created.Should().Be(0);
        second.SkippedExisting.Should().Be(1);
        saved.Should().ContainSingle();
    }
}
