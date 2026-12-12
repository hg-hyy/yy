using WeComBot.Protocol;

namespace WeComBot.Transport;

/// <summary>连接状态（面板与日志用）。</summary>
public enum ConnectionState
{
    /// <summary>未连接 / 已断开。</summary>
    Disconnected,
    /// <summary>正在建立 WebSocket。</summary>
    Connecting,
    /// <summary>已连接但还没订阅成功（凭证还没校验）。</summary>
    Handshaking,
    /// <summary>订阅成功，可以收发。</summary>
    Subscribed,
    /// <summary>断线后等退避。</summary>
    Backoff,
}

/// <summary>订阅被服务端拒绝（凭证/参数问题）。这类错误重连也没用。</summary>
public sealed class AibotAuthException(int? errCode, string? errMsg)
    : Exception($"订阅被拒绝（errcode={errCode}，errmsg={errMsg ?? "?"}）—— 检查 BotID/Secret，"
              + "或确认该机器人当前不是「设置接收消息地址」模式")
{
    public int? ErrCode { get; } = errCode;
}

/// <summary>连接参数。</summary>
public sealed class AibotConnectionOptions
{
    /// <summary>官方长连接地址。私有部署企业需换成管理端给出的地址。</summary>
    public Uri Endpoint { get; init; } = new("wss://openws.work.weixin.qq.com");

    public string BotId { get; init; } = "";
    public string Secret { get; init; } = "";

    /// <summary>心跳间隔。官方建议 30 秒。</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>退避抖动比例（0 = 不抖，单测用）。</summary>
    public double Jitter { get; init; } = 0.2;

    /// <summary>最大重连次数；0 = 无限（常驻服务用）。</summary>
    public int MaxReconnectAttempts { get; init; } = 0;
}

/// <summary>
/// 长连接状态机：连 → 订阅 → 收帧 + 心跳 → 断了退避重连。
///
/// <para><b>为什么状态机单独一层、不塞进 Gateway</b>：网关关心的是"来了一条消息该怎么处理"，
/// 连接关心的是"连上了吗、该重连吗"。混在一起时，一次断线重连会把业务状态（幂等、会话映射）
/// 搅乱。分开之后，重连只是换一条 transport，业务侧完全无感。</para>
///
/// <para><b>为什么"凭证错"不重连</b>：订阅被拒（errcode 非 0）说明 BotID/Secret 不对，
/// 或者机器人还停在 webhook 模式。无限重连只会刷屏日志、且永远连不上 —— 直接停，让用户去改配置。</para>
/// </summary>
public sealed class AibotConnection : IAsyncDisposable, Gateway.IFrameSender
{
    private readonly AibotConnectionOptions _options;
    private readonly Func<IWebSocketTransport> _factory;
    private readonly Action<AibotFrame> _onFrame;
    private readonly Action<string>? _log;

    private readonly object _gate = new();
    private IWebSocketTransport? _current;
    private volatile ConnectionState _state = ConnectionState.Disconnected;
    private int _reconnects;

    /// <summary>
    /// 连接活过这么久才算"稳定"，才把退避计数清零。
    /// <para><b>为什么不是"订阅成功即清零"</b>：同一个机器人两处都在连时，企微会互踢 ——
    /// 每次都能订阅成功、然后立刻被踢。按"订阅成功即清零"，退避永远从 1 秒开始，
    /// 变成无限快速重连（日志刷屏、且永远连不稳）。</para>
    /// </summary>
    private static readonly TimeSpan StableConnection = TimeSpan.FromSeconds(60);

    /// <param name="factory">transport 工厂。每轮重连都要新建（旧的可能已半死）。</param>
    /// <param name="onFrame">订阅成功之后收到的每一帧（不含订阅响应、不含 pong）。</param>
    public AibotConnection(
        AibotConnectionOptions options,
        Func<IWebSocketTransport> factory,
        Action<AibotFrame> onFrame,
        Action<string>? log = null)
    {
        _options = options;
        _factory = factory;
        _onFrame = onFrame;
        _log = log;
    }

    public ConnectionState State => _state;

    /// <summary>本次进程内重连了多少次（诊断用）。</summary>
    public int ReconnectCount => _reconnects;

    /// <summary>
    /// 常驻运行：一直连，直到 <paramref name="ct"/> 取消或遇到致命错误（凭证错）。
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            var transport = _factory();
            lock (_gate) _current = transport;

            try
            {
                var lived = await RunOnceAsync(transport, ct);

                // ★ 只有"稳定跑过一段时间"才重置退避。原来的写法是"订阅成功即重置"，
                //   于是"订阅成功→立刻被踢"会变成无限快速重连（实测：同机器人两处都在连时
                //   就会互踢，退避永远从 1s 开始，日志刷屏且永远连不稳）。
                if (lived >= StableConnection) attempt = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (AibotAuthException ex)
            {
                // 致命：重连没有意义，直接停。日志写清楚要改什么。
                _log?.Invoke(ex.Message);
                break;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"连接中断：{ex.Message}");
            }
            finally
            {
                lock (_gate) _current = null;
                _state = ConnectionState.Disconnected;
                try { await transport.DisposeAsync(); } catch { /* 关不上不影响重连 */ }
            }

