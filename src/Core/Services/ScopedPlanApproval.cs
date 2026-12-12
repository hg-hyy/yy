using Core.Models;

namespace Core.Services;

/// <summary>一次方案审核请求（桌面与 Web 共用的形状）。</summary>
/// <param name="Title">标题，例如"测试方案审核"。</param>
/// <param name="Content">要审的正文（方案 Markdown）。实现方自己决定预览长度。</param>
/// <param name="TimeoutSeconds">等待人工的上限（来自 <see cref="PlanApprovalPolicy"/>，实现方不要另发明）。</param>
public sealed record PlanApprovalAsk(string Title, string Content, int TimeoutSeconds);

/// <summary>
/// 方案审核通道（2026-11-22）。
///
/// <para><b>为什么需要这层</b>：方案生成的"人工签字段口"原先只接了 WPF 模态框
/// （<c>Application.Current.Dispatcher</c> + <c>IDialogService.ShowDialog("ApprovalView")</c>）。
/// 无 UI 宿主里 <c>Application.Current</c> 为 null ⇒ 通道不存在 ⇒ 按"无人值守"超时放行，
/// 于是 **Web 上生成的方案永远没人真的看过**，却在方案头标着 Review。</para>
///
/// <para>这一层把"问人"抽象出来：桌面不设作用域（照旧走弹窗），Web 在每轮对话里
/// 立作用域接 SSE 审批卡片。</para>
/// </summary>
public interface IPlanApprovalChannel
{
    /// <summary>
    /// 问人。返回 null ＝ **没有可用通道**（前端没连上 / 非流式请求 / 被取消），
    /// 由 <see cref="PlanApprovalPolicy"/> 按无人值守语义处理 —— 绝不能在这里伪造成"人拒绝了"。
    /// </summary>
    Task<HumanDecision?> AskAsync(PlanApprovalAsk ask, CancellationToken ct = default);
}

/// <summary>
/// 会话级方案审核通道（AsyncLocal）。与 <see cref="ScopedAppContext"/> / <see cref="ScopedWorkspace"/> 同构：
/// 不设作用域时行为完全不变（桌面照旧弹 WPF 框）。
/// </summary>
public static class ScopedPlanApproval
{
    private static readonly AsyncLocal<IPlanApprovalChannel?> Scoped = new();

    /// <summary>当前会话的审核通道；null ＝ 走调用方原来的路径（WPF 弹窗）。</summary>
    public static IPlanApprovalChannel? Current => Scoped.Value;

    public static IDisposable Use(IPlanApprovalChannel? channel)
    {
        var previous = Scoped.Value;
        Scoped.Value = channel;
        return new ScopeToken(previous);
    }

    private sealed class ScopeToken(IPlanApprovalChannel? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Scoped.Value = previous;
        }
    }
}
