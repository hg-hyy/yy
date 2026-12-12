// ─────────────────────────────────────────────────────────────────────────────
// RunBudgetGuardTests —— 代码级循环预算（2026-11-15）
//
// 背景（移植 pi 的 finishTurn 决策与 terminate）：提示词里写"最多 N 步"只是请求模型配合。
// 这里钉住的三件事，都是"模型自己不会停"的形态：
//   ① 同一工具同一参数反复调用（最烧 token，且模型看不出来）
//   ② 工具循环轮次超限（想不完）
//   ③ 预算只在一次 run 内有效（换 run 必须清零）
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class RunBudgetGuardTests
{
    private static string Args(string path) => $"{{\"path\":\"{path}\"}}";

    [Fact]
    public void NormalCalls_PassThrough()
    {
        RunBudgetGuard.Begin("t1");
        try
        {
            RunBudgetGuard.TryBlock("ReadFile", Args("a"), 1, out _, out var terminate).Should().BeFalse();
            terminate.Should().BeFalse("放行的调用不该顺带结束循环");
        }
        finally { RunBudgetGuard.Reset(); }
    }

    [Fact]
    public void SameArgumentsRepeated_AreBlocked_AfterThreshold()
    {
        var limit = RunBudget.Current.MaxIdenticalCalls;
        RunBudgetGuard.Begin("t2");
        try
        {
            for (var i = 1; i <= limit; i++)
                RunBudgetGuard.TryBlock("Click", Args("#btn"), 1, out _, out _)
                    .Should().BeFalse($"{i}/{limit} 次应当照常执行");

            var blocked = RunBudgetGuard.TryBlock("Click", Args("#btn"), 1, out var text, out var terminate);

            blocked.Should().BeTrue("同参重复超过阈值必须拦下——重复同样参数不会得到不同结果");
            terminate.Should().BeFalse("只是这一次被拦，模型还有机会换参数，不该直接结束整轮");
            text.Should().Contain("Click");
            text.Should().Contain("未被执行");
            text.Should().Contain("换参数", "只拦不指路，模型会原样再试");
        }
        finally { RunBudgetGuard.Reset(); }
    }

    [Fact]
    public void DifferentArguments_DoNotCountAsRepeats()
    {
        var limit = RunBudget.Current.MaxIdenticalCalls;
        RunBudgetGuard.Begin("t3");
        try
        {
            for (var i = 0; i <= limit; i++)
                RunBudgetGuard.TryBlock("Click", Args($"#btn-{i}"), 1, out _, out _)
                    .Should().BeFalse("换了参数就是另一件事，不该被当成重复");
        }
        finally { RunBudgetGuard.Reset(); }
    }

    [Fact]
    public void WhitespaceDifferences_StillCountAsTheSameCall()
    {
        var limit = RunBudget.Current.MaxIdenticalCalls;
        RunBudgetGuard.Begin("t4");
        try
        {
            // 参数里的换行/空格差异不该被当成"不同参数"，否则模型换个格式就能绕开
            for (var i = 0; i < limit; i++)
                RunBudgetGuard.TryBlock("Write", "{ \"a\" :  1 }", 1, out _, out _).Should().BeFalse();

            RunBudgetGuard.TryBlock("Write", "{\n  \"a\": 1\n}", 1, out _, out _)
                .Should().BeTrue("序列化格式不同但语义相同的参数，仍算重复");
        }
        finally { RunBudgetGuard.Reset(); }
    }

    [Fact]
    public void IterationOverLimit_Blocks_AndTerminates()
    {
        var max = RunBudget.Current.MaxIterations;
        RunBudgetGuard.Begin("t5");
        try
        {
            var blocked = RunBudgetGuard.TryBlock("ReadFile", Args("a"), max + 1, out var text, out var terminate);

            blocked.Should().BeTrue();
            terminate.Should().BeTrue("轮次超限要真的停（对应 pi 的 finishTurn -> end），不是劝它停");
            text.Should().Contain("轮上限");
            text.Should().Contain("收尾", "停之前必须要求它交付已完成的结论");
        }
        finally { RunBudgetGuard.Reset(); }
    }

    [Fact]
    public void Begin_StartsAFreshBudget()
    {
        var limit = RunBudget.Current.MaxIdenticalCalls;
        RunBudgetGuard.Begin("run-a");
        for (var i = 0; i <= limit; i++)
            RunBudgetGuard.TryBlock("Click", Args("#x"), 1, out _, out _);
        RunBudgetGuard.Snapshot().IdenticalBlocks.Should().BeGreaterThan(0);

        RunBudgetGuard.Begin("run-b");
        try
        {
            RunBudgetGuard.TryBlock("Click", Args("#x"), 1, out _, out _)
                .Should().BeFalse("新的 run 不该继承上一次的重复计数");
            RunBudgetGuard.Snapshot().IdenticalBlocks.Should().Be(0);
        }
        finally { RunBudgetGuard.Reset(); }
    }

    [Fact]
    public void Snapshot_CountsToolCalls()
    {
        RunBudgetGuard.Begin("t6");
        try
        {
            RunBudgetGuard.TryBlock("A", Args("1"), 1, out _, out _);
            RunBudgetGuard.TryBlock("B", Args("2"), 2, out _, out _);

            var snapshot = RunBudgetGuard.Snapshot();
            snapshot.ToolCalls.Should().Be(2);
            snapshot.MaxIterationsSeen.Should().Be(2);
        }
        finally { RunBudgetGuard.Reset(); }
    }

    // ── 源探索子预算（2026-11-29，借鉴 OpenDeepWiki 源码探索预算）────────────────

    [Fact]
    public void SourceExploration_IsBlockedAfterOpLimit_AndTerminates()
    {
        var limit = RunBudget.Current.MaxSourceOps;
        RunBudgetGuard.Begin("src1");
        try
        {
            // 前 limit 次放行（用不同参数避免触发同参重复）
            for (var i = 1; i <= limit; i++)
            {
                RunBudgetGuard.TryBlock("SearchFiles", Args("p" + i), 1, out _, out _)
                    .Should().BeFalse($"第 {i} 次源探索应放行");
            }

            // 第 limit+1 次：超源探索上限，拦下且要求终止本轮
            RunBudgetGuard.TryBlock("SearchFiles", Args("p-over"), 1, out var text, out var terminate)
                .Should().BeTrue("源探索次数超上限必须拦下");
            terminate.Should().BeTrue("探索预算耗尽应终止循环，引导模型基于已有证据产出");
            text.Should().Contain("源探索").And.Contain("基于已经拿到的证据");
        }
        finally { RunBudgetGuard.Reset(); }
    }

    [Fact]
    public void SourceExploration_CharsOverLimit_BlocksNextCall()
    {
        RunBudgetGuard.Begin("src2");
        try
        {
            // 累计结果字符一次性打爆（模拟读了大文件/大搜索结果）
            RunBudgetGuard.RecordSourceResult("ReadFile", RunBudget.Current.MaxSourceChars + 1);

            RunBudgetGuard.TryBlock("ReadFile", Args("big"), 1, out var text, out var terminate)
                .Should().BeTrue("累计字符超预算时，下一次源探索应被拦下");
            terminate.Should().BeTrue();
            text.Should().Contain("探索预算已耗尽");
        }
        finally { RunBudgetGuard.Reset(); }
    }

    [Fact]
    public void NonSourceTools_DoNotConsumeSourceBudget()
    {
        RunBudgetGuard.Begin("src3");
        try
        {
            // 非源探索工具大量调用不占源探索额度
            for (var i = 0; i < 100; i++)
                RunBudgetGuard.TryBlock("RunShellCommand", Args("c" + i), 1, out _, out _);

            RunBudgetGuard.Snapshot().SourceOps.Should().Be(0, "只有 List/Grep/Read 计入源探索预算");
        }
        finally { RunBudgetGuard.Reset(); }
    }
}
