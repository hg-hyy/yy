using System.ComponentModel;
using System.Text;
using Core.Context;

namespace Agent.Tools;

/// <summary>
/// 外部笔记的读取入口(2026-11-18,审计阶段三第 9 条;2026-11-30 补分页与检索).
///
/// <para><b>为什么必须有这几个工具</b>:窗口轮换会把旧段落挪出上下文,并在窗口头部留一句桩.
/// 桩里写着"用 ReadContextNote 取回"——如果这个工具不存在,那句话就是**谎言**,
/// 模型会以为信息已经丢了,于是重新问用户或者凭记忆编.</para>
///
/// <para><b>2026-11-30 补的两件</b>:</para>
/// <list type="number">
/// <item><b>分页</b>:笔记上限 20 万字,窗口预算 1.2 万字.整份读回会把刚腾出的窗口一次烧光,
/// 还要超限.默认只给 1.2 万字,并在返回里明确"还剩多少字、下次 offset 传多少".</item>
/// <item><b>检索</b>:只有"列最近 N 条"时,长会话等于让模型逐条翻.能不能直接问
/// "哪条笔记里提过 4921 端口",决定轮换在真实长任务里是不是白做的.</item>
/// </list>
///
/// <para>⭐ 三个都是只读,免审批:它们只读本会话的笔记目录,不碰磁盘其它地方.</para>
/// </summary>
public static class ContextNoteTools
{
    /// <summary>单次读回的默认字数.与默认窗口预算同量级:一次读回不该超过"一轮历史"的成本.</summary>
    public const int DefaultReadChars = 12_000;

    /// <summary>
    /// 当前会话 id(2026-11-30).
    ///
    /// <para>★ 先读运行作用域(<see cref="Core.Models.AgentSessionScope"/>),再回落静态委托。
    /// 静态委托是**进程级**的,Web 多会话并存时会被最后构造的 Agent 覆盖 ——
    /// 工具就会拿着别人的会话 id 去读笔记(窗口轮换按会话分目录 ⇒ 跨用户看对话).</para>
    /// </summary>
    private static string? CurrentSession()
        => Core.Models.AgentSessionScope.Effective;

    [Description("列本会话被「窗口轮换」转存出去的笔记索引（id / 标题 / 时间 / 字数）。"
        + "上下文里出现「[窗口轮换] …」提示时可以先用它看看有哪些笔记；"
        + "如果笔记很多、想找某个具体内容，用 SearchContextNotes 按关键词定位更快。")]
    public static string ListContextNotes(
        [Description("最多列几条（默认 10，范围 1~50）")] int take = 10)
    {
        var session = CurrentSession();
        var list = ContextNoteStore.Index(session, Math.Clamp(take, 1, 50));

        if (list.Count == 0)
            return "本会话还没有被轮换出去的笔记（说明历史还没长到需要轮换）。";

        var sb = new StringBuilder("本会话的上下文笔记（新的在前）：\n");
        foreach (var note in list)
        {
            sb.AppendLine($"- {note.Id} · {note.Title} · {note.At:MM-dd HH:mm} · {note.Chars} 字 / {note.Messages} 条");
            if (!string.IsNullOrWhiteSpace(note.Head)) sb.AppendLine($"    摘要：{note.Head}");
        }

        sb.AppendLine();
        sb.AppendLine("取回原话：ReadContextNote(noteId=\"...\")；只想找某段内容：SearchContextNotes(query=\"...\")。"
                      + "不要凭记忆复述笔记内容。");
        return sb.ToString().TrimEnd();
    }

    [Description("在本会话被「窗口轮换」转存出去的笔记里按关键词检索，返回命中的笔记 id、片段与定位 offset。"
        + "想找“之前那次排查里提到的端口/报错”时先用它，比逐条读笔记省上下文。"
        + "已经知道 noteId 时直接 ReadContextNote。")]
    public static string SearchContextNotes(
        [Description("关键词，多个词用空格分隔（每词至少 2 个字符）")] string query,
        [Description("最多返回几条命中（默认 5，范围 1~20）")] int take = 5)
    {
        if (string.IsNullOrWhiteSpace(query))
            return "错误：query 不能为空（给一个关键词，例如「端口 4921」）。";

        var session = CurrentSession();
        var hits = ContextNoteStore.Search(session, query, Math.Clamp(take, 1, 20));

        if (hits.Count == 0)
        {
            // ★ 如实说"没命中"，不要顺势编：命不中通常是说法不同，模型该换词再试或问用户
            return $"没有在笔记里找到包含「{query.Trim()}」的内容。可以换个说法再搜，或先用 ListContextNotes 看笔记标题。";
        }

        var sb = new StringBuilder($"在笔记里找到 {hits.Count} 条命中（新的在前）：\n");
        foreach (var hit in hits)
        {
            sb.AppendLine($"- {hit.Note.Id} · {hit.Note.Title} · {hit.Note.At:MM-dd HH:mm} · 命中 {hit.HitTerms} 个关键词");
            sb.AppendLine($"    片段：{hit.Snippet}");
            sb.AppendLine($"    读全文：ReadContextNote(noteId=\"{hit.Note.Id}\", offset={hit.Offset})");
        }

        sb.AppendLine();
        sb.AppendLine("只引用片段里看得到的内容；需要上下文语境时按上面的 offset 读回原文。");
        return sb.ToString().TrimEnd();
    }

    [Description("按 id 读回一条上下文笔记的原文（被窗口轮换转存的那段对话），支持分页。"
        + "只读本会话；找不到就明说，不要猜内容。返回末尾会说明还有多少字未读。")]
    public static string ReadContextNote(
        [Description("笔记 id（形如 note-3f9c1b02a1b2c3d4）")] string noteId,
        [Description("从第几个字符开始读（默认 0；续读时用上一次返回的 nextOffset）")] int offset = 0,
        [Description("本次最多读多少字（默认 12000；范围 1000~40000）")] int maxChars = DefaultReadChars)
    {
        if (string.IsNullOrWhiteSpace(noteId))
            return "错误：noteId 不能为空（先用 ListContextNotes 看有哪些笔记）。";

        var session = CurrentSession();
        var slice = ContextNoteStore.ReadSlice(session, noteId.Trim(), offset,
            Math.Clamp(maxChars <= 0 ? DefaultReadChars : maxChars, 1_000, 40_000));

        if (slice is null)
            return $"错误：本会话没有笔记 [{noteId.Trim()}]。先用 ListContextNotes 看可用 id；找内容用 SearchContextNotes。";

        var sb = new StringBuilder();
        sb.AppendLine($"<!-- 笔记 {noteId.Trim()}：共 {slice.Total} 字，本次读到 [{slice.Offset}, {slice.Offset + slice.Text.Length}) -->");
        sb.AppendLine(slice.Text);

        if (slice.HasMore)
        {
            // ★ 必须显式给出 nextOffset：只说"还有更多"模型会自己猜一个数，然后读到重复段落
            sb.AppendLine();
            sb.AppendLine($"[未读完] 还剩 {slice.Total - slice.Offset - slice.Text.Length} 字。"
                          + $"续读：ReadContextNote(noteId=\"{noteId.Trim()}\", offset={slice.NextOffset})");
        }

        return sb.ToString().TrimEnd();
    }
}
