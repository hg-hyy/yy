// ─────────────────────────────────────────────────────────────────────────────
// AiModelLimitsTests —— 模型预算「可配」的看门人（2026-11-14）
//
// 这两组数字以前散在三处硬编码（AgentFactory 两处 MaxOutputTokens、
// VectorChatHistoryProvider 的 60 / 12000），用户没有开关：
//   ① 想验证「回复被截断 → 结局提示 → 继续生成」，只能改代码；
//   ② 长会话想多留历史，也只能改代码。
// 现在收口到 AiModelLimits + AiModel 可选字段。这组测试钉住四件事：
//   1. 留空 = 原有默认值（老配置升级后行为不变，不能悄悄改档）；
//   2. GLM 与非 GLM 的分档不变（8192 被 reasoning 挤占的历史事故）；
//   3. 显式配置优先，且 0/负数视同未填（UI 误输不能把请求打成 max_tokens=0）；
//   4. 子 Agent 按 descriptor.Model 换模型时，不沿用父模型的显式值。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class AiModelLimitsTests
{
    [Fact]
    public void MaxOutputTokens_DefaultTiersUnchanged()
    {
        // 老配置（三个新字段都是 null）必须落回历史行为
        var legacy = new AiModel { Model = "deepseek-v4-flash" };
        legacy.MaxOutputTokens.Should().BeNull();
        AiModelLimits.MaxOutputTokens(legacy).Should().Be(8192);

        var glm = new AiModel { Model = "GLM-5.3" };
        AiModelLimits.MaxOutputTokens(glm).Should().Be(32768);

        // 名字大小写不敏感（历史实现用 Contains(OrdinalIgnoreCase)）
        AiModelLimits.MaxOutputTokens(new AiModel { Model = "glm-4-plus" }).Should().Be(32768);

        // 空引用不抛（ResolveActiveConfig 抛之前不会有 null，但 helper 要能独立用）
        AiModelLimits.MaxOutputTokens(null).Should().Be(8192);
    }

    [Fact]
    public void MaxOutputTokens_ExplicitWins_IncludingDownscaleForTruncationTest()
    {
        // 调小验证截断：这是本次改动的直接动机
        var small = new AiModel { Model = "GLM-5.3", MaxOutputTokens = 256 };
        AiModelLimits.MaxOutputTokens(small).Should().Be(256);

        // 调大同样放行（端点上限由服务端兜底，代码不预判）
        var big = new AiModel { Model = "deepseek-v4-flash", MaxOutputTokens = 16384 };
        AiModelLimits.MaxOutputTokens(big).Should().Be(16384);
    }

    [Fact]
    public void InvalidValues_FallBackToDefaults()
    {
        // 0 / 负数 / 不填：一律按默认值。UI 用字符串解析，误输 "0" 必须变回默认，
        // 否则请求会带 max_tokens=0（多数端点直接 400，报错原文指不到配置）。
        AiModelLimits.MaxOutputTokens(new AiModel { Model = "qwen3-max", MaxOutputTokens = 0 })
            .Should().Be(8192);
        AiModelLimits.MaxOutputTokens(new AiModel { Model = "qwen3-max", MaxOutputTokens = -1 })
            .Should().Be(8192);

        AiModelLimits.HistoryMessageLimit(new AiModel { HistoryMessageLimit = 0 }).Should().Be(60);
        AiModelLimits.HistoryCharBudget(new AiModel { HistoryCharBudget = -5 }).Should().Be(12000);
    }

    [Fact]
    public void HistoryBudgets_DefaultsAndOverrides()
    {
        var legacy = new AiModel();
        AiModelLimits.HistoryMessageLimit(legacy).Should().Be(60);
        AiModelLimits.HistoryCharBudget(legacy).Should().Be(12000);

        var tuned = new AiModel { HistoryMessageLimit = 20, HistoryCharBudget = 4000 };
        AiModelLimits.HistoryMessageLimit(tuned).Should().Be(20);
        AiModelLimits.HistoryCharBudget(tuned).Should().Be(4000);
    }

    [Fact]
    public void CompactionThresholds_DefaultsMatchLegacyHardcode()
    {
        // 原硬编码：7 / 0x4000(16384) / 10 / 0x8000(32768)。
        // 留空必须落回同一组数字，否则升级后长会话的压缩行为会悄悄变。
        var legacy = new AiModel();
        AiModelLimits.CompactionToolResultMessages(legacy).Should().Be(7);
        AiModelLimits.CompactionSummarizeTokens(legacy).Should().Be(16384);
        AiModelLimits.CompactionSlidingTurns(legacy).Should().Be(10);
        AiModelLimits.CompactionTruncateTokens(legacy).Should().Be(32768);
    }

    [Fact]
    public void CompactionThresholds_OverridesApply()
    {
        var tuned = new AiModel
        {
            CompactionToolResultMessages = 4,
            CompactionSummarizeTokens = 8000,
            CompactionSlidingTurns = 6,
            CompactionTruncateTokens = 24000,
        };
        AiModelLimits.CompactionToolResultMessages(tuned).Should().Be(4);
        AiModelLimits.CompactionSummarizeTokens(tuned).Should().Be(8000);
        AiModelLimits.CompactionSlidingTurns(tuned).Should().Be(6);
        AiModelLimits.CompactionTruncateTokens(tuned).Should().Be(24000);
    }

    [Fact]
    public void CompactionTruncate_MustStayAboveSummarize()
    {
        // 填反了（截断 8000 < 摘要 16384）⇒ 摘要那道闸永远不会跑，用户只会看到模型突然失忆。
        // 代码把它抬到「摘要 × 2」，并给出「被调整过」的标记供日志提示。
        var wrong = new AiModel { CompactionSummarizeTokens = 16384, CompactionTruncateTokens = 8000 };
        AiModelLimits.CompactionTruncateTokens(wrong).Should().Be(32768);
        AiModelLimits.CompactionTruncateWasAdjusted(wrong).Should().BeTrue();

        // 相等也算无效（先截断后摘要没有意义）
        var equal = new AiModel { CompactionSummarizeTokens = 8192, CompactionTruncateTokens = 8192 };
        AiModelLimits.CompactionTruncateTokens(equal).Should().Be(16384);
        AiModelLimits.CompactionTruncateWasAdjusted(equal).Should().BeTrue();

        // 正常配置不动它
        var ok = new AiModel { CompactionSummarizeTokens = 8192, CompactionTruncateTokens = 20000 };
        AiModelLimits.CompactionTruncateTokens(ok).Should().Be(20000);
        AiModelLimits.CompactionTruncateWasAdjusted(ok).Should().BeFalse();

        // 默认配置也不算「被调整」
        AiModelLimits.CompactionTruncateWasAdjusted(new AiModel()).Should().BeFalse();
    }

    [Fact]
    public void MaxOutputTokensForName_IgnoresParentExplicitValue()
    {
        // 子 Agent 用 descriptor.Model 换成 glm 时，父模型（非 GLM）上配的 4000 不能带过去——
        // 那会把推理模型的 reasoning 直接卡死（历史事故：max_tokens 全耗在思考、正文为空）。
        AiModelLimits.MaxOutputTokensForName("GLM-5.3").Should().Be(32768);
        AiModelLimits.MaxOutputTokensForName("deepseek-v4-flash").Should().Be(8192);
        AiModelLimits.MaxOutputTokensForName(null).Should().Be(8192);
    }
}
