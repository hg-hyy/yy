using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using WeComBot.Transport;
using Xunit;

namespace StudioTest;

/// <summary>
/// 长连接状态机（2026-12-10，P1）。
///
/// <para><b>为什么要假 transport</b>：订阅、被踢、断线重连、心跳这几件事在真网络里没法
/// 稳定复现（要么等 30 秒心跳，要么去拔网线）。抽成接口后，状态机的每条分支都能在
/// 毫秒级跑一遍 —— 而这正是"线上只出一次"的那类 bug 最需要覆盖的地方。</para>
/// </summary>
public class WeComBotTransportTests
{
    private static AibotConnectionOptions Options(
        int heartbeatMs = 30_000, int maxReconnect = 0, double jitter = 0)
        => new()
        {
            Endpoint = new Uri("wss://example.invalid/ws"),
            BotId = "BOT",
            Secret = "SECRET",
            HeartbeatInterval = TimeSpan.FromMilliseconds(heartbeatMs),
            MaxReconnectAttempts = maxReconnect,
            Jitter = jitter,
        };

    // ── 退避（纯函数） ────────────────────────────────────────

    [Theory]
    [InlineData(1, 1000)]
    [InlineData(2, 2000)]
    [InlineData(3, 4000)]
    [InlineData(5, 16000)]
    [InlineData(10, 30000)]    // 封顶
    [InlineData(100, 30000)]   // 不溢出、不变成负数
    public void Backoff_grows_then_caps(int attempt, int expectedMs)
    {
        Backoff.Delay(attempt, jitter: 0).TotalMilliseconds.Should().Be(expectedMs);
    }

    [Fact]
    public void Backoff_zero_attempt_is_treated_as_first()
    {
        Backoff.Delay(0, jitter: 0).Should().Be(Backoff.Delay(1, jitter: 0));
        Backoff.Delay(-5, jitter: 0).Should().Be(Backoff.Delay(1, jitter: 0));
    }

    [Fact]
    public void Backoff_jitter_stays_within_bounds()
    {
        // 抖动是为了让多个实例不要在同一毫秒一起重连（把服务端再打挂一次）
        var rnd = new Random(42);
        for (var i = 0; i < 50; i++)
        {
            var d = Backoff.Delay(3, jitter: 0.2, rnd).TotalMilliseconds;
            d.Should().BeInRange(4000 * 0.8, 4000 * 1.2);
        }
    }

    // ── 订阅 ──────────────────────────────────────────────────

    [Fact]
    public async Task Subscribes_then_dispatches_incoming_frames()
    {
        var fake = new FakeTransport();
        fake.OnSend = text =>
        {
            if (!text.Contains("aibot_subscribe")) return;

            var reqId = JsonNode.Parse(text)!["headers"]!["req_id"]!.GetValue<string>();
            fake.Push($$"""{"headers":{"req_id":"{{reqId}}"},"errcode":0,"errmsg":"ok"}""");
            fake.Push("""
            {"cmd":"aibot_msg_callback","headers":{"req_id":"R1"},"body":
              {"msgid":"M1","chattype":"group","chatid":"C1","from":{"userid":"u1"},
               "msgtype":"text","text":{"content":"hi"}}}
            """);
        };

        var frames = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var conn = new AibotConnection(Options(), () => fake,
            frame => { lock (frames) frames.Add(frame.Cmd ?? "?"); if (frames.Count >= 1) cts.Cancel(); });

        try { await conn.RunAsync(cts.Token); } catch (OperationCanceledException) { }

        fake.Sent.Should().Contain(s => s.Contains("aibot_subscribe"), "连上后必须先订阅");
        lock (frames) frames.Should().ContainSingle().Which.Should().Be("aibot_msg_callback",
            "订阅响应本身不能当业务帧派发出去");
    }

