using Agent.Services;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Shared.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 2026-11-19 的三处修复：跑完出报告 / 失败明细回填 / 日志来源推断。
///
/// <para>这三条都属于"不报错但用户看得见错"的类型：报告不生成、聊天面板没有失败信息、
/// 日志来源全是 system —— 任何一条回退都不会让编译或门禁变红，只能靠断言守住。</para>
/// </summary>
public class RunArtifactsTests
{
    // ── ① 失败明细：光有名字不够，必须带步骤/期望/实际 ──────────────────────

    [Fact]
    public void Summary_WithFailedDetails_TellsWhichStepAndWhatDiffers()
    {
        var summary = new TestRunSummary(
            Running: false, Cancelled: false,
            StartedAt: DateTimeOffset.Now.AddMinutes(-1), EndedAt: DateTimeOffset.Now,
            Total: 3, Passed: 2, Failed: 1, Skipped: 0, SkipSteps: 0,
            FailedItems: ["LOGIN-01 弱口令"],
            FailedDetails:
            [
                new FailedItemDetail("LOGIN-01 弱口令", 2, "点击登录按钮",
                    "提示密码错误", "直接进入首页", "AssertionFailed", @"C:\shots\1.png"),
            ]);

        var text = summary.Describe();

        text.Should().Contain("LOGIN-01 弱口令");
        text.Should().Contain("步骤 2");
        text.Should().Contain("提示密码错误");
        text.Should().Contain("直接进入首页");
        text.Should().Contain("AssertionFailed");
    }

    [Fact]
    public void Summary_WithoutDetails_KeepsOldWording()
    {
        // 旧调用点（RunningSnapshot / 各门禁）不传明细，文案必须逐字兼容
        var summary = new TestRunSummary(
            false, false, DateTimeOffset.Now.AddSeconds(-30), DateTimeOffset.Now,
            2, 1, 1, 0, 0, ["A"]);

        summary.Describe().Should().Contain("失败用例：A");
        summary.Describe().Should().NotContain("步骤");
    }

    [Fact]
    public void Summary_CapsDetailsAtFive()
    {
        var details = Enumerable.Range(1, 9)
            .Select(i => new FailedItemDetail($"C{i}", i, "a", "b", "c", "None", ""))
            .ToList();

        var text = new TestRunSummary(
            false, false, DateTimeOffset.Now.AddSeconds(-30), DateTimeOffset.Now,
            9, 0, 9, 0, 0, details.Select(d => d.CaseName).ToList(), 0, details).Describe();

        text.Should().Contain("另有 4 条");
    }

    // ── ② Lighthouse：NO_FCP 必须被识别并给出可执行的出路 ──────────────────

    [Theory]
    [InlineData("Lighthouse 运行报错：The page did not paint any content. (NO_FCP)", true)]
    [InlineData("Lighthouse 没有产出报告（exit=1，端口 9222）。", false)]
    [InlineData("Lighthouse 超时（>240s，已终止）。", false)]
    [InlineData("", false)]
    public void PaintFailure_IsRecognisedByMessageOnly(string error, bool expected)
    {
        LighthouseExporter.IsPaintFailure(error).Should().Be(expected);
    }

    [Fact]
    public void PaintFailure_ExplanationNamesTheThreeWaysOut()
    {
        var text = LighthouseExporter.ExplainPaintFailure(
            "http://10.1.1.5:8080/#/dashboard",
            "Lighthouse 运行报错：The page did not paint any content. (NO_FCP)",
            "独立无头浏览器评分失败：timeout");

        text.Should().Contain("NO_FCP");
        text.Should().Contain("http://10.1.1.5:8080/#/dashboard");
        // 三条出路：前台窗口 / moli 引擎 / iframe 子页
        text.Should().Contain("前台");
        text.Should().Contain("moli");
        text.Should().Contain("iframe");
        // 必须带上回退尝试的结果，否则用户不知道我们试过什么
        text.Should().Contain("独立无头浏览器");
    }

    // ── ③ 日志来源：过去恒为 System，现在按调用点推断 ──────────────────────

