using Core.Helpers;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// SQLite FTS5 中文预处理（2026-12-04，从 <c>Tools.Services.SosFts</c> 提升到 <see cref="Core.Helpers.SqliteFts"/>）。
///
/// <para><b>为什么这个类值得单测</b>：它的失效方式是**静默的** —— 切分规则错了，索引照样建得起来、
/// 查询照样返回 200，只是"搜不到"。没有任何日志、没有任何异常。而它现在同时服务 SOS 正文搜索
/// 与 RAG 文档检索（后者正在接入 BM25），两份索引必须用同一套规则才可对照。</para>
///
/// <para><b>为什么断言这么细</b>：这几个函数是"索引契约"本身。改了 <see cref="SqliteFts.Tokens"/>
/// 的规则，<b>已经建好的索引就全部作废</b>（旧 token 对不上新查询）—— 这种改动必须被测试拦住，
/// 而不是等用户报"搜不到了"。</para>
/// </summary>
public class SqliteFtsTests
{
    // ── 切分 ──────────────────────────────────────────────────────────

    [Fact]
    public void Tokens_SplitsChineseByCharacter()
    {
        SqliteFts.Tokens("用户登录").Should().Equal(["用", "户", "登", "录"],
            "中文没有词边界，必须逐字切 —— 整段当一个 token 等于搜不到");
    }

    [Fact]
    public void Tokens_KeepsLatinIdentifiersWhole()
    {
        SqliteFts.Tokens("CS0246 和 v1.2.3 以及 snake_case")
            .Should().Equal(["cs0246", "和", "v1.2.3", "以", "及", "snake_case"],
                "错误码 / 版本号 / 蛇形命名必须保持完整，拆碎就搜不到了");
    }

    [Fact]
    public void Tokens_LowercasesLatin_ButKeepsChineseAsIs()
    {
        SqliteFts.Tokens("ReadFile 读取").Should().Equal("readfile", "读", "取");
    }

    [Fact]
    public void Tokens_TreatsPunctuationAsSeparator()
    {
        SqliteFts.Tokens("登录，失败！").Should().Equal(["登", "录", "失", "败"],
            "标点必须是分隔符，不能粘进 token");
    }

    [Fact]
    public void Tokens_HandlesNullAndEmpty()
    {
        SqliteFts.Tokens(null).Should().BeEmpty();
        SqliteFts.Tokens("").Should().BeEmpty();
        SqliteFts.Tokens("   ").Should().BeEmpty();
    }

    // ── 入库文本 ──────────────────────────────────────────────────────

    [Fact]
    public void IndexText_JoinsWithSingleSpace()
    {
        SqliteFts.IndexText("用户登录失败").Should().Be("用 户 登 录 失 败",
            "FTS5 的 unicode61 按空格切，所以入库文本必须是空格分隔的 token 序列");
    }

    [Fact]
    public void IndexText_IsStable_ForSameInput()
    {
        SqliteFts.IndexText("会议纪要 2026").Should().Be(SqliteFts.IndexText("会议纪要 2026"),
            "同样的输入必须产生逐字相同的索引文本，否则同一文档重复索引会产生两套 token");
    }

    // ── 查询表达式 ────────────────────────────────────────────────────

    [Fact]
    public void Query_WrapsEachTermAsPhrase_AndsThem()
    {
        SqliteFts.Query("登录 失败").Should().Be("\"登 录\" AND \"失 败\"",
            "单字索引下必须包短语，否则「登」和「录」分散在文档两端也会命中");
    }

    [Fact]
    public void Query_KeepsSingleTermAsOnePhrase()
    {
        SqliteFts.Query("会议纪要").Should().Be("\"会 议 纪 要\"");
    }

    [Fact]
    public void Query_EmptyInput_ProducesEmptyExpression()
    {
        SqliteFts.Query("").Should().BeEmpty("空 MATCH 表达式会让 FTS5 报错，调用方要先判空");
        SqliteFts.Query(null).Should().BeEmpty();
        SqliteFts.Query("   ").Should().BeEmpty();
    }

    [Fact]
    public void Query_IsNotInjectable()
    {
        // 用户输入里的引号 / OR / NEAR / * 都是 FTS5 语法。
        // Tokens 把引号当分隔符丢掉，所以表达式里的引号只可能来自我们自己包的短语。
        var q = SqliteFts.Query("a\" OR \"b");

        q.Should().Be("\"a\" AND \"or\" AND \"b\"",
            "用户输入的引号必须被当作分隔符，不能进表达式");
        q.Should().NotContain("NEAR");
    }

    [Fact]
    public void Query_StarIsNotTreatedAsPrefixOperator()
    {
        // 逐字索引下 `登*` 这种前缀语法没有意义（token 就是单字），当普通分隔符处理即可
        SqliteFts.Query("登*").Should().Be("\"登\"");
    }

    // ── 片段 ──────────────────────────────────────────────────────────

    [Fact]
    public void Snippet_CutsAroundFirstTerm()
    {
        var body = new string('前', 100) + "登录失败" + new string('后', 100);

        var snippet = SqliteFts.Snippet(body, "登录失败", context: 10);

        snippet.Should().Contain("登录失败");
        snippet.Should().StartWith("…").And.EndWith("…");
        snippet.Length.Should().BeLessThan(body.Length);
    }

    [Fact]
    public void Snippet_FallsBackToHead_WhenTermNotFound()
    {
        var body = new string('文', 300);

        var snippet = SqliteFts.Snippet(body, "不存在的词", context: 10);

        snippet.Should().EndWith("…");
        snippet.Length.Should().BeLessThan(body.Length);
    }

    [Fact]
    public void Snippet_ReturnsWholeText_WhenShort()
    {
        SqliteFts.Snippet("短文本", "短", context: 60).Should().Be("短文本");
    }

    [Fact]
    public void Snippet_FlattensNewlines()
    {
        SqliteFts.Snippet("第一行\n第二行\r\n第三行", "第二行", context: 60)
            .Should().NotContain("\n").And.NotContain("\r",
                "片段要能塞进单行日志/列表，换行会让调用方排版错乱");
    }

    [Fact]
    public void Snippet_NeverReturnsPretokenizedText()
    {
        // 这条是"SOS 不用 FTS5 snippet()"的理由：那个函数作用在预切文本上，
        // 会返回「会 议 纪 要」这种带空格的碎片。
        var snippet = SqliteFts.Snippet("会议纪要：本周评审", "会议纪要", context: 5);

        snippet.Should().NotContain("会 议",
            "片段必须来自原文，不能是逐字切分后的索引文本");
    }

    [Fact]
    public void Snippet_EmptyBody_ReturnsEmpty()
    {
        SqliteFts.Snippet("", "任意").Should().BeEmpty();
        SqliteFts.Snippet(null, "任意").Should().BeEmpty();
    }

    [Fact]
    public void FirstTerm_ReturnsFirstWordVerbatim()
    {
        SqliteFts.FirstTerm("  登录 失败  ").Should().Be("登录", "截片段要用原文的词，不是 token");
        SqliteFts.FirstTerm("").Should().BeEmpty();
        SqliteFts.FirstTerm(null).Should().BeEmpty();
    }
}
