using Agent.Middlewares;
using Agent.Services;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 按观测自动调「主动提前轮换」比例（2026-12-02，C2 的最后一公里）。
///
/// <para>要证明五件事：</para>
/// <para>① 日志行能解析出模型 / 是否轮换 / 是否硬裁（<c>trim=1</c>）；</para>
/// <para>② 两个信号方向相反：硬裁高 ⇒ 提前轮换，轮换率高 ⇒ 推迟；两者同时高以硬裁为准；</para>
/// <para>③ 安全阀：样本不足不动、单次 ≤10、夹在 [50,90]；</para>
/// <para>④ **用户显式配置永远优先**，自动调参不覆盖人手值；</para>
/// <para>⑤ 结论落在 <c>logs/rotation-tuning.json</c>（可审计可回滚），不写进 AI 配置。</para>
/// </summary>
public class RotationTuningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ts-tuning-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _logDir;
    private readonly string _store;

    public RotationTuningTests()
    {
        _logDir = Path.Combine(_root, "ContextBudget");
        _store = Path.Combine(_root, "rotation-tuning.json");
        Directory.CreateDirectory(_logDir);

        RotationTuning.ResetForTests();
        RotationTuning.LogDirOverride = _logDir;
        RotationTuning.StorePathOverride = _store;
    }

    public void Dispose()
    {
        RotationTuning.ResetForTests();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private static BudgetObservation Fetch(string? model = "glm-5", bool trimmed = false)
        => new(model, IsRotation: false, TurnsDropped: 0, Trimmed: trimmed);

    private static BudgetObservation Rotation(string? model = "glm-5", int turns = 4)
        => new(model, IsRotation: true, TurnsDropped: turns, Trimmed: false);

    // ── ① 解析 ───────────────────────────────────────────────────────────

    [Fact]
    public void Parse_ReadsModelAndTrimFlag()
    {
        var fetchLine = ContextBudgetMeter.Format(DateTime.Now, 60, 12000, 16384,
            42, 17, 38210, 9412, model: "glm-5", trimmed: true);

        var parsed = RotationTuning.Parse(fetchLine)!;
        parsed.Model.Should().Be("glm-5", "按模型调比例的前提是日志里分得清模型");
        parsed.Trimmed.Should().BeTrue("trim=1 才是「轮换之后仍撞墙」");
        parsed.IsRotation.Should().BeFalse();

        var rotLine = ContextBudgetMeter.FormatRotation(DateTime.Now, 75, 50, 12000, 6000, 4, "note-1", "glm-5");
        var rotation = RotationTuning.Parse(rotLine)!;
        rotation.IsRotation.Should().BeTrue();
        rotation.TurnsDropped.Should().Be(4);
        rotation.Model.Should().Be("glm-5");

        RotationTuning.Parse("随便一行不是预算日志").Should().BeNull();
        RotationTuning.Parse(null).Should().BeNull();
    }

    // ── ② 两个信号 ───────────────────────────────────────────────────────

    [Fact]
    public void HighHardTrim_RotatesEarlier()
    {
        // 30 次请求里 6 次"轮换后仍撞墙"（20% ≥ 10%）
        var observations = Enumerable.Range(0, 24).Select(_ => Fetch(trimmed: false))
            .Concat(Enumerable.Range(0, 6).Select(_ => Fetch(trimmed: true)))
            .ToList();

        var verdict = RotationTuning.Recommend(75, RotationTuning.Aggregate(observations, "glm-5"));

        verdict.Changed.Should().BeTrue();
        verdict.Percent.Should().Be(65, "硬裁率高 ⇒ 阈值偏高 ⇒ 提前 10 个百分点");
        verdict.Reason.Should().Contain("硬裁率");
    }

    [Fact]
    public void HighRotationRateWithLowTrim_RotatesLater()
    {
        // 32 次请求里 12 次轮换（37.5% ≥ 35%），没有硬裁
        var observations = Enumerable.Range(0, 20).Select(_ => Fetch())
            .Concat(Enumerable.Range(0, 12).Select(_ => Rotation()))
            .ToList();

        var verdict = RotationTuning.Recommend(75, RotationTuning.Aggregate(observations, "glm-5"));

        verdict.Changed.Should().BeTrue();
        verdict.Percent.Should().Be(80, "换得太碎 ⇒ 推迟 5 个百分点（上限 90）");
        verdict.Reason.Should().Contain("轮换率");
    }

    [Fact]
    public void BothHigh_HardTrimWins()
    {
        // 各 30%：既频繁轮换又频繁硬裁 —— 多存笔记是成本，撞墙截断是事故
        var observations = Enumerable.Range(0, 12).Select(_ => Fetch())
            .Concat(Enumerable.Range(0, 9).Select(_ => Fetch(trimmed: true)))
            .Concat(Enumerable.Range(0, 9).Select(_ => Rotation()))
            .ToList();

        var verdict = RotationTuning.Recommend(75, RotationTuning.Aggregate(observations, "glm-5"));

        verdict.Percent.Should().Be(65, "两者同时高时以硬裁为准（安全优先）");
    }

    [Fact]
    public void HealthyTraffic_KeepsCurrentValue()
    {
        var observations = Enumerable.Range(0, 100).Select(_ => Fetch())
            .Concat(Enumerable.Range(0, 5).Select(_ => Rotation()))
            .ToList();

        var verdict = RotationTuning.Recommend(75, RotationTuning.Aggregate(observations, "glm-5"));

        verdict.Changed.Should().BeFalse("健康就别动 —— 每次启动都改一点等于没结论");
        verdict.Percent.Should().Be(75);
    }

    // ── ③ 安全阀 ─────────────────────────────────────────────────────────

    [Fact]
    public void TooFewSamples_KeepsCurrentValue()
    {
        var observations = Enumerable.Range(0, 10).Select(_ => Fetch(trimmed: true)).ToList();

        var verdict = RotationTuning.Recommend(75, RotationTuning.Aggregate(observations, "glm-5"));

        verdict.Changed.Should().BeFalse("19 次以下的噪声比信号大");
        verdict.Reason.Should().Contain("样本不足");
    }

    [Fact]
    public void Percent_IsClamped_AndStepIsBounded()
    {
        var hard = Enumerable.Range(0, 30).Select(_ => Fetch(trimmed: true)).ToList();
        var stats = RotationTuning.Aggregate(hard, "glm-5");

        RotationTuning.Recommend(55, stats).Percent.Should().Be(50, "地板 50：再低等于刚开始聊就轮换");
        RotationTuning.Recommend(75, stats).Percent.Should().Be(65, "单次最多 10 个百分点");

        var rotating = Enumerable.Range(0, 20).Select(_ => Fetch())
            .Concat(Enumerable.Range(0, 30).Select(_ => Rotation()))
            .ToList();
        var rotStats = RotationTuning.Aggregate(rotating, "glm-5");
        RotationTuning.Recommend(88, rotStats).Percent.Should().Be(90, "天花板 90：再高等于没提前轮换");
    }

    [Fact]
    public void Aggregate_FiltersByModel()
    {
        var observations = new[] { Fetch("glm-5"), Fetch("glm-5", trimmed: true), Fetch("deepseek"), Rotation("deepseek") };

        RotationTuning.Aggregate(observations, "glm-5").Fetches.Should().Be(2);
        RotationTuning.Aggregate(observations, "deepseek").Rotations.Should().Be(1);
        RotationTuning.Aggregate(observations, null).Fetches.Should().Be(3, "null = 不过滤");
    }

    // ── ④ 生效顺序：用户配置 > 自动调参 > 默认 ─────────────────────────────

    [Fact]
    public void ExplicitUserConfig_AlwaysWins()
    {
        WriteLog(model: "glm-5", fetches: 30, trimmed: 15, rotations: 0);
        RotationTuning.Refresh("glm-5");

        RotationTuning.Effective(new AiModel { Model = "glm-5" })
            .Should().Be(65, "没有用户配置时用自动调参的结论");

        RotationTuning.Effective(new AiModel { Model = "glm-5", HistoryRotationTriggerPercent = 100 })
            .Should().Be(100, "用户填了 100（关闭）就不许自动改回去");

        RotationTuning.Effective(new AiModel { Model = "glm-5", HistoryRotationTriggerPercent = 60 })
            .Should().Be(60, "人手填的值永远优先");
    }

    [Fact]
    public void NoObservations_FallsBackToDefault()
    {
        RotationTuning.Effective(new AiModel { Model = "从未跑过的模型" })
            .Should().Be(AiModelLimits.DefaultHistoryRotationTriggerPercent);
    }

    // ── ⑤ 落盘 ───────────────────────────────────────────────────────────

    [Fact]
    public void Refresh_PersistsVerdictWithEvidence()
    {
        WriteLog(model: "glm-5", fetches: 40, trimmed: 12, rotations: 2);

        RotationTuning.Refresh("glm-5");

        File.Exists(_store).Should().BeTrue("结论要能审计/回滚，所以落文件而不是改 AI 配置");
        var entry = RotationTuning.Load()["glm-5"];
        entry.Percent.Should().Be(65);
        entry.Samples.Should().Be(40);
        entry.Reason.Should().Contain("硬裁率");
    }

    [Fact]
    public void Refresh_DoesNotRewriteWhenHealthy()
    {
        WriteLog(model: "glm-5", fetches: 100, trimmed: 0, rotations: 3);

        RotationTuning.Refresh("glm-5");

        File.Exists(_store).Should().BeFalse("健康就别动：每次启动都写一条等于没有结论");
    }

    [Fact]
    public void Refresh_ReadsOnlyRecentLogFiles()
    {
        WriteLog(model: "glm-5", fetches: 30, trimmed: 15, rotations: 0, day: DateTime.Now.AddDays(-30));

        RotationTuning.Refresh("glm-5");

        RotationTuning.Effective(new AiModel { Model = "glm-5" })
            .Should().Be(AiModelLimits.DefaultHistoryRotationTriggerPercent, "窗口外的日志不参与判断");
    }

    /// <summary>写一份假的预算日志（文件名就是日期）。</summary>
    private void WriteLog(string model, int fetches, int trimmed, int rotations, DateTime? day = null)
    {
        var at = day ?? DateTime.Now;
        var path = Path.Combine(_logDir, $"{at:yyyyMMdd}.log");
        var lines = new List<string>();

        for (int i = 0; i < fetches; i++)
        {
            lines.Add(ContextBudgetMeter.Format(at, 60, 12000, 16384,
                40, 20, 9000, 8000, model: model, trimmed: i < trimmed));
        }
        for (int i = 0; i < rotations; i++)
        {
            lines.Add(ContextBudgetMeter.FormatRotation(at, 75, 50, 12000, 6000, 4, "n" + i, model));
        }

        File.AppendAllLines(path, lines);
    }
}
