using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 资源仲裁（2026-11-21）：多人同时用时，"跑用例 / 部署同一台主机"必须互斥，
/// 而且第二个人要能立刻知道**是谁在占、占了多久**。
///
/// <para>钉住四条：① 互斥；② 同 owner 可重入；③ 释放只认租约 id（不能替别人释放）；
/// ④ TTL 是异常路径的兜底。</para>
/// </summary>
public class ResourceArbiterTests
{
    [Fact]
    public void 同一资源只有一个持有者()
    {
        var arbiter = new ResourceArbiter();

        arbiter.TryAcquire("test-exec", out var first, owner: "web-a").Should().BeTrue();
        arbiter.TryAcquire("test-exec", out var second, owner: "web-b").Should().BeFalse();

        first.Should().NotBeNull();
        second.Should().BeNull();

        var holder = arbiter.WhoHolds("test-exec");
        holder!.Owner.Should().Be("web-a", "第二个人必须知道是谁在占");
        holder.Describe().Should().Contain("web-a").And.Contain("test-exec");
    }

    [Fact]
    public void 同一owner可重入且要释放同样次数()
    {
        var arbiter = new ResourceArbiter();

        arbiter.TryAcquire("host:10.0.0.9", out var outer, owner: "web-a").Should().BeTrue();
        arbiter.TryAcquire("host:10.0.0.9", out var inner, owner: "web-a").Should().BeTrue("嵌套调用不能把自己锁死");

        arbiter.WhoHolds("host:10.0.0.9")!.Depth.Should().Be(2);

        inner!.Dispose();
        arbiter.WhoHolds("host:10.0.0.9").Should().NotBeNull("还有一层没释放");

        outer!.Dispose();
        arbiter.WhoHolds("host:10.0.0.9").Should().BeNull();
    }

    [Fact]
    public void 重复释放不会误删别人的占用()
    {
        var arbiter = new ResourceArbiter();

        arbiter.TryAcquire("test-exec", out var a, owner: "web-a").Should().BeTrue();
        a!.Dispose();
        a.Dispose();   // 再释放一次：应当无副作用

        arbiter.TryAcquire("test-exec", out var b, owner: "web-b").Should().BeTrue();
        a.Dispose();   // 旧的租约不能把新持有者的占用解掉

        arbiter.WhoHolds("test-exec")!.Owner.Should().Be("web-b");
        b!.Dispose();
    }

    [Fact]
    public void 到点自动失效()
    {
        var arbiter = new ResourceArbiter();

        arbiter.TryAcquire("test-exec", out _, owner: "web-a", ttl: TimeSpan.FromMilliseconds(80)).Should().BeTrue();
        arbiter.WhoHolds("test-exec").Should().NotBeNull();

        Thread.Sleep(160);

        arbiter.WhoHolds("test-exec").Should().BeNull("持有者异常退出时，TTL 是最后的兜底");
        arbiter.TryAcquire("test-exec", out var next, owner: "web-b").Should().BeTrue();
        next!.Dispose();
    }

    [Fact]
    public void 续期能延长占用()
    {
        var arbiter = new ResourceArbiter();

        arbiter.TryAcquire("deploy:/home/install", out var lease, owner: "web-a",
            ttl: TimeSpan.FromMilliseconds(150)).Should().BeTrue();
        lease!.Renew(TimeSpan.FromSeconds(5));

        Thread.Sleep(250);
        arbiter.WhoHolds("deploy:/home/install").Should().NotBeNull("续期之后不该被别人抢走");
        lease.Dispose();
    }

    [Fact]
    public void 按owner批量释放只清自己的()
    {
        var arbiter = new ResourceArbiter();
        arbiter.TryAcquire("test-exec", out _, owner: "web-a").Should().BeTrue();
        arbiter.TryAcquire("host:10.0.0.1", out _, owner: "web-a").Should().BeTrue();
        arbiter.TryAcquire("host:10.0.0.2", out _, owner: "web-b").Should().BeTrue();

        arbiter.Snapshot().Should().HaveCount(3);
        arbiter.ReleaseAll("web-a");

        arbiter.Snapshot().Select(h => h.Owner).Should().BeEquivalentTo(["web-b"]);
    }

