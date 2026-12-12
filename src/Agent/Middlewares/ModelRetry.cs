using Core.Helpers;
using Microsoft.Extensions.AI;
using Core.Services;
using System.Text.RegularExpressions;

namespace Agent.Middlewares;

/// <summary>一次模型请求失败的归类结果。</summary>
public enum ModelFailureKind
{
    /// <summary>没有失败（占位，正常路径不会出现）。</summary>
    None,

    /// <summary>用户取消 / 会话切换。终态，绝不重试。</summary>
    Cancelled,

    /// <summary>配额、计费、订阅上限。终态：等几秒不会变好，重试只会把余额再烧一次。</summary>
    Quota,

    /// <summary>鉴权失败（401/403/key 无效）。终态：要人处理。</summary>
    Auth,

    /// <summary>请求本身非法（400/422、参数结构错）。终态：原样重发必然再失败。</summary>
    BadRequest,

    /// <summary>上下文超长。终态：应由压缩管线处理，不是重试。</summary>
    ContextOverflow,

    /// <summary>瞬时故障（网关 5xx、限流、连接重置、流中途断）。可重试。</summary>
    Transient,

    /// <summary>无法归类。按不可重试处理（宁可不重试，也不要盲目烧预算）。</summary>
    Unknown,
}

public sealed record ModelFailure(ModelFailureKind Kind, string Message, bool Retryable);

