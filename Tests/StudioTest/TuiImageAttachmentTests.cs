using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 从输入里识别图片附件（2026-12-10，贴图）。
/// 真值判断（文件是否存在）是注入的，所以不依赖磁盘。
/// </summary>
public class TuiImageAttachmentTests
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    [Theory]
    [InlineData(@"C:\shots\a.png", true)]
    [InlineData(@"C:\shots\a.JPG", true)]
    [InlineData("/tmp/a.webp", true)]
    [InlineData(@"C:\shots\a.txt", false)]
    [InlineData("README", false)]
    [InlineData("", false)]
    public void Recognises_image_extensions(string path, bool expected)
    {
        TuiImageAttachment.IsImagePath(path).Should().Be(expected);
    }

    [Fact]
    public void Finds_a_quoted_path_with_spaces()
    {
        var text = "看看这个 \"C:\\Users\\me\\My Shots\\err.png\" 报错";

        TuiImageAttachment.Detect(text, AlwaysExists).Should().ContainSingle()
            .Which.Should().Be("C:\\Users\\me\\My Shots\\err.png");
    }

    [Fact]
    public void Finds_a_bare_windows_path()
    {
        var text = "帮我分析 C:\\temp\\screenshot.png";

        TuiImageAttachment.Detect(text, AlwaysExists).Should().ContainSingle()
            .Which.Should().Be("C:\\temp\\screenshot.png");
    }

    [Fact]
    public void Ignores_paths_that_do_not_exist()
    {
        // 正文里提到 a.png 不代表要附件
        TuiImageAttachment.Detect("看下 C:\\temp\\a.png", _ => false).Should().BeEmpty();
    }

    [Fact]
    public void Ignores_non_image_files()
    {
        TuiImageAttachment.Detect("读 C:\\temp\\a.txt", AlwaysExists).Should().BeEmpty();
    }

    [Fact]
    public void Does_not_report_the_same_file_twice()
    {
        var text = "C:\\a\\b.png 和 C:\\a\\b.png";

        TuiImageAttachment.Detect(text, AlwaysExists).Should().ContainSingle();
    }

    [Fact]
    public void Empty_or_null_input_is_safe()
    {
        TuiImageAttachment.Detect(null, AlwaysExists).Should().BeEmpty();
        TuiImageAttachment.Detect("   ", AlwaysExists).Should().BeEmpty();
    }
}
