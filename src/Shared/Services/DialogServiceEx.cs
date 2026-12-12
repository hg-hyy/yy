using Core.Enums;
using Core.Interfaces;
using Core.Models;

namespace Shared.Services;

public class DialogServiceEx : IDialogServiceEx
{
    private readonly IDialogService _dialogService;

    public DialogServiceEx(IDialogService dialogService)
    {
        _dialogService = dialogService;
    }

    /// <summary>
    /// 工具审批：走专用的 <c>ToolApprovalDialog</c>（结构化布局），
    /// 而不是通用确认框 —— 审批内容有层级（哪个工具 / 执行什么 / 什么风险），
    /// 塞进一段纯文本既难读也不好看。
    /// </summary>
    public bool ShowToolApproval(ToolApprovalPrompt prompt)
    {
        bool result = false;

        // ★★ 2026-11-19：**把超时交给弹窗自己**。
        //   本方法是同步模态（ShowDialog 挡住调用线程），外面套超时永远跑不到 ——
        //   唯一能关掉弹窗的是弹窗的倒计时。到点它 RequestClose，ShowDialog 自然返回，
        //   这里拿到的 Result 不是 Yes ⇒ false（fail-closed）。
        var param = new DialogParameters
        {
            { "prompt", prompt ?? new ToolApprovalPrompt() },
            { "TimeoutSec", ToolApprovalPolicy.TimeoutSeconds },
        };

        _dialogService.ShowDialog("ToolApprovalDialog", param, r =>
        {
            bool timedOut = r.Parameters.ContainsKey("timedOut")
                            && r.Parameters.GetValue<bool>("timedOut");

            result = !timedOut && (r.Result == ButtonResult.Yes || r.Result == ButtonResult.OK);
        });

        return result;
    }

    /// <summary>
    /// ★ 2026-11-19：工具审批的**有界**版本，与 <see cref="ShowAskUserAsync"/> 同构。
    ///
    /// <para><b>为什么不能复用同步实现</b>：同步版是 <c>ShowDialog</c> 直接挡住调用线程，
    /// 「超时」这件事根本没有机会被判断；外面套 <c>WhenAny</c> 也没用 —— 线程已经钉死在
    /// 模态消息循环里了。<b>唯一能关掉弹窗的是弹窗自己</b>，所以超时要交给 VM 的倒计时。</para>
    ///
    /// <para><b>超时 fail-closed</b>：返回 false（= 拒绝）。无人处理时放行等于"没人同意也能执行"。</para>
    /// </summary>
    public Task<bool> ShowToolApprovalAsync(ToolApprovalPrompt prompt, int timeoutSec, CancellationToken ct = default)
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher is null)
            return Task.FromResult(false);      // 无 UI（后台 / harness）→ fail-closed

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // ★ BeginInvoke 而不是 Invoke：Invoke 会把调用线程钉在这里等模态关闭，
        //   那样调用方的超时逻辑永远不会执行（AskUser 那条踩过同样的坑）。
        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                var param = new DialogParameters
                {
                    { "prompt", prompt ?? new ToolApprovalPrompt() },
                    { "TimeoutSec", timeoutSec },
                };

                _dialogService.ShowDialog("ToolApprovalDialog", param, r =>
                {
                    bool timedOut = r.Parameters.ContainsKey("timedOut")
                                    && r.Parameters.GetValue<bool>("timedOut");

                    // 超时一律拒绝；只有明确 Yes/OK 才放行
                    tcs.TrySetResult(!timedOut
                                     && (r.Result == ButtonResult.Yes || r.Result == ButtonResult.OK));
                });
            }
            catch
            {
                // 弹窗起不来 = 没有通道 ⇒ 拒绝（绝不在这里继续等）
                tcs.TrySetResult(false);
            }
        }));

        // 调用方取消（用户点停止 / 子 Agent 被中止）也要立刻收敛，别让闸门被占着
        if (ct.CanBeCanceled)
        {
            ct.Register(() => tcs.TrySetResult(false));
        }

        return tcs.Task;
    }

    /// <summary>
    /// ★ 2026-11-14：Agent 向用户提问。answer 参数：确定=用户输入；取消=不传（null）。
    /// </summary>
    public string? ShowAskUser(AgentAskUserPrompt prompt)
    {
        string? answer = null;

        var param = new DialogParameters
        {
            { "prompt", prompt ?? new AgentAskUserPrompt() }
        };

        _dialogService.ShowDialog("AskUserDialog", param, r =>
        {
            if (r.Parameters.ContainsKey("answer"))
                answer = r.Parameters.GetValue<string>("answer");
        });

        return answer;
    }

    /// <summary>
    /// 提问的**有界**版本（2026-11-18，无人值守 L2 第 2 项）。
    ///
    /// <para>为什么不复用同步实现：同步实现是 <c>ShowDialog</c> 直接挡住调用线程，
    /// 超时逻辑没有机会执行。这里用 <c>BeginInvoke</c> 把弹窗排到 UI 线程，调用方拿到 Task 先返回，
    /// 由**弹窗自己**在倒计时结束时关闭（只有窗口知道怎么关），超时由 <see cref="AskUserPolicy"/> 判定。</para>
    ///
    /// <para>没有 UI（headless / 门禁）返回 null，由策略按"没有通道"处理。</para>
    /// </summary>
    public Task<AskUserReply?> ShowAskUserAsync(AgentAskUserPrompt prompt, int timeoutSec, CancellationToken ct = default)
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher is null)
            return Task.FromResult<AskUserReply?>(null);

        var tcs = new TaskCompletionSource<AskUserReply?>(TaskCreationOptions.RunContinuationsAsynchronously);

        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                var param = new DialogParameters
                {
                    { "prompt", prompt ?? new AgentAskUserPrompt() },
                    { "TimeoutSec", timeoutSec },
                };

                _dialogService.ShowDialog("AskUserDialog", param, r =>
                {
                    bool timedOut = r.Parameters.ContainsKey("timedOut")
                                    && r.Parameters.GetValue<bool>("timedOut");

                    string? answer = r.Parameters.ContainsKey("answer")
                        ? r.Parameters.GetValue<string>("answer")
                        : null;

                    tcs.TrySetResult(new AskUserReply(answer, timedOut));
                });
            }
            catch
            {
                // 弹窗起不来 = 没有通道；让策略按"无人"处理，绝不在这里继续等
                tcs.TrySetResult(null);
            }
        }));

        return tcs.Task;
    }

    public bool ShowConfirmAsync(string title, string message, MessageBoxType type, bool mode)
    {
        //var tcs = new TaskCompletionSource<bool>();
        bool result = false;

        // 图标不再拼进文本：CustomDialog 按 type 渲染左侧彩色图标徽章
        // （旧实现把 emoji 前置到消息里，正文又被整体染色，长 JSON 很难看）
        var param = new DialogParameters
    {
        { "title", title },
        { "message", message },
        { "type", type },
        { "mode", mode }
    };

        _dialogService.ShowDialog("CustomDialog", param, r =>
        {
            if (r.Result == ButtonResult.Yes || r.Result == ButtonResult.OK)
                result = true;
            else
                result = false;
        });

        return result;
    }
}
