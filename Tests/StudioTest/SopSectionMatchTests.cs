using System.Collections.Generic;
using Agent.Providers;
using Agent.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// SOP 段落选择:精确 → 语义相近 → 段落索引,三级.
///
/// <para>要钉的是一个很容易被"优化"掉的判据:<b>匹配不到时不能什么都不给</b>.
/// 旧实现只回一句"未匹配到特定 SOP",模型于是当"这里没有规矩",
/// 开始凭常识自由发挥——用户看到的是"同一个任务昨天按 SOP 走,今天不按了",
/// 而日志里一切正常(没有报错,没有告警).</para>
///
/// <para>★ 用例里的标题刻意**避开** <c>IntentLexicon.SectionRules</c> 的 9 个锚点词
/// (文档/运维/定时/执行/生成/资源/禅道/终端/技能):带上锚点时几乎任何一句需求都会
/// 精确命中好几段,那时根本走不到模糊兜底这条分支,测了也测不到东西.</para>
/// </summary>
public class SopSectionMatchTests
{
    private static List<PromptSection> Sections() =>
    [
        new PromptSection
        {
            Title = "接口联调",
            Content = "### 接口联调\n先登录拿到 token，再按用例逐个调用接口，断言状态码与响应体字段。",
        },
        new PromptSection
        {
            Title = "压测方案",
            Content = "### 压测方案\n按并发梯度施压，观察 TPS、P95 与错误率，超过阈值即判定不通过。",
        },
        new PromptSection
        {
            Title = "用例拆分",
            Content = "### 用例拆分\n从需求抽取验收条件，按 Given/When/Then 拆步骤，每步只做一件事。",
        },
    ];

    [Fact]
    public void ExactTitle_MatchesStrictly()
    {
        var (matched, fuzzy) = PromptContextProvider.SelectSections("接口联调这一步怎么走", Sections());

        fuzzy.Should().BeFalse("标题原样出现属于精确命中，不该标成推测");
        matched.Should().ContainSingle().Which.Title.Should().Be("接口联调");
    }

    [Fact]
    public void RewordedQuestion_FallsBackToSemanticMatch()
    {
        // 用户没说"接口联调"四个字,但"接口""用例"都指向同一段
        var (matched, fuzzy) = PromptContextProvider.SelectSections(
            "帮我跑一下订单提交的接口用例", Sections());

        matched.Should().NotBeEmpty("换了说法就整段不注入，等于把 SOP 白写了");
        fuzzy.Should().BeTrue("推测出来的段落必须自报家门，否则模型会把不相干的步骤也照走");
        matched[0].Title.Should().Be("接口联调");
    }

    [Fact]
    public void UnrelatedQuestion_MatchesNothing()
    {
        var (matched, fuzzy) = PromptContextProvider.SelectSections("今天上海的天气怎么样", Sections());

        matched.Should().BeEmpty("无关问题硬塞 SOP 会让模型照着不相干的步骤走");
        fuzzy.Should().BeFalse();
    }

    [Fact]
    public void SemanticMatch_CapsAtTwoSections()
    {
        var (matched, _) = PromptContextProvider.SelectSections(
            "接口 用例 压测 并发 阈值 需求 验收 步骤", Sections());

        matched.Count.Should().BeGreaterThan(0);
        matched.Count.Should().BeLessThanOrEqualTo(PromptContextProvider.FuzzyMaxSections);
    }

    [Fact]
    public void Bigrams_IgnoreSingleChineseChars()
    {
        var grams = PromptContextProvider.Bigrams("接口的测试");

        grams.Should().Contain("接口");
        grams.Should().Contain("测试");
        grams.Should().NotContain("的", "单字会制造大量假重合");
    }

    [Fact]
    public void Bigrams_KeepEnglishWords_ButNotTinyOnes()
    {
        var grams = PromptContextProvider.Bigrams("run the API now");

        grams.Should().Contain("run");
        grams.Should().Contain("the");
        grams.Should().Contain("api");
        grams.Should().NotContain("no");   // 2 字母的词不进集合
        grams.Should().NotContain("w");
    }

    [Fact]
    public void SectionIndex_CarriesTitleAndFirstLine()
    {
        var index = PromptContextProvider.BuildSectionIndex(Sections());

        index.Should().Contain("[SOP 索引]");
        index.Should().Contain("接口联调");
        index.Should().Contain("先登录拿到 token");   // 首行摘要,让模型判断"这段是不是我要的"
        index.Should().NotContain("###", "标题行不该重复出现在索引里");
    }

    [Fact]
    public void SectionIndex_TruncatesLongFirstLine()
    {
        var sections = new List<PromptSection>
        {
            new() { Title = "长段落", Content = "### 长段落\n" + new string('长', 200) },
        };

        var index = PromptContextProvider.BuildSectionIndex(sections);

        index.Length.Should().BeLessThan(400, "索引是按需兜底，不能自己变成一份 SOP");
    }

    [Fact]
    public void AnchorRule_StillWins_WhenTitleHasAnchorWord()
    {
        // 回归:带锚点词(执行)的标题仍走原来的 IntentLexicon 规则,不能被模糊逻辑抢走
        var sections = new List<PromptSection>
        {
            new() { Title = "接口测试执行", Content = "### 接口测试执行\n按用例调用接口并断言。" },
        };

        var (matched, fuzzy) = PromptContextProvider.SelectSections("帮我跑一下接口用例", sections);

        matched.Should().ContainSingle();
        fuzzy.Should().BeFalse();
    }
}