    [Fact]
    public async Task Auth_failure_stops_instead_of_reconnecting_forever()
    {
        // 凭证错时无限重连只会刷屏日志、且永远连不上 —— 必须停，让用户去改配置
        var fake = new FakeTransport();
        fake.OnSend = text =>
        {
            if (!text.Contains("aibot_subscribe")) return;
            var reqId = JsonNode.Parse(text)!["headers"]!["req_id"]!.GetValue<string>();
            fake.Push($$"""{"headers":{"req_id":"{{reqId}}"},"errcode":40001,"errmsg":"invalid secret"}""");
        };

        var factoryCalls = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var conn = new AibotConnection(Options(), () => { factoryCalls++; return new FakeTransport(); }, _ => { });

        await conn.RunAsync(cts.Token);

        factoryCalls.Should().Be(1, "凭证错不该重连");
        conn.ReconnectCount.Should().Be(0);
    }

    // ── 断开与重连 ────────────────────────────────────────────

    [Fact]
    public async Task Disconnect_triggers_reconnect_with_a_new_transport()
    {
        var created = 0;
        var subscribedTwice = new TaskCompletionSource();

        FakeTransport Make()
        {
            var n = Interlocked.Increment(ref created);
            var fake = new FakeTransport();
            fake.OnSend = text =>
            {
                if (!text.Contains("aibot_subscribe")) return;
                var reqId = JsonNode.Parse(text)!["headers"]!["req_id"]!.GetValue<string>();
                fake.Push($$"""{"headers":{"req_id":"{{reqId}}"},"errcode":0,"errmsg":"ok"}""");

                if (n == 1) fake.Push(null);            // 第一轮：订阅成功后立刻断开
                else subscribedTwice.TrySetResult();    // 第二轮：订阅成功
            };
            return fake;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var conn = new AibotConnection(Options(jitter: 0), Make, _ => { });

        _ = Task.Run(async () =>
        {
            await subscribedTwice.Task;
            cts.Cancel();
        });

        try { await conn.RunAsync(cts.Token); } catch (OperationCanceledException) { }

        created.Should().BeGreaterThanOrEqualTo(2, "断开后必须新建 transport 重连（旧的可能已半死）");
        conn.ReconnectCount.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task Max_reconnect_attempts_is_respected()
    {
        var created = 0;

        FakeTransport Make()
        {
            var f = new FakeTransport();
            f.OnSend = text =>
            {
                if (!text.Contains("aibot_subscribe")) return;
                var reqId = JsonNode.Parse(text)!["headers"]!["req_id"]!.GetValue<string>();
                f.Push($$"""{"headers":{"req_id":"{{reqId}}"},"errcode":0,"errmsg":"ok"}""");
                f.Push(null);   // 每次订阅成功就断
            };
            return f;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var conn = new AibotConnection(Options(maxReconnect: 2), () => { created++; return Make(); }, _ => { });

        await conn.RunAsync(cts.Token);

        created.Should().Be(3, "首次 + 2 次重连后放弃");
    }

    // ── 心跳 ──────────────────────────────────────────────────

    [Fact]
    public async Task Heartbeat_pings_periodically_after_subscribe()
    {
        var fake = new FakeTransport();
        var pings = 0;
        fake.OnSend = text =>
        {
            if (text == "ping") { Interlocked.Increment(ref pings); return; }

            if (!text.Contains("aibot_subscribe")) return;
            var reqId = JsonNode.Parse(text)!["headers"]!["req_id"]!.GetValue<string>();
            fake.Push($$"""{"headers":{"req_id":"{{reqId}}"},"errcode":0,"errmsg":"ok"}""");
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var conn = new AibotConnection(Options(heartbeatMs: 20), () => fake, _ => { });

        // 窗口给足 600ms：全量跑时 CPU 很忙，200ms 曾偶发跑不出一次心跳
        _ = Task.Run(async () =>
        {
            await Task.Delay(600);
            cts.Cancel();
        });

        try { await conn.RunAsync(cts.Token); } catch (OperationCanceledException) { }

        pings.Should().BeGreaterThan(0, "订阅成功后要按间隔发 ping 保活");
    }

    [Fact]
    public async Task Pong_frames_are_not_dispatched_as_business_frames()
    {
        var fake = new FakeTransport();
        fake.OnSend = text =>
        {
            if (!text.Contains("aibot_subscribe")) return;
            var reqId = JsonNode.Parse(text)!["headers"]!["req_id"]!.GetValue<string>();
            fake.Push($$"""{"headers":{"req_id":"{{reqId}}"},"errcode":0,"errmsg":"ok"}""");
            fake.Push("pong");
        };

        var dispatched = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var conn = new AibotConnection(Options(), () => fake, _ => Interlocked.Increment(ref dispatched));

        _ = Task.Run(async () => { await Task.Delay(150); cts.Cancel(); });

        try { await conn.RunAsync(cts.Token); } catch (OperationCanceledException) { }

        dispatched.Should().Be(0, "pong 是心跳回执，不是业务消息");
    }

    [Fact]
    public async Task Garbage_frame_does_not_kill_the_connection()
    {
        var fake = new FakeTransport();
        fake.OnSend = text =>
        {
            if (!text.Contains("aibot_subscribe")) return;
            var reqId = JsonNode.Parse(text)!["headers"]!["req_id"]!.GetValue<string>();
            fake.Push($$"""{"headers":{"req_id":"{{reqId}}"},"errcode":0,"errmsg":"ok"}""");
            fake.Push("这不是 JSON");
            fake.Push("""{"cmd":"aibot_msg_callback","headers":{"req_id":"R"},"body":{"msgid":"M","chattype":"single","from":{"userid":"u"},"msgtype":"text","text":{"content":"x"}}}""");
        };

        var cmds = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var conn = new AibotConnection(Options(), () => fake,
            f => { lock (cmds) cmds.Add(f.Cmd ?? "?"); if (cmds.Count >= 1) cts.Cancel(); });

        try { await conn.RunAsync(cts.Token); } catch (OperationCanceledException) { }

        lock (cmds) cmds.Should().ContainSingle().Which.Should().Be("aibot_msg_callback",
            "坏帧要跳过，不能把连接打断");
    }

    // ── 发送 ──────────────────────────────────────────────────

    [Fact]
    public async Task Send_before_connect_returns_false_instead_of_throwing()
    {
        var conn = new AibotConnection(Options(), () => new FakeTransport(), _ => { });
        (await conn.SendAsync("{}", CancellationToken.None)).Should().BeFalse();
    }

    // ── 假 transport ──────────────────────────────────────────

    /// <summary>可控的假连接：能预置入站帧、记录出站帧、模拟服务端关闭。</summary>
    private sealed class FakeTransport : IWebSocketTransport
    {
        private readonly Queue<string?> _incoming = new();
        private readonly SemaphoreSlim _signal = new(0);
        private bool _open;

        /// <summary>出站帧的钩子（用于"收到订阅就回 errcode 0"）。</summary>
        public Action<string>? OnSend { get; set; }

        public List<string> Sent { get; } = new();

        public bool IsOpen => _open;

        public string? CloseReason { get; private set; }

        public void Push(string? text)
        {
            lock (_incoming) _incoming.Enqueue(text);
            _signal.Release();
        }

        public Task ConnectAsync(Uri uri, CancellationToken ct)
        {
            _open = true;
            return Task.CompletedTask;
        }

        public ValueTask SendTextAsync(string text, CancellationToken ct)
        {
            lock (Sent) Sent.Add(text);
            OnSend?.Invoke(text);
            return ValueTask.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            await _signal.WaitAsync(ct);

            string? text;
            lock (_incoming) text = _incoming.Count > 0 ? _incoming.Dequeue() : null;

            if (text is null)
            {
                _open = false;
                CloseReason ??= "服务端关闭（测试模拟）";
            }
            return text;
        }

        public ValueTask DisposeAsync()
        {
            _open = false;
            return ValueTask.CompletedTask;
        }
    }
}
