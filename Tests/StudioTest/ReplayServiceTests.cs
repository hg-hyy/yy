using System;
using System.IO;
using System.Threading.Tasks;
using Agent.Eval;
using Agent.Services;
using Core.Interfaces;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 回放服务（2026-12-11，第 5 项）：Core 接口 → Agent 实现 → 控制台命令的那一层。
///
/// <para><b>为什么测这层</b>：Core 不引用 Agent，控制台只能通过 IReplayService 拿到回放能力。
/// 如果这层的字符串输出丢了"原因/题号"，用户在 TUI 里就只能看到一句"通过 0/1"，
/// 等于又把失败藏起来了。</para>
/// </summary>
public class ReplayServiceTests : IDisposable
{
    private readonly string _replayPath;
    private readonly string _ledgerPath;
    private readonly string _oldOverride;

    public ReplayServiceTests()
    {
        _replayPath = Path.Combine(Path.GetTempPath(), "replay-svc-" + Guid.NewGuid().ToString("N") + ".json");
        _ledgerPath = Path.Combine(Path.GetTempPath(), "ledger-svc-" + Guid.NewGuid().ToString("N") + ".jsonl");
        _oldOverride = ReplayCaseStore.PathOverride ?? "";
        ReplayCaseStore.PathOverride = _replayPath;
    }

    public void Dispose()
    {
        ReplayCaseStore.PathOverride = string.IsNullOrEmpty(_oldOverride) ? null : _oldOverride;
        try { File.Delete(_replayPath); File.Delete(_ledgerPath); } catch { }
    }

    private void WriteLedger(params DelegationRecord[] records)
    {
        var ledger = new DelegationLedger(_ledgerPath);
        foreach (var r in records) ledger.Record(r);
    }

    [Fact]
    public void Generate_then_list_shows_cause_and_brief()
    {
        WriteLedger(new DelegationRecord
        {
            TaskId = "t1", Verdict = "fail", State = "failed",
            Cause = "brief", Gap = "scope", Brief = "读 docs/x.md 并报告标题",
        });
        var svc = new ReplayService(_ledgerPath);

        var gen = svc.Generate();
        gen.Should().Contain("新增 1 道");
        gen.Should().Contain("brief");

        var list = svc.List();
        list.Should().Contain("读 docs/x.md");
        list.Should().Contain("brief/scope");
    }

    [Fact]
    public async Task Run_with_no_cases_is_explicit()
    {
        var svc = new ReplayService(_ledgerPath);
        var text = await svc.RunAsync(() => null!);
        text.Should().Contain("暂无回放题");
    }

    [Fact]
    public async Task Run_by_unknown_id_says_so()
    {
        WriteLedger(new DelegationRecord
        {
            TaskId = "t1", Verdict = "fail", Cause = "env", Brief = "题面",
        });
        var svc = new ReplayService(_ledgerPath);
        svc.Generate();

        var text = await svc.RunAsync(() => null!, "R-nonexistent");
        text.Should().Contain("找不到回放题");
    }

    [Fact]
    public void Interface_points_to_agent_implementation()
    {
        // 钉住"接口在 Core、实现在 Agent"这条依赖方向 —— 改错方向会让 LogModule 编译不过。
        IReplayService svc = new ReplayService();
        svc.CasesPath.Should().EndWith("replay-cases.json");
    }
}
