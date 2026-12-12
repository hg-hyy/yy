using Agent.Middlewares;
using Core.Models;
using FluentAssertions;
using System.Reflection;
using Xunit;

namespace StudioTest;

/// <summary>
/// 中间件记账用的会话 id 必须**跟着这一轮走**，不能读进程级全局。
///
/// <para>背景：<c>AgentPlanMode.CurrentSessionId</c> 是"当前 UI 选中的会话"，Web 多实例 /
/// 并发两条流并存时，最后一个设置的人赢。效果账、错误账、死信账原来统一读它 ⇒
/// A 的失败记到 B 头上、B 的窗口笔记被 A 的工具读到，而且**不报错**。</para>
///
/// <para>2026-11-30 已经在 <c>SendImplAsync</c> 里立了 <c>AgentSessionScope</c>（AsyncLocal），
/// 但读的那一侧一直没改 —— 这一组用例钉住"读的一侧也用作用域优先"。</para>
/// </summary>
public class TurnSessionAccountingTests
{
    [Fact]
    public void InsideScope_ReturnsTheScopeValue_NotTheGlobalOne()
    {
        using (AgentSessionScope.Use("turn-A"))
        {
            AccountingSessionId().Should().Be("turn-A",
                "本轮作用域内的会话才是这一轮的真实归属");
        }
    }

    [Fact]
    public void OutsideScope_FallsBackToTheGlobalProvider()
    {
        // 不改变全局状态：直接把现有 provider 的值取出来做基准
        var field = typeof(AgentPlanMode).GetField("_sessionIdProvider",
            BindingFlags.NonPublic | BindingFlags.Static);
        var expected = ((Func<string?>?)field?.GetValue(null))?.Invoke();

        AccountingSessionId().Should().Be(expected,
            "没有运行作用域时（控制台 / 单测 / 脚本直调）必须与旧行为完全一致");
    }

    [Fact]
    public async Task ConcurrentScopes_DoNotLeakIntoEachOther()
    {
        // AsyncLocal 随执行流走：两条并发流各设各的，互不覆盖。
        // 这条正是旧实现做不到的（全局字段只会留下"最后写入的那个"）。
        var slow = Task.Run(async () =>
        {
            using var _ = AgentSessionScope.Use("session-slow");
            await Task.Delay(80);
            return AccountingSessionId();
        });

        var fast = Task.Run(async () =>
        {
            using var _ = AgentSessionScope.Use("session-fast");
            await Task.Delay(10);
            return AccountingSessionId();
        });

        (await slow).Should().Be("session-slow", "慢的那条流不能被后来者覆盖");
        (await fast).Should().Be("session-fast");
    }

    [Fact]
    public void NestedScope_RestoresOuterValueOnDispose()
    {
        using (AgentSessionScope.Use("parent"))
        {
            using (AgentSessionScope.Use("child"))
            {
                AccountingSessionId().Should().Be("child");
            }
            AccountingSessionId().Should().Be("parent",
                "子作用域退出后必须回到父会话，否则子 Agent 跑完父会话就失去归属");
        }
    }

    /// <summary>调中间件里的私有取值方法（故意不公开：它是内部口径，不该被外部依赖）。</summary>
    private static string? AccountingSessionId()
    {
        var method = typeof(AgentMiddlewares).GetMethod("AccountingSessionId",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull("AccountingSessionId 应当存在（改名就要同步改这里）");
        return (string?)method!.Invoke(null, null);
    }
}
