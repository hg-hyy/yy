using System.Collections.Concurrent;

namespace Agent.Middlewares;

/// <summary>
/// ★ 2026-11-14（借鉴 Agent-Reach 的 backend_health 熔断）：同一工具连续瞬时失败 N 次后
/// 暂停一段时间，期间直接返回「Busy」而不再真正执行。
///
/// <para><b>为什么需要</b>：模型遇到连续超时/上游异常时最容易做的动作就是原样再调一次
/// （尤其是 Playwright 等待类工具）。每多一轮 = 一次完整的 LLM 往返（输入 5k token 起步），
/// 用户不在场会静默烧穿预算。已有的 <c>RepairToolCallBudget</c> 只限「AI 自愈窗口内的总调用数」，
/// 不限「同一个工具反复失败」这一形态。</para>
///
/// <para><b>边界</b>：只对 <see cref="Core.Models.ToolError.CountsTowardsBreaker"/> 为真的类型计数
/// （超时 / 上游异常）。参数错、元素找不到不计——那可能是模型正在试不同方式，
/// 熔断掉反而让它没法自救。</para>
/// </summary>
internal static class ToolFailureBreaker
{
    /// <summary>连续瞬时失败达到该次数即熔断。3 次约等于「确认不是一次抖动」。</summary>
    public const int Threshold = 3;

    /// <summary>冷却时长（秒）。到点后放行一次；再失败立即重新熔断。</summary>
    public const int CooldownSeconds = 60;

    private static readonly ConcurrentDictionary<string, (int Count, DateTime Until)> State =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>该工具是否处于熔断窗口；<paramref name="remainingSeconds"/> 为剩余秒数。</summary>
    public static bool TryGetBlocked(string tool, out int remainingSeconds)
    {
        remainingSeconds = 0;
        if (string.IsNullOrEmpty(tool) || !State.TryGetValue(tool, out var entry)) return false;

        var left = entry.Until - DateTime.UtcNow;
        if (left <= TimeSpan.Zero) return false;

        remainingSeconds = Math.Max(1, (int)Math.Ceiling(left.TotalSeconds));
        return true;
    }

    /// <summary>成功一次即清零——只有「连续」失败才熔断。</summary>
    public static void Success(string tool)
    {
        if (!string.IsNullOrEmpty(tool)) State.TryRemove(tool, out _);
    }

    /// <summary>记一次瞬时失败；达到阈值后开窗。</summary>
    public static void Fail(string tool)
    {
        if (string.IsNullOrEmpty(tool)) return;

        var now = DateTime.UtcNow;
        State.AddOrUpdate(
            tool,
            _ => (1, DateTime.MinValue),
            (_, old) =>
            {
                // 已在窗口内：保持原窗口，不累加（否则用户多点几次会把冷却无限延长）
                if (old.Until > now) return old;

                var count = old.Count + 1;
                return count >= Threshold
                    ? (count, now.AddSeconds(CooldownSeconds))
                    : (count, DateTime.MinValue);
            });
    }

    /// <summary>测试用：清空全部状态。</summary>
    internal static void Reset() => State.Clear();
}
