using Microsoft.Extensions.AI;
using System.Text.RegularExpressions;

namespace Agent.Middlewares;

/// <summary>
/// 模型请求被端点结构性拒绝时的**自愈**（2026-12-08，FreeHand §4.4 借鉴）。
///
/// <para><b>解决什么</b>：<c>ModelRetry</c> 把 400/422 一律判成终态快速失败，这对
/// 「参数写错了」是对的，但对两类**请求形态**错误是错的：</para>
/// <list type="number">
/// <item>端点不支持图片（vision 未开 / 格式或大小被拒）⇒ 剥掉图片、留一条模型可见的说明，用文字部分重试；</item>
/// <item>换模型后加密 reasoning 签名失效 ⇒ 剥掉推理块重试（本仓出端点已无条件摘 TextReasoningContent，
/// 这里是纵深防御，防止新协议带回其它形态）。</item>
/// </list>
///
/// <para>★★★ 三条不能破：① <b>安全拒绝绝不重试</b>（整条响应丢弃，不换模型、不改上下文）；
/// ② 只在错误体命中对应关键词时才剥，绝不无条件删内容；③ 剥完必须留一条 note，
/// 不能让模型以为图片「本来就没发」——那是比报错更难查的静默丢失。</para>
///
/// <para>所有方法都是纯函数，便于单测钉住判据；不读文件、不写日志、不碰会话状态。</para>
/// </summary>
public static class ModelRecovery
{
    /// <summary>图片被端点拒绝时的模型可见说明。</summary>
    public const string ImageStrippedNote =
        "[端点已拒绝图片] 本次请求中的图片内容已移除后重试。请改用文字描述需要查看的内容。";

    /// <summary>推理块被端点拒绝时的模型可见说明。</summary>
    public const string ReasoningStrippedNote =
        "[端点已拒绝推理块] 历史推理内容已移除后重试；本轮结论不受影响。";

