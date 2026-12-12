using Agent.Providers;
using Core.Context;
using Core.Models;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 窗口轮换 + 外部笔记(2026-11-18,审计阶段三第 9 条).
///
/// <para>要证明四件事:
/// ① 被裁掉的旧段落**真的存下来了**(不是"压缩后消失");
/// ② 桩在窗口头部,且**不改变保留集**(切点规则仍只有一处);
/// ③ 太小 / 没会话 id / 存不进 ⇒ 行为与旧实现逐字一致;
/// ④ 同一段内容重复归档是幂等的(重启,重试不该产生两份).</para>
/// </summary>
public class ContextRotationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ts-notes-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _session = "ut_note_" + Guid.NewGuid().ToString("N")[..6];

    public ContextRotationTests() => ContextNoteStore.RootOverride = _root;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        ContextNoteStore.RootOverride = null;
    }

    // ── 存储 ─────────────────────────────────────────────────────

    [Fact]
    public void AddThenIndexThenRead()
    {
        var note = ContextNoteStore.Add(_session, "早前的排查", "第一段内容\n第二段内容", messages: 3);

        note.Should().NotBeNull();
        note!.Id.Should().StartWith("note-");

        var index = ContextNoteStore.Index(_session);
        index.Should().ContainSingle();
        index[0].Title.Should().Be("早前的排查");
        index[0].Messages.Should().Be(3);

        ContextNoteStore.Read(_session, note.Id).Should().Contain("第二段内容");
    }

    [Fact]
    public void SameContentIsIdempotent()
    {
        var a = ContextNoteStore.Add(_session, "t", "同样的内容");
        var b = ContextNoteStore.Add(_session, "t", "同样的内容");

        a!.Id.Should().Be(b!.Id, "重启/重试会把同一段内容归档两次，id 必须由内容决定");
        ContextNoteStore.Index(_session).Should().ContainSingle("索引读时按 id 去重");
    }

    [Fact]
    public void SessionScoped()
    {
        var note = ContextNoteStore.Add(_session, "t", "内容");

        ContextNoteStore.Index("another").Should().BeEmpty();
        ContextNoteStore.Read("another", note!.Id).Should().BeNull("笔记按会话隔离，A 的笔记不该被 B 读到");
    }

    [Fact]
    public void OversizedNoteIsCapped()
    {
        var huge = new string('x', ContextNoteStore.MaxNoteChars + 1000);
        var note = ContextNoteStore.Add(_session, "t", huge);

        note!.Chars.Should().BeLessThanOrEqualTo(ContextNoteStore.MaxNoteChars + 40);
        ContextNoteStore.Read(_session, note.Id).Should().Contain("超长已截断");
    }

    [Fact]
    public void MissingInputsReturnNull()
    {
        ContextNoteStore.Add("", "t", "x").Should().BeNull();
        ContextNoteStore.Add(_session, "t", "").Should().BeNull();
        ContextNoteStore.Add(_session, "t", "x").Should().NotBeNull();
    }

    // ── 桩 ───────────────────────────────────────────────────────

    [Fact]
    public void SmallDropIsNotRotated()
    {
        var lines = new[] { "很短的一段" };

        WindowRotation.PersistIfWorthwhile(lines, _session).Should().BeNull("几百字留个桩，桩比内容还贵");
    }

    [Fact]
    public void NoSessionMeansNoRotation()
    {
        var lines = Enumerable.Repeat(new string('x', 500), 10).ToArray();

        WindowRotation.PersistIfWorthwhile(lines, null).Should().BeNull("没有会话键就存不进任何会话，宁可不动");
        WindowRotation.PersistIfWorthwhile(lines, "  ").Should().BeNull();
    }

    [Fact]
    public void BigDropBecomesNoteAndStub()
    {
        var lines = Enumerable.Range(0, 20).Select(i => $"**user**：第 {i} 段，内容" + new string('x', 200)).ToArray();

        var stub = WindowRotation.PersistIfWorthwhile(lines, _session, out var note);

        stub.Should().NotBeNull();
        note.Should().NotBeNull();
        stub.Should().Contain(note!.Id, "桩里必须给出 id，否则取不回来");
        stub.Should().Contain("ReadContextNote");
        stub.Should().Contain("不要凭记忆复述");
        stub!.Length.Should().BeLessThanOrEqualTo(WindowRotation.MaxStubChars + 1);
    }

    // ── 与裁剪的接缝 ─────────────────────────────────────────────

    private static List<ChatMessage> History(int turns, int charsPerMessage)
    {
        var list = new List<ChatMessage>();
        for (int i = 0; i < turns; i++)
        {
            list.Add(new ChatMessage(ChatRole.User, $"第 {i} 轮：" + new string('中', charsPerMessage)));
            list.Add(new ChatMessage(ChatRole.Assistant, $"回答 {i}：" + new string('中', charsPerMessage)));
        }
        return list;
    }

    [Fact]
    public void UnderBudget_NoStubAndNothingLost()
    {
        var messages = History(2, 50);

        var kept = VectorChatHistoryProvider.TrimToBudget(messages, 100_000, _session);

        kept.Should().BeSameAs(messages, "没超预算时一行都不该动");
        ContextNoteStore.Index(_session).Should().BeEmpty();
    }

    [Fact]
    public void OverBudget_KeepsSameTail_ButAddsStub()
    {
        var messages = History(20, 500);

        var withoutNotes = VectorChatHistoryProvider.TrimToBudget(messages, 4_000);
        var withNotes = VectorChatHistoryProvider.TrimToBudget(messages, 4_000, _session);

        withNotes.Count.Should().Be(withoutNotes.Count + 1, "**只多一条桩**：保留集与旧实现一致");
        withNotes[0].Role.Should().Be(ChatRole.User);
        withNotes[0].Text.Should().Contain("[窗口轮换]");
        withNotes[0].Text.Should().Contain("ReadContextNote");

        // 尾巴逐条相同(切点没有因为轮换而改变)
        withNotes.Skip(1).Select(m => m.Text).Should().Equal(withoutNotes.Select(m => m.Text));

        ContextNoteStore.Index(_session).Should().ContainSingle("被裁掉的那段要真的存下来");
    }

    [Fact]
    public void OverBudget_WithoutSessionKey_IsUnchanged()
    {
        var messages = History(20, 500);

        var a = VectorChatHistoryProvider.TrimToBudget(messages, 4_000);
        var b = VectorChatHistoryProvider.TrimToBudget(messages, 4_000, null);

        b.Select(m => m.Text).Should().Equal(a.Select(m => m.Text), "没有会话键时行为必须与旧实现逐字一致");
    }

    [Fact]
    public void RepeatedTrimmingDoesNotPileUpNotes()
    {
        var messages = History(20, 500);

        VectorChatHistoryProvider.TrimToBudget(messages, 4_000, _session);
        VectorChatHistoryProvider.TrimToBudget(messages, 4_000, _session);

        ContextNoteStore.Index(_session).Should().ContainSingle("同一份历史裁两次，笔记 id 相同 ⇒ 只有一份");
    }

    // ── 分页读(2026-11-30)─────────────────────────────────────────
    //
    // 这一组守的是"轮换省下的预算不能在自己手里烧回去":
    // 笔记上限 20 万字、窗口预算 1.2 万字,整份读回必然超限.

    [Fact]
    public void ReadSlice_PagesWithoutLossOrOverlap()
    {
        var body = string.Concat(Enumerable.Range(0, 50).Select(i => $"第 {i} 段内容;"));
        var note = ContextNoteStore.Add(_session, "分页", body)!;

        var first = ContextNoteStore.ReadSlice(_session, note.Id, 0, 100)!;
        first.Text.Length.Should().Be(100);
        first.HasMore.Should().BeTrue();
        first.NextOffset.Should().Be(100, "不给 nextOffset，模型会自己猜，然后读到重复段落");

        // 逐页拼回去必须与原文完全一致(不能丢字,也不能重叠)
        var rebuilt = new System.Text.StringBuilder();
        int offset = 0, guard = 0;
        while (guard++ < 1000)
        {
            var slice = ContextNoteStore.ReadSlice(_session, note.Id, offset, 100)!;
            rebuilt.Append(slice.Text);
            if (!slice.HasMore) break;
            offset = slice.NextOffset;
        }

        rebuilt.ToString().Should().EndWith(body, "分页拼回必须与原文逐字一致（不丢字、不重叠）");
    }

    [Fact]
    public void ReadSlice_LastPageHasNoMore()
    {
        var note = ContextNoteStore.Add(_session, "短", "一二三四五")!;

        var slice = ContextNoteStore.ReadSlice(_session, note.Id, 0, 100)!;

        slice.HasMore.Should().BeFalse();
        slice.NextOffset.Should().Be(-1);
        slice.Text.Should().Contain("一二三四五");
    }

    [Fact]
    public void ReadSlice_ClampsOutOfRangeOffset()
    {
        var note = ContextNoteStore.Add(_session, "t", "abcdefghij")!;

        // offset 越界不该返回空(模型手算 offset 很容易偏),给最后一段
        var slice = ContextNoteStore.ReadSlice(_session, note.Id, 99_999, 100)!;

        slice.Text.Should().NotBeNullOrEmpty();
        slice.Offset.Should().BeLessThan(slice.Total);
    }

    [Fact]
    public void Read_WithoutPaging_StillReturnsWholeNote()
    {
        var note = ContextNoteStore.Add(_session, "t", "完整内容")!;

        ContextNoteStore.Read(_session, note.Id).Should().Contain("完整内容", "老调用方(测试/诊断)仍要能整份读");
    }

    // ── 检索(2026-11-30)───────────────────────────────────────────

    [Fact]
    public void Search_FindsTermAndReturnsUsableOffset()
    {
        var a = ContextNoteStore.Add(_session, "第一次排查", "今天部署时 4921 端口被占用，杀掉进程后恢复")!;
        var b = ContextNoteStore.Add(_session, "第二次排查", "日志里没有 socket 相关报错，怀疑是证书链")!;

        var hits = ContextNoteStore.Search(_session, "4921 端口");

        hits.Should().NotBeEmpty();
        hits[0].Note.Id.Should().Be(a.Id, "命中两个词的那条要排在前面");
        hits.Should().NotContain(h => h.Note.Id == b.Id, "没命中的笔记不该出现在结果里");

        // offset 必须能直接拿去续读,并且落点附近就是关键词
        var slice = ContextNoteStore.ReadSlice(_session, hits[0].Note.Id, hits[0].Offset, 60)!;
        slice.Text.Should().Contain("4921");
    }

    [Fact]
    public void Search_NoHitReturnsEmpty_NotFabricated()
    {
        _ = ContextNoteStore.Add(_session, "t", "只有这段内容");

        ContextNoteStore.Search(_session, "完全不存在的东西").Should().BeEmpty("没命中就是没命中，不能让模型顺势编");
    }

    [Fact]
    public void Search_IgnoresSingleCharTerms()
    {
        _ = ContextNoteStore.Add(_session, "t", "端口 8080 被占用");

        ContextNoteStore.Search(_session, "端").Should().BeEmpty("一个字的关键词命中率太低，只会把噪声排前面");
    }

    // ── 回收(2026-11-30)───────────────────────────────────────────

    [Fact]
    public void Purge_RemovesWholeSessionDirectory()
    {
        var note = ContextNoteStore.Add(_session, "t", "要删掉的内容")!;

        ContextNoteStore.Purge(_session);

        Directory.Exists(ContextNoteStore.DirOf(_session)).Should().BeFalse();
        ContextNoteStore.Index(_session).Should().BeEmpty();
        ContextNoteStore.Read(_session, note.Id).Should().BeNull("会话删了，笔记也必须没了");
    }

    [Fact]
    public void RepeatedAdd_WritesOneIndexLineOnly()
    {
        var text = string.Join("\n", Enumerable.Range(0, 10).Select(i => $"第 {i} 段" + new string('x', 300)));

        for (var i = 0; i < 5; i++) ContextNoteStore.Add(_session, "t", text);

        var lines = File.ReadAllLines(ContextNoteStore.IndexPath(_session)).Where(l => l.Trim().Length > 0).Count();
        lines.Should().Be(1, "一轮工具循环会读 N 次历史,每次都写一行索引 ⇒ 索引无界增长");
        ContextNoteStore.Index(_session).Should().ContainSingle();
    }

    [Fact]
    public void ExpiredNote_BodyIsSwept_IndexKeepsRow()
    {
        var note = ContextNoteStore.Add(_session, "旧笔记", "过期内容")!;
        var file = Path.Combine(ContextNoteStore.DirOf(_session), note.File);

        // 把索引里的时间改成 31 天前(保留期 30 天),下一次 Add 会顺带清理。
        // 直接重写整行,避免依赖 DateTime 的序列化格式(带小数秒与偏移)。
        var stale = "{\"id\":\"" + note.Id + "\",\"title\":\"旧笔记\",\"at\":\""
                    + DateTime.Now.AddDays(-31).ToString("O") + "\",\"chars\":4,\"messages\":0,"
                    + "\"head\":\"\",\"file\":\"" + note.File + "\"}";
        File.WriteAllLines(ContextNoteStore.IndexPath(_session), [stale]);

        ContextNoteStore.Add(_session, "新笔记", new string('y', 100));

        File.Exists(file).Should().BeFalse("RetentionDays 不能只是个没人执行的常量");
        ContextNoteStore.Read(_session, note.Id).Should().BeNull("过期笔记读不回来，模型会得到「找不到」而不是旧内容");
    }

    // ── 会话作用域(2026-11-30)─────────────────────────────────────
    //
    // `AgentPlanMode.CurrentSessionId` 是进程级静态委托,Web 多会话并存时会被最后构造的
    // Agent 覆盖 ⇒ 工具拿着别人的会话 id 读笔记 = 跨用户看对话.运行期用 AsyncLocal 兜住.

    [Fact]
    public void AgentSessionScope_NestsAndRestores()
    {
        Core.Models.AgentSessionScope.Current.Should().BeNull("不在运行作用域内应为 null");

        using (Core.Models.AgentSessionScope.Use("session-a"))
        {
            Core.Models.AgentSessionScope.Current.Should().Be("session-a");

            using (Core.Models.AgentSessionScope.Use("session-b"))
            {
                Core.Models.AgentSessionScope.Current.Should().Be("session-b", "内层作用域应覆盖外层");
            }

            Core.Models.AgentSessionScope.Current.Should().Be("session-a", "内层退出必须还原，否则会话串写");
        }

        Core.Models.AgentSessionScope.Current.Should().BeNull();
    }

    [Fact]
    public async Task AgentSessionScope_FlowsAcrossAwait()
    {
        using var scope = Core.Models.AgentSessionScope.Use("session-x");

        await Task.Yield();

        Core.Models.AgentSessionScope.Current.Should().Be("session-x",
            "工具在 run 内部（await 之后）执行，作用域必须顺着 await 流下去");
    }
}

