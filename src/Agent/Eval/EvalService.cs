using System.IO;
using Core.Interfaces;

namespace Agent.Eval;

/// <summary>
/// <see cref="IEvalService"/> 的实现：加载 <c>eval/cases</c> → 用 <see cref="LiveEvalExecutor"/>
/// 跑真实 Agent → 用 <see cref="EvalDigestText"/> 压成几行（2026-12-02）。
///
/// <para><b>为什么单独一层而不是直接在控制台里写</b>：控制台模块不引用 Agent（依赖方向），
/// 而"跑评测"要 EvalRunner / LiveEvalExecutor / 用例模型三样东西。这一层是**唯一**知道
/// 它们怎么拼的地方；控制台只知道"给个 Agent，回我一段话"。</para>
///
/// <para><b>每条只跑 1 次</b>：控制台是交互场景，重复次数（稳定性）交给门禁/离线跑。
/// 想复现抖动就多敲几次 <c>/eval</c>。</para>
/// </summary>
public sealed class EvalService : IEvalService
{
    /// <summary>
    /// 判定器工厂（2026-12-09）。为什么是委托而不是直接依赖 <c>IAgentFactory</c>：
    /// 判定器的创建方法只在**具体** AgentFactory 上（返回类型 <see cref="IAgentMetricJudge"/>
    /// 属于 Agent 层，不能进 Core 的接口），而 <c>EvalService</c> 拿到的只是 Core 的
    /// <c>IAgentFactory</c>。把"怎么造"留给组合根（App.xaml.cs），这里只要一个"能造出来"的入口。
    ///
    /// <para>建不出来（工厂未初始化 / 没有可用模型）不报错：判定类指标退回
    /// <c>NeedsJudge</c>，指纹里记 <c>none</c> —— "没判定器"和"判定器给了 0 分"必须能分辨。</para>
    /// </summary>
    private readonly Func<IAgentMetricJudge?>? _judgeFactory;

    public EvalService(Func<IAgentMetricJudge?>? judgeFactory = null) => _judgeFactory = judgeFactory;

    public string CasesDirectory => EvalCasePaths.Resolve();

    public bool HasCases
    {
        get
        {
            try
            {
                var dir = CasesDirectory;
                return Directory.Exists(dir)
                       && Directory.EnumerateFiles(dir, "*.json").Any();
            }
            catch
            {
                return false;
            }
        }
    }

