using System;
using System.IO;
using System.Linq;
using Agent.Eval;
using Agent.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 回放题生成（2026-12-11，第 5 项）。
///
/// <para><b>要防的失效</b>：把不能重跑的记录变成题 —— 没题面的旧记录、成功的记录、
/// 没归因的记录。这些残题混进回放集会让人以为"验证过了"，实际跑的是空气。
/// 另一条是去重：一次任务失败三次不该变成三道相同的题。</para>
/// </summary>
public class ReplayCaseStoreTests : IDisposable
{
    private readonly string _path;

    public ReplayCaseStoreTests()
    {
        _path = Path.Combine(Path.GetTempPath(), "replay-cases-" + Guid.NewGuid().ToString("N") + ".json");
        ReplayCaseStore.PathOverride = _path;
    }

    public void Dispose()
    {
        ReplayCaseStore.PathOverride = null;
        try { File.Delete(_path); } catch { /* 清理失败不影响结论 */ }
    }

    private static DelegationLedger Ledger(params DelegationRecord[] records)
    {
        var ledger = new DelegationLedger(null);
        foreach (var r in records) ledger.Record(r);
        return ledger;
    }

    private static DelegationRecord Fail(string taskId, string brief, string cause = "brief", string? gap = null)
        => new()
        {
            Kind = "turn", TaskId = taskId, Verdict = "fail", State = "failed",
            Brief = brief, Cause = cause, Gap = gap, ChildKey = "test-executor",
        };

    [Fact]
    public void Generates_from_failed_records_with_brief()
    {
        var store = new ReplayCaseStore();
        var ledger = Ledger(Fail("task-1", "读 docs/design.md 的前 40 行，把标题带回来", "brief", "scope"));

        var added = store.GenerateFrom(ledger);
        added.Should().ContainSingle();
        added[0].Prompt.Should().Be("读 docs/design.md 的前 40 行，把标题带回来");
        added[0].Cause.Should().Be("brief");
        added[0].Gap.Should().Be("scope");
        added[0].Origin.Should().Contain("brief");
        added[0].Id.Should().StartWith("R-");
    }

    [Fact]
    public void Skips_success_no_cause_and_no_brief()
    {
        var store = new ReplayCaseStore();
        var ledger = Ledger(
            new DelegationRecord { TaskId = "ok", Verdict = "pass", Brief = "任务", Cause = "brief" },
            new DelegationRecord { TaskId = "no-cause", Verdict = "fail", Brief = "任务" },
            new DelegationRecord { TaskId = "old", Verdict = "fail", Cause = "env", Brief = "" },
            Fail("good", "有效题面"));

        var added = store.GenerateFrom(ledger);
        added.Should().ContainSingle().Which.TaskId.Should().Be("good",
            "成功/没归因/没题面的记录都不能变题 —— 残题比没题更有害");
    }

    [Fact]
    public void Deduplicates_by_task_id()
    {
        var store = new ReplayCaseStore();
        var ledger = Ledger(
            new DelegationRecord { TaskId = "same", Verdict = "fail", Cause = "env", Brief = "题面" },
            new DelegationRecord { TaskId = "same", Verdict = "fail", Cause = "env", Brief = "题面" });

        store.GenerateFrom(ledger).Should().ContainSingle();
        store.Load().Should().ContainSingle("返工的同一任务只留一道题");
    }

    [Fact]
    public void Force_overwrites_existing_case()
    {
        var store = new ReplayCaseStore();
        store.Save([new ReplayCase { Id = "R-old", TaskId = "t1", Prompt = "旧题面", Cause = "env" }]);

        var added = store.GenerateFrom(Ledger(Fail("t1", "新题面", "brief")), force: true);
        added.Should().ContainSingle();
        store.Load().Should().ContainSingle().Which.Prompt.Should().Be("新题面");
    }

    [Fact]
    public void Does_not_overwrite_without_force()
    {
        var store = new ReplayCaseStore();
        store.Save([new ReplayCase { Id = "R-old", TaskId = "t1", Prompt = "原题面", Cause = "env" }]);

        store.GenerateFrom(Ledger(Fail("t1", "新题面", "brief"))).Should().BeEmpty();
        store.Load().Single().Prompt.Should().Be("原题面");
    }

    [Fact]
    public void Id_is_stable_for_same_task()
    {
        var a = Fail("task-x", "题面");
        var b = Fail("task-x", "题面");
        var s1 = new ReplayCaseStore();
        ReplayCaseStore.PathOverride = _path + ".b";
        try
        {
            var s2 = new ReplayCaseStore();
            var id1 = s1.GenerateFrom(Ledger(a))[0].Id;
            var id2 = s2.GenerateFrom(Ledger(b), force: true)[0].Id;
            id1.Should().Be(id2, "同一任务每次生成同一题号，否则报告里的题号会乱跳");
        }
        finally
        {
            ReplayCaseStore.PathOverride = _path;
            try { File.Delete(_path + ".b"); } catch { }
        }
    }

    [Fact]
    public void Bad_file_loads_as_empty()
    {
        File.WriteAllText(_path, "{broken json");
        new ReplayCaseStore().Load().Should().BeEmpty("坏文件不该让评测起不来");
    }
}
