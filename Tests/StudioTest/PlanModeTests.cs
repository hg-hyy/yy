using System.IO;
using Agent.Providers;
using Agent.Tools;
using Core.Enums;
using Core.Models;
using ChatModule.ViewModels;
using Shared.Helpers;
using Core.Helpers;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 计划模式的看门人（2026-11-14，借鉴 DeepSeek Harness 的 plan 子系统）。
///
/// 必须成立的性质：
///   ① **校验前置**：计划必须以 # 标题开头且够长才落盘——否则模型一句话就"交计划"，
///      评审形同虚设；
///   ② **落盘失败不吞状态**：写盘挂了不能把计划模式关掉（否则模型以为已获批准直接动手）；
///   ③ **软指引随开关注入/消失**（Provider 与 AgentPlanMode 联动）；
///   ④ **2026-11-15 新增**：开关按会话隔离，与 todo / goal / 工作记忆同口径。
/// </summary>
public class PlanModeTests : IDisposable
{
    public PlanModeTests()
    {
        AgentPlanMode.SetSessionIdProvider(null);
        AgentPlanMode.ResetAll();
    }

    public void Dispose()
    {
        AgentPlanMode.ResetAll();
        AgentPlanMode.SetSessionIdProvider(null);
    }

    [Fact]
    public void ExitPlanMode_RequiresHashTitle()
    {
        AgentPlanMode.Set(true);

        var output = PlanTools.ExitPlanMode("先把 A 改成 B，然后跑一遍验证，记录结果。这段够长但没有标题。");

        output.Should().Contain("✗ 计划未提交");
        output.Should().Contain("# 标题", "错误信息要告诉模型怎么改");
        AgentPlanMode.IsActive.Should().BeTrue("被拒绝的计划不能关掉计划模式（否则模型以为已获批准）");
    }

    [Fact]
    public void ExitPlanMode_RejectsTooShortPlan()
    {
        AgentPlanMode.Set(true);

        PlanTools.ExitPlanMode("# 太短").Should().Contain("✗ 计划未提交");
        AgentPlanMode.IsActive.Should().BeTrue();
    }

    [Fact]
    public void ExitPlanMode_WhenNotActive_Rejects()
    {
        AgentPlanMode.Set(false);

        PlanTools.ExitPlanMode("# 一份看起来很完整的计划，包含步骤、范围与验收标准。")
            .Should().Contain("✗ 当前不在计划模式中");
    }

    [Fact]
    public void ExitPlanMode_ValidPlan_WritesFileAndExits()
    {
        AgentPlanMode.Set(true);
        var plan = "# 测试脚本改造计划\n\n## 步骤\n\n1. 备份现有脚本\n2. 修改断言\n\n## 验收\n\n冒烟全绿。";

        var output = PlanTools.ExitPlanMode(plan);

        output.Should().Contain("✓ 计划已提交");
        output.Should().Contain("等待用户确认", "落盘 ≠ 获批，提示里要写清评审动作");

        // 落盘内容与提交一致（写到产品实际数据根的 logs/plans，测后清理）。
        // ★ 2026-12-04：产品已改走 DataRoot.Resolve()（默认 %USERPROFILE%\TestStudio，
        //   可被 --data-root / TESTSTUDIO_DATA_ROOT 改），不能再硬编码 BaseDirectory。
        var planPath = Path.Combine(AppLogFiles.LogsDirectory, "plans");
        var file = new DirectoryInfo(planPath).GetFiles("*.md").MaxBy(f => f.LastWriteTime);
        file.Should().NotBeNull();
        File.ReadAllText(file!.FullName).Should().Contain("## 验收");
        try { file.Delete(); } catch { }
    }

    [Fact]
    public void Provider_InjectsPolicyOnlyWhenActive()
    {
        // Provider 的判定就一行 if——这里钉住它与 AgentPlanMode 的联动关系
        // （静态断言：注入的文本必须来自 PolicyText 常量，避免两处文案漂移）
        var code = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Providers", "PlanModeContextProvider.cs"));

        code.Should().Contain("AgentPlanMode.IsActive");
        code.Should().Contain("AgentPlanMode.PolicyText", "文案单一真源，不许在 Provider 里另写一份");
    }

