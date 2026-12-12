using System.Windows.Threading;
using Core.Enums;
using Core.Interfaces;
using Core.Models;

namespace LogModule.Services;

/// <summary>
/// 内联审批 broker（2026-11-29）：把工具审批做成<b>会话流里的一张卡片</b>，
/// 就地点「允许/拒绝」，而不是弹出模态框打断整个窗口。
///
/// <para><b>线程模型（关键）</b>：<see cref="AgentApprovalChannel"/> 用本 broker 时
/// marshal 是直通的，<see cref="Ask"/> 会在 Agent 的<b>后台线程</b>上被同步调用并阻塞。
/// 所以这里必须：① 用 <c>Dispatcher.BeginInvoke</c> 把卡片推给 UI（不阻塞 UI）；
/// ② 用 <see cref="ManualResetEventSlim"/> 在后台线程等用户点击；
/// ③ 超时 / 取消 / 界面不在，一律<b>拒绝</b>（fail-closed，绝不默认放行）。</para>
///
/// <para>同一个 <see cref="Ask"/> 只允许一张卡片在等；并发请求按到达顺序串行
/// （AgentApprovalChannel 外层已有全局闸门，这里再兜一层）。</para>
/// </summary>
public sealed class InlineApprovalBroker : IToolApprovalBroker
{
    private readonly Dispatcher _dispatcher;
    private readonly Action<ChatItem, Action<bool>> _publish;
    private readonly Func<string, ChatItem?> _resolve;
    private readonly object _lock = new();

    private ToolApprovalOutcome _lastOutcome = ToolApprovalOutcome.NoChannel;

    /// <summary>
    /// </summary>
    /// <param name="dispatcher">UI 线程 Dispatcher（推卡片用）。</param>
    /// <param name="publish">把卡片加入会话流，并回传"用户点了"的回调接线方式。</param>
    /// <param name="resolve">按问题文本找到已存在的卡片（用于超时后置灰），可为 null。</param>
    public InlineApprovalBroker(
        Dispatcher dispatcher,
        Action<ChatItem, Action<bool>> publish,
        Func<string, ChatItem?>? resolve = null)
    {
        _dispatcher = dispatcher;
        _publish = publish;
        _resolve = resolve ?? (_ => null);
    }

    public ToolApprovalOutcome LastOutcome
    {
        get { lock (_lock) return _lastOutcome; }
    }

    /// <summary>
    /// 同步入口。**只能在非 UI 线程调用**（后台 worker / 测试 harness）。
    /// UI 线程请走 <see cref="AskAsync"/> —— 同步等待会阻塞消息泵，卡片永远显示不出来。
    /// </summary>
    public bool Ask(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
        => AskCoreAsync(prompt, timeoutSeconds, ct).GetAwaiter().GetResult();

    public Task<bool> AskAsync(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
        => AskCoreAsync(prompt, timeoutSeconds, ct);

    private async Task<bool> AskCoreAsync(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct)
    {
        if (prompt == null) return Deny(ToolApprovalOutcome.Denied);

        // 取消已发生 / 无 UI：直接拒绝（fail-closed）
        if (ct.IsCancellationRequested) return Deny(ToolApprovalOutcome.Cancelled);
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return Deny(ToolApprovalOutcome.NoChannel);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var card = new ChatItem
        {
            Role = "System",
            IsApproval = true,
            ApprovalToolName = prompt.ToolName,
            ApprovalContent = prompt.Content,
            ApprovalWarning = prompt.Warning,
            Content = "",
        };

        void Decide(bool allow)
        {
            // 只认第一次：超时/取消之后的迟到点击会被 TrySetResult 挡掉
            // （旧实现是 Interlocked 标志 + ManualResetEventSlim，取消路径还会 Set 到已 Dispose 的句柄）。
            if (!tcs.TrySetResult(allow)) return;
            MarkResolved(card, allow ? "✓ 已允许" : "✗ 已拒绝");
        }

        // ① 推卡片到 UI（BeginInvoke：不阻塞当前线程）
        try
        {
            _dispatcher.BeginInvoke(new Action(() => _publish(card, Decide)));
        }
        catch
        {
            return Deny(ToolApprovalOutcome.NoChannel);
        }

        // ② 真异步等待：用户点击 / 超时 / 取消，三者取先到。
        //    ★ 2026-12-05：旧实现用 ManualResetEventSlim 轮询同步阻塞调用线程，
        //    在 UI 线程上会卡住消息泵 ⇒ BeginInvoke 的卡片永不显示 ⇒ 必然超时拒绝。
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var delay = Task.Delay(Math.Max(1, timeoutSeconds) * 1000, timeoutCts.Token);
            var finished = await Task.WhenAny(tcs.Task, delay).ConfigureAwait(false);

            if (finished == tcs.Task)
            {
                bool allow = tcs.Task.Result;
                lock (_lock) _lastOutcome = allow ? ToolApprovalOutcome.Approved : ToolApprovalOutcome.Denied;
                return allow;
            }

            // 先占位再置灰：否则迟到的点击会把"已超时"覆盖成"已允许"
            tcs.TrySetResult(false);

            if (ct.IsCancellationRequested)
            {
                // ★ 取消路径也必须置灰：旧实现直接 return，卡片按钮看起来仍可点，
                //   点了却毫无反应（用户只会认为"审批坏了"）。
                MarkResolved(card, "⏹ 已取消（按拒绝处理）");
                return Deny(ToolApprovalOutcome.Cancelled);
            }

            MarkResolved(card, "⏱ 已超时（按拒绝处理）");
            return Deny(ToolApprovalOutcome.Timeout);
        }
        finally
        {
            timeoutCts.Cancel();   // 收掉未完成的 Delay，别留计时器
        }
    }

    private bool Deny(ToolApprovalOutcome outcome)
    {
        lock (_lock) _lastOutcome = outcome;
        return false;
    }

    /// <summary>把卡片标成"已结束"（禁用按钮），在 UI 线程执行。</summary>
    private void MarkResolved(ChatItem card, string note)
    {
        try
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                card.ApprovalResolved = true;
                if (!string.IsNullOrEmpty(note)) card.Content = note;
            }));
        }
        catch { }
    }
}