    [Fact]
    public void 快照按资源名排序并带占用信息()
    {
        var arbiter = new ResourceArbiter();
        arbiter.TryAcquire("test-exec", out _, owner: "web-a", note: "连续运行全部用例集").Should().BeTrue();
        arbiter.TryAcquire("deploy:/home/install", out _, owner: "web-b").Should().BeTrue();

        var snapshot = arbiter.Snapshot();
        snapshot.Should().HaveCount(2);
        snapshot[0].Resource.Should().Be("deploy:/home/install");
        snapshot[0].Owner.Should().Be("web-b");
        snapshot[1].Note.Should().Be("连续运行全部用例集");
        snapshot[1].Describe().Should().Contain("连续运行全部用例集");
    }

    [Fact]
    public void 所有者默认是本机且作用域可嵌套恢复()
    {
        ResourceOwner.Current.Should().Be(ResourceOwner.Desktop, "没有作用域时代表本机操作者");

        using (ResourceOwner.Scope("web-a"))
        {
            ResourceOwner.Current.Should().Be("web-a");

            using (ResourceOwner.Scope("web-b"))
            {
                ResourceOwner.Current.Should().Be("web-b");
            }

            ResourceOwner.Current.Should().Be("web-a", "内层退出必须恢复外层，不能一路回到 default");
        }

        ResourceOwner.Current.Should().Be(ResourceOwner.Desktop);
    }

    [Fact]
    public void 没有占用者时不抛异常只给空()
    {
        var arbiter = new ResourceArbiter();
        arbiter.WhoHolds("nothing").Should().BeNull();
        arbiter.Snapshot().Should().BeEmpty();
        arbiter.TryAcquire("", out var lease).Should().BeFalse();
        lease.Should().BeNull();
    }

    [Fact]
    public void 拿不到时异常文案说清谁在占()
    {
        var arbiter = new ResourceArbiter();
        arbiter.TryAcquire("test-exec", out _, owner: "web-a", note: "回归").Should().BeTrue();

        var act = () => arbiter.Acquire("test-exec");
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*web-a*")
            .WithMessage("*test-exec*");
    }
}

/// <summary>
/// 接线断言（2026-11-21）：仲裁器本身好使，但如果三处入口没接上，
/// 多人并发时照样互相踩。这里用源码断言钉住"接上了"，防止后续重构悄悄摘掉。
/// </summary>
public class ResourceArbiterWiringTests
{
    private static string RepoRoot() => TestRepo.Root();

    private static string Read(params string[] parts)
    {
        var path = Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray());
        File.Exists(path).Should().BeTrue($"文件必须存在: {path}");
        return File.ReadAllText(path);
    }

    [Fact]
    public void 部署三入口都按主机加锁并释放()
    {
        var source = Read("src", "Tools", "Services", "HostDeployService.cs");

        // 部署 / 清理 / 回滚三条路径都必须占主机
        source.Split("TryAcquireHost(host,").Length.Should().BeGreaterThanOrEqualTo(3 + 1,
            "部署、清理、回滚三条路径都要占「这台主机」");
        source.Should().Contain("$\"host:{host.Ip}\"", "资源名要按主机区分，否则不同主机互相阻塞");
        source.Split("hostLease?.Dispose();").Length.Should().BeGreaterThanOrEqualTo(3 + 1,
            "三条路径的 finally 都要释放，否则异常一次就永久占着（TTL 才 30 分钟）");
        source.Should().Contain("WhoHolds(resource)", "占不到时要在该主机日志里写清是谁在占");
    }

    [Fact]
    public void 跑用例是独占资源()
    {
        var source = Read("src", "TestModule", "ViewModels", "TestRunViewModel.cs");

        source.Should().Contain("TryAcquire(\"test-exec\"", "跑用例必须占独占资源");
        source.Should().Contain("execLease?.Dispose()", "取消/异常路径也要释放（放在 finally 里）");
        source.Should().Contain("WhoHolds(\"test-exec\")", "拒绝启动时要说清占用者");
    }

    [Fact]
    public void 工具报错带上占用者()
    {
        var source = Read("src", "Agent", "Tools", "BuiltinTools.cs");
        source.Should().Contain("WhoHolds(\"test-exec\")",
            "「引擎正在运行中」必须能说出是谁在跑，否则模型会反复重试");
    }

    [Fact]
    public void 宿主提供资源视图并按会话释放()
    {
        var source = Read("src", "Agent", "Web", "AgentWebHost.cs");

        source.Should().Contain("/v1/resources", "多人用时必须能查到谁占着什么");
        source.Should().Contain("ResourceOwner.Scope(key)", "请求作用域要把 owner 立起来，否则仲裁器只知道 desktop");
        source.Should().Contain("ReleaseAll(normalized)", "删会话要释放它占的资源，否则后面的人一直等");
    }
}
