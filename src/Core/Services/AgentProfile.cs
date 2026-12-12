using System;
using System.Collections.Generic;
using System.Linq;
using Core.Enums;
using Core.Interfaces;
using Core.Models;

namespace Core.Services;

/// <summary>
/// Agent 的装配处（2026-12-05）。
///
/// <para><b>为什么要有这一层</b>：同一个「聊天型 Agent」在不同宿主里被建了四遍——
/// 日志页签的 Agent 控制台、聊天面板、宿主进程的 /v1/chat、以及将来的批处理 CLI。
/// 每处各写一遍 <see cref="IAgentFactory.CreateChatAgent"/> 的九个参数，配置真源
/// （<see cref="ToolModel"/>）一加字段就要改四处，漏一处就出现"控制台能干活、别处不能"。</para>
///
/// <para><b>只搬参数，不改语义</b>：默认值全部沿用 <see cref="ToolModel"/>——技能/MCP/工具白名单/
/// 审批模式/工作模式都读配置，和原来逐字一致。调用方仍可显式覆盖（<c>autoApproveAllTools</c>、
/// <c>chatMode</c>、<c>stableHistoryDbKey</c>），这是给 CLI 用的：它没有 UI 能点审批，
/// 必须强制自动批准，否则需要审批的工具会被 fail-closed 全部拒绝。</para>
///
/// <para><b>为什么放 Core</b>：调用方分散在 LogModule（控制台）、ChatModule（聊天面板）、
/// Agent/AgentHost，其中前两个只引用 Core。放 Core 才能一处装配、多处复用，且不引入循环依赖。</para>
/// </summary>
public static class AgentProfile
{
    /// <summary>
    /// 建一个「聊天型」Agent：配置真源决定技能/MCP/工具集，调用方决定身份与历史。
    /// </summary>
    /// <param name="factory">Agent 工厂（来自 DI）。</param>
    /// <param name="tool">配置真源 <see cref="ToolModel"/>：技能/MCP/审批/工作模式都从这里读。</param>
    /// <param name="enabledTools">工具白名单；null 表示不限制（由工厂按工作模式给默认集）。</param>
    /// <param name="sessionIdProvider">
    /// 延迟取当前会话 id：Goal / 工作记忆 / 历史库都按它隔离。
    /// 用委托而不是直接传值，是为了切换会话时不重建 Agent。
    /// </param>
    /// <param name="name">Agent 名字（出现在日志与事件里，用于区分是哪个宿主在建）。</param>
    /// <param name="instructions">系统提示词。各宿主按自己的场景写，但都从同一份 SOP 派生。</param>
    /// <param name="approvalBroker">
    /// 审批经纪人：控制台/聊天面板传内联实现（卡片进会话流）；
    /// CLI 传 null —— 没有 UI 可点，靠 <paramref name="autoApproveAllTools"/> 放行。
    /// </param>
    /// <param name="stableHistoryDbKey">
    /// 稳定历史库 key：传会话 id 时，实例被 LRU 淘汰后重建仍能读回同一份历史；
    /// 不传则由工厂自己生成（一次性会话）。
    /// </param>
    /// <param name="autoApproveAllTools">
    /// null = 跟配置（<c>ToolModel.ApprovalMode == Auto</c>）；
    /// true = 强制绕过审批（CLI 无人值守时必须）；
    /// false = 强制走审批（即使配置里是 Auto）。
    /// </param>
    /// <param name="chatMode">null = 跟配置。</param>
    /// <remarks>
    /// 返回类型写成全限定名：Core 里存在一个叫 <c>IAgentService</c> 的**命名空间**
    /// （<c>Interfaces/IApiRepository.cs</c> 的 <c>namespace Core.IAgentService</c>），
    /// 在 <c>Core.Services</c> 下直接写类型名会被解析成命名空间（CS0118）。
    /// </remarks>
    public static Core.Interfaces.IAgentService CreateChat(
        IAgentFactory factory,
        ToolModel tool,
        IReadOnlyList<string>? enabledTools,
        Func<string?> sessionIdProvider,
        string name,
        string instructions,
        IToolApprovalBroker? approvalBroker = null,
        string? stableHistoryDbKey = null,
        bool? autoApproveAllTools = null,
        ChatMode? chatMode = null,
        bool? skillsEnabled = null,
        bool? mcpEnabled = null)
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));
        if (tool is null) throw new ArgumentNullException(nameof(tool));

        return factory.CreateChatAgent(
            name: name,
            instructions: instructions,
            IsSkillsEnabled: skillsEnabled ?? tool.IsSkillsEnabled,
            // MCP 默认跟配置；批处理 CLI 会显式传 false —— 握手慢，每条任务都等一遍不值
            IsMcpEnabled: mcpEnabled ?? tool.IsMcpEnabled,
            filterTools: enabledTools?.ToList(),
            sessionIdProvider: sessionIdProvider,
            autoApproveAllTools: autoApproveAllTools ?? tool.ApprovalMode == ToolApprovalMode.Auto,
            chatMode: chatMode ?? tool.ChatMode,
            // 不剔除"需要审批"的工具：审批由 broker / 自动批准兜住。
            // 一刀切剔除会让模型看不见这些能力，用户看到的是"它明明有终端工具却说不会"。
            excludeApprovalRequiredTools: false,
            approvalBroker: approvalBroker,
            stableHistoryDbKey: stableHistoryDbKey);
    }
}
