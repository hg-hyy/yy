using Agent.Providers;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 摘要结构校验重试（2026-12-09，真跑验证后的补丁）。
///
/// <para><b>为什么需要</b>：真跑发现摘要模型（u2-flash）输出波动大，
/// 有时完整六段，有时只写"添加到历史"。提示词堆字数压不住模型波动，
/// 所以在调用外层做一次可证伪校验：缺段重试一次，仍不合格退回较长版本。</para>
///
/// <para><b>三条硬约束</b>：只重试一次（摘要很贵）；重试失败用第一次结果（不能没有摘要）；
/// 不吞异常（网络错误交给外层 ModelRetry）。</para>
/// </summary>
public class SummaryStructureValidationTests
{
    private const string FullSummary = """
        **①目标与用户原话**
        - 不要写 QaWorkspace 以外的路径。
        **②技术判断与已定决策**
        - 容量存 config.json。
        **③文件与代码**
        - src/Agent/Providers/CompactionPrompts.cs
        **④错误与修复**
        - 错误：ReadCheckStatus 整行比较；修法：取首词。
        **⑤当前状态与待办**
        - 已完成压缩增强。
        **⑥下一步**
        - 跑真实验证。
        """;

    // ── 校验器 ────────────────────────────────────────────────────────────

    [Fact]
    public void Full_six_section_summary_is_valid()
    {
        var result = SummaryStructureValidator.Validate(FullSummary);

        result.Valid.Should().BeTrue(string.Join("、", result.Missing));
        result.Missing.Should().BeEmpty();
    }

    [Fact]
    public void Empty_summary_is_invalid_and_lists_all_sections()
    {
        var result = SummaryStructureValidator.Validate("");

        result.Valid.Should().BeFalse();
        result.Missing.Should().HaveCount(6);
    }

    [Fact]
    public void Flaky_model_output_is_invalid()
    {
        // ★ 真跑实录：u2-flash 有时只输出这些
        SummaryStructureValidator.Validate("添加到历史").Valid.Should().BeFalse();
        SummaryStructureValidator.Validate("?").Valid.Should().BeFalse();
        SummaryStructureValidator.Validate("我先把这个修复落实").Valid.Should().BeFalse();
    }

    [Fact]
    public void Strips_markdown_before_matching()
    {
        // ★ 真跑里模型把 "QaWorkspace 以外" 写成反引号包裹，字面 Contains 会假阴性
        const string withMarkdown = "**①用户原话**：不要写 `QaWorkspace` 以外的路径";
        var result = SummaryStructureValidator.Validate(withMarkdown + FullSummary);

        result.Missing.Should().NotContain("目标/用户原话");
    }

    [Fact]
    public void Retry_instruction_lists_only_missing_sections()
    {
        var instruction = SummaryStructureValidator.BuildRetryInstruction(["错误与修复", "下一步"]);

        instruction.Should().Contain("错误与修复");
        instruction.Should().Contain("下一步");
        instruction.Should().NotContain("文件与代码", "没缺的段不该出现在重试指令里");
    }

    // ── 装饰器 ────────────────────────────────────────────────────────────

    private sealed class ScriptedClient(params string[] responses) : IChatClient
    {
        public int Calls { get; private set; }
        public List<ChatMessage>? LastMessages { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastMessages = messages.ToList();
            var index = Math.Min(Calls, responses.Length - 1);
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responses[index])));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("摘要只走非流式");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Good_summary_does_not_retry()
    {
        var inner = new ScriptedClient(FullSummary);
        var client = new StructurallyValidatedSummarizerClient(inner);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "压缩这段")]);

        response.Text.Should().Contain("①目标与用户原话");
        inner.Calls.Should().Be(1, "结构合格就不该再烧一次模型调用");
    }

    [Fact]
    public async Task Bad_summary_retries_once_with_missing_sections()
    {
        var inner = new ScriptedClient("添加到历史", FullSummary);
        var client = new StructurallyValidatedSummarizerClient(inner);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "压缩这段")]);

        inner.Calls.Should().Be(2);
        response.Text.Should().Contain("①目标与用户原话");
        inner.LastMessages!.Last().Text.Should().Contain("RETRY", "重试要告诉模型缺什么");
    }

    [Fact]
    public async Task Both_bad_returns_the_longer_version()
    {
        // 第一次有部分内容，第二次更短 ⇒ 应该保留第一次（信息更多）
        var partial = "技术决策判据：容量存 config.json。错误与修复：ReadCheckStatus 取首词。下一步：跑验证。";
        var inner = new ScriptedClient(partial, "?");
        var client = new StructurallyValidatedSummarizerClient(inner);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "压缩这段")]);

        inner.Calls.Should().Be(2);
        response.Text.Should().Be(partial, "两次都不合格时宁可留信息多的那版");
    }

    [Fact]
    public async Task Only_retries_once_even_if_second_still_bad()
    {
        var inner = new ScriptedClient("?", "?");
        var client = new StructurallyValidatedSummarizerClient(inner);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "压缩这段")]);

        inner.Calls.Should().Be(2, "摘要很贵，绝不能无限重试");
    }

    // ── 接线 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Factory_wraps_the_summarizer()
    {
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"));

        src.Should().Contain("new Providers.StructurallyValidatedSummarizerClient(summarizerChatClient)");
        var factory = src.IndexOf("new Providers.StructurallyValidatedSummarizerClient", StringComparison.Ordinal);
        var pipeline = src.IndexOf("new SummarizationCompactionStrategy", StringComparison.Ordinal);
        factory.Should().BeLessThan(pipeline, "装饰器必须在交给策略之前包好");
    }
}
