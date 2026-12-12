using System;
using Core.Services;
using Core.Helpers;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Core.Models;

namespace Agent.Services;

/// <summary>
/// ★★★ 2026-11-15 P2：工具审批的**统一通道**。
///
/// <para>v1 的审批是 <c>AgentService.ShowApprovalDialog</c> 里一句
/// <c>Application.Current.Dispatcher.Invoke(...)</c>，调用方必须「沾着」主 Agent 的
/// UI <c>SynchronizationContext</c>：<c>StartSubAgent</c> 因此不敢用 <c>Task.Run</c>，
/// 并行扇出 / 多路审批一旦开起来，多个模态框会同时弹、互相遮蔽。</para>
///
/// <para>P2 把它改成一条对调用线程无假设的通道：
/// ① <b>全局串行闸门</b> —— 同一时刻只允许一个审批弹窗，其余按序排队（并行扇出的前提）；
/// ② <b>任意线程可发起</b> —— 封送逻辑只认 <c>Application.Current.Dispatcher</c>，
///    不依赖调用方的 SynchronizationContext，所以子 Agent 可以跑在线程池里；
/// ③ <b>可取消</b> —— 用户点「停止」时，还在排队等审批的委派立刻按拒绝退出，不挂死；
/// ④ <b>fail-closed</b> —— 无 Application / 展示委托抛异常 / 被取消，一律返回 false。</para>
///
/// <para>可注入 <c>show</c> 与 <c>marshal</c> 两个委托：产品用默认的 MessageBoxEx + UI 封送，
/// 单测与离线 harness 传纯函数即可，不必起 WPF Dispatcher。</para>
/// </summary>
public sealed class AgentApprovalChannel
{
    /// <summary>进程级唯一闸门：不同 AgentService（主 / 多个子）共享同一把锁。</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static int _waiting;
    /// <summary>当前排队 + 正在展示的审批数（UI 提示用，允许近似值）。</summary>
    public static int PendingCount => Volatile.Read(ref _waiting);

    private readonly Func<ToolApprovalPrompt, bool> _show;
    private readonly Func<Func<bool>, bool> _marshal;

    private readonly Func<ToolApprovalPrompt, int, CancellationToken, Task<bool>> _showAsync;

    public AgentApprovalChannel(
        Func<ToolApprovalPrompt, bool>? show = null,
        Func<Func<bool>, bool>? marshal = null,
        Func<ToolApprovalPrompt, int, CancellationToken, Task<bool>>? showAsync = null)
    {
        _show = show ?? DefaultShow;
        _marshal = marshal ?? MarshalToUi;

        // 异步路径同样有界：超时由弹窗自己的倒计时关闭，超时一律拒绝
        //
        // ★ 2026-11-29：只注入了**同步**出口时（单测 / 无 WPF 的 harness），异步路径必须复用
        //   同一套 show+marshal，不能悄悄回落到真实的 MessageBoxEx —— 那种环境里
        //   Application.Current 为 null，ShowToolApprovalAsync 一律 false，
        //   表现为"并发审批全被拒绝"（看起来像闸门坏了，实际是走错了实现）。
        _showAsync = showAsync
            ?? ((prompt, _, ct) => Task.Run(() => _marshal(() => _show(prompt)), ct));
    }

