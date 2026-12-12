using System.Globalization;
using FluentAssertions;
using Shared.Helpers;
using Core.Helpers;
using Xunit;

namespace StudioTest;

/// <summary>
/// 提问导航条预览文本的看门人（2026-11-14）。
/// 语义核心：**空白压缩**（换行/连续空格压成单空格）+ **截断带省略号**——
/// tooltip 与悬浮列表两侧调用同一转换器，保证「列表里看到的 = 悬浮 tooltip 里看到的」。
/// </summary>
public class TextPreviewConverterTests
{
    private static string? Convert(string? input, int max = 120)
        => new TextPreviewConverter { MaxLength = max }
            .Convert(input, typeof(string), null, CultureInfo.InvariantCulture) as string;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\n  ")]
    public void EmptyOrNull_ShowsPlaceholder(string? input)
    {
        Convert(input).Should().Be("(空)");
    }

    [Fact]
    public void Whitespace_IsCollapsed()
    {
        Convert("第一行\n\n第二行   尾部  ", 120).Should().Be("第一行 第二行 尾部");
    }

    [Fact]
    public void Overlong_IsTruncatedWithEllipsis()
    {
        var result = Convert(new string('a', 200), 120);

        result!.Length.Should().Be(121, "120 字符 + 省略号");
        result.Should().EndWith("…");
    }

    [Fact]
    public void ExactlyAtLimit_NotTruncated()
    {
        Convert(new string('b', 120), 120).Should().Be(new string('b', 120));
    }

    [Fact]
    public void ConverterParameter_OverridesMaxLength()
    {
        // XAML 里 tooltip 用 ConverterParameter=90 传短一点的长度
        Convert(new string('c', 200), 90)!.Length.Should().Be(91);
    }

    [Fact]
    public void ConverterParameter_FromXamlIsAString_AndMustBeHonored()
    {
        // ★ 2026-11-14：XAML 的 ConverterParameter="48" 传进来是 string "48" 而不是 int。
        //   旧实现只判 `parameter is int`，参数被静默忽略 ⇒ tooltip 与列表都用 120 字，
        //   「短预览」形同虚设，200 宽的列表被长提问撑爆。
        var converter = new TextPreviewConverter { MaxLength = 120 };
        var result = converter.Convert(
            new string('x', 200), typeof(string), "40", CultureInfo.InvariantCulture) as string;

        result!.Length.Should().Be(41, "40 字符 + 省略号");
        result.Should().EndWith("…");
    }

    [Fact]
    public void ConverterParameter_InvalidFallsBackToMaxLength()
    {
        var converter = new TextPreviewConverter { MaxLength = 30 };
        var result = converter.Convert(
            new string('y', 200), typeof(string), "not-a-number", CultureInfo.InvariantCulture) as string;

        result!.Length.Should().Be(31, "脏参数不能让预览变成空串或抛异常");
    }
}
