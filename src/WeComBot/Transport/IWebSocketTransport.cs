namespace WeComBot.Transport;

/// <summary>
/// WebSocket 的最小抽象（2026-12-10）。
///
/// <para><b>为什么要这一层</b>：连接/重连/心跳这套逻辑在真实网络里几乎没法测
/// （要起服务、要模拟断线、要等服务端踢人）。把"发一帧、收一帧、断没断"抽成接口后，
/// 用假实现就能把状态机（订阅成功、被踢、重连退避、心跳）全部跑一遍。</para>
///
/// <para><b>为什么只有文本帧</b>：企微长连接全是 JSON 文本 + 纯文本 ping，
/// 不需要二进制（多媒体是走 HTTP 下载的，不走这条连接）。</para>
/// </summary>
public interface IWebSocketTransport : IAsyncDisposable
{
    /// <summary>连接是否还开着（发送前用它短路，别往死连接里写）。</summary>
    bool IsOpen { get; }

    /// <summary>
    /// 服务端关闭时给的原因（拿得到就写进日志）。
    /// <para><b>为什么要它</b>：官方规定"一个机器人只能一条连接，新连接会踢掉旧连接"。
    /// 被踢的表现就是服务端主动 close —— 不把原因记下来，用户只会看到"bot 突然不回话了"。</para>
    /// </summary>
    string? CloseReason { get; }

    Task ConnectAsync(Uri uri, CancellationToken ct);

    ValueTask SendTextAsync(string text, CancellationToken ct);

    /// <summary>
    /// 收一条文本消息。返回 null = 连接已关闭（正常关闭或被踢）。
    /// <para>实现要自己处理分片：WebSocket 一帧可能被拆成多个片段。</para>
    /// </summary>
    Task<string?> ReceiveTextAsync(CancellationToken ct);
}
