using Agent.Middlewares;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 空回复重试（2026-12-09，P2；对齐 FreeHand 的 "empty reply → retry 3"）。
///
/// <para><b>为什么是真问题</b>：国内端点偶发 200 + 空文本（之前 `yzs` 推理模型
/// `max_tokens` 太小导致 content 空串）。`ModelRetry` 原本只在**异常**时重试，
/// 空回复是成功返回 ⇒ 被当成一轮正常回答，用户看到"模型没说话"。</para>
///
/// <para><b>三条不能破</b>：① 只认"什么都没有"（有工具调用/图片不算空）；
/// ② 最多 3 次，到顶原样返回；③ 流式不吐空白给用户（有界缓冲，有实质内容立即 flush）。</para>
/// </summary>
public class EmptyReplyRetryTests
{
    private static readonly ModelRetryPolicy Fast = new(true, 3, 0, 0);

    // ── 纯判据 ────────────────────────────────────────────────────────────

    [Fact]
    public void Empty_text_is_empty()
    {
        ModelRecovery.IsEmptyResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, ""))).Should().BeTrue();
        ModelRecovery.IsEmptyResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "   \n"))).Should().BeTrue();
    }

    [Fact]
    public void No_message_is_empty()
    {
        ModelRecovery.IsEmptyResponse(new ChatResponse()).Should().BeTrue();
        ModelRecovery.IsEmptyResponse(null).Should().BeTrue();
    }

    [Fact]
    public void Text_content_is_not_empty()
    {
        ModelRecovery.IsEmptyResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "回答"))).Should().BeFalse();
    }

    [Fact]
    public void Tool_call_without_text_is_NOT_empty()
    {
        // ★ 关键：合法的"只调工具不说话"不能被当成空回复反复重试 ——
        //   那会烧钱、破坏工具链，还会让模型永远拿不到工具结果。
        var msg = new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("call-1", "ReadFile", new Dictionary<string, object?> { ["path"] = "a.txt" }),
        ]);
        ModelRecovery.IsEmptyResponse(new ChatResponse(msg)).Should().BeFalse();
    }

    [Fact]
    public void Image_content_is_not_empty()
    {
        var msg = new ChatMessage(ChatRole.Assistant,
        [
            new TextContent("  "),
            new DataContent(new byte[] { 1, 2, 3 }, "image/png"),
        ]);
        ModelRecovery.IsEmptyResponse(new ChatResponse(msg)).Should().BeFalse();
    }

    // ── 非流式重试 ────────────────────────────────────────────────────────

    private sealed class ScriptedClient(params string[] replies) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var index = Math.Min(Calls, replies.Length - 1);
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, replies[index])));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("本组只测非流式");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Empty_reply_retries_until_nonempty()
    {
        using var _ = ModelRetryPolicy.UseForTests(Fast);
        var inner = new ScriptedClient("", "  ", "真正的回答");
        var client = inner.AsBuilder().Use(ModelRetry.Middleware, ModelRetry.StreamingMiddleware).Build();

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        response.Text.Should().Be("真正的回答");
        inner.Calls.Should().Be(3, "两次空回复后第三次成功");
    }

    [Fact]
    public async Task Never_retries_more_than_three_times()
    {
        using var _ = ModelRetryPolicy.UseForTests(Fast);
        var inner = new ScriptedClient("");
        var client = inner.AsBuilder().Use(ModelRetry.Middleware, ModelRetry.StreamingMiddleware).Build();

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        response.Text.Should().BeEmpty("到顶后原样返回，不能无限循环");
        inner.Calls.Should().Be(4, "首次 + 3 次重试");
    }

    [Fact]
    public async Task Nonempty_reply_does_not_retry()
    {
        using var _ = ModelRetryPolicy.UseForTests(Fast);
        var inner = new ScriptedClient("一次就好");
        var client = inner.AsBuilder().Use(ModelRetry.Middleware, ModelRetry.StreamingMiddleware).Build();

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        inner.Calls.Should().Be(1);
    }

    // ── 流式 ──────────────────────────────────────────────────────────────

    private sealed class StreamingClient(params string[][] rounds) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("本组只测流式");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var index = Math.Min(Calls, rounds.Length - 1);
            Calls++;
            foreach (var text in rounds[index])
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(text)]);
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Streaming_blank_updates_are_buffered_and_retried()
    {
        using var _ = ModelRetryPolicy.UseForTests(Fast);
        var inner = new StreamingClient([""], ["  "], ["真实回答"]);
        var client = inner.AsBuilder().Use(ModelRetry.Middleware, ModelRetry.StreamingMiddleware).Build();

        var texts = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            texts.Add(update.Text ?? "");

        inner.Calls.Should().Be(3, "两轮全空白后第三轮成功");
        texts.Should().ContainSingle().Which.Should().Be("真实回答", "空白 update 不能吐给用户");
    }

    [Fact]
    public async Task Streaming_content_is_flushed_immediately()
    {
        using var _ = ModelRetryPolicy.UseForTests(Fast);
        // 第一轮有实质内容 ⇒ 不该重试，且内容原样吐出
        var inner = new StreamingClient(["你好"]);
        var client = inner.AsBuilder().Use(ModelRetry.Middleware, ModelRetry.StreamingMiddleware).Build();

        var texts = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            texts.Add(update.Text ?? "");

        inner.Calls.Should().Be(1);
        texts.Should().ContainSingle().Which.Should().Be("你好");
    }

    // ── 接线 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Both_middlewares_handle_empty_replies()
    {
        var src = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Middlewares", "ModelRetry.cs"));

        src.Should().Contain("ModelRecovery.IsEmptyResponse(response)", "非流式判空");
        src.Should().Contain("probing && probe.Count > 0", "流式判空");
        // ★ 每轮重置：放在循环外会让第二次重试直接跳过判据
        var streaming = src.IndexOf("StreamingMiddleware", StringComparison.Ordinal);
        var reset = src.IndexOf("每轮重试都要重新探测", StringComparison.Ordinal);
        reset.Should().BeGreaterThan(streaming);
    }
}
