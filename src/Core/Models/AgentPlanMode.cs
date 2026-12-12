using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace Core.Models;

/// <summary>
/// 计划模式（plan mode）的开关与提示词段落。
///
/// ★★★ 2026-11-14：借鉴 DeepSeek Harness 的 plan 子系统，两个刻意的设计决策：
///
/// 1. **纯软指引**：计划模式只注入一段系统提示词（"不要动手，先出计划"），
///    不挂接沙箱/审批等硬约束。dsh 文档明确把这两者解耦——
///    软指引负责"引导"，硬约束（审批/沙箱）负责"兜底"，混在一个开关里
///    会出现「开了计划模式就以为写文件也被拦了」的错觉。
/// 2. **不进模型 transcript**：开关是内存状态（不落日志），切换只影响
///    「下一轮请求注入什么提示词」。退出走 <c>ExitPlanMode</c> 工具（走审批 = 用户评审）。
///
/// ★ 2026-11-14（P2-3）：PolicyText 由 const 改为**可配置**。
/// 原实现写死在代码里，改一句话要重新编译；现在支持 API 设置与
/// <c>logs/plan-policy.txt</c> 覆盖（AgentFactory 每次装配 Agent 时尝试加载）。
/// 找不到文件 / 内容非法一律回落默认值，绝不让配置把计划模式搞成空指引。
///
/// ★★★ 2026-11-15：开关**按会话隔离**（补齐「同类能力都隔离了、就 plan 没隔离」的不一致）。
/// 会话 id 由 <see cref="SetSessionIdProvider"/> 注册的委托延迟读取，与 todo / goal /
/// 工作记忆 / 会话日志**共用同一个委托**（AgentFactory 注入），切换会话不必重建 Agent。
/// 未注册委托（子 Agent、程序化调用方、单测）落到 <see cref="GlobalSessionKey"/> 全局槽，
/// 行为与改造前一致。PolicyText 是应用级配置，仍全局共享——它不该随会话变。
/// </summary>
public static class AgentPlanMode
{
    /// <summary>无会话 id 时使用的槽位。</summary>
    public const string GlobalSessionKey = "__global__";

    // 值无意义，只表示"该会话已开启"；关闭即移除，不留一堆 false 撑大字典。
    private static readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static string _policyText = DefaultPolicyText;
    private static volatile Func<string?>? _sessionIdProvider;

    /// <summary>策略文本上限：防止误把一整份文档塞进每轮请求的 Instructions。</summary>
    public const int MaxPolicyChars = 4000;

    /// <summary>注册「当前会话 id」的读取委托。传 null 回到全局槽。</summary>
    public static void SetSessionIdProvider(Func<string?>? provider) => _sessionIdProvider = provider;

    /// <summary>
    /// 当前会话 id（未注册委托时返回 null）。
    /// ★ 2026-11-17：供需要"按会话记账"的中间件复用同一个委托 —— 再注册一个 provider
    /// 就会出现两处不同步（切会话后一个变了另一个没变）。
    /// </summary>
    public static string? CurrentSessionId => _sessionIdProvider?.Invoke();

    private static string KeyOf(string? sessionId)
    {
        var raw = (sessionId ?? "").Trim();
        return raw.Length == 0 ? GlobalSessionKey : raw;
    }

    /// <summary>指定会话是否处于计划模式（不依赖全局委托，单测与排障用）。</summary>
    public static bool IsActiveFor(string? sessionId) => Active.ContainsKey(KeyOf(sessionId));

    /// <summary>指定会话设置开关。</summary>
    public static void SetFor(string? sessionId, bool active)
    {
        var key = KeyOf(sessionId);
        if (active) Active[key] = 1;
        else Active.TryRemove(key, out _);
    }

    /// <summary>当前会话是否处于计划模式（Provider / PlanTools 走这里）。</summary>
    public static bool IsActive => IsActiveFor(_sessionIdProvider?.Invoke());

    public static void Set(bool active) => SetFor(_sessionIdProvider?.Invoke(), active);

    /// <summary>当前开启计划模式的会话数（排障 / 单测用）。</summary>
    public static int ActiveSessionCount => Active.Count;

    /// <summary>清空全部开关（单测清理 / 重置）。</summary>
    public static void ResetAll() => Active.Clear();

    /// <summary>内置的默认软指引（配置为空 / 非法 / 超长时回落到这里）。</summary>
    public const string DefaultPolicyText =
        "[计划模式] 当前处于计划模式：你可以调研（读文件 / 联网搜索 / 读网页），" +
        "但**不得**修改文件、创建文件、执行脚本或调用任何有副作用的工具。" +
        "把你的计划整理为 Markdown（必须以 # 标题开头），完成后调用 ExitPlanMode 提交给用户评审。" +
        "用户批准后你才恢复执行权；驳回时按反馈继续规划，不要直接动手。";

    /// <summary>当前注入的软指引（启用时由 PlanModeContextProvider 每轮读取）。</summary>
    public static string PolicyText
    {
        get { lock (Gate) return _policyText; }
    }

    /// <summary>设置策略文本。空白或超长一律回落默认值——空指引比默认指引危险得多。</summary>
    public static void SetPolicy(string? text)
    {
        var trimmed = (text ?? "").Trim();
        lock (Gate)
            _policyText = trimmed.Length == 0 || trimmed.Length > MaxPolicyChars
                ? DefaultPolicyText
                : trimmed;
    }

    public static void ResetPolicy() => SetPolicy(null);

    /// <summary>
    /// 从文本文件加载策略（可选覆盖源）。文件不存在 / 读失败 / 内容非法 → false 且不改动当前值。
    /// </summary>
    public static bool TryLoadPolicyFrom(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;

            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text) || text.Trim().Length > MaxPolicyChars) return false;

            SetPolicy(text);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