            if (ct.IsCancellationRequested) break;

            attempt++;
            _reconnects++;

            if (_options.MaxReconnectAttempts > 0 && attempt > _options.MaxReconnectAttempts)
            {
                _log?.Invoke($"连续 {attempt - 1} 次重连失败，停止。");
                break;
            }

            var delay = Backoff.Delay(attempt, _options.Jitter);
            _state = ConnectionState.Backoff;
            _log?.Invoke($"{delay.TotalSeconds:0.0}s 后重连（第 {attempt} 次）");

            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { break; }
        }

        _state = ConnectionState.Disconnected;
    }

    /// <summary>发一帧（流式回复 / 主动推送都走它）。没连上时返回 false，调用方自己决定丢不丢。</summary>
    public async Task<bool> SendAsync(string text, CancellationToken ct)
    {
        IWebSocketTransport? transport;
        lock (_gate) transport = _current;

        if (transport is null || !transport.IsOpen) return false;

        try
        {
            await transport.SendTextAsync(text, ct);
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"发送失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 一轮"连接 + 订阅 + 收帧"，返回本次连接的存活时长（由 <see cref="RunAsync"/>
    /// 决定是否重置退避、是否重连）。
    /// </summary>
    private async Task<TimeSpan> RunOnceAsync(IWebSocketTransport transport, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _state = ConnectionState.Connecting;
        await transport.ConnectAsync(_options.Endpoint, ct);

        _state = ConnectionState.Handshaking;

        var reqId = NewReqId();
        await transport.SendTextAsync(
            AibotFrames.Subscribe(_options.BotId, _options.Secret, reqId), ct);

        // 订阅成功后才启动心跳：没订阅时发 ping 没有意义，还会污染握手
        CancellationTokenSource? heartbeatCts = null;
        Task? heartbeat = null;

        try
        {
            var subscribed = false;

            while (true)
            {
                var text = await transport.ReceiveTextAsync(ct);
                if (text is null)
                {
                    // 连接关闭。被踢也走这里 —— 把 transport 记下的原因写进日志，
                    // 否则用户只看到"bot 突然不回话"。
                    var reason = transport.CloseReason ?? "连接被关闭";
                    _log?.Invoke(subscribed ? reason : $"订阅前连接关闭：{reason}");
                    return clock.Elapsed;
                }

                if (string.Equals(text.Trim(), "pong", StringComparison.OrdinalIgnoreCase)) continue;

                var frame = AibotFrame.TryParse(text);
                if (frame is null)
                {
                    _log?.Invoke($"无法解析的帧（已忽略）：{Head(text)}");
                    continue;
                }

                if (!subscribed)
                {
                    // 订阅响应：req_id 透传回来，没有 cmd
                    if (!string.Equals(frame.ReqId, reqId, StringComparison.Ordinal)) continue;

                    if (!frame.IsOk) throw new AibotAuthException(frame.ErrCode, frame.ErrMsg);

                    subscribed = true;
                    _state = ConnectionState.Subscribed;
                    _log?.Invoke("长连接已就绪（订阅成功）");

                    heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var token = heartbeatCts.Token;
                    heartbeat = Task.Run(() => HeartbeatLoopAsync(transport, token), CancellationToken.None);
                    continue;
                }

                // 事件帧（进入会话 / 卡片按钮 / 用户反馈）在 P2 还没处理 ——
                // 但必须记一行，否则"消息进来了但类型不对"和"什么都没收到"分不清。
                if (frame.Cmd is not null
                    && !string.Equals(frame.Cmd, Protocol.AibotCmd.MsgCallback, StringComparison.Ordinal))
                {
                    _log?.Invoke($"收到暂不处理的帧 cmd={frame.Cmd}（P2 只处理 msg_callback）");
                }

                _onFrame(frame);
            }
        }
        finally
        {
            if (heartbeatCts is not null)
            {
                try { heartbeatCts.Cancel(); } catch { }
                if (heartbeat is not null)
                {
                    try { await heartbeat; } catch { /* 心跳退出异常不影响重连 */ }
                }
                heartbeatCts.Dispose();
            }
        }
    }

    /// <summary>心跳：每 <see cref="AibotConnectionOptions.HeartbeatInterval"/> 发一次 ping。</summary>
    private async Task HeartbeatLoopAsync(IWebSocketTransport transport, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(_options.HeartbeatInterval, ct); }
            catch (OperationCanceledException) { return; }

            try
            {
                if (!transport.IsOpen) return;
                await transport.SendTextAsync(AibotFrames.Ping, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _log?.Invoke($"心跳发送失败：{ex.Message}");
                return;   // 发不出去说明连接坏了，交给主循环重连
            }
        }
    }

    private static string NewReqId() => $"yy-{Guid.NewGuid():N}";

    private static string Head(string text)
        => text.Length <= 120 ? text : text[..120] + "…";

    public async ValueTask DisposeAsync()
    {
        IWebSocketTransport? transport;
        lock (_gate) transport = _current;
        if (transport is not null)
        {
            try { await transport.DisposeAsync(); } catch { }
        }
    }
}
