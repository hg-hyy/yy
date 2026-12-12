using Core.Enums;
using Core.Services;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// A2'：定时任务产物按 run 隔离（2026-12-08）。
///
/// <para><b>为什么不是 git worktree</b>：核对发现定时任务的 TaskAgent 在装配期就剔除了全部需审批工具
/// （<c>excludeApprovalRequiredTools: true</c>）—— <b>没有 shell、没有写文件工具</b>，
/// 碰不到 git 工作树；数据根也不是仓库。worktree 做了不会改变任何踩踏。</para>
///
/// <para><b>真正的冲突面</b>：多个任务并发跑同一批用例时都往
/// <c>TestReports/&lt;同名报告&gt;</c> 写，后跑的覆盖先跑的，谁跑出什么无迹可查。</para>
///
/// <para><b>判据</b>：① 作用域内报告目录带 runId；② 作用域外逐字不变（用户/UI 不受影响）；
/// ③ 用例等**输入**目录即使在作用域内也不重定向（否则任务读不到自己的用例）；
/// ④ 作用域可嵌套并正确恢复；⑤ runId 不能带路径分隔符（它会变成目录名）。</para>
/// </summary>
[Collection("AppDataRoot")]
public class TaskRunScopeTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;
    private readonly StorageService _storage;

    private const string Ws = "WS_RUN";
    private const string Product = "产品A";
    private const string Version = "V1.0";

    public TaskRunScopeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-run-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        _originalRoot = DataRoot.Override;
        DataRoot.Override = _root;

        _storage = new StorageService(new Lazy<Core.Interfaces.IDocumentService>(() => null!), new EventAggregator());
    }

    public void Dispose()
    {
        DataRoot.Override = _originalRoot;
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    // ── 作用域 ────────────────────────────────────────────────────────────

    [Fact]
    public void Use_sets_and_restores_the_run_id()
    {
        TaskRunScope.Current.Should().BeNull();

        using (TaskRunScope.Use("run-a"))
            TaskRunScope.Current.Should().Be("run-a");

        TaskRunScope.Current.Should().BeNull("作用域退出必须恢复，否则用户后续操作会被误当成任务执行");
    }

    [Fact]
    public void Nested_scopes_restore_the_outer_value()
    {
        using (TaskRunScope.Use("outer"))
        {
            using (TaskRunScope.Use("inner"))
                TaskRunScope.Current.Should().Be("inner");

            TaskRunScope.Current.Should().Be("outer");
        }
    }

    [Fact]
    public void New_run_id_is_time_first_and_path_safe()
    {
        var at = new DateTime(2026, 12, 8, 21, 5, 7);
        var id = TaskRunScope.NewRunId("a1b2/../c3", at);

        id.Should().StartWith("20261208-210507", "时间在前 ⇒ 按名字排序就等于按时间排序");
        id.Should().NotContain("/");
        id.Should().NotContain("\\");
        id.Should().NotContain("..", "runId 会变成目录名，绝不能带穿越片段");
    }

    // ── 报告目录重定向 ────────────────────────────────────────────────────

    [Fact]
    public void Report_folder_is_namespaced_inside_the_run_scope()
    {
        var plain = _storage.GetFolder(Ws, Product, Version, FolderCategory.TestReports);

        using (TaskRunScope.Use("20261208-210507-t1"))
        {
            var scoped = _storage.GetFolder(Ws, Product, Version, FolderCategory.TestReports);

            scoped.Should().Be(Path.Combine(plain, "20261208-210507-t1"));
            Directory.Exists(scoped).Should().BeTrue("目录要真的建出来，否则写入会失败");
        }

        _storage.GetFolder(Ws, Product, Version, FolderCategory.TestReports)
            .Should().Be(plain, "作用域退出后必须回到原目录，用户看不到任何变化");
    }

    [Fact]
    public void Input_folders_are_not_namespaced_even_inside_the_scope()
    {
        var plain = _storage.GetFolder(Ws, Product, Version, FolderCategory.TestCases);

        using (TaskRunScope.Use("run-x"))
        {
            // ★ 用例是**输入**：重定向它会让任务读不到自己的用例（最典型的"跑了个空套件"）
            _storage.GetFolder(Ws, Product, Version, FolderCategory.TestCases).Should().Be(plain);
        }
    }

    [Fact]
    public void Two_runs_do_not_share_the_report_folder()
    {
        string first, second;
        using (TaskRunScope.Use("run-1"))
            first = _storage.GetFolder(Ws, Product, Version, FolderCategory.TestReports);
        using (TaskRunScope.Use("run-2"))
            second = _storage.GetFolder(Ws, Product, Version, FolderCategory.TestReports);

        first.Should().NotBe(second, "并发/连续两次执行不能互相覆盖报告");
    }

    // ── 产物登记 ──────────────────────────────────────────────────────────

    [Fact]
    public void Registered_directories_are_deduplicated_and_forgettable()
    {
        using (TaskRunScope.Use("run-d"))
        {
            var dir = _storage.GetFolder(Ws, Product, Version, FolderCategory.TestReports);
            _storage.GetFolder(Ws, Product, Version, FolderCategory.TestReports);   // 第二次同目录

            TaskRunScope.DirectoriesOf("run-d").Should().ContainSingle()
                .Which.Should().Be(dir);
        }

        TaskRunScope.Forget("run-d");
        TaskRunScope.DirectoriesOf("run-d").Should().BeEmpty("任务结束后要清账，否则进程长期运行会一直涨");
    }

    // ── 接线（防回潮）────────────────────────────────────────────────────

    [Fact]
    public void Scheduler_opens_the_scope_around_execution_only()
    {
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Tools", "Services", "TaskSchedulerService.cs"));

        src.Should().Contain("TaskRunScope.NewRunId(");
        src.Should().Contain("TaskRunScope.Use(runId)");
        src.Should().Contain("task.LastRunId = runId", "重启后要能按 runId 找回那一次的报告");
        src.Should().Contain("RecordRunArtifacts(", "产物要记进任务账，否则又是'报告在哪靠猜'");
    }

    [Fact]
    public void StorageService_is_the_single_choke_point()
    {
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Tools", "Services", "StorageService.cs"));

        src.Should().Contain("TaskRunScope.Current",
            "全仓 10+ 处写报告都走 GetFolder，只有在这里收口才不漏");
    }
}
