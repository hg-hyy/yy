// ─────────────────────────────────────────────────────────────────────────────
// ReadOnlyCallCacheTests —— 只读工具同参短路（2026-11-15）
//
// 这套测试守的是"别把缓存做成陷阱"：
//   ① 只读白名单之外绝不缓存（写工具重放会改两次世界）；
//   ② 参数只差空白也要算"同一条"（否则模型换个缩进就绕开）；
//   ③ 失败结果不许入缓存（超时/网络错误必须能重试）；
//   ④ 任何写操作之后整表失效（刚写完再读，参数一样但内容变了）。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class ReadOnlyCallCacheTests : IDisposable
{
    public ReadOnlyCallCacheTests() => ReadOnlyCallCache.ResetForTests();
    public void Dispose() => ReadOnlyCallCache.ResetForTests();

    [Theory]
    [InlineData("ReadFile", true)]
    [InlineData("ListDirectory", true)]
    [InlineData("SosSearchContent", true)]
    [InlineData("RunShellCommand", false)]
    [InlineData("RunPythonSandbox", false)]
    [InlineData("CreateFile", false)]
    [InlineData("GetExecutionStatus", false)]
    [InlineData("GetCurrentView", false)]
    public void IsCacheable_OnlyCoversReadOnlyTools(string tool, bool expected)
    {
        // GetExecutionStatus 必须在"不可缓存"里：它本来就是用来观察变化的
        ReadOnlyCallCache.IsCacheable(tool).Should().Be(expected);
    }

    [Fact]
    public void TryHit_ReturnsStubWithLocator_AfterRemember()
    {
        ReadOnlyCallCache.Remember("ReadFile", "{\"path\":\"a.txt\"}", 8123, @"C:\logs\tool\a.txt");

        ReadOnlyCallCache.TryHit("ReadFile", "{\"path\":\"a.txt\"}", out var stub).Should().BeTrue();

        stub.Should().Contain("未重新执行", "要让模型知道这条没跑，不是没结果");
        stub.Should().Contain("结果没有变化");
        stub.Should().Contain(@"C:\logs\tool\a.txt", "不给 locator 它还是会换个目录重跑");
    }

    [Fact]
    public void TryHit_WithoutLocator_TellsModelToChangeArgs()
    {
        ReadOnlyCallCache.Remember("ListDirectory", "{\"category\":\"TestCases\"}", 500, null);

        ReadOnlyCallCache.TryHit("ListDirectory", "{\"category\":\"TestCases\"}", out var stub).Should().BeTrue();
        stub.Should().Contain("换参数重新取");
        stub.Should().NotContain("全文在");
    }

    [Fact]
    public void TryHit_NormalizesWhitespace()
    {
        ReadOnlyCallCache.Remember("ReadFile", "{ \"path\" : \"a.txt\" }", 100, null);

        ReadOnlyCallCache.TryHit("ReadFile", "{\"path\":\"a.txt\"}", out _)
            .Should().BeTrue("只差空白必须算同一条，否则模型换个缩进就绕开");
    }

    [Fact]
    public void TryHit_Misses_OnDifferentArgs()
    {
        ReadOnlyCallCache.Remember("ReadFile", "{\"path\":\"a.txt\"}", 100, null);

        ReadOnlyCallCache.TryHit("ReadFile", "{\"path\":\"b.txt\"}", out _).Should().BeFalse();
    }

    [Fact]
    public void TryHit_Misses_AfterClear()
    {
        ReadOnlyCallCache.Remember("ReadFile", "{\"path\":\"a.txt\"}", 100, null);
        ReadOnlyCallCache.Clear();

        ReadOnlyCallCache.TryHit("ReadFile", "{\"path\":\"a.txt\"}", out _)
            .Should().BeFalse("写操作之后旧结果可能整体过期");
    }

    [Fact]
    public void TryHit_Misses_AfterTtlExpires()
    {
        ReadOnlyCallCache.SetTtlForTests(1);
        ReadOnlyCallCache.Remember("ReadFile", "{\"path\":\"a.txt\"}", 100, null);

        Thread.Sleep(1200);

        ReadOnlyCallCache.TryHit("ReadFile", "{\"path\":\"a.txt\"}", out _).Should().BeFalse();
    }

    [Fact]
    public void TryHit_IgnoresNonCacheableTools()
    {
        ReadOnlyCallCache.Remember("RunShellCommand", "{\"cmd\":\"dir\"}", 100, null);

        ReadOnlyCallCache.TryHit("RunShellCommand", "{\"cmd\":\"dir\"}", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("错误：目录不存在", true)]
    [InlineData("执行超时（60 秒）", true)]
    [InlineData("[TOOL_OUTCOME_UNKNOWN] 状态未知", true)]
    [InlineData("- 登录测试 (3 条)", false)]
    [InlineData("文件内容：失败重试逻辑说明", false)]
    public void LooksLikeFailure_DistinguishesErrorsFromContent(string text, bool expected)
    {
        ReadOnlyCallCache.LooksLikeFailure(text).Should().Be(expected);
    }

    [Fact]
    public void Hits_CounterIncrements()
    {
        ReadOnlyCallCache.Remember("ReadFile", "x", 10, null);
        ReadOnlyCallCache.TryHit("ReadFile", "x", out _);
        ReadOnlyCallCache.TryHit("ReadFile", "x", out _);

        ReadOnlyCallCache.Hits.Should().Be(2, "排障时要能知道短路生效了几次");
    }

    [Theory]
    [InlineData("RunShellCommand", true)]
    [InlineData("RunPythonSandbox", true)]
    [InlineData("CreateFile", true)]
    [InlineData("RunSelectedTestCases", true)]
    [InlineData("TodoWrite", false)]
    [InlineData("AppendWorkingMemory", false)]
    [InlineData("ReadFile", false)]
    public void IsMutating_OnlyCoversWorldChangingTools(string tool, bool expected)
    {
        ReadOnlyCallCache.IsMutating(tool).Should().Be(expected);
    }

    [Fact]
    public void TodoWriteBetweenReads_DoesNotWipeCache()
    {
        // 实测的交替形态：读 → 写待办 → 再读。如果写待办也清表，短路就永远不生效。
        ReadOnlyCallCache.Remember("ReadFile", "{\"path\":\"a.txt\"}", 100, null);

        if (ReadOnlyCallCache.IsMutating("TodoWrite")) ReadOnlyCallCache.Clear();

        ReadOnlyCallCache.TryHit("ReadFile", "{\"path\":\"a.txt\"}", out _)
            .Should().BeTrue("TodoWrite 不碰磁盘，不该让读缓存失效");
    }

    // ═══════════════════════════════════════════════════════════════════════
    // ⑤ LRU 记账（2026-11-16 三次深挖）
    //
    // 旧实现 `Remember` 无条件 Enqueue：同一个 key 被重复记 N 次（TTL 过期后重跑、
    // 同一轮里被反复调用——这在真实工具循环里很常见）就往队列里堆 N 份，而 Map 只有一条：
    //   ① 队列无界增长（回收条件看的是 Map.Count > MaxEntries，永远不触发）；
    //   ② 淘汰拿"过期的重复 key"去 Map.Remove，删掉的却是刚写进去的新鲜条目。
    // 修法后 Map / Order / Nodes 三个容器必须**严格同长**——这条就是本节的硬不变量。
    // ═══════════════════════════════════════════════════════════════════════

    [Fact]
    public void Remember_SameKeyRepeated_DoesNotDuplicateQueueEntries()
    {
        var args = "{\"path\":\"same.txt\"}";

        for (int i = 0; i < 50; i++)
            ReadOnlyCallCache.Remember("ReadFile", args, 100 + i, null);

        ReadOnlyCallCache.EntryCount.Should().Be(1);
        ReadOnlyCallCache.OrderCount.Should().Be(ReadOnlyCallCache.EntryCount,
            "队列里堆重复 key = 无界内存增长 + 淘汰误删新鲜条目");

        // 最新一次的内容要生效（Chars / Locator 都是最新的）
        ReadOnlyCallCache.TryHit("ReadFile", args, out var stub).Should().BeTrue();
        stub.Should().Contain("149", "Char 数应取最后一次 Remember 的值（100 + 49）");
    }

    [Fact]
    public void Remember_DistinctKeys_AreBoundedByMaxEntries()
    {
        for (int i = 0; i < ReadOnlyCallCache.MaxEntries + 20; i++)
            ReadOnlyCallCache.Remember("ReadFile", $"{{\"path\":\"f{i}.txt\"}}", 10, null);

        ReadOnlyCallCache.EntryCount.Should().Be(ReadOnlyCallCache.MaxEntries, "超过上限必须淘汰最久不用的");
        ReadOnlyCallCache.OrderCount.Should().Be(ReadOnlyCallCache.EntryCount);
    }

    [Fact]
    public void Lru_EvictsLeastRecentlyUsed_NotTheFreshlyRefreshedOne()
    {
        var keys = Enumerable.Range(0, ReadOnlyCallCache.MaxEntries)
            .Select(i => $"{{\"path\":\"f{i}.txt\"}}")
            .ToList();
        foreach (var k in keys) ReadOnlyCallCache.Remember("ReadFile", k, 10, null);

        // 刷新最旧的一条（keys[0]）—— 旧实现会因重复入队把它"记两次"，
        // 随后一次淘汰就能把它刚刷新的条目误删
        ReadOnlyCallCache.Remember("ReadFile", keys[0], 10, null);

        ReadOnlyCallCache.Remember("ReadFile", "{\"path\":\"new.txt\"}", 10, null);

        ReadOnlyCallCache.TryHit("ReadFile", keys[0], out _).Should().BeTrue(
            "刚被刷新的条目不该被淘汰");
        ReadOnlyCallCache.TryHit("ReadFile", keys[1], out _).Should().BeFalse(
            "被淘汰的应该是最久没用的那一条");
        ReadOnlyCallCache.TryHit("ReadFile", keys[2], out _).Should().BeTrue(
            "其余条目不受影响");
        ReadOnlyCallCache.OrderCount.Should().Be(ReadOnlyCallCache.EntryCount);
    }

    [Fact]
    public void TryHit_RefreshesRecency_Too()
    {
        var keys = Enumerable.Range(0, ReadOnlyCallCache.MaxEntries)
            .Select(i => $"{{\"path\":\"f{i}.txt\"}}")
            .ToList();
        foreach (var k in keys) ReadOnlyCallCache.Remember("ReadFile", k, 10, null);

        // 命中 = 使用 ⇒ 也要续期（否则"刚读过"的条目反而先被淘汰）
        ReadOnlyCallCache.TryHit("ReadFile", keys[0], out _).Should().BeTrue();
        ReadOnlyCallCache.Remember("ReadFile", "{\"path\":\"new.txt\"}", 10, null);

        ReadOnlyCallCache.TryHit("ReadFile", keys[0], out _).Should().BeTrue(
            "命中过的条目必须被续期");
        ReadOnlyCallCache.TryHit("ReadFile", keys[1], out _).Should().BeFalse(
            "被淘汰的是最久没用的");
        ReadOnlyCallCache.OrderCount.Should().Be(ReadOnlyCallCache.EntryCount);
    }
}
