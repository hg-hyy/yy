// ─────────────────────────────────────────────────────────────────────────────
// CompactionPersistTests —— 摘要落盘（2026-11-16，借鉴 pi「压缩是一条事件」）
//
// 补的是什么：`CompactionMemoCache` 是进程内记忆 ⇒ 进程一重启就空，
// 同一份历史会**再跑一次摘要**（一次完整 LLM 调用），且崩溃重放拿不到同一份结果。
//
// 这里钉住两件事：
//   ① 落盘的记录**能回灌、且回灌后仍要过同一套安全闸门**（不是"记了就能用"）；
//   ② 非 compact 记录的 JSON 形态一个字节都不变（老解析器不受影响）。
//
// ★ 最贵的错误是"回灌绕过校验"：那等于给复用开了一条后门，
//   一旦历史被裁过就会拿旧摘要盖住新内容 ⇒ 断言 3 比断言 1 更重要。
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Agent.Providers;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

public class CompactionPersistTests
{
    private const string Session = "sess-c";

    private static string NewTempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-compact-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private static ChatMessage M(ChatRole role, string text) => new(role, text);

    private static List<ChatMessage> FoldHead(IReadOnlyList<ChatMessage> input, int keepTail)
    {
        var list = new List<ChatMessage> { M(ChatRole.Assistant, "[摘要] 此前若干轮已折叠") };
        for (int i = Math.Max(0, input.Count - keepTail); i < input.Count; i++) list.Add(input[i]);
        return list;
    }

    // ── ① 回灌之后确实能复用 ──────────────────────────────────────────────────

    [Fact]
    public void Restored_Memo_IsReusableAsIdentical()
    {
        var cache = new CompactionMemoCache();
        var input = new List<ChatMessage> { M(ChatRole.User, "u1"), M(ChatRole.Assistant, "a1") };
        var output = FoldHead(input, keepTail: 1);
        var prints = CompactionMemoCache.Fingerprint(input);

        cache.Restore(Session, prints, output).Should().BeTrue();

        var reuse = cache.TryReuse(Session, input, prints, out var effective);

        reuse.Should().Be(CompactionMemoCache.Reuse.Identical);
        effective.Should().BeSameAs(output, "回灌的作用就是让第一次读不用再跑一次摘要");
    }

    /// <summary>
    /// 模拟「压过一次 → 进程退出 → 重新启动」：新对象、空记忆，只靠日志回灌，
    /// 第一次读就该直接命中 —— 这正是这一项存在的理由（省掉一次完整 LLM 调用）。
    /// </summary>
    [Fact]
    public void SimulatedRestart_ReusesThePersistedResult()
    {
        var root = NewTempRoot();
        try
        {
            var input = new List<ChatMessage> { M(ChatRole.User, "u1"), M(ChatRole.Assistant, "a1") };
            var output = FoldHead(input, keepTail: 1);
            var prints = CompactionMemoCache.Fingerprint(input);

            // ── 第一个进程：压完落盘 ──
            AgentSessionLog.RecordCompaction(Session, new AgentTurnRecord
            {
                InputPrints = [.. prints],
                CompactedMessages = JsonSerializer.Serialize(output, VectorChatHistoryProvider._jsonoptions),
                MsgBefore = input.Count,
                MsgAfter = output.Count,
            }, root);

            // ── 第二个进程：全新对象，记忆为空 ──
            var fresh = new CompactionMemoCache();
            var last = AgentSessionLog.ReadLastCompaction(Session, root)!;
            var restored = JsonSerializer.Deserialize<List<ChatMessage>>(
                last.CompactedMessages!, VectorChatHistoryProvider._jsonoptions)!;

            fresh.Restore(Session, last.InputPrints!, restored).Should().BeTrue();
            fresh.TryReuse(Session, input, prints, out var effective)
                .Should().Be(CompactionMemoCache.Reuse.Identical, "重启后第一次读就该命中，不再跑摘要");
            effective.Should().BeSameAs(restored);
        }
        finally { Cleanup(root); }
    }

    // ── ② 回灌不得覆盖更新的记忆 ──────────────────────────────────────────────

    [Fact]
    public void Restore_RefusesToOverwriteANewerMemo()
    {
        var cache = new CompactionMemoCache();
        var older = new List<ChatMessage> { M(ChatRole.User, "old") };
        var newer = new List<ChatMessage> { M(ChatRole.User, "new") };

        cache.Store(Session, CompactionMemoCache.Fingerprint(older), older);

        cache.Restore(Session, CompactionMemoCache.Fingerprint(newer), newer).Should().BeFalse();

        var prints = CompactionMemoCache.Fingerprint(older);
        cache.TryReuse(Session, older, prints, out var effective)
            .Should().Be(CompactionMemoCache.Reuse.Identical);
        effective.Should().BeSameAs(older, "内存里那份比日志那份新，不能被回灌顶掉");
    }

