using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 报告输入解析(2026-11-18,L2 第 4 项:报告免 UI 选择).
///
/// <para>要证明四件事:
/// ① <b>不选也能出报告</b>——执行结果早已自动落库,缺的只是"把它递给报告";
/// ② <b>能指定是哪一次</b>——报告说的是哪批数据,必须可以精确指定;
/// ③ <b>方案跟着执行结果走</b>——报告写的是那次执行的结论,用错方案章节结构就对不上;
/// ④ <b>没有数据时说清怎么修</b>——猜一个方案/一批结果产出的是"看起来像结论"的东西.</para>
/// </summary>
public class ReportInputResolverTests
{
    private static TestPlan Plan(string name, string id, DateTime modified, string? content = null) => new()
    {
        Id = id,
        Name = name,
        Content = content ?? "# 方案",
        LastModifiedDate = modified,
    };

    private static TestCase Run(string id, string name, DateTime modified, string? testPlanId = null) => new()
    {
        Id = id,
        Name = name,
        LastModifiedDate = modified,
        TestPlanId = testPlanId ?? string.Empty,
    };

    private static readonly DateTime T0 = new(2026, 11, 18, 1, 0, 0, DateTimeKind.Local);

    [Fact]
    public void RunIds_ByExactId()
    {
        var runs = new[] { Run("run-1", "[测试结果]登录", T0), Run("run-2", "[测试结果]下单", T0.AddHours(1)) };
        var plans = new[] { Plan("方案A", "p1", T0) };

        var resolved = ReportInputResolver.Resolve(null, null, plans, runs, planName: "方案A", runIds: "run-1");

        resolved.IsUsable.Should().BeTrue();
        resolved.Results.Should().ContainSingle().Which.Id.Should().Be("run-1");
        resolved.Source.Should().Contain("runIds");
    }

    [Fact]
    public void RunIds_ByNameFragment_BecauseModelUsuallyHasOnlyNames()
    {
        var runs = new[] { Run("run-1", "[测试结果]登录_261118", T0), Run("run-2", "[测试结果]下单_261118", T0) };
        var plans = new[] { Plan("方案A", "p1", T0) };

        var resolved = ReportInputResolver.Resolve(null, null, plans, runs, planName: "方案A", runIds: "登录");

        resolved.Results.Should().ContainSingle().Which.Id.Should().Be("run-1");
    }

    [Fact]
    public void RunIds_Missing_ReportsWhichOneAndHowToFindThem()
    {
        var runs = new[] { Run("run-1", "[测试结果]登录", T0) };
        var plans = new[] { Plan("方案A", "p1", T0) };

        var resolved = ReportInputResolver.Resolve(null, null, plans, runs, runIds: "不存在的批次");

        resolved.IsUsable.Should().BeFalse();
        resolved.Error.Should().Contain("不存在的批次");
        resolved.Error.Should().Contain("可用");   // 给出候选,否则模型只能猜
    }

    [Fact]
    public void UiSelection_StillWinsOverLatest()
    {
        var selected = new[] { Run("sel-1", "[测试结果]旧的", T0) };
        var runs = new[] { Run("run-new", "[测试结果]新的", T0.AddHours(3)) };
        var plans = new[] { Plan("方案A", "p1", T0) };

        var resolved = ReportInputResolver.Resolve(null, selected, plans, runs, latest: true);

        resolved.Results.Should().ContainSingle().Which.Id.Should().Be("sel-1",
            "显式选中的优先于 latest：人点了就按人点的来");
    }

    [Fact]
    public void Latest_PicksNewestResult()
    {
        var runs = new[]
        {
            Run("run-old", "[测试结果]上周", T0),
            Run("run-new", "[测试结果]今晚", T0.AddDays(1)),
        };
        var plans = new[] { Plan("方案A", "p1", T0) };

        var resolved = ReportInputResolver.Resolve(null, null, plans, runs, latest: true);

        resolved.Results.Should().ContainSingle().Which.Id.Should().Be("run-new");
        resolved.Source.Should().Contain("latest");
    }

