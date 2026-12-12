using System.Linq;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// Grill 模式判据（2026-12-11）。守 grill-me + dev-expert 门控融合后的关键规则：
/// 档位判定、Q3 硬卡、轮次上限、六槽位收敛、会话隔离、退出协议。
///
/// <para>与 <c>GrillLockCardTests</c> 同 collection：两者都动静态 <see cref="GrillMode"/> 状态。</para>
/// </summary>
[Collection("GrillModeState")]
public class GrillModeTests
{
    public GrillModeTests() => GrillMode.ResetAll();

    // ── 档位判定（Q3 → Q2 → Q1 → Q0，命中即停）────────────────────────────

    [Fact]
    public void Query_is_Q0_no_questions()
    {
        GrillMode.DecideTier("TestStudio 有哪些工作模式？", isQuery: true)
            .Should().Be(GrillMode.Tier.Q0Info);
        GrillMode.Limits(GrillMode.Tier.Q0Info).MaxRounds.Should().Be(0);
    }

    [Fact]
    public void Critical_markers_force_Q3_even_if_otherwise_simple()
    {
        // 即使只改 1 个文件，命中硬卡就是 Q3（安全闸门优先效率）
        foreach (var text in new[]
        {
            "改登录权限配置", "修改数据库表结构", "调整权限配置", "改生产配置",
            "处理个人信息导出", "轮换密钥", "删除旧日志",
        })
        {
            GrillMode.DecideTier(text, touchedFiles: 1).Should().Be(GrillMode.Tier.Q3Critical, text);
        }
    }

    [Fact]
    public void Q3_is_hard_block_cannot_be_skipped()
    {
        // Q3 的 Blocking=true ⇒ 退出协议里"直接做"也必须阻塞
        GrillMode.Limits(GrillMode.Tier.Q3Critical).Blocking.Should().BeTrue();
        GrillMode.HasCriticalMarker("执行数据库迁移").Should().BeTrue();
        GrillMode.HasCriticalMarker("添加一个统计方法").Should().BeFalse();
    }

    [Fact]
    public void Complex_task_with_undefined_boundary_is_Q2()
    {
        GrillMode.DecideTier("重构鉴权模块", touchedFiles: 5, boundaryUndefined: true)
            .Should().Be(GrillMode.Tier.Q2Complex);
        GrillMode.DecideTier("加个字段", dataModelChange: true)
            .Should().Be(GrillMode.Tier.Q2Complex);
        GrillMode.DecideTier("做个报表", acceptanceUnclear: true)
            .Should().Be(GrillMode.Tier.Q2Complex);
    }

    [Fact]
    public void Simple_single_file_task_is_Q1()
    {
        GrillMode.DecideTier("修个拼写错误", touchedFiles: 1)
            .Should().Be(GrillMode.Tier.Q1Simple);
        var limits = GrillMode.Limits(GrillMode.Tier.Q1Simple);
        limits.MaxRounds.Should().Be(1);
        limits.QuestionsPerRound.Should().Be(3);
    }

    // ── 六槽位与收敛 ───────────────────────────────────────────────────────

    [Fact]
    public void Six_slots_are_defined_and_convergence_requires_all()
    {
        GrillMode.Slots.Should().HaveCount(6);
        GrillMode.Slots.Select(s => s.Id).Should().ContainInOrder("S1", "S2", "S3", "S4", "S5", "S6");

        var s = GrillMode.Start("sess-a", "测试");
        GrillMode.IsLocked(s).Should().BeFalse("槽位未填满不能判 LOCKED");

        foreach (var slot in GrillMode.Slots)
            s.LockedSlots.Add(slot.Id);
        s.State = GrillMode.LockState.Locked;
        GrillMode.IsLocked(s).Should().BeTrue();
    }

    [Fact]
    public void Force_converge_when_rounds_exhausted()
    {
        var s = GrillMode.Start("sess-b", "测试任务");
        s.Round = 0;
        GrillMode.ShouldForceConverge(s).Should().BeFalse();
        s.Round = s.MaxRounds;
        GrillMode.ShouldForceConverge(s).Should().BeTrue();
    }

    // ── 会话隔离 ───────────────────────────────────────────────────────────

    [Fact]
    public void State_is_isolated_per_session()
    {
        var a = GrillMode.Start("session-A", "任务 A");
        var b = GrillMode.Start("session-B", "任务 B");
        a.Topic.Should().Be("任务 A");
        b.Topic.Should().Be("任务 B");

        a.LockedSlots.Add("S1");
        b.LockedSlots.Should().BeEmpty("A 锁定的槽位不能串到 B");

        GrillMode.Stop("session-A");
        GrillMode.Get("session-A").Should().BeNull();
        GrillMode.Get("session-B").Should().NotBeNull();
    }

    [Fact]
    public void Finished_state_is_not_active()
    {
        var s = GrillMode.Start("sess-c", "测试任务");
        GrillMode.IsActiveFor("sess-c").Should().BeTrue();
        s.State = GrillMode.LockState.Locked;
        GrillMode.IsActiveFor("sess-c").Should().BeFalse("LOCKED 后开关自动失效");
    }

    // ── 进度渲染（喂给 provider）──────────────────────────────────────────

    [Fact]
    public void Progress_shows_locked_and_remaining_slots()
    {
        var s = GrillMode.Start("sess-d", "加个登录");
        s.LockedSlots.Add("S1");
        s.Assumptions.Add("S3 默认单元测试全绿");

        var text = GrillMode.RenderProgress(s);
        text.Should().Contain("Q2");
        text.Should().Contain("已锁定：S1");
        text.Should().Contain("仍缺：S2");
        text.Should().Contain("未确认假设 1 条");
    }

    [Fact]
    public void Progress_shows_block_reason()
    {
        var s = GrillMode.Start("sess-e", "测试任务");
        s.BlockReason = "缺少数据库迁移回滚方案";
        GrillMode.RenderProgress(s).Should().Contain("缺少数据库迁移回滚方案");
    }

    // ── 策略文本 ───────────────────────────────────────────────────────────

    [Fact]
    public void Policy_text_carries_both_methodologies()
    {
        var p = GrillMode.PolicyText;
        // grill-me 特征
        p.Should().Contain("一次只问一个问题");
        p.Should().Contain("推荐答案");
        p.Should().Contain("自己去查");
        // dev-expert 特征
        p.Should().Contain("S1");
        p.Should().Contain("苏格拉底四式");
        p.Should().Contain("Q3");
        p.Should().Contain("假设清单");
        p.Should().Contain("需求锁定卡");
    }

    [Fact]
    public void Policy_falls_back_on_empty_or_oversize()
    {
        GrillMode.SetPolicy("   ");
        GrillMode.PolicyText.Should().Be(GrillMode.DefaultPolicyText);
        GrillMode.SetPolicy(new string('x', GrillMode.MaxPolicyChars + 1));
        GrillMode.PolicyText.Should().Be(GrillMode.DefaultPolicyText);
        GrillMode.ResetPolicy();
    }
}
