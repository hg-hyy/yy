using Agent.Tools;
using Core.Helpers;
using Core.Models;
using Core.Services;
using FluentAssertions;
using System.Text;
using Xunit;

namespace StudioTest;

/// <summary>
/// G9 余项（2026-12-09）：跨会话冲突预检。
///
/// <para><b>要解决的问题</b>：会话 A 改坏文件后点"批量回退"，而会话 B 在这期间也改过同一个文件。
/// 旧实现直接覆盖 —— 用户点的是"退回我这个会话"，实际却把别人的改动一起抹掉了。</para>
///
/// <para><b>判据只认留底证据</b>：目标版本之后若有**别的会话**留下的更新快照，就是冲突；
/// 同一会话的后续版本不算（那正是"退回自己之前的版本"的正常用法）。</para>
///
/// <para><b>三条不能破</b>：① 默认**不动文件**（拒绝发生在 Capture 之前，不污染历史）；
/// ② <c>force=true</c> 才覆盖，且覆盖前仍留底（可再撤销）；
/// ③ 批量回退把冲突**单独列出来**，不能把"跳过"说成"已全部退回"。</para>
/// </summary>
[Collection("AppDataRoot")]
public class FileHistoryConflictTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;

    public FileHistoryConflictTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-fhc-" + Guid.NewGuid().ToString("N")[..8]);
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

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static void Touch(string path, string content)
        => File.WriteAllText(path, content, new UTF8Encoding(false));

    // ── 判据 ─────────────────────────────────────────────────────────────

    [Fact]
    public void Conflict_is_detected_when_another_session_wrote_after_the_target()
    {
        var a = Write("a.txt", "v1");

        string mine;
        using (AgentSessionScope.Use("sess-A"))
        {
            mine = FileHistory.Capture(a)!;
            Touch(a, "a-v2");
        }

        using (AgentSessionScope.Use("sess-B"))
        {
            FileHistory.Capture(a);
            Touch(a, "b-v3");
        }

        var conflict = FileHistory.DetectConflict(a, mine);

        conflict.Should().NotBeNull("另一个会话在目标版本之后改过它");
        conflict!.Kind.Should().Be("other-session");
        conflict.LatestSession.Should().Be("sess-B");
        conflict.Detail.Should().Contain("改过").And.Contain("sess-B");
    }

    [Fact]
    public void Same_session_newer_versions_are_not_a_conflict()
    {
        var a = Write("a.txt", "v1");

        string first;
        using (AgentSessionScope.Use("sess-A"))
        {
            first = FileHistory.Capture(a)!;
            Touch(a, "v2");
            FileHistory.Capture(a);
            Touch(a, "v3");
        }

        FileHistory.DetectConflict(a, first).Should().BeNull(
            "退回自己会话之前的版本是正常用法，不是冲突");
    }

    [Fact]
    public void Older_snapshot_from_another_session_is_not_a_conflict()
    {
        var a = Write("a.txt", "v1");

        using (AgentSessionScope.Use("sess-B"))
        {
            FileHistory.Capture(a);       // B 的版本更早
            Touch(a, "b");
        }

        string mine;
        using (AgentSessionScope.Use("sess-A"))
        {
            mine = FileHistory.Capture(a)!;
            Touch(a, "a");
        }

        FileHistory.DetectConflict(a, mine).Should().BeNull(
            "别的会话只在目标版本之前动过它 ⇒ 回退不会覆盖任何东西");
    }

    // ── 单文件回退：默认拒绝，force 才覆盖 ────────────────────────────────

    [Fact]
    public void Restore_refuses_to_overwrite_and_does_not_touch_history()
    {
        var a = Write("a.txt", "v1");

        string mine;
        using (AgentSessionScope.Use("sess-A"))
        {
            mine = FileHistory.Capture(a)!;
            Touch(a, "a-v2");
        }

        using (AgentSessionScope.Use("sess-B"))
        {
            FileHistory.Capture(a);
            Touch(a, "b-v3");
        }

        var before = FileHistory.List(a).Count;

        var ok = FileHistory.Restore(a, mine, out var message);

        ok.Should().BeFalse("默认不覆盖别的会话的改动");
        message.Should().Contain("冲突").And.Contain("force");
        File.ReadAllText(a).Should().Be("b-v3", "被拒的回退一个字节都不该动");
        FileHistory.List(a).Should().HaveCount(before, "拒绝必须发生在 Capture 之前，否则历史里会多一条假记录");
    }

    [Fact]
    public void Restore_with_force_overwrites_and_keeps_the_overwritten_version()
    {
        var a = Write("a.txt", "v1");

        string mine;
        using (AgentSessionScope.Use("sess-A"))
        {
            mine = FileHistory.Capture(a)!;
            Touch(a, "a-v2");
        }

        using (AgentSessionScope.Use("sess-B"))
        {
            FileHistory.Capture(a);
            Touch(a, "b-v3");
        }

        var ok = FileHistory.Restore(a, mine, force: true, out var message, out var conflict);

        ok.Should().BeTrue(message);
        conflict.Should().NotBeNull("调用方要能告诉用户覆盖了谁的改动");
        message.Should().Contain("已覆盖");
        File.ReadAllText(a).Should().Be("v1");

        // 覆盖前留底：最新版本里能读回被覆盖的内容
        var latest = FileHistory.List(a)[0];
        File.ReadAllText(Path.Combine(FileHistory.Root, latest.Id, "content.bak"))
            .Should().Be("b-v3", "覆盖也必须可撤销");
    }

    // ── 批量回退：跳过冲突并单独报告 ──────────────────────────────────────

    [Fact]
    public void RestoreSession_skips_conflicting_files_and_reports_them()
    {
        var a = Write("a.txt", "a-original");
        var b = Write("b.txt", "b-original");

        using (AgentSessionScope.Use("sess-A"))
        {
            FileHistory.Capture(a);
            Touch(a, "a-broken");
            FileHistory.Capture(b);
            Touch(b, "b-broken");
        }

        // 另一个会话在 A 动手之后也改了 a
        using (AgentSessionScope.Use("sess-B"))
        {
            FileHistory.Capture(a);
            Touch(a, "b-changed");
        }

        var result = FileHistory.RestoreSession("sess-A");

        result.Restored.Should().Be(1, "只有没被别的会话动过的 b 该被退回");
        result.Conflicts.Should().ContainSingle().Which.Path.Should().Be(a);
        result.Errors.Should().BeEmpty();

        File.ReadAllText(a).Should().Be("b-changed", "冲突文件必须原样保留");
        File.ReadAllText(b).Should().Be("b-original");
    }

    [Fact]
    public void RestoreSession_force_covers_conflicts_too()
    {
        var a = Write("a.txt", "a-original");

        using (AgentSessionScope.Use("sess-A"))
        {
            FileHistory.Capture(a);
            Touch(a, "a-broken");
        }

        using (AgentSessionScope.Use("sess-B"))
        {
            FileHistory.Capture(a);
            Touch(a, "b-changed");
        }

        var result = FileHistory.RestoreSession("sess-A", force: true);

        result.Restored.Should().Be(1);
        result.Conflicts.Should().BeEmpty();
        File.ReadAllText(a).Should().Be("a-original");
    }

    // ── 工具层：模型必须看到冲突，而不是收到一个"成功" ────────────────────

    [Fact]
    public void Tool_reports_conflict_and_accepts_force()
    {
        var tools = new FileHistoryTools();
        var a = Write("a.txt", "v1");

        string mine;
        using (AgentSessionScope.Use("sess-A"))
        {
            mine = FileHistory.Capture(a)!;
            Touch(a, "a-v2");
        }

        using (AgentSessionScope.Use("sess-B"))
        {
            FileHistory.Capture(a);
            Touch(a, "b-v3");
        }

        var refused = tools.RestoreFileVersion(a, mine);
        refused.Should().StartWith("✗").And.Contain("冲突").And.Contain("force");
        File.ReadAllText(a).Should().Be("b-v3");

        var forced = tools.RestoreFileVersion(a, mine, force: true);
        forced.Should().StartWith("✓");
        File.ReadAllText(a).Should().Be("v1");
    }

    [Fact]
    public void Tool_session_list_and_restore_mark_conflicts()
    {
        var tools = new FileHistoryTools();
        var a = Write("a.txt", "a-original");

        using (AgentSessionScope.Use("sess-A"))
        {
            FileHistory.Capture(a);
            Touch(a, "a-broken");
        }

        using (AgentSessionScope.Use("sess-B"))
        {
            FileHistory.Capture(a);
            Touch(a, "b-changed");
        }

        using (AgentSessionScope.Use("sess-A"))
        {
            var listing = tools.ListSessionChanges();
            listing.Should().Contain("被别的会话改过", "列表阶段就要提示，别等回退被拒才说");

            var restored = tools.RestoreSessionChanges();
            restored.Should().Contain("已跳过").And.Contain("force=true");
            File.ReadAllText(a).Should().Be("b-changed");

            var forced = tools.RestoreSessionChanges(force: true);
            forced.Should().Contain("已回退 1 个文件");
            File.ReadAllText(a).Should().Be("a-original");
        }
    }
}