    [Fact]
    public void NoData_ErrorTellsTheFix_NotAGuess()
    {
        var resolved = ReportInputResolver.Resolve(null, null, [], [], latest: true);

        resolved.IsUsable.Should().BeFalse();
        resolved.Error.Should().Contain("还没有执行结果");
        resolved.Error.Should().Contain("先跑一次用例");
    }

    [Fact]
    public void NothingProvided_ErrorMentionsAllThreeWays()
    {
        var plans = new[] { Plan("方案A", "p1", T0) };
        var runs = new[] { Run("run-1", "[测试结果]登录", T0) };

        var resolved = ReportInputResolver.Resolve(null, null, plans, runs);

        resolved.IsUsable.Should().BeFalse();
        resolved.Error.Should().Contain("latest").And.Contain("runIds").And.Contain("选中");
    }

    // ── 方案怎么配 ──────────────────────────────────────────────────────────

    [Fact]
    public void PlanName_ExactMatch()
    {
        var plans = new[] { Plan("功能方案", "p1", T0), Plan("性能方案", "p2", T0) };
        var runs = new[] { Run("run-1", "结果", T0) };

        var resolved = ReportInputResolver.Resolve(null, null, plans, runs, planName: "性能方案", runIds: "run-1");

        resolved.Plan!.Id.Should().Be("p2");
    }

    [Fact]
    public void PlanName_Ambiguous_AsksForFullName()
    {
        var plans = new[] { Plan("V3 功能方案", "p1", T0), Plan("V3 性能方案", "p2", T0) };
        var runs = new[] { Run("run-1", "结果", T0) };

        var resolved = ReportInputResolver.Resolve(null, null, plans, runs, planName: "V3", runIds: "run-1");

        resolved.IsUsable.Should().BeFalse();
        resolved.Error.Should().Contain("多份");
    }

    [Fact]
    public void PlanFollowsResultReference_NotJustTheNewest()
    {
        var oldPlan = Plan("被执行的方案", "p-old", T0);
        var newPlan = Plan("刚生成但没跑过的方案", "p-new", T0.AddDays(5));

        // 执行结果引用的是旧方案:报告写的是那次执行的结论
        var runs = new[] { Run("run-1", "结果", T0.AddDays(1), testPlanId: "p-old") };

        var resolved = ReportInputResolver.Resolve(null, null, [oldPlan, newPlan], runs, latest: true);

        resolved.Plan!.Id.Should().Be("p-old",
            "用最新方案会把章节结构套到另一份需求上，结论与范围对不上");
    }

    [Fact]
    public void PlanFallsBackToNewest_WhenResultHasNoReference()
    {
        var plans = new[] { Plan("旧方案", "p1", T0), Plan("新方案", "p2", T0.AddDays(2)) };
        var runs = new[] { Run("run-1", "结果", T0.AddDays(1)) };

        var resolved = ReportInputResolver.Resolve(null, null, plans, runs, latest: true);

        resolved.Plan!.Id.Should().Be("p2");
    }

    [Fact]
    public void NoPlan_ErrorExplains()
    {
        var runs = new[] { Run("run-1", "结果", T0) };

        var resolved = ReportInputResolver.Resolve(null, null, [], runs, latest: true);

        resolved.IsUsable.Should().BeFalse();
        resolved.Error.Should().Contain("方案");
    }

    [Fact]
    public void Describe_SaysWhichDataWasUsed()
    {
        var plans = new[] { Plan("功能方案", "p1", T0) };
        var runs = new[] { Run("run-1", "[测试结果]登录", T0, testPlanId: "p1") };

        var resolved = ReportInputResolver.Resolve(null, null, plans, runs, latest: true);

        resolved.Describe().Should().Contain("功能方案").And.Contain("来源");
    }
}
