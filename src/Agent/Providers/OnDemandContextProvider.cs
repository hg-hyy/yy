using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Text;

namespace Agent.Providers;

/// <summary>
/// 「按需注入」类上下文提供者的基类。
///
/// <para><b>★★★ 阅读本类前必须知道的前提（审计 C2，2026-11-15）</b>：
/// 本仓开启 <c>ChatClientAgentOptions.RequirePerServiceCallChatHistoryPersistence = true</c>
/// （理由：崩溃可恢复 + 逐次落库）。这个开关的副作用是
/// <b>Agent 层的 <c>AIContextProviders</c> 看不到历史</b>——框架在
/// <c>ChatClientAgent.cs</c> 里就此跳过历史加载，历史改由
/// <c>PerServiceCallChatHistoryPersistingChatClient</c> 在**每次服务调用内部**加载。
/// 因此这里 <c>ctx.AIContext.Messages</c> = <b>本轮输入</b>（用户这句话 + 可能的图片），
/// <b>不含前面几十轮</b>。</para>
///
/// <para>这解释了为什么 <see cref="ExtractUserText"/> 只需要"最后一条用户文本"就够了，
/// 也意味着：<b>任何想读「最近几轮」的子类在这里都会静默失明</b>
/// （不会报错、不会为空得离谱，只是永远只有一条）。需要历史的子类必须自己注入
/// <c>AgentSession</c> 去读库，<b>不要</b>指望 <c>ctx.AIContext.Messages</c>。
/// 判据由 <c>AgentRuntimeAuditBatch6Tests.AgentProvidersSeeOnlyCurrentTurnInput</c> 钉住。</para>
/// </summary>
public abstract class OnDemandContextProvider : AIContextProvider
{
    /// <summary>
    /// 触发注入的关键词组。每个子数组是一个"AND组"（全部匹配才触发），
    /// 多个子数组之间是 OR 关系（任一组匹配即触发）。
    /// </summary>
    protected abstract string[][] TriggerGroups { get; }

    /// <summary>设为 true 则跳过关键词检测，始终注入（用于核心上下文）</summary>
    protected virtual bool AlwaysInject => false;

    /// <summary>
    /// 从 InvokingContext 提取最后一条用户文本。
    /// 修复：不再过滤 MessageSourceType（该元数据在 ProvideAIContextAsync 阶段不可靠），
    /// 而是仅排除工具调用/结果内容，直接取最后一条 User 角色的纯文本消息。
    /// </summary>
    protected static string ExtractUserText(InvokingContext ctx)
    {
        // InvokingContext.AIContext.Messages 包含本轮即将发送给 LLM 的完整消息列表。
        // 我们只需要找到最后一条来自人类用户的、含有文本的消息。
        var messages = ctx.AIContext.Messages.ToList();
        if (messages is null) return string.Empty;

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var msg = messages[i];
            if (msg.Role != ChatRole.User) continue;

            // 排除纯工具结果消息（没有任何文本内容）
            bool hasFunctionContent =
                msg.Contents.OfType<FunctionCallContent>().Any() ||
                msg.Contents.OfType<FunctionResultContent>().Any();
            if (hasFunctionContent) continue;

            // 提取文本
            var text = string.Concat(
                msg.Contents.OfType<TextContent>().Select(t => t.Text ?? ""));

            if (!string.IsNullOrWhiteSpace(text))
                return text;
        }

        return string.Empty;
    }

    /// <summary>判断用户文本是否命中任意一个触发组</summary>
    protected bool IsTriggered(string userText) =>
        AlwaysInject ||
        (!string.IsNullOrWhiteSpace(userText) &&
         TriggerGroups.Any(group =>
             group.All(kw =>
                 userText.Contains(kw, StringComparison.OrdinalIgnoreCase))));

    protected override ValueTask StoreAIContextAsync(
        InvokedContext context, CancellationToken ct = default) =>
        ValueTask.CompletedTask;
}

