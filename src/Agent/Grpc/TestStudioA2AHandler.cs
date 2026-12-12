using System.Text.Json;
using System.Threading.Channels;
using A2A;
using Core.Interfaces;

namespace Agent.Web;

/// <summary>A2A 端点路径（JSON-RPC 与卡片）。换成官方管线后仍用同一组路径，外部客户端不用改配置。</summary>
internal static class A2AEndpoints
{
    public const string RpcPath = "/a2a";
    public const string CardPath = "/.well-known/agent-card.json";
}

/// <summary>
/// TestStudio 的 A2A Agent 处理器（2026-12-01，改用官方 <see cref="A2AServer"/> 管线）。
///
/// <para><b>为什么换成官方管线</b>：之前是手写 JSON-RPC + 自编译 proto + 手写 gRPC 服务，
/// 三份东西都要自己维护（任务表、事件缓冲、推送投递、方法名归一）。官方 <see cref="A2AServer"/>
/// 已经把 11 个 RPC 全实现（含 <c>tasks/resubscribe</c> 与 pushNotificationConfig），
/// 我们要写的只剩"怎么把一个 TestStudio Agent 跑成一条任务" —— 就是这个类。</para>
///
/// <para><b>安全边界不变</b>：Agent 用 <c>excludeApprovalRequiredTools: true</c> 构建
/// （A2A 请求体没有审批通道，无人值守放行写操作等于把机器交给任何拿到 token 的人）。</para>
/// </summary>
internal sealed class TestStudioA2AHandler : IAgentHandler
{
    private readonly IHostedAgentService _hosted;
    private readonly Func<string, IAgentService> _createAgent;
    private readonly Agent.Services.SqliteA2ATaskStore _store;
    private readonly Action<string>? _log;

