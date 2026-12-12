using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 会话回退的安全切点（2026-11-29，`RewindToMessage`）。
///
/// <para>回退最怕的不是"退错了"，而是**退出一份非法 transcript**：
/// 切点落在「发起工具调用的 assistant」或「tool 结果」之后，会把
/// <c>tool_call</c> 与它的结果拆开 —— 下一轮端点直接 400，或者模型把结果当成凭空出现的事实。</para>
///
/// <para>所以这里钉的是"切点永远落在配对完整的边界上"，以及"不能退就明确拒绝"。</para>
/// </summary>
public class SessionRewindTests : IDisposable
{
    private readonly string _root;

    public SessionRewindTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-rewind-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static MessageSnapshot Msg(string role, string? text, params string[] callIds)
        => new(role, text, callIds);

    /// <summary>写一串消息，返回每条消息落盘后的 id（顺序与入参一致）。</summary>
    private string[] Write(string sid, params MessageSnapshot[] messages)
    {
        AgentSessionLog.RecordMessages(sid, "db-" + sid, messages, _root);
        return AgentSessionLog.ReadPath(sid, null, _root).Select(r => r.MsgId!).ToArray();
    }

    [Fact]
    public void 回退到提问之前_落在上一条完整的助手回复上()
    {
        const string sid = "plain";
        var ids = Write(sid,
            Msg("user", "第一问"),
            Msg("assistant", "第一答"),
            Msg("user", "第二问"),
            Msg("assistant", "第二答"));

        var point = AgentSessionLog.ResolveRewindPoint(sid, ids[2], _root);

        point.Ok.Should().BeTrue();
        point.LeafId.Should().Be(ids[1], "回退到第二问之前 ⇒ 保留到第一答");
        point.RemovedMessages.Should().Be(2, "第二问与第二答都要被移除以便改了重发");
    }

    [Fact]
    public void 回退点绝不落在工具调用中间()
    {
        const string sid = "toolchain";
        var ids = Write(sid,
            Msg("user", "查一下磁盘"),
            Msg("assistant", "", "call_a"),      // 发起工具调用（无正文）
            Msg("tool", "磁盘 80%"),             // 结果
            Msg("assistant", "还有 20%"),
            Msg("user", "继续"));

        // 目标 = 带工具调用的那轮之后的助手回复 ⇒ 父节点是 tool 结果，不安全
        var point = AgentSessionLog.ResolveRewindPoint(sid, ids[3], _root);
        point.Ok.Should().BeTrue();
        point.LeafId.Should().Be(ids[0],
            "tool 结果与带调用的 assistant 都不能当切点，只能退到发起这轮工具的 user 之前");
        point.RemovedMessages.Should().Be(4, "带调用的回复、它的结果、回复本身、以及后面的\"继续\"都要消失");

        // 目标 = 工具结果本身 ⇒ 同样退到 user
        var fromTool = AgentSessionLog.ResolveRewindPoint(sid, ids[2], _root);
        fromTool.Ok.Should().BeTrue();
        fromTool.LeafId.Should().Be(ids[0]);
    }

    [Fact]
    public void 目标是第一条消息时拒绝_而不是退成空会话()
    {
        const string sid = "first";
        var ids = Write(sid,
            Msg("user", "唯一一问"),
            Msg("assistant", "唯一一答"));

        var point = AgentSessionLog.ResolveRewindPoint(sid, ids[0], _root);

        point.Ok.Should().BeFalse("退到第一条之前等于清空会话，那是 /clear 的语义，不该由回退悄悄做");
        point.Error.Should().Contain("完整轮次");
    }

    [Fact]
    public void 找不到消息时明确失败_不抛异常()
    {
        const string sid = "missing";
        Write(sid, Msg("user", "一问"), Msg("assistant", "一答"));

        var point = AgentSessionLog.ResolveRewindPoint(sid, "不存在的id", _root);

        point.Ok.Should().BeFalse();
        point.Error.Should().Contain("找不到");
    }

    [Fact]
    public void 空消息id失败()
    {
        AgentSessionLog.ResolveRewindPoint("x", null, _root).Ok.Should().BeFalse();
        AgentSessionLog.ResolveRewindPoint("x", "  ", _root).Ok.Should().BeFalse();
    }

    [Fact]
    public void 锚点列表只列提问_且按时间正序()
    {
        const string sid = "anchors";
        Write(sid,
            Msg("user", "第一个问题，内容比较长需要被截断显示"),
            Msg("assistant", "回答一"),
            Msg("user", "第二个问题"),
            Msg("assistant", "回答二"));

        var anchors = Shared.Services.SessionRewind.ListAnchors(sid, 8, _root);

        anchors.Should().HaveCount(2, "只有 user 消息能当锚点");
        anchors[0].Preview.Should().StartWith("第一个问题");
        anchors[1].Preview.Should().Be("第二个问题");
    }
}
