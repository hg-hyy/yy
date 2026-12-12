using System;
using System.IO;
using Agent.Middlewares;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 历史回放预算 A/B 观测的看门人（2026-11-15）。
///
/// 核心纪律：**只加观测、不改默认值**。用户此前只批了「删重复工具名单 / 动态挂载」，
/// ③收紧 HistoryCharBudget、④调低 CompactionSummarizeTokens 都没批 —— 这里用断言钉住，
/// 防止哪次"顺手优化"把默认值悄悄改了，导致所有 A/B 基线失效。
/// </summary>
public class ContextBudgetMeterTests
{
    [Fact]
    public void Format_ContainsEveryDimensionNeededForAB()
    {
        var line = ContextBudgetMeter.Format(
            new DateTime(2026, 11, 15, 9, 30, 0),
            messageLimit: 60, tokenBudget: 8000, summarizeTokens: 16384,
            fetched: 42, kept: 17, tokensBefore: 38210, tokensAfter: 9412);

        line.Should().StartWith("09:30:00");
        line.Should().Contain("limit=60").And.Contain("tokBudget=8000")
            .And.Contain("summarize=16384")
            .And.Contain("fetched=42").And.Contain("kept=17")
            .And.Contain("tok=38210->9412")
            .And.Contain("dropped=25").And.Contain("tokSaved=28798");
    }

    [Fact]
    public void Format_NeverReportsNegativeDropsOrSavings()
    {
        var line = ContextBudgetMeter.Format(DateTime.Now, 60, 8000, 16384,
            fetched: 3, kept: 5, tokensBefore: 100, tokensAfter: 200);

        line.Should().Contain("dropped=0").And.Contain("tokSaved=0",
            "异常输入也不能写出负数，否则 A/B 对比会出现假收益");
    }

    [Fact]
    public void Record_DoesNotThrow_AndUsesItsOwnLogFolder()
    {
        // 观测是旁路：写盘失败（只读目录 / 磁盘满）也不能把模型请求带崩。
        var ex = Record.Exception(() => ContextBudgetMeter.Record(60, 8000, 16384, 2, 2, 100, 100));
        ex.Should().BeNull();
        ContextBudgetMeter.LogSubDirectory.Should().Be("ContextBudget",
            "与 TokenUsage 明细分开，避免污染对账文件");
    }

    [Fact]
    public void DefaultBudgets_AreUnchanged_ThisChangeIsObservationOnly()
    {
        AiModelLimits.DefaultHistoryCharBudget.Should().Be(12000);
        AiModelLimits.DefaultCompactionSummarizeTokens.Should().Be(16384);

        var limits = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Core", "Models", "AiModelLimits.cs"));
        limits.Should().Contain("DefaultHistoryCharBudget = 12000");
        limits.Should().Contain("DefaultCompactionSummarizeTokens = 16384");
    }

    [Fact]
    public void EveryHistoryReplay_IsMeasured_AndEffectiveValueIsPassedIn()
    {
        var provider = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Providers", "VectorChatHistoryProvider.cs"));
        provider.Should().Contain("ContextBudgetMeter.Record(");
        provider.Should().Contain("CountTokens(kept)");
        provider.Should().Contain("return kept;", "观测不能取代真正的裁剪结果");

        var factory = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"));
        factory.Should().Contain("summarizeTokens: compactionSummarizeTokens",
            "压缩阈值要传进来，否则日志里的 summarize 永远是默认值，A/B 看不出改没改");
    }
}
