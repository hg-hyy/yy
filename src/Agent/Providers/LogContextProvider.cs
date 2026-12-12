using Agent.Services;
using Agent.Tools;
using Core.Models;
using Microsoft.Agents.AI;
using Core.Services;
using System;
using System.Collections.Generic;
using System.Text;

namespace Agent.Providers;

/// <summary>
/// 按需注入最近日志内容，触发关键词：错误、日志、失败、异常等。
///
/// ★ 2026-10-31 改造要点：这是**唯一**一个"内容天然会变"的上下文来源，
///   以前对它做指纹去重（key = 最后一条时间戳|总数）根本不可能命中 ——
///   agent 每调一次工具就写一条日志，指纹必变，于是每次触发都全量重注入。
///   现在改成**游标增量**：只发上次之后新产生的日志。
/// </summary>
public sealed class LogContextProvider : OnDemandContextProvider
{
    /// <summary>首次注入（会话里还没有"已注入游标"）时给几行。</summary>
    private const int MaxLogLines = 3;

    /// <summary>增量注入时，一次最多带几行新日志（防止一轮工具循环刷出上百行）。</summary>
    private const int MaxFreshLogLines = 12;

    private const int MaxCharsPerLog = 200;

    /// <summary>会话状态键：已注入到第几条 / 那条的时间戳（用于检测日志被清空或滚动截断）。</summary>
    private const string CursorCountKey = "log_cursor_count";
    private const string CursorStampKey = "log_cursor_stamp";

    protected override string[][] TriggerGroups => IntentLexicon.Groups(IntentLexicon.CtxLogs);

    /// <summary>一次增量注入的选行结果。</summary>
    internal readonly record struct LogSlice(
        List<LogModel> Fresh,
        bool CursorValid,
        bool Truncated);

    /// <summary>
    /// 纯函数：根据游标算出"这次真正该发的若干行"。
    ///
    /// 游标 = (上次注入时日志总数, 那时最后一条的时间戳)。
    /// 之所以要校验时间戳：<c>LogService</c> 到 5000 条会从**头部**裁掉，
    /// 此时下标全部前移，光看计数会以为"没新日志" ⇒ 静默漏报错误。
    /// 对不上就退回"看尾部 firstBatch 行"的全量模式 —— 宁可多给，不可漏错。
    /// </summary>
    internal static LogSlice SelectFresh(
        IReadOnlyList<LogModel> logs,
        int lastCount,
        string? lastStamp,
        int firstBatch,
        int maxFresh)
    {
        if (logs is null || logs.Count == 0)
            return new LogSlice([], false, false);

        bool cursorValid = lastCount > 0
                           && lastCount <= logs.Count
                           && string.Equals(logs[lastCount - 1].Timestamp, lastStamp, StringComparison.Ordinal);

        List<LogModel> fresh;
        if (cursorValid)
        {
            fresh = new List<LogModel>();
            for (int i = lastCount; i < logs.Count; i++) fresh.Add(logs[i]);
            if (fresh.Count == 0)
                return new LogSlice(fresh, true, false);   // 没有新日志：这次不该付钱
        }
        else
        {
            int start = Math.Max(0, logs.Count - Math.Max(1, firstBatch));
            fresh = new List<LogModel>();
            for (int i = start; i < logs.Count; i++) fresh.Add(logs[i]);
        }

        bool truncated = fresh.Count > maxFresh;
        if (truncated)
        {
            // 一轮里刷太多就只带 maxFresh 条，但**错误优先**保留（诊断靠它）
            var picked = new List<LogModel>(maxFresh);
            foreach (var l in fresh)
                if (l.LogType == LogType.Error) picked.Add(l);
            foreach (var l in fresh)
                if (l.LogType == LogType.Warning && picked.Count < maxFresh) picked.Add(l);
            foreach (var l in fresh)
                if (l.LogType != LogType.Error && l.LogType != LogType.Warning && picked.Count < maxFresh) picked.Add(l);

            if (picked.Count > maxFresh) picked = picked.GetRange(0, maxFresh);
            picked.Sort((a, b) => string.CompareOrdinal(a.Timestamp, b.Timestamp));
            fresh = picked;
        }

        return new LogSlice(fresh, cursorValid, truncated);
    }

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        if (!IsTriggered(ExtractUserText(context)))
            return ValueTask.FromResult(new AIContext());

        var logs = LogService.Instance.Logs;
        if (logs.Count == 0)
            return ValueTask.FromResult(new AIContext());

        int lastCount = int.TryParse(SessionInjectionTracker.Get(context.Session, CursorCountKey), out var lc) ? lc : 0;
        string? lastStamp = SessionInjectionTracker.Get(context.Session, CursorStampKey);

        var slice = SelectFresh(logs, lastCount, lastStamp, MaxLogLines, MaxFreshLogLines);
        if (slice.Fresh.Count == 0)
            return ValueTask.FromResult(new AIContext());

        // 推进游标：以"本轮看到的最后一条"为准（含因截断没发出去的那些），
        // 否则下一轮会把它们当新日志再发一遍，等于没省。
        SessionInjectionTracker.Set(context.Session, CursorCountKey, logs.Count.ToString());
        SessionInjectionTracker.Set(context.Session, CursorStampKey, logs[^1].Timestamp);

        var sb = new StringBuilder(slice.CursorValid ? $"[新增日志 {slice.Fresh.Count} 条]\n" : "[最近日志]\n");
        if (slice.Truncated)
            sb.Append($"（另有更多新日志未全部列出，已按错误优先取 {MaxFreshLogLines} 条）\n");

        foreach (var log in slice.Fresh)
        {
            var msg = log.Message?.Length > MaxCharsPerLog
                ? log.Message[..MaxCharsPerLog] + "…"
                : log.Message ?? "";
            sb.AppendLine(
                $"[{log.Timestamp}][{log.LogType}][{log.StepName}] {msg}");
        }

        sb.Append(
            $"[统计] 总:{logs.Count} " +
            $"错误:{LogService.Instance.ErrorCount} " +
            $"警告:{LogService.Instance.WarningCount}");

        return ValueTask.FromResult(new AIContext
        {
            Instructions = sb.ToString().TrimEnd()
        });
    }
}
