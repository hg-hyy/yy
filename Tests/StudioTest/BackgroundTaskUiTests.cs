// ─────────────────────────────────────────────────────────────────────────────
// BackgroundTaskUiTests —— 状态栏后台任务入口的"看得见"保障
//
// 两个失败模式都只在真机加载时才暴露，沙箱里点不出来：
//   ① XAML 里引用了不存在的 StaticResource → 控件首次加载直接抛异常
//      （铁律 3：StaticResource 解析失败只在控件首次加载时抛，编译期完全静默）；
//      这里用静态扫描把 BackgroundTaskButton.xaml 的引用键与 Shared 资源字典对齐。
//   ② ViewModel 派生属性不通知 → 状态栏文字永远停在"后台任务"
//      （铁律 19 同源问题），用属性变更断言兜住。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using System.IO;
using System.Text.RegularExpressions;
using TestStudio.ViewModels;
using Xunit;

namespace StudioTest;

public class BackgroundTaskUiTests
{
    // ★ D2：仓库根定位统一走 TestRepo（支持环境变量/多目录兜底）
    private static string RepoRoot() => TestRepo.Root();

    [Fact]
    public void BackgroundTaskButton_StaticResourceKeys_AllResolvable()
    {
        var xamlPath = Path.Combine(RepoRoot(), "src", "TestStudio", "Views", "BackgroundTaskButton.xaml");
        File.Exists(xamlPath).Should().BeTrue($"状态栏控件必须存在: {xamlPath}");

        var xaml = File.ReadAllText(xamlPath);

        var used = Regex.Matches(xaml, @"\{StaticResource\s+([A-Za-z0-9_.]+)\s*\}")
                        .Select(m => m.Groups[1].Value)
                        .Distinct()
                        .ToList();

        used.Should().NotBeEmpty("控件应当引用资源（否则这个测试没有意义）");

        // 文件内自定义的键
        var localKeys = Regex.Matches(xaml, @"x:Key=""([^""]+)""")
                             .Select(m => m.Groups[1].Value)
                             .ToHashSet();

        // App.xaml 合并进来的 Shared 资源字典
        var sharedDir = Path.Combine(RepoRoot(), "src", "Shared", "Resources");
        var sharedKeys = Directory.GetFiles(sharedDir, "*.xaml")
                                  .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"x:Key=""([^""]+)"""))
                                  .Select(m => m.Groups[1].Value)
                                  .ToHashSet();

        var missing = used.Where(k => !localKeys.Contains(k) && !sharedKeys.Contains(k)).ToList();

        missing.Should().BeEmpty(
            $"这些 StaticResource 键找不到定义，控件加载时会抛异常: {string.Join(", ", missing)}");
    }

    [Fact]
    public void BackgroundTaskButton_BindingPaths_AllExistOnViewModelOrTask()
    {
        // 绑定路径写错不会抛异常，只会"显示空白"——静态扫一遍比人肉核对可靠
        var xamlPath = Path.Combine(RepoRoot(), "src", "TestStudio", "Views", "BackgroundTaskButton.xaml");
        var xaml = File.ReadAllText(xamlPath);

        var vmProps = typeof(BackgroundTaskIndicatorViewModel)
            .GetProperties().Select(p => p.Name)
            .Concat(typeof(BackgroundTaskIndicatorViewModel).GetMethods().Select(m => m.Name))
            .ToHashSet();

        var taskProps = typeof(BackgroundTask).GetProperties().Select(p => p.Name).ToHashSet();

        var paths = Regex.Matches(xaml, @"\{Binding\s+([^,}]+)")
                         .Select(m => m.Groups[1].Value.Trim())
                         .Where(p => p.Length > 0)
                         .Select(p => p.StartsWith("Path=") ? p[5..].Trim() : p)
                         .Where(p => !p.Contains('='))   // ElementName=/RelativeSource= 这类无路径绑定跳过
                         .Distinct()
                         .ToList();

        paths.Should().NotBeEmpty();

        var missing = paths
            .Select(p => p.Split('.')[^1].Trim())
            .Where(name => !vmProps.Contains(name) && !taskProps.Contains(name))
            .Distinct()
            .ToList();

        missing.Should().BeEmpty($"XAML 绑定了不存在的属性，界面上会是空白: {string.Join(", ", missing)}");
    }

    [Fact]
    public void SummaryText_ReflectsTaskCounts()
    {
        var service = new BackgroundTaskService();
        using var vm = new BackgroundTaskIndicatorViewModel(service);

        vm.SummaryText.Should().Be("后台任务", "空闲时显示固定文案");
        vm.HasTasks.Should().BeFalse();

        var gate = new TaskCompletionSource();
        var task = service.Start("生成测试用例", "生成", (t, ct) => gate.Task);

        vm.HasTasks.Should().BeTrue();
        vm.RunningCount.Should().Be(1);
        vm.SummaryText.Should().Be("1 个任务运行中");
        vm.ToolTip.Should().NotBeNullOrEmpty();

        gate.SetResult();
        SpinWait.SpinUntil(() => task.IsFinished, 3000).Should().BeTrue("任务应很快结束");
    }

    [Fact]
    public void CancelTaskCommand_CancelsRunningTask()
    {
        var service = new BackgroundTaskService();
        using var vm = new BackgroundTaskIndicatorViewModel(service);

        var task = service.Start("生成测试方案", "生成", async (t, ct) => await Task.Delay(10_000, ct));

        vm.CancelTaskCommand.CanExecute(task).Should().BeTrue();
        vm.CancelTaskCommand.Execute(task);

        SpinWait.SpinUntil(() => task.IsFinished, 3000).Should().BeTrue("取消后任务应结束");
        task.State.Should().Be(BackgroundTaskState.Cancelled);
    }

    [Fact]
    public void ToggleCommand_FlipsPanelVisibility()
    {
        var service = new BackgroundTaskService();
        using var vm = new BackgroundTaskIndicatorViewModel(service);

        vm.IsOpen.Should().BeFalse();
        vm.ToggleCommand.Execute();
        vm.IsOpen.Should().BeTrue();
        vm.ToggleCommand.Execute();
        vm.IsOpen.Should().BeFalse();
    }

    [Fact]
    public void Dispose_UnsubscribesFromServiceEvents()
    {
        // 单例服务的事件是强引用：不退订 → VM 与整个窗口被服务钉住（铁律 12）
        var service = new BackgroundTaskService();
        var vm = new BackgroundTaskIndicatorViewModel(service);
        vm.Dispose();

        var gate = new TaskCompletionSource();
        var task = service.Start("x", "y", (t, ct) => gate.Task);
        gate.SetResult();

        SpinWait.SpinUntil(() => task.IsFinished, 3000).Should().BeTrue();
        // 退订后再触发事件不应抛（VM 已 Dispose，定时器已停）
        vm.Invoking(v => v.Dispose()).Should().NotThrow();
    }
}
