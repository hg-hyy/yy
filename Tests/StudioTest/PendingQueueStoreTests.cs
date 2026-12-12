using System.IO;
using System.Text.Json;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// durable inbox（2026-11-29）：待发送队列按会话落盘。
///
/// <para>要证明的是"重启/切会话不丢用户排的队"，以及三条取舍真的成立：
/// 空队列删文件、坏文件返回空而不抛、会话之间互不污染。</para>
///
/// <para>★ 2026-12-02 追加"跨进程增量"一组：队列从"整份快照"改成"按条目增删 + 版本信封"，
/// 因为桌面端与 Web 宿主共用数据根时，后写的整份覆盖会把对方刚排的条目静默抹掉。</para>
/// </summary>
[Collection("AppDataRoot")]
public class PendingQueueStoreTests
{
    [Fact]
    public void SaveThenLoad_RoundTripsInOrder()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            var items = new[]
            {
                new PendingMessage("1", "第一条", false, DateTimeOffset.Now),
                new PendingMessage("2", "第二条（通知）", true, DateTimeOffset.Now),
            };

            PendingQueueStore.Save("sess-a", items);
            var loaded = PendingQueueStore.Load("sess-a");

            loaded.Should().HaveCount(2);
            loaded[0].Text.Should().Be("第一条");
            loaded[1].IsNotice.Should().BeTrue("通知与用户消息要能区分，否则恢复后会被当成用户说的话");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void EmptyQueue_DeletesTheFile()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            PendingQueueStore.Save("sess-b", [new PendingMessage("1", "x", false, DateTimeOffset.Now)]);
            Directory.EnumerateFiles(PendingQueueStore.DirectoryOf(), "*.json").Should().ContainSingle();

            PendingQueueStore.Save("sess-b", []);

            Directory.EnumerateFiles(PendingQueueStore.DirectoryOf(), "*.json").Should().BeEmpty(
                "空队列留一个 [] 会让\"哪些会话还在排队\"没法一眼看出来");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void CorruptFile_ReturnsEmpty_AndNeverThrows()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            PendingQueueStore.Save("sess-c", [new PendingMessage("1", "x", false, DateTimeOffset.Now)]);
            var file = Directory.EnumerateFiles(PendingQueueStore.DirectoryOf(), "*.json").Single();
            File.WriteAllText(file, "{ 这不是合法 JSON");

            var loaded = PendingQueueStore.Load("sess-c");

            loaded.Should().BeEmpty("读坏最多\"这次没恢复\"，不能把聊天面板的构造炸掉");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void Sessions_AreIsolated()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            PendingQueueStore.Save("sess-x", [new PendingMessage("1", "给 X 的", false, DateTimeOffset.Now)]);
            PendingQueueStore.Save("sess-y", [new PendingMessage("2", "给 Y 的", false, DateTimeOffset.Now)]);

            PendingQueueStore.Load("sess-x").Single().Text.Should().Be("给 X 的");
            PendingQueueStore.Load("sess-y").Single().Text.Should().Be("给 Y 的");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void Clear_RemovesOnlyThatSession()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            PendingQueueStore.Save("sess-p", [new PendingMessage("1", "p", false, DateTimeOffset.Now)]);
            PendingQueueStore.Save("sess-q", [new PendingMessage("2", "q", false, DateTimeOffset.Now)]);

            PendingQueueStore.Clear("sess-p");

            PendingQueueStore.Load("sess-p").Should().BeEmpty();
            PendingQueueStore.Load("sess-q").Should().ContainSingle();
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    // ── ★ 2026-12-02：跨进程增量（读-改-写整段在文件锁里） ──────────────────────

