using Core.Services;
using Microsoft.Extensions.AI;
using System.Collections.Generic;
using System.Linq;

namespace Agent.Middlewares;

/// <summary>
/// ★★★ 2026-11-15：崩溃 / 取消后「孤立 tool_call」的模型侧修复。
/// 借鉴 DeepSeek Harness <c>packages/core/session/src/repair.ts</c> 的
/// <c>openTurnClosers</c> / <c>ToolCallRecovery</c>：为没有结果的调用合成
/// <b>error 结果</b>，而不是删掉调用或假装它跑成功了。
///
/// <para><b>与 <see cref="ToolCallPairGuard"/> 的分工</b>（这是本类存在的理由）：
/// Guard 处理「压缩把中间某一侧删了」——策略是<b>成对删除</b>，因为凭空造结果
/// 比缺结果更危险；本类处理「上一次 run 被中断，日志停在 turn/start」——
/// 调用确实发生过、结果永远不会有，此时端点协议要求 tool_calls 必须有对应 tool 消息，
/// 删除调用会让模型以为自己没提过这个工具，补 error 结果才是诚实的表述。</para>
///
/// <para><b>触发源是日志，不是猜结构</b>：<c>AgentSessionLog.CloseInterruptedRun</c>
/// 从 JSONL 算出「有 tool/call 无 tool/result」的 callId，由 <c>AgentService.BeginSessionRun</c>
/// 注册进来；本类只在 <c>SanitizeMessagesForEndpoint</c> 里按 CallId 精确匹配并<b>一次性消费</b>。
/// 所以正常工具循环（结果还没写回历史）绝不会被误补成「失败」。</para>
///
/// <para>待补集合只保留最近一次恢复、上限 256 条，进程内消费一次即清空；
/// 读不到对应调用（已被裁剪）的残留不会累积到下一次恢复。</para>
/// </summary>
public static class ToolCallRecovery
{
    /// <summary>
    /// 模型可见的措辞。刻意写清「状态未知」与重试纪律：只读/幂等可直接重试，
    /// 有副作用要先核实或问用户——这是 dsh 修复文案的核心，不是客套话。
    /// </summary>
    public const string InterruptedResultText =
        "[TOOL_OUTCOME_UNKNOWN] 这次工具调用被中断（进程退出 / 用户停止 / 崩溃），" +
        "没有记录到执行结果，状态未知。只有只读或幂等操作可以直接重试；" +
        "若可能有副作用，请先核实外部状态或询问用户，不要盲目重放。";

    public const int MaxPending = 256;

    private static readonly object Gate = new();

    /// <summary>callId → 合成结果的正文（按工具语义不同，见 <see cref="ToolEffectLedger"/>）。</summary>
    private static readonly Dictionary<string, string> Pending = new(System.StringComparer.Ordinal);

    public static int PendingCount { get { lock (Gate) return Pending.Count; } }

    /// <summary>登记本次恢复出来的孤立 callId。每次调用先清空上一批（只认最近一次恢复）。</summary>
    public static void Register(IEnumerable<string>? callIds)
    {
        if (callIds is null) return;
        lock (Gate)
        {
            Pending.Clear();
            foreach (var id in callIds)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (Pending.Count >= MaxPending) break;
                Pending[id] = InterruptedResultText;
            }
        }
    }

    /// <summary>
    /// ★★★ 2026-11-16（副作用账本）：带处置建议的登记。
    /// <para>「只读 ⇒ 直接重试」与「有副作用 ⇒ 先核实别重放」必须是两句不同的话，
    /// 统一的「状态未知」会被模型当成「那就再调一次」。</para>
    /// </summary>
    public static void Register(IEnumerable<Core.Services.InterruptedCall>? calls)
    {
        if (calls is null) return;
        lock (Gate)
        {
            Pending.Clear();
            foreach (var call in calls)
            {
                if (string.IsNullOrWhiteSpace(call.CallId)) continue;
                if (Pending.Count >= MaxPending) break;
                Pending[call.CallId] = string.IsNullOrWhiteSpace(call.Text)
                    ? InterruptedResultText
                    : call.Text;
            }
        }
    }

    public static void Clear() { lock (Gate) Pending.Clear(); }

    private static bool TryTake(string callId, out string text)
    {
        lock (Gate) return Pending.Remove(callId, out text!);
    }

    /// <summary>
    /// 在发往模型前的消息副本上，为登记的孤立调用插入合成 tool 结果。
    /// 无匹配时<b>返回传入列表本身</b>（保持 <c>ToolCallPairGuard.Repair(result)</c> 的引用语义）。
    /// 命中后插入位置紧跟该 assistant 消息，保证 OpenAI 协议要求的相邻顺序。
    /// </summary>
    public static List<ChatMessage> Apply(IEnumerable<ChatMessage> messages, out List<string> applied)
    {
        applied = new List<string>();
        var list = messages as List<ChatMessage> ?? messages?.ToList() ?? new List<ChatMessage>();
        if (list.Count == 0) return list;
        lock (Gate) if (Pending.Count == 0) return list;

        // 先全量收集已有结果：日志说「没结果」，但框架可能已经补上了（正常完成时以框架为准）。
        var answered = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var m in list)
            foreach (var c in m.Contents)
                if (c is FunctionResultContent r && !string.IsNullOrWhiteSpace(r.CallId))
                    answered.Add(r.CallId);

        var output = new List<ChatMessage>(list.Count + 4);
        foreach (var m in list)
        {
            output.Add(m);
            if (m.Role != ChatRole.Assistant) continue;

            foreach (var c in m.Contents.OfType<FunctionCallContent>())
            {
                var callId = c.CallId;
                if (string.IsNullOrWhiteSpace(callId)) continue;

                // 已有真实结果 ⇒ 只需把登记消费掉，绝不插第二条结果造成重复。
                if (answered.Contains(callId)) { TryTake(callId, out _); continue; }
                if (!TryTake(callId, out var text)) continue;

                output.Add(new ChatMessage(ChatRole.Tool,
                    new List<AIContent> { new FunctionResultContent(callId, text) }));
                applied.Add(callId);
                answered.Add(callId);
            }
        }

        return output;
    }
}
