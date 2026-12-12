using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 方案审核闸门的超时与无人值守策略(2026-11-18,L2 第 1 项).
///
/// <para>要证明四件事:
/// ① <b>不再无限等待</b>——没人在场时必须自己返回(这是"整链停住"的唯一根因);
/// ② <b>放行必须留痕</b>——超时/自动放行要能与人点的通过区分开(ApprovalSource + 方案头标记);
/// ③ <b>严格模式不被偷偷放宽</b>——配置成 block 时超时就是失败,不放行;
/// ④ <b>默认仍是等人</b>——不能把"人工审核"这个产品承诺改成默认自动通过.</para>
/// </summary>
public class PlanApprovalPolicyTests : IDisposable
{
    public PlanApprovalPolicyTests() => PlanApprovalPolicy.ResetForTests();

    public void Dispose() => PlanApprovalPolicy.ResetForTests();

    // ── 配置与夹取 ────────────────────────────────────────────────────────────

    [Fact]
    public void DefaultModeIsAsk_NotAuto()
    {
        PlanApprovalPolicy.DefaultMode.Should().Be(PlanApprovalMode.Ask,
            "默认自动放行等于把「人工审核」这个承诺悄悄去掉；默认等人、超时才降级");
        PlanApprovalPolicy.DefaultTimeoutSeconds.Should().Be(300);
    }

    [Theory]
    [InlineData(0, 300)]          // 0 = 没填 / 填错 ⇒ 回默认,不能变成"立刻超时"
    [InlineData(-5, 300)]
    [InlineData(1, 1)]
    [InlineData(30, 30)]
    [InlineData(999999, 86400)]   // 过大等于没有上限
    public void TimeoutIsClamped(int input, int expected)
        => PlanApprovalPolicy.Clamp(input).Should().Be(expected);

    [Theory]
    [InlineData("auto", PlanApprovalMode.Auto)]
    [InlineData("unattended", PlanApprovalMode.Auto)]
    [InlineData("block", PlanApprovalMode.Block)]
    [InlineData("strict", PlanApprovalMode.Block)]
    [InlineData("ask", PlanApprovalMode.Ask)]
    [InlineData("乱写的值", PlanApprovalMode.Ask)]   // 认不出来 ⇒ 回安全侧(等人)
    public void ModeParsingIsSafe(string raw, PlanApprovalMode expected)
        => PlanApprovalPolicy.ParseMode(raw).Should().Be(expected);

    [Theory]
    [InlineData("timeout", ApprovalSource.Timeout)]
    [InlineData("auto", ApprovalSource.Auto)]
    [InlineData("blocked", ApprovalSource.Blocked)]
    [InlineData("human", ApprovalSource.Human)]
    [InlineData("", ApprovalSource.Human)]
    [InlineData(null, ApprovalSource.Human)]
    public void SourceParsing(string? raw, ApprovalSource expected)
        => PlanApprovalPolicy.ParseSource(raw).Should().Be(expected);

    // ── ③ 三种模式的等待语义 ──────────────────────────────────────────────────

    [Fact]
    public async Task AutoMode_DoesNotPromptAtAll()
    {
        PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Auto);

        bool prompted = false;
        var (decision, source) = await PlanApprovalPolicy.WaitAsync((_, _) =>
        {
            prompted = true;
            return Task.FromResult<HumanDecision?>(null);
        });