/// <summary>
/// ★★★ 2026-11-15（移植 pi 的 <c>utils/retry.ts</c> 分类器 + <c>utils/overflow.ts</c>）：
/// 把"这次失败该不该重试"从字符串直觉变成**有序判定**。
///
/// <para><b>为什么必须分类</b>：重试次数是有限资源。pi 的教训是
/// ① 配额/计费类错误重试毫无意义（等几秒不会充值），却最容易被当成"抖动"；
/// ② 400 类结构性错误原样重发 100% 再失败；
/// ③ 上下文超长属于压缩管线的活，重试只会把同样的超长请求再发一遍。
/// 三者都不该吃掉重试预算。</para>
///
/// <para><b>判定顺序有意义</b>：先认终态语义（取消 → 配额 → 鉴权 → 溢出 → 400），
/// 再认瞬时。反过来的话，一条 "HTTP 429: quota exceeded" 会被判成可重试。</para>
/// </summary>
public static class ModelFailureClassifier
{
    /// <summary>终态里最容易被误判成瞬时的：配额/计费/订阅上限（含中文措辞）。</summary>
    private static readonly Regex QuotaPattern = new(
        @"insufficient_quota|quota\s*exceeded|out\s+of\s+budget|billing|go\s*usage\s*limit|free\s*usage\s*limit"
        + @"|monthly\s+usage\s+limit|available\s+balance|subscription_sharing_usage"
        + @"|""code""\s*:\s*""?1308|余额不足|欠费|额度不足|配额",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex AuthPattern = new(
        @"\b401\b|\b403\b|unauthorized|forbidden|invalid\s*api[\s_-]*key|incorrect\s*api[\s_-]*key"
        + @"|authentication\s*(?:failed|error)|permission\s*denied|鉴权失败|密钥无效",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>上下文超长（pi 的 overflow.ts：两大厂商 + 常见代理网关的措辞都覆盖）。</summary>
    private static readonly Regex OverflowPattern = new(
        @"prompt\s+(?:is\s+)?too\s+long|request_too_large|input\s+is\s+too\s+long\s+for\s+requested\s+model"
        + @"|exceeds\s+the\s+context\s+window|exceeds\s+(?:the\s+)?(?:model'?s\s+)?maximum\s+context\s+length"
        + @"|context\s+window\s+exceeded|maximum\s+context\s+length\s+is\s+\d+|exceeds\s+the\s+available\s+context\s+size"
        + @"|context\s+length\s+(?:exceeded|too\s+long|exceeds)|context\s+length[^\n]{0,40}(?:exceed|too\s+long)"
        + @"|too\s+large\s+for\s+model\s+with\s+\d+|reducing\s+the\s+length|reduce\s+the\s+length\s+of\s+the\s+messages"
        + @"|上下文.*(?:超长|过长)|超出.*上下文",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BadRequestPattern = new(
        @"\b400\b|\b422\b|invalid_request|invalid\s+parameter|missing\s+required|failed\s+to\s+parse"
        + @"|unsupported\s+(?:parameter|value)|messages\s*参数非法|请求参数",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>瞬时故障：pi retry.ts 的可用部分，去掉各家特例后保留通用形态。</summary>
    private static readonly Regex TransientPattern = new(
        @"overloaded|server_busy|servers\s+are\s+currently\s+busy|high\s+demand|at\s+capacity"
        + @"|rate[\s_-]*limit|too\s+many\s+requests|\b429\b|\b50[0234]\b|\b52[04]\b"
        + @"|service\s*(?:is\s*)?(?:temporarily\s*)?unavailable|server\s*error|internal\s*error"
        + @"|provider\s*returned\s*(?:an\s*)?error|upstream\s*(?:request\s*failed|connect)"
        + @"|stream\s*(?:ended|was\s*interrupted|disconnected)|ended\s+without|http/?2\s+stream\s+failed"
        + @"|network\s*error|connection\s*(?:error|refused|lost|closed|reset)|other\s+side\s+closed"
        + @"|fetch\s+failed|socket\s+hang\s+up|reset\s+before\s+headers"
        + @"|ECONNRESET|ECONNABORTED|ECONNREFUSED|ETIMEDOUT|EPIPE|ENOTFOUND|EAI_AGAIN"
        + @"|timed?\s*out|timeout|terminated|资源耗尽|服务繁忙|连接(?:被)?重置|网络错误|请求超时",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 只有"超时语义"的证据。用于把 <see cref="OperationCanceledException"/> 拆成两类：
    /// 用户主动停止（终态）vs HttpClient 自己超时（瞬时，可重试）。
    /// </summary>
    private static readonly Regex TimeoutishPattern = new(
        @"\btimed?\s*out\b|timeout|超时", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static ModelFailure Classify(Exception? ex, bool userCancelled = false)
    {
        if (ex is null) return new ModelFailure(ModelFailureKind.None, "", false);

        if (userCancelled)
            return new ModelFailure(ModelFailureKind.Cancelled, ex.Message ?? "", false);

        if (ex is OperationCanceledException)
        {
            // ★ TaskCanceledException 也是 OperationCanceledException 的一种：HttpClient 超时
            //   与"用户点了停止"在类型上无法区分，只能看措辞与 ct 状态。判错方向的代价不对称：
            //   把网络超时误报成"用户取消"，用户会以为程序坏了且永不重试；
            //   把用户取消误当超时，最多多等一次退避（外层 ct 仍是取消态，会立刻收住）。
            var msg = ex.Message ?? "";
            if (ex is TimeoutException || TimeoutishPattern.IsMatch(msg))
                return new ModelFailure(ModelFailureKind.Transient, $"{ex.GetType().Name}: {msg}", true);

            return new ModelFailure(ModelFailureKind.Cancelled, msg, false);
        }

        var text = ex.Message ?? "";
        var detail = $"{ex.GetType().Name}: {text}";

        // 顺序即优先级：终态语义先判。
        if (QuotaPattern.IsMatch(text)) return new ModelFailure(ModelFailureKind.Quota, detail, false);
        if (AuthPattern.IsMatch(text)) return new ModelFailure(ModelFailureKind.Auth, detail, false);
        if (OverflowPattern.IsMatch(text)) return new ModelFailure(ModelFailureKind.ContextOverflow, detail, false);
        if (BadRequestPattern.IsMatch(text)) return new ModelFailure(ModelFailureKind.BadRequest, detail, false);
        if (TransientPattern.IsMatch(text)) return new ModelFailure(ModelFailureKind.Transient, detail, true);

        return new ModelFailure(ModelFailureKind.Unknown, detail, false);
    }
}

/// <summary>
/// 重试策略。默认值取 pi 的口径：最多 3 次、指数退避、单次等待封顶 60s。
/// <para>可用 <c>logs/model-retry.txt</c> 覆盖（键值对，缺省即用默认）：
/// <c>max=3</c> / <c>base=800</c> / <c>cap=60000</c> / <c>off</c>（关闭整套重试）。</para>
/// </summary>
public sealed record ModelRetryPolicy(bool Enabled, int MaxRetries, int BaseDelayMs, int MaxDelayMs)
{
    public static readonly ModelRetryPolicy Default = new(true, 3, 800, 60_000);

    private static ModelRetryPolicy? _current;
    private static readonly object Gate = new();

    /// <summary>当前生效策略（首次访问读文件，之后缓存；改文件需重启或调 <see cref="Reload"/>）。</summary>
    public static ModelRetryPolicy Current
    {
        get
        {
            lock (Gate) return _current ??= LoadFromFile() ?? Default;
        }
    }

    public static void Reload()
    {
        lock (Gate) _current = LoadFromFile() ?? Default;
    }

    /// <summary>
    /// 测试用作用域覆盖；退出时恢复上一个值（不写文件、不影响其它用例）。
    /// <para>空回复重试的验证必须把 BaseDelayMs 调到 0——默认 800ms 起步，
    /// 3 次重试会让单测白等 5.6 秒。</para>
    /// </summary>
    internal static IDisposable UseForTests(ModelRetryPolicy policy)
    {
        lock (Gate) _current = policy;
        return new Scope(policy);
    }

    private sealed class Scope(ModelRetryPolicy previous) : IDisposable
    {
        public void Dispose()
        {
            lock (Gate) _current = previous;
        }
    }

    /// <summary>第 <paramref name="attempt"/> 次重试前的等待（1 起算）：base * 2^(attempt-1)，封顶。</summary>
    public int DelayFor(int attempt)
    {
        var exp = Math.Max(0, attempt - 1);
        // 移位前先夹住指数，避免 base 很大时溢出成负数
        var raw = exp >= 31 ? int.MaxValue : (long)BaseDelayMs << exp;
        return (int)Math.Min(raw, MaxDelayMs);
    }

    private static ModelRetryPolicy? LoadFromFile()
    {
        try
        {
            var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "model-retry.txt");
            if (!File.Exists(path)) return null;

            var enabled = true;
            var max = Default.MaxRetries;
            var baseDelay = Default.BaseDelayMs;
            var cap = Default.MaxDelayMs;

            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                if (line.Equals("off", StringComparison.OrdinalIgnoreCase)) { enabled = false; continue; }

                var idx = line.IndexOf('=');
                if (idx <= 0) continue;
                var key = line[..idx].Trim().ToLowerInvariant();
                var value = line[(idx + 1)..].Trim();

                if (!int.TryParse(value, out var n)) continue;
                switch (key)
                {
                    case "max": max = Math.Clamp(n, 0, 10); break;
                    case "base": baseDelay = Math.Clamp(n, 100, 30_000); break;
                    case "cap": cap = Math.Clamp(n, 1_000, 300_000); break;
                }
            }

            return new ModelRetryPolicy(enabled, max, baseDelay, Math.Max(cap, baseDelay));
        }
        catch
        {
            // 配置读坏了不能挡住对话——退回默认值。
            return null;
        }
    }
}

/// <summary>
/// ★★★ 2026-11-15（移植 pi 的 <c>retryAssistantCall</c>）：模型请求层的重试。
///
/// <para><b>为什么需要</b>：OpenAI 兼容客户端自带的 2 次重试只覆盖"响应开始前"的
/// 408/429/5xx；<b>流已经开始、中途断开</b>的那类错误它一概不管——而这正是长回复
/// 最常遇到的形态（网关 60s 断流、HTTP/2 会话被杀）。用户看到的就是"聊到一半报错"。</para>
///
/// <para><b>与 pi 的差异（有意为之）</b>：pi 把失败那次当成一条 <c>stopReason:"error"</c>
/// 的 assistant 消息存进历史，所以它必须再做一步"把失败消息从模型上下文摘除"。
/// 我们这边失败是<b>异常</b>，没有任何消息落进历史，这个坑天然不存在——
/// 因此不搬 <c>_omitRecoveryAttempt</c>，只搬分类 + 退避 + 可取消。</para>
///
/// <para><b>流式的硬约束</b>：已经吐出过 chunk 就不许重试。重试会让用户看到
/// 重复的半句话（pi 靠"替换整条 assistant 消息"解决，流式 UI 做不到）。
/// 所以流式只在"一个字都没出"时重试——这一条不可放宽。</para>
/// </summary>
public static class ModelRetry
{
    public static async Task<ChatResponse> Middleware(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options,
        IChatClient innerChatClient,
        CancellationToken cancellationToken)
    {
        // 重试要重发同一个请求 ⇒ 必须固化一次，避免上游把一次性序列耗尽。
        IReadOnlyList<ChatMessage> request = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var policy = ModelRetryPolicy.Current;
        if (!policy.Enabled) return await innerChatClient.GetResponseAsync(request, options, cancellationToken);

        // ★ 2026-12-08：三种恢复各最多一次，且共用「不重试」的最终出口。
        var imageRecovered = false;
        var reasoningRecovered = false;
        var overflowRecovered = false;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var response = await innerChatClient.GetResponseAsync(request, options, cancellationToken);

                // ★ 2026-12-09(P2)：空回复重试。成功返回 ≠ 有用回答 ——
                //   国内端点偶发 200 + 空文本，旧实现直接当一轮正常回答。
                //   最多重试 MaxRetries 次（默认 3，与 FreeHand 同档），用简单退避；
                //   到顶仍空就原样返回，不能无限循环。
                if (ModelRecovery.IsEmptyResponse(response)
                    && attempt < policy.MaxRetries
                    && !cancellationToken.IsCancellationRequested)
                {
                    var delay = policy.DelayFor(attempt + 1);
                    LogEmpty(attempt + 1, delay);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                return response;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var failure = ModelFailureClassifier.Classify(ex);
                var error = ex.Message ?? "";

                // ★ 安全拒绝先判：整条丢弃，不剥内容、不换模型、不重试（FreeHand handle_refusal 同口径）。
                if (!ModelRecovery.IsSafetyRefusal(error))
                {
                    if (failure.Kind is ModelFailureKind.BadRequest or ModelFailureKind.Unknown)
                    {
                        if (!imageRecovered && ModelRecovery.IsImageRejection(error))
                        {
                            var stripped = ModelRecovery.StripImages(request, out var n);
                            if (n > 0)
                            {
                                imageRecovered = true;
                                request = stripped;
                                LogRecovery("image-strip", n);
                                continue;
                            }
                        }

                        if (!reasoningRecovered && ModelRecovery.IsReasoningRejection(error))
                        {
                            var stripped = ModelRecovery.StripReasoning(request, out var n);
                            if (n > 0)
                            {
                                reasoningRecovered = true;
                                request = stripped;
                                LogRecovery("reasoning-strip", n);
                                continue;
                            }
                        }
                    }

                    // 溢出不属于「可重试瞬时错误」：先强制压一次再重试，保持分类器的 Retryable=false 语义。
                    if (failure.Kind == ModelFailureKind.ContextOverflow && !overflowRecovered)
                    {
                        var compacted = await OverflowCompaction.TryCompactAsync(request, cancellationToken);
                        if (compacted is not null)
                        {
                            overflowRecovered = true;
                            request = compacted;
                            LogRecovery("overflow-compact", request.Count);
                            continue;
                        }
                    }
                }

                if (!failure.Retryable || attempt >= policy.MaxRetries)
                {
                    Log(failure, attempt, willRetry: false);
                    throw;
                }

                var delay = policy.DelayFor(attempt + 1);
                Log(failure, attempt + 1, willRetry: true, delay);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    public static async IAsyncEnumerable<ChatResponseUpdate> StreamingMiddleware(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options,
        IChatClient innerChatClient,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IReadOnlyList<ChatMessage> request = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var policy = ModelRetryPolicy.Current;
        var yielded = 0;
        var imageRecovered = false;
        var reasoningRecovered = false;
        var overflowRecovered = false;

        for (var attempt = 0; ; attempt++)
        {
            // ★ P2：每轮重试都要重新探测 —— 放在循环外会让第二次重试直接跳过空回复判据
            var probing = true;
            var probe = new List<ChatResponseUpdate>();
            var probeChars = 0;

            var enumerator = innerChatClient
                .GetStreamingResponseAsync(request, options, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);

            var completed = false;
            var failure = default(ModelFailure);
            Exception? lastError = null;
            try
            {
                while (true)
                {
                    ChatResponseUpdate current;
                    try
                    {
                        if (!await enumerator.MoveNextAsync()) { completed = true; break; }
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        failure = ModelFailureClassifier.Classify(ex);
                        lastError = ex;
                        break;
                    }

                    current = enumerator.Current;

                    // ★ 2026-12-09(P2)：空回复重试（流式）。端点偶发只吐空白 update。
                    //   做法：**有界缓冲** —— 在拿到第一个非空白字符之前先不 yield，
                    //   流结束仍全空白就重试（这些 update 本来也不该给用户看）；
                    //   一旦有实质内容立即 flush 缓冲并进入正常逐字模式（首字延迟 ≤ 缓冲窗口）。
                    if (probing)
                    {
                        probe.Add(current);
                        probeChars += VisibleChars(current);
                        if (probeChars > 0 || probe.Count >= EmptyReplyProbeUpdates)
                        {
                            probing = false;
                            foreach (var buffered in probe) { yielded++; yield return buffered; }
                            probe.Clear();
                        }
                        continue;
                    }

                    yielded++;
                    yield return current;
                }
            }
            finally
            {
                await enumerator.DisposeAsync();
            }

            if (completed)
            {
                // 全空白 update 且没有实质内容 ⇒ 当空回复处理（不把空白吐给用户）
                if (probing && probe.Count > 0 && attempt < policy.MaxRetries
                    && !cancellationToken.IsCancellationRequested)
                {
                    probe.Clear();
                    probing = true;
                    var d = policy.DelayFor(attempt + 1);
                    LogEmpty(attempt + 1, d);
                    await Task.Delay(d, cancellationToken);
                    continue;
                }
                // 有缓冲但 probing 已关说明上面已 flush；其余正常结束
                yield break;
            }

            // ★ 一个字都没吐出去才允许重试（见类注释）。已经吐过就如实报错——
            //   恢复也一样：吐了一半再剥图片/压上下文，用户会看到重复内容。
            if (yielded == 0 && !cancellationToken.IsCancellationRequested
                && !ModelRecovery.IsSafetyRefusal(lastError?.Message))
            {
                var error = lastError?.Message ?? "";
                if (failure.Kind is ModelFailureKind.BadRequest or ModelFailureKind.Unknown)
                {
                    if (!imageRecovered && ModelRecovery.IsImageRejection(error))
                    {
                        var stripped = ModelRecovery.StripImages(request, out var n);
                        if (n > 0)
                        {
                            imageRecovered = true;
                            request = stripped;
                            LogRecovery("image-strip", n);
                            continue;
                        }
                    }

                    if (!reasoningRecovered && ModelRecovery.IsReasoningRejection(error))
                    {
                        var stripped = ModelRecovery.StripReasoning(request, out var n);
                        if (n > 0)
                        {
                            reasoningRecovered = true;
                            request = stripped;
                            LogRecovery("reasoning-strip", n);
                            continue;
                        }
                    }
                }

                if (failure.Kind == ModelFailureKind.ContextOverflow && !overflowRecovered)
                {
                    var compacted = await OverflowCompaction.TryCompactAsync(request, cancellationToken);
                    if (compacted is not null)
                    {
                        overflowRecovered = true;
                        request = compacted;
                        LogRecovery("overflow-compact", request.Count);
                        continue;
                    }
                }
            }

            if (yielded > 0 || !failure.Retryable || attempt >= policy.MaxRetries || cancellationToken.IsCancellationRequested)
            {
                Log(failure, attempt, willRetry: false);
                RethrowOriginal(failure, lastError);
            }

            var delay = policy.DelayFor(attempt + 1);
            Log(failure, attempt + 1, willRetry: true, delay);
            await Task.Delay(delay, cancellationToken);
        }
    }

    /// <summary>
    /// 放弃重试时**原样抛出原始异常**，只在其 <c>Data</c> 上挂一个分类标记。
    ///
    /// <para><b>为什么不能包装</b>：<c>ChatPanelViewModel.DescribeServiceError</c> 依赖
    /// <c>ClientResultException</c> 的 <c>Status</c> 与 <c>GetRawResponse()</c> 把服务端 body 抠出来
    /// （400 的真正原因只在 body 里）。换成自定义异常类型 = 用户只能看到
    /// "Service request failed. Status: 400"，排障能力直接退化。</para>
    /// </summary>
    private static void RethrowOriginal(ModelFailure failure, Exception? original)
    {
        if (original is null) throw new InvalidOperationException(failure.Message);

        try { original.Data[ModelFailureData.Key] = failure.Kind.ToString(); } catch { /* Data 只读实现可忽略 */ }
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw();
        throw original; // 到不了：Throw() 之后不可达，编译器需要这一行
    }

    /// <summary>恢复动作单独记一条 info：它和「网络抖动重试」不是一回事，排障时要能分开看。</summary>
    private static void LogRecovery(string kind, int affected)
    {
        try
        {
            LogService.Instance.AddLog("ModelRetry",
                $"[model-recovery] {kind} 影响 {affected} 处，已改请求并重试一次", "info");
        }
        catch { /* 日志失败不影响主链路 */ }
    }

    /// <summary>流式空回复探测最多缓冲几个 update；超过就按原样吐出，避免引入首字延迟。</summary>
    private const int EmptyReplyProbeUpdates = 8;

    /// <summary>一个 update 里的可见字符数（只算非空白 TextContent）。</summary>
    private static int VisibleChars(ChatResponseUpdate update)
    {
        var n = 0;
        foreach (var c in update.Contents)
            if (c is TextContent t && !string.IsNullOrWhiteSpace(t.Text))
                n += t.Text!.Length;
        return n;
    }

    /// <summary>空回复重试单独记一条 warning：它和网络抖动/结构化恢复都不是一回事。</summary>
    private static void LogEmpty(int attempt, int delayMs)
    {
        try
        {
            LogService.Instance.AddLog("ModelRetry",
                $"[model-empty-reply] 端点返回 200 但内容为空，第 {attempt} 次重试（{delayMs}ms 后）", "warning");
        }
        catch { /* 日志失败不影响主链路 */ }
    }

    private static void Log(ModelFailure failure, int attempt, bool willRetry, int delayMs = 0)
    {
        try
        {
            var tag = $"[model-retry] {failure.Kind} attempt={attempt}";
            if (willRetry)
                LogService.Instance.AddLog("ModelRetry",
                    $"{tag} 将在 {delayMs}ms 后重试：{failure.Message}", "warning");
            else
                LogService.Instance.AddLog("ModelRetry", $"{tag} 不重试：{failure.Message}", "error");
        }
        catch { /* 日志失败不影响主链路 */ }
    }
}

/// <summary>
/// 放弃重试时把分类结果挂在原始异常的 <c>Data</c> 上（<see cref="Key"/>）。
/// 刻意不改异常类型：上层（<c>ChatPanelViewModel.DescribeServiceError</c>）靠
/// <c>ClientResultException</c> 抠服务端 body，换类型就等于把 400 的原因丢掉。
/// </summary>
public static class ModelFailureData
{
    public const string Key = "model-failure-kind";

    public static bool TryGet(Exception? ex, out ModelFailureKind kind)
    {
        kind = ModelFailureKind.Unknown;
        if (ex?.Data is null || !ex.Data.Contains(Key)) return false;
        return Enum.TryParse(ex.Data[Key]?.ToString(), out kind);
    }
}