    public TestStudioA2AHandler(
        IHostedAgentService hosted,
        Func<string, IAgentService> createAgent,
        Agent.Services.SqliteA2ATaskStore store,
        Action<string>? log = null)
    {
        _hosted = hosted;
        _createAgent = createAgent;
        _store = store;
        _log = log;
    }

    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken ct)
    {
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        string key = "a2a-" + context.ContextId;

        // ★ 必须先 Submit：任务没建出来就写 StartWork/Artifact，SDK 会认为
        //   "handler 没产生任何响应事件"（实测报错就是这句），后续事件全被丢。
        await updater.SubmitAsync(null, ct).ConfigureAwait(false);

        // 锁与任务绑定：清理陈旧锁时才能判断"这把锁对应的任务是不是已经结束了"。
        await _store.BindLockTaskAsync(context.ContextId, context.TaskId, ct).ConfigureAwait(false);

        try
        {
            IAgentService agent;
            try
            {
                // ★★★ 顺序不能反：TryBeginActive 内部是 TryGetValue + CAS，
                //   **实例必须已经在登记表里**才谈得上抢占。先抢后建 ⇒ 恒返回 false，
                //   表现为每个任务都 REJECTED 且没有日志（这个坑在手写实现里已经踩过一次）。
                agent = _createAgent(key);
            }
            catch (Exception ex)
            {
                await updater.FailAsync(Text("创建 Agent 失败：" + ex.Message), null, ct).ConfigureAwait(false);
                return;
            }

            if (!_hosted.TryBeginActive(key))
            {
                await updater.RejectAsync(Text("这个 contextId 已有一条任务在跑"), null, ct).ConfigureAwait(false);
                return;
            }

            // ★ 跨进程租约：进程内 TryBeginActive 管不到"同数据根跑两个宿主"的情况
            //   （调试/双开/服务+控制台），同一个会话会被两边同时跑、产出两份互相覆盖的历史。
            if (!await _store.TryAcquireLockAsync(context.ContextId, ct).ConfigureAwait(false))
            {
                _hosted.SetActive(key, false);
                await updater.RejectAsync(Text("这个 contextId 已被另一个宿主实例占用"), null, ct).ConfigureAwait(false);
                return;
            }

            // 心跳续租：TTL 3 分钟，60 秒续一次。持有者崩溃后最多 3 分钟别人就能接管。
            //
            // ★★★ 2026-12-05（P1）：旧写法 `_ = _store.RenewLockAsync(...)` 有两个洞 ——
            //   ① 外层 try/catch 抓不到异步异常（它只捕获同步抛出的），失败变未观察异常；
            //   ② 返回的 false（锁已被另一实例接管）被丢弃 —— 那是"你已经不是持有者"的唯一信号。
            //   两者叠加的结果：租约静默失效、两个实例同时写同一 contextId，日志里没有任何痕迹。
            async Task RenewLeaseAsync()
            {
                try
                {
                    if (!await _store.RenewLockAsync(context.ContextId).ConfigureAwait(false))
                        SafeLog($"[A2A] 租约已失效（context {context.ContextId}）：已被另一实例接管");
                }
                catch (Exception ex)
                {
                    SafeLog($"[A2A] 租约续租异常（TTL 仍会兜底）：{ex.Message}");
                }
            }

            using var heartbeat = new Timer(_ => _ = RenewLeaseAsync(), null,
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));

            await updater.StartWorkAsync(null, null, ct).ConfigureAwait(false);

            // chunk 回调是**同步 Action**，而 AddArtifactAsync 是异步的。
            // 直接在回调里 fire-and-forget 会让多个 chunk 的写入顺序失控（实测过 SSE 乱序），
            // 所以走一条 channel，由单独的泵按序写出。
            var chunks = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

            Task pump = Task.Run(async () =>
            {
                await foreach (string chunk in chunks.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    if (string.IsNullOrEmpty(chunk)) continue;
                    // 位置参数：AddArtifactAsync(parts, artifactId, name, <第三string>, append, lastChunk, metadata, ct)
                    // 第三个 string 在 SDK 里不是 mediaType（命名参数会 CS1739），按位置传 null 即可。
                    await updater.AddArtifactAsync(
                        [Part.FromText(chunk)],
                        "reply",
                        "reply",
                        null,
                        true,
                        false,
                        null,
                        CancellationToken.None).ConfigureAwait(false);

                    // 事件落盘（诊断/中断后回看用）。官方 resubscribe 不回放历史，
                    // 所以这张表的价值是"宿主崩溃后还能看到中断前产出了什么"。
                    await _store.AppendEventAsync(context.TaskId, "artifact", chunk,
                        ct: CancellationToken.None).ConfigureAwait(false);
                }
            }, CancellationToken.None);

            try
            {
                await agent.SendStreamingAsync(context.UserText, chunk => chunks.Writer.TryWrite(chunk), ct: ct)
                    .ConfigureAwait(false);

                chunks.Writer.TryComplete();
                await pump.ConfigureAwait(false);
                await updater.CompleteAsync(null, null, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                chunks.Writer.TryComplete();
                try { await pump.ConfigureAwait(false); } catch { }
                await updater.CancelAsync(null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                chunks.Writer.TryComplete();
                try { await pump.ConfigureAwait(false); } catch { }
                await updater.FailAsync(Text(ex.Message), null, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            await _store.ReleaseLockAsync(context.ContextId, CancellationToken.None).ConfigureAwait(false);
            _hosted.SetActive(key, false);
            try { _log?.Invoke($"[A2A] 任务 {context.TaskId} 结束（context {context.ContextId}）"); } catch { }
        }
    }

    /// <summary>
    /// 取消：框架在 <c>tasks/cancel</c> 时会取消传给 <see cref="ExecuteAsync"/> 的 ct，
    /// 运行体自己收口（catch OperationCanceledException → CancelAsync 状态）。
    /// 这里只记一笔日志 —— 再主动做什么会与框架的状态机打架。
    /// </summary>
    public Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken ct)
    {
        try { _log?.Invoke($"[A2A] 收到取消请求：任务 {context.TaskId}"); } catch { }
        return Task.CompletedTask;
    }

    private void SafeLog(string message)
    {
        try { _log?.Invoke(message); } catch { /* 日志失败不能影响任务 */ }
    }

    private static Message Text(string text) => new()
    {
        MessageId = "msg-" + Guid.NewGuid().ToString("N")[..12],
        Role = Role.Agent,
        Parts = [Part.FromText(text)],
    };
}
