using System.Collections.Concurrent;
using Agent.Services;
using Core.Interfaces;
using Core.Models;

namespace Agent.Web;

/// <summary>
/// 推给前端的一条审批请求（2026-11-21）。
///
/// <para>字段与桌面弹窗一一对应（工具名 / 一句话说明 / 内容 / 风险提示 / 语言标签），
/// 前端照着渲染成卡片即可，不需要自己猜"这是什么工具"。</para>
/// </summary>
public sealed record WebApprovalRequest(
    string Id,
    string ToolName,
    string Headline,
    string Content,
    bool IsCommand,
    string Language,
    string Warning,
    int TimeoutSeconds);

/// <summary>
/// Web 侧的工具审批出口：把审批变成「SSE 推一条请求 → 前端 POST 回调 → 放行/拒绝」。
///
/// <para><b>为什么每个会话一个 broker</b>：审批必须回到"发起这次对话的那个人"。
/// 一个进程共享一个 broker，会让 A 的命令弹到 B 的浏览器上 —— 这与
/// <c>AgentService</c> 按会话隔离是同一个理由。</para>
///
/// <para><b>四种结局分开记</b>（<see cref="ToolApprovalOutcome"/>）：
/// 只有 <see cref="ToolApprovalOutcome.Approved"/> 放行；<c>NoChannel</c>（前端没连上）
/// 与 <c>Timeout</c>（没人回答）**不是用户的拒绝**，日志里要分开写。</para>
/// </summary>
public sealed class WebApprovalBroker : IToolApprovalBroker
{
    private sealed class Pending
    {
        public required TaskCompletionSource<bool> Tcs { get; init; }
        public volatile bool Cancelled;

        /// <summary>用户点「拒绝」时填的理由（2026-11-22）。方案打回要靠它告诉模型"哪里不对"，
        /// 没意见的打回等于让模型重掷骰子。</summary>
        public volatile string? Feedback;
    }

    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly Action<ToolApprovalOutcome, WebApprovalRequest?, string>? _log;

    private readonly object _sinkLock = new();
    private Action<WebApprovalRequest>? _sink;

    private int _lastOutcome = (int)ToolApprovalOutcome.NoChannel;

    /// <param name="sessionKey">所属会话（日志用）。</param>
    /// <param name="log">可选的落日志委托：(结局, 请求, 说明)。</param>
    public WebApprovalBroker(string sessionKey, Action<ToolApprovalOutcome, WebApprovalRequest?, string>? log = null)
    {
        SessionKey = sessionKey;
        _log = log;
    }

    public string SessionKey { get; }

    public ToolApprovalOutcome LastOutcome => (ToolApprovalOutcome)Volatile.Read(ref _lastOutcome);

    public int PendingCount => _pending.Count;

    /// <summary>当前挂着的审批（前端断线重连后可拉一次，避免"看不见就永远不批"）。</summary>
    public IReadOnlyList<WebApprovalRequest> ListPending() => _requests.Values.ToList();

    private readonly ConcurrentDictionary<string, WebApprovalRequest> _requests = new(StringComparer.Ordinal);

    /// <summary>
    /// 挂上/摘掉"往哪条 SSE 流推"。一次请求一条流，所以由宿主在请求开始/结束时设/清。
    /// <para>为 null 时 <see cref="AskAsync"/> 立刻按 <c>NoChannel</c> 拒绝 —— 不能挂在这儿等，
    /// 那会变成"静默停住"（不报错、不超时，看起来像还在思考）。</para>
    /// </summary>
    public void AttachSink(Action<WebApprovalRequest>? sink)
    {
        lock (_sinkLock) _sink = sink;
    }

    /// <summary>
    /// 审批**结算**通知（2026-11-29）：推给正在跑的流，让多页面同时打开时其它页面知道
    /// "这条已经有人处理了"，而不必重新拉 <c>GET /v1/approvals</c>。
    ///
    /// <para>与 <see cref="AttachSink"/> 分开：那个只传"待审批请求"，语义单一；
    /// 硬塞进同一个 Action 会让流端必须靠字段猜"这是请求还是通知"。</para>
    /// </summary>
    public void AttachNoticeSink(Action<string, bool>? sink)
    {
        lock (_sinkLock) _noticeSink = sink;
    }

    private Action<string, bool>? _noticeSink;

    /// <summary>结算后广播。<b>失败静默</b>：通知是锦上添花，不能反过来影响审批本身。</summary>
    private void NotifyResolved(string id, bool approved)
    {
        try
        {
            Action<string, bool>? sink;
            lock (_sinkLock) sink = _noticeSink;
            sink?.Invoke(id, approved);
        }
        catch
        {
            // 流已断开 / channel 已关闭：忽略
        }
    }

    /// <summary>前端回调：批准/拒绝。返回 false ＝ 这条审批已超时/已答复/不存在。</summary>
    public bool Resolve(string id, bool approved) => Resolve(id, approved, null, out _);

    /// <summary>
    /// 前端回调（带结局与打回意见，2026-11-22）。
    /// <para><paramref name="outcome"/> 让调用方分清"人点了拒绝"与"没有通道/超时" ——
    /// 方案审核必须按 <c>Human</c> 落盘才叫"人工审核过"，混淆会让审计失真。</para>
    /// </summary>
    public bool Resolve(string id, bool approved, string? feedback, out ToolApprovalOutcome outcome)
    {
        outcome = ToolApprovalOutcome.Denied;
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (!_pending.TryRemove(id, out var pending)) return false;

        _requests.TryRemove(id, out _);
        pending.Feedback = string.IsNullOrWhiteSpace(feedback) ? null : feedback.Trim();
        pending.Tcs.TrySetResult(approved);
        outcome = approved ? ToolApprovalOutcome.Approved : ToolApprovalOutcome.Denied;

        // ★ 结算广播：多页面打开时，其它页面靠它同步"已经处理过"，不必等下一次轮询
        NotifyResolved(id, approved);
        return true;
    }

