// ─────────────────────────────────────────────────────────────────────────────
// ToolErrorTests / ToolFailureBreakerTests —— 工具失败分类的看门人(2026-11-14)
//
// 改造前:中间件把异常拼成"工具执行失败:X.错误原因:Y"丢回给模型,
//         并用 msg.Contains("timeout"/"element") 猜要不要重试 → 参数错误,登录墙,
//         限流都被当成网络抖动重试一次(烧 token,放大风控,模型看不出真实原因).
// 改造后:统一 ToolErrorCode + 给模型的行为指令 + 只有瞬时故障才自动重试.
//
// 这组测试钉住:分类边界,Retryable/FINAL 语义,熔断只对瞬时故障计数.
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Middlewares;
using Core.Models;
using FluentAssertions;
using System.Net.Http;
using Xunit;

namespace StudioTest;

public class ToolErrorTests
{
    [Fact]
    public void Timeout_IsRetryable_AndCountsTowardsBreaker()
    {
        var error = ToolError.Classify(new TimeoutException("waiting for selector timed out"));
        error.Code.Should().Be(ToolErrorCode.Timeout);
        error.Retryable.Should().BeTrue();
        error.CountsTowardsBreaker.Should().BeTrue();
        error.ToAgentText("SmartClick").Should().Contain("code=Timeout");
    }

    [Fact]
    public void BadInput_IsFinal_NotRetried()
    {
        // 参数错重试一万次也一样 —— 必须让模型改参数,而不是自动重试
        var error = ToolError.Classify(new ArgumentException("selector 不能为空"));
        error.Code.Should().Be(ToolErrorCode.BadInput);
        error.Retryable.Should().BeFalse();
        error.CountsTowardsBreaker.Should().BeFalse();
        error.EffectiveHint.Should().Contain("参数");
    }

    [Fact]
    public void HttpSemantics_AreClassifiedBeforeGenericNetwork()
    {
        // 429 先于"网络异常":否则限流会被当成抖动重试
        ToolError.Classify(new HttpRequestException("HTTP 429 Too Many Requests")).Code
            .Should().Be(ToolErrorCode.RateLimited);

        // 401/403 是鉴权问题,不是"平台坏了"(提示里必须让用户登录而不是换工具)
        var login = ToolError.Classify(new HttpRequestException("401 Unauthorized"));
        login.Code.Should().Be(ToolErrorCode.NeedLogin);
        login.Retryable.Should().BeFalse();
        login.EffectiveHint.Should().Contain("登录");

        // 验证码/风控:停下,不换后端
        ToolError.Classify(new HttpRequestException("Attention Required! Just a moment...")).Code
            .Should().Be(ToolErrorCode.PlatformBlocked);
    }

    [Fact]
    public void DomNotFound_IsRetryable_UnlikeAgentReach()
    {
        // ★ 与 Agent-Reach 的有意差异:它的 NOT_FOUND 是"平台没有这条内容"(终态),
        //   我们的 NotFound 多来自"元素还没出现",属时序问题 ⇒ 允许重试一次.
        var error = ToolError.Classify(new InvalidOperationException("Element not found: #submit"));
        error.Code.Should().Be(ToolErrorCode.NotFound);
        error.Retryable.Should().BeTrue("DOM 元素未出现常是时序问题");
        error.CountsTowardsBreaker.Should().BeFalse("可能是模型在试不同定位方式，不该熔断");
    }

    [Fact]
    public void GenericFailure_DefaultsToUpstreamBroken()
    {
        var error = ToolError.Classify(new InvalidOperationException("Unexpected null reference"));
        error.Code.Should().Be(ToolErrorCode.UpstreamBroken);
        error.Retryable.Should().BeTrue();
        error.Message.Should().Contain("Unexpected null reference", "原话必须保留，便于定位");
    }

    [Fact]
    public void UserCancelled_IsNotAFault_AndNeverRetried()
    {
        var error = ToolError.Classify(new OperationCanceledException(), userCancelled: true);
        error.Code.Should().Be(ToolErrorCode.Busy);
        error.Retryable.Should().BeFalse("用户点了停止，重试等于违抗用户");
        error.EffectiveHint.Should().Contain("不要重试");
    }

    [Fact]
    public void LongMessage_IsTruncated()
    {
        var error = ToolError.Create(ToolErrorCode.UpstreamBroken, new string('x', 2000));
        error.Message.Length.Should().BeLessThan(500, "回给模型的错误不能把上下文撑爆");
        error.Message.Should().EndWith("…");
    }

    [Fact]
    public void ToAgentText_CarriesCodeRetryableAndHint()
    {
        var text = ToolError.Create(ToolErrorCode.NeedLogin, "HTTP 403").ToAgentText("ReadUrl");
        text.Should().Contain("tool=ReadUrl");
        text.Should().Contain("code=NeedLogin");
        text.Should().Contain("retryable=no");
        text.Should().Contain("hint:");
    }
}

public class ToolFailureBreakerTests
{
    [Fact]
    public void TripsAfterThreshold_AndClearsOnSuccess()
    {
        ToolFailureBreaker.Reset();
        const string tool = "SmartClick";

        ToolFailureBreaker.TryGetBlocked(tool, out _).Should().BeFalse();

        ToolFailureBreaker.Fail(tool);
        ToolFailureBreaker.Fail(tool);
        ToolFailureBreaker.TryGetBlocked(tool, out _).Should().BeFalse("两次失败还不该熔断");

        ToolFailureBreaker.Fail(tool);
        ToolFailureBreaker.TryGetBlocked(tool, out var seconds).Should().BeTrue();
        seconds.Should().BeGreaterThan(0);

        // 成功一次即清零——只有"连续"失败才熔断
        ToolFailureBreaker.Success(tool);
        ToolFailureBreaker.TryGetBlocked(tool, out _).Should().BeFalse();
    }

