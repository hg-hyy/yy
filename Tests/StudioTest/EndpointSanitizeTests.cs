using System.Collections.Generic;
using System.Linq;
using Agent.Middlewares;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 发请求前的消息清洗(`AgentMiddlewares.SanitizeMessagesForEndpoint`).
///
/// <para>钉住一条实测事故(2026-11-17 09:38 `HTTP 400 invalid_request_error 10013`):
/// 7 连工具循环之后,请求里 16 条消息是"只有 reasoning 的 assistant",
/// 端点把推理内容拼成 content **数组**回传 ⇒ 400(GLM coding 对应 1210).
/// reasoning 本来也不该回灌:比正文长好几倍,对新一轮推理没有信息量.</para>
/// </summary>
public class EndpointSanitizeTests
{
    private static ChatMessage AssistantWithReasoningAndTool(string callId)
        => new(ChatRole.Assistant,
        [
            new TextReasoningContent("先想一想"),
            new TextReasoningContent("再想一想"),
            new FunctionCallContent(callId, "ReadFile", new Dictionary<string, object?> { ["path"] = "a.md" }),
        ]);

    [Fact]
    public void Reasoning_IsNeverSentBack()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "读一下 a.md"),
            AssistantWithReasoningAndTool("c1"),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "内容")]),
        };

        var cleaned = AgentMiddlewares.SanitizeMessagesForEndpoint(messages);

        cleaned.Should().NotBeEmpty();
        cleaned.SelectMany(m => m.Contents).Should().NotContain(c => c is TextReasoningContent,
            "reasoning 回灌会被端点判成非法参数（DeepSeek 10013 / GLM 1210）");
    }

    [Fact]
    public void ReasoningStripping_KeepsToolCallPairing()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "读一下 a.md"),
            AssistantWithReasoningAndTool("c1"),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "内容")]),
        };

        var cleaned = AgentMiddlewares.SanitizeMessagesForEndpoint(messages);

        var call = cleaned.SelectMany(m => m.Contents).OfType<FunctionCallContent>().SingleOrDefault();
        call.Should().NotBeNull();
        call!.CallId.Should().Be("c1", "摘 reasoning 不能顺手把 tool_call 的身份改掉，否则结果对不上");

        cleaned.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Should().ContainSingle().Which.CallId.Should().Be("c1");
    }

    [Fact]
    public void ReasoningOnlyMessage_IsDroppedEntirely()
    {
        // 纯推理草稿:没有正文,没有 tool_call,没有结果 —— 发出去只会变成空 content 数组
        var reasoningOnly = new ChatMessage(ChatRole.Assistant,
            [new TextReasoningContent("草稿1"), new TextReasoningContent("草稿2")]);

        var messages = new List<ChatMessage> { new(ChatRole.User, "你好"), reasoningOnly };

        var cleaned = AgentMiddlewares.SanitizeMessagesForEndpoint(messages);

        cleaned.Should().HaveCount(1, "只剩 reasoning 的消息没有任何协议价值");
        cleaned[0].Role.Should().Be(ChatRole.User);
    }

    [Fact]
    public void PlainMessages_PassThroughUntouched()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "你好"),
            new(ChatRole.Assistant, "你好，有什么可以帮你"),
        };

        var cleaned = AgentMiddlewares.SanitizeMessagesForEndpoint(messages);

        cleaned.Should().HaveCount(2);
        cleaned[1].Text.Should().Be("你好，有什么可以帮你");
    }

    [Fact]
    public void ApprovalRound_IsDowngradedToText_AndReasoningStillGone()
    {
        var approval = new ChatMessage(ChatRole.Assistant,
        [
            new TextReasoningContent("想一想"),
            new ToolApprovalRequestContent("a1", new FunctionCallContent("c2", "RunShellCommand")),
        ]);

        var messages = new List<ChatMessage> { new(ChatRole.User, "跑个命令"), approval };

        var cleaned = AgentMiddlewares.SanitizeMessagesForEndpoint(messages);

        cleaned.SelectMany(m => m.Contents).Should().NotContain(c => c is TextReasoningContent);
        cleaned.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().Should().BeEmpty(
            "审批对象必须降级成一行文本，否则端点在 content 数组上直接 400");
        cleaned.Last().Text.Should().Contain("tool-approval-request");
    }
}
