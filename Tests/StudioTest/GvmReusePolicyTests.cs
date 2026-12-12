using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// GVM 扫描的复用与清理判据（2026-11-19）。
///
/// <para><b>现场问题</b>：每次起扫都 <c>create_task</c>、目标只按**名字**匹配 ——
/// 名字换一次就多一份 target，跑几周任务表就有成百上千条，新建扫描开始排队。
/// 这里把这些判断钉死：按 hosts 集合复用 target、按 (target,config,scanner) 复用 task、
/// 只清理"终态且放了一会儿"的旧任务。</para>
/// </summary>
public class GvmReusePolicyTests
{
    private static GvmScanTarget Target(string id, string name, string hosts)
        => new() { Id = id, Name = name, Hosts = hosts };

    private static GvmScanTask Task(string id, string targetId, string configId,
        GvmTaskStatus status, DateTime createdAt, string scannerId = "scanner-1")
        => new()
        {
            Id = id,
            Name = "t-" + id,
            TargetId = targetId,
            ScanConfigId = configId,
            ScannerId = scannerId,
            Status = status,
            CreatedAt = createdAt,
        };

    // ── hosts 归一化与目标复用 ────────────────────────────────────────────

    [Theory]
    [InlineData("1.1.1.1, 2.2.2.2", "2.2.2.2,1.1.1.1")]
    [InlineData("1.1.1.1 , 2.2.2.2", "1.1.1.1,2.2.2.2")]
    [InlineData("1.1.1.1;2.2.2.2", "2.2.2.2 1.1.1.1")]
    public void NormalizeHosts_IsOrderAndSeparatorAgnostic(string a, string b)
    {
        GvmReusePolicy.NormalizeHosts(a).Should().Be(GvmReusePolicy.NormalizeHosts(b));
    }

    [Fact]
    public void FindTarget_MatchesByHosts_NotByName()
    {
        var targets = new[]
        {
            Target("t1", "Agent扫描目标_192.168.1.5", "192.168.1.5"),
            Target("t2", "别的名字", "10.0.0.0/24"),
        };

        // 名字完全不同，但 hosts 相同 ⇒ 必须复用（这就是重复建 target 的根因）
        GvmReusePolicy.FindTarget(targets, " 192.168.1.5 ")!.Id.Should().Be("t1");
    }

    [Fact]
    public void FindTarget_DoesNotReuseWiderRange()
    {
        // /24 目标"包含"单 IP —— 复用它会把单机扫描放大成整段扫描，比重复建目标危险
        var targets = new[] { Target("wide", "整段", "10.0.0.0/24") };

        GvmReusePolicy.FindTarget(targets, "10.0.0.5").Should().BeNull();
    }

    // ── 任务复用 ────────────────────────────────────────────────────────

    [Fact]
    public void FindReusableTask_PrefersRunningOne()
    {
        var now = DateTime.Now;
        var tasks = new[]
        {
            Task("old-done", "tg", "cfg", GvmTaskStatus.Done, now.AddHours(-5)),
            Task("running", "tg", "cfg", GvmTaskStatus.Running, now.AddHours(-1)),
        };

        // 已有同配置在跑 ⇒ 复用它，绝不再起第二个（那才是队列被占满的直接原因）
        var hit = GvmReusePolicy.FindReusableTask(tasks, "tg", "cfg", "scanner-1");
        hit!.Id.Should().Be("running");
        GvmReusePolicy.IsBusy(hit.Status).Should().BeTrue();
    }

    [Fact]
    public void FindReusableTask_FallsBackToLatestFinished()
    {
        var now = DateTime.Now;
        var tasks = new[]
        {
            Task("older", "tg", "cfg", GvmTaskStatus.Done, now.AddDays(-2)),
            Task("newer", "tg", "cfg", GvmTaskStatus.Done, now.AddHours(-2)),
            Task("other-config", "tg", "cfg2", GvmTaskStatus.Done, now.AddMinutes(-5)),
        };

        GvmReusePolicy.FindReusableTask(tasks, "tg", "cfg", "scanner-1")!.Id.Should().Be("newer");
    }

    [Fact]
    public void FindReusableTask_RequiresSameScannerAndTarget()
    {
        var now = DateTime.Now;
        var tasks = new[] { Task("x", "tg", "cfg", GvmTaskStatus.Done, now, scannerId: "another") };

        GvmReusePolicy.FindReusableTask(tasks, "tg", "cfg", "scanner-1").Should().BeNull();
        GvmReusePolicy.FindReusableTask(tasks, "other-target", "cfg", "another").Should().BeNull();
    }

    // ── 清理 ────────────────────────────────────────────────────────────

    [Fact]
    public void PickStaleTasks_KeepsRecentAndSkipsRunning()
    {
        var now = DateTime.Now;
        var tasks = new[]
        {
            Task("r", "tg", "cfg", GvmTaskStatus.Running, now.AddDays(-1)),   // 运行中：绝不能删
            Task("d1", "tg", "cfg", GvmTaskStatus.Done, now.AddDays(-1)),
            Task("d2", "tg", "cfg", GvmTaskStatus.Done, now.AddDays(-2)),
            Task("d3", "tg", "cfg", GvmTaskStatus.Done, now.AddDays(-3)),
        };

        var stale = GvmReusePolicy.PickStaleTasks(tasks, "tg", "cfg", keep: 1, now, TimeSpan.FromHours(1));

        stale.Select(t => t.Id).Should().BeEquivalentTo(["d2", "d3"]);
        stale.Should().NotContain(t => t.Id == "r");
    }

    [Fact]
    public void PickStaleTasks_SkipsJustFinished()
    {
        // 刚跑完的报告可能还没取走，删任务会连带删报告
        var now = DateTime.Now;
        var tasks = new[]
        {
            Task("fresh1", "tg", "cfg", GvmTaskStatus.Done, now.AddMinutes(-5)),
            Task("fresh2", "tg", "cfg", GvmTaskStatus.Done, now.AddMinutes(-10)),
        };

        GvmReusePolicy.PickStaleTasks(tasks, "tg", "cfg", keep: 0, now, TimeSpan.FromHours(1))
            .Should().BeEmpty();
    }

    [Fact]
    public void ScannerTool_ReusesInsteadOfCreatingEveryTime()
    {
        // 静态契约：起扫路径必须先找可复用任务、并有清理；否则又会退回"每次都新建"。
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Tools", "Services", "SecurityScanTools.cs"));

        code.Should().Contain("GvmReusePolicy.FindTarget");
        code.Should().Contain("GvmReusePolicy.FindReusableTask");
        code.Should().Contain("CleanupStaleTasksAsync");
        code.Should().Contain("reuseExisting");
    }
}
