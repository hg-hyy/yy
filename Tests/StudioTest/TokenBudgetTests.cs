using Agent.Providers;
using Core.Models;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 历史预算的**单位**（2026-12-04，P1-6）。
///
/// <para><b>为什么这组用例值得单独存在</b>：预算单位从字符换成 token 之后，
/// 最容易犯的错是"换了变量名但内部还在按 Length 算"—— 编译通过、日志也好看，
/// 只是中文会话被裁得比代码片段狠 4 倍，而没人能看出问题。这里直接用"同样字符数、
/// 不同内容"的两组消息把差异量出来。</para>
/// </summary>
public class TokenBudgetTests
{
    private static ChatMessage Msg(string text) => new(ChatRole.User, text);

    [Fact]
    public void Estimator_CountsCjkHeavierThanAscii()
    {
        var zh = TokenEstimator.Estimate(new string('中', 1000));
        var en = TokenEstimator.Estimate(new string('a', 1000));

        // 中文 ≈1 token/字；英文 ≈4 字符/token。旧实现两者都按 0.6×字符算（都是 600），
        // 这正是"同一预算在两种内容下不是同一把尺子"的根源。
        zh.Should().BeGreaterThan(900);
        en.Should().BeLessThan(400);
        zh.Should().BeGreaterThan(en * 2);
    }

    [Fact]
    public void Estimator_EmptyIsZero()
    {
        TokenEstimator.Estimate("").Should().Be(0);
        TokenEstimator.Estimate(null).Should().Be(0);
    }

    [Fact]
    public void HistoryTokenBudget_PrefersExplicitTokenConfig()
    {
        var model = new AiModel { HistoryTokenBudget = 20000, HistoryCharBudget = 50000 };
        AiModelLimits.HistoryTokenBudget(model).Should().Be(20000, "显式 token 配置优先级最高");
    }

    [Fact]
    public void HistoryTokenBudget_FallsBackToCharConfigWithOldRatio()
    {
        // 老配置只有 char：按 0.6 换算，保留它原本的保守意图（不是按 0.25 突然收紧）
        var model = new AiModel { HistoryCharBudget = 12000 };
        AiModelLimits.HistoryTokenBudget(model).Should().Be(AiModelLimits.EstimateTokens(12000));
    }

    [Fact]
    public void HistoryTokenBudget_DefaultsTo8000()
    {
        AiModelLimits.HistoryTokenBudget(null).Should().Be(AiModelLimits.DefaultHistoryTokenBudget);
        AiModelLimits.HistoryTokenBudget(new AiModel()).Should().Be(AiModelLimits.DefaultHistoryTokenBudget);
    }

    [Fact]
    public void TrimToBudget_MeasuresTokensNotChars()
    {
        // 中文两条各 ~1000 token：1200 预算只装得下最后一条
        var zh = new List<ChatMessage> { Msg(new string('中', 1000)), Msg(new string('中', 1000)) };
        VectorChatHistoryProvider.TrimToBudget(zh, 1200)
            .Should().HaveCount(1, "1000 汉字 ≈ 1000 token，两条就超 1200");

        // 英文两条各 ~250 token：同样的 1200 预算装得下两条
        var en = new List<ChatMessage> { Msg(new string('a', 1000)), Msg(new string('a', 1000)) };
        VectorChatHistoryProvider.TrimToBudget(en, 1200)
            .Should().HaveCount(2, "1000 英文字符 ≈ 250 token；旧实现按字符算会误裁掉一条");
    }

    [Fact]
    public void TrimToBudget_AlwaysKeepsAtLeastOneMessage()
    {
        // 单条就超预算时仍要留它：否则模型会拿到空历史，答非所问比"少装一条"更糟
        var huge = new List<ChatMessage> { Msg(new string('中', 5000)) };
        VectorChatHistoryProvider.TrimToBudget(huge, 100).Should().HaveCount(1);
    }
}
