using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 批量只读工具（<c>read_file</c> 多路径 / <c>read_url</c> 多链接）的拼接契约（2026-12-04）。
///
/// <para><b>为什么要单测一个"拼字符串"的函数</b>：批量工具唯一会出错的地方不是并行，
/// 而是拼接 —— 顺序被打乱、超出上下文额度、某个失败被静默吞掉。这三件事都不依赖真实 IO，
/// 所以用纯函数钉住，比构造文件系统或打真网络可靠得多。</para>
///
/// <para><b>为什么"第一条永远展开"</b>：批量读一个超大文件时，如果按总额度先判断，
/// 会得到一份"什么都没读到"的空结果 —— 模型会以为文件不存在，然后重试。
/// 宁可让这一条超一点，也要给它内容。</para>
/// </summary>
public class BatchOutputTests
{
    [Fact]
    public void Empty_ReturnsEmpty()
    {
        BatchOutput.Combine(Array.Empty<(string, string)>()).Should().BeEmpty();
    }

    [Fact]
    public void PreservesInputOrder()
    {
        var text = BatchOutput.Combine(new List<(string, string)>
        {
            ("a.json", "AAA"),
            ("b.md", "BBB"),
            ("c.log", "CCC"),
        });

        // 顺序即语义：模型按这个顺序理解"第几个文件"，重排会让它把结论安到别的文件上
        text.IndexOf("AAA").Should().BeLessThan(text.IndexOf("BBB"));
        text.IndexOf("BBB").Should().BeLessThan(text.IndexOf("CCC"));

        // 每条都带 [i/n] 与标签，模型才能引用"第 2 个文件"
        text.Should().Contain("[1/3] a.json").And.Contain("[2/3] b.md").And.Contain("[3/3] c.log");
    }

    [Fact]
    public void OverBudget_KeepsFirstAndReportsHowManyOmitted()
    {
        var big = new string('x', 100);
        var text = BatchOutput.Combine(new List<(string, string)>
        {
            ("1.txt", big),
            ("2.txt", big),
            ("3.txt", big),
            ("4.txt", big),
        }, maxTotalChars: 150);

        // 第一条必须完整
        text.Should().Contain("[1/4] 1.txt");
        text.Should().Contain(big);

        // 后面的不展开，但**必须说清有几个**——静默丢等于让模型以为"只有 1 个文件"
        text.Should().NotContain("[2/4] 2.txt");
        text.Should().NotContain("[4/4] 4.txt");
        text.Should().Contain("还有 3 个未展开");
        text.Should().Contain("150 字符上限");
    }

    [Fact]
    public void FirstItemAlwaysExpands_EvenIfItAloneExceedsBudget()
    {
        var huge = new string('y', 500);
        var text = BatchOutput.Combine(new List<(string, string)>
        {
            ("huge.txt", huge),
            ("small.txt", "ok"),
        }, maxTotalChars: 100);

        // 单条超大文件：宁可超额度也要给内容（否则模型以为文件是空的）
        text.Should().Contain(huge);
        text.Should().Contain("还有 1 个未展开");
    }

    [Fact]
    public void BlankLabel_FallsBackToPlaceholder()
    {
        var text = BatchOutput.Combine(new List<(string, string)> { ("", "content") });
        text.Should().Contain("(未命名)");
        text.Should().Contain("content");
    }

    [Fact]
    public void WithinBudget_NoOmissionNotice()
    {
        var text = BatchOutput.Combine(new List<(string, string)>
        {
            ("a", "1"),
            ("b", "2"),
        }, maxTotalChars: 10_000);

        text.Should().NotContain("未展开");
    }

    [Fact]
    public void FailureTextIsKeptAsItemContent()
    {
        // 批量里单条失败：错误文本就是这一条的内容，不能吞掉（否则模型不知道哪个没读到）
        var text = BatchOutput.Combine(new List<(string, string)>
        {
            ("ok.txt", "fine"),
            ("bad.txt", "错误: 读取失败：拒绝访问"),
        });

        text.Should().Contain("[1/2] ok.txt").And.Contain("fine");
        text.Should().Contain("[2/2] bad.txt").And.Contain("拒绝访问");
    }
}
