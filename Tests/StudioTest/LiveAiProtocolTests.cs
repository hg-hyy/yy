using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agent.Providers.Protocols;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 真实端点的活体验证（2026-12-07）。
///
/// <para><b>为什么要它</b>：<see cref="AiProtocolTests"/> 用假端点证明"请求/解析符合官方线格式"，
/// 但线格式是人读文档写的，真实服务端还会校验字段白名单、鉴权头、模型名。这一组测试专门补那一层：
/// 只要给了 Key 就真打一次，证明适配器不是"只在假端点上成立"。</para>
///
/// <para><b>默认跳过</b>（不联网、不花钱）：
/// <c>TESTSTUDIO_LIVE_GEMINI_KEY</c> / <c>TESTSTUDIO_LIVE_OPENAI_KEY</c>；
/// 可选 <c>TESTSTUDIO_LIVE_GEMINI_MODEL</c>（默认 gemini-flash-latest）、
/// <c>TESTSTUDIO_LIVE_OPENAI_MODEL</c>（默认 gpt-4o-mini）。</para>
/// </summary>
[Trait("Category", "LiveApi")]
public class LiveAiProtocolTests
{
    private static string? GeminiKey => Environment.GetEnvironmentVariable("TESTSTUDIO_LIVE_GEMINI_KEY");
    private static string? OpenAiKey => Environment.GetEnvironmentVariable("TESTSTUDIO_LIVE_OPENAI_KEY");

    /// <summary>默认用官方别名：具体版本号会被"新用户不可用"下线（实测 gemini-2.5-flash 已 404）。</summary>
    private static string GeminiModel =>
        Environment.GetEnvironmentVariable("TESTSTUDIO_LIVE_GEMINI_MODEL") is { Length: > 0 } m ? m : "gemini-flash-latest";

    private static string OpenAiModel =>
        Environment.GetEnvironmentVariable("TESTSTUDIO_LIVE_OPENAI_MODEL") is { Length: > 0 } m ? m : "gpt-4o-mini";

    private const string GeminiEndpoint = "https://generativelanguage.googleapis.com/v1beta";

    /// <summary>默认官方端点；自建网关/中转填 <c>TESTSTUDIO_LIVE_OPENAI_ENDPOINT</c>。</summary>
    private static string OpenAiEndpoint =>
        Environment.GetEnvironmentVariable("TESTSTUDIO_LIVE_OPENAI_ENDPOINT") is { Length: > 0 } e
            ? e : "https://api.openai.com/v1";

