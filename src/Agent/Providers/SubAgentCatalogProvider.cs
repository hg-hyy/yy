using Agent.Services;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 可委派子 Agent 的目录提示词（2026-11-29，稳定前缀保 cache）。
///
/// <para><b>为什么要从 identityPrompt 挪出来</b>：目录随"子 Agent 开关 / 定义文件"变化——
/// 用户切一次开关、定义一个 md，目录文本就变。原来它拼在 <c>identityPrompt</c>（= ChatOptions.Instructions）
/// 尾部，而 Instructions 是整段 system 前缀的起点：目录一变，身份 + 缺工具纪律 + 对话纪律
/// 这三大段稳定文本全部跟着作废（缓存按前缀逐字匹配，起点变了后面全废）。</para>
///
/// <para><b>为什么做成 Provider 而不是继续拼字符串</b>：Provider 的位置由注册顺序决定，
/// 可以精确放在 ③会话级 之后、④每问段 之前——目录是"配置级"（改设置才变），
/// 不该跟 SOP 段落 / RAG / 日志这些每问变的内容同处链尾，也不该待在身份前缀里。</para>
///
/// <para>目录文本构造期算一次（<see cref="AgentRegistry.CatalogForPrompt"/> 读 md 内容哈希），
/// 每轮只返回缓存的字符串——零额外开销；同一 Agent 实例生命周期内目录不会变（变了会重建 Agent）。</para>
/// </summary>
public sealed class SubAgentCatalogProvider : AIContextProvider
{
    private readonly string _catalog;

    public SubAgentCatalogProvider(string catalog)
    {
        _catalog = catalog ?? "";
    }

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
        => ValueTask.FromResult(string.IsNullOrEmpty(_catalog)
            ? new AIContext()
            : new AIContext { Instructions = _catalog });

    protected override ValueTask StoreAIContextAsync(InvokedContext context, CancellationToken ct = default)
        => ValueTask.CompletedTask;
}