    [Fact]
    public void Load_LegacyBareArray_StillReads()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            // 老版本写的是裸数组（没有 revision 信封）
            var path = Path.Combine(PendingQueueStore.DirectoryOf(), "sess-legacy.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new[]
            {
                new PendingMessage("a", "第一条", false, DateTimeOffset.Now),
                new PendingMessage("b", "第二条（通知）", true, DateTimeOffset.Now),
            }));

            var loaded = PendingQueueStore.Load("sess-legacy");

            loaded.Should().HaveCount(2, "升级后不能读不出老文件——那等于把用户排的队全删了");
            loaded[1].IsNotice.Should().BeTrue();
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void Sync_KeepsItemsAddedByAnotherProcess()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            // 本进程：读到一个空队列（已知集合＝空）
            PendingQueueStore.Load("sess-multi").Should().BeEmpty();

            // 另一个进程（同一数据根）排了一条 —— 这是本进程看不到的一次写入
            WriteAsOtherProcess(root, "sess-multi", revision: 3,
                new PendingMessage("other", "别人排的", false, DateTimeOffset.Now));

            // 本进程把自己的那条同步进去：不能因为"我的列表里没有它"就把它删掉
            PendingQueueStore.Sync("sess-multi",
                [new PendingMessage("mine", "我排的", false, DateTimeOffset.Now)]);

            PendingQueueStore.Load("sess-multi").Select(m => m.Id)
                .Should().BeEquivalentTo(["other", "mine"],
                    "整份覆盖会把别人刚排的条目抹掉，用户只会以为自己没排上");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void Sync_RemovesOnlyIdsThisProcessHasSeen()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            WriteAsOtherProcess(root, "sess-rm", revision: 1,
                new PendingMessage("a", "我见过的", false, DateTimeOffset.Now));
            PendingQueueStore.Load("sess-rm").Select(m => m.Id).Should().Equal("a");

            // 之后另一个进程又加了 b（本进程没见过）
            WriteAsOtherProcess(root, "sess-rm", revision: 2,
                new PendingMessage("a", "我见过的", false, DateTimeOffset.Now),
                new PendingMessage("b", "我没见过的", false, DateTimeOffset.Now));

            // 用户在界面上把 a 删了（内存队列变空）⇒ 只该删 a
            PendingQueueStore.Sync("sess-rm", []);

            PendingQueueStore.Load("sess-rm").Select(m => m.Id).Should().Equal(["b"],
                "b 是别的进程刚排的，本进程从没见过，不能跟着一起删");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void Sync_IsIdempotent_ForSameIds()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            PendingMessage[] mine = [new("a", "一条", false, DateTimeOffset.Now)];
            PendingQueueStore.Sync("sess-idem", mine);
            PendingQueueStore.Sync("sess-idem", mine);
            PendingQueueStore.Sync("sess-idem", mine);

            PendingQueueStore.Load("sess-idem").Should().ContainSingle(
                "同一条消息重复同步不能长出多条（否则每切一次会话队列就翻倍）");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void Append_IsIdempotent_AndBumpsRevision()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            var item = new PendingMessage("a", "一条", false, DateTimeOffset.Now);
            PendingQueueStore.Append("sess-rev", item).Should().BeTrue();
            PendingQueueStore.Append("sess-rev", item).Should().BeTrue();

            PendingQueueStore.Load("sess-rev").Should().ContainSingle();

            var json = ReadJson(root, "sess-rev");
            json.TryGetProperty("revision", out var rev).Should().BeTrue("落盘要带版本信封");
            rev.GetInt64().Should().BeGreaterThan(0);
            json.TryGetProperty("observedAt", out _).Should().BeTrue("要能看出这一版基于什么时候读到的那份");
            json.TryGetProperty("updatedAt", out _).Should().BeTrue();
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void ConcurrentAppends_DoNotLoseEntries()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            const int n = 24;
            Parallel.For(0, n, i => PendingQueueStore.Append("sess-par",
                new PendingMessage("m" + i, "第 " + i + " 条", false, DateTimeOffset.Now)));

            PendingQueueStore.Load("sess-par").Should().HaveCount(n,
                "读-改-写整段必须在文件锁里；两个写者各自读到 r3 都写 r4 会静默丢条目");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void CorruptFile_NextWriteRecovers()
    {
        var root = NewRoot();
        var original = DataRoot.Override;
        try
        {
            DataRoot.Override = root;

            PendingQueueStore.Save("sess-bad", [new PendingMessage("a", "x", false, DateTimeOffset.Now)]);
            var file = Directory.EnumerateFiles(PendingQueueStore.DirectoryOf(), "*.json").Single();
            File.WriteAllText(file, "{ 这不是合法 JSON");

            PendingQueueStore.Load("sess-bad").Should().BeEmpty();

            PendingQueueStore.Append("sess-bad",
                new PendingMessage("b", "坏文件之后写的", false, DateTimeOffset.Now)).Should().BeTrue();

            PendingQueueStore.Load("sess-bad").Select(m => m.Id).Should().Equal(["b"],
                "下一次写要把它换成合法内容，否则这个会话的队列永远恢复不了");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    /// <summary>模拟"另一个进程"直接写盘（绕过本进程的已知集合）。</summary>
    private static void WriteAsOtherProcess(string root, string session, long revision, params PendingMessage[] items)
    {
        var path = Path.Combine(root, "pending-queue", session + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            revision,
            observedAt = DateTime.Now,
            updatedAt = DateTime.Now,
            items,
        }));
    }

    private static JsonElement ReadJson(string root, string session)
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "pending-queue", session + ".json")))
            .RootElement.Clone();

    private static string NewRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-inbox-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}
