using System;
using System.Diagnostics;
using System.Text;
using Core.Interfaces;

namespace Agent.Eval;

/// <summary>
/// 回放题执行器（2026-12-11，第 5 项）：把历史失败重跑一遍，看现在能不能做成。
///
/// <para><b>判据为什么不比 expected 答案</b>：台账里大量失败是"卡住了/停下来了/空回复"——
/// 那次根本没有标准答案可比。对这类失败，唯一诚实的判据是"这次重跑能不能给出回答且不报错"，
/// 正好是 <see cref="EvalRunner.Check"/> 的前两条。要比答案就得先有 Outcome 字段和标准结论，
/// 而那又会引入 LLM judge 的不确定性与成本——先做能可靠判定的部分。</para>
///
/// <para><b>执行体为什么注入</b>：与 <see cref="LiveEvalExecutor"/> 同口径——真实执行需要完整
/// Agent 装配（模型/工具/审批），评测不该自己建一个"另一个产品"。注入也让测试能用假执行体
/// 钉住判定逻辑，不依赖网络。</para>
/// </summary>
public sealed class ReplayRunner
{
    /// <summary>单题超时上限。</summary>
    public static TimeSpan PerCaseTimeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>执行体：题面 + 运行序号 → 轨迹。</summary>
    public delegate Task<EvalTrace> Execute(ReplayCase replayCase, int runIndex, CancellationToken ct);

    private readonly Execute _execute;

    public ReplayRunner(Execute execute)
        => _execute = execute ?? throw new ArgumentNullException(nameof(execute));

    /// <summary>把 LiveEvalExecutor 适配成回放执行体（题面就是 prompt）。</summary>
    public static ReplayRunner ForLive(Func<IAgentService> agentProvider, ILogService? log = null)
    {
        var live = LiveEvalExecutor.Create(agentProvider, log);
        return new ReplayRunner((rc, run, ct) => live(
            new EvalCase { Id = rc.Id, Prompt = rc.Prompt }, run, ct));
    }

    /// <summary>重跑一批题，返回结果（顺序与输入一致）。</summary>
    public async Task<List<ReplayResult>> RunAsync(
        IReadOnlyList<ReplayCase> cases, CancellationToken ct = default,
        Action<string>? log = null)
    {
        var results = new List<ReplayResult>();
        foreach (var c in cases)
        {
            ct.ThrowIfCancellationRequested();
            if (c.Paused)
            {
                results.Add(new ReplayResult { Id = c.Id, Passed = false, Reason = "已停跑（paused）" });
                continue;
            }

            var sw = Stopwatch.StartNew();
            var result = new ReplayResult { Id = c.Id };
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(PerCaseTimeout);
                var trace = await _execute(c, 0, timeoutCts.Token).ConfigureAwait(false)
                            ?? new EvalTrace { Error = "执行体返回 null" };

                // 与 live 评测同判据：先崩/空回复，再断言（回放题没有 mustCall）。
                var failure = EvalRunner.Check(ToEvalCase(c), trace);
                result.Passed = failure is null;
                result.Reason = failure ?? "通过";
            }
            catch (OperationCanceledException)
            {
                result.Passed = false;
                result.Reason = $"超时或取消（上限 {PerCaseTimeout.TotalSeconds:F0}s）";
            }
            catch (Exception ex)
            {
                result.Passed = false;
                result.Reason = ex.Message;
            }
            finally
            {
                result.ElapsedMs = sw.ElapsedMilliseconds;
            }
            log?.Invoke($"[replay] {c.Id}: {(result.Passed ? "通过" : "失败")} · {result.Reason}");
            results.Add(result);
        }
        return results;
    }

    /// <summary>回放题转评测用例（只为复用 Check 的前两条判据；断言为空）。</summary>
    internal static EvalCase ToEvalCase(ReplayCase rc)
        => new() { Id = rc.Id, Prompt = rc.Prompt };

    /// <summary>把结果格式化成人读报告。</summary>
    public static string FormatReport(IReadOnlyList<ReplayCase> cases, IReadOnlyList<ReplayResult> results)
    {
        if (cases.Count == 0) return "没有回放题。先让派发失败几次，或手动往 eval/replays 放题。";

        var byId = results.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var passed = results.Count(r => r.Passed);
        var sb = new StringBuilder();
        sb.AppendLine($"回放评测：{passed}/{results.Count} 通过。");

        foreach (var c in cases)
        {
            if (!byId.TryGetValue(c.Id, out var r)) continue;
            sb.AppendLine($"  {(r.Passed ? "✓" : "✗")} {c.Id} [{c.Cause}] "
                + (r.Passed ? "" : r.Reason)
                + (string.IsNullOrWhiteSpace(c.Prompt) ? "" : $" · {Trim(c.Prompt, 50)}"));
        }
        return sb.ToString().TrimEnd();
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
