using System.Threading;

namespace Core.Interfaces;

/// <summary>
/// 派发失败回放（2026-12-11，第 5 项）：把台账里的真实失败变成题，改完 prompt/工具后重跑验证。
///
/// <para><b>为什么接口在 Core、实现在 Agent</b>：与 <see cref="IEvalService"/> 同因——
/// LogModule 只引用 Core/Tools，不引用 Agent。回放的模型和执行器留在 Agent 内部，
/// Core 只承诺"给一个 Agent，返回几行能贴到屏幕上的字"。</para>
///
/// <para><b>返回字符串而不是报告对象</b>：控制台要的就是可读摘要；结构化结果
/// （ReplayResult）只对写报告的人有用，不该跨模块泄漏。</para>
/// </summary>
public interface IReplayService
{
    /// <summary>回放题文件路径（不存在时也给出"该放这里"的路径）。</summary>
    string CasesPath { get; }

    /// <summary>从台账失败记录生成题，返回可读摘要。</summary>
    string Generate(string? ledgerPath = null);

    /// <summary>列出当前回放题，返回可读摘要。</summary>
    string List();

    /// <summary>
    /// 重跑回放题。<paramref name="idOrTaskId"/> 为空 = 全部；否则按题号或任务号匹配。
    /// 返回可读报告（通过率 + 失败原因），**不抛**。
    /// </summary>
    Task<string> RunAsync(Func<IAgentService> agentProvider, string? idOrTaskId = null,
        CancellationToken cancellationToken = default);
}
