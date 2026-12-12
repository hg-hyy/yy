using Agent.Middlewares;
using Agent.Providers;
using FluentAssertions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// system 前缀计量器的**端到端**契约（2026-12-04，P2-15）。
///
/// <para><b>为什么单测不够</b>：<see cref="PromptCacheMeter"/> 是纯函数加进程内状态，
/// 单测能证明算得对，证明不了<b>它到底有没有被调用</b>。这类"注册了但从不执行"的失效
/// 在 <c>AIContextProvider</c> 上特别常见（<c>AlwaysInject</c> 写错、链尾注册被条件包住、
/// 框架跳过了 provider 链），而且**完全静默** —— 日志里什么都没有，看起来跟"前缀一直很稳"一样。</para>
///
/// <para><b>断言的是"有值"而不是"值是多少"</b>：具体的字符数取决于框架怎么拼
/// <c>ChatOptions.Instructions</c> 与 <c>AIContext.Instructions</c>，那是框架实现细节。
/// 真正要钉住的是：identity 进了计量、Provider 贡献也进了计量、两轮之间前缀稳定。</para>
/// </summary>
public class PromptStabilityIntegrationTests
{
    /// <summary>只回一句话的桩客户端：本测试关心的是"发出去之前的 system 前缀"，不是模型回答。</summary>
    private sealed class EchoChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("本测试只走非流式");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    /// <summary>固定注入一段 Instructions 的 Provider，用来验证"链上合并结果"确实被看到。</summary>
    private sealed class FixedTextProvider : AIContextProvider
    {
        private readonly string _text;
        public FixedTextProvider(string text) => _text = text;

        protected override ValueTask<AIContext> ProvideAIContextAsync(
            InvokingContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AIContext { Instructions = _text });
    }

    static PromptStabilityIntegrationTests() => PromptCacheMeter.Persist = false;

    private static string NewKey() => "ut_psi_" + Guid.NewGuid().ToString("N")[..10];

    [Fact]
    public async Task Provider_IsActuallyInvoked_AndPrefixIsStableAcrossRuns()
    {
        var key = NewKey();
        const string identity = "你是 TestStudio 的助手。";

        var agent = new EchoChatClient().AsAIAgent(new ChatClientAgentOptions
        {
            Name = "prompt-stability",
            ChatOptions = new ChatOptions { Instructions = identity },
            AIContextProviders =
            [
                new PromptStabilityProvider(identity, ["read_file", "list_directory"], "test-model", () => key),
            ],
        });

        await agent.RunAsync("第一句");
        var first = PromptCacheMeter.Last(key);

        first.Should().NotBeNull("Provider 必须真的被调用 —— 否则计量器等于不存在，而日志里毫无迹象");

        await agent.RunAsync("第二句");
        var second = PromptCacheMeter.Last(key);

        second!.Hash.Should().Be(first!.Hash, "system 前缀没变，缓存应当整段命中");
        second.ToolsHash.Should().Be(first.ToolsHash);
        second.ToolsCount.Should().Be(2);
        second.Model.Should().Be("test-model");
    }

    [Fact]
    public async Task IdentityAndProviderContributions_AreBothCounted()
    {
        var key = NewKey();
        const string identity = "IDENTITY-固定身份段";
        const string extra = "PROVIDER-每问注入段";

        var agent = new EchoChatClient().AsAIAgent(new ChatClientAgentOptions
        {
            Name = "prompt-stability-2",
            ChatOptions = new ChatOptions { Instructions = identity },
            AIContextProviders =
            [
                // 顺序有意义：先注入，后观察 —— 观察者必须在链尾才看得到合并结果
                new FixedTextProvider(extra),
                new PromptStabilityProvider(identity, ["a"], "m", () => key),
            ],
        });

        await agent.RunAsync("随便问一句");

        var snap = PromptCacheMeter.Last(key);
        snap.Should().NotBeNull();

        // 只算 identity 的话长度就是 identity.Length；加上 Provider 段必然更长。
        // 这条断言直接钉住"ChatOptions.Instructions 与 AIContext.Instructions 两条路径都被算进来"，
        // 也就是 PromptDumpProvider 曾经踩过的那个坑（只看 AIContext 会漏掉最大的一段）。
        snap!.Chars.Should().BeGreaterThan(identity.Length,
            "Provider 贡献的 Instructions 必须进计量，否则预算/缓存诊断全部低估");
    }

    [Fact]
    public async Task ChangingProviderText_IsDetectedAsChange()
    {
        var key = NewKey();
        const string identity = "IDENTITY";

        var mutable = new FixedTextProvider("第一版");
        var agent = new EchoChatClient().AsAIAgent(new ChatClientAgentOptions
        {
            Name = "prompt-stability-3",
            ChatOptions = new ChatOptions { Instructions = identity },
            AIContextProviders =
            [
                mutable,
                new PromptStabilityProvider(identity, ["a"], "m", () => key),
            ],
        });

        await agent.RunAsync("一");
        var before = PromptCacheMeter.Last(key)!;

        // 换一个注入内容不同的 provider（模拟"用户改了 AGENTS.md"）
        var agent2 = new EchoChatClient().AsAIAgent(new ChatClientAgentOptions
        {
            Name = "prompt-stability-3b",
            ChatOptions = new ChatOptions { Instructions = identity },
            AIContextProviders =
            [
                new FixedTextProvider("第二版-内容更长一些"),
                new PromptStabilityProvider(identity, ["a"], "m", () => key),
            ],
        });

        await agent2.RunAsync("二");
        var after = PromptCacheMeter.Last(key)!;

        after.Hash.Should().NotBe(before.Hash, "提示词变了，指纹必须变 —— 否则'改了却没生效'查不出来");
        after.Chars.Should().NotBe(before.Chars);
    }
}