    public async Task<string> RunAsync(Func<IAgentService> agentProvider, string? caseFilter,
        CancellationToken cancellationToken = default)
    {
        if (agentProvider is null) return "评测失败：没有可用的 Agent 实例。";

        List<EvalCase> cases;
        try
        {
            var dir = CasesDirectory;
            if (!Directory.Exists(dir)) return EvalCasePaths.Hint;

            cases = EvalCaseLoader.LoadDirectory(dir);
            if (cases.Count == 0) return $"{dir} 里没有可用的评测用例（格式见 eval/cases/core.json）。";
        }
        catch (Exception ex)
        {
            return $"读取评测用例失败：{ex.Message}（目录：{CasesDirectory}）";
        }

        if (!string.IsNullOrWhiteSpace(caseFilter))
        {
            var wanted = caseFilter!.Trim();
            var hit = cases.Where(c => string.Equals(c.Id, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hit.Count == 0)
                hit = cases.Where(c => c.Id.StartsWith(wanted, StringComparison.OrdinalIgnoreCase)).ToList();

            if (hit.Count == 0)
                return $"没有匹配的用例「{wanted}」。可用：{string.Join("、", cases.Take(12).Select(c => c.Id))}";

            cases = hit;
        }

        try
        {
            var runner = new EvalRunner(LiveEvalExecutor.Create(agentProvider));

            // ★★★ 2026-12-04（P2-19a）：环境指纹必须进判据。
            //   换 judge / 换被测模型 / 改一行 system prompt 都会让分数变；
            //   指纹不带这些，就会出现"尺子换了却被读成产品退化"。
            //   探测来源：PromptCacheMeter（P2-15 的产出，最近一次 system 前缀快照）+ 计划模式。
            // ★ 2026-12-09：判定器真的建出来再进指纹。旧实现 Detect() 不传 judge ⇒
            //   JudgeModel 恒为 "none"，于是"换了 judge 分数掉了"永远看不出是尺子换了。
            IAgentMetricJudge? judge = null;
            try { judge = _judgeFactory?.Invoke(); }
            catch { /* 判定器不可用：判定类指标记 NeedsJudge，不影响其余指标 */ }

            var env = EvalEnv.Detect(judge?.ModelName);

            var report = await runner
                .RunAsync(cases, EvalRunner.Fingerprint(cases, env), repeats: 1,
                    cancellationToken, judge: judge, env: env)
                .ConfigureAwait(false);

            // ★★★ 2026-12-08（G14-A）：先存档，再做对比。
            //   存档在前是刻意的：即使对比炸了，这次结果也已经落盘，不会白跑一趟。
            var savedId = EvalReportStore.Save(report);

            var sb = new System.Text.StringBuilder(EvalDigestText.Build(report));

            // ★★★ 2026-12-08（G14-B）：**基线对比终于接上了**。
            //   机制早就写好（`EvalBaselineStore.Record`：比 → 决定要不要写 → 写），
            //   但产品链路从没调用过它 —— 只有门禁 verify-agent-eval 在用。
            //   于是"升级前后对比"只能靠历史日志碰运气，这正是"优势讲不出来"的直接原因。
            //
            //   ★ Record 的三个关键行为（都在它自己的注释里）：
            //     ① 首次评测只写基线不判回归（没有可比对象）；
            //     ② 指纹变了只报"判据已变"，不算差值（否则"换了 judge 分数掉了"会被读成产品退化）；
            //     ③ **回归时不覆盖基线**（覆盖的那一刻"变差"就被记成新的"正常"，下次再比永远没回归）。
            try
            {
                var comparison = EvalBaselineStore.Record(report);
                sb.AppendLine();
                sb.AppendLine("【与基线对比】" + comparison.ToText());
            }
            catch (Exception ex)
            {
                sb.AppendLine($"（基线对比失败，不影响本次结果：{ex.Message}）");
            }

            sb.AppendLine(savedId is null
                ? "（存档失败：这次结果无法与下次对比，检查数据根是否可写）"
                : $"（已存档：{savedId}）");

            return sb.ToString();
        }
        catch (OperationCanceledException)
        {
            return "评测已取消（本轮没有完整结果）。";
        }
        catch (Exception ex)
        {
            return $"评测失败：{ex.Message}（需要可用的模型端点；没有就先用门禁的离线回算）";
        }
    }

    // ── 历史与基线（2026-12-08，G14-A/B）──────────────────────────────────
    //
    // ★ 基线机制**本来就有**（EvalBaselineStore.Record：比 → 决定要不要写 → 写），
    //   但产品链路从没调用过它，只有门禁 verify-agent-eval 在用。
    //   这里补的是"接线 + 历史 + 命令"，不是重写对比逻辑。

    public string ListReports(int max = 10)
    {
        var list = EvalReportStore.List(max <= 0 ? 10 : max);
        if (list.Count == 0)
            return $"还没有评测历史（存档目录：{EvalReportStore.Root}）。\n"
                 + "先跑一次 /eval —— 结果会自动存档，之后才能对比。";

        var baselines = EvalBaselineStore.ListAll();

        var sb = new System.Text.StringBuilder($"评测历史（{list.Count} 份，新的在前）：\n");
        foreach (var r in list)
        {
            var mark = baselines.Any(b => string.Equals(b.Report.Fingerprint, r.Fingerprint, StringComparison.Ordinal))
                ? "  ★该指纹有基线"
                : "";

            sb.AppendLine($"  [{r.Id}] {r.At:MM-dd HH:mm} · 通过 {r.Passed}/{r.Runs}"
                          + $" · {r.SuccessRate:P1} · 指纹 {ShortFp(r.Fingerprint)}{mark}");
        }

        sb.AppendLine($"\n当前基线 {baselines.Count} 份（按指纹分：换了 judge/模型/提示词就是换一把尺子，各比各的）。");
        sb.AppendLine("/eval status 看基线详情；/eval baseline 把最近一次设为基线。");
        return sb.ToString();
    }

    public string DescribeBaseline()
    {
        var baselines = EvalBaselineStore.ListAll();
        if (baselines.Count == 0)
            return "还没有基线。跑一次 /eval 会自动建立（首次评测只写基线、不判回归）。";

        var sb = new System.Text.StringBuilder(
            $"当前基线 {baselines.Count} 份（按指纹分：换 judge/模型/提示词就是换一把尺子，各比各的）：\n");

        foreach (var b in baselines)
        {
            var r = b.Report;
            sb.AppendLine($"  · 指纹 {ShortFp(r.Fingerprint)} · 通过 {r.Passed}/{r.Runs}"
                          + $" · {r.SuccessRate:P1} · {r.At:MM-dd HH:mm}");
            if (!string.IsNullOrWhiteSpace(r.Env)) sb.AppendLine($"    {r.Env}");
        }

        sb.AppendLine("\n/eval baseline 把**最近一次**存档设为基线（用于「接受当前成绩为新基准」）。");
        return sb.ToString();
    }

    public string SetBaselineFromLatest()
    {
        var latest = EvalReportStore.List(1);
        if (latest.Count == 0) return "还没有评测历史，先跑一次 /eval。";

        var report = EvalReportStore.Load(latest[0].Id);
        if (report is null) return "✗ 最近一份报告读不出来（文件可能损坏）。";

        if (!EvalBaselineStore.Save(new EvalBaseline { Report = report }))
            return "✗ 基线写入失败（检查数据根是否可写）。";

        return $"✓ 已把 {latest[0].Id} 设为基线（指纹 {ShortFp(report.Fingerprint)}）。\n"
             + "之后的评测会与它对比；**比它差时基线不会被覆盖**，直到你再次执行这条命令。";
    }

    /// <summary>指纹前 8 位（完整指纹太长，控制台里没法读）。</summary>
    private static string ShortFp(string? fp)
        => string.IsNullOrWhiteSpace(fp) ? "nofp" : (fp.Length > 8 ? fp[..8] : fp!);
}
