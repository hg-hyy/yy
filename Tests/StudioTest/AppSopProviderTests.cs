using Agent.Providers;
using Agent.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 应用级 SOP 的解析与注入（2026-11-18）。
///
/// <para>要证明四件事：
/// ① <b>段落能按关键词精确命中</b>——命中词写在段落里（数据驱动），加段落不用改代码；
/// ② <b>没命中就不注入</b>——"硬塞一段不相干的 SOP"比不注入更糟；
/// ③ <b>预算有界且不截半段</b>——半段的步骤比没有更危险；
/// ④ <b>文件随产品走</b>——缺失时安静退化成"零注入"，不能把发消息打断。</para>
/// </summary>
public class AppSopProviderTests
{
    private const string Sample = """
        # 标题说明（不注入）

        ### 测试执行与失败研判 | keywords: 执行,跑,用例,失败
        1. 先核对用例名。
        2. 再执行。

        ### 性能巡检 | keywords: 性能,P95,慢
        1. 跑性能。
        2. 比基线。

        ### 报告 | keywords: 报告,总结
        1. 出报告。
        """;

    [Fact]
    public void Parse_SplitsSections_AndStripsKeywordMarker()
    {
        var sections = AppSopContextProvider.Parse(Sample);

        sections.Should().HaveCount(3);
        sections[0].Title.Should().Be("测试执行与失败研判");
        sections[0].Keywords.Should().BeEquivalentTo(["执行", "跑", "用例", "失败"]);

        sections[0].Content.Should().NotContain("keywords:",
            "关键词是匹配用的元数据，不是给模型读的步骤");
        sections[0].Content.Should().Contain("先核对用例名");

        sections.Should().NotContain(s => s.Title.Contains("标题说明"),
            "首个 ### 之前的说明是给人看的，不参与注入");
    }

    [Fact]
    public void Parse_IgnoresEmptyOrMalformedBlocks()
    {
        AppSopContextProvider.Parse("").Should().BeEmpty();
        AppSopContextProvider.Parse("没有段落的纯文本").Should().BeEmpty();
        AppSopContextProvider.Parse("###  | keywords: a").Should().BeEmpty("空标题没有意义");
    }

    [Fact]
    public void Select_PicksByKeyword()
    {
        var sections = AppSopContextProvider.Parse(Sample);

        var (picked, fuzzy) = AppSopContextProvider.Select("把登录那几条用例跑一遍", sections);

        fuzzy.Should().BeFalse("关键词精确命中，不该走语义推测");
        picked.Should().ContainSingle().Which.Title.Should().Be("测试执行与失败研判");
    }

    [Fact]
    public void Select_RanksByHitCount_AndCapsAtThree()
    {
        var sections = AppSopContextProvider.Parse(Sample);

        var (picked, _) = AppSopContextProvider.Select("性能太慢，P95 超了，顺便看下报告", sections);

        picked.Should().NotBeEmpty();
        picked[0].Title.Should().Be("性能巡检", "命中词更多的排在前面");

        var many = Enumerable.Range(1, 6)
            .Select(i => new PromptSection
            {
                Title = $"段{i}",
                Content = $"### 段{i}\n正文",
                Keywords = ["测试"],
            })
            .ToList();

        AppSopContextProvider.Select("测试一下", many).Sections.Should().HaveCount(AppSopContextProvider.MaxSections,
            "三段以上就等于全发，而全发会盖掉真正相关的内容");
    }

    [Fact]
    public void Select_NoMatch_ReturnsEmpty()
    {
        var sections = AppSopContextProvider.Parse(Sample);

        var (picked, _) = AppSopContextProvider.Select("今天天气怎么样", sections);

        picked.Should().BeEmpty("宁可少注入，也不注入错的 SOP");
    }

    [Fact]
    public void Render_BudgetDropsWholeSections_NeverHalfCut()
    {
        var big = new PromptSection
        {
            Title = "大段",
            Content = "### 大段\n" + new string('甲', AppSopContextProvider.MaxChars - 100),
            Keywords = ["大"],
        };
        var small = new PromptSection
        {
            Title = "小段",
            Content = "### 小段\n" + new string('乙', 500),
            Keywords = ["小"],
        };

        var text = AppSopContextProvider.Render([big, small], fuzzy: false);

        text.Length.Should().BeLessThanOrEqualTo(AppSopContextProvider.MaxChars + 300,
            "预算约束要真的生效（留一点头部余量）");
        text.Should().Contain("大段");

        // 单段就超预算：截断并明确说明，而不是静默给半段
        var oversized = new PromptSection
        {
            Title = "超长",
            Content = "### 超长\n" + new string('丙', AppSopContextProvider.MaxChars * 2),
            Keywords = ["超长"],
        };
        var truncated = AppSopContextProvider.Render([oversized], fuzzy: false);
        truncated.Should().Contain("已截断");
        truncated.Length.Should().BeLessThanOrEqualTo(AppSopContextProvider.MaxChars + 300);
    }

    [Fact]
    public void Render_LabelsFuzzyMatches()
    {
        var sections = AppSopContextProvider.Parse(Sample);

        var strict = AppSopContextProvider.Render([sections[0]], fuzzy: false);
        var guessed = AppSopContextProvider.Render([sections[0]], fuzzy: true);

        strict.Should().NotContain("推测");
        guessed.Should().Contain("推测", "推测出来的段落必须自报家门，否则模型会当权威照走");
    }

    [Fact]
    public void MissingFile_IsSilentlyNoOp()
    {
        var provider = new AppSopContextProvider(
            Path.Combine(Path.GetTempPath(), "ts-sop-" + Guid.NewGuid().ToString("N")[..8] + ".md"));

        provider.LoadSectionsForTests().Should().BeEmpty("文件不存在 = 零注入，不能抛也不能阻塞发消息");
    }

    [Fact]
    public void FileIsReloadedWhenChanged()
    {
        var path = Path.Combine(Path.GetTempPath(), "ts-sop-" + Guid.NewGuid().ToString("N")[..8] + ".md");
        try
        {
            File.WriteAllText(path, Sample);
            var provider = new AppSopContextProvider(path);
            provider.LoadSectionsForTests().Should().HaveCount(3);

            // 改文件（长度也变，避开 mtime 粒度问题）
            File.WriteAllText(path, Sample + "\n\n### 新增段 | keywords: 新增\n1. 做点什么。");
            provider.LoadSectionsForTests().Should().HaveCount(4,
                "改完下一轮要生效，不能要求重启产品");
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }
}
