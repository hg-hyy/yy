using System.Threading;

namespace Core.Interfaces;

/// <summary>
/// 在产品里跑一轮 Agent 评测（2026-12-02，控制台 <c>/eval</c>）。
///
/// <para><b>为什么接口在 Core、实现在 Agent</b>：控制台模块（<c>LogModule</c>）只引用
/// <c>Tools</c>，不引用 <c>Agent</c> —— 让它直接 new <c>EvalRunner</c> 会把依赖方向倒过来。
/// 接口只承诺"给一个 Agent，返回一段人能读的摘要"，评测的模型/指标类型留在 Agent 内部，
/// Core 不必认识它们。</para>
///
/// <para><b>返回字符串而不是报告对象</b>：控制台要的就是"贴到屏幕上的那几行"；
/// 报告对象（<c>EvalReport</c>）只对写基线/做对比的人有用，不该泄漏到 UI 层。</para>
/// </summary>
public interface IEvalService
{
    /// <summary>用例目录（不存在时也返回"该放这里"的路径，便于提示）。</summary>
    string CasesDirectory { get; }

    /// <summary>用例目录里是否有可读的用例文件。</summary>
    bool HasCases { get; }

    /// <summary>
    /// 跑一轮评测。<paramref name="caseFilter"/> 为空 = 全部；否则按 id（前缀）匹配。
    /// 返回给人看的摘要（含失败原因），**不抛**：失败也以"评测失败：…"的形式返回。
    /// </summary>
    /// <param name="agentProvider">每次调用返回当前 Agent 实例（评测跨多次运行，期间可能被重建）。</param>
    Task<string> RunAsync(Func<IAgentService> agentProvider, string? caseFilter,
        CancellationToken cancellationToken = default);

    // ── 历史与基线（2026-12-08，G14-A/B）─────────────────────────────────
    //
    // 返回字符串而不是结构化对象：Core 不引用 Agent，而 EvalReport 在 Agent.Eval 里。
    // 为三个只读/一次性操作把模型搬进 Core 不值得。将来 Web 端点要结构化数据，
    // 直接用 Agent.Eval.EvalReportStore（它是 public 的）。

    /// <summary>列出历史评测报告（新的在前）。没有历史时返回"该先跑一次"的提示。</summary>
    string ListReports(int max = 10);

    /// <summary>
    /// 把**最近一次**报告设为基线（用于"接受当前成绩为新基准"）。
    /// <para>为什么要显式设：基线默认是自动维护的（首次写、不比上次差就刷新、**变差时不覆盖**），
    /// 所以当一次真实的退化被判定出来后，基线会一直停在旧的那份上。
    /// 如果团队确认"这个退化成可以接受"，就需要这条命令把当前成绩抬成新基准 ——
    /// 否则之后每次评测都会报同一个回归。</para>
    /// </summary>
    string SetBaselineFromLatest();

    /// <summary>当前有哪些基线（按指纹分：换了 judge/模型/提示词就是换一把尺子）。</summary>
    string DescribeBaseline();
}
