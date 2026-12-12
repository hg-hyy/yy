using System.Collections.Concurrent;
using Core.Interfaces;
using Core.Models;
using WeComBot.Protocol;

namespace WeComBot.Gateway;

/// <summary>
/// 企微里的工具审批（2026-12-10，P3）：发模板卡片 → 等人点按钮 → 返回结果。
///
/// <para><b>为什么必须做</b>：没有审批通道时，需要审批的工具会被 fail-closed 静默拒绝，
/// 表现是"模型说了一堆、却什么都没做"。而在 IM 里更不能放开自动批准 —— 群里任何人都能让它
/// 删文件、跑命令。</para>
///
/// <para><b>上下文从哪来</b>：<see cref="ToolApprovalPrompt"/> 只有工具名/内容，没有"发给谁"。
/// 审批发生在 agent 执行中途，而 <c>aibot_respond_msg</c> 必须复用**原消息回调的 req_id**。
/// 所以用 <see cref="AsyncLocal{T}"/> 把"当前正在处理哪条消息"带进去 —— agent 的审批中间件
/// 是在同一条调用链上同步问的，AsyncLocal 能正确传递（换成全局字段会在多会话并发时串话）。</para>
///
/// <para><b>fail-closed 的四种结局分开记</b>（见 <see cref="ToolApprovalOutcome"/>）：
/// 拒绝 / 超时 / 没有通道 / 取消，混成一个 false 会把"没接上"当成"用户不批"。</para>
/// </summary>
public sealed class WeComApprovalBroker : IToolApprovalBroker
{
    /// <summary>当前正在处理的消息（每条消息一个，并发会话互不影响）。</summary>
    private static readonly AsyncLocal<ApprovalContext?> Current = new();

    private readonly IFrameSender _sender;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pending = new(StringComparer.Ordinal);

    public WeComApprovalBroker(IFrameSender sender, Action<string>? log = null)
    {
        _sender = sender;
        _log = log;
    }

    /// <summary>一次消息处理的上文：回复用哪个 req_id、发给谁、哪个会话。</summary>
    public sealed record ApprovalContext(string ReqId, string? ChatId, string UserId, string SessionKey);

    /// <summary>当前等待中的审批数（诊断用）。</summary>
    public int PendingCount => _pending.Count;

    public ToolApprovalOutcome LastOutcome { get; private set; } = ToolApprovalOutcome.NoChannel;

    /// <summary>网关在处理一条消息前调用（设置上下文）。</summary>
    public static void EnterContext(ApprovalContext context) => Current.Value = context;

    /// <summary>处理完调用（清上下文，避免串到下一条）。</summary>
    public static void ExitContext() => Current.Value = null;

    public bool Ask(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
        // 审批中间件走同步路径；这里阻塞等按钮，超时由 AskAsync 内部处理。
        => AskAsync(prompt, timeoutSeconds, ct).GetAwaiter().GetResult();

    public async Task<bool> AskAsync(
        ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
    {
        var context = Current.Value;
        if (context is null)
        {
            // 没有上下文 = 不是从消息处理进来的（比如 CLI 直调）。这不算用户的决定。
            LastOutcome = ToolApprovalOutcome.NoChannel;
            _log?.Invoke($"审批无通道（{prompt.ToolName}）—— 不是从 IM 消息进来的调用");
            return false;
        }

        var taskId = NewTaskId();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[taskId] = completion;

        try
        {
            var sent = await _sender.SendAsync(BuildCard(context.ReqId, taskId, prompt), ct);
            if (!sent)
            {
                LastOutcome = ToolApprovalOutcome.NoChannel;
                _log?.Invoke($"审批卡片发送失败（{prompt.ToolName}）：连接已断");
                return false;
            }

            _log?.Invoke($"等待审批 {prompt.ToolName}（task_id={taskId}，{timeoutSeconds}s 超时）");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));

            using var registration = timeoutCts.Token.Register(() => completion.TrySetCanceled());

            try
            {
                var approved = await completion.Task;
                LastOutcome = approved ? ToolApprovalOutcome.Approved : ToolApprovalOutcome.Denied;
                _log?.Invoke($"审批{(approved ? "通过" : "拒绝")} {prompt.ToolName}");
                return approved;
            }
            catch (OperationCanceledException)
            {
                LastOutcome = ct.IsCancellationRequested
                    ? ToolApprovalOutcome.Cancelled
                    : ToolApprovalOutcome.Timeout;

                _log?.Invoke(LastOutcome == ToolApprovalOutcome.Timeout
                    ? $"审批超时 {prompt.ToolName}（{timeoutSeconds}s 没人点）"
                    : $"审批取消 {prompt.ToolName}");

                return false;
            }
        }
        finally
        {
            _pending.TryRemove(taskId, out _);
        }
    }