    [Fact]
    public void PlanTools_AreReflectableAndDefaultEnabled()
    {
        var methods = typeof(PlanTools).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(m => m.DeclaringType == typeof(PlanTools))
            .Where(m => m.GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false).Length > 0)
            .Select(m => m.Name)
            .ToList();

        methods.Should().Contain(nameof(PlanTools.EnterPlanMode));
        methods.Should().Contain(nameof(PlanTools.ExitPlanMode));

        var defaults = ChatModeCatalog.DefaultTools(ChatMode.Chat);
        defaults.Should().Contain(nameof(PlanTools.EnterPlanMode));
        defaults.Should().Contain(nameof(PlanTools.ExitPlanMode));
    }

    // ───────────────── 2026-11-15：按会话隔离 ─────────────────

    [Fact]
    public void PlanMode_IsIsolatedPerSession()
    {
        string sid = "session-A";
        AgentPlanMode.SetSessionIdProvider(() => sid);

        AgentPlanMode.Set(true);
        AgentPlanMode.IsActiveFor("session-A").Should().BeTrue();
        AgentPlanMode.IsActiveFor("session-B").Should().BeFalse("A 开计划模式不该把 B 也锁住");

        sid = "session-B";
        AgentPlanMode.IsActive.Should().BeFalse("切会话后读到的必须是新会话的开关");

        AgentPlanMode.Set(true);
        AgentPlanMode.ActiveSessionCount.Should().Be(2);

        AgentPlanMode.SetFor("session-A", false);
        AgentPlanMode.IsActiveFor("session-A").Should().BeFalse();
        AgentPlanMode.IsActiveFor("session-B").Should().BeTrue("关 A 不能顺手把 B 关掉");
    }

    [Fact]
    public void PlanTools_EnterAndExit_OnlyTouchTheCurrentSession()
    {
        string sid = "session-A";
        AgentPlanMode.SetSessionIdProvider(() => sid);

        PlanTools.EnterPlanMode().Should().Contain("已进入计划模式");
        AgentPlanMode.IsActiveFor("session-A").Should().BeTrue();

        sid = "session-B";
        AgentPlanMode.IsActive.Should().BeFalse();
        // B 没进过计划模式 ⇒ 提交计划必须被拒，且**不能**把 A 的模式关掉。
        PlanTools.ExitPlanMode("# 一份看起来很完整的计划，包含步骤、范围与验收标准。")
            .Should().Contain("✗ 当前不在计划模式中");
        AgentPlanMode.IsActiveFor("session-A").Should().BeTrue();
    }

    [Fact]
    public void Factory_And_AgentService_RegisterTheSameSessionIdProvider()
    {
        // 规则：会话隔离只有在「装配」和「每次 run」两处都把委托接上才成立。
        // 少一处 ⇒ 切窗口/重建 Agent 后 IsActive 又读回全局槽（静默串台，UI 看不出来）。
        var factory = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"));
        factory.Should().Contain("AgentPlanMode.SetSessionIdProvider(workingMemorySessionId)");

        var service = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Services", "AgentService.cs"));
        service.Should().Contain("AgentPlanMode.SetSessionIdProvider(_sessionIdProvider)");
    }

    [Fact]
    public void PolicyText_StaysApplicationWide_NotPerSession()
    {
        // 策略文本是应用级配置（plan-policy.txt），不该随会话分裂成多份。
        // 纯静态契约：不碰全局 SetPolicy，避免与 P2StructuralTests 并行时互相覆盖。
        var model = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Core", "Models", "AgentPlanMode.cs"));
        model.Should().Contain("public static string PolicyText");
        model.Should().Contain("public static bool IsActiveFor(");
        model.Should().Contain("SetSessionIdProvider");
        model.Should().NotContain("volatile bool _active", "全局 bool 回潮 = 会话隔离失效");
    }
}
