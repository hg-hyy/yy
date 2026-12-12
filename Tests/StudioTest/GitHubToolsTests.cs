// ─────────────────────────────────────────────────────────────────────────────
// GitHubToolsTests —— GitHub 榜单工具的纯逻辑（2026-11-14）
//
// 起因：同一个问题（"GitHub star 前 3"）用 WebSearch 时，模型打开了 topgit.dev
// （那是日热度榜）并照抄答案，排名全错。修法不是"提醒模型小心"，而是给它一个**口径固定**的工具：
// 走 GitHub 官方 Search API、排序与过滤由代码决定，模型没有自由选源的空间。
//
// 这组测试不联网，只钉：
//   ① q 表达式拼装（含"最近 N 天"的日期换算与语言过滤）；
//   ② JSON 解析（缺字段就留空，绝不拿别的字段凑数）；
//   ③ 工具可见性三处（GetBuiltinTools / 面板反射 / 默认清单）——见 ToolPanelVisibilityTests。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class GitHubToolsTests
{
    // ── ① 查询拼装 ────────────────────────────────────────────────────────────

    [Fact]
    public void TopRepos_QueryUsesStarThreshold()
    {
        GitHubTools.BuildSearchQuery(newHot: false, days: 0, minStars: 10000, language: "")
            .Should().Be("stars:>10000");
    }

    [Fact]
    public void TopRepos_AppendsLanguageFilter()
    {
        GitHubTools.BuildSearchQuery(newHot: false, days: 0, minStars: 5000, language: "C#")
            .Should().Be("stars:>5000 language:C#");

        // 语言名两侧空格要去掉，否则 GitHub 会把 "C# " 当未知语言（422）
        GitHubTools.BuildSearchQuery(newHot: false, days: 0, minStars: 5000, language: "  Rust  ")
            .Should().Be("stars:>5000 language:Rust");
    }

    [Fact]
    public void NewHot_QueryUsesCreatedWindow()
    {
        var now = new DateTime(2026, 11, 14, 0, 0, 0, DateTimeKind.Utc);

        GitHubTools.BuildSearchQuery(newHot: true, days: 30, minStars: 100, language: "", now: now)
            .Should().Be("created:>2026-10-15 stars:>100");

        // 天数被夹到 1..365：0 天等于"只看今天"，不能变成 created:>今天（空集）
        GitHubTools.BuildSearchQuery(newHot: true, days: 0, minStars: 100, language: "", now: now)
            .Should().Be("created:>2026-11-13 stars:>100");

        GitHubTools.BuildSearchQuery(newHot: true, days: 9999, minStars: 100, language: "", now: now)
            .Should().Contain("created:>2025-11-14", "超过 365 天要夹到上限，否则查询无意义");
    }

    [Fact]
    public void Query_ClampsNonPositiveStarThreshold()
    {
        // stars:>0 在 GitHub 上会命中海量仓库、还容易触发 422；夹到 1
        GitHubTools.BuildSearchQuery(newHot: false, days: 0, minStars: 0, language: "")
            .Should().Be("stars:>1");
        GitHubTools.BuildSearchQuery(newHot: false, days: 0, minStars: -5, language: "")
            .Should().Be("stars:>1");
    }

    // ── ② JSON 解析 ───────────────────────────────────────────────────────────

    private const string SampleJson = """
        {
          "total_count": 143,
          "incomplete_results": false,
          "items": [
            {
              "full_name": "codecrafters-io/build-your-own-x",
              "stargazers_count": 562379,
              "language": "Markdown",
              "created_at": "2018-05-09T12:20:49Z",
              "description": "Master programming by recreating your favorite technologies from scratch.",
              "html_url": "https://github.com/codecrafters-io/build-your-own-x"
            },
            {
              "full_name": "sindresorhus/awesome",
              "stargazers_count": 536542,
              "language": null,
              "created_at": "2014-07-11T08:44:22Z",
              "description": "Awesome lists",
              "html_url": "https://github.com/sindresorhus/awesome"
            },
            {
              "full_name": "no-stars/unknown",
              "created_at": "2026-01-01T00:00:00Z"
            }
          ]
        }
        """;

    [Fact]
    public void ParseRepos_ReadsRankAndFields()
    {
        var (total, repos) = GitHubTools.ParseRepos(SampleJson, limit: 10);

        total.Should().Be(143);
        repos.Should().HaveCount(3);
        repos[0].FullName.Should().Be("codecrafters-io/build-your-own-x");
        repos[0].Stars.Should().Be(562379);
        repos[0].Language.Should().Be("Markdown");
        repos[0].CreatedAt.Should().Be("2018-05-09", "只保留日期部分，便于展示");
        repos[0].HtmlUrl.Should().StartWith("https://github.com/");

        repos[1].Language.Should().BeNull("language 为 null 时不能编一个值出来");
    }

    [Fact]
    public void ParseRepos_MissingStarsBecomesZero_NotGuessed()
    {
        // ★ 缺字段就留 0/null：拿别的字段凑数比没有更危险（会让模型以为这是真实排名）
        var (_, repos) = GitHubTools.ParseRepos(SampleJson, limit: 10);
        repos[2].Stars.Should().Be(0);
        repos[2].Description.Should().BeNull();
        repos[2].HtmlUrl.Should().BeNull();
    }

    [Fact]
    public void ParseRepos_RespectsLimit()
    {
        var (total, repos) = GitHubTools.ParseRepos(SampleJson, limit: 2);
        total.Should().Be(143);
        repos.Should().HaveCount(2);
    }

    [Fact]
    public void ParseRepos_InvalidJsonYieldsEmpty()
    {
        GitHubTools.ParseRepos("not json", 10).Repos.Should().BeEmpty();
        GitHubTools.ParseRepos("", 10).Repos.Should().BeEmpty();

        // 没有 items 也算空（调用方会按 NotFound 处理，而不是"0 条结果"）
        GitHubTools.ParseRepos("{\"total_count\":0}", 10).Repos.Should().BeEmpty();
    }

    // ── ③ Trending HTML 解析（官方页面优先，抓不到降级） ───────────────────────

    /// <summary>
    /// 结构样本：按 GitHub Trending 页面长期稳定的骨架手写
    /// （article.Box-row / h2 内 /owner/repo 链接 / stargazers 链接 / programmingLanguage / N stars today）。
    /// 解析器刻意只依赖这些「结构 + 文本特征」，class 名变了也能work。
    /// </summary>
    private const string SampleTrendingHtml = """
        <html><body>
        <article class="Box-row">
          <h2 class="h3 lh-condensed">
            <a href="/codecrafters-io/build-your-own-x" data-view-component="true" class="Link">
              <span class="text-normal">codecrafters-io / </span>build-your-own-x
            </a>
          </h2>
          <p class="col-9 color-fg-muted my-1 pr-4">
            Master programming by recreating your favorite technologies from scratch.
          </p>
          <div class="f6 color-fg-muted mt-2">
            <span class="d-inline-block mr-3"><span itemprop="programmingLanguage">Markdown</span></span>
            <a href="/codecrafters-io/build-your-own-x/stargazers" data-view-component="true" class="Link--muted mr-3"><svg aria-label="star" role="img" height="16" viewBox="0 0 16 16" width="16" class="octicon octicon-star"><path d="M8 .25a.75.75 0 0 1 .673.418"></path></svg>
              562,380
            </a>
            <span class="d-inline-block float-sm-right">1,234 stars today</span>
          </div>
        </article>

        <article class="Box-row">
          <h2 class="h3 lh-condensed">
            <a href="/public-apis/public-apis">public-apis</a>
          </h2>
          <div class="f6 color-fg-muted mt-2">
            <span itemprop="programmingLanguage">Python</span>
            <a href="/public-apis/public-apis/stargazers">498,828</a>
            <span class="float-sm-right">56 stars today</span>
          </div>
        </article>
        </body></html>
        """;

    [Fact]
    public void ParseTrendingHtml_ExtractsReposAndTodayStars()
    {
        var repos = GitHubTools.ParseTrendingHtml(SampleTrendingHtml, limit: 10);

        repos.Should().HaveCount(2);

        repos[0].FullName.Should().Be("codecrafters-io/build-your-own-x");
        // ★ 样本里特意保留了真实页面中的 <svg height="16" viewBox="0 0 16 16">：
        //   解析若不先剥标签，会把这个 16 当成星数（实测踩过）。
        repos[0].Stars.Should().Be(562380, "星数在 SVG 之后，不能抓到 svg 属性里的 16");
        repos[0].StarsToday.Should().Be(1234);
        repos[0].Language.Should().Be("Markdown");
        repos[0].Description.Should().StartWith("Master programming");

        // 第二条没有描述：必须留 null，不能把别处的文字当描述
        repos[1].FullName.Should().Be("public-apis/public-apis");
        repos[1].Description.Should().BeNull();
        repos[1].StarsToday.Should().Be(56);
        repos[1].Language.Should().Be("Python");
    }

    [Fact]
    public void ParseTrendingHtml_RespectsLimitAndEmptyHtml()
    {
        GitHubTools.ParseTrendingHtml(SampleTrendingHtml, limit: 1).Should().HaveCount(1);
        GitHubTools.ParseTrendingHtml("<html>结构变了</html>", 10).Should().BeEmpty();
        GitHubTools.ParseTrendingHtml("", 10).Should().BeEmpty();
    }

    [Fact]
    public void CleanText_StripsTagsDecodesEntitiesAndCollapsesWhitespace()
    {
        GitHubTools.CleanText("  <span>Hello</span>\n\n  &amp; <b>world</b>  ")
            .Should().Be("Hello & world");
        GitHubTools.CleanText(null).Should().BeEmpty();
    }

    [Fact]
    public void ParseCount_HandlesCommasAndJunk()
    {
        GitHubTools.ParseCount("562,380").Should().Be(562380);
        GitHubTools.ParseCount("&nbsp;56").Should().Be(56);
        GitHubTools.ParseCount("no digits here").Should().Be(0);
        GitHubTools.ParseCount("").Should().Be(0);
    }

    [Fact]
    public void Since_NormalizesAndMapsToFallbackDays()
    {
        GitHubTools.NormalizeSince("WEEKLY").Should().Be("weekly");
        GitHubTools.NormalizeSince("bogus").Should().Be("daily");
        GitHubTools.NormalizeSince(null).Should().Be("daily");

        // 降级窗口刻意放大（daily 若按 1 天查只能捞到刚建的空仓库）
        GitHubTools.SinceToFallbackDays("daily").Should().Be(7);
        GitHubTools.SinceToFallbackDays("weekly").Should().Be(30);
        GitHubTools.SinceToFallbackDays("monthly").Should().Be(90);
    }
}
