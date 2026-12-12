using System.Linq;
using Agent.Services;
using Core.Interfaces;

namespace Agent.Eval;

/// <summary>
/// <see cref="IReplayService"/> 的实现（2026-12-11）。薄封装：把 ReplayCaseStore /
/// ReplayRunner 的结果转成给人看的文本，Core 不必认识这些类型。
/// </summary>
public sealed class ReplayService : IReplayService
{
    public string CasesPath => Agent.Eval.ReplayCaseStore.FilePath;

    /// <summary>可选：指定台账路径（测试/从别处导入时用）；null = 宿主共用台账。</summary>
    private readonly string? _ledgerPath;

    public ReplayService(string? ledgerPath = null) => _ledgerPath = ledgerPath;

    private DelegationLedger Ledger => _ledgerPath is null
        ? DelegationLedger.Shared
        : new DelegationLedger(_ledgerPath);

    public string Generate(string? ledgerPath = null)
    {
        var store = new ReplayCaseStore();
        var ledger = string.IsNullOrWhiteSpace(ledgerPath)
            ? Ledger : new DelegationLedger(ledgerPath);
        var added = store.GenerateFrom(ledger);

        return added.Count == 0
            ? $"没有新回放题可生成（台账里没有「失败 + 有原因 + 有完整题面」的新记录）。题库：{CasesPath}"
            : $"✓ 新增 {added.Count} 道回放题：\n" + string.Join("\n", added.Select(c =>
                $"  {c.Id} [{c.Cause}] {Trim(c.Prompt, 60)}"))
              + $"\n题库：{CasesPath}";
    }

    public string List()
    {
        var cases = new ReplayCaseStore().Load();
        if (cases.Count == 0)
            return $"暂无回放题。用 /replay gen 从台账失败记录生成。题库：{CasesPath}";

        var lines = cases.Select(c =>
            $"  {c.Id} [{c.Cause}{(c.Gap is null ? "" : "/" + c.Gap)}] "
            + $"{(c.Paused ? "[停跑] " : "")}{Trim(c.Prompt, 60)}");
        return $"回放题（{cases.Count} 道）：\n" + string.Join("\n", lines)
               + $"\n题库：{CasesPath}\n用法：/replay（跑全部）或 /replay <题号>（跑一道）";
    }

    public async Task<string> RunAsync(
        Func<IAgentService> agentProvider, string? idOrTaskId = null,
        CancellationToken cancellationToken = default)
    {
        var cases = new ReplayCaseStore().Load();
        if (cases.Count == 0) return "暂无回放题。用 /replay gen 从台账失败记录生成。";

        var selected = string.IsNullOrWhiteSpace(idOrTaskId)
            ? cases
            : cases.Where(c => c.Id.Equals(idOrTaskId!, StringComparison.OrdinalIgnoreCase)
                            || c.TaskId.Equals(idOrTaskId!, StringComparison.OrdinalIgnoreCase)).ToList();
        if (selected.Count == 0)
            return $"找不到回放题「{idOrTaskId}」。用 /replay list 看题号。";

        try
        {
            var runner = ReplayRunner.ForLive(agentProvider);
            var results = await runner.RunAsync(selected, cancellationToken).ConfigureAwait(false);
            return ReplayRunner.FormatReport(selected, results);
        }
        catch (OperationCanceledException)
        {
            return "回放已取消。";
        }
        catch (Exception ex)
        {
            return $"回放失败：{ex.Message}";
        }
    }

    private static string Trim(string s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}
