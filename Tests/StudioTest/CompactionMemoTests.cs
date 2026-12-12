// ─────────────────────────────────────────────────────────────────────────────
// CompactionMemoTests —— 压缩结果记忆（2026-11-16，C1 残留补刀）
//
// 补的是什么：C1 之后压缩是纯函数，历史一旦越过摘要阈值，**每一次服务调用**都会
// 拿同一段旧历史重跑一次摘要（一次完整 LLM 调用）。一轮 10 次工具调用 = 10 次摘要。
//
// 这里钉住"记忆只认可证明安全的两形态"，以及**放行与拒绝的边界**：
//   · 完全相同 ⇒ 直接复用，管线都不用跑；
//   · 追加式增长（上次输入是本次前缀 + 上次输出保留了尾巴）⇒ 用上次输出当头部；
//   · 头部被裁过 / 尾巴被删过 / 换了会话 ⇒ 一律不复用（宁可多压一次，不能压错）。
//
// ★ 最贵的错误是"误判为可复用" ⇒ 下面 3 条拒绝用例比 2 条放行用例更重要。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Providers;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

public class CompactionMemoTests
{
    private const string SessionA = "sess-a";
    private const string SessionB = "sess-b";

    private static ChatMessage M(ChatRole role, string text) => new(role, text);

    private static long[] Print(IReadOnlyList<ChatMessage> messages)
        => CompactionMemoCache.Fingerprint(messages);

    /// <summary>把输入"折叠"成 [摘要] + 尾巴（模拟 ToolResultCompaction 的行为）。</summary>
    private static List<ChatMessage> FoldHead(IReadOnlyList<ChatMessage> input, int keepTail)
    {
        var list = new List<ChatMessage> { M(ChatRole.Assistant, "[摘要] 此前 N 轮已折叠") };
        for (int i = Math.Max(0, input.Count - keepTail); i < input.Count; i++)
            list.Add(input[i]);
        return list;
    }

    // ── 放行：两种安全形态 ────────────────────────────────────────────────

    [Fact]
    public void Identical_Input_ReusesWithoutTouchingThePipeline()
    {
        var cache = new CompactionMemoCache();
        var input = new List<ChatMessage> { M(ChatRole.User, "u1"), M(ChatRole.Assistant, "a1") };
        var output = FoldHead(input, keepTail: 1);

        cache.Store(SessionA, Print(input), output);

        var reuse = cache.TryReuse(SessionA, input, Print(input), out var effective);

        reuse.Should().Be(CompactionMemoCache.Reuse.Identical);
        effective.Should().BeSameAs(output, "完全相同就该直接返回上次的结果，连管线都不用跑");
    }

    [Fact]
    public void AppendOnly_Growth_ReusesCompactedHead_AndKeepsAppendedTail()
    {
        var cache = new CompactionMemoCache();

        // 第一轮：[u, a, t1] → 折叠成 [摘要, t1]
        var round1 = new List<ChatMessage> { M(ChatRole.User, "u"), M(ChatRole.Assistant, "a"), M(ChatRole.Tool, "t1") };
        var output1 = FoldHead(round1, keepTail: 1);
        cache.Store(SessionA, Print(round1), output1);

        // 第二轮：追加了 t2（同一轮的下一批工具回执）
        var t2 = M(ChatRole.Tool, "t2");
        var round2 = new List<ChatMessage>(round1) { t2 };

        var reuse = cache.TryReuse(SessionA, round2, Print(round2), out var effective);

        reuse.Should().Be(CompactionMemoCache.Reuse.AppendOnly);
        effective.Should().NotBeNull();
        effective!.Should().HaveCount(output1.Count + 1, "上次的折叠结果 + 新增的那一条");
        effective[0].Text.Should().Be("[摘要] 此前 N 轮已折叠", "头部已经是折叠后的形态，不该再摘要一遍");
        effective[^1].Should().BeSameAs(t2, "新增的尾部必须是原对象（后续要按引用配对/统计）");
    }

    [Fact]
    public void AppendOnly_RepeatedSameInput_BecomesIdenticalOnTheNextRound()
    {
        var cache = new CompactionMemoCache();

        var round1 = new List<ChatMessage> { M(ChatRole.User, "u"), M(ChatRole.Tool, "t1") };
        var output1 = FoldHead(round1, keepTail: 1);
        cache.Store(SessionA, Print(round1), output1);

        var round2 = new List<ChatMessage>(round1) { M(ChatRole.Tool, "t2") };
        cache.TryReuse(SessionA, round2, Print(round2), out var effective2).Should().Be(CompactionMemoCache.Reuse.AppendOnly);

        // 管线跑完 → Store(round2, output2)；下一次同样输入就该直接命中
        var output2 = FoldHead(effective2!, keepTail: 2);
        cache.Store(SessionA, Print(round2), output2);

        cache.TryReuse(SessionA, round2, Print(round2), out var again).Should().Be(CompactionMemoCache.Reuse.Identical);
        again.Should().BeSameAs(output2);
    }

