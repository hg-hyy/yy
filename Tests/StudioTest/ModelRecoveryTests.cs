// ─────────────────────────────────────────────────────────────────────────────
// ModelRecoveryTests —— 模型请求被端点结构性拒绝时的自愈判据（2026-12-08）
//
// 两个真缺口：① 图片/推理块被 400 拒绝 ⇒ 剥掉重试；② 上下文溢出 ⇒ 压一次再重试。
// 这里把「什么该剥、什么绝不剥、剥几次、压不动怎么办」全部钉死。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Middlewares;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

public class ModelRecoveryTests
{
    // ── 判据（纯函数）────────────────────────────────────────────────────────

    [Theory]
    [InlineData("HTTP 400 invalid_image: unsupported format")]
    [InlineData("400 Bad Request: image_url is not supported by this model")]
    [InlineData("422 vision is disabled for this deployment")]
    [InlineData("图片格式错误，无法处理")]
    public void ImageRejection_IsRecognized(string error)
        => ModelRecovery.IsImageRejection(error).Should().BeTrue();

    [Theory]
    [InlineData("content filter rejected the image")]
    [InlineData("safety policy blocked the request")]
    [InlineData("用户内容违规，请求被拒")]
    [InlineData("503 Service Unavailable")]
    [InlineData("prompt is too long: 200000 tokens")]
    public void ImageRejection_DoesNotFire_OnSafetyOrUnrelated(string error)
        => ModelRecovery.IsImageRejection(error).Should().BeFalse();

    [Theory]
    [InlineData("400 invalid signature in reasoning item")]
    [InlineData("thinking signature is invalid after model change")]
    public void ReasoningRejection_IsRecognized(string error)
        => ModelRecovery.IsReasoningRejection(error).Should().BeTrue();

    [Fact]
    public void SafetyRefusal_Wins_OverEveryRecoveryPattern()
    {
        ModelRecovery.IsSafetyRefusal("content filter: image rejected").Should().BeTrue();
        ModelRecovery.IsReasoningRejection("safety refusal: invalid signature").Should().BeFalse();
    }

    [Fact]
    public void StripImages_RemovesImageParts_AndLeavesModelVisibleNote()
    {
        var msg = new ChatMessage(ChatRole.User, new AIContent[]
        {
            new TextContent("看这张图"),
            new DataContent(new byte[] { 1, 2, 3 }, "image/png"),
            new UriContent("https://example.com/a.png", "image/png"),
            new DataContent(new byte[] { 4, 5 }, "audio/wav"),
        })
        { MessageId = "m-7", AuthorName = "张三" };
        var plain = new ChatMessage(ChatRole.User, "纯文本");

        var result = ModelRecovery.StripImages([msg, plain], out var n);

        n.Should().Be(2);
        result[1].Should().BeSameAs(plain, "没图片的消息不该换实例");
        result[0].MessageId.Should().Be("m-7");
        result[0].AuthorName.Should().Be("张三");
        result[0].Contents.OfType<TextContent>().Should().ContainSingle(t => t.Text == "看这张图");
        result[0].Contents.OfType<DataContent>().Should().ContainSingle(d => d.MediaType == "audio/wav");
        result[0].Contents.Any(c => c is UriContent).Should().BeFalse();
        result[0].Contents.OfType<TextContent>()
            .Any(t => t.Text == ModelRecovery.ImageStrippedNote).Should().BeTrue(
            "静默丢图比报错更难查——必须留一条模型可见的说明");
    }

