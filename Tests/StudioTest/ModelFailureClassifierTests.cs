// ─────────────────────────────────────────────────────────────────────────────
// ModelFailureClassifierTests —— "这次失败该不该重试"的判据（2026-11-15）
//
// 背景（移植 pi 的 utils/retry.ts + utils/overflow.ts）：重试次数是有限资源。
// 三条最常被误判成"抖动"的终态错误 —— 配额/计费、400 结构性错误、上下文超长 ——
// 重试 100% 再失败，却会把预算烧光，还让用户以为"网络不好"。
//
// 判定顺序在这里被钉死：终态语义先于瞬时语义（否则 "429 quota exceeded" 会被判成可重试）。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class ModelFailureClassifierTests
{
    private static ModelFailure Classify(string message) => ModelFailureClassifier.Classify(new Exception(message));

    [Theory]
    [InlineData("insufficient_quota: you exceeded your current quota")]
    [InlineData("HTTP 429: Monthly usage limit reached")]
    [InlineData("{\"code\":1308,\"message\":\"您的额度已用尽\"}")]
    [InlineData("GoUsageLimitError: free tier exhausted")]
    [InlineData("账单欠费，请充值后再试")]
    public void QuotaErrors_AreTerminal(string message)
    {
        var failure = Classify(message);

        failure.Kind.Should().Be(ModelFailureKind.Quota, "配额/计费类等几秒不会变好");
        failure.Retryable.Should().BeFalse();
    }

    [Theory]
    [InlineData("401 Unauthorized")]
    [InlineData("403 Forbidden: permission denied")]
    [InlineData("Invalid API key provided")]
    public void AuthErrors_AreTerminal(string message)
    {
        Classify(message).Retryable.Should().BeFalse("鉴权要人处理，重试只是重复失败");
    }

    [Theory]
    [InlineData("400 Bad Request: messages 参数非法")]
    [InlineData("422 Unprocessable Entity: invalid parameter 'tools'")]
    public void BadRequests_AreTerminal(string message)
    {
        Classify(message).Kind.Should().Be(ModelFailureKind.BadRequest);
        Classify(message).Retryable.Should().BeFalse("原样重发结构性错误必然再失败");
    }

    [Theory]
    [InlineData("prompt is too long: 213462 tokens > 200000 maximum")]
    [InlineData("This endpoint's maximum context length is 131072 tokens")]
    [InlineData("400 This model's maximum context length is 32768 tokens")]
    public void ContextOverflow_IsTerminal_AndClassifiedSeparately(string message)
    {
        var failure = Classify(message);

        failure.Kind.Should().Be(ModelFailureKind.ContextOverflow,
            "超长属于压缩管线的活，不该吃重试预算（pi 同口径）");
        failure.Retryable.Should().BeFalse();
    }

    [Theory]
    [InlineData("503 Service Unavailable")]
    [InlineData("529 overloaded_error")]
    [InlineData("429 Too Many Requests")]
    [InlineData("read ECONNRESET")]
    [InlineData("Anthropic stream ended before message_stop")]
    [InlineData("upstream connect error or disconnect/reset before headers")]
    [InlineData("连接被重置")]
    public void TransientErrors_AreRetryable(string message)
    {
        var failure = Classify(message);

        failure.Kind.Should().Be(ModelFailureKind.Transient);
        failure.Retryable.Should().BeTrue();
    }

    [Fact]
    public void QuotaWording_Wins_OverRateLimitWording()
    {
        // 真实形态：网关把配额耗尽包成 429。先认 429 就会重试一整轮，纯属烧钱。
        var failure = Classify("429 {\"error\":{\"code\":\"insufficient_quota\"}}");

        failure.Kind.Should().Be(ModelFailureKind.Quota, "终态语义必须优先于瞬时语义");
        failure.Retryable.Should().BeFalse();
    }

    [Fact]
    public void UserCancellation_IsNeverRetried()
    {
        ModelFailureClassifier.Classify(new OperationCanceledException(), userCancelled: true)
            .Kind.Should().Be(ModelFailureKind.Cancelled);
        ModelFailureClassifier.Classify(new OperationCanceledException(), userCancelled: true)
            .Retryable.Should().BeFalse();
    }

    [Fact]
    public void ClientSideTimeout_WithNoCancellation_CountsAsTransient()
    {
        // HttpClient 超时抛 TaskCanceledException，但 ct 没被取消 —— 这是网络问题，不是用户停止
        var failure = ModelFailureClassifier.Classify(new TaskCanceledException("The request timed out."));

        failure.Retryable.Should().BeTrue("区分不了就按瞬时处理：重试一次远便宜于把网络问题报成用户取消");
    }

    [Fact]
    public void UnknownError_FailsFast()
    {
        // 认不出来的错误不重试：宁可不重试，也不要盲目烧预算
        Classify("some brand new provider error we never saw").Retryable.Should().BeFalse();
    }

    [Fact]
    public void DelayFor_IsExponential_AndCapped()
    {
        var policy = new ModelRetryPolicy(true, 5, 800, 5_000);

        policy.DelayFor(1).Should().Be(800);
        policy.DelayFor(2).Should().Be(1_600);
        policy.DelayFor(3).Should().Be(3_200);
        policy.DelayFor(4).Should().Be(5_000, "超过封顶就按封顶，不能无限等");
        policy.DelayFor(40).Should().Be(5_000, "指数必须夹住，否则 int 溢出成负数");
    }

    [Fact]
    public void FailureKind_CanRideOnTheOriginalException_WithoutChangingItsType()
    {
        // 放弃重试时必须原样抛原始异常：UI 靠 ClientResultException 抠服务端 body，
        // 包装成自定义异常 = 400 的真实原因被丢掉。分类结果只能挂在 Data 上。
        var original = new InvalidOperationException("503 Service Unavailable");
        original.Data[ModelFailureData.Key] = ModelFailureKind.Transient.ToString();

        ModelFailureData.TryGet(original, out var kind).Should().BeTrue();
        kind.Should().Be(ModelFailureKind.Transient);
        original.Should().BeAssignableTo<InvalidOperationException>("异常类型不能被替换");

        ModelFailureData.TryGet(new Exception("no marker"), out _).Should().BeFalse();
        ModelFailureData.TryGet(null, out _).Should().BeFalse();
    }

    [Fact]
    public void DefaultPolicy_MatchesPiShape()
    {
        ModelRetryPolicy.Default.MaxRetries.Should().Be(3);
        ModelRetryPolicy.Default.BaseDelayMs.Should().Be(800);
        ModelRetryPolicy.Default.MaxDelayMs.Should().Be(60_000, "pi 的 maxAgentDelayMs 默认 60s");
    }
}
