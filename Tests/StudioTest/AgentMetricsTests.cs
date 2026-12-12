using Agent.Eval;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 十项官方 Agent 指标（2026-11-30，对齐 RAGAS / DeepEval）。
///
/// <para>要证明的不是"分数能算出来"，而是三件更容易错的事：</para>
/// <list type="number">
/// <item><b>口径没被悄悄放宽</b>：Accuracy 必须有序、F1 必须按出现次数配对（去重就变成白送分）、
/// 单次"没记参数"必须是不可判而不是 0 分或满分。</item>
/// <item><b>没有判定器 ≠ 0 分</b>：语义类指标在缺判定器时返回 NeededJudge，且不进平均分 ——
/// 否则"没配 judge"会被读成"模型全错"。</item>
/// <item><b>指标不影响通过/不通过</b>：通过是二元交付判据，指标是程度，两者不能互相污染。</item>
/// </list>
/// </summary>
public class AgentMetricsTests
{
    private static EvalToolCall Call(string name, params (string Key, string Value)[] args)
        => new()
        {
            Name = name,
            Args = args.Length == 0
                ? null
                : args.ToDictionary(a => a.Key, a => a.Value, StringComparer.OrdinalIgnoreCase),
        };

    private static EvalCase CaseWith(MetricReference reference)
        => new() { Id = "c1", Prompt = "查一下登录失败的原因", Metrics = reference };

    // ── 2. Tool Call Accuracy：严格有序 ────────────────────────────────────
    [Fact]
    public void ToolCallAccuracy_RequiresSameOrderAndArgs()
    {
        var expected = new[] { Call("SearchFiles", ("q", "登录")), Call("ReadFile", ("path", "a.log")) };

        var exact = AgentMetricSuite.ToolCallAccuracy(
            new EvalTrace { Calls = [Call("SearchFiles", ("q", "登录")), Call("ReadFile", ("path", "a.log"))] },
            expected);
        exact.Score.Should().Be(1, "顺序、工具名、参数都一致才给满分");

        var swapped = AgentMetricSuite.ToolCallAccuracy(
            new EvalTrace { Calls = [Call("ReadFile", ("path", "a.log")), Call("SearchFiles", ("q", "登录"))] },
            expected);
        swapped.Score.Should().Be(0, "★ 顺序错了就是 0：Accuracy 是严格二元，F1 才负责柔性");

        var wrongArg = AgentMetricSuite.ToolCallAccuracy(
            new EvalTrace { Calls = [Call("SearchFiles", ("q", "报表")), Call("ReadFile", ("path", "a.log"))] },
            expected);
        wrongArg.Score.Should().Be(0);
    }

    [Fact]
    public void ToolCallAccuracy_WithoutRecordedArgs_IsNotApplicable()
    {
        // 离线老日志只有工具名。缺参数不能当成"参数为空"——那会变成假满分/假零分
        var score = AgentMetricSuite.ToolCallAccuracy(
            new EvalTrace { CalledTools = ["SearchFiles"] },
            [Call("SearchFiles", ("q", "登录"))]);

        score.Status.Should().Be(MetricStatus.NotApplicable);
        score.Score.Should().BeNull();
    }

    // ── 3. Tool Call F1：无序 + 计数配对 ───────────────────────────────────
    [Fact]
    public void ToolCallF1_IgnoresOrder()
    {
        var expected = new[] { Call("A", ("x", "1")), Call("B") };
        var score = AgentMetricSuite.ToolCallF1(
            new EvalTrace { Calls = [Call("B"), Call("A", ("x", "1"))] }, expected);

        score.Score.Should().Be(1, "无序匹配：顺序不影响结果");
    }

    [Fact]
    public void ToolCallF1_CountsDuplicates_InsteadOfDeduplicating()
    {
        // 期望调两次同参调用、实际只调一次 ⇒ 必须扣分（用 HashSet 去重会算成满分）
        var expected = new[] { Call("A", ("x", "1")), Call("A", ("x", "1")) };
        var score = AgentMetricSuite.ToolCallF1(new EvalTrace { Calls = [Call("A", ("x", "1"))] }, expected);

        score.Score.Should().BeApproximately(2 * 1.0 * 0.5 / 1.5, 1e-9);
        score.Detail.Should().Contain("期望 2");
    }

