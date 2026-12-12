using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 反复提问的候选挖掘（2026-12-05，调研报告 ⑤ 来源 ②）。
///
/// <para><b>为什么产出「候选」而不是直接进常驻答案</b>：真实数据里 57 条问答记忆的答案是
/// 模型当轮的回复，混着「❌ 服务异常 400」「你好！有什么可以帮你」。自动升级成每轮注入的事实，
/// 比没有更糟 —— 所以这里只给清单，人确认后才用 <c>AppendWorkingMemory</c> 记成结论。</para>
/// </summary>
public class MentalModelCandidateTests
{
    private static WorkingMemoryEntry Qa(string text, int proof = 1) => new()
    {
        Id = "x", Text = text, Proof = proof,
        At = DateTime.Now, LastConfirmed = DateTime.Now,
    };

    [Fact]
    public void RepeatedQuestion_AcrossSessions_BecomesCandidate()
    {
        var result = MentalModelService.ExtractRepeatedQuestions(
        [
            ("s1", Qa("问：登录超时怎么处理 → 答：把超时调到 3000ms 并重试两次")),
            ("s2", Qa("问：登录超时怎么处理 → 答：超时阈值改 3s")),
        ]);

        result.Should().ContainSingle();
        result[0].Sessions.Should().Be(2);
        result[0].Times.Should().Be(2);
        result[0].BestAnswer.Should().Be("超时阈值改 3s", "取最短的非空答案：长答案往往是模型绕圈");
    }

    [Fact]
    public void SameQuestionInOneSession_IsNotEnough()
    {
        // 一个会话里问五遍 = 自己反复追问，不代表"每个新会话都需要"
        var result = MentalModelService.ExtractRepeatedQuestions(
        [
            ("s1", Qa("问：这个接口怎么调 → 答：见文档")),
            ("s1", Qa("问：这个接口怎么调 → 答：见文档")),
            ("s1", Qa("问：这个接口怎么调 → 答：见文档")),
        ]);

        result.Should().BeEmpty();
    }

    [Fact]
    public void FailedAnswers_AreFilteredOut()
    {
        // 真实数据里最常见的一类：模型当轮挂了，答案是一条错误日志
        var result = MentalModelService.ExtractRepeatedQuestions(
        [
            ("s1", Qa("问：这段代码什么意思 → 答：❌ **服务异常**: Service request failed. Status: 400")),
            ("s2", Qa("问：这段代码什么意思 → 答：❌ **服务异常**: Service request failed. Status: 400")),
        ]);

        result.Should().BeEmpty("失败日志不是答案，升级成常驻事实比没有更糟");
    }

    [Theory]
    [InlineData("问：你好 → 答：你好！有什么可以帮你")]
    [InlineData("问：谢谢 → 答：不客气")]
    public void Greetings_AreFilteredOut(string text)
    {
        MentalModelService.ExtractRepeatedQuestions(
        [
            ("s1", Qa(text)),
            ("s2", Qa(text)),
        ]).Should().BeEmpty();
    }

    [Fact]
    public void WordBagNormalization_MergesDifferentPhrasings()
    {
        // 「帮我查一下登录超时」与「登录超时怎么查」去掉客套词后是「查登录超时」与「登录超时查」，
        // 只做替换会得到两个不同的键；按字排序成词袋后才碰得到一起
        var result = MentalModelService.ExtractRepeatedQuestions(
        [
            ("s1", Qa("问：帮我查一下登录超时 → 答：看接口文档 3.2")),
            ("s2", Qa("问：登录超时怎么查 → 答：查 SosSearchText")),
        ]);

        result.Should().ContainSingle("同一件事的两种问法要能并到一起");
        result[0].Times.Should().Be(2);
    }

    [Fact]
    public void ShortQuestions_AreFilteredOut()
    {
        MentalModelService.ExtractRepeatedQuestions(
        [
            ("s1", Qa("问：啥 → 答：什么")),
            ("s2", Qa("问：啥 → 答：什么")),
        ]).Should().BeEmpty("两个字的问题没有信息量");
    }

    [Fact]
    public void NonQaEntries_AreIgnored()
    {
        // 模型主动写的结论（不带「问：」前缀）不参与这个扫描
        MentalModelService.ExtractRepeatedQuestions(
        [
            ("s1", Qa("项目使用 build.bat 构建")),
            ("s2", Qa("项目使用 build.bat 构建")),
        ]).Should().BeEmpty();
    }

    [Fact]
    public void RenderCandidates_IsActionable()
    {
        var md = MentalModelService.RenderCandidates(
        [
            new MentalModelCandidate
            {
                Question = "登录超时怎么处理", Sessions = 3, Times = 4,
                BestAnswer = "超时阈值改 3s",
            },
        ]);

        md.Should().Contain("待人工确认");
        md.Should().Contain("3 个会话 · 4 次");
        md.Should().Contain("超时阈值改 3s");
        md.Should().Contain("AppendWorkingMemory", "要告诉人下一步怎么做");
    }

    [Fact]
    public void EmptyCandidates_RenderEmpty()
        => MentalModelService.RenderCandidates([]).Should().BeEmpty();
}
