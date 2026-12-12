using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Helpers;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 跨源版本号（2026-12-02，审计 P1-2 的后半条）：**写回之前比 observedAt / version**。
///
/// <para>要证明四件事：</para>
/// <para>① 旧快照写回被拒，磁盘上保留别人那份（原来的行为是"最后写赢"，一个字都不报）；</para>
/// <para>② 字段级的推进（Mutate）遇到冲突时**重读重放**，两次写入都留下；</para>
/// <para>③ 启动恢复不再把**另一个活进程正在跑**的任务判成中断（否则模型会重做副作用）；</para>
/// <para>④ 老格式（没有 revision / owner）仍然能恢复，不会被这次改动锁死。</para>
///
/// <para>为什么用一个共享集合：这是**进程级静态存储**（RootOverride / ProcessAliveOverride），
/// 与 <c>TaskStateStoreTests</c> / <c>TaskToolsTests</c> 并行跑会互相改掉对方的临时根目录。</para>
/// </summary>
[Collection("TaskStateStore")]
public class TaskStateVersionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ts-taskver-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _taskId = "v-" + Guid.NewGuid().ToString("N")[..8];

    public TaskStateVersionTests() => TaskStateStore.RootOverride = _root;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        TaskStateStore.RootOverride = null;
        TaskStateStore.ProcessAliveOverride = null;
        TaskStateStore.BeforeMutateSaveForTests = null;
        TaskStateStore.ResetForTests();
    }

    // ── ① 旧快照写回被拒 ─────────────────────────────────────────────────────

    [Fact]
    public void StaleSnapshot_IsRejected_AndDiskKeepsTheNewerWrite()
    {
        TaskStateStore.Create(_taskId, "原始标题", "s1", "test", ["准备", "执行"]);

        // A：读到第 1 版（还没跑任何一步）
        var mine = TaskStateStore.Load(_taskId)!;

        // B：另一个进程（同一个数据根）推进了一步 —— 这是我们看不到的一次写入
        TaskStateStore.BeginStep(_taskId, "s1");

        // A 拿着旧快照整份写回：必须被拒，而不是把 B 的推进抹掉
        mine.Title = "A 改的标题";
        TaskStateStore.Save(mine).Should().BeFalse("我读的那份已经过期，写回去等于删掉别人刚做的推进");

        var onDisk = TaskStateStore.Load(_taskId)!;
        onDisk.Title.Should().Be("原始标题", "被拒的写回不能留下半份结果");
        onDisk.Steps[0].Status.Should().Be(TaskStepStatus.Running, "B 的推进必须还在");
    }

    [Fact]
    public void FreshSnapshot_WritesThrough_AndBumpsRevision()
    {
        TaskStateStore.Create(_taskId, "标题", "s1", "test", ["准备"]);
        var first = ReadJson(_taskId);
        first["revision"]!.GetValue<long>().Should().Be(1);
        first["observedAt"].Should().NotBeNull("落盘要带「这一版基于什么时候读到的那份写的」");

        var record = TaskStateStore.Load(_taskId)!;
        record.Title = "改过";
        TaskStateStore.Save(record).Should().BeTrue();

        ReadJson(_taskId)["revision"]!.GetValue<long>().Should().Be(2, "每成功写一次 +1");
        TaskStateStore.Load(_taskId)!.Title.Should().Be("改过");
    }

    [Fact]
    public void Create_OnExistingId_DoesNotOverwriteSomebodyElsesLedger()
    {
        TaskStateStore.Create(_taskId, "先来的", "s1", "test");

        var act = () => TaskStateStore.Create(_taskId, "后来的", "s2", "test");

        act.Should().Throw<InvalidOperationException>().WithMessage("*已经存在*");
        TaskStateStore.Load(_taskId)!.Title.Should().Be("先来的", "同名任务号不能悄悄顶掉别人的账");
    }

    // ── ② 字段级推进：冲突后重读重放 ─────────────────────────────────────────

    [Fact]
    public void Mutate_OnConflict_ReloadsAndReapplies_SoBothWritesSurvive()
    {
        TaskStateStore.Create(_taskId, "标题", "s1", "test", ["准备", "执行"]);

        var fired = 0;

        // 模拟"另一个进程在我改完、还没写回的那一刻写入"
        TaskStateStore.BeforeMutateSaveForTests = id =>
        {
            if (Interlocked.Exchange(ref fired, 1) == 1) return;
            BumpAsAnotherProcess(id, title: "另一个进程改的");
        };

        TaskStateStore.BeginStep(_taskId, "s2").Should().BeTrue("冲突之后要重读重放，而不是直接失败");

        var onDisk = TaskStateStore.Load(_taskId)!;
        onDisk.Title.Should().Be("另一个进程改的", "别人的写入不能被我的重试抹掉");
        onDisk.Steps[1].Status.Should().Be(TaskStepStatus.Running, "我的推进也要落下去");
        onDisk.Revision.Should().BeGreaterThan(2, "冲突 + 重试 = 三次落盘");
    }

    [Fact]
    public void Mutate_GivesUpAfterAttempts_WhenTheFileKeepsChanging()
    {
        TaskStateStore.Create(_taskId, "标题", "s1", "test", ["准备"]);

        // 每次要写之前都有人插一刀 ⇒ 永远对不上，放弃（返回 false，不去覆盖）
        TaskStateStore.BeforeMutateSaveForTests = id => BumpAsAnotherProcess(id, title: "一直在改");

        TaskStateStore.BeginStep(_taskId, "s1").Should().BeFalse(
            $"冲突重试上限是 {TaskStateStore.MaxMutateAttempts} 次，超过就别再写了");

        TaskStateStore.Load(_taskId)!.Title.Should().Be("一直在改");
    }

    // ── ③ 启动恢复不碰活进程的账 ────────────────────────────────────────────

    [Fact]
    public void Recover_DoesNotTouchTaskOwnedByAnotherLiveProcess()
    {
        StartRunningTask();

        // 把 owner 换成"另一个进程"，并声明它活着
        ClaimAsOtherProcess();
        TaskStateStore.ProcessAliveOverride = _ => true;

        TaskStateStore.RecoverInterrupted().Should().Be(0,
            "人家还在跑：标成 Interrupted 会让模型以为结果未知、把副作用重做一遍");
        TaskStateStore.Load(_taskId)!.Status.Should().Be(TaskRunStatus.Running);
    }

    [Fact]
    public void Recover_MarksTask_WhenItsOwnerIsGone()
    {
        StartRunningTask();
        ClaimAsOtherProcess();
        TaskStateStore.ProcessAliveOverride = _ => false;

        TaskStateStore.RecoverInterrupted().Should().Be(1);
        TaskStateStore.Load(_taskId)!.Status.Should().Be(TaskRunStatus.Interrupted);
    }

    [Fact]
    public void Recover_SkipsTask_WhenOwnerPidWasReusedByANewerProcess()
    {
        StartRunningTask();

        // pid 对得上、但那个进程**启动时间晚于**这份账的最后写入 ⇒ 只能是 pid 复用，真正的写者早没了
        TaskStateStore.ProcessAliveOverride = _ => true;
        WriteOwner(pid: ProcessIdentity.Current.Pid + 1, startedAt: DateTime.Now.AddHours(1));

        TaskStateStore.RecoverInterrupted().Should().Be(1, "启动时间晚于账面写入时间的进程不可能是写者");
    }

    [Fact]
    public void Recover_StillWorks_OnLegacyRecordsWithoutOwnerOrRevision()
    {
        WriteLegacyRecord();
        TaskStateStore.Load(_taskId)!.Owner.Should().BeNull();
        TaskStateStore.Load(_taskId)!.Revision.Should().Be(0, "老文件没有计数器");

        TaskStateStore.RecoverInterrupted().Should().Be(1, "不能因为升级就把上次崩在中间的任务永久卡在 Running");
        TaskStateStore.Load(_taskId)!.Status.Should().Be(TaskRunStatus.Interrupted);
    }

    // ── ④ 老格式写回：退化到时间戳 ──────────────────────────────────────────

    [Fact]
    public void LegacyRecord_SaveIsAccepted_WhenNobodyWroteAfterWeReadIt()
    {
        WriteLegacyRecord();

        var record = TaskStateStore.Load(_taskId)!;
        record.Title = "升级后第一次写";

        TaskStateStore.Save(record).Should().BeTrue("磁盘那一版写于我读之前 ⇒ 可以写");
        TaskStateStore.Load(_taskId)!.Title.Should().Be("升级后第一次写");
        ReadJson(_taskId)["revision"]!.GetValue<long>().Should().Be(1, "从 0 起步也要立起计数器");
    }

    [Fact]
    public void LegacyRecord_SaveIsRejected_WhenDiskChangedAfterWeReadIt()
    {
        WriteLegacyRecord();
        var record = TaskStateStore.Load(_taskId)!;

        // 把磁盘那份的 updatedAt 推到"我读之后"（等价于别人在我读完后写了一次，且没写 revision）
        var node = ReadJson(_taskId);
        node["updatedAt"] = DateTime.Now.AddMinutes(1);
        File.WriteAllText(TaskStateStore.PathFor(_taskId), node.ToJsonString());

        record.Title = "我改的";
        TaskStateStore.Save(record).Should().BeFalse("时间戳晚于我读到的时间 ⇒ 中间有人写过");
        TaskStateStore.Load(_taskId)!.Title.Should().NotBe("我改的");
    }

    // ── 工具 ────────────────────────────────────────────────────────────────

    private void StartRunningTask()
    {
        TaskStateStore.Create(_taskId, "长任务", "s1", "test", ["准备", "执行"]);
        TaskStateStore.BeginStep(_taskId, "s2");
    }

    private void ClaimAsOtherProcess()
        => WriteOwner(pid: ProcessIdentity.Current.Pid + 1, startedAt: DateTime.Now.AddMinutes(-5));

    private void WriteOwner(int pid, DateTime startedAt)
    {
        var node = ReadJson(_taskId);
        node["owner"] = new JsonObject
        {
            ["pid"] = pid,
            ["startedAt"] = startedAt,
        };
        File.WriteAllText(TaskStateStore.PathFor(_taskId), node.ToJsonString());
    }

    /// <summary>模拟另一个进程的写入：**不经过** store 的 CAS，直接改盘上的 JSON 并 +1 版本。</summary>
    private void BumpAsAnotherProcess(string taskId, string title)
    {
        var node = ReadJson(taskId);
        node["revision"] = node["revision"]!.GetValue<long>() + 1;
        node["title"] = title;
        node["updatedAt"] = DateTime.Now;
        File.WriteAllText(TaskStateStore.PathFor(taskId), node.ToJsonString());
    }

    private JsonObject ReadJson(string taskId)
        => JsonNode.Parse(File.ReadAllText(TaskStateStore.PathFor(taskId)))!.AsObject();

    /// <summary>2026-12-02 之前的落盘形态：只有 schema 版本，没有 revision / observedAt / owner。</summary>
    private void WriteLegacyRecord()
    {
        var id = _taskId;
        var now = DateTime.Now.ToString("O");
        var json = $$"""
        {
          "version": 1,
          "id": "{{id}}",
          "title": "老版本写的任务",
          "kind": "test",
          "sessionId": "s1",
          "status": "Running",
          "createdAt": "{{now}}",
          "updatedAt": "{{now}}",
          "steps": [
            { "id": "s1", "title": "准备", "status": "Running", "attempts": 1, "artifacts": [] }
          ]
        }
        """;

        Directory.CreateDirectory(_root);
        File.WriteAllText(TaskStateStore.PathFor(id), json);
    }
}

