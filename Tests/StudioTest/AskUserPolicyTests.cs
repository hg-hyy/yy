using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 提问渠道的有界化(2026-11-18,无人值守 L2 第 2 项).
///
/// <para>要证明四件事:
/// ① <b>没人回答时它会自己返回</b>——"需求澄清"是整链最前面最容易停住的一步;
/// ② <b>"没人答"与"用户拒绝"要给模型不同的说法</b>——同一句话会让模型要么重试,要么放弃;
/// ③ <b>auto 模式真的不问</b>——已经确定无人时,问一次就是白等两分钟;
/// ④ <b>取消仍是取消</b>——不能变成"无人值守所以继续".</para>
/// </summary>
public class AskUserPolicyTests : IDisposable
{
    public AskUserPolicyTests() => AskUserPolicy.ResetForTests();

    public void Dispose() => AskUserPolicy.ResetForTests();

    [Fact]
    public void DefaultsAreAskAndTwoMinutes()
    {
        AskUserPolicy.DefaultMode.Should().Be(AskUserMode.Ask, "默认仍要问人，只是问得有上限");
        AskUserPolicy.DefaultTimeoutSeconds.Should().Be(120);
    }

    [Theory]
    [InlineData(0, 120)]
    [InlineData(-3, 120)]
    [InlineData(1, 1)]
    [InlineData(120, 120)]
    [InlineData(200_000, 86_400)]
    public void TimeoutIsClamped(int input, int expected)
        => AskUserPolicy.Clamp(input).Should().Be(expected);

    [Theory]
    [InlineData("auto", AskUserMode.Auto)]
    [InlineData("unattended", AskUserMode.Auto)]
    [InlineData("ask", AskUserMode.Ask)]
    [InlineData("乱写", AskUserMode.Ask)]
    [InlineData(null, AskUserMode.Ask)]
    public void ModeParsingIsSafe(string? raw, AskUserMode expected)
        => AskUserPolicy.ParseMode(raw).Should().Be(expected);

    [Fact]
    public async Task AutoMode_DoesNotPrompt()
    {
        AskUserPolicy.ConfigureForTests(AskUserMode.Auto);

        bool prompted = false;
        var (reply, source) = await AskUserPolicy.WaitAsync(_ =>
        {
            prompted = true;
            return Task.FromResult<AskUserReply?>(new AskUserReply("x", false));
        });

        prompted.Should().BeFalse("auto 的语义是「不问」，不是「问了没人答」");
        reply.Should().BeNull();
        source.Should().Be(AskUserReplySource.Auto);
    }

    [Fact]
    public async Task Timeout_ReturnsWithinThirtySeconds()
    {
        AskUserPolicy.ConfigureForTests(AskUserMode.Ask, timeoutSeconds: 2);

        var never = new TaskCompletionSource<AskUserReply?>();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var (reply, source) = await AskUserPolicy.WaitAsync(_ => never.Task);

        sw.Stop();

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30),
            "验收判据：没人回答时必须在 30s 内返回（旧实现永久挂起）");
        reply.Should().BeNull();
        source.Should().Be(AskUserReplySource.Timeout);
    }

    [Fact]
    public async Task TimedOutReplyFromDialog_IsTreatedAsTimeout_NotAsAnswer()
    {
        AskUserPolicy.ConfigureForTests(AskUserMode.Ask, timeoutSeconds: 30);

        // 弹窗自己到点关闭时给的是 (answer:"", timedOut:true)
        var (reply, source) = await AskUserPolicy.WaitAsync(_ =>
            Task.FromResult<AskUserReply?>(AskUserReply.TimedOutReply));

        source.Should().Be(AskUserReplySource.Timeout);
        reply.Should().BeNull();
    }

    [Fact]
    public async Task HumanAnswer_IsPassedThrough()
    {
        AskUserPolicy.ConfigureForTests(AskUserMode.Ask, timeoutSeconds: 30);

        var (reply, source) = await AskUserPolicy.WaitAsync(_ =>
            Task.FromResult<AskUserReply?>(new AskUserReply("方案 A", false)));

        source.Should().Be(AskUserReplySource.Human);
        reply!.Answer.Should().Be("方案 A");
    }

    [Fact]
    public async Task NoChannel_DoesNotWait()
    {
        AskUserPolicy.ConfigureForTests(AskUserMode.Ask, timeoutSeconds: 30);

        var (reply, source) = await AskUserPolicy.WaitAsync(prompt: null);

        source.Should().Be(AskUserReplySource.NoChannel, "headless 时没有通道可等，不能返回「继续等」");
        reply.Should().BeNull();
    }

    [Fact]
    public async Task PromptThatThrows_IsNoChannel()
    {
        AskUserPolicy.ConfigureForTests(AskUserMode.Ask, timeoutSeconds: 30);

        var (_, source) = await AskUserPolicy.WaitAsync(_ => throw new InvalidOperationException("弹窗炸了"));

        source.Should().Be(AskUserReplySource.NoChannel);
    }

    [Fact]
    public async Task Cancellation_Throws()
    {
        AskUserPolicy.ConfigureForTests(AskUserMode.Ask, timeoutSeconds: 30);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var never = new TaskCompletionSource<AskUserReply?>();

        var act = async () => await AskUserPolicy.WaitAsync(_ => never.Task, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── 文案:这是模型唯一能看到的东西 ──────────────────────────────────────

    [Fact]
    public void TimeoutText_TellsModelToContinueWithAssumptions_AndNeverSaysFailure()
    {
        var text = Agent.Tools.InteractionTools.DescribeAnswer(null, AskUserReplySource.Timeout, 120);

        text.Should().Contain("超时");
        text.Should().Contain("假设");
        text.Should().Contain("不要重复问");
        foreach (var bad in new[] { "失败", "错误", "重试" })
            text.Should().NotContain(bad, "出现这些词模型会原样再问一遍（死循环）");
    }

    [Fact]
    public void AutoText_SaysItDidNotAsk()
    {
        var text = Agent.Tools.InteractionTools.DescribeAnswer(null, AskUserReplySource.Auto, 120);

        text.Should().Contain("不提问");
        text.Should().Contain("假设");
        text.Should().NotContain("失败");
    }

    [Fact]
    public void NoChannelText_IsDistinctFromUserRefusal()
    {
        var refused = Agent.Tools.InteractionTools.DescribeAnswer("", AskUserReplySource.Human, 0);
        var noChannel = Agent.Tools.InteractionTools.DescribeAnswer(null, AskUserReplySource.NoChannel, 0);

        refused.Should().Contain("用户没有回答");
        noChannel.Should().Contain("提问通道");
        noChannel.Should().NotBe(refused);
    }

    [Fact]
    public void HumanAnswer_KeepsOldWording()
    {
        Agent.Tools.InteractionTools.DescribeAnswer("方案 A", AskUserReplySource.Human, 0)
            .Should().Be("用户的回答：方案 A", "旧措辞已被模型学熟，不要顺手改掉");
    }
}
