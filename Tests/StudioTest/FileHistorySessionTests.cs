using Agent.Tools;
using Core.Helpers;
using Core.Models;
using Core.Services;
using FluentAssertions;
using System.Text;
using System.Text.Json;
using Xunit;

namespace StudioTest;

/// <summary>
/// G9 强化（2026-12-08）：会话级文件回退 + 会话 id 自动记录 + 启动清理。
///
/// <para>原实现两处 <c>Capture</c> 都传 <c>sessionId: null</c>，于是"把这次会话改过的文件
/// 全退回去"无从谈起。现在 <see cref="FileHistory.Capture"/> 统一从
/// <see cref="AgentSessionScope.Effective"/> 兜底，并新增会话级列表/回退。</para>
/// </summary>
[Collection("AppDataRoot")]
public class FileHistorySessionTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;

    public FileHistorySessionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-fhs-" + Guid.NewGuid().ToString("N")[..8]);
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

    private string Path_(string relative) => Path.Combine(_root, relative);

    private string Write(string relative, string content)
    {
        var path = Path_(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static string ReadMeta(string id)
        => File.ReadAllText(Path.Combine(FileHistory.Root, id, "meta.json"));

    // ── 会话 id 自动记录 ─────────────────────────────────────────────────

    [Fact]
    public void Capture_records_the_current_session_without_the_caller_passing_it()
    {
        var path = Write("a.txt", "v1");

        using (AgentSessionScope.Use("sess-A"))
        {
            var id = FileHistory.Capture(path);
            id.Should().NotBeNull();

            using var doc = JsonDocument.Parse(ReadMeta(id!));
            doc.RootElement.GetProperty("session").GetString().Should().Be("sess-A");
        }
    }

    [Fact]
    public void Capture_falls_back_to_the_effective_session_scope()
    {
        // 防回潮：调用方（BuiltinTools 是静态类）不该被迫传 sessionId。
        var src = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Core", "Helpers", "FileHistory.cs"));
        src.Should().Contain("AgentSessionScope.Effective",
            "两处写盘点拿不到会话作用域 ⇒ 兜底必须放在 Capture 内部");
    }

    // ── 会话级列表 ───────────────────────────────────────────────────────

    [Fact]
    public void ListSession_keeps_only_the_earliest_snapshot_per_file()
    {
        var path = Write("a.txt", "v1");

        using (AgentSessionScope.Use("sess-A"))
        {
            FileHistory.Capture(path, note: "第一次");
            Thread.Sleep(5);   // id 精确到毫秒；确保两次的字符串序＝时间序
            File.WriteAllText(path, "v2");
            FileHistory.Capture(path, note: "第二次");

            var changes = FileHistory.ListSession();
            changes.Should().HaveCount(1);
            changes[0].Path.Should().Be(path);
            changes[0].Versions.Should().Be(2);
            changes[0].FirstSnapshotId.Should().Be(FileHistory.List(path).Last().Id,
                "回退目标必须是最早那个快照，不是最近那个");
            changes[0].Created.Should().BeFalse();
        }
    }

    [Fact]
    public void ListSession_does_not_mix_files_from_other_sessions()
    {
        var a = Write("a.txt", "a");
        var b = Write("b.txt", "b");

        using (AgentSessionScope.Use("sess-A")) FileHistory.Capture(a);
        using (AgentSessionScope.Use("sess-B")) FileHistory.Capture(b);

        FileHistory.ListSession("sess-A").Select(x => x.Path).Should().Equal(a);
        FileHistory.ListSession("sess-B").Select(x => x.Path).Should().Equal(b);
    }

    [Fact]
    public void ListSession_with_unknown_id_returns_empty_instead_of_scanning_everything()
    {
        var a = Write("a.txt", "a");
        using (AgentSessionScope.Use("sess-A")) FileHistory.Capture(a);

        FileHistory.ListSession("no-such-session").Should().BeEmpty(
            "未知会话返回空，绝不退化成扫全部 —— 那是批量误操作的入口");
    }

    // ── 会话级回退 ───────────────────────────────────────────────────────

    [Fact]
    public void RestoreSession_rolls_back_every_file_the_session_touched()
    {
        var a = Write("a.txt", "original-a");
        var b = Path_("b.txt");   // 本次会话新建的文件

        using (AgentSessionScope.Use("sess-A"))
        {
            FileHistory.Capture(a);
            File.WriteAllText(a, "broken-a");
            FileHistory.Capture(b);   // b 不存在 ⇒ Existed=false
            File.WriteAllText(b, "created-by-agent");

            var result = FileHistory.RestoreSession();

            result.Errors.Should().BeEmpty();
            result.Conflicts.Should().BeEmpty();
            result.Restored.Should().Be(2);
            File.ReadAllText(a).Should().Be("original-a");
            File.Exists(b).Should().BeFalse("新建的文件回退＝删除");
        }
    }

    [Fact]
    public void RestoreSession_does_not_touch_other_sessions_files()
    {
        var a = Write("a.txt", "a-original");
        var b = Write("b.txt", "b-original");

        using (AgentSessionScope.Use("sess-A")) FileHistory.Capture(a);
        using (AgentSessionScope.Use("sess-B")) FileHistory.Capture(b);

        File.WriteAllText(a, "a-changed");
        File.WriteAllText(b, "b-changed");

        using (AgentSessionScope.Use("sess-A")) FileHistory.RestoreSession();

        File.ReadAllText(a).Should().Be("a-original");
        File.ReadAllText(b).Should().Be("b-changed", "另一个会话的文件不能被顺手退掉");
    }

    [Fact]
    public void RestoreSession_itself_is_undoable()
    {
        var a = Write("a.txt", "original");

        using (AgentSessionScope.Use("sess-A"))
        {
            FileHistory.Capture(a);
            File.WriteAllText(a, "changed");
            FileHistory.RestoreSession();
            File.ReadAllText(a).Should().Be("original");

            // 批量回退留下的每个快照都能单独再退回来
            var versions = FileHistory.List(a);
            versions.Should().HaveCountGreaterThan(1);
            FileHistory.Restore(a, versions[0].Id, out var msg).Should().BeTrue(msg);
            File.ReadAllText(a).Should().Be("changed");
        }
    }

    [Fact]
    public void RestoreSession_with_no_changes_reports_a_clear_reason()
    {
        using (AgentSessionScope.Use("sess-empty"))
        {
            var result = FileHistory.RestoreSession();
            result.Restored.Should().Be(0);
            result.Errors.Should().ContainSingle().Which.Should().Contain("没有可回退");
        }
    }

    // ── 工具与接线 ───────────────────────────────────────────────────────

    [Fact]
    public void Session_tools_report_and_restore_through_the_tools_class()
    {
        var a = Write("work/a.txt", "original");

        using (AgentSessionScope.Use("sess-tools"))
        {
            FileHistory.Capture(a);
            File.WriteAllText(a, "broken");

            var tools = new FileHistoryTools();
            tools.ListSessionChanges().Should().Contain("work/a.txt");
            tools.RestoreSessionChanges().Should().Contain("已回退 1 个文件");
            File.ReadAllText(a).Should().Be("original");
        }
    }

    [Fact]
    public void Both_write_tools_are_wrapped_with_approval()
    {
        var src = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"));
        src.Should().Contain("\"RestoreFileVersion\", \"RestoreSessionChanges\"",
            "批量回退一次改几十个文件，比单文件回退更需要人点头");
    }

    [Fact]
    public void New_tools_are_in_the_write_route_and_vocabulary()
    {
        var catalog = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "ToolRoutingCatalog.cs"));
        catalog.Should().Contain("ListSessionChanges").And.Contain("RestoreSessionChanges");

        var lexicon = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "IntentLexicon.cs"));
        lexicon.Should().Contain("全部退回").And.Contain("会话回退");
    }

    [Fact]
    public void Prune_is_wired_into_both_host_startups()
    {
        var app = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "TestStudio", "App.xaml.cs"));
        var host = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "AgentHost", "HostPrepare.cs"));

        app.Should().Contain("FileHistory.Prune()", "桌面端不清 ⇒ 长期用会攒一堆历史");
        host.Should().Contain("FileHistory.Prune()", "无人值守宿主不清 ⇒ 数据根一直涨");
    }
}