/// <summary>版本比对的纯规则（不碰磁盘）：错一条就是"静默丢更新"或"永远写不进去"。</summary>
public class VersionStampTests
{
    private static readonly DateTime T0 = new(2026, 12, 2, 8, 0, 0, DateTimeKind.Local);

    [Fact]
    public void BothSidesHaveRevision_CounterIsAuthoritative()
    {
        VersionedFile.Accepts(new VersionStamp(3, T0), new VersionStamp(3, T0.AddMinutes(9)), exists: true)
            .Should().BeTrue("计数器相等就是同一版，时间戳差多久都不重要");

        VersionedFile.Accepts(new VersionStamp(4, T0), new VersionStamp(3, T0.AddMinutes(9)), exists: true)
            .Should().BeFalse("别人已经写到第 4 版");
    }

    [Fact]
    public void NoRevisionAnywhere_FallsBackToTimestamp()
    {
        VersionedFile.Accepts(new VersionStamp(0, T0), new VersionStamp(0, T0.AddSeconds(1)), exists: true)
            .Should().BeTrue("磁盘那一版写于我读到之前");

        VersionedFile.Accepts(new VersionStamp(0, T0.AddSeconds(5)), new VersionStamp(0, T0), exists: true)
            .Should().BeFalse("磁盘那一版写于我读到之后 ⇒ 中间有人写过");
    }

