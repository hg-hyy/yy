namespace AgentHost.Tui;

/// <summary>Ctrl+C 两级语义的判定结果。</summary>
internal enum TuiCancelKind
{
    /// <summary>中止本轮（第一次按下，且本轮在跑）。</summary>
    AbortTurn,

    /// <summary>强制退出整个 REPL（空闲时按下，或连按窗口内的第二次）。</summary>
    ForceExit,
}

/// <summary>
/// Ctrl+C 两级语义的**纯判据**（2026-12-10）。
///
/// <para><b>为什么不再用 <c>turnCts == null</c> 判断"第二次"</b>：旧实现靠"第一次按下后
/// turn 约 41ms 内结束、turnCts 被置空"来让第二次走进退出分支。可一旦 agent 卡在死循环
/// （模型反复调同一个工具）里，协作式取消无法及时生效，turnCts 一直是同一个对象，
/// 用户每按一次都只得到"正在中止本轮；再按一次退出"，却永远退不掉——实测连按几十次。</para>
///
/// <para><b>新判据</b>：改成**时间窗口内的连按计数**。第一次按下中止本轮并记时刻；
/// 窗口内（<see cref="BurstWindow"/>）再按一次，无条件强制退出，与本轮是否已结束无关。
/// 这样即使回合彻底卡死，用户连按两次也一定能停。</para>
///
/// <para>纯函数、不碰 Console/CTS，便于单测覆盖时序边界（时钟回拨、边界值、空闲按下）。</para>
/// </summary>
internal static class TuiCancel
{
    /// <summary>连按判定窗口。3 秒足够覆盖"看到提示→再按一次"的人类反应，又不会误判两次独立意图。</summary>
    internal static readonly TimeSpan BurstWindow = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 判定这次 Ctrl+C 的语义。
    /// </summary>
    /// <param name="nowUtc">按下时刻（UTC）。</param>
    /// <param name="lastAbortUtc">上一次"中止本轮"的时刻；null 表示本会话还没按过。</param>
    /// <param name="turnRunning">当前是否有回合在跑。</param>
    internal static TuiCancelKind Decide(DateTime nowUtc, DateTime? lastAbortUtc, bool turnRunning)
    {
        // 窗口内的第二次：无条件强制退出（不依赖 turn 是否已结束）。
        // now >= t 防时钟回拨：系统时间倒退时不能把"很久以前"误判成连按。
        if (lastAbortUtc is { } t && nowUtc >= t && nowUtc - t <= BurstWindow)
            return TuiCancelKind.ForceExit;

        // 窗口外 / 没按过：回落到原语义——空闲退出，有回合则中止本轮。
        return turnRunning ? TuiCancelKind.AbortTurn : TuiCancelKind.ForceExit;
    }
}
