using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agent.Eval;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 回放题判定（2026-12-11，第 5 项）。
///
/// <para><b>要防的失效</b>：把"又没回答"判成通过（那等于没测），或把 judge 失败/超时
/// 当通过。判据与 live 评测同口径（<c>EvalRunner.Check</c>）——回放题和常规用例
/// 必须用同一把尺子，否则"回放通过但评测失败"会变成永远查不清的怪事。</para>
/// </summary>
public class ReplayRunnerTests
{
    private static ReplayCase Case(string id, bool paused = false) => new()
    {
        Id = id, TaskId = id, Prompt = "读 X 并报告 Y", Cause = "brief", Paused = paused,
    };

    [Fact]
    public async Task Answered_trace_passes()
    {
        var runner = new ReplayRunner((_, _, _) => Task.FromResult(new EvalTrace
        {
            Prompt = "读 X 并报告 Y", Answered = true, FinalAnswer = "结论：X 是 Y",
        }));

        var r = (await runner.RunAsync([Case("R-1")])).Should().ContainSingle().Subject;
        r.Passed.Should().BeTrue();
        r.Reason.Should().Be("通过");
    }

    [Fact]
    public async Task Empty_answer_fails()
    {
        // 这正是台账里"卡住/停下来了"那类失败 —— 重跑还是空回复就不算修好。
        var runner = new ReplayRunner((_, _, _) => Task.FromResult(new EvalTrace
        {
            Prompt = "读 X 并报告 Y", Answered = false,
        }));

        var r = (await runner.RunAsync([Case("R-1")])).Should().ContainSingle().Subject;
        r.Passed.Should().BeFalse();
        r.Reason.Should().Contain("没有给出最终回答");
    }

    [Fact]
    public async Task Error_trace_fails()
    {
        var runner = new ReplayRunner((_, _, _) => Task.FromResult(new EvalTrace
        {
            Answered = true, Error = "端点超时",
        }));

        var r = (await runner.RunAsync([Case("R-1")])).Should().ContainSingle().Subject;
        r.Passed.Should().BeFalse();
        r.Reason.Should().Be("端点超时");
    }

    [Fact]
    public async Task Execute_exception_fails_without_throwing()
    {
        var runner = new ReplayRunner((_, _, _) => throw new InvalidOperationException("崩了"));

        var r = (await runner.RunAsync([Case("R-1")])).Should().ContainSingle().Subject;
        r.Passed.Should().BeFalse();
        r.Reason.Should().Contain("崩了");
    }

    [Fact]
    public async Task Paused_case_is_not_executed()
    {
        var executed = false;
        var runner = new ReplayRunner((_, _, _) => { executed = true; return Task.FromResult(new EvalTrace()); });

        var r = (await runner.RunAsync([Case("R-1", paused: true)])).Should().ContainSingle().Subject;
        r.Passed.Should().BeFalse();
        r.Reason.Should().Contain("paused");
        executed.Should().BeFalse("停跑的题不能被悄悄执行");
    }

    [Fact]
    public async Task Report_shows_pass_rate_and_reasons()
    {
        var runner = new ReplayRunner((rc, _, _) => Task.FromResult(new EvalTrace
        {
            Answered = rc.Id == "R-ok",
        }));
        var cases = new[] { Case("R-ok"), Case("R-bad") };
        var results = await runner.RunAsync(cases);

        var report = ReplayRunner.FormatReport(cases, results);
        report.Should().Contain("1/2 通过");
        report.Should().Contain("R-ok");
        report.Should().Contain("R-bad");
        report.Should().Contain("没有给出最终回答");
    }

    [Fact]
    public void Report_with_no_cases_is_explicit()
    {
        ReplayRunner.FormatReport([], []).Should().Contain("没有回放题");
    }
}
