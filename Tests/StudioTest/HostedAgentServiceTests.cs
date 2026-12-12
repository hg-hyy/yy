using Agent.Services;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// Agent 实例登记表（2026-11-21）。
///
/// <para>钉住三件"多人/多前端共用"必须成立的事：</para>
/// <list type="number">
/// <item>同一个 key 只建一次实例（否则每轮请求都会重建 Agent、丢历史）；</item>
/// <item>不同 key 完全隔离（否则 A 的插话/历史会串到 B）；</item>
/// <item>构造失败不能留下"坏占位"（否则这个 key 永久不可用）。</item>
/// </list>
/// </summary>
// ★ 2026-12-04：本类是**时序**测试（等构造起来 / 等释放完成），且用了 SpinWait 忙等。
//   并行全量下线程池饥饿会让这些等待随机超时（单跑全绿）。独占运行见 HostedAgentTimingCollection。
[Collection("HostedAgentTiming")]
public class HostedAgentServiceTests
{
    [Fact]
    public void 同key只构造一次()
    {
        var hosted = new HostedAgentService();
        var built = 0;

        var a = hosted.GetOrCreate("web-1", () => { built++; return new FakeAgent(); });
        var b = hosted.GetOrCreate("web-1", () => { built++; return new FakeAgent(); });

        built.Should().Be(1);
        a.Should().BeSameAs(b);
    }

    [Fact]
    public void 不同key完全隔离()
    {
        var hosted = new HostedAgentService();

        var a = hosted.GetOrCreate("desktop", () => new FakeAgent());
        var b = hosted.GetOrCreate("web-1", () => new FakeAgent());

        a.Should().NotBeSameAs(b);
        hosted.Keys.Should().BeEquivalentTo(["desktop", "web-1"]);
    }

    [Fact]
    public void TryGet不触发构造()
    {
        var hosted = new HostedAgentService();
        var built = 0;

        hosted.TryGet("web-1", out var agent).Should().BeFalse();
        built.Should().Be(0);

        var created = hosted.GetOrCreate("web-1", () => { built++; return new FakeAgent(); });
        hosted.TryGet("web-1", out var again).Should().BeTrue();
        again.Should().BeSameAs(created);
    }

    [Fact]
    public void key大小写不敏感()
    {
        var hosted = new HostedAgentService();
        var a = hosted.GetOrCreate("Web-1", () => new FakeAgent());
        var b = hosted.GetOrCreate("web-1", () => new FakeAgent());

        a.Should().BeSameAs(b);
        hosted.Keys.Should().ContainSingle();
    }

    [Fact]
    public void 构造失败后可重试()
    {
        var hosted = new HostedAgentService();

        var act = () => hosted.GetOrCreate("web-1", () => throw new InvalidOperationException("模型配置缺失"));
        act.Should().Throw<InvalidOperationException>();

        // 不能留下坏占位：重试要能成功
        var ok = hosted.GetOrCreate("web-1", () => new FakeAgent());
        ok.Should().NotBeNull();
        hosted.Keys.Should().Contain("web-1");
    }

    [Fact]
    public void Remove移除并释放()
    {
        var hosted = new HostedAgentService();
        var agent = new FakeAgent();
        hosted.GetOrCreate("web-1", () => agent);

        hosted.Remove("web-1").Should().BeTrue();
        hosted.Keys.Should().BeEmpty();
        agent.Disposed.Should().BeTrue();
    }

    [Fact]
    public void 空key被拒绝()
    {
        var hosted = new HostedAgentService();
        var act = () => hosted.GetOrCreate("  ", () => new FakeAgent());
        act.Should().Throw<ArgumentException>();
    }

    // ── Replace：切模型/切工具是"换实例"，不是"取回旧实例"（2026-11-21）──────────

    [Fact]
    public void Replace换掉实例并释放旧的()
    {
        var hosted = new HostedAgentService();
        var oldAgent = new FakeAgent();
        var newAgent = new FakeAgent();

        hosted.GetOrCreate("wpf-panel", () => oldAgent);
        var replaced = hosted.Replace("wpf-panel", () => newAgent);

        replaced.Should().BeSameAs(newAgent, "切模型后必须拿到新实例，否则就是\"切了没生效\"");
        oldAgent.Disposed.Should().BeTrue("被顶掉的实例必须释放，否则切一次模型漏一个 AgentService");
        hosted.Keys.Should().ContainSingle();
    }

