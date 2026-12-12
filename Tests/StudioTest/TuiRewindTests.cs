using Core.Helpers;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// TUI 会话级回退（2026-12-08，FreeHand Esc-Esc rewind 借鉴）的契约测试。
///
/// <para>TUI 在 AgentHost 项目里、测试项目没有直接引用（见 Test.csproj），所以这里用
/// 源码形状断言钉住「入口 + 确认 + 显式 key + 复用 FileHistory」，再用 FileHistory
/// 行为测试验证终端用的那套语义确实只退本会话 —— 与 WebFileHistoryTests 同一口径。</para>
/// </summary>
[Collection("AppDataRoot")]
public class TuiRewindTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;

    public TuiRewindTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-tuirew-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        _originalRoot = DataRoot.Override;
        DataRoot.Override = _root;
    }

    public void Dispose()
    {
        DataRoot.Override = _originalRoot;
        AgentSessionScope.Use(null).Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    private static string RunnerSource()
        => File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "AgentHost", "Tui", "TuiRunner.cs"));

    [Fact]
    public void Rewind_command_is_registered_and_documented()
    {
        var src = RunnerSource();
        src.Should().Contain("command is \"/rewind\" or \"/undo\"",
            "没有 /rewind 入口，命令行用户改坏文件只能切去桌面点");
        src.Should().Contain("table.AddRow(\"[bold]/rewind[/]\"",
            "/help 里没列出来等于不存在");
    }

    [Fact]
    public void Rewind_reuses_FileHistory_with_an_explicit_key()
    {
        var src = RunnerSource();
        var start = src.IndexOf("command is \"/rewind\"", StringComparison.Ordinal);
        var end = src.IndexOf("command is \"/model\"", start, StringComparison.Ordinal);
        var block = src[start..(end > start ? end : src.Length)];

        block.Should().Contain("FileHistory.ListSession(key)",
            "回退前必须先列出会影响哪些文件");
        block.Should().Contain("FileHistory.RestoreSession(key)",
            "必须复用 FileHistory，继承回退前留底 / 新建标记=删除等铁律");
        block.Should().NotContain("FileHistory.RestoreSession(null)",
            "传 null 会退回作用域，而命令在回合外执行、作用域已释放");
    }

    [Fact]
    public void Rewind_asks_for_confirmation_through_the_single_stdin_pump()
    {
        var src = RunnerSource();
        var start = src.IndexOf("command is \"/rewind\"", StringComparison.Ordinal);
        var end = src.IndexOf("command is \"/model\"", start, StringComparison.Ordinal);
        var block = src[start..(end > start ? end : src.Length)];

        block.Should().Contain("pump.TryReadLine(",
            "★ 确认必须走唯一的 stdin 读者；直接 Console.ReadLine 会和审批/提问抢输入，吞掉用户下一句话");
        block.Should().Contain("已取消，文件没有改动",
            "拒绝时必须有明确反馈，不能静默什么都不做");
        block.Should().Contain("回退即删除",
            "新建文件回退＝删除是反直觉的，界面必须写明");
    }

    [Fact]
    public void Tui_session_key_is_used_as_the_FileHistory_session_id()
    {
        var src = RunnerSource();
        src.Should().Contain("sessionIdProvider: () => key",
            "TUI agent 用 key 作 sessionIdProvider，Capture 才会把改动记到同一个 key 下；"
            + "少了这条 /rewind 会永远查不到改动");
    }

    // ── 行为：TUI 的 key 语义 ────────────────────────────────────────────

    [Fact]
    public void Rewind_with_Tui_style_key_restores_only_that_conversation()
    {
        var tuiKey = "tui-20261208110000-1";
        var otherKey = "web-other";
        var a = Path.Combine(_root, "a.txt");
        var b = Path.Combine(_root, "b.txt");
        File.WriteAllText(a, "before");
        File.WriteAllText(b, "before");

        using (AgentSessionScope.Use(tuiKey)) FileHistory.Capture(a);
        using (AgentSessionScope.Use(otherKey)) FileHistory.Capture(b);
        File.WriteAllText(a, "after");
        File.WriteAllText(b, "after");

        // 命令在回合之外执行：没有作用域，只能显式传 key
        AgentSessionScope.Use(null).Dispose();
        var result = FileHistory.RestoreSession(tuiKey);

        result.Restored.Should().Be(1);
        result.Conflicts.Should().BeEmpty();
        result.Errors.Should().BeEmpty();
        File.ReadAllText(a).Should().Be("before");
        File.ReadAllText(b).Should().Be("after");
    }
}
