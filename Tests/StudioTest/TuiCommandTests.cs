using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// TUI 命令词匹配（2026-12-11）。
///
/// <para><b>这条测试守的是一个已经发生过的静默 bug</b>：命令分发拿整行比较，
/// 于是 <c>/grill-me 加个登录</c>（带主题的写法，也正是文档里教的写法）永远匹配不上，
/// 直接落到模型 —— 用户以为开了质询，其实什么都没开，而且没有任何报错。</para>
///
/// <para>判据是纯函数，所以能在这里钉死；TUI 主循环里只需要断言"用的是它"。</para>
/// </summary>
public class TuiCommandTests
{
    [Fact]
    public void Command_with_arguments_matches_on_first_token()
    {
        TuiCommand.FirstToken("/review 改了 Foo.cs 的空集合分支").Should().Be("/review");
        TuiCommand.FirstToken("/grill-me 加个登录").Should().Be("/grill-me",
            "带主题的写法必须命中，否则静默落到模型");
        TuiCommand.FirstToken("/review -r code-reviewer 改了什么").Should().Be("/review");
    }

    [Fact]
    public void Command_without_arguments_is_unchanged()
    {
        TuiCommand.FirstToken("/plan").Should().Be("/plan");
        TuiCommand.FirstToken("/status").Should().Be("/status");
    }

    [Fact]
    public void Normalizes_case_and_surrounding_whitespace()
    {
        TuiCommand.FirstToken("  /REVIEW   目标  ").Should().Be("/review");
        TuiCommand.FirstToken("").Should().Be("");
        TuiCommand.FirstToken(null).Should().Be("");
    }

    [Fact]
    public void Plain_text_is_not_a_command()
    {
        // 普通提问不能被切成命令词后误判（首词不以 / 开头，分发侧只看 `is "/x"`）
        TuiCommand.FirstToken("帮我看看这么改有没有问题").Should().Be("帮我看看这么改有没有问题");
    }

    [Fact]
    public void Runner_actually_uses_first_token_matching()
    {
        // 接线断言：判据写对了但主循环没接上，等于没修（这一类假绿在本仓出过不止一次）。
        var src = ReadSource("src/AgentHost/Tui/TuiRunner.cs");
        src.Should().Contain("TuiCommand.FirstToken");
        src.Should().Contain("cmd is \"/review\"", "带参数的 /review 必须用首词匹配");
        src.Should().Contain("cmd is \"/grill-me\"", "带主题的 /grill-me 同理");
    }

    private static string ReadSource(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException("找不到源文件：" + relative);
    }
}
