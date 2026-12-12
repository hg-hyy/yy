using System.Text.Json;
using Agent.Web;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// AG-UI 共享状态（2026-12-01）：<c>STATE_SNAPSHOT</c> / <c>STATE_DELTA</c> 的判据。
///
/// <para>这一层最容易"看起来对其实错"的地方有两处：</para>
/// <list type="number">
/// <item><b>增量必须是 RFC 6902</b>（<c>{op,path,value}</c>），不是"再发一份完整的"——
/// 客户端按 patch 打补丁，形状错了会静默不生效；</item>
/// <item><b>没有变化就不该发</b>：空 patch 会让客户端白刷一次，也会掩盖"选择没变"的事实。</item>
/// </list>
/// </summary>
public class AgUiStateTests
{
    private static Dictionary<string, object?> State(
        string? workspace = "ws", string? product = "p", string? version = "v1",
        object?[]? prd = null, object?[]? ds = null, object? plan = null)
        => new(StringComparer.Ordinal)
        {
            ["workspace"] = workspace,
            ["product"] = product,
            ["version"] = version,
            ["prd"] = prd ?? [],
            ["ds"] = ds ?? [],
            ["plan"] = plan,
        };

    private static List<string> Ops(IReadOnlyList<object> ops)
        => ops.Select(o => JsonSerializer.Serialize(o)).ToList();

    [Fact]
    public void UnchangedState_ProducesNoOps()
    {
        var before = State();
        var after = State();

        AgentWebHost.DiffState(before, after).Should().BeEmpty("没变就不发，别让客户端白刷");
    }

    [Fact]
    public void ChangedScalar_BecomesReplaceOp()
    {
        var ops = AgentWebHost.DiffState(State(version: "v1"), State(version: "v2"));

        ops.Should().HaveCount(1);
        Ops(ops)[0].Should().Contain("\"op\":\"replace\"").And.Contain("\"path\":\"/version\"")
            .And.Contain("v2");
    }

    [Fact]
    public void NewKey_BecomesAddOp_MissingKeyBecomesRemove()
    {
        var before = State();
        before.Remove("plan");
        var after = State(plan: new { id = "plan-1", name = "方案A" });

        var ops = AgentWebHost.DiffState(before, after);
        Ops(ops).Should().ContainSingle(o => o.Contains("\"op\":\"add\"") && o.Contains("/plan"));

        var removed = AgentWebHost.DiffState(State(), new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["workspace"] = "ws",
            ["product"] = "p",
            ["version"] = "v1",
            ["prd"] = Array.Empty<object>(),
            ["ds"] = Array.Empty<object>(),
        });
        Ops(removed).Should().ContainSingle(o => o.Contains("\"op\":\"remove\"") && o.Contains("/plan"));
    }

    [Fact]
    public void NoPreviousSnapshot_TreatsEverythingAsAdd()
    {
        var ops = AgentWebHost.DiffState(null, State());

        ops.Should().HaveCount(6, "首轮没有基线，六个键都是新增");
        Ops(ops).Should().OnlyContain(o => o.Contains("\"op\":\"add\""));
    }

    [Fact]
    public void BuildAgentState_OnlyCarriesWhatTheUiNeeds()
    {
        var session = new StudioContext();

        var state = AgentWebHost.BuildAgentState(session, storage: null);

        state.Keys.Should().BeEquivalentTo(["workspace", "product", "version", "prd", "ds", "plan"]);
        // 空会话不该崩，也不该把整个 StudioContext 序列化出去
        state["prd"].Should().BeAssignableTo<object[]>().Which.Should().BeEmpty();
        state["plan"].Should().BeNull();
    }
}