/// <summary>
/// 主动提前轮换（2026-12-02，审计 C2）。
///
/// <para>旧行为只在**撞满预算之后**才裁：每加一轮就从头部削一轮 ⇒ prompt 前缀每轮都变
/// （缓存全失效），而且每裁一点就存一条碎片笔记。现在到 75% 就一次性把最旧的若干整轮
/// 转存出去，留 25% 余量（滞回）。要证明四件事：</para>
/// <para>① 没到阈值**一个字都不动**（不能"刚开始聊就轮换"）；</para>
/// <para>② 到了阈值按**整轮**丢，剩余落到目标比例附近，头部有桩、笔记真存下来了；</para>
/// <para>③ 至少留 2 轮（只留最后一轮 = 把对话清空）；</para>
/// <para>④ 关闭（100%）/ 没有会话键 / 太小 ⇒ 行为与旧实现逐字一致。</para>
/// </summary>
public class EarlyRotationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ts-early-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _session = "ut_early_" + Guid.NewGuid().ToString("N")[..6];

    public EarlyRotationTests() => ContextNoteStore.RootOverride = _root;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        ContextNoteStore.RootOverride = null;
    }

    /// <summary>造 <paramref name="turns"/> 轮对话，每轮一条 user（<paramref name="chars"/> 字）。</summary>
    private static List<ChatMessage> Turns(int turns, int chars)
        => Enumerable.Range(0, turns)
            .Select(i => new ChatMessage(ChatRole.User, $"第{i}轮：" + new string('中', chars)))
            .ToList();

    [Fact]
    public void BelowThreshold_DoesNotTouchAnything()
    {
        var messages = Turns(4, 500);   // ≈ 2000 字，远低于 12000×75%

        var cut = VectorChatHistoryProvider.FindEarlyRotationCut(
            messages, tokenBudget: 12_000, triggerPercent: 75, out _, out _);

        cut.Should().Be(0, "没到阈值就轮换 = 模型连刚说过的话都看不到");
    }

    [Fact]
    public void AboveThreshold_RotatesWholeTurns_AndLandsNearTarget()
    {
        // 10 轮 × 1000 字 ≈ 10320（含每消息 32 开销），预算 12000
        // 触发 75% = 9000；目标 50% = 6000 ⇒ 需要丢 5 轮（剩 5160）
        var messages = Turns(10, 1000);

        var result = VectorChatHistoryProvider.ApplyEarlyRotation(
            messages, tokenBudget: 12_000, triggerPercent: 75, sessionKey: _session, out var report);

        report.Cut.Should().BeGreaterThan(0, "超过 75% 必须轮换");
        report.DroppedTurns.Should().Be(5);
        result.Count.Should().Be(10 - 5 + 1, "5 轮保留 + 1 条桩");

        result[0].Role.Should().Be(ChatRole.User);
        result[0].Text.Should().Contain("[窗口轮换]", "窗口头部必须留一句可执行的索引桩");
        result[0].Text.Should().Contain("ReadContextNote", "桩要告诉模型怎么取回原话");

        report.NoteId.Should().NotBeNullOrEmpty();
        ContextNoteStore.Index(_session).Should().ContainSingle("被转存的那段必须真的落盘");
        ContextNoteStore.Read(_session, report.NoteId!).Should().Contain("第0轮",
            "转存的必须是**最旧**那几轮");

        report.CharsAfter.Should().BeLessThan(report.CharsBefore);
        report.CharsAfter.Should().BeLessThanOrEqualTo(6000 + 1032,
            "要落到目标比例附近（允许一轮的误差），否则下一轮又触发");
    }

    [Fact]
    public void NeverDropsBelowTwoTurns()
    {
        // 3 轮 × 5000 字：即使丢到只剩 2 轮仍超目标，也不能再丢
        var messages = Turns(3, 5000);

        var result = VectorChatHistoryProvider.ApplyEarlyRotation(
            messages, tokenBudget: 12_000, triggerPercent: 75, sessionKey: _session, out var report);

        report.DroppedTurns.Should().Be(1, "最多只能丢到剩 2 轮");
        result.Count.Should().Be(3, "2 轮保留 + 1 条桩");
    }

    [Fact]
    public void DisabledAt100Percent_BehavesLikeOldCode()
    {
        var messages = Turns(20, 2000);   // 远超预算

        var cut = VectorChatHistoryProvider.FindEarlyRotationCut(
            messages, tokenBudget: 12_000, triggerPercent: 100, out _, out _);

        cut.Should().Be(0, "100 = 关闭：退回「撞满预算才裁」的旧行为");
    }

    [Fact]
    public void NoSessionKey_ReturnsOriginalList()
    {
        var messages = Turns(10, 1000);

        var result = VectorChatHistoryProvider.ApplyEarlyRotation(
            messages, tokenBudget: 12_000, triggerPercent: 75, sessionKey: null, out var report);

        report.Cut.Should().Be(0, "没有会话键就存不进笔记 ⇒ 不许留一个取不回来的桩");
        result.Should().BeSameAs(messages, "失败必须原样返回，不能悄悄丢掉历史");
    }

    [Fact]
    public void OnlyTwoTurns_IsNeverRotated()
    {
        var messages = Turns(2, 20_000);   // 两轮就超预算，但丢一轮等于清空对话

        var cut = VectorChatHistoryProvider.FindEarlyRotationCut(
            messages, tokenBudget: 12_000, triggerPercent: 75, out _, out _);

        cut.Should().Be(0);
    }

    [Fact]
    public void TriggerPercent_IsClamped_AndTargetHasHysteresis()
    {
        AiModelLimits.ClampRotationTriggerPercent(10).Should().Be(50, "低于 50 等于刚开始聊就轮换");
        AiModelLimits.ClampRotationTriggerPercent(0).Should().Be(75, "<=0 视同未填");
        AiModelLimits.ClampRotationTriggerPercent(150).Should().Be(100, ">=100 一律当关闭");

        AiModelLimits.HistoryRotationTargetPercent(75).Should().Be(50, "滞回 25 个百分点");
        AiModelLimits.HistoryRotationTargetPercent(100).Should().Be(75);
    }
}