    /// <summary>
    /// ★ 2026-11-21：把审批交给宿主提供的出口（Web 走 SSE + 回调 POST）。
    ///
    /// <para>两个关键点：<b>marshal 直通</b>（不碰 <c>Application.Current.Dispatcher</c>，
    /// 否则在没有 WPF 的宿主里直接 fail-closed）、<b>超时值只从调用方来</b>
    /// （<c>ToolApprovalPolicy.TimeoutSeconds</c>，与桌面同一份配置）。</para>
    /// </summary>
    public AgentApprovalChannel(Core.Interfaces.IToolApprovalBroker broker)
        : this(
              show: prompt => broker.Ask(prompt, ToolApprovalPolicy.TimeoutSeconds),
              marshal: run => run(),
              // ★★★ 2026-12-05（P1）：Task.Run 隔离是**必须的**，与上面 144 行注释同一口径。
              //   broker.Ask 是同步等待（InlineApprovalBroker 的同步入口），若在 UI 线程上执行，
              //   卡片要靠 Dispatcher.BeginInvoke 投递、而消息泵正被它自己阻塞 ⇒ 卡片永远不显示，
              //   一路等到超时按拒绝。旧实现这里直接 broker.AskAsync(...)，没有隔离。
              showAsync: (prompt, _, ct) => Task.Run(
                  () => broker.Ask(prompt, ToolApprovalPolicy.TimeoutSeconds, ct), ct))
    {
        Broker = broker;
    }

    /// <summary>宿主注入的审批出口（默认 MessageBox 通道为 null）。</summary>
    public Core.Interfaces.IToolApprovalBroker? Broker { get; }

    /// <summary>
    /// 同步请求一次审批。返回 true = 用户点了「允许执行」。
    /// <para>保持同步签名是为了不改 MAF 的 UseToolApproval 中间件与既有审批循环；
    /// 「不阻塞 UI 线程」由 <see cref="MarshalToUi"/> 的封送 + Prism 模态自身的消息循环保证。</para>
    /// </summary>
    public bool Request(ToolApprovalPrompt prompt, CancellationToken ct = default)
    {
        if (prompt == null) return false;

        bool entered = false;
        Interlocked.Increment(ref _waiting);
        try
        {
            try
            {
                Gate.Wait(ct);
                entered = true;
            }
            catch (OperationCanceledException)
            {
                return false;   // 排队期间被取消 = 拒绝，不放行
            }

            if (ct.IsCancellationRequested) return false;
            try
            {
                return _marshal(() => _show(prompt));
            }
            catch (Exception)
            {
                // 弹窗服务未初始化 / 跨线程失败 / 用户关掉窗口：一律按拒绝处理
                return false;
            }
        }
        finally
        {
            if (entered) Gate.Release();
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>异步版本：排队用 await，不占线程池线程。供后续并行扇出使用。</summary>
    public async Task<bool> RequestAsync(ToolApprovalPrompt prompt, CancellationToken ct = default)
    {
        if (prompt == null) return false;

        bool entered = false;
        Interlocked.Increment(ref _waiting);
        try
        {
            try
            {
                await Gate.WaitAsync(ct).ConfigureAwait(false);
                entered = true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            if (ct.IsCancellationRequested) return false;
            try
            {
                // 展示本身仍是同步模态；用 Task.Run 把它挪出调用线程，
                // 由 marshal 内部的 Dispatcher.Invoke 负责切回 UI 线程。
                // ★ 2026-11-19：改用有界展示。旧实现 Task.Run(_marshal(_show)) 会让弹窗无限等，
                //   而审批闸门被它占着、后续审批全部排队。超时由弹窗倒计时关闭，
                //   拿不到「明确允许」就是拒绝（fail-closed）。
                return await _showAsync(prompt, Core.Models.ToolApprovalPolicy.TimeoutSeconds, ct)
                                 .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }
        finally
        {
            if (entered) Gate.Release();
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>
    /// 默认封送：认 Dispatcher 不认 SynchronizationContext。
    /// <para>从 UI 线程调用直接执行；从线程池线程调用由 Dispatcher.Invoke 排队到 UI 线程。
    /// 这正是 <c>StartSubAgent</c> 现在可以安全 Task.Run 的原因。</para>
    /// </summary>
    /// <summary>没有注入审批出口时的兜底：fail-closed，并留下可查的日志。</summary>
    private static bool DefaultShow(ToolApprovalPrompt prompt)
    {
        Log.Error($"[审批] 未注入审批通道，按拒绝处理：{prompt.ToolName}");
        return false;
    }

    private static bool MarshalToUi(Func<bool> show) => UiThread.Run(show);
}