        prompted.Should().BeFalse("auto 的语义是「不问人」，不是「问了没人答」");
        decision.Approved.Should().BeTrue();
        source.Should().Be(ApprovalSource.Auto);
        decision.ApprovalSource.Should().Be("auto");
    }

    [Fact]
    public async Task TimeoutMode_ReturnsWithinThirtySeconds_AndMarksSource()
    {
        PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Ask, timeoutSeconds: 2);

        // 模拟"弹窗开着,没人点":这个 Task 永不完成
        var never = new TaskCompletionSource<HumanDecision?>();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var (decision, source) = await PlanApprovalPolicy.WaitAsync((_, _) => never.Task);

        sw.Stop();

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30),
            "验收判据：模拟无人时必须在 30s 内返回（旧实现是永不返回）");
        decision.Approved.Should().BeTrue("超时策略是「按当前稿放行」，不是「失败」");
        source.Should().Be(ApprovalSource.Timeout);
        decision.ApprovalSource.Should().Be("timeout",
            "下游必须能区分「人点的通过」与「没人回答所以放行」");
        decision.Feedback.Should().Contain("超时");
    }

    [Fact]
    public async Task BlockMode_TimesOutToRejected()
    {
        PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Block, timeoutSeconds: 1);

        var never = new TaskCompletionSource<HumanDecision?>();
        var (decision, source) = await PlanApprovalPolicy.WaitAsync((_, _) => never.Task);

        source.Should().Be(ApprovalSource.Blocked);
        decision.Approved.Should().BeFalse("要求人工签字的场景，超时就是失败——不能偷偷放行");
        decision.Feedback.Should().Contain("人工签字");
    }

    [Fact]
    public async Task HumanDecision_IsPassedThroughUnchanged()
    {
        PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Ask, timeoutSeconds: 30);

        var (decision, source) = await PlanApprovalPolicy.WaitAsync((_, _) =>
            Task.FromResult<HumanDecision?>(new HumanDecision
            {
                Approved = true,
                ApprovalSource = "human",
                Feedback = "通过",
            }));

        source.Should().Be(ApprovalSource.Human);
        decision.Feedback.Should().Be("通过");
    }

    [Fact]
    public async Task MissingPromptChannel_IsTreatedAsUnattended_NotAsWaitForever()
    {
        PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Ask, timeoutSeconds: 30);

        var (decision, source) = await PlanApprovalPolicy.WaitAsync(prompt: null);

        source.Should().Be(ApprovalSource.Timeout, "无 UI 宿主（headless/门禁）时没有通道可等，按无人处理");
        decision.Approved.Should().BeTrue();
    }

    [Fact]
    public async Task PromptThatThrows_DegradesInsteadOfCrashing()
    {
        PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Ask, timeoutSeconds: 30);

        var (decision, source) = await PlanApprovalPolicy.WaitAsync(
            (_, _) => throw new InvalidOperationException("弹窗系统没初始化"));

        source.Should().Be(ApprovalSource.Timeout);
        decision.Approved.Should().BeTrue();
        decision.Feedback.Should().Contain("弹窗");
    }

    [Fact]
    public async Task Cancellation_ThrowsInsteadOfFakeApproval()
    {
        PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Ask, timeoutSeconds: 30);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var never = new TaskCompletionSource<HumanDecision?>();

        var act = async () => await PlanApprovalPolicy.WaitAsync((_, _) => never.Task, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            "用户点了停止 = 取消，绝不能变成「无人值守放行」");
    }

    [Fact]
    public async Task ContradictoryDecision_DoesNotFabricateAMarker()
    {
        PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Ask, timeoutSeconds: 30);

        // "blocked 却 approved" 不会出现在正常流程里;真出现也不能给方案打"未审核"标记
        var (_, source) = await PlanApprovalPolicy.WaitAsync((_, _) =>
            Task.FromResult<HumanDecision?>(new HumanDecision
            {
                Approved = true,
                ApprovalSource = "blocked",
            }));

        source.Should().Be(ApprovalSource.Human);
    }

    // ── ② 标记:跟着文档走,而不是只躺在日志里 ─────────────────────────────────

    [Fact]
    public void MarkerGoesToDocumentHead_AndIsIdempotent()
    {
        var body = "# 测试方案\n\n## 1. 范围\n正文";

        var once = PlanApprovalPolicy.PrependMarker(body, ApprovalSource.Timeout, new DateTime(2026, 11, 18, 3, 0, 0));
        var twice = PlanApprovalPolicy.PrependMarker(once, ApprovalSource.Timeout, new DateTime(2026, 11, 18, 4, 0, 0));

        once.Should().StartWith("> ⚠ ");
        once.Should().Contain(PlanApprovalPolicy.UnreviewedMarker);
        once.Should().Contain("2026-11-18 03:00:00");
        once.Should().Contain(body, "正文不能被标记挤掉");

        twice.Should().Be(once, "重复调用不能插两份（工作流与保存两处都会调）");
    }

    [Fact]
    public void HumanApproval_StripsLeftoverMarker()
    {
        var marked = PlanApprovalPolicy.PrependMarker("# 方案\n正文", ApprovalSource.Timeout, DateTime.Now);

        var cleaned = PlanApprovalPolicy.PrependMarker(marked, ApprovalSource.Human, DateTime.Now);

        cleaned.Should().NotContain(PlanApprovalPolicy.UnreviewedMarker,
            "人工批准后还挂着「未人工审核」等于对读者说谎");
        cleaned.Should().Contain("正文");
    }

    [Fact]
    public void EmptyContent_IsNotTurnedIntoAMarkerOnly()
    {
        PlanApprovalPolicy.PrependMarker("", ApprovalSource.Timeout, DateTime.Now).Should().Be("");
        PlanApprovalPolicy.PrependMarker(null, ApprovalSource.Timeout, DateTime.Now).Should().Be("");
    }
}
