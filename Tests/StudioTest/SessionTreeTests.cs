using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 会话树（2026-11-16）：游标 + <c>ReadPath</c> + fork。
///
/// 数据一直是对的（每条消息都有 msgId/parentId），错的是**读法**：按行序读只在
/// 线性会话里恰好等于因果序。这里钉住三件事：
///   ① 切了游标之后，读出来的是**那条分支**，不是文件里的所有行；
///   ② 游标必须指向真实存在的消息（否则下一次追加会长出回溯不到根的孤链）；
///   ③ fork 到新会话要重新分配 msgId，且绝不往已有内容的文件里塞。
/// </summary>
public class SessionTreeTests
{
    private static string NewTempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-tree-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Append(string sid, string root, params string[] texts)
        => AgentSessionLog.RecordMessages(sid, "db-" + sid,
            texts.Select(t => new MessageSnapshot("user", t, Array.Empty<string>())).ToList(), root);

    private static List<string> PathTexts(string sid, string root, string? leaf = null)
        => AgentSessionLog.ReadPath(sid, leaf, root).Select(r => r.Text ?? "").ToList();

    // ── ① 游标切换后读的是分支 ────────────────────────────────────────────────

    [Fact]
    public void SelectLeaf_FollowsTheChosenBranch_NotTheFileOrder()
    {
        var root = NewTempRoot();
        try
        {
            Append("t1", root, "A", "B", "C");
            var messages = AgentSessionLog.ReadMessages("t1", root);
            var firstId = messages.First(m => m.Kind == AgentLogKind.Message).MsgId!;

            // 线性会话：路径 == 行序（这就是以前看不出问题的原因）
            PathTexts("t1", root).Should().Equal("A", "B", "C");

            AgentSessionLog.SelectLeaf("t1", firstId, root).Should().BeTrue();
            Append("t1", root, "D", "E");   // 分支长在 A 之后

            // 读路径只包含这条分支；行序里 B、C 还在文件里，但不在路径上
            PathTexts("t1", root).Should().Equal(new[] { "A", "D", "E" },
                "★ 这就是把读法修对的意义：行序会把 A B C D E 拼成一段不存在的对话");

            AgentSessionLog.ReadMessages("t1", root)
                .Count(m => m.Kind == AgentLogKind.Message).Should().Be(5, "历史一条都没删（只追加）");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void ReadLeaf_ReturnsTheLatestCursor()
    {
        var root = NewTempRoot();
        try
        {
            Append("t2", root, "A", "B");
            AgentSessionLog.ReadLeaf("t2", root).Should().BeNull("没写过游标事件时不许凭空造一个");

            var firstId = AgentSessionLog.ReadMessages("t2", root).First().MsgId!;
            AgentSessionLog.SelectLeaf("t2", firstId, root);
            AgentSessionLog.ReadLeaf("t2", root).Should().Be(firstId);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void SelectLeaf_RejectsIdsThatNeverLanded()
    {
        var root = NewTempRoot();
        try
        {
            Append("t3", root, "A");
            var before = File.ReadAllText(AgentSessionLog.MessagesPathOf("t3", root));

            AgentSessionLog.SelectLeaf("t3", "no-such-id", root).Should().BeFalse();
            AgentSessionLog.SelectLeaf("t3", null, root).Should().BeFalse();
            AgentSessionLog.SelectLeaf("no-such-session", "x", root).Should().BeFalse();

            File.ReadAllText(AgentSessionLog.MessagesPathOf("t3", root))
                .Should().Be(before, "拒绝时一个字节都不该写");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ── ② 老文件 / 断链：不猜，只截断 ─────────────────────────────────────────

    [Fact]
    public void LegacyFile_WithoutCursorReadsLikeRowOrder()
    {
        var root = NewTempRoot();
        try
        {
            Append("t4", root, "A", "B", "C");
            // 没有任何 session/leaf 事件 ⇒ 推导末端 = 最后一条
            PathTexts("t4", root).Should().Equal("A", "B", "C");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void BrokenChain_TruncatesInsteadOfInventingHistory()
    {
        var root = NewTempRoot();
        try
        {
            Append("t5", root, "A", "B");

            var path = AgentSessionLog.MessagesPathOf("t5", root);
            var lines = File.ReadAllLines(path).ToList();
            lines.Add("{\"kind\":\"message\",\"msgId\":\"orphan\",\"parentId\":\"missing-parent\",\"role\":\"user\",\"text\":\"孤儿\"}");
            File.WriteAllLines(path, lines);

            // 显式从孤儿回溯：父节点不存在 ⇒ 停在那里，只返回孤儿本身
            PathTexts("t5", root, "orphan").Should().Equal("孤儿");
            // 不带游标时末端推导落在孤儿上，同样不会把 A/B 硬接上去
            PathTexts("t5", root).Should().Equal("孤儿");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ── ③ fork 到新会话 ──────────────────────────────────────────────────────

    [Fact]
    public void ForkToNewSession_CopiesTheBranchWithFreshIds()
    {
        var root = NewTempRoot();
        try
        {
            Append("src", root, "A", "B");
            var firstId = AgentSessionLog.ReadMessages("src", root).First(m => m.Kind == AgentLogKind.Message).MsgId!;
            AgentSessionLog.SelectLeaf("src", firstId, root);
            Append("src", root, "C");          // 分支：A → C

            var copied = AgentSessionLog.ForkToNewSession("src", null, "dst", "db-dst", root);

            copied.Should().Be(2);
            PathTexts("dst", root).Should().Equal(new[] { "A", "C" }, "复制的是那条分支，不是整份文件");
            AgentSessionLog.ReadSessionLink("dst", root).Should().Be("db-dst");

            var srcIds = AgentSessionLog.ReadPath("src", null, root).Select(r => r.MsgId).ToList();
            var dstIds = AgentSessionLog.ReadPath("dst", null, root).Select(r => r.MsgId).ToList();
            dstIds.Should().NotIntersectWith(srcIds,
                "★ 重新分配 msgId：否则两边继续追加时会把对方的消息当父节点");
            AgentSessionLog.ReadPath("dst", null, root).Select(r => r.ParentId).Should()
                .Equal(new string?[] { null, dstIds[0] }, "新文件里必须是一条自洽的链");

            AgentSessionLog.ForkToNewSession("src", null, "dst", null, root)
                .Should().Be(0, "目标已有内容 ⇒ 拒绝，往别人会话里塞历史比失败更糟");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void ForkToNewSession_RefusesSelfAndEmptySources()
    {
        var root = NewTempRoot();
        try
        {
            Append("same", root, "A");
            AgentSessionLog.ForkToNewSession("same", null, "same", null, root).Should().Be(0);
            AgentSessionLog.ForkToNewSession("missing", null, "new-one", null, root).Should().Be(0);
            File.Exists(AgentSessionLog.MessagesPathOf("new-one", root)).Should().BeFalse();
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
