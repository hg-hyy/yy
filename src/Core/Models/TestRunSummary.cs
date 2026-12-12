// ─────────────────────────────────────────────────────────────────────────────
// TestRunSummary —— 一次测试执行的"结果快照"(2026-11-15)
//
// 为什么要有它:`RunSelectedTestCases` 过去只回"已指令系统切换并准备执行用例",
// `GetExecutionStatus` 只回"运行中/空闲".模型既不知道跑完了没,也不知道哪条挂了,
// 只能反复轮询或干脆编一个结论.
//
// 现在执行结束时 VM 会算一份快照塞进 TestBridgeProvider,工具侧只读这份快照.
// ★ 它是**不可变快照**:运行中也要能描述(此时只有 StartedAt/Total),
//   免得调用方为了"还在跑"再造一个分支.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Linq;

namespace Core.Models;

/// <summary>
/// 一条失败用例的明细（2026-11-19）。
/// <para>为什么要单独建模而不是拼字符串：聊天面板要展示、工具返回要给模型、
/// 报告要落盘，三处口径必须一致。拼字符串就会出现"面板说步骤 2、报告说步骤 3"。</para>
/// </summary>
public sealed record FailedItemDetail(
    string CaseName,
    int StepNumber,
    string StepAction,
    string Expected,
    string Actual,
    string FailureCode,
    string Screenshot);

public sealed record TestRunSummary(
    bool Running,
    bool Cancelled,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    int Total,
    int Passed,
    int Failed,
    int Skipped,
    int SkipSteps,
    IReadOnlyList<string> FailedItems,
    // ★ 2026-11-18(L2 第 3 项):运行中已完成条数.没有它,"还在跑"只能报总条数,
    //   模型无法判断"是卡住了还是刚开始",只能反复查或干脆重发.
    int Completed = 0,
    // ★ 2026-11-19:失败明细(哪条、第几步、期望/实际/失败码/截图).
    //   默认 null 是为了让旧调用点(RunningSnapshot 等)一行不改;
    //   Describe() 里对 null 走"只有名字"的旧文案.
    IReadOnlyList<FailedItemDetail>? FailedDetails = null)
{
    /// <summary>还没跑完时的快照(开始时间 + 总数 + 已完成数).</summary>
    public static TestRunSummary RunningSnapshot(DateTimeOffset startedAt, int total, int completed = 0)
        => new(true, false, startedAt, null, total, 0, 0, 0, 0, Array.Empty<string>(), completed);

    /// <summary>取"从开始到现在"的耗时(运行中取当前时刻).</summary>
    public TimeSpan Elapsed
        => (EndedAt ?? DateTimeOffset.Now) - StartedAt;

    /// <summary>
    /// 给模型看的一段话.**必须包含失败用例名**——只说"失败 1 条"等于让它再问一次.
    /// </summary>
    public string Describe()
    {
        if (Running)
        {
            var progress = Completed > 0
                ? $"进度 {Completed}/{Total}"
                : $"本次共 {Total} 条用例";

            // ★ 措辞同时服务两件事：给出进度（判断该等还是该查），并明确禁止重发
            //   （重发会造成重复副作用，而模型只会照字面执行）。
            return $"测试仍在运行：已等待 {Elapsed.TotalSeconds:F0} 秒，{progress}。"
                   + "可以用 GetExecutionStatus 再查；不要重复启动，也不要在没有结果时下结论。";
        }

        var head = Cancelled
            ? $"测试被中止（已执行 {Elapsed.TotalSeconds:F0} 秒）"
            : $"测试执行完成（耗时 {Elapsed.TotalSeconds:F0} 秒）";

        var counts = $"共 {Total} 条 ｜ 通过 {Passed} ｜ 失败 {Failed}"
                     + (Skipped > 0 ? $" ｜ 含跳过 {Skipped}（跳过 {SkipSteps} 步，不计通过）" : "");

        if (FailedItems.Count == 0)
            return $"{head}：{counts}。";

        var names = string.Join("、", FailedItems.Take(10));
        var more = FailedItems.Count > 10 ? $" 等 {FailedItems.Count} 条" : "";
        var head2 = $"{head}：{counts}。失败用例：{names}{more}。";

        // ★ 2026-11-19:有明细就把"第几步/期望/实际"带上。
        //   只给名字,模型还得再问一次"怎么失败的";一条一句,最多 5 条,避免把上下文挤满。
        if (FailedDetails is { Count: > 0 })
        {
            var sb = new System.Text.StringBuilder(head2);
            foreach (var d in FailedDetails.Take(5))
            {
                sb.Append($"\n- {d.CaseName}：步骤 {d.StepNumber} {Clip(d.StepAction, 30)}"
                          + $"，期望「{Clip(d.Expected, 30)}」，实际「{Clip(d.Actual, 50)}」");
                if (!string.IsNullOrWhiteSpace(d.FailureCode) && d.FailureCode != "None")
                    sb.Append($"（{d.FailureCode}）");
            }
            if (FailedDetails.Count > 5) sb.Append($"\n…另有 {FailedDetails.Count - 5} 条，见报告与日志面板。");
            return sb.ToString();
        }

        return head2;

        static string Clip(string? s, int max)
        {
            if (string.IsNullOrWhiteSpace(s)) return "—";
            s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return s.Length <= max ? s : s[..max] + "…";
        }
    }
}