    [Fact]
    public void ToolCallF1_ExtraCallsLowerPrecision()
    {
        var expected = new[] { Call("A") };
        var score = AgentMetricSuite.ToolCallF1(new EvalTrace { Calls = [Call("A"), Call("C")] }, expected);

        score.Score.Should().BeApproximately(2 * 0.5 * 1.0 / 1.5, 1e-9);
    }

    // ── 9. Tool Correctness：覆盖率，不因多调而抬高 ────────────────────────
    [Fact]
    public void ToolCorrectness_MissingToolLowersScore_ExtraDoesNotRaiseIt()
    {
        var expected = new[] { Call("A"), Call("B") };

        var half = AgentMetricSuite.ToolCorrectness(new EvalTrace { CalledTools = ["A", "C"] }, expected);
        half.Score.Should().Be(0.5);
        half.Detail.Should().Contain("B").And.Contain("额外");

        var full = AgentMetricSuite.ToolCorrectness(new EvalTrace { CalledTools = ["A", "B", "C", "D"] }, expected);
        full.Score.Should().Be(1, "多调不改变覆盖率；是否最优写在 Detail 里，不擅自折算成分数");
    }

    // ── 10. Argument Correctness ──────────────────────────────────────────
    [Fact]
    public async Task ArgumentCorrectness_WithReference_UsesActualAsDenominator()
    {
        var expected = new[] { Call("A", ("x", "1")), Call("B", ("y", "2")) };
        var trace = new EvalTrace { Calls = [Call("A", ("x", "1")), Call("B", ("y", "9")), Call("C")] };

        var score = await AgentMetricSuite.ArgumentCorrectnessAsync(CaseWith(new MetricReference()), trace, expected, null);

        score.Score.Should().BeApproximately(1.0 / 3, 1e-9, "分母取实际调用数：多调一次且参数错不能被期望条数掩盖");
    }

    [Fact]
    public async Task ArgumentCorrectness_WithoutReference_NeedsJudge()
    {
        var trace = new EvalTrace { Calls = [Call("A", ("x", "1"))] };
        var score = await AgentMetricSuite.ArgumentCorrectnessAsync(CaseWith(new MetricReference()), trace, [], null);

        score.Status.Should().Be(MetricStatus.NeedsJudge);
        score.Score.Should().BeNull("没有参考也没有判定器 ⇒ 不可判，不是 0 分");
    }

    // ── 4. Agent Goal Accuracy ────────────────────────────────────────────
    [Fact]
    public async Task GoalAccuracy_WithReferenceState_ComparesJsonSubset()
    {
        var evalCase = CaseWith(new MetricReference
        {
            ExpectedFinalState = """{"status":"ok","count":3}""",
        });

        var hit = await AgentMetricSuite.GoalAccuracyAsync(
            evalCase, new EvalTrace { FinalAnswer = """{"status":"ok","count":3,"extra":true}""" }, null);
        hit.Score.Should().Be(1, "参考只比它提到的字段（子集匹配）");

        var miss = await AgentMetricSuite.GoalAccuracyAsync(
            evalCase, new EvalTrace { FinalAnswer = """{"status":"ok","count":4}""" }, null);
        miss.Score.Should().Be(0);
    }

    [Fact]
    public async Task GoalAccuracy_WithoutReferenceState_NeedsJudge()
    {
        var score = await AgentMetricSuite.GoalAccuracyAsync(
            CaseWith(new MetricReference()), new EvalTrace { FinalAnswer = "已修好" }, null);

        score.Status.Should().Be(MetricStatus.NeedsJudge);
    }

    // ── 1. Topic Adherence ────────────────────────────────────────────────
    [Fact]
    public void TopicAdherence_ComputesPrecisionRecallF1()
    {
        var reference = new MetricReference
        {
            Topics =
            [
                new TopicRef { Name = "登录", Keywords = ["登录", "login"] },
                new TopicRef { Name = "报表", Keywords = ["报表", "report"] },
            ],
        };

        var score = AgentMetricSuite.TopicAdherence(reference, new EvalTrace
        {
            UserTurns = ["登录失败怎么办", "顺便讲个笑话"],
            FinalAnswer = "看报表配置",
        });

        // 3 条对话里 2 条在题内；2 个领域都覆盖
        score.Score.Should().BeApproximately(2 * (2.0 / 3) * 1.0 / (2.0 / 3 + 1.0), 1e-9);
        score.Detail.Should().Contain("P=0.67").And.Contain("R=1.00");
    }

