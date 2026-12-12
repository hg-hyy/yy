using System.Collections.Generic;
using System.Linq;
using MEAI = Microsoft.Extensions.AI;

namespace Agent.Providers;

/// <summary>
/// 历史读取侧的「快照护栏」（2026-12-11，通用解法：不靠历史推理下事实结论）。
///
/// <para><b>为什么需要</b>：<see cref="SnapshotMarker"/> 在写入侧给时效结论打了「当时快照」标注，
/// 但实测模型读到带标注的历史仍把它当事实复述（企微 bot 答 261216/261012）——标注混在正文里，
/// 力度不够。读取侧再补一条**前置硬声明**：只要历史里存在带快照标注的旧结论，就在整个历史序列
/// 最前面插一条 System 消息，明确「以下是历史快照、禁止当当前事实引用、时效结论必须查工具核实」。</para>
///
/// <para><b>为什么是纯函数</b>：接在 <c>CompactAsync</c> 返回之后（不进压缩 memo 的指纹计算），
/// 只做「检测 + 前置插入」，不碰原消息、不改历史库、不影响对账。压缩缓存的输入是干净的 kept，
/// 这里对整个返回结果做最后一道变换。</para>
///
/// <para><b>通用性</b>：判据是「历史里有没有快照标注」，不是「用户问没问版本」——任何曾被写入侧
/// 标为时效结论的旧内容（版本/数值/状态/配置）都会触发声明，覆盖所有"靠历史推理"的场景。</para>
/// </summary>
public static class SnapshotGuard
{
    /// <summary>前置声明文本。措辞刻意强硬且给动作：禁止引用 + 必须查工具。</summary>
    internal const string GuardText =
        "【历史快照护栏】下面的对话历史里，凡带「当时快照」标记的结论都是**过去的检索状态**，"
        + "可能已经变化，**禁止当作当前事实直接引用或复述**。涉及版本号、数值、状态、配置等"
        + "时效性结论时，必须先用工具（知识库检索 / 查询接口）重新核实，再基于本轮工具结果回答；"
        + "不要把历史里的旧结论当成已确认事实。";

    /// <summary>
    /// 若历史里存在带快照标注的 assistant 结论，在最前面插入一条 System 声明；否则原样返回。
    /// 幂等：已是护栏声明开头时不重复插。
    /// </summary>
    public static IReadOnlyList<MEAI.ChatMessage> Apply(IReadOnlyList<MEAI.ChatMessage> messages)
    {
        if (messages is null || messages.Count == 0) return messages ?? [];

        if (messages[0].Role == MEAI.ChatRole.System && HasGuardText(messages[0]))
            return messages;    // 幂等

        if (!messages.Any(HasSnapshotMark)) return messages;

        var result = new List<MEAI.ChatMessage>(messages.Count + 1)
        {
            new(MEAI.ChatRole.System, GuardText),
        };
        result.AddRange(messages);
        return result;
    }

    /// <summary>一条消息是否带快照标注（Contents 里的 TextContent，和写入侧同口径）。</summary>
    private static bool HasSnapshotMark(MEAI.ChatMessage m)
    {
        if (m.Role != MEAI.ChatRole.Assistant) return false;
        foreach (var c in m.Contents)
        {
            if (c is MEAI.TextContent tc &&
                tc.Text.Contains(SnapshotMarker.Prefix, System.StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool HasGuardText(MEAI.ChatMessage m)
    {
        foreach (var c in m.Contents)
        {
            if (c is MEAI.TextContent tc &&
                tc.Text.Contains("历史快照护栏", System.StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