    [Fact]
    public void UnknownBaseline_FailsClosed()
    {
        VersionedFile.Accepts(new VersionStamp(0, T0), VersionStamp.None, exists: true)
            .Should().BeFalse("连「什么时候读的」都不知道就别写");
    }

    [Fact]
    public void CreateOnlyWritesWhenNothingIsThere()
    {
        VersionedFile.Accepts(VersionStamp.None, new VersionStamp(0, T0), exists: false).Should().BeTrue();
        VersionedFile.Accepts(VersionStamp.None, new VersionStamp(2, T0), exists: false).Should().BeFalse(
            "我读到过第 2 版，现在文件没了 ⇒ 那是被删了，不是让我重建");
    }
}

/// <summary>
/// 进程判活：这条只在"另一个进程"的场景里用得上，而它答错的代价是**把活人当死人**
/// （把人家正在跑的任务判成中断，模型随后把副作用重做一遍）。所以至少钉住
/// "自己一定活着"与"不存在的 pid 一定死了"这两头。
/// </summary>
public class ProcessIdentityTests
{
    [Fact]
    public void CurrentProcessIsAlive()
        => ProcessIdentity.IsAlive(ProcessIdentity.Current).Should().BeTrue("自己的 pid 说死了，后面所有判断都不用信了");