    [Theory]
    [InlineData(@"D:\repo\src\TestModule\ViewModels\TestRunViewModel.cs", "TestRunView", LogSource.Test)]
    [InlineData(@"D:\repo\src\Agent\Tools\BuiltinTools.cs", "Tools", LogSource.Test)]
    [InlineData(@"D:\repo\src\ElectricalModule\ViewModels\BoardViewModel.cs", "Board", LogSource.Build)]
    [InlineData(@"D:\repo\src\Tools\Services\StorageService.cs", "Storage", LogSource.Config)]
    [InlineData(@"D:\repo\src\Shared\Services\LogService.cs", "System", LogSource.System)]
    public void LogSource_IsInferredFromCallerFile(string file, string step, LogSource expected)
    {
        LogService.InferSource(step, file).Should().Be(expected);
    }

    [Fact]
    public void LogSource_FallsBackToStepNameWhenPathIsUnknown()
    {
        LogService.InferSource("PerformanceView", null).Should().Be(LogSource.Test);
        LogService.InferSource("ConfigView", null).Should().Be(LogSource.Config);
        LogService.InferSource("GenerateView", null).Should().Be(LogSource.Build);
        LogService.InferSource("ChatPanel", null).Should().Be(LogSource.Debug);
        LogService.InferSource("随便什么", null).Should().Be(LogSource.System);
    }

    [Fact]
    public void LogSource_AgentToolsCountAsTesting()
    {
        // Agent 侧的工具（quick_navigate / run_suite 等）跑的也是测试，
        // 落到"系统"会让"按测试筛选"漏掉最需要看的那批日志。
        LogService.InferSource("Agent", @"D:\repo\src\Agent\Providers\TestBridgeProvider.cs")
            .Should().Be(LogSource.Test);
    }

    // ── ⑤ 步进模式 × 无人值守：两个语义不能同时生效（2026-11-19 日志实证） ──

    [Fact]
    public void StepByStep_ManyCases_IsNotUnattended()
    {
        // 现场：用户开着步进跑 14 条 → 被判"跑批默认无人值守" → 每步都要人放行，
        // 失败却立刻判红继续（"人明明在看着，却被当成没人在场"）。
        TestExecPolicy.ConfigureForTests(UnattendedScope.Batch);
        try
        {
            var (unattended, reason) = TestExecPolicy.Decide(false, 14, stepByStep: true);

            unattended.Should().BeFalse();
            reason.Should().Contain("步进");
        }
        finally { TestExecPolicy.ResetForTests(); }
    }

    [Fact]
    public void StepByStep_WithExplicitUnattended_KeepsUnattended()
    {
        // 反过来：调用方显式说"没人盯"（定时任务/AI 跑批）时步进必须让位，
        // 否则每步都停在一个不会来的放行上 —— 定时任务最典型的挂死形态。
        TestExecPolicy.ConfigureForTests(UnattendedScope.Batch);
        try
        {
            var (unattended, reason) = TestExecPolicy.Decide(true, 14, stepByStep: true);

            unattended.Should().BeTrue();
            reason.Should().Contain("忽略步进");
        }
        finally { TestExecPolicy.ResetForTests(); }
    }

    [Fact]
    public void StepByStep_OffScope_StillInteractive()
    {
        TestExecPolicy.ConfigureForTests(UnattendedScope.Off);
        try
        {
            TestExecPolicy.Decide(false, 5, stepByStep: false).Unattended.Should().BeFalse();
            TestExecPolicy.Decide(true, 5, stepByStep: false).Unattended.Should().BeFalse();
        }
        finally { TestExecPolicy.ResetForTests(); }
    }

    // ── ⑥ 阻塞接管：门闩类型 + 放行工具必须挂载（2026-11-19） ──────────────

    [Fact]
    public void UnattendedRun_TurnsStepGateOff()
    {
        // 无人值守时若保留步进门，每步都会停在一个不会来的放行上 —— 定时任务挂死形态。
        var bridge = new Agent.Providers.TestBridgeProvider();
        bridge.StepByStepMode = true;

        bridge.SetRunMode(unattended: true, stepByStep: true);

        bridge.UnattendedRun.Should().BeTrue();
        bridge.StepByStepMode.Should().BeFalse();
    }

    [Fact]
    public void HumanRun_KeepsStepGate()
    {
        var bridge = new Agent.Providers.TestBridgeProvider();
        bridge.SetRunMode(unattended: false, stepByStep: true);

        bridge.UnattendedRun.Should().BeFalse();
        bridge.StepByStepMode.Should().BeTrue();
    }