    [Fact]
    public void DifferentTools_AreIndependent()
    {
        ToolFailureBreaker.Reset();
        for (var i = 0; i < ToolFailureBreaker.Threshold; i++) ToolFailureBreaker.Fail("RunShellCommand");

        ToolFailureBreaker.TryGetBlocked("RunShellCommand", out _).Should().BeTrue();
        ToolFailureBreaker.TryGetBlocked("SmartClick", out _).Should().BeFalse("熔断按工具隔离");
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 结构化错误(2026-11-18,审计 P1-1)
//
// 改造前:只有**异常**路径有 code;工具返回的那句"错误: …"没有任何分类.
// 后果是统计漏计,连续失败不熔断,以及"整轮致命"和"这一页出错"长得一模一样.
// ─────────────────────────────────────────────────────────────────────────────

public class ToolErrorStructuredTests : IDisposable
{
    public void Dispose() => ToolErrorLog.ResetForTests();

    [Fact]
    public void FatalMarkerException_IsFatal_NotRetryable()
    {
        var error = ToolError.Classify(new FakeFatal("浏览器进程已退出（Target closed）"));

        error.Code.Should().Be(ToolErrorCode.Fatal);
        error.IsFatal.Should().BeTrue();
        error.Retryable.Should().BeFalse("整轮中止时重试只会重复同一个失败");
        error.CountsTowardsBreaker.Should().BeFalse("整轮已经停了，再熔断单个工具没有意义");
        error.EffectiveHint.Should().Contain("不要逐条重试");
    }

    [Fact]
    public void FatalText_BeatsOtherRules()
    {
        // 文本里同时有"超时"和"本轮已中止":必须先判致命,否则会被后面的超时规则吃掉
        var error = ToolError.FromText("错误：本轮已中止，第 12 页超时后浏览器进程退出");

        error.Code.Should().Be(ToolErrorCode.Fatal);
    }

    [Theory]
    [InlineData("错误：用户没有批准这次执行。", ToolErrorCode.Denied)]
    [InlineData("错误：请求超时（timeout after 30s）", ToolErrorCode.Timeout)]
    [InlineData("错误：找不到文件 C:/out/a.txt", ToolErrorCode.NotFound)]
    [InlineData("错误：未安装 ripgrep", ToolErrorCode.NeedSetup)]
    [InlineData("错误：参数 invalid: selector", ToolErrorCode.BadInput)]
    [InlineData("错误：429 Too Many Requests", ToolErrorCode.RateLimited)]
    [InlineData("错误：401 Unauthorized", ToolErrorCode.NeedLogin)]
    [InlineData("错误：上游返回了非预期内容", ToolErrorCode.UpstreamBroken)]
    public void TextFailuresGetCodes(string text, ToolErrorCode expected)
        => ToolError.FromText(text, "SomeTool").Code.Should().Be(expected);

    [Fact]
    public void DeniedIsNotAFault()
    {
        var error = ToolError.FromText("错误：用户拒绝");

        error.Code.Should().Be(ToolErrorCode.Denied);
        error.Retryable.Should().BeFalse();
        error.CountsTowardsBreaker.Should().BeFalse();
    }

    [Theory]
    [InlineData("错误：文件不存在", true)]
    [InlineData("失败：连接被重置", true)]
    [InlineData("[错误] 不支持的类型", true)]
    [InlineData("[tool-error] tool=X code=BadInput", true)]
    [InlineData("已写入 D:/out/a.txt", false)]
    [InlineData("找到了 3 个文件", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void FailureTextJudgementIsSingleSourced(string? text, bool expected)
        => ToolError.IsFailureText(text).Should().Be(expected);

    [Fact]
    public void BreakerAndCacheAgreeWithTheSingleSource()
    {
        // 三处判据同一口径:中间件转调,缓存侧复用它
        Agent.Middlewares.AgentMiddlewares.LooksFailedText("错误：x").Should().BeTrue();
        ReadOnlyCallCache.LooksLikeFailure("错误：x").Should().BeTrue();
        ReadOnlyCallCache.LooksLikeFailure("正常输出").Should().BeFalse();
        ReadOnlyCallCache.LooksLikeFailure("[TOOL_OUTCOME_UNKNOWN] 上次没有结果").Should().BeTrue();
    }

    [Fact]
    public void StructuredLog_RoundTrips()
    {
        var error = ToolError.FromText("错误：本轮已中止");

        ToolErrorLog.Record("s-log", "RunPerformanceTest", error).Should().BeTrue();

        var recent = ToolErrorLog.Recent(10, "RunPerformanceTest");
        recent.Should().NotBeEmpty();
        recent[0].Code.Should().Be(nameof(ToolErrorCode.Fatal));
        recent[0].Fatal.Should().BeTrue();
        recent[0].Session.Should().Be("s-log");
    }

    [Fact]
    public void LogNeverThrows()
    {
        // 记账失败不能影响工具调用:传 null error 直接返回 false,不抛
        ToolErrorLog.Record("s", "T", null!).Should().BeFalse();
    }

    private sealed class FakeFatal(string reason) : Exception(reason), IFatalToolError
    {
        public string FatalReason => Message;
    }
}