    // ── ③ ★ 回灌只是"把记忆放回去"，不能绕过校验 ─────────────────────────────
    [Fact]
    public void Restored_Memo_StillRefusesWhenHistoryWasTrimmed()
    {
        var cache = new CompactionMemoCache();
        var full = new List<ChatMessage>
        {
            M(ChatRole.User, "u1"), M(ChatRole.Assistant, "a1"), M(ChatRole.User, "u2"),
        };
        var output = FoldHead(full, keepTail: 1);
        cache.Restore(Session, CompactionMemoCache.Fingerprint(full), output).Should().BeTrue();

        // 头部被 TrimToBudget 削掉一条 ⇒ 指纹前缀不再对得上
        var trimmed = full.Skip(1).ToList();
        var reuse = cache.TryReuse(Session, trimmed, CompactionMemoCache.Fingerprint(trimmed), out var effective);

        reuse.Should().Be(CompactionMemoCache.Reuse.None);
        effective.Should().BeNull("历史变了就必须重压，回灌不是免检通道");
    }

    // ── ④ 落盘 / 读回往返 ────────────────────────────────────────────────────

    [Fact]
    public void RecordCompaction_RoundTrips_WithPrintsAndPayload()
    {
        var root = NewTempRoot();
        try
        {
            var input = new List<ChatMessage> { M(ChatRole.User, "u1"), M(ChatRole.Assistant, "a1") };
            var output = FoldHead(input, keepTail: 1);
            var prints = CompactionMemoCache.Fingerprint(input);

            AgentSessionLog.RecordCompaction(Session, new AgentTurnRecord
            {
                InputPrints = [.. prints],
                CompactedMessages = JsonSerializer.Serialize(output, VectorChatHistoryProvider._jsonoptions),
                MsgBefore = input.Count,
                MsgAfter = output.Count,
            }, root);

            var last = AgentSessionLog.ReadLastCompaction(Session, root);

            last.Should().NotBeNull();
            last!.MsgBefore.Should().Be(2);
            last.MsgAfter.Should().Be(2, "折叠后是 [摘要] + 尾巴 1 条");
            last.InputPrints.Should().Equal(prints);

            var restored = JsonSerializer.Deserialize<List<ChatMessage>>(
                last.CompactedMessages!, VectorChatHistoryProvider._jsonoptions)!;
            restored.Should().HaveCount(2);
            restored[0].Text.Should().Contain("摘要");
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void RecordCompaction_TakesTheLastOne()
    {
        var root = NewTempRoot();
        try
        {
            for (int round = 1; round <= 3; round++)
            {
                AgentSessionLog.RecordCompaction(Session, new AgentTurnRecord
                {
                    InputPrints = [round],
                    CompactedMessages = $"[{{\"n\":{round}}}]",
                    MsgBefore = round,
                    MsgAfter = round,
                }, root);
            }

            AgentSessionLog.ReadLastCompaction(Session, root)!.MsgBefore.Should().Be(3);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void RecordCompaction_RejectsEmptyPayload()
    {
        var root = NewTempRoot();
        try
        {
            AgentSessionLog.RecordCompaction(Session, new AgentTurnRecord { InputPrints = [1] }, root);
            AgentSessionLog.RecordCompaction(Session, new AgentTurnRecord { CompactedMessages = "[]" }, root);

            AgentSessionLog.ReadLastCompaction(Session, root).Should().BeNull("缺一半的记录无法回灌，写进去只会误导");
        }
        finally { Cleanup(root); }
    }

    // ── ⑤ 既有行的形态不变 ───────────────────────────────────────────────────

    [Fact]
    public void NonCompactionRecord_WritesNoCompactionFields()
    {
        var root = NewTempRoot();
        try
        {
            AgentSessionLog.RecordEnd(Session, new AgentTurnRecord
            {
                At = DateTimeOffset.Now,
                StopReason = "completed",
            }, root);

            var line = File.ReadAllLines(AgentSessionLog.PathOf(Session, root)).Last();

            line.Should().NotContain("inputPrints");
            line.Should().NotContain("\"compacted\"");
            line.Should().NotContain("msgBefore");
            line.Should().NotContain("access", "审批字段同样只出现在 approval 行");
        }
        finally { Cleanup(root); }
    }
}