    // ── Gemini ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Gemini_Live_TextCompletion()
    {
        if (GeminiKey is not { Length: > 0 }) Assert.Skip("需要 TESTSTUDIO_LIVE_GEMINI_KEY");

        using var client = new GeminiChatClient(GeminiEndpoint, GeminiKey!, GeminiModel);

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "用一句话说明你在做什么。")],
            new ChatOptions { Instructions = "回答控制在 30 字内。", MaxOutputTokens = 256, Temperature = 0.2f });

        response.Text.Should().NotBeNullOrWhiteSpace();
        response.Usage!.InputTokenCount.Should().BeGreaterThan(0);
        response.Usage.OutputTokenCount.Should().BeGreaterThan(0);
        response.FinishReason.Should().Be(ChatFinishReason.Stop);
        Console.WriteLine($"[gemini] {GeminiModel} → {response.Text.Trim()} (in={response.Usage.InputTokenCount}, out={response.Usage.OutputTokenCount})");
    }

    [Fact]
    public async Task Gemini_Live_StreamingCarriesUsage()
    {
        if (GeminiKey is not { Length: > 0 }) Assert.Skip("需要 TESTSTUDIO_LIVE_GEMINI_KEY");

        using var client = new GeminiChatClient(GeminiEndpoint, GeminiKey!, GeminiModel);

        var text = new System.Text.StringBuilder();
        UsageDetails? usage = null;
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "数到五，只输出数字。")],
            new ChatOptions { MaxOutputTokens = 256, Temperature = 0f }))
        {
            text.Append(update.Text);
            usage ??= update.Contents.OfType<UsageContent>().FirstOrDefault()?.Details;
        }

        text.ToString().Should().NotBeNullOrWhiteSpace();
        usage.Should().NotBeNull("流式必须能拿到用量，否则 TokenMeter 记 0");
        usage!.InputTokenCount.Should().BeGreaterThan(0);
        Console.WriteLine($"[gemini stream] '{text.ToString().Trim()}' in={usage.InputTokenCount} out={usage.OutputTokenCount}");
    }

    [Fact]
    public async Task Gemini_Live_ToolCall()
    {
        if (GeminiKey is not { Length: > 0 }) Assert.Skip("需要 TESTSTUDIO_LIVE_GEMINI_KEY");

        using var client = new GeminiChatClient(GeminiEndpoint, GeminiKey!, GeminiModel);

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "调用 Echo 工具，text 参数填 hi。只调用工具，不要自己回答。")],
            new ChatOptions
            {
                MaxOutputTokens = 512,
                Tools = [AIFunctionFactory.Create((string text) => $"echo:{text}", "Echo", "把传入的文本原样回显")],
            });

        var call = response.Messages[0].Contents.OfType<FunctionCallContent>().FirstOrDefault();
        call.Should().NotBeNull("Gemini 必须把 functionCall 映射成 FunctionCallContent");
        call!.Name.Should().Be("Echo");
        call.Arguments.Should().ContainKey("text");
        Console.WriteLine($"[gemini tool] {call.Name}({string.Join(",", call.Arguments!.Select(kv => $"{kv.Key}={kv.Value}"))})");
    }

    [Fact]
    public async Task Gemini_Live_EmbeddingIs1024Dimensions()
    {
        if (GeminiKey is not { Length: > 0 }) Assert.Skip("需要 TESTSTUDIO_LIVE_GEMINI_KEY");

        // 本仓向量表固定 1024 维；Gemini 默认 3072，靠 outputDimensionality 压下来
        using var generator = new GeminiEmbeddingGenerator(GeminiEndpoint, "gemini-embedding-001", GeminiKey);

        var result = await generator.GenerateAsync(["hello world"]);
        var vector = result.Single().Vector;

        vector.Length.Should().Be(1024);
        vector.ToArray().Any(v => v != 0).Should().BeTrue();
        Console.WriteLine($"[gemini embedding] dim={vector.Length}");
    }

    // ── OpenAI Responses ───────────────────────────────────────────────────

    [Fact]
    public async Task Responses_Live_TextCompletion()
    {
        if (OpenAiKey is not { Length: > 0 }) Assert.Skip("需要 TESTSTUDIO_LIVE_OPENAI_KEY");

        using var client = new OpenAIResponsesChatClient(OpenAiEndpoint, OpenAiKey!, OpenAiModel);

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "用一句话回答：1+1 等于几？")],
            new ChatOptions { Instructions = "回答控制在 20 字内。", MaxOutputTokens = 256 });

        response.Text.Should().NotBeNullOrWhiteSpace();
        response.Usage!.InputTokenCount.Should().BeGreaterThan(0);
        Console.WriteLine($"[responses] {OpenAiModel} → {response.Text.Trim()} (in={response.Usage.InputTokenCount}, out={response.Usage.OutputTokenCount})");
    }

    [Fact]
    public async Task Responses_Live_StreamingCarriesUsageAndToolCall()
    {
        if (OpenAiKey is not { Length: > 0 }) Assert.Skip("需要 TESTSTUDIO_LIVE_OPENAI_KEY");

        using var client = new OpenAIResponsesChatClient(OpenAiEndpoint, OpenAiKey!, OpenAiModel);

        var text = new System.Text.StringBuilder();
        UsageDetails? usage = null;
        FunctionCallContent? call = null;

        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "调用 Echo 工具，text 参数填 hi。只调用工具。")],
            new ChatOptions
            {
                MaxOutputTokens = 512,
                Tools = [AIFunctionFactory.Create((string text) => $"echo:{text}", "Echo", "把传入的文本原样回显")],
            }))
        {
            text.Append(update.Text);
            usage ??= update.Contents.OfType<UsageContent>().FirstOrDefault()?.Details;
            call ??= update.Contents.OfType<FunctionCallContent>().FirstOrDefault();
        }

        // ★ 这两条正是官方适配器缺的：response.completed 被丢 ⇒ 用量与工具调用都拿不到
        usage.Should().NotBeNull("流式必须能拿到用量");
        usage!.InputTokenCount.Should().BeGreaterThan(0);
        call.Should().NotBeNull();
        call!.Name.Should().Be("Echo");
        Console.WriteLine($"[responses stream] call={call.Name} in={usage.InputTokenCount} out={usage.OutputTokenCount}");
    }
}
