using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 工具结果剪枝的看门人（2026-11-14）。
///
/// 核心不变式只有一条：**剪枝后尾部必须还在**。
/// 这条线踩过两次坑——电气 build/probe 的结论行（「异常 0 页」）在输出末尾，
/// 只留头部的旧实现让模型永远看不到结论，于是反复重跑、误判失败。
/// </summary>
public class ToolResultPrunerTests
{
    private static string Body(int totalChars, string tailMarker)
    {
        var filler = new string('x', Math.Max(0, totalChars - tailMarker.Length));
        return filler + tailMarker;
    }

    [Fact]
    public void ShortText_ReturnsSameReference()
    {
        var text = "ok";
        ToolResultPruner.Prune(text, "ReadFile").Should().BeSameAs(text, "未超限不该重新分配");
    }

    [Fact]
    public void ExactlyAtLimit_NotPruned()
    {
        var text = new string('a', ToolResultPruner.InlineLimit);
        ToolResultPruner.Prune(text, "ReadFile").Should().BeSameAs(text);
    }

    [Fact]
    public void Oversized_KeepsHeadAndTail_AndReportsOriginalLength()
    {
        const string conclusion = "异常 0 页，铁律违规 0 条";
        var text = Body(ToolResultPruner.InlineLimit + 5000, conclusion);

        var pruned = ToolResultPruner.Prune(text, "RunShellCommand");

        pruned.Length.Should().BeLessThan(text.Length);
        pruned.Should().Contain(conclusion, "★ 尾部结论是判定成功/失败的唯一依据，不能砍");
        pruned.Should().Contain(text[..50], "头部同样要保留");
        pruned.Should().Contain(text.Length.ToString(), "要告诉模型原始规模");
        pruned.Should().Contain("不要原样重试", "指引必须是可执行动作，否则模型会死循环重试");
    }

    [Fact]
    public void Tail_is_heavier_than_head_so_late_errors_survive()
    {
        // ★ 2026-12-11：头尾从对称 1500/1500 改成 1200/1800。
        //   判据不是"常量等于几"，而是**行为**：一段落在"离末尾 1700 字符"处的报错必须活下来
        //   —— 旧实现（尾部 1500）会把它砍掉，而它恰恰是最贵的信号。
        const string lateError = "ERROR: 第 3 行断言失败，退出码 1";
        var filler = new string('x', ToolResultPruner.InlineLimit + 5000 - 1700 - lateError.Length);
        var text = filler + lateError + new string('y', 1700);

        var pruned = ToolResultPruner.Prune(text, "RunShellCommand");

        pruned.Should().Contain(lateError, "尾部预算必须够到离末尾 1700 字符的位置");
        ToolResultPruner.TailChars.Should().BeGreaterThan(ToolResultPruner.HeadChars,
            "头尾不对称是有意的：结论与错误栈在末尾，头部多是命令回显");
    }

    [Fact]
    public void PersistFailure_DegradesToNoLocator_NotThrow()
    {
        var text = Body(ToolResultPruner.InlineLimit + 1000, "tail");

        string? Broken(string _, string __) => throw new IOException("磁盘满");

        var pruned = ToolResultPruner.Prune(text, "Tool", Broken);

        pruned.Should().Contain("未能落盘", "落盘是优化不是功能，失败必须降级而不是让工具调用失败");
        pruned.Should().Contain("tail");
    }

    [Fact]
    public void PersistReturnsNull_ReportsNoLocator()
    {
        var text = Body(ToolResultPruner.InlineLimit + 1000, "tail");
        var pruned = ToolResultPruner.Prune(text, "Tool", static (_, __) => null);

        pruned.Should().Contain("未能落盘");
    }

    [Fact]
    public void WithPersist_IncludesLocator()
    {
        var text = Body(ToolResultPruner.InlineLimit + 1000, "tail");
        var pruned = ToolResultPruner.Prune(text, "Tool", static (name, _) => $"toolout/{name}-1.txt");

        // ★ 2026-11-15（P1）：断言语义从「正文里出现了这个路径」收紧成「正文里出现了可执行的读取调用」。
        //   原因：模型唯一的文件工具是 read_file(path, category)，裸路径 `toolout/x.txt` 会被当成
        //   category 解析而失败（BuiltinTools 已补日志目录兜底，但那是读侧的事）。
        //   规则没变（locator 必须能被模型直接用起来），变的只是渲染形式 —— 所以改指向，不删断言。
        pruned.Should().Contain("read_file(category=\"toolout\", path=\"Tool-1.txt\")");
        pruned.Should().Contain("全文已落盘");
    }

    [Fact]
    public void PersistToLogs_WritesFileUnderLogsDir()
    {
        var locator = ToolResultPruner.PersistToLogs("UnitTest", "hello");
        locator.Should().NotBeNull();
        locator!.Should().StartWith("toolout/");
    }
}
