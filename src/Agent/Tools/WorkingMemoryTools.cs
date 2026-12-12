using Core.Services;
using Microsoft.Extensions.AI;
using System.ComponentModel;

namespace Agent.Tools;

/// <summary>
/// 会话工作记忆（memory.md）工具集，供 ChatAgent 主动读写自己的工作记忆。
///
/// <para>刻意设计为<b>实例</b>类（而非静态）——工具须绑定到「当前会话 id + 该 agent 的
/// WorkingMemoryService」，多个 ChatAgent（对话面板 / 任务调度）各自持有独立实例，
/// 避免静态状态互相覆盖。</para>
///
/// <para>会话 id 通过委托延迟获取，因此切换会话无需重建 Agent 即可对上正确文件。</para>
/// </summary>
public sealed class WorkingMemoryTools
{
    private readonly WorkingMemoryService _service;
    private readonly Func<string?> _sessionIdProvider;

    public WorkingMemoryTools(WorkingMemoryService service, Func<string?> sessionIdProvider)
    {
        _service = service ?? new WorkingMemoryService();
        _sessionIdProvider = sessionIdProvider ?? (static () => null);
    }

    private string CurrentSessionId => _sessionIdProvider() ?? "";

    /// <summary>导出为可注册到 Agent 的函数集合。</summary>
    public IEnumerable<AIFunction> AsFunctions()
    {
        yield return AIFunctionFactory.Create(ReadWorkingMemory);
        yield return AIFunctionFactory.Create(AppendWorkingMemory);
        yield return AIFunctionFactory.Create(UpdateWorkingMemory);
    }

    [Description("读取当前会话的工作记忆（含每条被确认的次数与证据来源）。开始一项较复杂的任务前先读取，可避免重复劳动、遗漏既有结论或重复提问。"
               + "「确认 N 次」越多越可信；引用时优先用次数高的那条。")]
    public string ReadWorkingMemory()
    {
        var sid = CurrentSessionId;
        if (string.IsNullOrWhiteSpace(sid)) return "当前没有活动会话，暂无工作记忆。";

        var content = _service.LoadDetailed(sid);
        // ★ 2026-12-10：旧文案只回"当前会话还没有工作记忆"，模型据此误判"没有上一轮对话"，
        //   进而对用户说"我不知道刚才聊了什么"——而**历史是另外提供的**（VectorChatHistoryProvider），
        //   两者不是一回事。这里明确"工作记忆为空 ≠ 没有历史"，避免模型把提炼结论的空当成上下文缺失。
        return string.IsNullOrWhiteSpace(content)
            ? "当前会话还没有沉淀工作记忆（memory.md 为空）。"
              + "这只表示没有『提炼出的结论』，**不代表没有历史**——之前的对话原文仍会随请求提供，"
              + "直接按上下文继续即可；需要沉淀结论时用 AppendWorkingMemory 写入。"
            : content;
    }

    [Description("向当前会话的工作记忆追加一条精简条目。当产生新的重要结论、决定、进展或待办时调用，便于后续会话延续上下文。"
               + "★ 如果这条结论之前已经记过（同一句话），再写一次会把它标成「确认 2 次」而不是新增一行 —— 重复确认是有价值的，别怕重写。")]
    public string AppendWorkingMemory(
        [Description("要写入工作记忆的条目，一句话，尽量精炼（不要粘贴大段原文）")] string note,
        [Description("这条结论的证据来源（可选）：哪个文件、哪次工具输出、哪一轮对话支撑了它。填了它，以后追问「凭什么」就有据可查。")] string evidence = "")
    {
        var sid = CurrentSessionId;
        if (string.IsNullOrWhiteSpace(sid)) return "当前没有活动会话，未写入工作记忆。";
        if (string.IsNullOrWhiteSpace(note)) return "条目为空，未写入。";

        _service.Append(sid, note, string.IsNullOrWhiteSpace(evidence) ? null : evidence.Trim());
        return $"已写入工作记忆：{note.Trim()}";
    }

    [Description("用给定 Markdown 整体覆盖当前会话的工作记忆。整理、精简或重构记忆结构时调用（普通追加请用 AppendWorkingMemory）。")]
    public string UpdateWorkingMemory(
        [Description("完整的 Markdown 文本，将作为新的 memory.md 内容")] string markdown)
    {
        var sid = CurrentSessionId;
        if (string.IsNullOrWhiteSpace(sid)) return "当前没有活动会话，未更新工作记忆。";

        _service.Save(sid, markdown);
        return string.IsNullOrWhiteSpace(markdown)
            ? "已清空当前会话的工作记忆。"
            : "已更新当前会话的工作记忆。";
    }
}