    [Fact]
    public void UnknownPidIsNotAlive()
        => ProcessIdentity.IsAlive(new ProcessIdentity(int.MaxValue - 1, DateTime.Now)).Should().BeFalse();

    [Fact]
    public void NullOrZeroPidIsNotAlive()
    {
        ProcessIdentity.IsAlive(null).Should().BeFalse();
        ProcessIdentity.IsAlive(new ProcessIdentity(0, DateTime.Now)).Should().BeFalse();
    }

    [Fact]
    public void SamePidWithDifferentStartTime_IsConsideredGone()
        => ProcessIdentity.IsAlive(new ProcessIdentity(ProcessIdentity.Current.Pid, DateTime.Now.AddYears(-1)))
            .Should().BeFalse("同一个 pid 但是另一个进程（pid 复用）⇒ 原来那个写者已经没了");
}

/// <summary>CAS 写盘本身：并发只许一个人成功，坏文件不许被覆盖。</summary>
public class VersionedFileTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ts-vf-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _path;

    public VersionedFileTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "doc.json");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class Doc : IVersionedDocument
    {
        public long Revision { get; set; }
        public DateTime? ObservedAt { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
        public string Text { get; set; } = "";
    }

    [Fact]
    public void TwoConcurrentCreates_OnlyOneWins()
    {
        var outcomes = new WriteOutcome[2];

        Parallel.For(0, 2, i =>
            outcomes[i] = VersionedFile.Write(_path, new Doc { Text = "w" + i }, VersionStamp.None, Json));

        outcomes.Count(o => o == WriteOutcome.Written).Should().Be(1, "同时新建同一份文件只许一个成功");
        outcomes.Count(o => o == WriteOutcome.Conflict).Should().Be(1);
    }

    [Fact]
    public void CorruptFile_IsNotOverwritten()
    {
        File.WriteAllText(_path, "{ 半截 JSON");

        VersionedFile.Write(_path, new Doc { Text = "新内容" }, new VersionStamp(1, DateTime.Now), Json)
            .Should().Be(WriteOutcome.Conflict, "读不懂就说明可能是更新格式或别人正在写，不能猜着覆盖");

        File.ReadAllText(_path).Should().Be("{ 半截 JSON");
    }

    [Fact]
    public void DeletedFile_ReportsMissing()
    {
        VersionedFile.Write(_path, new Doc { Text = "第一次" }, VersionStamp.None, Json)
            .Should().Be(WriteOutcome.Written);

        File.Delete(_path);

        VersionedFile.Write(_path, new Doc { Text = "第二次" }, new VersionStamp(1, DateTime.Now), Json)
            .Should().Be(WriteOutcome.Missing, "我读到过的文件没了 ⇒ 被删了，不重建");
        File.Exists(_path).Should().BeFalse();
    }

    [Fact]
    public void SuccessfulWrite_BumpsRevisionAndRecordsObservedAt()
    {
        var observedAt = DateTime.Now.AddSeconds(-30);
        var doc = new Doc { Text = "第一版" };

        VersionedFile.Write(_path, doc, new VersionStamp(0, observedAt), Json).Should().Be(WriteOutcome.Written);

        var onDisk = VersionedFile.TryRead<Doc>(_path, Json)!;
        onDisk.Revision.Should().Be(1);
        doc.ObservedAt.Should().BeNull("observedAt 由调用方按自己的语义填，helper 不改它");
    }
}
