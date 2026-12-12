using System.IO;
using System.Linq;
using System.Text;
using Agent.Middlewares;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// tool_call / tool_result 配对闸门的看门人（2026-11-14，P0-2 缺口）。
///
/// 压缩（滑动窗口 / 硬截断）与结果剪枝都是按消息或按文本操作，不知道 OpenAI 协议
/// 要求两者按 CallId 成对。这里覆盖「拆对」的两种形态与三个不能误伤的边界。
/// </summary>
public class ToolCallPairGuardTests
{
    private static ChatMessage Call(string id, string? text = null, string name = "ReadFile")
    {
        var contents = new List<AIContent>();
        if (text is not null) contents.Add(new TextContent(text));
        contents.Add(new FunctionCallContent(id, name, new Dictionary<string, object?>()));
        return new ChatMessage(ChatRole.Assistant, contents);
    }

    private static ChatMessage Result(string id, string text = "ok")
        => new(ChatRole.Tool, new List<AIContent> { new FunctionResultContent(id, text) });

    private static ChatMessage Plain(string text)
        => new(ChatRole.User, text);

    private static string CodeOnly(string relative)
    {
        var raw = File.ReadAllText(Path.Combine(TestRepo.Root(), relative), Encoding.UTF8);
        return string.Join("\n", raw.Replace("\r\n", "\n").Split('\n')
            .Select(line =>
            {
                var idx = line.IndexOf("//", System.StringComparison.Ordinal);
                return idx < 0 ? line : line[..idx];
            }));
    }

    [Fact]
    public void WellPairedHistory_IsUntouched_AndKeepsSameReferences()
    {
        var history = new List<ChatMessage> { Plain("开始"), Call("c1"), Result("c1"), Call("c2"), Result("c2") };

        var (messages, audit) = ToolCallPairGuard.Repair(history);

        audit.HasRepairs.Should().BeFalse();
        messages.Should().HaveCount(5);
        for (int i = 0; i < history.Count; i++)
            messages[i].Should().BeSameAs(history[i], "不需要修复的消息保持原引用，绝不原地改框架持有的对象");
    }

    [Fact]
    public void OrphanResult_AfterCompactionDroppedTheCall_IsRemoved()
    {
        // 压缩把 assistant(tool_call) 那条删了，只剩 tool 消息 ⇒ 端点 400 invalid tool_call_id
        var history = new List<ChatMessage> { Plain("开始"), Result("c1"), Plain("继续") };

        var (messages, audit) = ToolCallPairGuard.Repair(history);

        audit.OrphanResults.Should().Be(1);
        messages.Should().HaveCount(2, "内容被删空的 tool 消息整条移除");
        messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Should().BeEmpty();
        ToolCallPairGuard.IsPaired(messages).Should().BeTrue("修复后必须已经成对");
    }

    [Fact]
    public void DanglingHistoricalCall_IsRemoved_ButTextSurvives()
    {
        // 压缩把 tool 结果删了，历史中间只剩调用 ⇒ 模型会以为工具没跑、反复重调
        var history = new List<ChatMessage> { Plain("开始"), Call("c1", "我先读一下文件"), Result("c2"), Plain("继续") };

        var (messages, audit) = ToolCallPairGuard.Repair(history);

        audit.DanglingCalls.Should().Be(1, "c1 是历史中间态，没有结果就必须删");
        audit.OrphanResults.Should().Be(1, "c2 只有结果没有调用，同样要删");
        audit.RemovedMessages.Should().Be(1, "结果消息被删空 ⇒ 整条移除");
        messages.Should().HaveCount(3, "调用消息只剩文本，文本要保留；空 tool 消息整条删");
        messages[1].Text.Should().Contain("我先读一下文件");
        messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Should().BeEmpty();
        messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Should().BeEmpty();
    }

    [Fact]
    public void LastMessageCall_IsCurrentPendingCall_AndMustBeKept()
    {
        // ★ 最关键的边界：模型刚发出的 tool_call 还没执行，框架马上会补结果。
        //   把它当悬空调用删掉 ⇒ 工具永远不执行。
        var history = new List<ChatMessage> { Plain("开始"), Call("c1"), Result("c1"), Call("c2") };

        var (messages, audit) = ToolCallPairGuard.Repair(history);

        audit.DanglingCalls.Should().Be(0);
        messages.Should().HaveCount(4);
        messages[3].Contents.OfType<FunctionCallContent>().Should().ContainSingle();
    }

