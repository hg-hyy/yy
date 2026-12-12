// ─────────────────────────────────────────────────────────────────────────────
// LogReplayTests —— 会话日志的「回放」资格（2026-11-15 第二批次）
//
// 前提：schema 3 之后 messages.jsonl 每条带 serialized（完整消息原文），
// 于是日志可以当模型历史的读取源。但"当不了源"的情形必须整体落回向量库，
// 宁可全用旧账也不能给端点发一条"assistant 调了工具、结果却不在"的非法 transcript。
//
// 这里钉四条：
//   ① 工具调用/结果结构必须无损还原（端点要求成对，丢了就 400）；
//   ② 混有老 schema 记录 ⇒ 整体放弃（不混读）；
//   ③ 反序列化失败 ⇒ 整体放弃；
//   ④ 条数上限取"最新"的那段，与向量库路径同口径。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Providers;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Shared.Services;
using Core.Services;
using Xunit;
using MEAI = Microsoft.Extensions.AI;

namespace StudioTest;

public class LogReplayTests
{
    /// <summary>造一条记录：serialized 用与生产相同的 _jsonoptions 序列化。</summary>
    private static AgentMessageRecord RecordOf(MEAI.ChatMessage m)
        => new()
        {
            Kind = AgentLogKind.Message,
            MsgId = Guid.NewGuid().ToString("N")[..8],
            At = DateTimeOffset.Now,
            Role = m.Role.Value,
            Text = m.Text,
            TextChars = m.Text?.Length ?? 0,
            Serialized = System.Text.Json.JsonSerializer.Serialize(m, VectorChatHistoryProvider._jsonoptions),
        };

    private static AgentMessageRecord OldStyleRecord() => new()
    {
        Kind = AgentLogKind.Message,
        MsgId = "old1",
        Role = "user",
        Text = "老版本写的，没有 serialized",
        TextChars = 10,
    };

    [Fact]
    public void Replay_PreservesToolCallStructure()
    {
        var messages = new List<MEAI.ChatMessage>
        {
            new(ChatRole.User, "盘点工作区"),
            new(ChatRole.Assistant, new List<AIContent>
            {
                new TextContent("我用工具看一下"),
                new FunctionCallContent("call_1", "SummarizeTree",
                    new Dictionary<string, object?> { ["path"] = "" }),
            }),
            new(ChatRole.Tool, new List<AIContent>
            {
                new FunctionResultContent("call_1", "合计 316 个文件"),
            }),
            new(ChatRole.Assistant, "共 316 个文件，12.3 MB。"),
        };

        var records = messages.Select(RecordOf).ToList();

        var replayed = VectorChatHistoryProvider.ReplayFromLogRecords(records, messageLimit: 60);

        replayed.Should().NotBeNull("schema 3 的日志必须能当回放源");
        replayed!.Should().HaveCount(4);

        // ★ 核心断言：工具结构无损。丢了它，OpenAI 兼容端点直接 400
        replayed[1].Contents.OfType<FunctionCallContent>().Should().ContainSingle()
            .Which.Should().Match<FunctionCallContent>(c =>
                c.CallId == "call_1" && c.Name == "SummarizeTree");
        replayed[2].Contents.OfType<FunctionResultContent>().Should().ContainSingle()
            .Which.CallId.Should().Be("call_1");
        replayed[3].Text.Should().Be("共 316 个文件，12.3 MB。");
    }

    [Fact]
    public void Replay_ReturnsNull_WhenAnyRecordIsOldSchema()
    {
        var good = RecordOf(new MEAI.ChatMessage(ChatRole.User, "新的"));
        var records = new List<AgentMessageRecord> { good, OldStyleRecord() };

        // 只有一条是老 schema 也必须整体放弃：部分回放会造出配对断裂的 transcript
        VectorChatHistoryProvider.ReplayFromLogRecords(records, 60).Should().BeNull();
    }

    [Fact]
    public void Replay_ReturnsNull_WhenSerializedIsCorrupt()
    {
        var bad = new AgentMessageRecord
        {
            Kind = AgentLogKind.Message,
            MsgId = "bad1",
            Role = "user",
            Text = "x",
            TextChars = 1,
            Serialized = "{ 这不是合法 JSON",
        };

        VectorChatHistoryProvider.ReplayFromLogRecords([bad], 60).Should().BeNull(
            "解析失败说明序列化形态与当前类型版本不兼容，落回向量库才是安全的");
    }

    [Fact]
    public void Replay_ReturnsNull_WhenNoMessageRecords()
    {
        var linkOnly = new AgentMessageRecord { Kind = AgentLogKind.SessionLink, DbKey = "db-x" };
        VectorChatHistoryProvider.ReplayFromLogRecords([linkOnly], 60).Should().BeNull();
    }

    [Fact]
    public void Replay_LimitKeepsTheNewestMessages()
    {
        var records = Enumerable.Range(0, 5)
            .Select(i => RecordOf(new MEAI.ChatMessage(ChatRole.User, $"msg-{i}")))
            .ToList();

        var replayed = VectorChatHistoryProvider.ReplayFromLogRecords(records, messageLimit: 3);

        replayed.Should().NotBeNull();
        // ★ 用拼接串断言：Equal(params) 会把 because 文案当成期望元素（踩过），不冒这个险
        string.Join(",", replayed!.Select(m => m.Text)).Should().Be("msg-2,msg-3,msg-4",
            "与向量库路径同口径：超出条数上限时丢最旧的，留最新的");
    }
}
