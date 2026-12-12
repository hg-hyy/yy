using A2A;
using Agent.Services;
using FluentAssertions;
using Xunit;
using ProtoTask = A2A.AgentTask;
using ProtoTaskStatus = A2A.TaskStatus;

namespace StudioTest;

/// <summary>
/// A2A 任务的 SQLite 持久化（2026-12-01）。
///
/// <para>为什么要单独钉这一层：官方默认 <c>InMemoryTaskStore</c> 重启即丢，
/// 客户端拿着 taskId 来 <c>tasks/get</c> 只会得到 not found。落盘之后必须验证
/// **写进去的能原样读出来**（含 artifacts/状态），而不是"表里有行"。
/// </para>
/// </summary>
public class A2ATaskStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly string _db;

    public A2ATaskStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "a2a-store-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "a2a_tasks.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static ProtoTask MakeTask(string id, string contextId, A2A.TaskState state, string text = "")
    {
        var task = new ProtoTask
        {
            Id = id,
            ContextId = contextId,
            Status = new ProtoTaskStatus { State = state },
        };

        if (text.Length > 0)
        {
            // ★ SDK 的集合属性默认是 **null**（不是空集合）：直接 .Add 会 NRE。
            var artifact = new Artifact { ArtifactId = "reply", Name = "reply" };
            artifact.Parts ??= [];
            artifact.Parts.Add(Part.FromText(text));

            task.Artifacts ??= [];
            task.Artifacts.Add(artifact);
        }

        return task;
    }

    [Fact]
    public async Task SaveThenGet_RoundTripsEverything()
    {
        var store = new SqliteA2ATaskStore(_db, m => Console.WriteLine(m));

        await store.SaveTaskAsync("t1", MakeTask("t1", "c1", A2A.TaskState.Completed, "答案"), default);
        var read = await store.GetTaskAsync("t1", default);

        read.Should().NotBeNull();
        read!.Id.Should().Be("t1");
        read.ContextId.Should().Be("c1");
        read.Status.State.Should().Be(A2A.TaskState.Completed);
        read.Artifacts.Should().HaveCount(1);
        read.Artifacts[0].Parts[0].Text.Should().Be("答案");
    }

    [Fact]
    public async Task MissingTask_ReturnsNull()
    {
        var store = new SqliteA2ATaskStore(_db, m => Console.WriteLine(m));

        (await store.GetTaskAsync("nope", default)).Should().BeNull();
        (await store.GetTaskAsync("", default)).Should().BeNull();
    }

    [Fact]
    public async Task SaveTwice_UpdatesInPlace()
    {
        var store = new SqliteA2ATaskStore(_db, m => Console.WriteLine(m));

        await store.SaveTaskAsync("t1", MakeTask("t1", "c1", A2A.TaskState.Working), default);
        await store.SaveTaskAsync("t1", MakeTask("t1", "c1", A2A.TaskState.Completed, "最终答案"), default);

        var read = await store.GetTaskAsync("t1", default);
        read!.Status.State.Should().Be(A2A.TaskState.Completed, "同一 taskId 是更新不是新增");
        read.Artifacts![0].Parts[0].Text.Should().Be("最终答案");

        var list = await store.ListTasksAsync(new ListTasksRequest { ContextId = "c1" }, default);
        list.Tasks.Should().HaveCount(1, "不该出现两条");
    }

    [Fact]
    public async Task Delete_RemovesTask()
    {
        var store = new SqliteA2ATaskStore(_db, m => Console.WriteLine(m));
        await store.SaveTaskAsync("t1", MakeTask("t1", "c1", A2A.TaskState.Completed), default);

        await store.DeleteTaskAsync("t1", default);

        (await store.GetTaskAsync("t1", default)).Should().BeNull();
    }

    [Fact]
    public async Task List_FiltersByContext()
    {
        var store = new SqliteA2ATaskStore(_db, m => Console.WriteLine(m));
        await store.SaveTaskAsync("t1", MakeTask("t1", "c1", A2A.TaskState.Completed), default);
        await store.SaveTaskAsync("t2", MakeTask("t2", "c2", A2A.TaskState.Completed), default);

        var all = await store.ListTasksAsync(new ListTasksRequest(), default);
        all.Tasks.Should().HaveCount(2, "无过滤时两条都在（先确认写入本身没问题）");

        var onlyC1 = await store.ListTasksAsync(new ListTasksRequest { ContextId = "c1" }, default);

        onlyC1.Tasks.Should().HaveCount(1);
        onlyC1.Tasks[0].Id.Should().Be("t1");
    }

    [Fact]
    public async Task ReopeningTheFile_KeepsTasks()
    {
        // 这条对应真实场景：宿主重启后换一个 store 实例（同一文件）继续读
        var first = new SqliteA2ATaskStore(_db);
        await first.SaveTaskAsync("t1", MakeTask("t1", "c1", A2A.TaskState.Completed, "重启前"), default);

        var second = new SqliteA2ATaskStore(_db);
        var read = await second.GetTaskAsync("t1", default);

        read.Should().NotBeNull("落盘的全部意义就是这个");
        read!.Artifacts![0].Parts[0].Text.Should().Be("重启前");
    }
}
