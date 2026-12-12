using Core.Interfaces;
using System.Collections.Concurrent;

namespace Agent.Web;

/// <summary>一个会话的用量行。</summary>
internal sealed record UsageRow(
    string Key, int Requests, long InputTokens, long OutputTokens, long TotalTokens,
    DateTimeOffset FirstAt, DateTimeOffset LastAt);

/// <summary>总量。</summary>
internal sealed record UsageTotal(int Sessions, int Requests, long InputTokens, long OutputTokens, long TotalTokens);

/// <summary>快照。</summary>
internal sealed record UsageSnapshot(DateTimeOffset Since, UsageTotal Total, IReadOnlyList<UsageRow> Sessions);

/// <summary>
/// 按会话累计 token 用量（2026-11-22）。
///
/// <para><b>为什么需要</b>：多人共用一份模型 Key，"谁在烧钱、要不要扩容"必须能看到数 ——
/// 没有这个数，任何"该不该加配额/加 Key"的判断都是猜的。</para>
///
/// <para><b>数据从哪来</b>：<see cref="IAgentService.LastPromptTokens"/> /
/// <see cref="IAgentService.LastCompletionTokens"/>，由 <c>TokenMeter</c> 在每轮收口时回填。</para>
///
/// <para><b>边界（诚实说明）</b>：这是**进程内内存计数**，重启即清零，也不落盘。
/// 它回答的是"这台机器这次运行里各会话花了多少"，不是账期账单；
/// 真要按人计费得把数据落库（属于 L2 身份那块）。</para>
/// </summary>
internal static class SessionUsageTracker
{
    private sealed class Counter
    {
        public long InputTokens;
        public long OutputTokens;
        public int Requests;
        public DateTimeOffset FirstAt = DateTimeOffset.Now;
        public DateTimeOffset LastAt = DateTimeOffset.Now;
    }

    private static readonly ConcurrentDictionary<string, Counter> Counters = new(StringComparer.OrdinalIgnoreCase);
    private static readonly DateTimeOffset StartedAt = DateTimeOffset.Now;

    /// <summary>记录一轮结束时的用量。没有 usage 上报也计一次 requests（表示跑过一轮），但 token 记 0。</summary>
    public static void Record(string key, long inputTokens, long outputTokens)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        var counter = Counters.GetOrAdd(key, _ => new Counter());
        lock (counter)
        {
            counter.InputTokens += Math.Max(0, inputTokens);
            counter.OutputTokens += Math.Max(0, outputTokens);
            counter.Requests++;
            counter.LastAt = DateTimeOffset.Now;
        }
    }

    /// <summary>会话被删除时忘掉它的计数（否则这张表会跟着实例数一起只增不减）。</summary>
    public static void Forget(string key)
    {
        if (!string.IsNullOrWhiteSpace(key)) Counters.TryRemove(key, out _);
    }

    /// <summary>快照：总量 + 按总 token 降序的会话明细。</summary>
    public static UsageSnapshot Snapshot()
    {
        var rows = Counters
            .Select(kv =>
            {
                lock (kv.Value)
                {
                    return new UsageRow(
                        kv.Key,
                        kv.Value.Requests,
                        kv.Value.InputTokens,
                        kv.Value.OutputTokens,
                        kv.Value.InputTokens + kv.Value.OutputTokens,
                        kv.Value.FirstAt,
                        kv.Value.LastAt);
                }
            })
            .OrderByDescending(x => x.TotalTokens)
            .ToList();

        return new UsageSnapshot(
            StartedAt,
            new UsageTotal(
                rows.Count,
                rows.Sum(x => x.Requests),
                rows.Sum(x => x.InputTokens),
                rows.Sum(x => x.OutputTokens),
                rows.Sum(x => x.TotalTokens)),
            rows);
    }
}
