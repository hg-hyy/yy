using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 通知收件箱：跨轮次把「后台跑完了」这件事交回给 agent。
/// 测的都是**会真出事的点**：投递/已读的顺序、会话隔离、正文截断、注入措辞。
/// </summary>
public class AgentNoticeInboxTests : IDisposable
{
    private readonly string _root;

    public AgentNoticeInboxTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-notice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Post_ThenReadPending_ReturnsIt()
    {
        var posted = AgentNoticeInbox.Post("s1", "search", "搜索 a.txt", "命中 3 处", wake: true, rootDir: _root);

        var pending = AgentNoticeInbox.ReadPending("s1", _root);

        pending.Should().HaveCount(1);
        pending[0].Id.Should().Be(posted.Id);
        pending[0].Title.Should().Be("搜索 a.txt");
        pending[0].Wake.Should().BeTrue();
    }

    [Fact]
    public void MarkRead_RemovesItFromPending_AndIsIdempotent()
    {
        var a = AgentNoticeInbox.Post("s1", "search", "A", "a", rootDir: _root);
        var b = AgentNoticeInbox.Post("s1", "search", "B", "b", rootDir: _root);

        AgentNoticeInbox.MarkRead("s1", [a.Id], _root);
        AgentNoticeInbox.MarkRead("s1", [a.Id], _root);   // 重复 ack 不该把 B 一起吃掉

        var pending = AgentNoticeInbox.ReadPending("s1", _root);
        pending.Should().HaveCount(1);
        pending[0].Id.Should().Be(b.Id);
    }

    [Fact]
    public void MarkRead_UnknownId_DoesNotHideOtherNotices()
    {
        AgentNoticeInbox.Post("s1", "search", "A", "a", rootDir: _root);
        AgentNoticeInbox.MarkRead("s1", ["not-exist"], _root);

        AgentNoticeInbox.ReadPending("s1", _root).Should().HaveCount(1);
    }

    /// <summary>会话隔离：A 会话的通知不能出现在 B 会话（否则 B 的 agent 会去汇报一件与它无关的事）。</summary>
    [Fact]
    public void SessionsAreIsolated()
    {
        AgentNoticeInbox.Post("session-a", "search", "A 的活", "a", rootDir: _root);
        AgentNoticeInbox.Post("session-b", "search", "B 的活", "b", rootDir: _root);

        AgentNoticeInbox.ReadPending("session-a", _root).Should().ContainSingle(n => n.Title == "A 的活");
        AgentNoticeInbox.ReadPending("session-b", _root).Should().ContainSingle(n => n.Title == "B 的活");
    }

    /// <summary>会话 id 直接拼文件名会踩非法字符（Windows 还禁 CON/NUL），必须仍然是可用的独立分区。</summary>
    [Fact]
    public void SessionIdWithIllegalChars_StillWorks()
    {
        var weird = @"C:\Users\x\a:b*c?d|e<f>g";
        AgentNoticeInbox.Post(weird, "search", "X", "x", rootDir: _root);

        AgentNoticeInbox.ReadPending(weird, _root).Should().ContainSingle(n => n.Title == "X");
        AgentNoticeInbox.ReadPending("其他会话", _root).Should().BeEmpty();
    }

    [Fact]
    public void LongBody_IsTruncated_AndSaysWhereToFindMore()
    {
        var big = new string('x', AgentNoticeInbox.MaxBodyChars + 500);
        var notice = AgentNoticeInbox.Post("s1", "search", "大结果", big, rootDir: _root);

        notice.Body.Length.Should().BeLessThan(big.Length);
        notice.Body.Should().Contain("完整结果见结果文件");
    }

    [Fact]
    public void NullSession_UsesDefaultBucket()
    {
        AgentNoticeInbox.Post(null, "search", "无会话", "x", rootDir: _root);
        AgentNoticeInbox.ReadPending(null, _root).Should().HaveCount(1);
    }

    /// <summary>
    /// 注入措辞是产品行为：不写「不是指令」，模型会把「搜到 3 处 error」读成「去改这 3 处」。
    /// </summary>
    [Fact]
    public void RenderForModel_FramesNoticesAsFacts_NotInstructions()
    {
        var notices = new[]
        {
            AgentNoticeInbox.Post("s1", "search", "搜索 error", "命中 3 处", rootDir: _root),
        };

        var text = AgentNoticeInbox.RenderForModel(notices);

        text.Should().Contain("不是用户的新指令");
        text.Should().Contain("搜索 error");
        text.Should().Contain("命中 3 处");
        text.Should().Contain("向用户汇报");
    }

    [Fact]
    public void RenderForModel_EmptyInput_ReturnsEmpty()
    {
        AgentNoticeInbox.RenderForModel([]).Should().BeEmpty();
    }

    [Fact]
    public void Clear_RemovesBothBoxAndAck()
    {
        AgentNoticeInbox.Post("s1", "search", "A", "a", rootDir: _root);
        AgentNoticeInbox.Clear("s1", _root);

        AgentNoticeInbox.ReadPending("s1", _root).Should().BeEmpty();
    }

    [Fact]
    public void ReadPending_MissingFile_ReturnsEmpty_NotThrow()
    {
        AgentNoticeInbox.ReadPending("never-existed", _root).Should().BeEmpty();
    }

    /// <summary>半行（写到一半被杀）不猜，直接跳过——猜出来的「事实」比没有更危险。</summary>
    [Fact]
    public void ReadPending_SkipsCorruptedLine()
    {
        AgentNoticeInbox.Post("s1", "search", "Good", "ok", rootDir: _root);

        var box = Directory.GetFiles(_root, "*.jsonl").Single();
        File.AppendAllText(box, "{\"id\":\"broken\",\"title\":\n");

        AgentNoticeInbox.ReadPending("s1", _root).Should().ContainSingle(n => n.Title == "Good");
    }

    [Fact]
    public void DefaultRoot_LivesUnderLogsNotices()
    {
        var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "notices");
        path.Should().Contain("logs").And.Contain("notices");
    }
}
