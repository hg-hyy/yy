using Agent.Services;
using Agent.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Agent.Providers;

/// <summary>
/// 把「本轮该派给谁」的确定性结论注入主 Agent（2026-11-15 P1）。
///
/// ★ 与 <see cref="WorkflowHintsProvider"/> 同款：挂在 AIContextProviders 链上，按**最后一次真实用户输入**
///   算一次；同一轮工具循环里用户文本不变 ⇒ 注入文本不变 ⇒ 不额外打散前缀缓存。
///   命中不到任何领域时返回空 Instructions，本轮零成本。
///
/// ★ 三道过滤都在注入前做完，避免把一件派不动的活推给主 Agent：
///   ① 用户在工具面板停用的 key 不推荐；
///   ② 注册表里根本没加载的定义不推荐（md 可能被用户删了/写坏了）；
///   ③ 该定义在**自己的授权池**里一个可用领域工具都没有时不推荐。
///   ③ 与 CatalogForPrompt 共用同一份 AgentRegistry.SpecialTools，但方向不同：目录排除黑板是
///     为了不误报「不可用」，这里排除黑板是因为「只会写黑板」不算一种能干活的能力。
///
/// ★★★ P2：availableTools 由 AgentFactory 传「子 Agent 工具池」（与目录同源），不是父白名单。
///   聊天模式主 Agent 没勾扫描工具时，安全扫描员仍按定义独立授权 ⇒ 照常推荐。
/// ★ 不做强制派发、不改 Tools、不碰授权判定：它只是一行建议，主 Agent 仍可自己干。
/// </summary>
public sealed class SubAgentRoutingHintProvider : AIContextProvider
{
    private readonly AgentRegistry _registry;
    private readonly HashSet<string> _denied;
    private readonly IReadOnlySet<string> _available;

    public SubAgentRoutingHintProvider(
        AgentRegistry registry,
        IEnumerable<string>? disabledKeys,
        IReadOnlySet<string> availableTools)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _denied = disabledKeys == null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(disabledKeys, StringComparer.OrdinalIgnoreCase);
        _available = availableTools ?? throw new ArgumentNullException(nameof(availableTools));
    }

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var userText = ExtractUserText(context);
        if (string.IsNullOrWhiteSpace(userText))
            return ValueTask.FromResult(new AIContext());

        // Agents 只取一次：读取会按 md 内容哈希判刷新，逐个 Find 会重复算指纹。
        var agents = _registry.Agents;
        var keys = SubAgentRoutePolicy.Recommend(userText)
            .Where(k => !_denied.Contains(k))
            .Where(k =>
            {
                var d = agents.FirstOrDefault(a => string.Equals(a.Key, k, StringComparison.OrdinalIgnoreCase));
                return d != null && SubAgentRoutePolicy.HasUsableTools(d, _available);
            })
            .ToArray();

        var hint = SubAgentRoutePolicy.BuildHint(keys);
        return ValueTask.FromResult(string.IsNullOrEmpty(hint)
            ? new AIContext()
            : new AIContext { Instructions = hint });
    }

    protected override ValueTask StoreAIContextAsync(
        InvokedContext context, CancellationToken ct = default)
        => ValueTask.CompletedTask;

    /// <summary>
    /// 与 WorkflowHintsProvider / ToolRouting.LastUserText 同口径：取最后一条真正的用户输入，
    /// 跳过工具调用与工具结果消息（否则工具循环第 2 次请求会拿工具回执去判意图）。
    /// </summary>
    private static string ExtractUserText(InvokingContext ctx)
    {
        var messages = ctx.AIContext.Messages.ToList();
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var msg = messages[i];
            if (msg.Role != ChatRole.User) continue;
            if (msg.Contents.OfType<FunctionCallContent>().Any() ||
                msg.Contents.OfType<FunctionResultContent>().Any()) continue;

            var text = string.Concat(msg.Contents.OfType<TextContent>().Select(t => t.Text ?? ""));
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return string.Empty;
    }
}