    [Fact]
    public void StripImages_WithNoImage_ReturnsSameInstance()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "只有文字") };
        ModelRecovery.StripImages(messages, out var n).Should().BeSameAs(messages);
        n.Should().Be(0);
    }

    [Fact]
    public void StripReasoning_KeepsTheRest()
    {
        var msg = new ChatMessage(ChatRole.Assistant, new AIContent[]
        {
            new TextReasoningContent("草稿"),
            new TextContent("结论"),
        });

        var result = ModelRecovery.StripReasoning([msg], out var n);

        n.Should().Be(1);
        result[0].Contents.OfType<TextContent>().Should().ContainSingle(t => t.Text == "结论");
        result[0].Contents.Any(c => c is TextReasoningContent).Should().BeFalse();
    }

    // ── 接线契约（防「测试用 Use 覆盖、生产却没注册」的假绿）──────────────────

    private static string CodeOnly(string relative)
    {
        var raw = File.ReadAllText(Path.Combine(TestRepo.Root(), relative), System.Text.Encoding.UTF8);
        return string.Join("\n", raw.Replace("\r\n", "\n").Split('\n')
            .Select(line =>
            {
                var idx = line.IndexOf("//", System.StringComparison.Ordinal);
                return idx < 0 ? line : line[..idx];
            }));
    }

    [Fact]
    public void Wiring_FactoryRegistersTheSameCompactionPipeline_AndBothMiddlewaresRecover()
    {
        var factory = CodeOnly("src/Agent/Services/AgentFactory.cs");
        factory.Should().Contain("OverflowCompaction.Register(historyCompactor)",
            "生产必须注册历史读取侧那条管线；否则溢出恢复在生产里恒不生效");
        factory.Should().Contain("CompactionProvider.CompactAsync(compactionPipeline",
            "注册的必须是同一条四策略管线，不能另装配一套");

        var retry = CodeOnly("src/Agent/Middlewares/ModelRetry.cs");
        retry.Should().Contain("IsImageRejection(error)");
        retry.Should().Contain("IsReasoningRejection(error)");
        retry.Should().Contain("OverflowCompaction.TryCompactAsync(request, cancellationToken)");

        // 流式与非流式两份实现都要有判据，漏一份的表现是 Web 端恢复、桌面端不恢复（或反过来）。
        Count(retry, "IsImageRejection(error)").Should().BeGreaterThanOrEqualTo(2);
        Count(retry, "IsReasoningRejection(error)").Should().BeGreaterThanOrEqualTo(2);
        Count(retry, "OverflowCompaction.TryCompactAsync(request, cancellationToken)").Should().BeGreaterThanOrEqualTo(2);
    }

    private static int Count(string text, string token)
    {
        var n = 0;
        for (var i = 0; (i = text.IndexOf(token, i, System.StringComparison.Ordinal)) >= 0; i += token.Length) n++;
        return n;
    }

    // ── 真跑中间件 ───────────────────────────────────────────────────────────

    private sealed class ScriptedClient : IChatClient
    {
        private readonly Func<int, IReadOnlyList<ChatMessage>, Exception?> _fail;
        public int Calls;
        public IReadOnlyList<ChatMessage>? LastRequest;

        public ScriptedClient(Func<int, IReadOnlyList<ChatMessage>, Exception?> fail) => _fail = fail;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastRequest = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
            var error = _fail(Calls, LastRequest);
            if (error is not null) throw error;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("流式测试单独构造");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static IChatClient Chain(IChatClient inner) => inner.AsBuilder()
        .Use(ModelRetry.Middleware, ModelRetry.StreamingMiddleware)
        .Build();

    private static ChatMessage WithImage() => new(ChatRole.User, new AIContent[]
    {
        new TextContent("看图"),
        new DataContent(new byte[] { 1, 2, 3 }, "image/png"),
    });

    [Fact]
    public async Task ImageRejection_StripsAndRetries_Once()
    {
        var inner = new ScriptedClient((call, _) => call == 1
            ? new Exception("HTTP 400 invalid_image: this model does not support images")
            : null);
        var client = Chain(inner);

        var response = await client.GetResponseAsync([WithImage()], cancellationToken: TestContext.Current.CancellationToken);

        inner.Calls.Should().Be(2, "剥图后必须重试一次，且只重试一次");
        response.Text.Should().Be("ok");
        inner.LastRequest!.SelectMany(m => m.Contents).Any(c => c is DataContent).Should().BeFalse();
        inner.LastRequest!.SelectMany(m => m.Contents).OfType<TextContent>()
            .Should().Contain(t => t.Text == ModelRecovery.ImageStrippedNote);
    }

    [Fact]
    public async Task ImageRejection_WithNoImageLeft_DoesNotLoop()
    {
        var inner = new ScriptedClient((_, _) => new Exception("HTTP 400 invalid_image: unsupported"));
        var client = Chain(inner);

        var act = async () => await client.GetResponseAsync([new ChatMessage(ChatRole.User, "无图")],
            cancellationToken: TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<Exception>();
        inner.Calls.Should().Be(1, "没有可剥的内容就不能重试——否则只是把同一条 400 再发一遍");
    }

    [Fact]
    public async Task SafetyRefusal_IsNeverRetriedOrRewritten()
    {
        var inner = new ScriptedClient((_, _) => new Exception("400 content filter: the image was rejected"));
        var client = Chain(inner);

        var act = async () => await client.GetResponseAsync([WithImage()],
            cancellationToken: TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<Exception>();
        inner.Calls.Should().Be(1, "安全拒绝整条丢弃，不剥内容、不换模型、不重试");
        inner.LastRequest!.SelectMany(m => m.Contents).Any(c => c is DataContent).Should().BeTrue();
    }

    [Fact]
    public async Task ReasoningRejection_StripsAndRetries()
    {
        var inner = new ScriptedClient((call, _) => call == 1
            ? new Exception("400 invalid reasoning signature after model switch")
            : null);
        var client = Chain(inner);
        var msg = new ChatMessage(ChatRole.Assistant, new AIContent[]
        {
            new TextReasoningContent("加密草稿"),
            new TextContent("结论"),
        });

        await client.GetResponseAsync([msg], cancellationToken: TestContext.Current.CancellationToken);

        inner.Calls.Should().Be(2);
        inner.LastRequest!.SelectMany(m => m.Contents).Any(c => c is TextReasoningContent).Should().BeFalse();
    }

    [Fact]
    public async Task ContextOverflow_CompactsOnceAndRetries()
    {
        var compactCalls = 0;
        using var scope = OverflowCompaction.Use((messages, _) =>
        {
            compactCalls++;
            return Task.FromResult<IReadOnlyList<ChatMessage>>(
                [new ChatMessage(ChatRole.User, "压缩后")]);
        });
        var inner = new ScriptedClient((call, _) => call == 1
            ? new Exception("400 prompt is too long: 200000 tokens > 128000 maximum")
            : null);
        var client = Chain(inner);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, new string('x', 500))],
            cancellationToken: TestContext.Current.CancellationToken);

        inner.Calls.Should().Be(2);
        compactCalls.Should().Be(1);
        inner.LastRequest![0].Text.Should().Be("压缩后");
    }

    [Fact]
    public async Task ContextOverflow_NoShrink_KeepsOriginalError()
    {
        var compactCalls = 0;
        using var scope = OverflowCompaction.Use((messages, _) =>
        {
            compactCalls++;
            return Task.FromResult(messages); // 换实例但没变小
        });
        var inner = new ScriptedClient((_, _) => new Exception("400 context length exceeded"));
        var client = Chain(inner);

        var act = async () => await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")],
            cancellationToken: TestContext.Current.CancellationToken);

        var ex = await act.Should().ThrowAsync<Exception>();
        ex.Which.Message.Should().Contain("context length");
        inner.Calls.Should().Be(1, "压不动就保持原错误，绝不循环");
        compactCalls.Should().Be(1);
    }

    [Fact]
    public async Task ContextOverflow_CompactorThrows_FallsBackToOriginalError()
    {
        using var scope = OverflowCompaction.Use((_, _) =>
            throw new InvalidOperationException("摘要服务挂了"));
        var inner = new ScriptedClient((_, _) => new Exception("400 context length exceeded"));
        var client = Chain(inner);

        var act = async () => await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")],
            cancellationToken: TestContext.Current.CancellationToken);

        var ex = await act.Should().ThrowAsync<Exception>();
        ex.Which.Message.Should().Contain("context length", "恢复失败必须让原始错误冒出去");
        inner.Calls.Should().Be(1);
    }

    [Fact]
    public async Task OverflowCompaction_NestedCall_IsBlockedByRecursionGate()
    {
        IReadOnlyList<ChatMessage>? nested = null;
        using var scope = OverflowCompaction.Use(async (messages, ct) =>
        {
            // 摘要用的 chatClient 自己也会撞溢出；内层必须被闸门挡住，否则无限递归。
            nested = await OverflowCompaction.TryCompactAsync(messages, ct);
            return [new ChatMessage(ChatRole.User, "更小")];
        });

        var result = await OverflowCompaction.TryCompactAsync(
            [new ChatMessage(ChatRole.User, new string('x', 100))], TestContext.Current.CancellationToken);

        result.Should().NotBeNull();
        nested.Should().BeNull();
    }

    // ── 流式 ─────────────────────────────────────────────────────────────────

    private sealed class StreamingClient : IChatClient
    {
        private readonly int _failOnCall;
        private readonly bool _yieldFirst;
        public int Calls;
        public IReadOnlyList<ChatMessage>? LastRequest;

        public StreamingClient(int failOnCall, bool yieldFirst)
        {
            _failOnCall = failOnCall;
            _yieldFirst = yieldFirst;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("本测试只走流式");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            LastRequest = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
            if (_yieldFirst) yield return new ChatResponseUpdate(ChatRole.Assistant, "半个字");
            if (Calls == _failOnCall)
                throw new Exception("HTTP 400 invalid_image: not supported");
            yield return new ChatResponseUpdate(ChatRole.Assistant, "完成");
            await Task.Yield();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Streaming_ImageRejection_BeforeAnyChunk_Recovers()
    {
        var inner = new StreamingClient(failOnCall: 1, yieldFirst: false);
        var client = Chain(inner);

        var chunks = new List<string>();
        await foreach (var c in client.GetStreamingResponseAsync([WithImage()],
            cancellationToken: TestContext.Current.CancellationToken))
            chunks.Add(c.Text ?? "");

        inner.Calls.Should().Be(2);
        chunks.Should().Contain("完成");
        inner.LastRequest!.SelectMany(m => m.Contents).Any(c => c is DataContent).Should().BeFalse();
    }

    [Fact]
    public async Task Streaming_AfterChunk_NoRecovery()
    {
        var inner = new StreamingClient(failOnCall: 1, yieldFirst: true);
        var client = Chain(inner);

        var act = async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([WithImage()],
                cancellationToken: TestContext.Current.CancellationToken)) { }
        };

        await act.Should().ThrowAsync<Exception>();
        inner.Calls.Should().Be(1, "吐过字之后剥图重试会让用户看到重复的半句话");
    }
}
