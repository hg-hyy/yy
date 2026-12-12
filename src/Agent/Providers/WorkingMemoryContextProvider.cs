using Core.Services;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 把当前会话的工作记忆（memory.md）回注到模型上下文。
///
/// <para>与历史（VectorChatHistoryProvider 的对话原文）互补：历史是「说过什么」，
/// 工作记忆是「提炼出的关键上下文」。本 Provider 每轮把它作为<b>临时 Instructions</b>
/// 注入（不写入历史、不产生持久膨胀），使模型在跨重启/长会话被压缩后仍能延续工作记忆。</para>
///
/// <para>会话 id 通过委托延迟获取，切换会话无需重建 Agent。</para>
/// </summary>
public sealed class WorkingMemoryContextProvider : OnDemandContextProvider
{
    private readonly WorkingMemoryService _service;
    private readonly Func<string?> _sessionIdProvider;
    private readonly int _maxChars;

    public WorkingMemoryContextProvider(
        WorkingMemoryService service,
        Func<string?> sessionIdProvider,
        int maxChars = 4000)
    {
        _service = service ?? new WorkingMemoryService();
        _sessionIdProvider = sessionIdProvider ?? (static () => null);
        _maxChars = maxChars > 0 ? maxChars : 4000;
    }

    protected override string[][] TriggerGroups => [];
    protected override bool AlwaysInject => true;

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var memory = _service.Load(_sessionIdProvider());

        // ⚠️ 必须返回非 null 的 AIContext：框架 InvokingCoreAsync 会直接解引用
        //    provided.Instructions，返回 default(null) 会 NRE——空记忆也必须给空对象。
        if (string.IsNullOrWhiteSpace(memory)) return new ValueTask<AIContext>(new AIContext());

        // 限长：保留最新（尾部）内容——工作记忆是滚动追加的，尾部是最新结论
        var body = memory.Length > _maxChars ? memory[^_maxChars..] : memory;

        var instructions =
            "## 你的工作记忆（memory.md）\n" +
            "以下是你在本会话中沉淀的关键上下文（当前目标 / 已完成 / 关键结论 / 待办）。\n" +
            "请在回答前参考它，避免重复提问或重复劳动；当产生新的重要结论、进展或待办时，" +
            "调用 AppendWorkingMemory 追加，或在整理时用 UpdateWorkingMemory 覆盖。\n\n" +
            body;

        return ValueTask.FromResult(new AIContext { Instructions = instructions });
    }
}
