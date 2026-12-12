using Core.Events;
using Prism.Events;
using Spectre.Console;

namespace AgentHost.Tui;

/// <summary>
/// 把 Agent 的事件接到 TUI 输出（2026-12-10：子代理进度 + 后台通知）。
///
/// <para><b>为什么不放进 TuiStatus</b>：<c>TuiStatus</c> 是**每回合新建一个**，
/// 而后台作业在本回合结束之后才跑完——放进去就永远收不到。桥接器在 RunAsync 开头
/// 订阅、退出时退订，生命周期是整个会话；输出时再看 <c>TuiStatus.Active</c> 决定
/// 走状态行还是直接写一行。</para>
///
/// <para><b>为什么 Progress 只在回合中显示</b>：<c>SubAgentProgressEvent</c> 没有
/// SessionId（Web 端因此干脆不发 STARTED）。TUI 是单进程单会话，但空闲时收到进度
/// 说明是残留或别的实例，宁可丢掉。完成事件带 SessionId，按会话精确过滤。</para>
///
/// <para><b>为什么要有自己的锁</b>：事件从后台线程发来，<c>AnsiConsole</c> 不是线程安全的；
/// 回合中 <c>TuiStatus.EmitMarkup</c> 有自己的锁，但回合外直接写时没人保护。</para>
/// </summary>
internal sealed class TuiNoticeBridge : IDisposable
{
    private readonly IEventAggregator? _ea;
    private readonly Func<string> _sessionKey;
    private readonly object _gate = new();
    private readonly SubscriptionToken?[] _tokens = new SubscriptionToken?[3];
    private bool _disposed;

    public TuiNoticeBridge(IEventAggregator? ea, Func<string> sessionKey)
    {
        _ea = ea;
        _sessionKey = sessionKey;
        if (ea is null) return;

        _tokens[0] = ea.GetEvent<SubAgentProgressEvent>().Subscribe(OnProgress);
        _tokens[1] = ea.GetEvent<SubAgentTaskCompletedEvent>().Subscribe(OnSubAgentCompleted);
        _tokens[2] = ea.GetEvent<BackgroundJobCompletedEvent>().Subscribe(OnBackgroundCompleted);
    }

    /// <summary>子代理步进：<c>4/20 步 · GenerateTestPlan</c>。</summary>
    public static string FormatProgress(string agentKey, string taskId, int steps, int maxTurns, string? tool)
    {
        var who = Clip(agentKey, 24);
        var suffix = string.IsNullOrWhiteSpace(tool) ? "" : $" · {Markup.Escape(Clip(tool, 32))}";
        return $"    🤝 [aqua]{Markup.Escape(who)}[/] [grey]{steps}/{maxTurns} 步{suffix}[/]";
    }

    /// <summary>异步委派完成/失败。同步委派不 NotifyOnFinish，结果已当工具返回值交回。</summary>
    public static string FormatSubAgentCompleted(
        string agentKey, string agentName, string state, string? result, double elapsed, bool notifyOnFinish)
    {
        var ok = state.Equals("Completed", StringComparison.OrdinalIgnoreCase)
                 || state.Equals("Success", StringComparison.OrdinalIgnoreCase);
        var mark = ok ? "[green]✓[/]" : "[red]✗[/]";
        var color = ok ? "green" : "red";
        var name = Markup.Escape(Clip(string.IsNullOrWhiteSpace(agentName) ? agentKey : agentName, 32));
        var hint = notifyOnFinish ? "[grey]（结果已交给主 Agent）[/]" : "";
        var tail = string.IsNullOrWhiteSpace(result) ? "" : $" [grey]{Markup.Escape(Clip(result, 60))}[/]";
        return $"    🤝 {mark} [{color}]{name}[/] [grey]{state} · {elapsed:0.0}s[/] {hint}{tail}";
    }

    /// <summary>后台作业结束：本轮早已结束、没有等待方，必须主动打出来。</summary>
    public static string FormatBackgroundCompleted(
        string kind, string title, string state, string summary, double elapsed)
    {
        var ok = state.Equals("Completed", StringComparison.OrdinalIgnoreCase)
                 || state.Equals("Success", StringComparison.OrdinalIgnoreCase);
        var mark = ok ? "[green]✓[/]" : "[yellow]![/]";
        var label = Markup.Escape(Clip(string.IsNullOrWhiteSpace(title) ? kind : title, 40));
        var detail = Markup.Escape(Clip(summary ?? "", 80));
        return $"    🔔 {mark} [bold]{label}[/] [grey]{Markup.Escape(state)} · {elapsed:0.0}s[/]"
             + (detail.Length > 0 ? $" [grey]{detail}[/]" : "");
    }

    private void OnProgress((string AgentKey, string TaskId, int Steps, int MaxTurns, string? Tool) e)
    {
        // 无 SessionId：只在确实有回合在跑时显示
        if (TuiStatus.Active is null) return;
        Emit(FormatProgress(e.AgentKey, e.TaskId, e.Steps, e.MaxTurns, e.Tool));
    }

    private void OnSubAgentCompleted((string TaskId, string? SessionId, string AgentKey, string AgentName,
        Core.Models.SubAgentTaskState State, string? Result, double ElapsedSeconds, bool NotifyOnFinish) e)
    {
        if (!IsCurrent(e.SessionId)) return;
        Emit(FormatSubAgentCompleted(e.AgentKey, e.AgentName, e.State.ToString(), e.Result,
                 e.ElapsedSeconds, e.NotifyOnFinish));
    }

    private void OnBackgroundCompleted((string JobId, string? SessionId, string Kind, string Title,
        string State, string Summary, string? ResultPath, double ElapsedSeconds) e)
    {
        if (!IsCurrent(e.SessionId)) return;
        Emit(FormatBackgroundCompleted(e.Kind, e.Title, e.State, e.Summary, e.ElapsedSeconds));
    }

    private bool IsCurrent(string? sid) =>
        string.IsNullOrEmpty(sid) || string.Equals(sid, _sessionKey(), StringComparison.Ordinal);

    private void Emit(string markup)
    {
        lock (_gate)
        {
            var status = TuiStatus.Active;
            if (status is not null)
            {
                status.EmitMarkup(markup);
                return;
            }

            // 回合外：没有状态行在画，可以直接写
            AnsiConsole.MarkupLine(markup);
        }
    }

    private static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    public void Dispose()
    {
        if (_disposed || _ea is null) return;
        _disposed = true;

        _ea.GetEvent<SubAgentProgressEvent>().Unsubscribe(_tokens[0]!);
        _ea.GetEvent<SubAgentTaskCompletedEvent>().Unsubscribe(_tokens[1]!);
        _ea.GetEvent<BackgroundJobCompletedEvent>().Unsubscribe(_tokens[2]!);
    }
}