    [Fact]
    public void MissingCallId_IsLeftAlone_NotGuessed()
    {
        var noId = new ChatMessage(ChatRole.Tool,
            new List<AIContent> { new FunctionResultContent("", "没有 id 的结果") });

        var (messages, audit) = ToolCallPairGuard.Repair(new[] { Plain("开始"), noId });

        messages.Should().HaveCount(2);
        audit.Unauditable.Should().Be(1);
        audit.HasRepairs.Should().BeFalse();
    }

    [Fact]
    public void Repair_DoesNotMutateTheInput()
    {
        var history = new List<ChatMessage> { Result("orphan") };
        var before = history[0].Contents.Count;

        ToolCallPairGuard.Repair(history);

        history[0].Contents.Count.Should().Be(before, "纯函数：修复只能体现在返回值里");
    }

    [Fact]
    public void EmptyHistory_IsSafe()
    {
        var (messages, audit) = ToolCallPairGuard.Repair(System.Array.Empty<ChatMessage>());

        messages.Should().BeEmpty();
        audit.HasRepairs.Should().BeFalse();
    }

    [Fact]
    public void SanitizeEndpoint_IsTheSingleGate_ForBothStreamingAndNonStreaming()
    {
        var code = CodeOnly("src/Agent/Middlewares/AgentMiddlewares.cs");

        code.Should().Contain("ToolCallPairGuard.Repair(result)",
            "配对闸门必须挂在发往模型前的最后一道规范化里");
        code.Should().Contain("return paired.Messages;");

        // 两条路径都走同一个规范化方法，不能只修一边
        var nonStreaming = code.IndexOf("public static async Task<ChatResponse> ChatClientMiddleware(", System.StringComparison.Ordinal);
        var streaming = code.IndexOf("public static async IAsyncEnumerable<ChatResponseUpdate> ChatClientStreamingMiddleware(", System.StringComparison.Ordinal);
        nonStreaming.Should().BeGreaterThan(-1);
        streaming.Should().BeGreaterThan(nonStreaming);

        code[nonStreaming..streaming].Should().Contain("SanitizeMessagesForEndpoint(");
        code[streaming..].Should().Contain("SanitizeMessagesForEndpoint(");
    }

    [Fact]
    public void PrunerKeepsTheSameCallId_SoItCannotCreateOrphans()
    {
        // 结果剪枝把 Result 里的**文本**换短了，CallId 不变 ⇒ 不会产生孤儿。
        var original = new string('x', 9000);
        var pruned = ToolResultPruner.Prune(original, "ReadFile");

        pruned.Should().NotBe(original);
        pruned.Length.Should().BeLessThan(original.Length);

        var history = new List<ChatMessage>
        {
            Call("c1"),
            new(ChatRole.Tool, new List<AIContent> { new FunctionResultContent("c1", pruned) }),
        };

        ToolCallPairGuard.IsPaired(history).Should().BeTrue(
            "剪枝只动文本、不动 CallId，配对关系必须原样保留");
    }

    [Fact]
    public void PrunedLongResult_StillHasHeadAndTail_AndLocatorHint()
    {
        var text = "HEAD" + new string('m', 9000) + "TAIL";
        var pruned = ToolResultPruner.Prune(text, "ListDirectory", (_, _) => "toolout/x.txt");

        pruned.Should().StartWith("HEAD");
        pruned.Should().EndWith("TAIL");

        // ★ 2026-11-15（P1）：断言从「出现了这个路径」改成「出现了可执行的读取调用」。
        //   原因：read_file 唯一的入口是 (path, category)，裸路径 "toolout/x.txt" 会被拆成
        //   category="toolout" 而解析失败 —— locator 必须渲染成 read_file(...) 才真的能用。
        //   规则没变（剪枝必须留下可回溯的全文入口），变的只是形式 ⇒ 改指向，不删断言。
        pruned.Should().Contain("read_file(category=\"toolout\", path=\"x.txt\")",
            "locator 必须是可执行调用，裸路径读不到");
    }
}
