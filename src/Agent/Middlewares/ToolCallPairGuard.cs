using Microsoft.Extensions.AI;
using System.Linq;

namespace Agent.Middlewares;

/// <summary>一次配对校验/修复的审计结果（给日志与测试看）。</summary>
public sealed class ToolCallPairAudit
{
    /// <summary>有 tool_result 却找不到对应 tool_call（压缩把调用那条消息删了）。</summary>
    public int OrphanResults { get; internal set; }

    /// <summary>历史中间的 tool_call 没有结果（压缩把结果那条删了）。</summary>
    public int DanglingCalls { get; internal set; }

    /// <summary>内容被删空而整条移除的消息数。</summary>
    public int RemovedMessages { get; internal set; }

    /// <summary>没有 CallId、无法配对的内容数（一律原样保留，不猜）。</summary>
    public int Unauditable { get; internal set; }

    public bool HasRepairs => OrphanResults + DanglingCalls + RemovedMessages > 0;

    public override string ToString() =>
        $"孤儿结果 {OrphanResults} / 悬空调用 {DanglingCalls} / 移除空消息 {RemovedMessages} / 无法配对 {Unauditable}";
}

/// <summary>
/// ★★★ 2026-11-14（P0-2 缺口）：工具调用 / 结果**配对闸门**。
///
/// <para><b>要解决的是最容易出隐性 bug 的那一类</b>：上下文压缩（滑动窗口 / 硬截断）
/// 与工具结果剪枝都是「按消息或按文本」操作的，它们不知道 OpenAI 协议里
/// <c>tool_calls</c> 与 <c>tool</c> 消息必须按 <c>CallId</c> 成对。压缩掉中间一条就会出现：
/// ① <b>孤儿结果</b>：只剩 tool 消息、没有对应 tool_call ⇒ 端点直接 400
/// （invalid tool_call_id / messages 参数非法），或者模型把结果当凭空事实；
/// ② <b>悬空调用</b>：只剩 tool_call、没有结果 ⇒ 模型以为工具还没跑，反复重调。</para>
///
/// <para><b>为什么挂在这里</b>：<c>AgentMiddlewares.SanitizeMessagesForEndpoint</c> 是
/// 所有 chat 请求（流式 + 非流式）发往模型前的最后一道规范化，无论压缩在哪一层发生，
/// 最终形态都要过这里。只在压缩策略里加保护会漏掉「框架自己裁剪」的路径。</para>
///
/// <para><b>修复策略刻意保守</b>：删掉无配对的一侧（成对消失），**不伪造占位结果**——
/// 假结果会让模型误以为工具真的执行过，比缺结果更危险。最后一条消息里的调用视为
/// 本轮待执行（框架马上会补结果），一律保留。没有 CallId 的内容不猜、原样放行。</para>
///
/// <para>纯函数、不抛异常、不改传入对象：需要修复的消息才重建，其余保持原引用。</para>
/// </summary>
public static class ToolCallPairGuard
{
    public static ToolCallPairAudit Audit(IEnumerable<ChatMessage> messages)
        => Repair(messages).Audit;

    public static bool IsPaired(IEnumerable<ChatMessage> messages)
        => !Audit(messages).HasRepairs;

    /// <summary>校验并修复。返回可直接发给模型的消息列表 + 审计。</summary>
    public static (List<ChatMessage> Messages, ToolCallPairAudit Audit) Repair(IEnumerable<ChatMessage> source)
    {
        var messages = source?.ToList() ?? new List<ChatMessage>();
        var audit = new ToolCallPairAudit();
        if (messages.Count == 0) return (messages, audit);

        // ① 全量收集 CallId（必须先扫完，不能边走边判：结果可能在调用之前的消息里，
        //    压缩后的历史顺序并不保证严格相邻）。
        var callIds = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);
        var resultIds = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);

        foreach (var m in messages)
        {
            foreach (var c in m.Contents)
            {
                if (c is FunctionCallContent call)
                {
                    if (string.IsNullOrWhiteSpace(call.CallId)) audit.Unauditable++;
                    else callIds.Add(call.CallId);
                }
                else if (c is FunctionResultContent result)
                {
                    if (string.IsNullOrWhiteSpace(result.CallId)) audit.Unauditable++;
                    else resultIds.Add(result.CallId);
                }
            }
        }

        var orphanResultIds = new System.Collections.Generic.HashSet<string>(resultIds, System.StringComparer.Ordinal);
        orphanResultIds.ExceptWith(callIds);

        var danglingCallIds = new System.Collections.Generic.HashSet<string>(callIds, System.StringComparer.Ordinal);
        danglingCallIds.ExceptWith(resultIds);

        // ② 最后一条消息里的调用 = 本轮即将执行，框架随后会把结果补上，不算悬空。
        //    少了这一步会把「正常的下一轮 tool_call」删掉，工具永远不执行。
        var lastIdx = messages.Count - 1;
        foreach (var c in messages[lastIdx].Contents.OfType<FunctionCallContent>())
            if (!string.IsNullOrWhiteSpace(c.CallId)) danglingCallIds.Remove(c.CallId);

        if (orphanResultIds.Count == 0 && danglingCallIds.Count == 0)
            return (messages, audit);

        // ③ 重建需要修复的消息；其余保持原引用，绝不原地改框架持有的对象。
        var output = new List<ChatMessage>(messages.Count);
        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            var kept = new List<AIContent>(m.Contents.Count);
            var changed = false;

            foreach (var c in m.Contents)
            {
                if (c is FunctionResultContent r
                    && !string.IsNullOrWhiteSpace(r.CallId)
                    && orphanResultIds.Contains(r.CallId))
                {
                    audit.OrphanResults++;
                    changed = true;
                    continue;
                }

                if (c is FunctionCallContent f
                    && !string.IsNullOrWhiteSpace(f.CallId)
                    && danglingCallIds.Contains(f.CallId))
                {
                    audit.DanglingCalls++;
                    changed = true;
                    continue;
                }

                kept.Add(c);
            }

            if (!changed)
            {
                output.Add(m);
                continue;
            }

            if (kept.Count == 0)
            {
                audit.RemovedMessages++;
                continue;
            }

            output.Add(new ChatMessage(m.Role, kept));
        }

        return (output, audit);
    }
}
