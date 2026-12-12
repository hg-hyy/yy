// ─────────────────────────────────────────────────────────────────────────────
// TerminalOutputSanitizerTests —— PTY 输出净化（2026-11-15）
//
// 为什么值得单独测：这段代码处理的是**字节流**，错法都很隐蔽——
// 少去一个 CSI 就是把 `\x1b[?25h` 塞给模型；多去一个字符就是吃掉用户的命令结果。
// 所以这里既有"必须去掉的"也有"必须留住的"。
// ─────────────────────────────────────────────────────────────────────────────

using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

public class TerminalOutputSanitizerTests
{
    [Fact]
    public void Clean_RemovesColorAndCursorSequences_KeepsText()
    {
        const string raw = "\u001b[32mPASS\u001b[0m  login\u001b[?25h";

        TerminalOutputSanitizer.Clean(raw).Should().Be("PASS  login");
    }

    [Fact]
    public void Clean_RemovesOscTitleSequence()
    {
        const string raw = "\u001b]0;C:\\Windows\\System32\\cmd.exe\u0007C:\\work> dir";

        TerminalOutputSanitizer.Clean(raw).Should().Be("C:\\work> dir",
            "OSC 是终端改标题用的，对模型是纯噪声");
    }

    [Fact]
    public void Clean_NormalizesCarriageReturns_SoProgressBarsDontPileUp()
    {
        // 进度条是"回到行首重画"，纯文本里保留多行半成品毫无意义
        TerminalOutputSanitizer.Clean("10%\r50%\r100%\ndone").Should().Be("10%\n50%\n100%\ndone");

        TerminalOutputSanitizer.Clean("a\r\nb").Should().Be("a\nb");
    }

    [Fact]
    public void Clean_TrimsPtyPadding_ButKeepsIndentationInsideLine()
    {
        // PTY 用空格把行补满；行首空格也是对齐产物。但行内的空格必须留（对齐的表格/代码）
        TerminalOutputSanitizer.Clean("   name    status       \n   a       ok         ")
            .Should().Be("name    status\na       ok");
    }

    [Fact]
    public void Clean_CollapsesRunsOfBlankLines()
    {
        TerminalOutputSanitizer.Clean("a\n\n\n\nb").Should().Be("a\n\nb",
            "清屏会留下成片空行，压成一个就够表达分段");
    }

    [Fact]
    public void Clean_IsIdentity_OnPlainText()
    {
        const string plain = "line1\nline2\n  indented";

        TerminalOutputSanitizer.Clean(plain).Should().Be("line1\nline2\nindented");
        TerminalOutputSanitizer.Clean(TerminalOutputSanitizer.Clean(plain))
            .Should().Be(TerminalOutputSanitizer.Clean(plain), "净化必须幂等");
    }

    [Fact]
    public void Clean_HandlesEmpty()
    {
        TerminalOutputSanitizer.Clean(null).Should().Be("");
        TerminalOutputSanitizer.Clean("").Should().Be("");
        TerminalOutputSanitizer.StripAnsi(null).Should().Be("");
    }
}