    [Fact]
    public void Replace在流式输出中推迟释放旧实例()
    {
        var hosted = new HostedAgentService();
        var oldAgent = new FakeAgent();

        hosted.GetOrCreate("wpf-panel", () => oldAgent);
        hosted.Replace("wpf-panel", () => new FakeAgent(), releaseOld: false);

        oldAgent.Disposed.Should().BeFalse("在途请求还引用着旧实例，释放会打断流式输出");

        // ★ 2026-11-29(P2-33)：下一次 Replace **不再无条件释放** —— 那一轮可能还在跑。
        hosted.Replace("wpf-panel", () => new FakeAgent());
        oldAgent.Disposed.Should().BeFalse("宽限期内不释放，等这一轮真的收尾");

        // 真正的释放点：该会话这一轮结束（SetActive false）
        hosted.SetActive("wpf-panel", false);
        oldAgent.Disposed.Should().BeTrue("这一轮收尾了，推迟的旧实例必须回收，否则会一直被占着");
    }

    [Fact]
    public void 超过宽限期后由下一次操作补释放()
    {
        var hosted = new HostedAgentService { PendingReleaseGrace = TimeSpan.Zero };
        var oldAgent = new FakeAgent();

        hosted.GetOrCreate("wpf-panel", () => oldAgent);
        hosted.Replace("wpf-panel", () => new FakeAgent(), releaseOld: false);
        oldAgent.Disposed.Should().BeFalse();

        // 宽限期为 0 ⇒ 下一次 Replace 就能回收（不会"永远挂在队列里"）
        hosted.Replace("wpf-panel", () => new FakeAgent());
        oldAgent.Disposed.Should().BeTrue();
    }

    [Fact]
    public void 异步可释放的实例也会被释放()
    {
        var hosted = new HostedAgentService();
        var agent = new FakeAsyncAgent();
        hosted.GetOrCreate("web-1", () => agent);

        hosted.Remove("web-1").Should().BeTrue();

        // AgentService 是 IAsyncDisposable（不是 IDisposable）：只判 IDisposable 会全部漏掉
        SpinWait.SpinUntil(() => agent.Disposed, TimeSpan.FromSeconds(3))
            .Should().BeTrue("IAsyncDisposable 的实例也必须真的被释放");
    }

    // ── 容量与淘汰（2026-11-22，30 人级共用）──────────────────────────
    // 病灶：实例原先只增不减（只有显式 Remove / 重启才释放）。30 人每天开几个新会话，
    // 实例线性增长，每个都带 chatClient/工具表 ⇒ 最终 OOM。

    [Fact]
    public void 超过上限时淘汰最久未用的实例()
    {
        var hosted = new HostedAgentService { MaxSessions = 2 };
        var first = new FakeAgent();

        hosted.GetOrCreate("k1", () => first);
        Thread.Sleep(20);                       // 拉开时间戳，否则排序在毫秒精度下不稳定
        hosted.GetOrCreate("k2", () => new FakeAgent());
        hosted.GetOrCreate("k3", () => new FakeAgent());

        hosted.Count.Should().Be(2);
        hosted.Keys.Should().NotContain("k1", "k1 最久没被访问");
        SpinWait.SpinUntil(() => first.Disposed, TimeSpan.FromSeconds(3))
            .Should().BeTrue("淘汰必须真的释放实例，否则只是从字典里消失");
    }

    [Fact]
    public void 正在执行一轮的实例不会被淘汰()
    {
        var hosted = new HostedAgentService { MaxSessions = 1 };

        hosted.GetOrCreate("k1", () => new FakeAgent());
        // 跑用例/部署可能持续几十分钟不返回；只按最后访问时间淘汰会把在途任务直接掐断
        hosted.SetActive("k1", true);

        hosted.GetOrCreate("k2", () => new FakeAgent());

        hosted.Keys.Should().Contain("k1", "active 的实例必须被跳过，宁可临时超上限");
        hosted.Count.Should().Be(2);
    }

    [Fact]
    public void 没有超过上限时不淘汰()
    {
        var hosted = new HostedAgentService { MaxSessions = 5 };

        for (var i = 1; i <= 3; i++) hosted.GetOrCreate($"k{i}", () => new FakeAgent());

        hosted.Count.Should().Be(3);
        hosted.Keys.Should().BeEquivalentTo(["k1", "k2", "k3"]);
    }

    [Fact]
    public void SetActive_对未知key静默忽略()
    {
        var hosted = new HostedAgentService();

        var act = () => hosted.SetActive("nope", true);

        act.Should().NotThrow("Web 层在 finally 里复位，此时实例可能已被淘汰");
    }

