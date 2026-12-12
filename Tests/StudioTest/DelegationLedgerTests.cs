using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Agent.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 派发台账（2026-12-11，借鉴 rstack agent-lead 的台账口径）。
///
/// <para><b>为什么值得测</b>：这张表要回答「契约质量在变好吗」。判据错一条就会得出
/// 错误的通过率，进而误导"要不要继续收敛契约"的决策 —— 尤其是把取消算成失败
/// （主动停掉不是它做错了）、把补记当新派发（凭空多一次）这两条。</para>
/// </summary>
public class DelegationLedgerTests
{
    private static DelegationRecord Turn(
        string taskId, string verdict, double sec = 1.0,
        string child = "test-executor", string state = "succeeded",
        string? cause = null, DateTimeOffset? at = null) => new()
    {
        Kind = "turn",
        TaskId = taskId,
        ChildKey = child,
        ChildName = child,
        Verdict = verdict,
        State = state,
        Seconds = sec,
        Cause = cause,
        At = at ?? DateTimeOffset.Now,
    };

    // ── 内存模式（纯逻辑） ────────────────────────────────────

    [Fact]
    public void Record_roundtrips()
    {
        var ledger = new DelegationLedger(null);
        ledger.Record(Turn("t1", "pass", sec: 2.5));

        var all = ledger.Read();
        all.Should().ContainSingle();
        all[0].TaskId.Should().Be("t1");
        all[0].Verdict.Should().Be("pass");
        all[0].Seconds.Should().Be(2.5);
    }

    [Fact]
    public void Note_overwrites_cause_and_gap()
    {
        var ledger = new DelegationLedger(null);
        ledger.Record(Turn("t1", "fail"));
        ledger.Note("t1", cause: "brief", gap: "scope");

        var r = ledger.Read().Should().ContainSingle().Subject;
        r.Cause.Should().Be("brief");
        r.Gap.Should().Be("scope");
    }

    [Fact]
    public void Note_without_matching_turn_creates_nothing()
    {
        var ledger = new DelegationLedger(null);
        ledger.Note("ghost", cause: "env");

        ledger.Read().Should().BeEmpty("补记不能凭空造出一次派发");
        ledger.Stats().Total.Should().Be(0);
    }

    [Fact]
    public void Note_with_neither_cause_nor_gap_is_noop()
    {
        var ledger = new DelegationLedger(null);
        ledger.Record(Turn("t1", "pass"));
        ledger.Note("t1");

        ledger.Read().Should().ContainSingle().Which.Cause.Should().BeNull();
    }

    [Fact]
    public void Stats_counts_pass_fail_unknown()
    {
        var ledger = new DelegationLedger(null);
        ledger.Record(Turn("a", "pass"));
        ledger.Record(Turn("b", "pass"));
        ledger.Record(Turn("c", "fail"));
        ledger.Record(Turn("d", "unknown"));

        var s = ledger.Stats();
        s.Total.Should().Be(4);
        s.Pass.Should().Be(2);
        s.Fail.Should().Be(1);
        s.Unknown.Should().Be(1);
    }

    [Fact]
    public void PassRate_excludes_unknown()
    {
        var ledger = new DelegationLedger(null);
        ledger.Record(Turn("a", "pass"));
        ledger.Record(Turn("b", "fail"));
        ledger.Record(Turn("c", "unknown"));

        ledger.Stats().PassRate.Should().Be(0.5,
            "取消/超时不参与通过率 —— 混进去会把质量算低");
    }

    [Fact]
    public void PassRate_with_no_verdict_is_zero_not_nan()
    {
        var ledger = new DelegationLedger(null);
        ledger.Record(Turn("c", "unknown"));

        ledger.Stats().PassRate.Should().Be(0, "没有有效判定就报 0，别除零");
    }

    [Fact]
    public void Stats_groups_by_child_and_cause()
    {
        var ledger = new DelegationLedger(null);
        ledger.Record(Turn("a", "fail", cause: "brief"));
        ledger.Record(Turn("b", "fail", cause: "brief", child: "explorer"));
        ledger.Record(Turn("c", "fail", cause: "env"));

        var s = ledger.Stats();
        s.ByChild["test-executor"].Should().Be(2);
        s.ByChild["explorer"].Should().Be(1);
        s.ByCause["brief"].Should().Be(2);
        s.ByCause["env"].Should().Be(1);
    }

    [Fact]
    public void Stats_since_filters_by_time()
    {
        var ledger = new DelegationLedger(null);
        var now = DateTimeOffset.Now;
        ledger.Record(Turn("old", "pass", at: now.AddDays(-10)));
        ledger.Record(Turn("new", "pass", at: now.AddDays(-1)));

        var s = ledger.Stats(now.AddDays(-5));
        s.Total.Should().Be(1, "只看 since 之后的");
    }

    [Fact]
    public void Read_take_returns_the_latest()
    {
        var ledger = new DelegationLedger(null);
        for (var i = 0; i < 5; i++) ledger.Record(Turn($"t{i}", "pass"));

        var last = ledger.Read(2);
        last.Should().HaveCount(2);
        last[0].TaskId.Should().Be("t3");
        last[1].TaskId.Should().Be("t4");
    }

    // ── 文件模式（真写盘，验证持久化与容错） ──────────────────

    private static string NewLedgerPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "delegation-ledger-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "ledger.jsonl");
    }

    [Fact]
    public void Records_survive_reopen()
    {
        var path = NewLedgerPath();
        try
        {
            new DelegationLedger(path).Record(Turn("p", "pass"));
            new DelegationLedger(path).Note("p", cause: "env");

            var reopened = new DelegationLedger(path);
            var r = reopened.Read().Should().ContainSingle().Subject;
            r.TaskId.Should().Be("p");
            r.Cause.Should().Be("env", "补记跨实例也要合并回来");
        }
        finally
        {
            if (File.Exists(path)) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void Malformed_line_does_not_kill_the_ledger()
    {
        var path = NewLedgerPath();
        try
        {
            File.WriteAllText(path,
                "{not json}" + Environment.NewLine
                + JsonSerializer.Serialize(Turn("ok", "pass")) + Environment.NewLine
                + "{\"kind\":\"turn\"," + Environment.NewLine);   // 半行

            var ledger = new DelegationLedger(path);
            ledger.Read().Should().ContainSingle().Which.TaskId.Should().Be("ok",
                "坏行跳过：一本账里坏一行不该让统计全废");
        }
        finally
        {
            if (File.Exists(path)) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }
}
