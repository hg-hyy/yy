using Core.Helpers;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 中文时间表达解析（2026-12-04，调研报告 ⑥）。
///
/// <para><b>为什么必须自己写</b>：Hindsight 为中文时间单独写了 1845 行规则 —— 因为通用 NLP 库
/// （dateparser）对中文会返回 None、把整个区间压成单日、或做子串误判。我们的场景窄，
/// 只覆盖高频说法，但同样不能交给通用库。</para>
///
/// <para><b>两个都要测</b>：范围算得对不对，以及**时间词有没有从检索串里剥干净** ——
/// 剥不干净的话，「上周」会变成「上」「周」两个单字 token 参与全文匹配，既挤掉真正想搜的词，
/// 又把整库都匹配上。</para>
/// </summary>
public class ChineseTimeRangeTests
{
    // 2026-12-05 是周六
    private static readonly DateTime Now = new(2026, 12, 5, 10, 0, 0);

    private static string Range(string query)
    {
        var (range, _) = ChineseTimeRange.Parse(query, Now);
        return range is { } r ? $"{r.From:yyyy-MM-dd}~{r.To:yyyy-MM-dd}" : "";
    }

    private static string Rest(string query) => ChineseTimeRange.Parse(query, Now).Text;

    [Theory]
    [InlineData("今天的失败用例", "2026-12-05~2026-12-05")]
    [InlineData("昨天的日报", "2026-12-04~2026-12-04")]
    [InlineData("前天", "2026-12-03~2026-12-03")]
    public void SingleDays(string query, string expected) => Range(query).Should().Be(expected);

    [Fact]
    public void ThisWeek_StartsOnMonday()
        // 周六所在的本周 = 周一 11-30 ~ 周日 12-06
        => Range("本周的测试报告").Should().Be("2026-11-30~2026-12-06");

    [Fact]
    public void LastWeek_IsPreviousMondayToSunday()
        => Range("上周").Should().Be("2026-11-23~2026-11-29");

    [Fact]
    public void ThisMonth_And_LastMonth()
    {
        Range("本月").Should().Be("2026-12-01~2026-12-31");
        Range("上个月").Should().Be("2026-11-01~2026-11-30");
    }

    [Fact]
    public void ThisYear_And_LastYear()
    {
        Range("今年").Should().Be("2026-01-01~2026-12-31");
        Range("去年的方案").Should().Be("2025-01-01~2025-12-31");
    }

    [Fact]
    public void RecentNDays()
        => Range("最近 7 天的日志").Should().Be("2026-11-29~2026-12-05");

    [Fact]
    public void ExplicitYearMonth()
        => Range("2024年3月的评审").Should().Be("2024-03-01~2024-03-31");

    [Fact]
    public void YearOnly()
        => Range("2023年的记录").Should().Be("2023-01-01~2023-12-31");

    [Fact]
    public void Quarter()
    {
        Range("2024年Q3 的数据").Should().Be("2024-07-01~2024-09-30");
        Range("第三季度").Should().Be("2026-07-01~2026-09-30");
        Range("四季度").Should().Be("2026-10-01~2026-12-31");
    }

    [Fact]
    public void HalfYear()
    {
        Range("上半年").Should().Be("2026-01-01~2026-06-30");
        Range("下半年").Should().Be("2026-07-01~2026-12-31");
    }

    // ── 剥词 ────────────────────────────────────────────────────

    [Fact]
    public void TimeWords_AreStripped_FromSearchText()
    {
        Rest("上周的登录超时").Should().Be("登录超时", "时间词与悬空的「的」都不能留在检索串里");
        Rest("最近7天的性能报告").Should().Be("性能报告");
        Rest("2024年3月 接口清单").Should().Be("接口清单");
    }

    [Fact]
    public void PureTimeQuery_LeavesEmptySearchText()
    {
        // 「上周都有哪些文件」—— 没有内容词，调用方要走"按时间列全部"的分支
        Rest("上周").Should().BeEmpty();
        var (range, text) = ChineseTimeRange.Parse("上个月", Now);
        range.Should().NotBeNull();
        text.Should().BeEmpty();
    }

    [Fact]
    public void NoTimeWord_ReturnsOriginalQuery()
    {
        var (range, text) = ChineseTimeRange.Parse("接口超时怎么排查", Now);

        range.Should().BeNull();
        text.Should().Be("接口超时怎么排查");
    }

    [Fact]
    public void EmptyQuery_IsSafe()
    {
        var (range, text) = ChineseTimeRange.Parse("", Now);
        range.Should().BeNull();
        text.Should().BeEmpty();
        ChineseTimeRange.Parse(null, Now).Range.Should().BeNull();
    }

    [Fact]
    public void OnlyFirstTimeWord_IsUsed()
    {
        // 「去年3月到今年5月」这种区间语义远超"按时间过滤"能表达的范围，硬猜会给出错误结果
        var (range, text) = ChineseTimeRange.Parse("去年3月到今年5月的对比", Now);

        range.Should().NotBeNull();
        text.Should().NotContain("去年").And.NotContain("今年");
    }
}