    [Fact]
    public void 淘汰时通知清理钩子()
    {
        var hosted = new HostedAgentService { MaxSessions = 1 };
        var evicted = new List<string>();
        hosted.OnEvicted = key => evicted.Add(key);

        hosted.GetOrCreate("k1", () => new FakeAgent());
        Thread.Sleep(20);
        hosted.GetOrCreate("k2", () => new FakeAgent());

        // Web 层靠这个钩子清用量计数；不清的话 /v1/usage 会一直列着已不存在的会话
        evicted.Should().Contain("k1");
    }

    private sealed class FakeAsyncAgent : FakeAgentBase, IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private class FakeAgentBase : IAgentService
    {
        // 用量统计（/v1/usage）读这两个值；测试里可直接设，验证按会话累加
        public long LastPromptTokens { get; set; }
        public long LastCompletionTokens { get; set; }
        public Task<string> SendAsync(string text, CancellationToken ct = default,
            ToolApprovalMode toolApprovalMode = ToolApprovalMode.Default,
            IReadOnlyList<string>? imagePaths = null,
            Action<AgentRunOutcome>? onCompleted = null,
            IReadOnlyList<Microsoft.Extensions.AI.AIContent>? contents = null) => Task.FromResult("ok");

        public Task SendStreamingAsync(string text, Action<string> onChunk,
            ToolApprovalMode toolApprovalMode = ToolApprovalMode.Default,
            CancellationToken ct = default, Action<string>? onReasoning = null,
            IReadOnlyList<string>? imagePaths = null,
            Action<AgentRunOutcome>? onCompleted = null,
            Action<AgentToolCallTrace>? onToolCall = null,
            IReadOnlyList<Microsoft.Extensions.AI.AIContent>? contents = null) => Task.CompletedTask;

        public bool Steer(string text) => false;
        public void ResetSession() { }
        public Task<string> ExportSessionAsync() => Task.FromResult("{}");
        public Task ImportSessionAsync(string json) => Task.CompletedTask;
        public Task<List<ChatItem>> LoadHistoryAsync(string sessionDbKey) => Task.FromResult(new List<ChatItem>());
        public string? CurrentSessionDbKey => null;
        public Task DeleteHistoryAsync(string sessionDbKey, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> TruncateHistoryAfterAsync(DateTimeOffset boundary, CancellationToken ct = default)
            => Task.FromResult(0);
        public Task<int> CloneHistoryToAsync(string targetDbKey, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    // ── P1-7 / P1-14（2026-11-29 审计修复）────────────────────────────────

    [Fact]
    public async Task 构造中的实例不被LRU淘汰()
    {
        // MaxSessions=1：A 构造中时 B 触发 Trim，若 Trim 淘汰"未构造完成"的 A，
        // A 最终被返回却已不在登记表（失联、绕过 active/DisposeAll）。
        var hosted = new HostedAgentService { MaxSessions = 1 };
        using var gate = new ManualResetEventSlim(false);
        var aStarted = new ManualResetEventSlim(false);

        var aTask = Task.Run(() => hosted.GetOrCreate("A", () =>
        {
            aStarted.Set();
            gate.Wait(TimeSpan.FromSeconds(5));   // 卡住构造，模拟"正在构造"
            return new FakeAgent();
        }));

        // ★ 2026-12-04：等待放宽到 15s（原 5s）。
        //   并行全量（2800+ 条 + 多个后台 Task）时线程池会短暂饥饿，5s 偶尔等不到
        //   "构造线程已经起来"这个信号 —— 那是调度延迟，不是"没进入构造"。
        //   与 AlertEngineTests（3s→15s）同一处置：时序断言的上限按最坏负载给。
        aStarted.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue("A 应已进入构造");

        // B 的请求触发 Trim（此时 A 尚未构造完成）
        var b = hosted.GetOrCreate("B", () => new FakeAgent());
        b.Should().NotBeNull();

        gate.Set();
        var a = await aTask;

        a.Should().NotBeNull();
        hosted.Keys.Should().Contain("A",
            "★ 构造中的实例不能被 Trim 摘掉，否则调用方拿到的是已失联实例");
    }

    [Fact]
    public void IsActive反映SetActive状态()
    {
        var hosted = new HostedAgentService();
        hosted.GetOrCreate("k", () => new FakeAgent());

        hosted.IsActive("k").Should().BeFalse("未置 active 时视为空闲");
        hosted.SetActive("k", true);
        hosted.IsActive("k").Should().BeTrue("删除会话前要能查到它在跑");
        hosted.SetActive("k", false);
        hosted.IsActive("k").Should().BeFalse();
        hosted.IsActive("不存在").Should().BeFalse();
    }

    private sealed class FakeAgent : FakeAgentBase, IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
