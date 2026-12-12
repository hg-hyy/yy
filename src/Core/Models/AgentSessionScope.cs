namespace Core.Models;

/// <summary>
/// **当前运行所属的会话 id**（2026-11-30）。
///
/// <para><b>为什么不能只靠 <see cref="AgentPlanMode.CurrentSessionId"/></b>：那是一个
/// <b>进程级静态委托</b>（`SetSessionIdProvider`），后构造的 Agent 会把前面的覆盖掉。
/// 桌面端只有一个 Agent，看不出问题；Web 宿主是**多会话并存**（每个 key 一个
/// `AgentService`），于是最后一个构造的实例决定了全局值 ⇒ 会话 A 的一轮里，
/// 工具读到的可能是会话 B 的 id。</para>
///
/// <para><b>后果不是"记错账"这么轻</b>：窗口轮换的笔记按会话 id 分目录，
/// 读笔记的工具会拿着 B 的 id 去读 ⇒ A 能看到 B 的对话原文。</para>
///
/// <para><b>做法</b>：<see cref="AgentService"/> 在每次运行的入口用
/// <see cref="Use"/> 立一个 <see cref="AsyncLocal{T}"/> 作用域（随 await 流下去），
/// 工具优先读它，读不到才回落静态委托（程序化调用方 / 单测 / 子 Agent 的旧路径）。
/// 与 `ScopedUser`/`ScopedWorkspace`/`ResourceOwner` 同一套模式。</para>
/// </summary>
public static class AgentSessionScope
{
    private static readonly AsyncLocal<string?> CurrentValue = new();

    /// <summary>当前运行所属会话；不在运行作用域内返回 null。</summary>
    public static string? Current => CurrentValue.Value;

    /// <summary>
    /// ★★★ 2026-12-04：**作用域优先、全局兜底**的统一取法。
    ///
    /// <para><b>为什么要统一成一个入口</b>：作用域是 2026-11-30 才引入的，此前全仓都读
    /// <see cref="AgentPlanMode.CurrentSessionId"/>（进程级静态）。迁移时只改了记账中间件与
    /// 上下文笔记工具，工具侧（只读命令授权、死信、任务账）仍在读全局 —— 而
    /// <c>SendStreamingImplAsync</c> 又**没有建立作用域**，于是桌面/Web 的流式主路径上
    /// <see cref="Current"/> 恒为 null，所有"已迁移"的地方也一起退回全局。</para>
    ///
    /// <para>两处修复必须同时成立才有意义：① 流式入口建作用域；② 所有取会话 id 的地方
    /// 走本属性（而不是各自 <c>Scope.Current ?? 全局</c> 抄一遍 —— 抄漏一处就是今天这个局面）。</para>
    /// </summary>
    public static string? Effective => Current ?? AgentPlanMode.CurrentSessionId;

    /// <summary>在作用域内把会话 id 设为 <paramref name="sessionId"/>；Dispose 恢复原值。</summary>
    public static IDisposable Use(string? sessionId)
    {
        var previous = CurrentValue.Value;
        CurrentValue.Value = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        return new ScopeToken(previous);
    }

    private sealed class ScopeToken(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CurrentValue.Value = previous;
        }
    }
}
