using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using WeComBot.Dedup;
using WeComBot.Guard;
using WeComBot.Observability;
using WeComBot.Protocol;
using WeComBot.Sessions;
using WeComBot.Streaming;

namespace WeComBot.Gateway;

/// <summary>网关策略。</summary>
public sealed class WeComGatewayOptions
{
    /// <summary>租户名（多企业/测试生产两套时区分会话 key）。</summary>
    public string Tenant { get; init; } = "default";

    /// <summary>
    /// 允许使用的人（userid）。**空集合 = 不限制**（联调用），上线前必须填。
    /// <para>★ 注意 userid 可能是**加密串**（机器人创建者非超管时），白名单要填回调里
    /// 实际拿到的那个值。</para>
    /// </summary>
    public IReadOnlySet<string> AllowedUsers { get; init; } = new HashSet<string>();

    /// <summary>流式合并间隔（毫秒）。content 是全量，逐 token 推会平方级流量。</summary>
    public int StreamIntervalMs { get; init; } = 250;

    /// <summary>进模型前的第一句反馈。没有它用户会以为没收到。</summary>
    public string AckText { get; init; } = "正在处理…";

    public string EmptyReplyText { get; init; } = "（没有生成内容，换个说法再试？）";
    public string DeniedText { get; init; } = "没有权限使用这个机器人。";
    public string QuotaText { get; init; } = "今天的额度用完了，明天再试。";
}

/// <summary>
/// 消息编排：收帧 → 过滤 → 幂等 → 白名单 → 配额 → 会话隔离 → agent → 流式回帖。
///
/// <para><b>它只管"顺序与判据"，不管"怎么连"和"怎么答"</b>：连接在
/// <c>AibotConnection</c>，智能在 <c>IChatAgent</c>。这样每一段都能单独测，
/// 也符合"壳薄核厚"——换模型、换接入方式都不用动这里。</para>
///
/// <para><b>为什么幂等要在最前面</b>：重投的消息如果先跑了配额/白名单，会出现
/// "同一条消息扣两次额度、回两次拒绝"的怪现象。</para>
/// </summary>
public sealed class WeComGateway
{
    private readonly WeComGatewayOptions _options;
    private readonly SeenStore _seen;
    private readonly QuotaGuard _quota;
    private readonly Func<string, IChatAgent> _agentFor;
    private readonly IFrameSender _sender;
    private readonly Action<string>? _log;
    private readonly WeComApprovalBroker? _approval;
    private readonly WeComMetrics? _metrics;
    private readonly ReplyDigestStore _digests;

    /// <summary>每个会话一把锁：同一会话串行，不同会话并行。</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionLocks = new(StringComparer.Ordinal);

    public WeComGateway(
        WeComGatewayOptions options,
        SeenStore seen,
        QuotaGuard quota,
        Func<string, IChatAgent> agentFor,
        IFrameSender sender,
        Action<string>? log = null,
        WeComApprovalBroker? approval = null,
        WeComMetrics? metrics = null,
        ReplyDigestStore? digests = null)
    {
        _options = options;
        _seen = seen;
        _quota = quota;
        _agentFor = agentFor;
        _sender = sender;
        _log = log;
        _approval = approval;
        _metrics = metrics;
        _digests = digests ?? new ReplyDigestStore();
    }

    /// <summary>
    /// 处理一帧（由连接的 onFrame 调）。**不抛**：网关出错不该把连接带崩。
    /// </summary>
    public async Task HandleAsync(AibotFrame frame, CancellationToken ct)
    {
        try
        {
            await HandleCoreAsync(frame, ct);
        }
        catch (OperationCanceledException) { /* 正常取消 */ }
        catch (Exception ex)
        {
            _log?.Invoke($"处理消息失败：{ex.Message}");
        }
    }

