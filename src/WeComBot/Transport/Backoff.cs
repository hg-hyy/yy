namespace WeComBot.Transport;

/// <summary>
/// 重连退避（2026-12-10）。
///
/// <para><b>为什么是纯函数</b>：退避策略最容易写错（次数算错、抖动算错、上限没夹），
/// 而它在真实环境里只会在"服务端抽风"时暴露 —— 那时候再排查已经来不及。
/// 抽成纯函数就能把每条边界钉死在单测里。</para>
///
/// <para><b>为什么加抖动</b>：多个实例（测试/生产两套机器人，或以后多租户）同时断线时，
/// 固定退避会让它们在同一毫秒一起重连，把服务端再打挂一次。</para>
/// </summary>
public static class Backoff
{
    /// <summary>首次重连等待（1 秒，与官方 Node SDK 的 1s→2s→4s 对齐）。</summary>
    public const int BaseDelayMs = 1000;

    /// <summary>退避上限（30 秒）。再久就没意义了 —— 用户会以为 bot 死了。</summary>
    public const int MaxDelayMs = 30_000;

    /// <summary>
    /// 第 <paramref name="attempt"/> 次重连该等多久（attempt 从 1 开始）。
    /// <para>1s → 2s → 4s → 8s → 16s → 30s（封顶）。</para>
    /// </summary>
    /// <param name="jitter">
    /// 抖动比例（0~0.5）。0 = 不抖（单测用）；默认 0.2 ⇒ 实际等待是 [80%, 120%] 的基准值。
    /// </param>
    public static TimeSpan Delay(int attempt, double jitter = 0.2, Random? random = null)
    {
        if (attempt <= 0) attempt = 1;

        // 用 double 算再夹：attempt 很大时 1L << attempt 会溢出成负数
        var raw = BaseDelayMs * Math.Pow(2, Math.Min(attempt - 1, 10));
        var capped = Math.Min(raw, MaxDelayMs);

        if (jitter > 0)
        {
            var rnd = random ?? Random.Shared;
            var factor = 1 + (rnd.NextDouble() * 2 - 1) * Math.Clamp(jitter, 0, 0.5);
            capped *= factor;
        }

        return TimeSpan.FromMilliseconds(Math.Max(50, Math.Min(capped, MaxDelayMs)));
    }
}
