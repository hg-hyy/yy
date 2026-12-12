using Microsoft.Extensions.AI;

namespace Agent.Providers;

/// <summary>
/// 摘要结构校验重试装饰器（2026-12-09）。
///
/// <para><b>接在哪</b>：包在 <c>summarizerChatClient</c> 外层（Usage/ModelRetry 之后、交给
/// <c>SummarizationCompactionStrategy</c> 之前）。MAF 摘要调用走非流式 <c>GetResponseAsync</c>，
/// 所以只 override 这一条；流式原样透传。</para>
///
/// <para><b>三条不能破</b>：
/// ① <b>只重试一次</b> —— 摘要调用很贵，无限重试会把"压缩"变成"烧钱";
/// ② <b>重试失败用第一次结果</b> —— 校验不通过也比"没有摘要、爆窗口"好；
/// ③ <b>不吞异常</b> —— 网络/取消错误继续由外层 ModelRetry 处理，这里不伪装成功。</para>
///
/// <para><b>为什么不在校验失败时抛错</b>：摘要只是压缩管线的一环，MAF 已有
/// "摘要失败就跳过压缩、继续原历史"的兜底。我们加这一层是**增强**，不能把
/// 原本"能用但不完美"变成"完全不能用"。</para>
/// </summary>
internal sealed class StructurallyValidatedSummarizerClient : IChatClient
{
    private readonly IChatClient _inner;
    private readonly Action<string>? _log;

    public StructurallyValidatedSummarizerClient(IChatClient inner, Action<string>? log = null)
    {
        _inner = inner;
        _log = log;
    }

    public void Dispose() => _inner.Dispose();

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        var first = await _inner.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);
        var firstText = first.Text ?? "";

        var validation = SummaryStructureValidator.Validate(firstText);
        if (validation.Valid || cancellationToken.IsCancellationRequested)
            return first;

        _log?.Invoke($"[Compaction] 摘要缺段：{string.Join("、", validation.Missing)}，重试一次");

        // ★ 重试消息：保留原 messages，只在末尾追加一条 user 补强指令。
        //   不改原 system prompt —— MAF 传入的提示词由策略控制，我们只补一句。
        var retryMessages = new List<ChatMessage>(list)
        {
            new(ChatRole.User, SummaryStructureValidator.BuildRetryInstruction(validation.Missing)),
        };

        ChatResponse second;
        try
        {
            second = await _inner.GetResponseAsync(retryMessages, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 重试失败不吞第一次结果：宁可用不合格摘要，也不要没有摘要
            _log?.Invoke($"[Compaction] 摘要重试失败（{ex.GetType().Name}），保留第一次结果");
            return first;
        }

        var secondValidation = SummaryStructureValidator.Validate(second.Text ?? "");
        if (secondValidation.Valid)
        {
            _log?.Invoke("[Compaction] 摘要重试后结构完整");
            return second;
        }

        // 第二次仍不合格：选内容更长的那个（信息保留更多），而不是盲目用第二次
        _log?.Invoke($"[Compaction] 摘要重试后仍缺段：{string.Join("、", secondValidation.Missing)}，采用较长的一版");
        return (second.Text?.Length ?? 0) > firstText.Length ? second : first;
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => _inner.GetStreamingResponseAsync(messages, options, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(StructurallyValidatedSummarizerClient)
            ? this
            : _inner.GetService(serviceType, serviceKey);
}