    private async Task HandleCoreAsync(AibotFrame frame, CancellationToken ct)
    {
        // 卡片按钮点击 / 进入会话等事件：不进消息流程，先交给审批器匹配
        if (string.Equals(frame.Cmd, AibotCmd.EventCallback, StringComparison.Ordinal))
        {
            var handled = _approval?.HandleCardEvent(frame) ?? false;
            if (!handled) _log?.Invoke("收到事件帧，未匹配到等待中的审批（可能是过期卡片）");
            return;
        }

        var msg = MsgCallback.TryParse(frame);
        if (msg is null) return;                       // 缺字段 / 非消息帧

        // 来自智能助理调用或频道的消息不算"人在聊"。不拦会自己触发自己。
        if (!msg.IsPlainUserMessage)
        {
            _log?.Invoke($"忽略非用户消息（source={msg.CompatSource}）");
            return;
        }

        if (!msg.IsText) return;                       // P0~P4 只处理文本

        var text = MsgCallback.StripMention(msg.Text);
        if (text.Length == 0) return;                  // 只 @ 不说话：不刷屏

        var now = DateTimeOffset.Now;

        // 观测：每条进来的消息都要留痕。没有这一行时，"用户说发了、日志一片安静"
        // 根本分不清是"消息没到"还是"处理了没记录"（实测踩过）。
        _log?.Invoke($"收到消息 msgid={msg.MsgId} {msg.ChatType} user={msg.UserId} 长度={text.Length}");

        // ① 幂等：重投直接丢，连"收到"都不回（否则用户看到两条一样的回答）
        if (!_seen.TryRemember(msg.MsgId, now))
        {
            _log?.Invoke($"重复消息已丢弃 msgid={msg.MsgId}");
            return;
        }

        // ② 白名单：按"人"判，不按群判（A 群的人不该因为群在白名单里就获得权限）
        if (_options.AllowedUsers.Count > 0 && !_options.AllowedUsers.Contains(msg.UserId))
        {
            _log?.Invoke($"用户不在白名单：{msg.UserId}");
            await ReplyOnceAsync(msg, _options.DeniedText, ct);
            return;
        }

        // ③ 「详细」展开：不跑模型、不扣配额 —— 它只是把上一轮的全文重发一遍。
        //   必须在白名单之后（权限仍要验）、配额之前（不该为一次回看扣额度）。
        //   key 用 session key 而不是 userid：群聊里 A、B 两个人的"详细"各展各的会话。
        if (ReplyDigestStore.IsDetailRequest(text))
        {
            var digestKey = SessionKeys.For(_options.Tenant, msg);
            var full = _digests.TakeFull(digestKey, now);
            if (full is null)
                await ReplyOnceAsync(msg, "没有可展开的回复（可能已过期，或上一轮回复较短）。", ct);
            else
                await ReplyOnceAsync(msg, full, ct);
            return;
        }

        // ④ 配额：入口处就拦，等模型跑完再算就晚了
        var scope = msg.IsGroup ? $"group:{msg.ChatId}" : $"dm:{msg.UserId}";
        if (!_quota.TryConsume(scope, msg.IsGroup, now))
        {
            _log?.Invoke($"配额超限：{scope}");
            await ReplyOnceAsync(msg, _options.QuotaText, ct);
            return;
        }

        // ⑤ 会话隔离 + 同会话串行（用户连发三条不能乱序）
        var key = SessionKeys.For(_options.Tenant, msg);
        var gate = _sessionLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(ct);
        try
        {
            await AnswerAsync(msg, key, text, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>跑一轮 agent，边跑边按 250ms 合并推流。</summary>
    private async Task AnswerAsync(MsgCallback msg, string sessionKey, string text, CancellationToken ct)
    {
        var streamId = $"stream-{Guid.NewGuid():N}";
        var aggregator = new StreamAggregator(_options.StreamIntervalMs);
        var turnStart = DateTimeOffset.Now;
        string? failure = null;

        // 先给一句反馈：长连接没有"3 秒 ack"压力，但用户看不到反馈会以为消息没发出去
        await _sender.SendAsync(
            AibotFrames.RespondStream(msg.ReqId, streamId, _options.AckText, finish: false), ct);

        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pump = PumpAsync(msg.ReqId, streamId, aggregator, pumpCts.Token);

        // 审批上下文：agent 中途要审批时，审批器靠它知道"用哪个 req_id 发给谁"
        WeComApprovalBroker.EnterContext(
            new WeComApprovalBroker.ApprovalContext(msg.ReqId, msg.ChatId, msg.UserId, sessionKey));

        try
        {
            var agent = _agentFor(sessionKey);
            await agent.SendStreamingAsync(text, aggregator.Append, ct);
        }
        catch (OperationCanceledException)
        {
            aggregator.Append("\n\n（已中断）");
        }
        catch (Exception ex)
        {
            // 模型/工具出错要**告诉用户**，不能 finish 一个空消息让人干等
            failure = ex.Message;
            _log?.Invoke($"agent 失败：{ex.Message}");
            aggregator.Append($"\n\n（出错了：{ex.Message}）");
        }
        finally
        {
            WeComApprovalBroker.ExitContext();
            try { pumpCts.Cancel(); } catch { }
            try { await pump; } catch { /* pump 退出异常不影响最终帧 */ }
        }

        var final = aggregator.TakeFinal();
        if (string.IsNullOrWhiteSpace(final)) final = _options.EmptyReplyText;

        // ★ 2026-12-11：长回复收敛成摘要（缓存全文供「详细」展开）。
        //   中间帧照常滚动（纯文本），finish 帧用摘要**替换**同一条消息的内容 ——
        //   企微 stream 是同一条消息，finish 的 content 会覆盖中间态，所以用户最终
        //   看到的是短摘要，而不是一屏刷屏。
        var (toSend, digested) = _digests.Prepare(sessionKey, final, DateTimeOffset.Now);
        if (digested) _log?.Invoke($"回复已摘要（全文 {final.Length} 字缓存，回「详细」展开）");

        // finish=true 之后该 stream 不可再更新 —— 所以这是最后一句
        var sent = await _sender.SendAsync(
            AibotFrames.RespondStream(msg.ReqId, streamId, toSend, finish: true), ct);

        var elapsedSeconds = (DateTimeOffset.Now - turnStart).TotalSeconds;
        _metrics?.Record(new WeComTurnRecord(
            MsgId: msg.MsgId,
            At: DateTimeOffset.Now,
            ChatType: msg.ChatType,
            UserId: msg.UserId,
            InputChars: text.Length,
            OutputChars: final.Length,
            Seconds: elapsedSeconds,
            Ok: failure is null,
            Error: failure));

        _log?.Invoke($"已回复 msgid={msg.MsgId} 长度={final.Length} "
                   + $"耗时={(DateTimeOffset.Now - turnStart).TotalSeconds:0.0}s "
                   + (sent ? "" : "（发送失败：连接已断）"));
    }

    /// <summary>定时把攒下的全量文本推出去（内容没变时不推）。</summary>
    private async Task PumpAsync(
        string reqId, string streamId, StreamAggregator aggregator, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(_options.StreamIntervalMs, ct); }
            catch (OperationCanceledException) { return; }

            var text = aggregator.TryFlush(DateTimeOffset.Now);
            if (text is null) continue;

            try
            {
                await _sender.SendAsync(
                    AibotFrames.RespondStream(reqId, streamId, text, finish: false), ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                // 中间帧发失败不必中断：最终帧还会再发一次全量
                _log?.Invoke($"流式帧发送失败：{ex.Message}");
            }
        }
    }

    /// <summary>一次性回复（拒绝/超限/空内容）。仍走 stream 帧，finish 直接 true。</summary>
    private Task ReplyOnceAsync(MsgCallback msg, string text, CancellationToken ct)
        => _sender.SendAsync(
            AibotFrames.RespondStream(msg.ReqId, $"stream-{Guid.NewGuid():N}", text, finish: true), ct);
}
