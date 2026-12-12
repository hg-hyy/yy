using System;
using System.Collections.Generic;
using System.Linq;
using Core.Models;

namespace Agent.Tools;

/// <summary>
/// ★★★ 2026-11-15 P2：子 Agent 工具授权的**单一真源**（纯函数，不碰 UI / 磁盘 / 注册表状态）。
///
/// <para>v1 语义：子 Agent 能力 = 父 UI 白名单 ∩ 定义声明。于是「主 Agent 只挂通用工具、
/// 领域工具归子 Agent」永远做不到 —— 聊天模式没勾扫描工具，派出去的安全扫描员就是个空壳。</para>
///
/// <para>P2 语义（默认）：<b>定义即授权</b>。frontmatter 的 <c>tools:</c> 本来就是用户手写并
/// 落盘的显式清单（注册表铁律：不给默认、缺 tools 直接拒绝加载），它比面板勾选更配当授权真源。
/// UI 勾选退为「父 Agent 的可见范围」，只决定主 Agent 这一轮能看到哪些 schema。</para>
///
/// <para>三道硬闸仍在，任何一道都能单独否决：
/// ① <c>DisabledTools</c> 工具级全局黑名单（主/子都拿不到）；
/// ② <c>SubAgentsDisabled</c> key 级停用（该定义的声明不进授权并集）；
/// ③ <c>SubAgentStrictWhitelist</c> 逃生开关（true = 回到 v1「父白名单子集」）。</para>
///
/// <para>为什么要独立成纯函数：授权判据散在构造期、装配期、实例期三处，各写一遍必然漂移；
/// 集中在一份可单测的文件里，契约套件再钉住三处都调用了它。</para>
/// </summary>
public static class SubAgentToolGrant
{
    private static readonly StringComparer Cmp = StringComparer.OrdinalIgnoreCase;

    /// <summary>归一化全局禁用名单（null → 空集；大小写不敏感）。</summary>
    public static IReadOnlySet<string> NormalizeDisabled(IEnumerable<string>? disabledTools)
        => new HashSet<string>(disabledTools ?? Array.Empty<string>(), Cmp);

    /// <summary>
    /// 所有「已加载且未被停用」的子 Agent 定义声明的工具名并集，减去全局禁用名单。
    /// <para>这个集合有两个用途：① 构造期决定哪些工具需要被反射生成（否则子 Agent 声明了
    /// SOS / 技能管理类工具也会因父白名单没勾而根本没被构造出来）；② 装配期决定 ToolPool。</para>
    /// </summary>
    public static IReadOnlySet<string> BuildGrantedNames(
        IEnumerable<AgentDescriptor>? agents,
        IEnumerable<string>? disabledKeys,
        IEnumerable<string>? disabledTools)
    {
        var deniedKeys = new HashSet<string>(disabledKeys ?? Array.Empty<string>(), Cmp);
        var blocked = NormalizeDisabled(disabledTools);
        var granted = new HashSet<string>(Cmp);

        foreach (var a in agents ?? Enumerable.Empty<AgentDescriptor>())
        {
            if (a == null || deniedKeys.Contains(a.Key)) continue;
            foreach (var t in a.Tools)
            {
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (!blocked.Contains(t)) granted.Add(t.Trim());
            }
        }
        return granted;
    }

    /// <summary>
    /// 构造期判定：这个工具值不值得反射生成 schema。
    /// null 白名单（UI 尚未同步的全量模式）= 全量；否则「父要」或「子定义声明」任一即可。
    /// </summary>
    public static bool MayConstruct(
        string toolName,
        IReadOnlyCollection<string>? parentFilter,
        IReadOnlySet<string> granted)
        => parentFilter == null
           || parentFilter.Contains(toolName, Cmp)
           || (granted?.Contains(toolName) ?? false);

    /// <summary>
    /// 装配期判定：某个真实构造出来的工具能否进入子 Agent 工具池。
    /// <para>fail-closed：全局禁用一律否决；不在授权并集里一律否决（不许「不认识就常挂」）；
    /// strict 模式额外要求它也在父白名单里。</para>
    /// </summary>
    public static bool IsPoolAllowed(
        string toolName,
        IReadOnlySet<string> granted,
        IReadOnlyCollection<string>? parentFilter,
        IReadOnlySet<string> blocked,
        bool strictWhitelist)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        if (blocked != null && blocked.Contains(toolName)) return false;
        if (granted == null || !granted.Contains(toolName)) return false;
        if (strictWhitelist && parentFilter != null && !parentFilter.Contains(toolName, Cmp)) return false;
        return true;
    }

    /// <summary>
    /// 从全量工具名单里挑出子 Agent 池成员（大小写不敏感、保持传入顺序）。
    /// 供目录 / 路由提示 / 日志共用同一份判据。
    /// </summary>
    public static IReadOnlyList<string> FilterPoolNames(
        IEnumerable<string> allNames,
        IReadOnlySet<string> granted,
        IReadOnlyCollection<string>? parentFilter,
        IReadOnlySet<string> blocked,
        bool strictWhitelist)
        => (allNames ?? Array.Empty<string>())
            .Where(n => IsPoolAllowed(n, granted, parentFilter, blocked, strictWhitelist))
            .ToArray();
}
