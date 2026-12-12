using Agent.Eval;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 评测指纹的覆盖面（2026-12-04，P2-19a）。
///
/// <para><b>为什么指纹比"多算一个指标"重要</b>：指纹的作用是拦住"不可比的两次比较"。
/// 它漏一项，就会产生一整类假结论 —— 改了 rubric 却以为产品变好、换了 judge 却以为质量下降。
/// 所以这里的断言全部是"改了 X ⇒ 指纹必须变"，而不是"指纹是个 16 位字符串"。</para>
/// </summary>
public class EvalFingerprintTests
{
    private static EvalCase Case(string id = "c1", string prompt = "看下日志",
        string[]? must = null, string[]? mustNot = null, string? category = null)
        => new()
        {
            Id = id,
            Prompt = prompt,
            Category = category ?? "",
            MustCall = must?.ToList() ?? [],
            MustNotCall = mustNot?.ToList() ?? [],
        };

    // ── 用例侧 ────────────────────────────────────────────────────────

    [Fact]
    public void SameCases_ProduceSameFingerprint_RegardlessOfOrder()
    {
        var a = new[] { Case("a"), Case("b", "看下配置") };
        var b = new[] { Case("b", "看下配置"), Case("a") };

        EvalRunner.Fingerprint(a).Should().Be(EvalRunner.Fingerprint(b),
            "用例顺序不影响判据 —— 否则换个文件名顺序就'不可比'了");
    }

    [Fact]
    public void ChangedAssertion_ChangesFingerprint()
    {
        var before = EvalRunner.Fingerprint([Case(must: ["ReadFile"])]);
        var after = EvalRunner.Fingerprint([Case(must: ["SearchFiles"])]);

        before.Should().NotBe(after);
    }

    [Fact]
    public void ChangedMetrics_ChangesFingerprint()
    {
        // ★ 这是本项要修的核心漏洞：旧实现完全忽略 metrics，
        //   于是"把参考主题放宽"这种判据修改不会被任何东西发现。
        var strict = Case();
        strict.Metrics = new MetricReference { IdealSteps = 3 };

        var loose = Case();
        loose.Metrics = new MetricReference { IdealSteps = 8 };

        EvalRunner.Fingerprint([strict]).Should().NotBe(
            EvalRunner.Fingerprint([loose]),
            "改判据＝改尺子，尺子变了两次分数不可比");
    }

    [Fact]
    public void ChangedMetricsReferenceTopics_ChangesFingerprint()
    {
        var a = Case();
        a.Metrics = new MetricReference
        {
            Topics = [new TopicRef { Name = "日志" }],
        };

        var b = Case();
        b.Metrics = new MetricReference
        {
            Topics = [new TopicRef { Name = "配置" }],
        };

        EvalRunner.Fingerprint([a]).Should().NotBe(EvalRunner.Fingerprint([b]));
    }

    [Fact]
    public void EmptyMetrics_EqualsNoMetrics()
    {
        var withEmpty = Case();
        withEmpty.Metrics = new MetricReference();

        EvalRunner.Fingerprint([withEmpty]).Should().Be(
            EvalRunner.Fingerprint([Case()]),
            "空 metrics 与没写 metrics 是同一件事，不该产生两个指纹");
    }

    [Fact]
    public void ChangedCategory_ChangesFingerprint()
    {
        EvalRunner.Fingerprint([Case(category: "回归")]).Should().NotBe(
            EvalRunner.Fingerprint([Case(category: "冒烟")]),
            "分类决定分组统计口径");
    }

    // ── 环境侧 ────────────────────────────────────────────────────────

    [Fact]
    public void Env_ChangesFingerprint()
    {
        var cases = new[] { Case() };
        var baseline = EvalRunner.Fingerprint(cases);

        var withEnv = EvalRunner.Fingerprint(cases, new EvalEnv
        {
            Model = "glm-4.6",
            JudgeModel = "none",
            PromptHash = "a1b2c3d4",
            ToolSetHash = "e5f6f7a8",
            PlanMode = "off",
        });

        withEnv.Should().NotBe(baseline,
            "带了环境信息就与'什么都不带'不是同一个判据");
    }

    [Fact]
    public void DifferentJudgeModel_ChangesFingerprint()
    {
        var cases = new[] { Case() };

        var haiku = EvalRunner.Fingerprint(cases, new EvalEnv { JudgeModel = "haiku" });
        var glm = EvalRunner.Fingerprint(cases, new EvalEnv { JudgeModel = "glm-4.6" });

        haiku.Should().NotBe(glm,
            "换了判定器却沿用同一指纹 ⇒ 分数差异被误读成产品退化");
    }

    [Fact]
    public void DifferentPromptHash_ChangesFingerprint()
    {
        var cases = new[] { Case() };

        EvalRunner.Fingerprint(cases, new EvalEnv { PromptHash = "11111111" }).Should().NotBe(
            EvalRunner.Fingerprint(cases, new EvalEnv { PromptHash = "22222222" }),
            "改一行 system prompt 就是改判据 —— 它决定了模型看到什么");
    }

    [Fact]
    public void DifferentPlanMode_ChangesFingerprint()
    {
        var cases = new[] { Case() };

        EvalRunner.Fingerprint(cases, new EvalEnv { PlanMode = "plan" }).Should().NotBe(
            EvalRunner.Fingerprint(cases, new EvalEnv { PlanMode = "off" }),
            "计划模式下模型先出计划再执行，与直接执行不是同一件事");
    }

    [Fact]
    public void SameEnv_IsStable()
    {
        var cases = new[] { Case() };
        var env = new EvalEnv
        {
            Model = "m", JudgeModel = "j", PromptHash = "p", ToolSetHash = "t", PlanMode = "off",
        };

        EvalRunner.Fingerprint(cases, env).Should().Be(EvalRunner.Fingerprint(cases, env));
    }

    // ── EvalEnv 自身 ──────────────────────────────────────────────────

    [Fact]
    public void ToParts_NormalizesMissingValues()
    {
        var parts = new EvalEnv().ToParts();

        parts.Should().HaveCount(5);
        parts.Should().Contain("model=unknown");
        parts.Should().Contain("judge=none");
        parts.Should().Contain("prompt=unknown");
        parts.Should().Contain("tools=unknown");
        parts.Should().Contain("plan=unknown");
    }

    [Fact]
    public void ToParts_OrderIsFixed()
    {
        var env = new EvalEnv
        {
            Model = "m", JudgeModel = "j", PromptHash = "p", ToolSetHash = "t", PlanMode = "plan",
        };

        env.ToParts().Should().ContainInOrder("model=m", "judge=j", "prompt=p", "tools=t", "plan=plan");
    }

    [Fact]
    public void Detect_DoesNotThrow_AndAlwaysHasJudge()
    {
        // 不存在的会话、空 judge 都要能安全探测（评测入口不允许因为探测失败而崩）
        var env = EvalEnv.Detect();

        env.JudgeModel.Should().Be("none", "没传 judge 就如实记 none，而不是留空");
        env.ToParts().Should().HaveCount(5);
    }

    [Fact]
    public void Detect_WithJudgeModel_RecordsIt()
    {
        EvalEnv.Detect("glm-4.6").JudgeModel.Should().Be("glm-4.6");
        EvalEnv.Detect("  ").JudgeModel.Should().Be("none", "空白等同没传");
    }
}
