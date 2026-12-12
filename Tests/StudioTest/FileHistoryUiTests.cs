using Core.Enums;
using Core.Helpers;
using Core.Models;
using Core.Services;
using FluentAssertions;
using System.Text;
using TestStudio.ViewModels;
using Xunit;

namespace StudioTest;

/// <summary>
/// G9 收尾（2026-12-08）：文件历史的**桌面入口**。
///
/// <para>留底机制此前只有聊天命令（ListFileHistory）与 TUI 能碰，会话一关就没入口。
/// 页面把同一份 <see cref="FileHistory"/> 数据摆出来，让"撤销刚才那次改动"变成一次点击。</para>
///
/// <para>这里钉四件事：① 页面进了目录/侧栏且 AI 能导航；② 文件与会话两个视图都能读出数据；
/// ③ <b>拒绝确认 = 一个字节都不写</b>（回退是写操作，绝不能绕过审批）；④ 确认后才真的回退。</para>
/// </summary>
[Collection("AppDataRoot")]
public class FileHistoryUiTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;

    public FileHistoryUiTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-fhui-" + Guid.NewGuid().ToString("N")[..8]);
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

    /// <summary>用固定审批结果构造 VM（不依赖真实弹窗，CI 里也能跑）。</summary>
    private static FileHistoryViewModel NewVm(bool confirm) => new(new StubDialogs())
    {
        ConfirmOverride = (_, _) => confirm,
    };

    /// <summary>只实现本测试用得到的确认通道；其它方法抛异常，防止被误用而不自知。</summary>
    private sealed class StubDialogs : Core.Interfaces.IDialogServiceEx
    {
        public bool ShowConfirmAsync(string title, string message, MessageBoxType type, bool mode)
            => throw new NotSupportedException("测试走 ConfirmOverride，不该弹真实对话框");

        public bool ShowToolApproval(ToolApprovalPrompt prompt)
            => throw new NotSupportedException();

        public string? ShowAskUser(AgentAskUserPrompt prompt)
            => throw new NotSupportedException();
    }

    // ── 导航接线 ──────────────────────────────────────────────────────────

    [Fact]
    public void View_is_in_catalog_with_its_own_sidebar_slot()
    {
        var view = StudioViewCatalog.All.SingleOrDefault(v => v.Key == "FileHistoryView");

        view.Should().NotBeNull("文件历史必须进导航目录，否则侧栏点了没反应、AI 也切不过去");
        view!.SidebarTag.Should().Be(12);
        view.CurrentView.Should().Be("FileHistoryView");
        view.AiNavigable.Should().BeTrue();

        StudioViewCatalog.All.Where(v => v.SidebarTag >= 0)
            .GroupBy(v => v.SidebarTag).Where(g => g.Count() > 1)
            .Should().BeEmpty("SidebarTag 与 MainWindow.xaml 的 Tag 一一对应，撞号 = 导航错乱");
    }

    [Theory]
    [InlineData("文件历史")]
    [InlineData("历史")]
    [InlineData("回退")]
    [InlineData("撤销")]
    [InlineData("history")]
    [InlineData("file history")]
    public void View_is_resolvable_by_its_aliases(string text)
    {
        StudioViewCatalog.TryResolve(text, out var view).Should().BeTrue($"「{text}」应能解析");
        view!.Key.Should().Be("FileHistoryView");
    }

    [Fact]
    public void Wiring_is_complete_in_all_three_places()
    {
        // 源码级护栏：漏任何一处都是"点了没反应"的静默失败（单测抓不到 XAML / DI 注册）
        var root = TestRepo.Root();
        var app = File.ReadAllText(Path.Combine(root, "src", "TestStudio", "App.xaml.cs"));
        var shell = File.ReadAllText(Path.Combine(root, "src", "TestStudio", "Views", "MainWindow.xaml"));
        var nav = File.ReadAllText(Path.Combine(root, "src", "TestStudio", "ViewModels", "MainWindowViewModel.cs"));

        app.Should().Contain("RegisterForNavigation<FileHistoryView, FileHistoryViewModel>()",
            "没注册导航 = 侧栏按钮点了页面出不来");
        shell.Should().Contain("TargetView=\"FileHistoryView\"",
            "侧栏按钮必须指向这个页面");
        shell.Should().Contain("CommandParameter=\"12\"",
            "侧栏按钮的编号要与 StudioViewCatalog.SidebarTag 一致");
        nav.Should().Contain("viewName.Equals(\"FileHistoryView\"",
            "AI 导航缺分支 = 说「打开历史」会静默回首页");
        nav.Should().Contain("case \"12\":",
            "侧栏点击缺分支 = 点了没反应");
    }

    // ── 数据展示 ──────────────────────────────────────────────────────────

    [Fact]
    public void Recent_files_show_up_with_versions_and_preview()
    {
        var path = Write("a.txt", "原始内容");
        FileHistory.Capture(path, "sess-1");
        File.WriteAllText(path, "被改坏了");
        FileHistory.Capture(path, "sess-2");

        var vm = NewVm(true);

        vm.Files.Should().ContainSingle();
        vm.Files[0].Display.Should().Be("a.txt");
        vm.Files[0].VersionsCount.Should().Be(2);
        vm.IsEmpty.Should().BeFalse();
        vm.Status.Should().Contain("1 个文件");

        // 选中第一行会自动加载版本与预览；默认选中最新版本，它的备份是"被改坏了"那一刻的内容
        vm.Versions.Should().HaveCount(2);
        vm.Preview.Should().Contain("被改坏了");
    }

    [Fact]
    public void Selecting_a_version_previews_its_old_content()
    {
        var path = Write("a.txt", "原始内容");
        FileHistory.Capture(path, "sess-1");
        File.WriteAllText(path, "被改坏了");

        var vm = NewVm(true);
        vm.Versions.Should().ContainSingle();
        vm.SelectedVersion = vm.Versions[0];

        vm.Preview.Should().Contain("原始内容");
    }

    [Fact]
    public void Session_dropdown_lists_only_sessions_that_have_snapshots()
    {
        var a = Write("a.txt", "v1");
        var b = Write("b.txt", "v1");
        FileHistory.Capture(a, "sess-A");
        FileHistory.Capture(b, "sess-B");

        var vm = NewVm(true);

        vm.Sessions.Should().Contain("");
        vm.Sessions.Should().Contain("sess-A");
        vm.Sessions.Should().Contain("sess-B");

        vm.SelectedSession = "sess-A";
        vm.Files.Should().ContainSingle();
        vm.Files[0].Display.Should().Be("a.txt");
        vm.CanRestoreSession.Should().BeTrue();

        vm.SelectedSession = "";
        vm.CanRestoreSession.Should().BeFalse("全部文件模式没有「一次性退回」的语义");
    }

    [Fact]
    public void Broken_meta_does_not_blank_the_page()
    {
        var path = Write("good.txt", "v1");
        FileHistory.Capture(path, "sess-1");

        var bad = Path.Combine(FileHistory.Root, "bad-meta");
        Directory.CreateDirectory(bad);
        File.WriteAllText(Path.Combine(bad, "meta.json"), "{ 这不是 JSON");

        var vm = NewVm(true);

        vm.Files.Should().ContainSingle("一份坏 meta 只该跳过自己，不该让整页空白");
    }

    // ── 审批（写操作） ────────────────────────────────────────────────────

    [Fact]
    public void Declining_confirmation_does_not_write_a_single_byte()
    {
        var path = Write("a.txt", "原始内容");
        FileHistory.Capture(path, "sess-1");
        File.WriteAllText(path, "被改坏了");

        var vm = NewVm(false);
        vm.Versions.Should().ContainSingle();

        vm.RestoreVersionCommand.Execute(vm.Versions[0]);

        File.ReadAllText(path).Should().Be("被改坏了", "用户点了取消 ⇒ 文件内容必须原封不动");
        vm.Status.Should().Contain("取消");
    }

    [Fact]
    public void Confirmed_restore_brings_back_the_old_content()
    {
        var path = Write("a.txt", "原始内容");
        FileHistory.Capture(path, "sess-1");
        File.WriteAllText(path, "被改坏了");

        var vm = NewVm(true);
        var version = vm.Versions[0];

        vm.RestoreVersionCommand.Execute(version);

        File.ReadAllText(path).Should().Be("原始内容");
        vm.Status.Should().Contain("已回退");
    }

    [Fact]
    public void Session_batch_restore_also_requires_confirmation()
    {
        var a = Write("a.txt", "v1");
        var b = Write("b.txt", "v1");
        FileHistory.Capture(a, "sess-A");
        FileHistory.Capture(b, "sess-A");
        File.WriteAllText(a, "A 改坏");
        File.WriteAllText(b, "B 改坏");

        var declined = NewVm(false);
        declined.SelectedSession = "sess-A";
        declined.RestoreSessionCommand.Execute();
        File.ReadAllText(a).Should().Be("A 改坏");
        File.ReadAllText(b).Should().Be("B 改坏");

        var accepted = NewVm(true);
        accepted.SelectedSession = "sess-A";
        accepted.RestoreSessionCommand.Execute();
        File.ReadAllText(a).Should().Be("v1");
        File.ReadAllText(b).Should().Be("v1");
        accepted.Status.Should().Contain("已回退 2 个文件");
    }

    [Fact]
    public void Restoring_a_creation_marker_deletes_the_file_after_confirmation()
    {
        var path = Path.Combine(_root, "new.txt");
        FileHistory.Capture(path, "sess-1"); // 留底时不存在 ⇒ 新建标记
        File.WriteAllText(path, "新建内容");

        var vm = NewVm(true);
        vm.Files.Should().ContainSingle();
        vm.Files[0].Badge.Should().Contain("新建");

        vm.RestoreVersionCommand.Execute(vm.Versions[0]);

        File.Exists(path).Should().BeFalse("回退到新建之前 = 删除该文件");
        vm.Status.Should().Contain("撤销新建");
    }
}
