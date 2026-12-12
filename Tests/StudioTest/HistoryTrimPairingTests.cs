// ─────────────────────────────────────────────────────────────────────────────
// HistoryTrimPairingTests —— 历史裁剪不得把 tool_call 与 tool 结果拆开（2026-11-15）
//
// 背景（移植 pi 的 findCutPoint 铁律"切点绝不落在 toolResult 上"）：
// TrimToBudget 只按字符数算账。保留窗口若正好从一条 tool 结果开始，
// 那条结果的调用已被切走 ⇒ 端点 400（invalid tool_call_id），或模型把这个结果
// 当成凭空出现的事实。
//
// 这里的边界刻意包含"不该动"的情形：没超预算时一行都不许动（主语义不能被我这条补偿规则改掉）。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Providers;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

public class HistoryTrimPairingTests
{
    private static List<ChatMessage> TooBigForToolResult()
    {
        var assistant = new ChatMessage(ChatRole.Assistant, new List<AIContent>
        {
            new TextContent(new string('中', 50)),
            new FunctionCallContent("c1", "WriteFile", new Dictionary<string, object?> { ["path"] = "a.js" }),
        });

        var toolResult = new ChatMessage(ChatRole.Tool, new List<AIContent>
        {
            new FunctionResultContent("c1", new string('中', 50)),
        });

        return
        [
            new ChatMessage(ChatRole.User, new string('中', 300)),
            assistant,
            toolResult,
            new ChatMessage(ChatRole.User, "继续"),
        ];
    }

    [Fact]
    public void KeptWindow_NeverStartsWithToolResult()
    {
        // 预算 200：从新往回装 → "继续"(~34) + tool 结果(~82) = 116，再装 assistant 就超；
        // 原生算法会留下 [tool, user]（开头的 tool 已成孤儿）。
        var kept = VectorChatHistoryProvider.TrimToBudget(TooBigForToolResult(), 200);

        kept[0].Role.Should().NotBe(ChatRole.Tool,
            "窗口不能从 tool 结果开始——它的调用被切走了，端点会 400 或模型把结果当凭空事实");
        kept[0].Contents.OfType<FunctionCallContent>().Should().NotBeEmpty("切点必须回退到发起调用的那条消息");
        kept.Should().Contain(m => m.Role == ChatRole.Tool, "调用与结果必须同时留下，不能只留一侧");
    }

    [Fact]
    public void PairingRepair_IsNotNeeded_AfterTrim()
    {
        // 与配对闸门联动：裁剪后若本就配对合法，Guard 不该报告任何修复 ——
        // 这条把"修补"从常规路径降级回"异常兜底"。
        var kept = VectorChatHistoryProvider.TrimToBudget(TooBigForToolResult(), 200);

        var audit = Agent.Middlewares.ToolCallPairGuard.Audit(kept);

        audit.HasRepairs.Should().BeFalse($"裁剪本身就要产出合法前缀，实际：{audit}");
    }

    [Fact]
    public void UnderBudget_IsStillUntouched()
    {
        var all = TooBigForToolResult();

        var kept = VectorChatHistoryProvider.TrimToBudget(all, 100_000);

        kept.Should().HaveCount(all.Count, "没超预算时一条都不许动（补偿规则不能改主语义）");
        ReferenceEquals(kept, all).Should().BeTrue("未裁剪时应原样返回，零分配");
    }
}
