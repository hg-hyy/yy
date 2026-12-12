// ─────────────────────────────────────────────────────────────────────────────
// AgentMessageLogTests —— 会话日志的「消息正文」层（P1，2026-11-15）
//
// 为什么单独测：P1 之后日志要够格当"唯一真源"，它必须满足三条不变式：
//   ① 每个会话文件**一次** session/link（声明 dbKey），否则没法与向量库对上号；
//   ② parentId 必须连成一条不乱的链（将来分叉靠它），**跨进程/重启也不能断**；
//   ③ 坏行只跳过自己，不能毁掉整份记录（与结局日志同策略）。
//
// 这三条一旦破，静默失效的方式都是"看起来有日志、其实用不了"，所以用测试钉住。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Providers;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

public class AgentMessageLogTests
{
    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-msglog", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static MessageSnapshot Msg(string role, string? text, params string[] callIds)
        => new(role, text, callIds);

    [Fact]
    public void RecordMessages_WritesLinkOnce_AndChainsParent()
    {
        var dir = NewDir();
        const string sid = "s1";

        AgentSessionLog.RecordMessages(sid, "db-1", [Msg("user", "你好")], dir);
        AgentSessionLog.RecordMessages(sid, "db-1", [Msg("assistant", "在的", "call_a")], dir);
        AgentSessionLog.RecordMessages(sid, "db-1", [Msg("tool", "结果正文")], dir);

        var all = AgentSessionLog.ReadMessages(sid, dir);

        // ① link 只有一条，且带 schema
        all.Count(r => r.Kind == AgentLogKind.SessionLink).Should().Be(1);
        var link = all.First(r => r.Kind == AgentLogKind.SessionLink);
        link.DbKey.Should().Be("db-1");
        link.Schema.Should().Be(AgentSessionLog.MessageSchema);

        // ② 三条消息连成链
        var msgs = all.Where(r => r.Kind == AgentLogKind.Message).ToList();
        msgs.Should().HaveCount(3, "三次追加各一条，既不合并也不重复");
        msgs[0].ParentId.Should().BeNull("第一条是链头");
        msgs[1].ParentId.Should().Be(msgs[0].MsgId);
        msgs[2].ParentId.Should().Be(msgs[1].MsgId);

        // ③ 正文与调用 id 原样保留（工具消息的 role 也要对）
        msgs[0].Text.Should().Be("你好");
        msgs[1].CallIds.Should().BeEquivalentTo(["call_a"]);
        msgs[2].Role.Should().Be("tool");
        msgs[2].Text.Should().Be("结果正文");

        // ④ 同一份文件里 dbKey 可被单独读出（对账不必整份解析）
        AgentSessionLog.ReadSessionLink(sid, dir).Should().Be("db-1");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void RecordMessages_ReturnsZero_WhenNothingToWrite()
    {
        var dir = NewDir();

        AgentSessionLog.RecordMessages("", "db", [Msg("user", "x")], dir).Should().Be(0);
        AgentSessionLog.RecordMessages("s-empty", "db", [], dir).Should().Be(0);

        File.Exists(AgentSessionLog.MessagesPathOf("s-empty", dir)).Should().BeFalse("没东西可写时不该造出空文件");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void RecordMessages_SkipsBadLine_InsteadOfLosingFile()
    {
        var dir = NewDir();
        const string sid = "s-bad";

        AgentSessionLog.RecordMessages(sid, "db", [Msg("user", "第一句")], dir);

        // 手动插一行坏数据（模拟写到一半断电）
        var path = AgentSessionLog.MessagesPathOf(sid, dir);
        File.AppendAllText(path, "{ 这不是 JSON 行\n");
        AgentSessionLog.RecordMessages(sid, "db", [Msg("assistant", "第二句")], dir);

        var texts = AgentSessionLog.ReadMessages(sid, dir)
            .Where(r => r.Kind == AgentLogKind.Message)
            .Select(r => r.Text)
            .ToList();

        texts.Should().HaveCount(2, "坏行被跳过，前后两条都得在");
        texts.Should().Equal("第一句", "第二句");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void RecordMessages_ReSeedsParentChain_FromExistingFile()
    {
        // 模拟「进程重启」：文件已有内容、但本进程的父链缓存是空的。
        // 这里靠**换一个新建目录 + 自己手写文件**来制造"缓存没有、文件有"的状态。
        var dir = NewDir();
        const string sid = "s-restart";
        var path = AgentSessionLog.MessagesPathOf(sid, dir);

        var at = DateTimeOffset.Now.ToString("O");
        File.WriteAllText(path,
            $"{{\"kind\":\"session/link\",\"at\":\"{at}\",\"dbKey\":\"db-old\",\"schema\":1}}\n" +
            $"{{\"kind\":\"message\",\"msgId\":\"m-existing\",\"at\":\"{at}\",\"role\":\"user\",\"text\":\"重启前\",\"textChars\":3}}\n");

        AgentSessionLog.RecordMessages(sid, "db-new", [Msg("assistant", "重启后")], dir);

        var all = AgentSessionLog.ReadMessages(sid, dir);
        all.Count(r => r.Kind == AgentLogKind.SessionLink).Should().Be(1, "文件已有内容就不再写 link")
            ;
        all.First(r => r.Kind == AgentLogKind.SessionLink).DbKey.Should().Be("db-old",
            "老文件里的 link 是事实，不该被新参数覆盖");

        all.First(r => r.Text == "重启后").ParentId.Should().Be("m-existing",
            "父链必须从文件里接上，否则重启一次链就断");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void Purge_RemovesBothFiles_AndResetsParentChain()
    {
        var dir = NewDir();
        const string sid = "s-purge";

        AgentSessionLog.BeginRun(sid, dir);
        AgentSessionLog.RecordMessages(sid, "db", [Msg("user", "秘密")], dir);
        File.Exists(AgentSessionLog.MessagesPathOf(sid, dir)).Should().BeTrue("前置事实：文件确实生成了");

        AgentSessionLog.Purge(sid, dir);

        File.Exists(AgentSessionLog.MessagesPathOf(sid, dir)).Should().BeFalse("删除会话后正文不该留在磁盘上");
        File.Exists(AgentSessionLog.PathOf(sid, dir)).Should().BeFalse("结局日志同属会话数据，一并清理");

        // 同名会话重建：父链必须从根重新开始，不能挂到已删文件的旧 id 上
        AgentSessionLog.RecordMessages(sid, "db", [Msg("user", "新的")], dir);
        var all = AgentSessionLog.ReadMessages(sid, dir);
        all.Count(r => r.Kind == AgentLogKind.SessionLink).Should().Be(1, "重建后应重新写一条 link");
        all.First(r => r.Kind == AgentLogKind.Message).ParentId.Should().BeNull();

        Directory.Delete(dir, true);
    }

    [Fact]
    public void Purge_IgnoresEmptySessionId()
    {
        var dir = NewDir();

        // Sanitize(null) 会得到 "default"：不挡住就会误删这个文件
        AgentSessionLog.RecordMessages("default", "db", [Msg("user", "必须留住")], dir);

        var act = () => AgentSessionLog.Purge(null, dir);
        act.Should().NotThrow();
        AgentSessionLog.Purge("", dir);
        AgentSessionLog.Purge("   ", dir);

        File.Exists(AgentSessionLog.MessagesPathOf("default", dir))
            .Should().BeTrue("空会话 id 必须直接返回，绝不能落到 default.jsonl 上");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void ToSnapshots_KeepsToolResultText_AndItsCallId()
    {
        // 实测回归：只取 m.Text 会让**每条工具回执都变成空字符串**（正文在
        // FunctionResultContent.Result 里），一整轮 20 次调用的日志只剩 9KB。
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Assistant, new List<AIContent>
            {
                new FunctionCallContent("call_1", "ListDirectory",
                    new Dictionary<string, object?> { ["path"] = "/w" }),
            }),
            new(ChatRole.Tool, new List<AIContent>
            {
                new FunctionResultContent("call_1", "file1.txt\nfile2.txt"),
            }),
        };

        var snaps = VectorChatHistoryProvider.ToSnapshots(messages);

        snaps.Should().HaveCount(2);
        snaps[0].CallIds.Should().BeEquivalentTo(["call_1"], "assistant 的调用 id 必须留下");
        snaps[1].Text.Should().Contain("file1.txt", "工具回执正文必须进日志");
        snaps[1].CallIds.Should().Contain("call_1", "回执要能对回它的调用");
    }

    // ── schema 3：serialized 载荷 + dbKey 反查（回放真源的前提）──────────────

    [Fact]
    public void SerializedField_RoundTrips()
    {
        var dir = NewDir();
        const string sid = "s-ser";

        AgentSessionLog.RecordMessages(sid, "db-ser",
            [new MessageSnapshot("assistant", "要调工具了", ["call_x"], "{\"fake\":\"payload\"}")], dir);

        var rec = AgentSessionLog.ReadMessages(sid, dir)
            .First(r => r.Kind == AgentLogKind.Message);

        rec.Serialized.Should().Be("{\"fake\":\"payload\"}",
            "回放真源的关键字段，丢了就只能落回向量库");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void OldStyleRecord_WithoutSerialized_IsStillReadable()
    {
        var dir = NewDir();
        const string sid = "s-old";
        // ① 新代码写的（显式带 serialized 载荷；Msg() 辅助方法不带，别用它）
        AgentSessionLog.RecordMessages(sid, "db-old", [new MessageSnapshot("user", "新代码写的", [], "{}")], dir);

        // ② 手工追加一条 schema 2 形态的旧记录（无 serialized 字段）
        File.AppendAllText(Path.Combine(dir, $"{sid}.messages.jsonl"),
            "{\"kind\":\"message\",\"msgId\":\"abc\",\"at\":\"2026-11-15T00:00:00Z\","
            + "\"role\":\"assistant\",\"text\":\"老版本写的\",\"textChars\":5}\n");

        var msgs = AgentSessionLog.ReadMessages(sid, dir).Where(r => r.Kind == AgentLogKind.Message).ToList();
        msgs.Should().HaveCount(2, "坏行跳过策略同样适用于旧记录");
        msgs[0].Serialized.Should().NotBeNull();
        msgs[1].Serialized.Should().BeNull("旧记录没有这个字段，回放侧要据此整体落回向量库");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void FindSessionIdByDbKey_FindsAfterWrite()
    {
        var dir = NewDir();
        const string sid = "s-link-777";

        AgentSessionLog.FindSessionIdByDbKey("db-nobody").Should().BeNull("没写过就不该找到");
        AgentSessionLog.RecordMessages(sid, "db-link-777", [Msg("user", "hi")], dir);

        AgentSessionLog.FindSessionIdByDbKey("db-link-777", dir).Should().Be(sid,
            "回放侧只有 dbKey，必须能反查到会话文件");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void Purge_InvalidatesDbKeyLookup()
    {
        var dir = NewDir();
        const string sid = "s-purge";
        AgentSessionLog.RecordMessages(sid, "db-purge", [Msg("user", "hi")], dir);
        AgentSessionLog.FindSessionIdByDbKey("db-purge", dir).Should().Be(sid);

        AgentSessionLog.Purge(sid, dir);

        AgentSessionLog.FindSessionIdByDbKey("db-purge", dir).Should().BeNull(
            "删掉的会话不能再被回放侧找到，否则等于删除是假的");

        Directory.Delete(dir, true);
    }
}