    /// <summary>
    /// 连接断开时收尾：全部按"取消"结束（不是"用户拒绝"）。
    /// <para>不这么做的话，断线那一刻正挂着的审批要一直占着审批闸门到超时，
    /// 同一进程里其它会话的审批全被堵在后面。</para>
    /// </summary>
    public void CancelAll()
    {
        foreach (var id in _pending.Keys.ToList())
        {
            if (!_pending.TryRemove(id, out var pending)) continue;
            _requests.TryRemove(id, out _);
            pending.Cancelled = true;
            pending.Tcs.TrySetResult(false);
        }
    }

    public bool Ask(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
        => AskAsync(prompt, timeoutSeconds, ct).GetAwaiter().GetResult();

    public async Task<bool> AskAsync(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
        => (await AskDetailedAsync(prompt, timeoutSeconds, ct).ConfigureAwait(false)).Approved;

    /// <summary>
    /// 与 <see cref="AskAsync"/> 相同，但把**结局与打回意见**一起返回（2026-11-22）。
    ///
    /// <para>方案审核必须知道"是人点了打回"还是"根本没人看到"：前者要按 <c>Human</c> 记录
    /// 并带着意见重写，后者只能按无人值守超时放行并标 Review。只拿一个 bool 分不出来，
    /// 读 <see cref="LastOutcome"/> 又有并发覆盖风险（同一 broker 可能连续问两次）。</para>
    /// </summary>
    public async Task<(bool Approved, ToolApprovalOutcome Outcome, string? Feedback)> AskDetailedAsync(
        ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
    {
        if (prompt is null) return (false, ToolApprovalOutcome.NoChannel, null);

        Action<WebApprovalRequest>? sink;
        lock (_sinkLock) sink = _sink;

        if (sink is null)
        {
            var noChannel = SetOutcome(ToolApprovalOutcome.NoChannel, null,
                $"会话 {SessionKey}：没有可用的审批通道（非流式请求或前端未连接），工具 {prompt.ToolName} 未获批准");
            return (false, noChannel, null);
        }

        // 下限 1s：允许几乎立刻超时的配置（单测与无人值守场景都要能用）
        var timeout = Math.Clamp(timeoutSeconds, 1, ToolApprovalPolicy.MaxTimeoutSeconds);

        var id = Guid.NewGuid().ToString("N")[..10];
        var request = new WebApprovalRequest(
            id,
            prompt.ToolName,
            prompt.Headline,
            Truncate(prompt.Content),
            prompt.IsCommand,
            prompt.Language,
            prompt.Warning,
            timeout);

        var pending = new Pending { Tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        _pending[id] = pending;
        _requests[id] = request;

        try
        {
            sink(request);
        }
        catch (Exception ex)
        {
            _pending.TryRemove(id, out _);
            _requests.TryRemove(id, out _);
            var failed = SetOutcome(ToolApprovalOutcome.NoChannel, request, $"推送审批失败：{ex.Message}");
            return (false, failed, null);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var delay = Task.Delay(TimeSpan.FromSeconds(timeout), timeoutCts.Token);
            var finished = await Task.WhenAny(pending.Tcs.Task, delay).ConfigureAwait(false);

            if (finished == pending.Tcs.Task)
            {
                var approved = pending.Tcs.Task.Result;
                if (pending.Cancelled)
                {
                    var cancelled = SetOutcome(ToolApprovalOutcome.Cancelled, request, "连接断开，审批按取消处理");
                    return (false, cancelled, pending.Feedback);
                }

                var outcome = SetOutcome(approved ? ToolApprovalOutcome.Approved : ToolApprovalOutcome.Denied, request,
                    approved ? "用户批准" : "用户拒绝" + (pending.Feedback is { } f ? $"（意见：{f}）" : ""));
                return (approved, outcome, pending.Feedback);
            }

            if (ct.IsCancellationRequested)
            {
                var cancelled = SetOutcome(ToolApprovalOutcome.Cancelled, request, "调用被取消");
                return (false, cancelled, null);
            }

            var timedOut = SetOutcome(ToolApprovalOutcome.Timeout, request, $"{timeout}s 内无人答复，按拒绝处理");
            return (false, timedOut, null);
        }
        finally
        {
            timeoutCts.Cancel();      // 收掉未完成的 Delay，别留计时器
            _pending.TryRemove(id, out _);
            _requests.TryRemove(id, out _);
        }
    }

    private ToolApprovalOutcome SetOutcome(ToolApprovalOutcome outcome, WebApprovalRequest? request, string message)
    {
        Interlocked.Exchange(ref _lastOutcome, (int)outcome);

        if (_log is not null)
        {
            try { _log(outcome, request, message); } catch { /* 日志失败不能影响审批结果 */ }
        }

        return outcome;
    }

    /// <summary>参数预览上限与桌面弹窗一致（完整参数在工具调用日志里，不靠界面取证）。</summary>
    private static string Truncate(string? content)
        => string.IsNullOrEmpty(content) ? "" : AgentService.TruncateForApproval(content);
}
