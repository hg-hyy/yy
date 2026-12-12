using System.IO;
using System.Linq;
using System.Text;
using Core.Models;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// P2 三项结构性补齐的看门人（2026-11-14）：
///   ① Goal 的 Revision + 乐观锁（防「读-改-写」互相覆盖）；
///   ② 子 Agent 失败返回 stopReason:error / isError:true 的结构化契约（不抛、父级能继续）；
///   ③ plan 的 PolicyText 从 const 改为可配置（API + 文件覆盖）。
/// </summary>
public class P2StructuralTests : IDisposable
{
    private readonly string _root;

    public P2StructuralTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-p2-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        AgentPlanMode.ResetPolicy();
    }

    public void Dispose()
    {
        AgentPlanMode.ResetPolicy();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static string CodeOnly(string relative)
    {
        var raw = File.ReadAllText(Path.Combine(TestRepo.Root(), relative), Encoding.UTF8);
        return string.Join("\n", raw.Replace("\r\n", "\n").Split('\n')
            .Select(line =>
            {
                var idx = line.IndexOf("//", System.StringComparison.Ordinal);
                return idx < 0 ? line : line[..idx];
            }));
    }

    // ── ① Revision + 乐观锁 ──────────────────────────────────────────────────

    private static AgentGoal NewGoal(int maxRounds = 5) => new()
    {
        Objective = "改造登录用例",
        Phase = GoalPhase.Active,
        MaxRounds = maxRounds,
    };

    [Fact]
    public void TrySave_IncrementsRevision()
    {
        AgentGoalStore.Save("rev", NewGoal(), _root);
        var goal = AgentGoalStore.Load("rev", _root)!;
        goal.Revision.Should().Be(0);

        AgentGoalStore.TrySave("rev", goal, goal.Revision, _root).Should().BeTrue();

        AgentGoalStore.Load("rev", _root)!.Revision.Should().Be(1);
    }

    [Fact]
    public void TrySave_RejectsStaleRevision_AndDoesNotClobber()
    {
        AgentGoalStore.Save("stale", NewGoal(), _root);
        var stale = AgentGoalStore.Load("stale", _root)!;   // 读到了版本 0

        // 另一个写入者抢先用版本 0 写成功
        AgentGoalStore.TrySave("stale", new AgentGoal
        {
            Objective = "别人先写的目标", Phase = GoalPhase.Active, MaxRounds = 5,
        }, 0, _root).Should().BeTrue();

        stale.Objective = "旧写入者试图覆盖";
        AgentGoalStore.TrySave("stale", stale, 0, _root).Should().BeFalse("版本已被推进，旧写入必须被拒绝");

        AgentGoalStore.Load("stale", _root)!.Objective.Should().Be("别人先写的目标");
    }

    [Fact]
    public void TryConsumeRound_UsesOptimisticSave_AndAdvancesRevision()
    {
        AgentGoalStore.Save("consume", NewGoal(), _root);

        AgentGoalStore.TryConsumeRound("consume", _root).Should().BeTrue();

        var goal = AgentGoalStore.Load("consume", _root)!;
        goal.RoundsStarted.Should().Be(1);
        goal.Revision.Should().Be(1, "预算消耗必须走乐观锁写入，不能用裸 Save 覆盖");
    }

    [Fact]
    public void LegacyGoalWithoutRevision_IsTreatedAsVersionZero()
    {
        var path = AgentGoalStore.PathOf("old", _root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,
            "{\"objective\":\"旧文件\",\"phase\":\"active\",\"maxRounds\":3,\"roundsStarted\":0}");

        var goal = AgentGoalStore.Load("old", _root)!;
        goal.Revision.Should().Be(0);
        AgentGoalStore.TryConsumeRound("old", _root).Should().BeTrue();
        AgentGoalStore.Load("old", _root)!.Revision.Should().Be(1);
    }

    [Fact]
    public void GoalStore_StaticContract_UsesOptimisticSave()
    {
        // ★ 2026-12-06：`AgentGoalStore` 随跨平台改造从 src/Shared/Services 搬到 src/Core/Services。
        //   路径写死在这里 ⇒ 文件一搬，这条门禁就以 FileNotFoundException 变红（看着像功能坏了，
        //   其实是断言找不到源码）。断言的内容不变，只修路径。
        var code = CodeOnly("src/Core/Services/AgentGoalStore.cs");

        code.Should().Contain("[JsonPropertyName(\"revision\")]");
        code.Should().Contain("public static bool TrySave(");
        code.Should().Contain("currentRevision != expectedRevision");

        var consume = code.IndexOf("public static bool TryConsumeRound(", System.StringComparison.Ordinal);
        consume.Should().BeGreaterThan(-1);
        code[consume..(consume + 1200)].Should().Contain("TrySave(",
            "预算消耗本身必须走乐观锁，否则 Revision 只是个摆设");
    }

    // ── ② 子 Agent stopReason:error / isError ───────────────────────────────

    [Fact]
    public void FormatError_IsMachineReadable_AndBodyIsUsable()
    {
        var text = SubAgentResultContract.FormatError("委派失败：超时\n请复核共享工作区");

        SubAgentResultContract.IsError(text).Should().BeTrue();
        SubAgentResultContract.TryParseError(text, out var body).Should().BeTrue();
        body.Should().Contain("委派失败：超时");
        body.Should().NotContain("stopReason", "解析后给人看的正文里不该再带协议头");
        text.Should().Contain("stopReason: error").And.Contain("isError: true");
    }

    [Fact]
    public void SuccessText_AndEmptyText_AreNotErrors()
    {
        SubAgentResultContract.IsError("（test-executor · 用时 2.1s）用例已生成").Should().BeFalse();
        SubAgentResultContract.IsError(null).Should().BeFalse();
        SubAgentResultContract.IsError("").Should().BeFalse();
    }

    [Fact]
    public void TryParseError_ToleratesLeadingWhitespace()
    {
        var text = "  \n" + SubAgentResultContract.FormatError("失败了");

        SubAgentResultContract.TryParseError(text, out var body).Should().BeTrue();
        body.Should().Be("失败了");
    }

    [Fact]
    public void SubAgentTools_AllFailurePaths_ReturnStructuredError()
    {
        var code = CodeOnly("src/Agent/Tools/SubAgentTools.cs");

        var count = code.Split("SubAgentResultContract.FormatError(").Length - 1;
        count.Should().BeGreaterThanOrEqualTo(3,
            "门禁拒绝、超时、异常三条失败路径都必须结构化，漏一条父级就又要靠猜");

        code.Should().Contain("isError=true",
            "工具描述里必须写明父级怎么识别失败结果");
        code.Should().Contain("不要抛异常或原样无限重派");
    }

    // ── ③ PolicyText 可配置 ─────────────────────────────────────────────────

    [Fact]
    public void SetPolicy_ChangesWhatProviderInjects()
    {
        AgentPlanMode.SetPolicy("自定义：只许读文件，其它一律先问");

        AgentPlanMode.PolicyText.Should().Be("自定义：只许读文件，其它一律先问");
        AgentPlanMode.PolicyText.Should().NotBe(AgentPlanMode.DefaultPolicyText);
    }

    [Fact]
    public void BlankOrOversizedPolicy_FallsBackToDefault()
    {
        AgentPlanMode.SetPolicy("   ");
        AgentPlanMode.PolicyText.Should().Be(AgentPlanMode.DefaultPolicyText);

        AgentPlanMode.SetPolicy(new string('x', AgentPlanMode.MaxPolicyChars + 1));
        AgentPlanMode.PolicyText.Should().Be(AgentPlanMode.DefaultPolicyText,
            "空/超长指引不能变成每轮请求里的空 Instructions");
    }

    [Fact]
    public void TryLoadPolicyFrom_ReadsFile_AndMissingFileIsNoOp()
    {
        var path = Path.Combine(_root, "plan-policy.txt");
        File.WriteAllText(path, "# 自定义策略文本\n不准写文件。", Encoding.UTF8);

        AgentPlanMode.TryLoadPolicyFrom(path).Should().BeTrue();
        AgentPlanMode.PolicyText.Should().Contain("自定义策略文本");

        AgentPlanMode.TryLoadPolicyFrom(Path.Combine(_root, "missing.txt")).Should().BeFalse();
        AgentPlanMode.PolicyText.Should().Contain("自定义策略文本", "文件不存在不能把已有策略清掉");
    }

    [Fact]
    public void PlanMode_StaticContract_IsConfigurableAndFactoryLoadsIt()
    {
        var model = CodeOnly("src/Core/Models/AgentPlanMode.cs");
        model.Should().Contain("public static string PolicyText");
        model.Should().Contain("public static void SetPolicy(");
        model.Should().Contain("public static bool TryLoadPolicyFrom(");
        model.Should().NotContain("public const string PolicyText", "const 写死就不叫可配置");

        var factory = CodeOnly("src/Agent/Services/AgentFactory.cs");
        factory.Should().Contain("AgentPlanMode.TryLoadPolicyFrom(");
        factory.Should().Contain("plan-policy.txt");
    }
}
