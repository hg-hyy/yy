using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 上下文用量面板的判据（2026-12-08）。
///
/// <para><b>这个面板有多容易出错</b>：分母（容量）与模型的真实窗口是两回事 ——
/// 截图里的 960K 是"展示口径"，而模型输出预算走 <c>AiModelLimits.ContextWindowTokens</c>。
/// 把两者混为一谈，调滑块就会悄悄改掉发给模型的 max_tokens，那是事故。</para>
///
/// <para><b>估算口径</b>：中文 1 字符≈1 token、ASCII 4 字符≈1 token。数字只用于看趋势，
/// 不判定溢出。</para>
/// </summary>
public class ContextUsageTests
{
    // ── 配置 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Default_capacity_matches_the_panel()
    {
        new ConfigModel().ContextCapacityTokens.Should().Be(960_000);
    }

    // ── token 估算 ────────────────────────────────────────────────────────

    [Fact]
    public void Empty_text_is_zero()
    {
        ContextUsageEstimator.EstimateTokens(null).Should().Be(0);
        ContextUsageEstimator.EstimateTokens("").Should().Be(0);
    }

    [Fact]
    public void Ascii_is_about_four_characters_per_token()
    {
        ContextUsageEstimator.EstimateTokens(new string('a', 8)).Should().Be(2);
        ContextUsageEstimator.EstimateTokens("abcd").Should().Be(1);
    }

    [Fact]
    public void Cjk_is_about_one_character_per_token()
    {
        ContextUsageEstimator.EstimateTokens("系统提示词").Should().Be(5);
    }

    [Fact]
    public void Mixed_text_adds_both_parts()
    {
        // 4 个 ASCII = 1 token；2 个中文 = 2 token
        ContextUsageEstimator.EstimateTokens("abcd你好").Should().Be(3);
    }

    // ── 汇总 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Build_keeps_all_five_categories_even_when_empty()
    {
        var snap = ContextUsageEstimator.Build(1_000_000,
            [("system", "你好"), ("tools", null), ("messages", new string('x', 400)), ("mcp", ""), ("skills", null)]);

        snap.Items.Should().HaveCount(5);
        snap.Items.Select(i => i.Key).Should().Contain(["system", "tools", "messages", "mcp", "skills"]);
        snap.Items.Single(i => i.Key == "tools").Tokens.Should().Be(0);
        snap.UsedTokens.Should().Be(2 + 100);
    }

    [Fact]
    public void Build_uses_labels_and_computes_ratio()
    {
        var labels = new Dictionary<string, string> { ["system"] = "系统提示词", ["tools"] = "工具及子智能体" };
        var snap = ContextUsageEstimator.Build(1_000, [("system", new string('中', 200)), ("tools", "abcd")], labels);

        snap.Items.Single(i => i.Key == "system").Label.Should().Be("系统提示词");
        snap.Items.Single(i => i.Key == "tools").Label.Should().Be("工具及子智能体");
        snap.Ratio.Should().BeApproximately(201.0 / 1000, 0.0001);
        snap.Note.Should().Contain("估算值", "数字不是实测，必须让看面板的人知道");
    }

    [Fact]
    public void Zero_capacity_does_not_throw()
    {
        var snap = ContextUsageEstimator.Build(0, [("system", "abc")]);

        snap.CapacityTokens.Should().Be(1, "分母不能是 0，否则比值无穷");
        snap.Ratio.Should().BeGreaterThan(0);
    }

    // ── 接线 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Host_exposes_capacity_and_estimate_without_touching_model_limits()
    {
        var src = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Web", "AgentWebHost.cs"));

        src.Should().Contain("MapGet(\"/v1/context-capacity\"");
        src.Should().Contain("MapPost(\"/v1/context-capacity\"");
        src.Should().Contain("MapPost(\"/v1/context-usage/estimate\"");
        src.Should().Contain("SaveAppConfig(\"Web 调整上下文容量\")");
        // 容量是展示口径：端点不能顺手改模型的真实窗口
        var segment = src[src.IndexOf("app.MapPost(\"/v1/context-capacity\"", StringComparison.Ordinal)..];
        segment = segment[..Math.Min(1200, segment.Length)];
        segment.Should().NotContain("ContextWindowTokens =");
    }
}

// ── 统一 meter（2026-12-09）──────────────────────────────────────────────

/// <summary>
/// 统一 meter：报告交叉验证的 P1 —— 数据本来就有，但碎在日志 / /v1/usage / 上下文面板三处。
/// 这里只验"归并口径"：不另建计量、不把读不到伪装成 0、turn/tokens/cost 全都在。
/// </summary>
public class UnifiedMeterTests
{
    [Fact]
    public void Meter_exposes_all_five_dimensions()
    {
        var src = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Web", "AgentWebHost.cs"));
        var at = src.IndexOf("app.MapGet(\"/v1/meter\"", StringComparison.Ordinal);
        at.Should().BeGreaterThan(-1, "要有统一 meter 端点");

        var body = src[at..(at + 2800)];
        body.Should().Contain("turn = new", "轮次维度");
        body.Should().Contain("elapsedMs", "耗时维度");
        body.Should().Contain("tokens = new", "token 维度");
        body.Should().Contain("cost = new", "费用维度");
        body.Should().Contain("context = new", "容量维度");
    }

    [Fact]
    public void Meter_reuses_existing_counters_instead_of_inventing_new_ones()
    {
        var src = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Web", "AgentWebHost.cs"));
        var at = src.IndexOf("app.MapGet(\"/v1/meter\"", StringComparison.Ordinal);
        var body = src[at..(at + 2800)];

        body.Should().Contain("Middlewares.RunBudgetGuard.Snapshot()", "turn 取现成的预算快照");
        body.Should().Contain("Middlewares.TokenMeter.CurrentSnapshot()", "tokens/cost 取现成的计量快照");
        body.Should().NotContain("new TokenMeter(", "不能另建计量器");
    }

    [Fact]
    public void Meter_does_not_fake_context_usage()
    {
        var src = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Web", "AgentWebHost.cs"));
        var at = src.IndexOf("app.MapGet(\"/v1/meter\"", StringComparison.Ordinal);
        var body = src[at..(at + 2800)];

        body.Should().Contain("POST /v1/context-usage/estimate",
            "后端拿不到浏览器历史，必须让前端补估算，不能报一个假的 used");
    }

    [Fact]
    public void TokenMeter_realtime_snapshot_marks_inactive_when_no_scope()
    {
        // 程序化调用（没有 Begin 计量盒）时返回空快照，active=false；
        // 面板据此显示"未启用计量"，而不是把 0 token 当成"没花钱"。
        var summary = Agent.Middlewares.TokenMeter.CurrentSnapshot();

        summary.IsEmpty.Should().BeTrue("无计量盒时 Records=0");
        summary.Total.Should().Be(0);
        summary.CostMicros.Should().Be(0);
    }
}
