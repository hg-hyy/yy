// ─────────────────────────────────────────────────────────────────────────────
// WebToolsTests —— 联网搜索/读网页的纯逻辑（2026-11-14，借鉴 Agent-Reach 的 web 渠道）
//
// 这组测试**不联网**：只钉解析与安全边界。网络部分靠人工验证（见 memory 的验证记录）。
//   ① URL 放行：只允许公网 http(s)，挡 file:// 与内网段（防止被诱导读本机/NAS）；
//   ② MCP 响应：SSE 多行 data 取最后一条；error 帧要抛而不是当空结果；
//   ③ Exa 文本切成条目：认不出就返回空列表（上层必须当上游异常，不能当「0 条结果」）；
//   ④ Jina 返回体：Title 与 Markdown Content 分离。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class WebToolsTests
{
    // ── ① URL 放行 ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://example.com/a/b", true)]
    [InlineData("http://example.com", true)]
    [InlineData("https://api.github.com/repos/x/y/issues/1", true)]
    [InlineData("file:///C:/Windows/win.ini", false)]
    [InlineData("ftp://example.com/x", false)]
    [InlineData("http://localhost:8080/admin", false)]
    [InlineData("http://127.0.0.1:5000", false)]
    [InlineData("http://192.168.1.10/status", false)]
    [InlineData("http://10.0.0.8", false)]
    [InlineData("http://172.20.1.1", false)]
    [InlineData("http://169.254.169.254/latest/meta-data", false)]
    [InlineData("not-a-url", false)]
    [InlineData("", false)]
    public void TryNormalizePublicUrl_OnlyAllowsPublicHttp(string url, bool expected)
    {
        WebTools.TryNormalizePublicUrl(url, out _, out _).Should().Be(expected);
    }

    [Fact]
    public void TryNormalizePublicUrl_RejectsPrivateWithReason()
    {
        WebTools.TryNormalizePublicUrl("http://192.168.0.2/x", out _, out var reason).Should().BeFalse();
        reason.Should().Contain("内网", "错误要让模型知道该换公开地址，而不是重试");
    }

    // ── ② MCP 响应 ────────────────────────────────────────────────────────────

    [Fact]
    public void ExtractMcpText_TakesLastSseDataFrame()
    {
        const string raw =
            "event: message\n" +
            "data: {\"jsonrpc\":\"2.0\",\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"Title: 旧的\"}]}}\n" +
            "\n" +
            "event: message\n" +
            "data: {\"jsonrpc\":\"2.0\",\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"Title: 新的\"}]}}\n";

        WebTools.ExtractMcpText(raw).Should().Contain("新的");
        WebTools.ExtractMcpText(raw).Should().NotContain("旧的");
    }

    [Fact]
    public void ExtractMcpText_ParsesPlainJson()
    {
        const string raw = "{\"jsonrpc\":\"2.0\",\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"hello\"}]}}";
        WebTools.ExtractMcpText(raw).Should().Be("hello");
    }

    [Fact]
    public void ExtractMcpText_ThrowsOnErrorFrame()
    {
        // 错误帧绝不能被静默当成「没有结果」——那会让模型以为搜不到
        const string raw = "data: {\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"bad args\"}}";
        var act = () => WebTools.ExtractMcpText(raw);
        act.Should().Throw<InvalidOperationException>().WithMessage("*bad args*");
    }

    [Fact]
    public void ExtractMcpText_UnknownShapeReturnsEmpty()
    {
        WebTools.ExtractMcpText("not json at all").Should().BeEmpty();
        WebTools.ExtractMcpText("").Should().BeEmpty();
    }

    // ── ③ Exa 条目解析 ────────────────────────────────────────────────────────

    [Fact]
    public void ParseExaItems_SplitsBlocksAndKeepsFields()
    {
        const string text = """
            Title: First article
            URL: https://example.com/1
            Published: 2026-01-02
            Author: Alice
            Highlights:
            This is the first snippet.

            Title: Second article
            URL: https://example.com/2
            Published: N/A
            Author: N/A
            Highlights:
            Second snippet body.
            """;

        var items = WebTools.ParseExaItems(text);

        items.Should().HaveCount(2);
        items[0].Title.Should().Be("First article");
        items[0].Url.Should().Be("https://example.com/1");
        items[0].Published.Should().Be("2026-01-02");
        items[0].Text.Should().Contain("first snippet");

        items[1].Published.Should().BeNull("N/A 要归一成 null，不能原样展示");
        items[1].Url.Should().Be("https://example.com/2");
    }

    [Fact]
    public void ParseExaItems_UnrecognizedTextYieldsEmpty()
    {
        // 认不出 ⇒ 空列表。调用方必须按「上游异常」处理，不能当成 0 条结果。
        WebTools.ParseExaItems("随便一段没有 Title 的文本").Should().BeEmpty();
        WebTools.ParseExaItems("").Should().BeEmpty();
    }

    // ── ④ Jina 返回体 ─────────────────────────────────────────────────────────

    [Fact]
    public void ParseJina_SplitsTitleAndMarkdown()
    {
        const string body = """
            Title: Playwright Docs

            URL Source: https://playwright.dev/docs/intro

            Markdown Content:
            # Getting Started

            These are the docs.
            """;

        var (title, content) = WebTools.ParseJina(body);
        title.Should().Be("Playwright Docs");
        content.Should().StartWith("# Getting Started");
        content.Should().NotContain("URL Source");
    }

    [Fact]
    public void ParseJina_WithoutMarkerUsesWholeBody()
    {
        var (title, content) = WebTools.ParseJina("plain body without metadata");
        title.Should().BeNull();
        content.Should().Be("plain body without metadata");
    }

    // ── ⑤ Exa web_fetch 返回体（与搜索块格式不同，实测样本） ───────────────────

    [Fact]
    public void ParseExaFetch_ExtractsTitleAndDropsUrlLine()
    {
        // 实测 https://example.com 的原样返回
        const string text = """
            # Example Domain
            URL: https://example.com

            Example Domain

            This domain is for use in documentation examples without needing permission.
            """;

        var (title, content) = WebTools.ParseExaFetch(text);

        title.Should().Be("Example Domain");
        content.Should().StartWith("Example Domain");
        content.Should().NotContain("URL: https://example.com", "元信息行不能混进正文");
    }

    [Fact]
    public void ParseExaFetch_HandlesPlainBodyWithoutHeading()
    {
        var (title, content) = WebTools.ParseExaFetch("just a body\nsecond line");
        title.Should().BeNull();
        content.Should().Be("just a body\nsecond line");
    }

    // ── ⑥ 直连文本判定（官方 API 直读的前提） ─────────────────────────────────

    [Theory]
    [InlineData("application/json", true)]
    [InlineData("application/json; charset=utf-8", true)]
    [InlineData("application/vnd.github+json", true)]
    [InlineData("text/plain", true)]
    [InlineData("application/xml", true)]
    [InlineData("text/markdown", true)]
    [InlineData("text/html", false)]
    [InlineData("text/html; charset=utf-8", false)]
    [InlineData("image/png", false)]
    [InlineData("", false)]
    public void IsTextualMediaType_OnlyAcceptsMachineReadableText(string media, bool expected)
    {
        // ★ HTML 必须走渲染服务：直连 HTML 会让模型读到标签和脚本（也更容易把页面当事实）
        WebTools.IsTextualMediaType(media).Should().Be(expected);
    }

    // ── ⑦ JSON 截断预算（实测教训：8000 只装得下 1 条 GitHub API item） ─────────

    [Fact]
    public void TextLimit_GivesJsonMoreRoom()
    {
        // 正文保持 8000（省 token）；JSON 24000 —— 否则「取 TOP3」只能看到第一名，
        // 第 2、3 名的 stargazers_count 落在截断之外，模型会凭残缺数据下结论。
        WebTools.TextLimit("{\"items\":[]}").Should().Be(24000);
        WebTools.TextLimit("  [1,2,3]").Should().Be(24000);
        WebTools.TextLimit("# 普通文章正文").Should().Be(8000);
        WebTools.TextLimit("").Should().Be(8000);
    }

    [Fact]
    public void LooksLikeJson_DetectsBothForms()
    {
        WebTools.LooksLikeJson("{\"a\":1}").Should().BeTrue();
        WebTools.LooksLikeJson("\n  [1,2]").Should().BeTrue();
        WebTools.LooksLikeJson("Title: x").Should().BeFalse();
        WebTools.LooksLikeJson(null).Should().BeFalse();
    }
}
