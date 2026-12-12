using FluentAssertions;
using Shared.Helpers;
using Core.Helpers;
using Xunit;

namespace StudioTest;

/// <summary>
/// 纯文本规范化(`TextNormalizer`).
///
/// <para>实测事故(2026-11-17):Agent 用 Word COM 把 .doc 另存为 .txt,产物里
/// 全是 CR 换行 + BEL(U+0007,Word 的表格单元格分隔符).用户打开看到
/// "一整行 + 方块乱码",反馈是"生成的 txt 有乱码"——其实编码没错,错的是控制字符与行尾.</para>
/// </summary>
public class TextNormalizerTests
{
    [Fact]
    public void CrLf_And_LoneCr_Become_Lf()
    {
        TextNormalizer.Normalize("a\r\nb\rc\nd").Should().Be("a\nb\nc\nd");
    }

    [Fact]
    public void WordCellSeparator_Becomes_Tab()
    {
        // Word 的表格:单元格之间是 BEL,行之间是 CR
        var raw = "指标\u0007要求值\u0007说明\r延迟\u0007≤50ms\u0007稳态\r";

        TextNormalizer.Normalize(raw).Should().Be("指标\t要求值\t说明\n延迟\t≤50ms\t稳态\n");
    }

    [Fact]
    public void OtherControlChars_AreDropped()
    {
        // 垂直制表,换页,SUB,DEL 这些不可见字符直接丢
        var raw = "a\u000bb\u000cc\u001ad\u007fe";

        TextNormalizer.Normalize(raw).Should().Be("abcde");
    }

    [Fact]
    public void Bom_InBody_IsDropped()
    {
        TextNormalizer.Normalize("\uFEFF标题\n正文").Should().Be("标题\n正文");
    }

    [Fact]
    public void TabsAndNewlines_AreKept()
    {
        TextNormalizer.Normalize("a\tb\nc").Should().Be("a\tb\nc");
    }

    [Fact]
    public void CleanText_IsUnchanged()
    {
        const string clean = "第一行\n第二行\t缩进\n";

        TextNormalizer.Normalize(clean).Should().Be(clean);
        TextNormalizer.NeedsNormalize(clean).Should().BeFalse();
    }

    [Fact]
    public void NeedsNormalize_DetectsRealDirt()
    {
        TextNormalizer.NeedsNormalize("a\r\nb").Should().BeTrue("CR 换行在编辑器里会挤成一行");
        TextNormalizer.NeedsNormalize("a\u0007b").Should().BeTrue();
        TextNormalizer.NeedsNormalize("\uFEFFx").Should().BeTrue();
        TextNormalizer.NeedsNormalize("").Should().BeFalse();
        TextNormalizer.NeedsNormalize(null).Should().BeFalse();
    }

    [Fact]
    public void Normalize_IsIdempotent()
    {
        var once = TextNormalizer.Normalize("a\r\nb\u0007c\u000bd");

        TextNormalizer.Normalize(once).Should().Be(once);
    }

    [Fact]
    public void ChineseFullWidthPunctuation_IsPreserved()
    {
        // ★ 2026-11-17:中文正文用全角标点是规范(GB/T 15834),不是"脏字符".
        //   规范化只处理不可见字符与行尾;把"（）：，" 改成半角就是把中文排版改坏了.
        //   编辑器那边看到告警,要改的是 Monaco 的高亮白名单,不是正文.
        const string prose = "测试方案（V2 回归）：\n1、覆盖登录；2、覆盖下单！\n“引号”与《书名》都要保留。\n";

        TextNormalizer.Normalize(prose).Should().Be(prose);
        TextNormalizer.NeedsNormalize(prose).Should().BeFalse("全角标点不该触发规范化");
    }

    [Fact]
    public void FullWidthDigitsAndLetters_ArePreserved()
    {
        // 全角数字/字母确实可能是事故来源(JSON 里写 １２３ 会解析失败),
        // 但那属于"内容笔误",不该由规范化静默改成半角——改了模型与用户都看不见问题.
        const string s = "１２３ ａｂｃ";

        TextNormalizer.Normalize(s).Should().Be(s);
    }
}
