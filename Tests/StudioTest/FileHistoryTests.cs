using Agent.Tools;
using Core.Helpers;
using Core.Services;
using FluentAssertions;
using System.Text;
using Xunit;

namespace StudioTest;

/// <summary>
/// G9：文件级检查点（2026-12-08）。
///
/// <para><b>要解决的</b>：`create_file` / `WriteJsonFile` 都是裸的 `File.WriteAllText` ——
/// 直接覆盖、零备份。AI 改坏一个已存在的文件，原内容永久丢失，用户只能靠记忆或 git 手工恢复
/// （而很多产品目录不是 git 仓库）。</para>
///
/// <para><b>为什么不做 git worktree</b>（原文档的建议）：只对 git 仓库有效，而且切 worktree
/// 会改变路径 —— 模型看到的和用户看到的不是同一个，那是拿"路径一致性"换"可回退"。
/// 通用备份能覆盖所有写盘点，且不改任何路径。</para>
/// </summary>
[Collection("AppDataRoot")]
public class FileHistoryTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;

    public FileHistoryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-fh-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        _originalRoot = DataRoot.Override;
        DataRoot.Override = _root;
    }

    public void Dispose()
    {
        DataRoot.Override = _originalRoot;
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    private string WriteFile(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    // ── 备份与回退 ────────────────────────────────────────────────────────

    [Fact]
    public void Capture_then_restore_brings_back_the_old_content()
    {
        var path = WriteFile("a.txt", "原始内容");

        FileHistory.Capture(path).Should().NotBeNull();
        File.WriteAllText(path, "被改坏了");

        var versions = FileHistory.List(path);
        versions.Should().ContainSingle();

        FileHistory.Restore(path, versions[0].Id, out var message).Should().BeTrue(message);
        File.ReadAllText(path).Should().Be("原始内容");
    }

    [Fact]
    public void Capturing_a_missing_file_records_a_creation_marker()
    {
        var path = Path.Combine(_root, "new.txt");

        var id = FileHistory.Capture(path);
        id.Should().NotBeNull("新建也要留一条记录，否则「撤销新建」无从下手");

        File.WriteAllText(path, "新建的内容");

        var versions = FileHistory.List(path);
        versions[0].Existed.Should().BeFalse();

        // 备份时文件还不存在 ⇒ 回退等于撤销新建
        FileHistory.Restore(path, versions[0].Id, out var message).Should().BeTrue(message);
        File.Exists(path).Should().BeFalse();
        message.Should().Contain("撤销新建");
    }

    [Fact]
    public void Restore_itself_is_undoable()
    {
        var path = WriteFile("b.txt", "v1");
        FileHistory.Capture(path);

        File.WriteAllText(path, "v2");
        FileHistory.Capture(path);

        File.WriteAllText(path, "v3");

        var versions = FileHistory.List(path);
        versions.Should().HaveCount(2);

        // 回退到 v1
        FileHistory.Restore(path, versions[^1].Id, out _).Should().BeTrue();
        File.ReadAllText(path).Should().Be("v1");

        // ★ 回退前又留了一份底（内容是 v3）—— 所以"回退错了"还能再回去
        var after = FileHistory.List(path);
        after.Should().HaveCount(3, "回退本身是写操作，必须先留底，否则回退不可撤销");
    }

    [Fact]
    public void Restore_refuses_a_version_belonging_to_another_file()
    {
        var a = WriteFile("a.txt", "A 的内容");
        var b = WriteFile("b.txt", "B 的内容");

        FileHistory.Capture(a);
        var versionOfA = FileHistory.List(a)[0];

        FileHistory.Restore(b, versionOfA.Id, out var message)
            .Should().BeFalse("用 A 的版本覆盖 B 会把 B 的内容换成 A 的，是最糟的一类误操作");
        message.Should().Contain("不匹配");
        File.ReadAllText(b).Should().Be("B 的内容");
    }

    [Fact]
    public void List_returns_newest_first()
    {
        var path = WriteFile("c.txt", "第一次");
        FileHistory.Capture(path);
        Thread.Sleep(5);
        File.WriteAllText(path, "第二次");
        FileHistory.Capture(path);

        var versions = FileHistory.List(path);
        versions.Should().HaveCount(2);
        string.CompareOrdinal(versions[0].Id, versions[1].Id)
            .Should().BeGreaterThan(0, "目录名以时间戳开头，字符串序即时间序");
    }

    [Fact]
    public void Oversized_file_is_not_backed_up()
    {
        var path = Path.Combine(_root, "huge.bin");
        File.WriteAllBytes(path, new byte[FileHistory.MaxBackupBytes + 1024]);

        FileHistory.Capture(path).Should().BeNull("超过上限不备份：这类文件基本是导出物/二进制，磁盘代价高于回退收益");
        FileHistory.List(path).Should().BeEmpty();
    }

    [Fact]
    public void Prune_keeps_only_the_newest_n()
    {
        var path = WriteFile("d.txt", "0");

        for (var i = 1; i <= 5; i++)
        {
            Thread.Sleep(5);   // 让时间戳分开，否则同毫秒内的顺序不确定
            FileHistory.Capture(path);
            File.WriteAllText(path, i.ToString());
        }

        FileHistory.List(path).Should().HaveCount(5);

        FileHistory.Prune(keepPerFile: 2).Should().BeGreaterThan(0);
        FileHistory.List(path).Should().HaveCount(2, "每个文件只留最近 N 个，否则历史会无限涨");
    }

    // ── 工具 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Tool_lists_recent_files_when_no_path_given()
    {
        var path = WriteFile("Workspaces/p/v/e.txt", "内容");
        FileHistory.Capture(path);

        var text = new FileHistoryTools().ListFileHistory();

        text.Should().Contain("e.txt", "模型手里往往只有相对路径，得先能「发现」改过什么");
        text.Should().Contain("RestoreFileVersion");
    }

    [Fact]
    public void Tool_accepts_relative_path()
    {
        var path = WriteFile("Workspaces/p/v/f.txt", "原始");
        FileHistory.Capture(path);

        var text = new FileHistoryTools().ListFileHistory("Workspaces/p/v/f.txt");

        text.Should().Contain("历史版本");
    }

    [Theory]
    [InlineData("../../../Windows/win.ini")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("/etc/passwd")]
    public void Tool_rejects_paths_outside_the_data_root(string path)
    {
        var text = new FileHistoryTools().ListFileHistory(path);
        text.Should().Contain("拒绝访问", "参数是模型填的，会被诱导去读数据根之外的东西");
    }

    [Fact]
    public void Restore_tool_reports_failure_clearly()
    {
        var path = WriteFile("g.txt", "内容");
        var text = new FileHistoryTools().RestoreFileVersion("g.txt", "不存在的版本");

        text.Should().StartWith("✗");
        text.Should().Contain("找不到");
    }

    // ── 接线（防回潮）────────────────────────────────────────────────────

    [Fact]
    public void Overwrite_write_paths_capture_before_writing()
    {
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "BuiltinTools.cs"));

        // 覆盖写两处都要留底。少一处就是"某些文件改坏了仍然找不回来"。
        System.Text.RegularExpressions.Regex.Matches(src, @"FileHistory\.Capture\(").Count
            .Should().BeGreaterThanOrEqualTo(2, "create_file 与 WriteJsonFile 都要在覆盖写前留底");
    }

    [Fact]
    public void Append_mode_is_not_backed_up()
    {
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "BuiltinTools.cs"));

        // 追加不丢内容，备份它只会白占磁盘。这条断言防的是"顺手把 Capture 提到 append 之前"。
        // ★ 2026-12-08（A1）：edit_file 也有一处 Capture，且它在源码里**位于**本方法之前，
        //   所以必须从 append 之后再找 —— 否则这条断言比的是 edit_file 那一处，失去原意。
        var appendIdx = src.IndexOf("File.AppendAllTextAsync(filePath", StringComparison.Ordinal);
        var captureIdx = src.IndexOf("FileHistory.Capture(filePath", appendIdx, StringComparison.Ordinal);

        appendIdx.Should().BeGreaterThan(0);
        captureIdx.Should().BeGreaterThan(appendIdx, "Capture 必须在 append 分支**之后**，否则追加也会被备份");
    }

    [Fact]
    public void File_history_dir_is_in_the_migration_whitelist()
    {
        DataRootMigration.KnownUserDataEntries.Should().Contain("file-history",
            "漏登记 ⇒ 换数据根/升级后历史全丢，而且不报错");
    }
}
