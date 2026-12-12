using Core.Services;
using System.Diagnostics;
using System.Text;
using Core.Interfaces;
using Core.Models;

namespace Agent.Eval;

/// <summary>
/// 把"真实 Agent"适配成 <see cref="EvalRunner"/> 的执行体（2026-11-29）。
///
/// <para><b>解决什么</b>：<see cref="EvalRunner"/> 的执行体一直是注入的——
/// 离线回算（从会话日志反推）已经能跑，但"主动跑一轮并记录轨迹"这条链没有实现，
/// 于是"升级前后对比"只能靠历史日志碰运气。这里补上最后一段。</para>
///
/// <para><b>为什么不在本类里建 Agent</b>：建 Agent 需要模型/工具/技能/审批的完整装配
/// （<c>AgentFactory</c>），而白名单、配额、单流保护都跟宿主相关。让调用方传一个
/// <b>已建好</b>的实例，评测才能与线上跑在同一套装配上——否则测的是另一个产品。</para>
///
/// <para><b>★ 已知局限（不假装）</b>：</para>
/// <list type="bullet">
/// <item><c>Rounds</c> 是"工具调用次数"的近似（框架没把轮次单独暴露给调用方）。</item>
/// <item>真跑需要可用的模型端点；CI 里没有凭据时应该用离线回算，而不是让评测挂在网络上。</item>
/// </list>
/// </summary>
public static class LiveEvalExecutor
{
    /// <summary>单条用例上限：一条卡住的用例不该把整轮评测拖死。</summary>
    public static TimeSpan PerCaseTimeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// 生成执行体。<paramref name="agentProvider"/> 每次调用返回**当前**实例
    /// （评测跨多次运行，期间 Agent 可能被重建）。
    /// </summary>
    public static Func<EvalCase, int, CancellationToken, Task<EvalTrace>> Create(
        Func<IAgentService> agentProvider, ILogService? log = null)
    {
        if (agentProvider is null) throw new ArgumentNullException(nameof(agentProvider));

        return async (evalCase, run, ct) =>
        {
            var trace = new EvalTrace { Prompt = evalCase.Prompt };
            var sw = Stopwatch.StartNew();

            try
            {
                var agent = agentProvider()
                            ?? throw new InvalidOperationException("Agent 尚未初始化，无法跑 live 评测");

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(PerCaseTimeout);

                var text = new StringBuilder();

                await agent.SendStreamingAsync(
                    evalCase.Prompt,
                    chunk => text.Append(chunk),
                    // 只在 Call 阶段记工具名：Result 阶段同名会重复计入，成功率判定会被放大
                    onToolCall: t =>
                    {
                        if (t.Phase != AgentToolCallPhase.Call || string.IsNullOrWhiteSpace(t.ToolName)) return;

                        trace.CalledTools.Add(t.ToolName);
                        // 2026-11-30：参数也要留（Tool Call Accuracy / F1 / 参数正确性都靠它）。
                        // ★ 参数已脱敏：敏感值变成 ******，所以指标里"参数不符"有可能是脱敏导致的，
                        //   报告需要看 Detail 而不是直接判模型错。
                        trace.Calls ??= [];
                        trace.Calls.Add(new EvalToolCall
                        {
                            Name = t.ToolName,
                            CallId = t.CallId,
                            Args = t.Args is null
                                ? null
                                : t.Args.ToDictionary(kv => kv.Key, kv => kv.Value ?? "",
                                    StringComparer.OrdinalIgnoreCase),
                        });
                    },
                    ct: cts.Token).ConfigureAwait(false);

                trace.FinalAnswer = text.ToString();
                trace.UserTurns = [evalCase.Prompt];
                trace.Answered = text.Length > 0;
                // 轮次用工具调用次数近似（框架未把轮次单独暴露）
                trace.Rounds = Math.Max(1, trace.CalledTools.Count);
                trace.InputTokens = agent.LastPromptTokens;
                trace.OutputTokens = agent.LastCompletionTokens;
            }
            catch (OperationCanceledException)
            {
                trace.Error = $"超时或取消（上限 {PerCaseTimeout.TotalSeconds:F0}s）";
            }
            catch (Exception ex)
            {
                trace.Error = ex.Message;
            }
            finally
            {
                trace.ElapsedMs = sw.ElapsedMilliseconds;
            }

            log?.AddLog("Eval",
                $"[live] {evalCase.Id} #{run}: tools={trace.CalledTools.Count}, answered={trace.Answered}, " +
                $"{trace.ElapsedMs}ms{(trace.Error is null ? "" : "，错误：" + trace.Error)}", "step");

            return trace;
        };
    }
}