    [Fact]
    public void RequiredTools_WhileWaiting_IncludeReleaseAndSkip()
    {
        // 现场故障：引擎停在步骤 1 等放行，而本轮挂载的 19 个工具里没有 ProceedToNextStep，
        // 用户说"继续"完全无效。这条断言守住"放行工具必须在手边"。
        var bridge = new Agent.Providers.TestBridgeProvider();
        bridge.SetRunMode(unattended: false, stepByStep: true);
        bridge.IsExecutionRunning = true;

        var names = bridge.RequiredToolNames;

        names.Should().Contain("ProceedToNextStep");
        names.Should().Contain("QueryCurrentTestStep");
        names.Should().Contain("SkipCurrentStep");
        names.Should().Contain("GetExecutionStatus");
    }

    [Fact]
    public void RequiredTools_WhenIdle_IsEmpty()
    {
        var bridge = new Agent.Providers.TestBridgeProvider();
        bridge.IsExecutionRunning = false;

        bridge.RequiredToolNames.Should().BeEmpty();
    }

    // ── ④ 回填聊天面板的那段文字 ───────────────────────────────────────────

    [Fact]
    public void Digest_ListsFailedCaseWithStepAndDiff()
    {
        var summary = new TestRunSummary(
            false, false, DateTimeOffset.Now.AddSeconds(-40), DateTimeOffset.Now,
            3, 2, 1, 0, 0, ["LOGIN-01"],
            3,
            [new FailedItemDetail("LOGIN-01", 2, "点击登录", "提示密码错误", "直接进入首页", "AssertionFailed", @"C:\s\1.png")]);

        var text = Core.Reporting.RunDigestText.Build(summary, "连续运行全部用例集", @"D:\reports\report_x.html", 3);

        text.Should().Contain("连续运行全部用例集结束");
        text.Should().Contain("LOGIN-01");
        text.Should().Contain("步骤 2");
        text.Should().Contain("提示密码错误");
        text.Should().Contain("直接进入首页");
        text.Should().Contain("AssertionFailed");
        text.Should().Contain("截图已存");
        text.Should().Contain(@"D:\reports\report_x.html");
    }

    [Fact]
    public void Digest_NoFailures_DoesNotInventThem()
    {
        var summary = new TestRunSummary(
            false, false, DateTimeOffset.Now.AddSeconds(-10), DateTimeOffset.Now,
            2, 2, 0, 0, 0, []);

        var text = Core.Reporting.RunDigestText.Build(summary, "全部用例", @"D:\r.html", 2);

        text.Should().Contain("失败 0");
        text.Should().NotContain("✗");
    }

    [Fact]
    public void Digest_NothingRan_SaysWhy()
    {
        var summary = new TestRunSummary(
            false, false, DateTimeOffset.Now, DateTimeOffset.Now, 5, 0, 0, 0, 0, []);

        var text = Core.Reporting.RunDigestText.Build(summary, "全部用例", null, 0);

        text.Should().Contain("没有任何用例跑起来");
        text.Should().NotContain("报告已自动生成");
    }

    [Fact]
    public void Digest_SaysReportMissingWhenItFailed()
    {
        var summary = new TestRunSummary(
            false, false, DateTimeOffset.Now, DateTimeOffset.Now, 1, 1, 0, 0, 0, []);

        Core.Reporting.RunDigestText.Build(summary, "全部用例", null, 1)
            .Should().Contain("报告未能生成");
    }

    [Fact]
    public void Digest_WithoutStartTime_DoesNotPrintAbsurdDuration()
    {
        // 旧口径把 StartedAt 留成 default，Elapsed 会算成"一千多年"——
        // 那比不写耗时更像程序坏了。
        var summary = new TestRunSummary(
            false, false, default, DateTimeOffset.Now, 1, 1, 0, 0, 0, []);

        Core.Reporting.RunDigestText.Build(summary, "全部用例", @"D:\r.html", 1)
            .Should().NotContain("耗时");
    }

    [Fact]
    public void Digest_CapsListedFailures()
    {
        var details = Enumerable.Range(1, 12)
            .Select(i => new FailedItemDetail($"C{i}", i, "a", "b", "c", "None", ""))
            .ToList();

        var summary = new TestRunSummary(
            false, false, DateTimeOffset.Now, DateTimeOffset.Now,
            12, 0, 12, 0, 0, details.Select(d => d.CaseName).ToList(), 12, details);

        var text = Core.Reporting.RunDigestText.Build(summary, "全部用例", @"D:\r.html", 12);

        text.Should().Contain("另有 4 条失败");
        // None 不是失败分类，不能写进文案
        text.Should().NotContain("｜None");
    }
}