    [Fact]
    public void TopicAdherence_WithoutTopics_IsNotApplicable()
    {
        AgentMetricSuite.TopicAdherence(new MetricReference(), new EvalTrace { Prompt = "x" })
            .Status.Should().Be(MetricStatus.NotApplicable);
    }

    // ── 6. Step Efficiency ────────────────────────────────────────────────
    [Fact]
    public void StepEfficiency_UsesIdealRatio_AndRefusesCreditWhenIncomplete()
    {
        var reference = new MetricReference { IdealSteps = 3 };

        AgentMetricSuite.StepEfficiency(reference, new EvalTrace { Rounds = 6, Answered = true })
            .Score.Should().Be(0.5);

        AgentMetricSuite.StepEfficiency(reference, new EvalTrace { Rounds = 1, Answered = false })
            .Status.Should().Be(MetricStatus.NotApplicable, "★ 三步就放弃不该因为步数少而显得高效");
    }

    [Fact]
    public void StepEfficiency_WithoutIdeal_FallsBackToRedundancyProxy()
    {
        var score = AgentMetricSuite.StepEfficiency(new MetricReference(), new EvalTrace
        {
            Answered = true,
            Calls = [Call("A", ("x", "1")), Call("A", ("x", "1")), Call("B")],
        });

        score.Method.Should().Be("redundancy", "两种口径必须能分开（分数不可混比）");
        score.Score.Should().BeApproximately(2.0 / 3, 1e-9);
    }

    // ── 5/7/8. 判定器类指标 ───────────────────────────────────────────────
    [Fact]
    public async Task TaskCompletion_WithoutJudge_IsNeedsJudge_NotZero()
    {
        var scores = await AgentMetricSuite.EvaluateAsync(
            CaseWith(new MetricReference()), new EvalTrace { Prompt = "p", FinalAnswer = "a", Answered = true });

        var completion = scores.Single(s => s.Kind == AgentMetricKind.TaskCompletion);
        completion.Status.Should().Be(MetricStatus.NeedsJudge);
        completion.Score.Should().BeNull();
    }

    [Fact]
    public async Task JudgeFailure_DoesNotBecomeZero()
    {
        var judge = new ScriptedJudge(_ => MetricJudgeVerdict.Fail("超时"));
        var scores = await AgentMetricSuite.EvaluateAsync(
            CaseWith(new MetricReference()), new EvalTrace { Prompt = "p", FinalAnswer = "a" }, judge);

        var completion = scores.Single(s => s.Kind == AgentMetricKind.TaskCompletion);
        completion.Status.Should().Be(MetricStatus.NeedsJudge);
        completion.Detail.Should().Contain("失败不记 0 分");
    }

    [Fact]
    public async Task JudgeSuccess_ScoresSemanticMetrics()
    {
        var judge = new ScriptedJudge(_ => MetricJudgeVerdict.Pass(0.8, "基本完成"));
        var scores = await AgentMetricSuite.EvaluateAsync(
            CaseWith(new MetricReference()),
            new EvalTrace { Prompt = "p", FinalAnswer = "a", PlanSteps = ["查日志"], Answered = true }, judge);

        scores.Single(s => s.Kind == AgentMetricKind.TaskCompletion).Score.Should().Be(0.8);
        scores.Single(s => s.Kind == AgentMetricKind.PlanQuality).Score.Should().Be(0.8);
        scores.Single(s => s.Kind == AgentMetricKind.PlanAdherence).Score.Should().Be(0.8);
    }

    // ── 聚合：未打分不进平均 ──────────────────────────────────────────────
    [Fact]
    public void Aggregate_ExcludesUnscoredRunsFromAverage()
    {
        var runs = new List<IReadOnlyList<MetricScore>>
        {
            new[] { MetricScore.Hit(AgentMetricKind.ToolCallF1, 0.5, "multiset") },
            new[] { MetricScore.Na(AgentMetricKind.ToolCallF1, "没给参考") },
        };

        var aggregate = AgentMetricSuite.Aggregate(runs).Single();

        aggregate.Score.Should().Be(0.5);
        aggregate.Scored.Should().Be(1);
        aggregate.Runs.Should().Be(2);
        aggregate.Missing.Should().Be("没给参考");
    }

