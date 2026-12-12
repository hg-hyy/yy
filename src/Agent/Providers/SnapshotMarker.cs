using System.Text.RegularExpressions;
using MEAI = Microsoft.Extensions.AI;

namespace Agent.Providers;

/// <summary>
/// 给"时效性结论"写入历史时加快照标注（2026-12-11，历史污染治本）。
///
/// <para><b>为什么需要</b>：bot 在群里四次回答"最新版本=V2.38.261012"，这些**当时的快照**
/// 被当作裸事实写进历史。后来 KB 授权扩大能检索到 261125 了，模型仍被历史里的旧结论锚定。
/// 禁用历史太粗暴，改 KB 也挡不住下一次版本更新再次污染 —— 源头是**写入时没标明
/// "这是一时会变的结论"**。</para>
///
/// <para><b>怎么标</b>：只标 assistant 消息，在正文前加一行醒目的时效提示；原文完整保留
/// 在后面（可追溯、可对账）。下次模型读到这条历史时，看到的是"当时的快照"而不是
/// "当前事实"，自然不会被锚定。</para>
///
/// <para><b>判据保守</b>：只认"最新/当前/目前/现行 + 版本 + 具体版本号"同时出现。
/// 追溯类问题（"V2.36 的测试报告在哪"）不含"最新/当前"，不误标。</para>
/// </summary>
public static class SnapshotMarker
{
    /// <summary>快照标注前缀。<see cref="SnapshotGuard"/> 读取侧复用它检测，两处必须同源。</summary>
    internal const string Prefix = "【当时快照 ";

    // 必须同时满足：① 说"最新/当前" ② 说"版本" ③ 给出具体版本号
    private static readonly Regex CurrentVersionClaim = new(
        @"(最新|当前|目前|现行|现阶段)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex VersionWord = new(@"版本|版", RegexOptions.Compiled);

    private static readonly Regex ConcreteVersion = new(
        @"V\d+\.\d+|v\d+\.\d+|\b\d{6}\b",
        RegexOptions.Compiled);

    /// <summary>这条 assistant 回复是否包含"当前版本=X"类时效结论。</summary>
    public static bool IsTimeSensitive(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return CurrentVersionClaim.IsMatch(text)
               && VersionWord.IsMatch(text)
               && ConcreteVersion.IsMatch(text);
    }

    /// <summary>
    /// 给一条 assistant 消息加快照标注（写入历史前调用）。
    /// <para>★ 只改 Contents 里的 TextContent —— MEAI 新版消息的 <c>Text</c> 对
    /// Contents-only 消息返回 null，用它判断会静默漏标。ReasoningContent 不动。</para>
    /// <returns>需要落库的消息（原对象或标注后的新对象）。</returns>
    public static MEAI.ChatMessage ApplyToMessage(MEAI.ChatMessage message, DateTimeOffset at)
    {
        if (message.Role != MEAI.ChatRole.Assistant) return message;

        var contents = message.Contents.ToList();
        var changed = false;
        for (var i = 0; i < contents.Count; i++)
        {
            if (contents[i] is not MEAI.TextContent tc) continue;
            var marked = Annotate(tc.Text, at);
            if (string.Equals(marked, tc.Text, StringComparison.Ordinal)) continue;
            contents[i] = new MEAI.TextContent(marked);
            changed = true;
        }
        if (!changed) return message;

        return new MEAI.ChatMessage(MEAI.ChatRole.Assistant, contents)
        {
            CreatedAt = message.CreatedAt,
            MessageId = message.MessageId,
            AuthorName = message.AuthorName,
            AdditionalProperties = message.AdditionalProperties,
        };
    }

    /// <summary>
    /// 给时效结论加快照标注。已标注过的不重复加（幂等）；非时效内容原样返回。
    /// </summary>
    public static string Annotate(string? text, DateTimeOffset at)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        if (text.Contains(Prefix, StringComparison.Ordinal)) return text;   // 幂等
        if (!IsTimeSensitive(text)) return text;

        var stamp = at.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return $"{Prefix}{stamp}】以下版本结论是当时的检索状态，可能已变化；"
               + "回答当前版本请以知识库最新检索为准，勿直接引用此处的版本号。\n\n"
               + text;
    }
}
