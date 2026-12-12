using Core.Models;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 注入用户**最近一次选中**的日志条目（2026-11-19 复活）。
///
/// <para><b>它之前为什么是死的</b>：类写好了、也注册进了 <c>contextProviders</c>，
/// 但 <c>SetSelectedLog</c> 全仓没有调用方 —— <c>AlwaysInject</c> 永远为假，
/// 于是每轮注入空。功能（"选中一条日志再问 AI"）看起来存在，实际只有把文本
/// 粘进输入框这一条路。</para>
///
/// <para><b>现在怎么喂</b>：`LogPanelViewModel.SetSelectedLogs` 发
/// <c>LogSelectionChangedEvent</c>，<c>AgentFactory</c> 转给这里。
/// ★ **一次性**：注入后立刻清空（<see cref="Interlocked.Exchange"/>），
/// 否则用户十轮之后问别的事，还背着半小时前那条日志。</para>
///
/// <para><b>为什么最多 5 条</b>：多选常见于"这几条一起看"，但日志正文可能很长；
/// 5 条足够覆盖一个失败上下文，再多就把窗口挤给无关行了。</para>
/// </summary>
public sealed class SelectedLogContextProvider : OnDemandContextProvider
{
    /// <summary>一次最多注入几条（多选时取最后选中的 5 条）。</summary>
    public const int MaxLogs = 5;

    private volatile LogModel[] _selected = [];

    /// <summary>单条（兼容旧调用）。</summary>
    public void SetSelectedLog(LogModel? log)
        => _selected = log is null ? [] : [log];

    /// <summary>多选：只保留最后 <see cref="MaxLogs"/> 条（用户多选时通常看的是最后那几条）。</summary>
    public void SetSelectedLogs(IEnumerable<LogModel>? logs)
    {
        var list = logs?.Where(l => l is not null).ToList() ?? [];
        _selected = list.Count <= MaxLogs ? [.. list] : [.. list.Skip(list.Count - MaxLogs)];
    }

    /// <summary>清空（用户取消选中时可调；现在由"注入即清"覆盖）。</summary>
    public void Clear() => _selected = [];

    protected override bool AlwaysInject => _selected.Length > 0;

    protected override string[][] TriggerGroups => [];

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var instructions = TakePendingInstructions();
        return ValueTask.FromResult(instructions is null ? new AIContext() : new AIContext { Instructions = instructions });
    }

    /// <summary>
    /// 取走并清空待注入的选中日志（没有则返回 null）。
    /// <para>抽出来是为了可测：`ProvideAIContextAsync` 是 protected，
    /// 而这段逻辑的错法（不清空 / 清空太早 / 漏字段）都不是编译期能发现的。</para>
    /// </summary>
    internal string? TakePendingInstructions()
    {
        // 一次性：取走即清空。日志是"这一问的背景"，不是长期记忆。
        var logs = Interlocked.Exchange(ref _selected, []);
        if (logs.Length == 0) return null;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine(logs.Length == 1 ? "[用户提问的具体日志]" : $"[用户选中的 {logs.Length} 条日志]");

        foreach (var log in logs)
        {
            // ★ Timestamp 是**字符串**（HH:mm:ss.fff），给它套日期格式说明符会被静默忽略；
            //   要完整日期用 CreatedAt。
            sb.AppendLine($"- 时间: {log.CreatedAt:yyyy-MM-dd HH:mm:ss}（{log.Timestamp}）");
            sb.AppendLine($"  类型: {log.LogType}｜来源: {log.StepName} → {log.MethodName}:{log.LineNumber}");
            sb.AppendLine($"  内容: {log.Message}");
        }

        sb.AppendLine("（这些是用户主动选中的行；回答时请对着它们说，不要泛泛复述整份日志。）");

        return sb.ToString();
    }
}