    // ★ 顺序：安全拒绝先判。像 "content filter rejected the image" 这种既含安全词又含图片词的，
    //   必须走拒绝分支（零重试），不能被当成「图片格式问题」剥掉再发一遍。
    private static readonly Regex SafetyRefusal = new(
        @"content[\s_-]*filter|safety|refus\w*|policy\s*violation|blocked\s+by\s+(?:policy|safety)"
        + @"|敏感内容|安全策略|违规内容|内容审核",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ImageRejection = new(
        @"invalid[_-]?image|image[^\n]{0,80}(?:unsupported|not\s+supported|rejected|invalid|too\s+large|bad\s+format|decode)"
        + @"|unsupported[^\n]{0,40}image|image_url|vision[^\n]{0,60}(?:not\s+supported|disabled|unavailable)"
        + @"|multimodal[^\n]{0,60}(?:not\s+supported|disabled)"
        + @"|图片[^\n]{0,40}(?:不支持|无法处理|被拒|格式错误|过大)|图像[^\n]{0,40}(?:不支持|无法处理|被拒)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ReasoningRejection = new(
        @"signature[^\n]{0,40}(?:invalid|expired|mismatch)|invalid[^\n]{0,40}signature"
        + @"|reasoning[^\n]{0,60}(?:signature|encrypted)|encrypted[^\n]{0,40}reasoning"
        + @"|thinking[^\n]{0,40}signature|thought_signature|推理[^\n]{0,30}(?:签名|失效)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>是否属于安全拒绝。命中即**不重试、不剥离、不换模型**。</summary>
    public static bool IsSafetyRefusal(string? error) =>
        !string.IsNullOrWhiteSpace(error) && SafetyRefusal.IsMatch(error);

    /// <summary>错误体是否表明「端点不接受图片」。</summary>
    public static bool IsImageRejection(string? error)
    {
        if (string.IsNullOrWhiteSpace(error) || IsSafetyRefusal(error)) return false;
        return ImageRejection.IsMatch(error);
    }

    /// <summary>错误体是否表明「推理块签名失效 / 端点不接受推理」。</summary>
    public static bool IsReasoningRejection(string? error)
    {
        if (string.IsNullOrWhiteSpace(error) || IsSafetyRefusal(error)) return false;
        return ReasoningRejection.IsMatch(error);
    }

    /// <summary>
    /// 复制一份请求，剥掉全部图片内容；每个被剥的消息追加一条 note（模型可见）。
    /// <para>没剥到任何图片时**原样返回同一个实例**——调用方据此判断「没有可重试的改动」。</para>
    /// </summary>
    public static IReadOnlyList<ChatMessage> StripImages(
        IReadOnlyList<ChatMessage> messages, out int stripped, string note = ImageStrippedNote)
    {
        ArgumentNullException.ThrowIfNull(messages);
        stripped = 0;

        var result = new List<ChatMessage>(messages.Count);
        foreach (var m in messages)
        {
            if (!m.Contents.Any(IsImageContent))
            {
                result.Add(m);
                continue;
            }

            var kept = new List<AIContent>(m.Contents.Count + 1);
            foreach (var c in m.Contents)
            {
                if (IsImageContent(c)) { stripped++; continue; }
                kept.Add(c);
            }
            kept.Add(new TextContent(note));

            // ★ 保留 MessageId / AuthorName：工具结果配对与审计按它关联，换实例不能丢身份。
            result.Add(new ChatMessage(m.Role, kept)
            {
                AuthorName = m.AuthorName,
                MessageId = m.MessageId,
            });
        }

        return stripped > 0 ? result : messages;
    }

    /// <summary>复制一份请求，剥掉全部推理内容。无改动时原样返回。</summary>
    public static IReadOnlyList<ChatMessage> StripReasoning(
        IReadOnlyList<ChatMessage> messages, out int stripped, string note = ReasoningStrippedNote)
    {
        ArgumentNullException.ThrowIfNull(messages);
        stripped = 0;

        var result = new List<ChatMessage>(messages.Count);
        foreach (var m in messages)
        {
            if (!m.Contents.Any(c => c is TextReasoningContent))
            {
                result.Add(m);
                continue;
            }

            var kept = m.Contents.Where(c => c is not TextReasoningContent).ToList();
            stripped++;
            if (kept.Count == 0) kept.Add(new TextContent(""));
            else kept.Add(new TextContent(note));

            result.Add(new ChatMessage(m.Role, kept)
            {
                AuthorName = m.AuthorName,
                MessageId = m.MessageId,
            });
        }

        return stripped > 0 ? result : messages;
    }

    private static bool IsImageContent(AIContent content) => content switch
    {
        DataContent d => d.HasTopLevelMediaType("image"),
        UriContent u => u.HasTopLevelMediaType("image"),
        _ => false,
    };

    /// <summary>
    /// 判定一次**成功返回**但内容为空的回复（2026-12-09，P2 空回复重试）。
    ///
    /// <para><b>为什么需要</b>：国内端点偶发返回 200 + 空文本（之前 `yzs` 推理模型踩过：
    /// `max_tokens` 太小导致 content 是空串）。`ModelRetry` 只在**异常**时重试，
    /// 空回复是成功返回 ⇒ 直接被当成一轮正常回答，用户看到"模型没说话"。</para>
    ///
    /// <para><b>三条不能破</b>：
    /// ① <b>只认"什么都没有"</b> —— 有工具调用/图片/任意 content 都不算空，
    ///    否则会把合法的"只调工具不说话"轮次反复重试，烧钱且破坏工具链；
    /// ② <b>空白字符也算空</b> —— 端点有时回一个空格或换行；
    /// ③ <b>null 消息也算空</b> —— 别让畸形响应绕过判据。</para>
    /// </summary>
    public static bool IsEmptyResponse(ChatResponse? response)
    {
        var message = response?.Messages.Count > 0 ? response.Messages[^1] : null;
        if (message is null) return true;

        foreach (var content in message.Contents)
        {
            // 工具调用、图片、推理块…只要有任何非文本内容都算"有内容"
            if (content is not TextContent text) return false;
            if (!string.IsNullOrWhiteSpace(text.Text)) return false;
        }

        return true;
    }

}

/// <summary>
/// 上下文溢出时的**强制压缩一次再重试**（2026-12-08，FreeHand §4.4 借鉴）。
///
/// <para><b>为什么要单独放一个委托</b>：<c>ModelRetry</c> 是最内层客户端中间件，只看见请求；
/// 而压缩住在历史读取侧（<c>AgentFactory</c> 里的 <c>historyCompactor</c>）。这里用
/// <c>Register</c> 把那条纯函数接进来，避免把四道压缩策略重新装配一遍，
/// 也不改 <c>ModelFailureClassifier</c> 的 <c>Retryable=false</c> 语义。</para>
///
/// <para>★★★ 三条硬约束：① <b>递归闸门</b>——摘要用的 chatClient 自己也挂了本中间件，
/// 没有 <see cref="_inProgress"/> 就会在摘要再次溢出时无限递归；② <b>不缩小就不重试</b>——
/// 比较消息数与文本字符数，压缩没产生收益时保持原错误，绝不循环；③ <b>旁路失败吞掉</b>——
/// 压缩抛错/取消/没注册，一律返回 null，退化为今天的行为。</para>
/// </summary>
public static class OverflowCompaction
{
    private static Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<IReadOnlyList<ChatMessage>>>? _compactor;
    private static readonly AsyncLocal<Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<IReadOnlyList<ChatMessage>>>?> Local = new();
    private static readonly AsyncLocal<bool> InProgress = new();

    /// <summary>由 <c>AgentFactory.InitializeAsync</c> 注册历史读取侧的同一条压缩管线。</summary>
    public static void Register(
        Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<IReadOnlyList<ChatMessage>>> compactor)
        => Volatile.Write(ref _compactor, compactor);

    /// <summary>测试用作用域覆盖；退出时恢复上一个值（不恢复全局注册）。</summary>
    public static IDisposable Use(
        Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<IReadOnlyList<ChatMessage>>> compactor)
    {
        var previous = Local.Value;
        Local.Value = compactor;
        return new Scope(previous);
    }

    /// <summary>是否已注册（供测试与诊断断言，不参与主链）。</summary>
    public static bool IsRegistered => Local.Value is not null || Volatile.Read(ref _compactor) is not null;

    /// <summary>
    /// 尝试压缩请求。返回 null = 不该重试（未注册 / 递归 / 取消 / 失败 / 没缩小）。
    /// </summary>
    public static async Task<IReadOnlyList<ChatMessage>?> TryCompactAsync(
        IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        var compactor = Local.Value ?? Volatile.Read(ref _compactor);
        if (compactor is null || InProgress.Value || cancellationToken.IsCancellationRequested) return null;

        var before = Measure(messages);
        InProgress.Value = true;
        try
        {
            var compacted = await compactor(messages, cancellationToken).ConfigureAwait(false);
            if (compacted is null || compacted.Count == 0 || cancellationToken.IsCancellationRequested) return null;

            var after = Measure(compacted);
            // ★ 只认真正变小：条数少了，或文本字符数少了。只换实例不算压缩。
            if (after.Count >= before.Count && after.Chars >= before.Chars) return null;
            return compacted;
        }
        catch
        {
            // 压缩是恢复手段，失败时必须让原始溢出错误原样冒出去。
            return null;
        }
        finally
        {
            InProgress.Value = false;
        }
    }

    private static (int Count, long Chars) Measure(IReadOnlyList<ChatMessage> messages)
    {
        long chars = 0;
        foreach (var m in messages)
            foreach (var c in m.Contents)
                if (c is TextContent t) chars += t.Text?.Length ?? 0;
        return (messages.Count, chars);
    }

    private sealed class Scope : IDisposable
    {
        private readonly Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<IReadOnlyList<ChatMessage>>>? _previous;
        public Scope(Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<IReadOnlyList<ChatMessage>>>? previous)
            => _previous = previous;
        public void Dispose() => Local.Value = _previous;
    }
}
