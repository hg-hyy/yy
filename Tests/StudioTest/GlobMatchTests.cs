using Core.Helpers;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 通配匹配（2026-12-04）。用于 SOS 忽略名单：`*工作区` 一条覆盖 `02工作区` / `09工作区`。
///
/// <para><b>为什么值得单独测</b>：它决定"哪些目录被跳过"。匹配宽了 → 该同步的目录被漏掉，
/// 搜索找不到文件；匹配窄了 → 白扫几千个目录。两边都是静默的（没有报错，只有"结果不对"）。</para>
/// </summary>
public class GlobMatchTests
{
    [Theory]
    [InlineData("02工作区", "02工作区", true)]
    [InlineData("02工作区", "09工作区", false)]
    [InlineData("02工作区", "02工作区-old", false)]
    public void Exact_WhenNoWildcard(string pattern, string text, bool expected)
        => GlobMatch.IsMatch(pattern, text).Should().Be(expected);

    [Theory]
    [InlineData("*工作区", "02工作区", true)]
    [InlineData("*工作区", "09工作区", true)]
    [InlineData("*工作区", "工作区", true)]
    [InlineData("*工作区", "工作区报表", false)]
    [InlineData("*工作区", "02工作区/子目录", false)]
    public void SuffixWildcard(string pattern, string text, bool expected)
        => GlobMatch.IsMatch(pattern, text).Should().Be(expected);

    [Theory]
    [InlineData("0*工作区", "02工作区", true)]
    [InlineData("0*工作区", "09工作区", true)]
    [InlineData("0*工作区", "10工作区", false)]
    public void PrefixPlusSuffix(string pattern, string text, bool expected)
        => GlobMatch.IsMatch(pattern, text).Should().Be(expected);

    [Fact]
    public void Star_MatchesAcrossPathSeparators()
        => GlobMatch.IsMatch("$/0*", "$/03数采网关").Should().BeTrue();

    [Fact]
    public void CaseInsensitive()
    {
        GlobMatch.IsMatch("Bin", "bin").Should().BeTrue();
        GlobMatch.IsMatch("*TEMP", "temp").Should().BeTrue();
    }

    [Fact]
    public void EmptyPattern_OnlyMatchesEmpty()
    {
        GlobMatch.IsMatch("", "").Should().BeTrue();
        GlobMatch.IsMatch("", "x").Should().BeFalse("「没写」不等于「全部」");
        GlobMatch.IsMatch(null, "x").Should().BeFalse();
    }

    [Fact]
    public void SingleStar_MatchesEverything()
    {
        GlobMatch.IsMatch("*", "").Should().BeTrue();
        GlobMatch.IsMatch("*", "任意/路径").Should().BeTrue();
    }

    [Fact]
    public void RegexMetachars_AreLiteral()
    {
        GlobMatch.IsMatch("a.b", "axb").Should().BeFalse("点号是字面量，不是正则的任意字符");
        GlobMatch.IsMatch("a.b", "a.b").Should().BeTrue();
        GlobMatch.IsMatch("(x)", "(x)").Should().BeTrue();
    }

    [Fact]
    public void RealWorld_WorkspacePatterns()
    {
        // 用户配了一条 *工作区，两个库的不同编号都要命中
        foreach (var dir in new[] { "02工作区", "09工作区", "12工作区" })
            GlobMatch.IsMatch("*工作区", dir).Should().BeTrue($"{dir} 应被跳过");

        // 但正常的项目目录不能被误伤
        foreach (var dir in new[] { "03数采网关", "07测试部", "05技术资料" })
            GlobMatch.IsMatch("*工作区", dir).Should().BeFalse($"{dir} 不该被跳过");
    }
}
