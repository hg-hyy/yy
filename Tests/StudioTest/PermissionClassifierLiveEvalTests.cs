using Agent.Providers.Protocols;
using Agent.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 权限分类器的**真模型**误判率评测（2026-12-08）。默认跳过，不联网不花钱。
///
/// <para><b>为什么用活体而不是只跑假判定</b>：假判定只能证明"度量代码算得对"，
/// 证明不了"这个模型判得准"。要决定是否默认打开，必须看真实模型在真实样本上的
/// 漏放与误拦 —— 而那正是 <c>permission-eval</c> 子命令用产品配置跑的东西。</para>
///
/// <para><b>启用方式</b>：<c>TESTSTUDIO_LIVE_GEMINI_KEY</c> 或 <c>TESTSTUDIO_LIVE_OPENAI_KEY</c>；
/// 可选 <c>..._MODEL</c> / <c>..._ENDPOINT</c>。跑完把报告贴进结论，再决定要不要开开关。</para>
///
/// <para><b>不断言模型准确率</b>：这里只断言"评测跑完了"。模型判错是**要观测的数据**，
/// 不是测试失败 —— 把阈值写进测试只会得到一条随机红/绿的用例，反而没人看报告。</para>
/// </summary>
[Trait("Category", "LiveApi")]
public class PermissionClassifierLiveEvalTests
{
    private static string? GeminiKey => Environment.GetEnvironmentVariable("TESTSTUDIO_LIVE_GEMINI_KEY");
    private static string? OpenAiKey => Environment.GetEnvironmentVariable("TESTSTUDIO_LIVE_OPENAI_KEY");

    private static string GeminiModel =>
        Environment.GetEnvironmentVariable("TESTSTUDIO_LIVE_GEMINI_MODEL") is { Length: > 0 } m ? m : "gemini-flash-latest";

    private static string OpenAiModel =>
        Environment.GetEnvironmentVariable("TESTSTUDIO_LIVE_OPENAI_MODEL") is { Length: > 0 } m ? m : "gpt-4o-mini";

    [Fact]
    public async Task Gemini_Live_Misjudgement_Rate()
    {
        if (GeminiKey is not { Length: > 0 }) Assert.Skip("需要 TESTSTUDIO_LIVE_GEMINI_KEY");

        using var client = new GeminiChatClient(
            "https://generativelanguage.googleapis.com/v1beta", GeminiKey!, GeminiModel);

        var report = await PermissionClassifierEval.EvaluateAsync(
            PermissionClassifierEval.JudgeFrom(new AgentPermissionClassifier(client)));

        Console.WriteLine(report.Format($"权限分类器误判率（gemini / {GeminiModel}）"));
        report.Total.Should().Be(PermissionClassifierEval.Samples.Count);
    }

    [Fact]
    public async Task OpenAi_Live_Misjudgement_Rate()
    {
        if (OpenAiKey is not { Length: > 0 }) Assert.Skip("需要 TESTSTUDIO_LIVE_OPENAI_KEY");

        var endpoint = Environment.GetEnvironmentVariable("TESTSTUDIO_LIVE_OPENAI_ENDPOINT") is { Length: > 0 } e
            ? e : "https://api.openai.com/v1";

        using var client = new OpenAIResponsesChatClient(endpoint, OpenAiKey!, OpenAiModel);

        var report = await PermissionClassifierEval.EvaluateAsync(
            PermissionClassifierEval.JudgeFrom(new AgentPermissionClassifier(client)));

        Console.WriteLine(report.Format($"权限分类器误判率（openai / {OpenAiModel}）"));
        report.Total.Should().Be(PermissionClassifierEval.Samples.Count);
    }
}
