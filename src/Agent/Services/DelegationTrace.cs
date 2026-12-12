using System.Text;

namespace Agent.Services;

/// <summary>
/// ★ 2026-11-04 P5：委派「留痕」的格式，拼装侧与还原侧都从这里走，两处认同一个标记串。
///
/// <para><b>为什么要靠工具返回值传</b>：子 Agent 挂的是内存历史（一次委派 = 一段独立上下文，
/// 既不污染父会话也不落库），所以它内部走了哪几步、申请过几次审批，除了自己没人知道。
/// 而父会话每条服务调用的消息都会进向量库——把过程块拼在 <c>RunSubAgent</c> 的返回值末尾，
/// 它就跟着父会话一起导出、一起恢复，重开会话后仍看得出「那几分钟是谁干了哪几件事」。</para>
///
/// <para><b>为什么要限制步数、还要在恢复侧特殊处理</b>：这份文本会进主 Agent 的上下文，
/// 不能把子 Agent 的整条链原样搬上来；而历史恢复那边原本对工具结果一律截 150 字，
/// 一整块截掉正好把最该留的过程抹了个干净。</para>
/// </summary>
public static class DelegationTrace
{
    /// <summary>过程块标记（父侧拼装与恢复侧还原都认这一串）。</summary>
    public const string Marker = "—— 子 Agent 过程 ——";

    /// <summary>块里最多列几步：委派结果要回灌主 Agent 上下文，长任务不能整条搬。</summary>
    public const int MaxSteps = 12;

    /// <summary>恢复历史时普通工具结果的展示预算（字数）。</summary>
    public const int DefaultBudget = 150;

    /// <summary>过程块；没有任何步骤也没有审批 = 空串（别为一次没动静的委派往上下文里塞个空标题）。</summary>
    public static string Build(IReadOnlyList<string> steps, int approvals, int denials)
    {
        if (steps.Count == 0 && approvals == 0) return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine(Marker);
        foreach (var step in steps.Take(MaxSteps)) sb.AppendLine($"🔧 {step}");
        if (steps.Count > MaxSteps)
            sb.AppendLine($"…（共 {steps.Count} 步，只列前 {MaxSteps} 步）");
        if (approvals > 0) sb.AppendLine($"审批 {approvals} 次（拒绝 {denials} 次）");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 历史恢复时工具结果的展示：普通结果照旧截断；委派结果例外——
    /// 正文再长也不是关键，末尾那段过程块才是「谁在干活、干到哪一步」的唯一留存。
    /// </summary>
    public static string RenderForHistory(string toolResult, int budget = DefaultBudget)
    {
        if (toolResult.Length <= budget) return toolResult;

        int at = toolResult.IndexOf(Marker, StringComparison.Ordinal);
        if (at < 0) return toolResult[..budget] + $"\n…（共 {toolResult.Length} 字符，已截断）";

        var head = toolResult[..at].TrimEnd();
        var kept = head.Length <= budget ? head : head[..budget] + $"\n…（正文共 {head.Length} 字，此处省略）";
        return kept + "\n" + toolResult[at..].TrimStart();
    }
}
