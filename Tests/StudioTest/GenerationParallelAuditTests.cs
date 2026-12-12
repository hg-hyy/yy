using Agent.Services;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// P4 并行审计的合并逻辑（2026-12-10）。
///
/// <para><b>验什么</b>：三路独立审计后必须合成一个结果，而且合并方向不能反——
/// 任一维度不过就是整体不过（不能"平均一下放过去"）；整体分取**最低**（最差维度决定质量）。
/// 判反的代价是：明明有硬伤的内容被判通过，下游拿着它去生成用例。</para>
/// </summary>
public class GenerationParallelAuditTests
{
    [Fact]
    public void Merge_takes_lowest_score_and_requires_all_pass()
    {
        var results = new[]
        {
            new AIReviewResult { Passed = true, Score = "90", Suggestions = "覆盖完整" },   // 完整性
            new AIReviewResult { Passed = false, Score = "60", Suggestions = "逻辑有洞" },  // 逻辑性
            new AIReviewResult { Passed = true, Score = "85", Suggestions = "" },           // 准确性
        };

        var merged = GenerateService.MergeAudit(results);

        merged.Passed.Should().BeFalse("任一维度不过 = 整体不过，不能平均放行");
        merged.Score.Should().Be("60", "取最低分，最差维度决定整体质量");
        merged.Suggestions.Should().Contain("【完整性】");
        merged.Suggestions.Should().Contain("【逻辑性】");
        merged.Suggestions.Should().Contain("覆盖完整");
        merged.Suggestions.Should().Contain("逻辑有洞");
    }

    [Fact]
    public void Merge_all_pass_keeps_lowest_score()
    {
        var results = new[]
        {
            new AIReviewResult { Passed = true, Score = "95", Suggestions = "好" },
            new AIReviewResult { Passed = true, Score = "80", Suggestions = "" },
            new AIReviewResult { Passed = true, Score = "88", Suggestions = "" },
        };

        var merged = GenerateService.MergeAudit(results);

        merged.Passed.Should().BeTrue();
        merged.Score.Should().Be("80", "全过时仍取最低分，不虚高");
    }

    [Fact]
    public void Merge_handles_unparsable_score_as_zero()
    {
        var results = new[]
        {
            new AIReviewResult { Passed = true, Score = "abc", Suggestions = "" },
            new AIReviewResult { Passed = true, Score = "90", Suggestions = "" },
            new AIReviewResult { Passed = true, Score = "90", Suggestions = "" },
        };

        var merged = GenerateService.MergeAudit(results);

        merged.Score.Should().Be("0", "解析不了的分数按 0 处理（保守，不虚高）");
    }

    [Fact]
    public void Merge_empty_suggestions_are_skipped()
    {
        var results = new[]
        {
            new AIReviewResult { Passed = true, Score = "90", Suggestions = "" },
            new AIReviewResult { Passed = true, Score = "90", Suggestions = "" },
            new AIReviewResult { Passed = true, Score = "90", Suggestions = "" },
        };

        var merged = GenerateService.MergeAudit(results);

        merged.Suggestions.Should().BeEmpty("三路都没建议时不要拼出一堆空标题");
    }
}