    // ── 拒绝：三种"看起来能复用、实际会出错"的形态 ─────────────────────────

    [Fact]
    public void HeadTrimmedInput_IsRejected()
    {
        var cache = new CompactionMemoCache();

        var round1 = new List<ChatMessage> { M(ChatRole.User, "u1"), M(ChatRole.User, "u2"), M(ChatRole.Tool, "t1") };
        cache.Store(SessionA, Print(round1), FoldHead(round1, keepTail: 1));

        // TrimToBudget 从头部削掉一条 ⇒ 本次输入不是上次的前缀
        var round2 = round1.Skip(1).ToList();

        cache.TryReuse(SessionA, round2, Print(round2), out var effective)
            .Should().Be(CompactionMemoCache.Reuse.None,
                "头部被裁过 ⇒ 上次的摘要里含有已被裁掉的内容，拼进来等于把删掉的又塞回去");
        effective.Should().BeNull();
    }

    [Fact]
    public void OutputThatDroppedTheTail_IsRejected()
    {
        var cache = new CompactionMemoCache();

        var round1 = new List<ChatMessage> { M(ChatRole.User, "u"), M(ChatRole.Tool, "t1") };

        // 模拟滑动窗口 / 硬截断：输出把最后一条也删了
        var truncated = new List<ChatMessage> { M(ChatRole.Assistant, "[摘要]") };
        cache.Store(SessionA, Print(round1), truncated);

        var round2 = new List<ChatMessage>(round1) { M(ChatRole.Tool, "t2") };

        cache.TryReuse(SessionA, round2, Print(round2), out var effective)
            .Should().Be(CompactionMemoCache.Reuse.None,
                "上次输出连尾巴都删了 ⇒ 拼接会丢消息（t1 会消失），必须放弃复用");
        effective.Should().BeNull();
    }

    [Fact]
    public void DifferentSession_IsRejected()
    {
        var cache = new CompactionMemoCache();
        var input = new List<ChatMessage> { M(ChatRole.User, "u"), M(ChatRole.Assistant, "a") };
        cache.Store(SessionA, Print(input), FoldHead(input, keepTail: 1));

        cache.TryReuse(SessionB, input, Print(input), out var effective)
            .Should().Be(CompactionMemoCache.Reuse.None, "换会话必须重新压：历史完全不同");
        effective.Should().BeNull();
    }

    [Fact]
    public void ClearDropsEverything()
    {
        var cache = new CompactionMemoCache();
        var input = new List<ChatMessage> { M(ChatRole.User, "u") };
        cache.Store(SessionA, Print(input), FoldHead(input, keepTail: 1));
        cache.HasMemo.Should().BeTrue();

        cache.Clear();

        cache.HasMemo.Should().BeFalse();
        cache.SessionKey.Should().BeNull("删会话后不能把旧摘要带进新会话");
        cache.TryReuse(SessionA, input, Print(input), out _).Should().Be(CompactionMemoCache.Reuse.None);
    }

    // ── 指纹：必须能区分"看起来一样"的不同历史 ─────────────────────────────

    [Fact]
    public void Fingerprint_DistinguishesToolResultContent()
    {
        // ★ 工具回执的正文在 FunctionResultContent.Result 里，Text 是空的。
        //   只按 Text 算指纹的话，两条不同的工具结果会被判成"输入没变" ⇒ 复用错摘要。
        var a = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "结果 A")]);
        var b = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "结果 B")]);
        var sameAsA = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "结果 A")]);

        CompactionMemoCache.Print(a).Should().Be(CompactionMemoCache.Print(sameAsA), "内容相同必须同指纹");
        CompactionMemoCache.Print(a).Should().NotBe(CompactionMemoCache.Print(b), "内容不同必须不同指纹");
    }

    [Fact]
    public void Fingerprint_DistinguishesRoleAndCallId()
    {
        CompactionMemoCache.Print(M(ChatRole.User, "同一句"))
            .Should().NotBe(CompactionMemoCache.Print(M(ChatRole.Assistant, "同一句")),
                "角色不同 = 不同历史（否则 user/assistant 互换会被判成没变）");

        var call1 = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-A", "ReadFile")]);
        var call2 = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-B", "ReadFile")]);

        CompactionMemoCache.Print(call1).Should().NotBe(CompactionMemoCache.Print(call2),
            "CallId 不同 = 不同的工具轮");
    }

    // ── 接线：记忆必须真的被 provider 用上 ─────────────────────────────────

    [Fact]
    public void Provider_WiresTheMemoIntoTheCompactionPath()
    {
        var src = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Providers", "VectorChatHistoryProvider.cs"));

        src.Should().Contain("_compactionMemo.TryReuse(", "压缩前必须先问记忆");
        src.Should().Contain("_compactionMemo.Store(", "压完必须把结果记下来");
        src.Should().Contain("_compactionMemo.Clear();", "删会话必须清记忆（否则旧摘要会被拼进新历史）");
    }
}