    /// <summary>
    /// 连接收到事件帧时调。返回 true 表示"这次点击匹配到了一个等待中的审批"。
    /// <para>匹配不到是正常情况（用户点了很早以前的卡片）—— 只记日志，不报错。</para>
    /// </summary>
    public bool HandleCardEvent(AibotFrame frame)
    {
        var ev = CardEvent.TryParse(frame);
        if (ev is null) return false;

        if (!_pending.TryGetValue(ev.TaskId, out var completion))
        {
            _log?.Invoke($"卡片点击未匹配（task_id={ev.TaskId}，可能已超时或已处理）");
            return false;
        }

        // ★ 2026-12-11：点完按钮必须更新卡片，否则那张"允许/拒绝"卡片会一直
        //   可点击地留在聊天里。官方要求 5 秒内用**事件回调的 req_id** 发
        //   aibot_respond_update_msg；这里同步等它发出（本地 WebSocket 写入很快，
        //   且必须在窗口内），失败只记日志 —— 审批结果已经决定了，不能被发帧失败推翻。
        if (!string.IsNullOrWhiteSpace(frame.ReqId))
        {
            try
            {
                var decision = ev.IsApprove ? "已允许" : "已拒绝";
                using var updateCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var sent = _sender.SendAsync(
                    AibotFrames.UpdateApprovalCard(frame.ReqId, ev.TaskId, decision), updateCts.Token)
                    .GetAwaiter().GetResult();
                if (!sent) _log?.Invoke($"审批卡片更新失败（{ev.TaskId}）：连接已断，卡片可能仍可点击");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"审批卡片更新失败（{ev.TaskId}）：{ex.Message}");
            }
        }
        else
        {
            _log?.Invoke($"审批卡片更新跳过（{ev.TaskId}）：事件帧没有 req_id");
        }

        // 只认"允许"，其它 key 一律按拒绝（fail-closed）
        completion.TrySetResult(ev.IsApprove);
        return true;
    }

    private static string NewTaskId() => $"yy{Guid.NewGuid():N}"[..34];

    /// <summary>把审批提示翻译成卡片（标题=工具名，正文=命令行/参数，附风险提示）。</summary>
    private static string BuildCard(string reqId, string taskId, ToolApprovalPrompt prompt)
    {
        var desc = string.IsNullOrWhiteSpace(prompt.Content)
            ? prompt.Headline
            : Truncate(prompt.Content, 200);

        var details = new List<(string, string)> { ("工具", prompt.ToolName) };
        if (prompt.IsCommand) details.Add(("类型", "本机命令"));

        return AibotFrames.ApprovalCard(
            reqId: reqId,
            taskId: taskId,
            title: prompt.Headline,
            desc: desc,
            details: details,
            warnText: string.IsNullOrWhiteSpace(prompt.Warning) ? null : prompt.Warning);
    }

    private static string Truncate(string text, int max)
    {
        var oneLine = text.Replace("\r", " ").Replace("\n", " ");
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }
}
