using Core.Models;
using Core.Services;
using FluentAssertions;
using Shared.Services;
using System.Text;
using TestStudio.ViewModels;
using Xunit;

namespace StudioTest;

/// <summary>
/// G5：任务中心（2026-12-07）。
///
/// <para><b>要防的失效</b>：产品里有**两套**任务 —— <c>IBackgroundTaskService</c> 的界面任务
/// （管可见性、随窗口消失）与 <c>BackgroundJobService</c> 的持久作业（管存活、落
/// <c>&lt;logs&gt;/bgjobs/*/index.json</c>）。桌面此前只有前者，用户看不到"派出去的活跑完了、
/// 结果在哪个路径"，只能去 Web 端或翻文件。</para>
///
/// <para>这里钉两件事：① 页面确实进了导航目录；② 持久作业确实能被读出来（含坏文件不崩）。</para>
/// </summary>
[Collection("AppDataRoot")]
public class TasksCenterTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;

    public TasksCenterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-tasks-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        _originalRoot = DataRoot.Override;
        DataRoot.Override = _root;
    }

    public void Dispose()
    {
        DataRoot.Override = _originalRoot;
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    private string WriteIndex(string sessionKey, string json)
    {
        var dir = Path.Combine(_root, "logs", "bgjobs", sessionKey);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "index.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));
        return path;
    }

    // ── 导航目录 ──────────────────────────────────────────────────────────

    [Fact]
    public void Tasks_view_is_in_the_catalog_with_its_own_sidebar_slot()
    {
        var view = StudioViewCatalog.All.SingleOrDefault(v => v.Key == "TasksView");

        view.Should().NotBeNull("任务中心必须进导航目录，否则侧栏点了没反应、AI 也切不过去");
        view!.SidebarTag.Should().Be(11);
        view.AiNavigable.Should().BeTrue();

        // 侧栏 Tag 必须唯一：撞号会让两个图标互相抢选中态
        StudioViewCatalog.All
            .Where(v => v.SidebarTag >= 0)
            .GroupBy(v => v.SidebarTag)
            .Where(g => g.Count() > 1)
            .Should().BeEmpty("SidebarTag 与 MainWindow.xaml 的 Tag 一一对应，撞号 = 导航错乱");
    }

    [Theory]
    [InlineData("任务中心")]
    [InlineData("任务")]
    [InlineData("tasks")]
    public void Tasks_view_is_resolvable_by_its_aliases(string text)
    {
        StudioViewCatalog.TryResolve(text, out var view).Should().BeTrue();
        view!.Key.Should().Be("TasksView");
    }

    // ── 持久作业 ──────────────────────────────────────────────────────────

    [Fact]
    public void Persisted_jobs_show_up_in_the_list()
    {
        WriteIndex("__default__", """
        [{"id":"j1","kind":"search","title":"扫一遍日志","state":"Succeeded",
          "startedAt":"2026-12-07T10:00:00","finishedAt":"2026-12-07T10:00:30",
          "summary":"命中 12 处"}]
        """);

        using var vm = new TasksViewModel(new BackgroundTaskService());

        vm.Rows.Should().ContainSingle();
        var row = vm.Rows[0];
        row.Title.Should().Be("扫一遍日志");
        row.StateText.Should().Be("已完成");
        row.StateColor.Should().Be("#6A9955", "完成态必须是绿，与界面任务的配色一致");
        row.Detail.Should().Contain("命中 12 处");
        vm.IsEmpty.Should().BeFalse();
    }

    [Fact]
    public void Running_job_is_marked_and_sorted_first()
    {
        WriteIndex("s1", """
        [{"id":"done","kind":"search","title":"早先的活","state":"Succeeded",
          "startedAt":"2026-12-07T09:00:00","finishedAt":"2026-12-07T09:00:10"}]
        """);
        WriteIndex("s2", """
        [{"id":"run","kind":"search","title":"正在跑","state":"Running",
          "startedAt":"2026-12-07T11:00:00"}]
        """);

        using var vm = new TasksViewModel(new BackgroundTaskService());

        vm.Rows.Should().HaveCount(2);
        vm.Rows[0].Title.Should().Be("正在跑", "进行中的必须排在最上面，否则用户以为没在跑");
        vm.Rows[0].Running.Should().BeTrue();
        vm.Rows[1].Running.Should().BeFalse();
    }

    [Fact]
    public void Interrupted_job_is_not_reported_as_success()
    {
        // 进程重启时还停在 Running 的作业 —— 结果未知，既不是成功也不是失败。
        // 报成"已完成"会让用户以为结果就在那儿。
        WriteIndex("s1", """
        [{"id":"x","kind":"search","title":"上次崩之前的活","state":"Interrupted",
          "startedAt":"2026-12-07T09:00:00"}]
        """);

        using var vm = new TasksViewModel(new BackgroundTaskService());

        vm.Rows[0].StateText.Should().Contain("中断");
        vm.Rows[0].StateText.Should().NotContain("完成");
    }

    [Fact]
    public void Broken_index_file_does_not_blank_the_page()
    {
        WriteIndex("good", """
        [{"id":"ok","kind":"search","title":"好的","state":"Succeeded","startedAt":"2026-12-07T10:00:00"}]
        """);
        WriteIndex("bad", "{ 这不是 JSON");

        using var vm = new TasksViewModel(new BackgroundTaskService());

        vm.Rows.Should().ContainSingle("一份坏索引只该丢自己，不该让整页空白");
        vm.Rows[0].Title.Should().Be("好的");
    }

    [Fact]
    public void Ui_tasks_and_persisted_jobs_are_merged()
    {
        WriteIndex("s1", """
        [{"id":"j1","kind":"search","title":"持久作业","state":"Succeeded","startedAt":"2026-12-07T10:00:00"}]
        """);

        var tasks = new BackgroundTaskService();
        tasks.Start("生成测试用例", "生成", async (t, ct) =>
        {
            t.Detail = "跑完了";
            await Task.CompletedTask;
        });

        using var vm = new TasksViewModel(tasks);

        vm.Rows.Should().HaveCount(2);
        vm.Rows.Should().Contain(r => r.Category == "生成", "界面任务要在同一张表里");
        vm.Rows.Should().Contain(r => r.Category.StartsWith("后台作业"), "持久作业也要在");
    }

    [Fact]
    public void Empty_state_explains_where_tasks_come_from()
    {
        using var vm = new TasksViewModel(new BackgroundTaskService());

        vm.IsEmpty.Should().BeTrue();
        vm.Summary.Should().Contain("没有任务");
        vm.Summary.Should().Contain("子 Agent", "空列表时唯一的提示，必须说清任务会从哪来");
    }
}