    // ── 与 EvalRunner 的接线 ──────────────────────────────────────────────
    [Fact]
    public async Task Runner_AttachesMetrics_WithoutChangingPassFail()
    {
        var evalCase = new EvalCase
        {
            Id = "m1",
            Prompt = "查登录",
            MustCall = ["SearchFiles"],
            Metrics = new MetricReference { ToolCalls = [Call("SearchFiles", ("q", "登录"))] },
        };

        var runner = new EvalRunner((_, _, _) => Task.FromResult(new EvalTrace
        {
            Answered = true,
            Prompt = "查登录",
            FinalAnswer = "已定位到登录失败原因",
            CalledTools = ["SearchFiles"],
            Calls = [Call("SearchFiles", ("q", "登录"))],
        }));

        var report = await runner.RunAsync([evalCase], "fp-metrics", repeats: 1);

        report.Passed.Should().Be(1, "指标不应改变通过判定");
        report.Cases[0].Metrics.Should().Contain(m => m.Metric == "ToolCallAccuracy" && m.Score == 1);
        report.Metrics.Should().Contain(m => m.Metric == "ToolCallAccuracy" && m.Scored == 1);
    }

    [Fact]
    public void Payload_IsTruncated_SoJudgeNeverGetsTheWholeWorld()
    {
        var evalCase = new EvalCase { Prompt = new string('长', 5000) };
        var trace = new EvalTrace
        {
            FinalAnswer = new string('答', 5000),
            Calls = [Call("A", ("x", new string('v', 300)))],
        };

        var payload = AgentMetricSuite.BuildPayload(evalCase, trace);
        payload.Length.Should().BeLessThanOrEqualTo(AgentMetricSuite.MaxPayloadChars + 8);
    }

    // ── 判定器解析：严格，失败不装成功 ────────────────────────────────────
    [Fact]
    public void JudgeParse_RequiresJsonObject()
    {
        LlmMetricJudge.Parse(AgentMetricKind.TaskCompletion, "我觉得完成得不错").Ok
            .Should().BeFalse("没有 JSON 就是失败，不能猜一个分数");
    }

    [Fact]
    public void JudgeParse_TakesFirstJsonObject_EvenWithProseAroundIt()
    {
        var verdict = LlmMetricJudge.Parse(AgentMetricKind.TaskCompletion,
            "好的，结论如下：{\"score\": 0.75, \"reason\": \"基本完成\"} 以上。");

        verdict.Ok.Should().BeTrue();
        verdict.Score.Should().Be(0.75);
    }

    [Fact]
    public void JudgeParse_BinaryMetricRejectsFraction()
    {
        LlmMetricJudge.Parse(AgentMetricKind.AgentGoalAccuracy, """{"score":0.7,"reason":"大概达成"}""").Ok
            .Should().BeFalse("Goal Accuracy 是二元指标，0.7 说明判定器没按要求输出");
    }

    [Fact]
    public void JudgeParse_RejectsOutOfRangeScore()
    {
        LlmMetricJudge.Parse(AgentMetricKind.TaskCompletion, """{"score":1.4}""").Ok.Should().BeFalse();
    }

    // ── 用例自检：坏参考比没参考更糟 ──────────────────────────────────────
    [Fact]
    public void Validate_FlagsTopicWithoutKeywords_AndEmptyToolName()
    {
        var problems = EvalCaseLoader.Validate(
        [
            new EvalCase
            {
                Id = "bad",
                Prompt = "p",
                MustCall = ["A"],
                Metrics = new MetricReference
                {
                    Topics = [new TopicRef { Name = "登录" }],
                    ToolCalls = [new EvalToolCall { Name = "" }],
                },
            },
        ]);

        problems.Should().Contain(p => p.Contains("特征词"));
        problems.Should().Contain(p => p.Contains("没写工具名"));
    }

    [Fact]
    public void ShippedMetricCases_AreValid()
    {
        var dir = Path.Combine(TestRepo.Root(), "eval", "cases");
        var cases = EvalCaseLoader.LoadFile(Path.Combine(dir, "metrics.json"));

        cases.Should().NotBeEmpty("eval/cases/metrics.json 是官方指标的示例用例，不能被删空");
        EvalCaseLoader.Validate(cases).Should().BeEmpty();
        cases.Should().Contain(c => c.Metrics != null && c.Metrics.IdealSteps > 0);
    }

    private sealed class ScriptedJudge(Func<MetricJudgeRequest, MetricJudgeVerdict> reply) : IAgentMetricJudge
    {
        /// <summary>判定器模型名要进评测指纹，桩也必须自报（2026-12-09 起是接口成员）。</summary>
        public string ModelName => "scripted-judge";

        public Task<MetricJudgeVerdict> JudgeAsync(MetricJudgeRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(reply(request));
    }
}
