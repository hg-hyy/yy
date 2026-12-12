using System.Text;

namespace Core.Context;

/// <summary>
/// **窗口轮换**(2026-11-18,审计阶段三第 9 条):把被裁掉的旧段落转存成笔记,
/// 只在窗口头部留一句索引桩.
///
/// <para><b>与压缩的区别(两者是"超限的两解",不是替代)</b>:
/// 压缩是**有损**的——模型再也拿不回原话;轮换是**外置**——窗口中少了原文,
/// 但原文还在,需要时按 id 取回.压缩解决"这一轮装不下",轮换解决"信息不该因为装不下就消失".</para>
///
/// <para><b>三条边界</b>(缺一条就会变成"聊到一半忘了前面"的另一种形态):</para>
/// <list type="number">
/// <item>只处理**已经被裁掉**的那段——切点仍由 <c>TrimToBudget</c> 决定,
/// 这里不重算,避免两套切点规则漂移;</item>
/// <item>太小就不转存:几百字的旧消息留桩反而是噪音(桩本身也要占预算);</item>
/// <item>桩必须**可执行**:给出 noteId,标题,取回方式,并明确"不要凭记忆复述".</item>
/// </list>
/// </summary>
public static class WindowRotation
{
    /// <summary>低于这么多字符就不转存 —— 桩本身也是上下文成本.</summary>
    public const int MinDroppedChars = 2_000;

    /// <summary>桩的长度上限(一段被裁内容 + 一句桩,桩不该比内容还贵).</summary>
    public const int MaxStubChars = 300;

    /// <summary>
    /// 把裁掉的那段转存为笔记,返回要插到窗口头部的桩文本;不值得 / 存不进时返回 null.
    /// </summary>
    public static string? PersistIfWorthwhile(IReadOnlyList<string> droppedLines, string? sessionKey)
        => PersistIfWorthwhile(droppedLines, sessionKey, out _);

    /// <summary>同上,同时给出笔记(日志/门禁要用).</summary>
    public static string? PersistIfWorthwhile(
        IReadOnlyList<string> droppedLines, string? sessionKey, out ContextNote? note)
    {
        note = null;

        if (string.IsNullOrWhiteSpace(sessionKey) || droppedLines is null || droppedLines.Count == 0)
            return null;

        var text = string.Join("\n\n", droppedLines.Where(l => !string.IsNullOrWhiteSpace(l)));
        if (text.Length < MinDroppedChars) return null;

        var title = BuildTitle(droppedLines);
        note = ContextNoteStore.Add(sessionKey, title, text, droppedLines.Count);
        return note is null ? null : BuildStub(note);
    }

    /// <summary>给模型的桩:一句索引 + 取回方式 + 一句纪律.</summary>
    public static string BuildStub(ContextNote note)
    {
        var stub = $"[窗口轮换] 早前 {note.Messages} 条消息（约 {note.Chars} 字）已转存为笔记 `{note.Id}`：「{note.Title}」。"
                 + $"需要原话时用 ReadContextNote(noteId=\"{note.Id}\") 取回；"
                 + "不要凭记忆复述那段内容，也不要假设它已经被删除。";

        return stub.Length <= MaxStubChars ? stub : stub[..MaxStubChars] + "…";
    }

    /// <summary>从被裁内容里取一个短标题:优先第一条有内容的消息首行.</summary>
    private static string BuildTitle(IReadOnlyList<string> lines)
    {
        var first = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "";

        // 太长的标题没有索引价值,反而会让桩变长
        var title = first.Length <= 60 ? first : first[..60].TrimEnd() + "…";
        return title.Length == 0 ? "早前的对话" : title;
    }
}
