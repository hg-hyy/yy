using System.Net.WebSockets;
using System.Text;

namespace WeComBot.Transport;

/// <summary>
/// <see cref="IWebSocketTransport"/> 的真实实现（<see cref="ClientWebSocket"/>）。
///
/// <para><b>为什么要自己拼分片</b>：WebSocket 的"一条消息"在协议层可能被拆成多个帧
/// （服务端按 MTU 切）。只读一次 <c>ReceiveAsync</c> 会拿到半截 JSON —— 解析失败、
/// 消息丢失，而且这种 bug 只在长消息（流式回复的回执、大卡片）上出现，
/// 短消息测试永远发现不了。</para>
/// </summary>
public sealed class ClientWebSocketTransport : IWebSocketTransport
{
    /// <summary>单条消息上限。企微的帧都是 KB 级；1MB 足够且能防内存打爆。</summary>
    private const int MaxMessageBytes = 1024 * 1024;

    private readonly ClientWebSocket _ws = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private string? _closeReason;

    public bool IsOpen => _ws.State == WebSocketState.Open;

    public string? CloseReason => _closeReason;

    public async Task ConnectAsync(Uri uri, CancellationToken ct)
    {
        // KeepAliveInterval 交给 .NET 自己保活，但我们仍按官方要求主动 ping 30s：
        // 有些中间设备只认真实的 ping 帧。
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await _ws.ConnectAsync(uri, ct);
    }

    public async ValueTask SendTextAsync(string text, CancellationToken ct)
    {
        if (!IsOpen) throw new InvalidOperationException("WebSocket 未连接");

        var bytes = Encoding.UTF8.GetBytes(text);

        // 发送必须串行：ClientWebSocket 不允许并发 SendAsync
        await _sendGate.WaitAsync(ct);
        try
        {
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public async Task<string?> ReceiveTextAsync(CancellationToken ct)
    {
        var buffer = new byte[8 * 1024];
        using var assembled = new MemoryStream();

        while (true)
        {
            var result = await _ws.ReceiveAsync(buffer, ct);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                _closeReason = Describe(_ws.CloseStatus, _ws.CloseStatusDescription);
                return null;
            }

            assembled.Write(buffer, 0, result.Count);
            if (assembled.Length > MaxMessageBytes) return null;   // 异常大的帧：断开，别把内存吃光

            if (!result.EndOfMessage) continue;                    // 还有后续分片

            return Encoding.UTF8.GetString(assembled.GetBuffer(), 0, (int)assembled.Length);
        }
    }

    /// <summary>
    /// 把关闭状态翻译成人能看懂的原因。
    /// <para>被踢（另一实例抢了连接）在协议上和"正常关闭"长得一样，只能靠文案区分：
    /// 官方说新连接订阅成功会主动断开旧连接，所以这里明确提示"可能被另一实例踢掉"。</para>
    /// </summary>
    private static string Describe(WebSocketCloseStatus? status, string? description)
    {
        var code = status is null ? "?" : ((int)status).ToString();
        var text = string.IsNullOrWhiteSpace(description) ? "" : $"：{description}";
        return $"服务端关闭（code {code}{text}）—— 若另一处也连着同一个机器人，会被它踢掉";
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        }
        catch { /* 关不上就算了，下面 Dispose 兜底 */ }

        _ws.Dispose();
        _sendGate.Dispose();
    }
}
