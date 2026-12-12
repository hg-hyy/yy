using System;
using System.IO;
using System.Linq;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 工作记忆的冲突消解（2026-12-11，Hindsight changes/ends）。
///
/// <para><b>要防的失效</b>：现在 Append 只合并完全相同的文本。"登录超时已修复"与
/// "登录仍超时"会并存，模型只能猜哪条新 —— 静默给过期结论。这里钉住
/// 四型判定、证据转移、Proof 不转移、乱序时按 MentionedAt 判新旧。</para>
/// </summary>
[Collection("AppDataRoot")]
public class MemoryConflictTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "memconflict-" + Guid.NewGuid().ToString("N"));
    private readonly WorkingMemoryService _svc;
    private const string Sid = "s1";

    public MemoryConflictTests() => _svc = new WorkingMemoryService(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    // ── 纯函数判据 ─────────────────────────────────────────────

    [Fact]
    public void Same_text_is_repeats()
        => MemoryConflict.Classify("登录超时已修复", "登录超时已修复")
           .Should().Be(ConflictKind.Repeats);

    [Fact]
    public void Opposite_conclusion_on_same_topic_is_changes()
    {
        MemoryConflict.Classify("登录超时已修复", "登录仍超时").Should().Be(ConflictKind.Changes);
        MemoryConflict.Classify("导出功能可用", "导出功能不可用").Should().Be(ConflictKind.Changes);
    }

    [Fact]
    public void Different_topics_are_unrelated_even_with_opposite_words()
    {
        // 误判会丢掉独立事实 —— 宁可漏判不可误判
        MemoryConflict.Classify("登录成功", "支付失败").Should().Be(ConflictKind.Unrelated);
    }

    [Fact]
    public void Pure_end_declaration_is_ends_not_changes()
    {
        // ★ "已修复"不在 EndMarkers —— 它带结论，应走 Changes（见上一条测试）
        MemoryConflict.HasEndMarker("登录已修复").Should().BeFalse();
        MemoryConflict.HasEndMarker("该配置不再适用").Should().BeTrue();
        MemoryConflict.Classify("旧配置不再适用", "旧配置仍生效").Should().Be(ConflictKind.Ends);
    }

    // ── Append 集成 ────────────────────────────────────────────

    [Fact]
    public void Superseded_entry_is_excluded_from_injection()
    {
        _svc.Append(Sid, "登录超时仍存在", "ev-old");
        _svc.Append(Sid, "登录超时已修复", "ev-new");

        var all = _svc.LoadEntries(Sid);
        all.Should().HaveCount(2);
        all.Single(e => e.Text == "登录超时仍存在").Status.Should().Be("superseded");
        all.Single(e => e.Text == "登录超时已修复").Status.Should().Be("active");

        _svc.Load(Sid).Should().Contain("登录超时已修复").And.NotContain("登录超时仍存在",
            "旧结论留在文件里供追溯，但不进模型上下文");
    }

    [Fact]
    public void Evidence_moves_to_new_entry_but_proof_does_not()
    {
        // 先让旧条目有 Proof=2 与两条证据
        _svc.Append(Sid, "登录超时仍存在", "ev-1");
        _svc.Append(Sid, "登录超时仍存在", "ev-2");   // 可能同分钟跳过，直接改条目更稳
        var old = _svc.LoadEntries(Sid).Single();
        old.Proof = 2;
        old.Evidence = ["ev-1", "ev-2"];
        _svc.SaveEntries(Sid, [old]);

        _svc.Append(Sid, "登录超时已修复", "ev-new");

        var fresh = _svc.LoadEntries(Sid).Single(e => e.Text == "登录超时已修复");
        fresh.Evidence.Should().Contain("ev-1").And.Contain("ev-2").And.Contain("ev-new",
            "旧证据仍支撑这次变更");
        fresh.Proof.Should().Be(1, "新结论还没被独立确认，不继承旧的 Proof");
        fresh.Supersedes.Should().Contain(old.Id);
    }

    [Fact]
    public void Injection_orders_by_mentioned_at_not_last_confirmed()
    {
        // 乱序：先写新结论（MentionedAt 大），再写旧结论（LastConfirmed 被刷新成更晚）
        var old = new WorkingMemoryEntry
        {
            Id = "old", Text = "版本是 V1（旧）", Status = "active", Proof = 5,
            At = DateTime.Now.AddDays(-10), MentionedAt = DateTime.Now.AddDays(-10),
            LastConfirmed = DateTime.Now,
        };
        var fresh = new WorkingMemoryEntry
        {
            Id = "fresh", Text = "版本是 V2（新）", Status = "active", Proof = 5,
            At = DateTime.Now, MentionedAt = DateTime.Now, LastConfirmed = DateTime.Now.AddDays(-1),
        };
        _svc.SaveEntries(Sid, [old, fresh]);

        // 同 Proof 时，MentionedAt 大的排前 —— 即使它的 LastConfirmed 更早
        var render = _svc.Load(Sid);
        render.IndexOf("V2").Should().BeLessThan(render.IndexOf("V1"));
    }

    [Fact]
    public void Ended_entry_is_excluded_from_injection()
    {
        _svc.Append(Sid, "旧配置仍生效", "ev-1");
        _svc.Append(Sid, "旧配置不再适用", "ev-2");

        _svc.Load(Sid).Should().NotContain("旧配置不再适用",
            "显式结束的结论也不进注入 —— 它只是标记，不是可行动的事实");
    }

    [Fact]
    public void Legacy_entries_without_new_fields_default_to_active()
    {
        // 老 memory.json 没有 status/mentioned —— 反序列化后必须仍是 active，否则老用户全部记忆消失
        var legacy = "{\"version\":1,\"entries\":[{\"id\":\"old-1\",\"text\":\"旧结论\","
                     + "\"evidence\":[],\"proof\":2,\"at\":\"2026-12-01T10:00:00\","
                     + "\"last\":\"2026-12-01T10:00:00\"}]}";
        var dir = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "memory.json"), legacy);

        var e = new WorkingMemoryService(_root).LoadEntries("legacy").Should().ContainSingle().Subject;
        e.Status.Should().Be("active");
        e.EffectiveMentionedAt.Should().Be(e.At, "老数据用 At 回落，不判成很旧");
    }

    [Fact]
    public void Mental_model_extract_skips_non_active()
    {
        var old = new WorkingMemoryEntry
        {
            Id = "old", Text = "稳定结论", Proof = 4, Status = "superseded",
            MentionedAt = DateTime.Now.AddDays(-2),
        };
        var active = new WorkingMemoryEntry
        {
            Id = "new", Text = "新结论", Proof = 4, Status = "active",
            MentionedAt = DateTime.Now,
        };

        // active 那条要跨 2 会话才过提纯门槛；non-active 即使跨 3 会话也必须被丢掉
        var active2 = new WorkingMemoryEntry
        {
            Id = "new2", Text = "新结论", Proof = 2, Status = "active",
            MentionedAt = DateTime.Now,
        };

        var result = MentalModelService.Extract([("s1", old), ("s2", active), ("s3", active2)]);
        result.Should().ContainSingle().Which.Text.Should().Be("新结论");
    }
}
