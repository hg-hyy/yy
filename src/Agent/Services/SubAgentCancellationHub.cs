using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Agent.Services;

/// <summary>
/// 全局登记"正在跑的后台子任务"的取消句柄（2026-11-05）。
///
/// <para><b>为什么需要全局登记</b>：异步委派（<c>StartSubAgent</c>）用的是独立 CTS，
/// 不挂在主对话的取消链上——用户点"停止"时主 Agent 停了，后台的 OCR / 翻译 / 绘图还在烧 token。
/// 但 <c>SubAgentHost</c> 是每次装配 Agent 时新建的，UI 层拿不到它，所以用一份进程级登记表做桥。</para>
///
/// <para><b>生命周期</b>：任务登记 → 结束（成功/失败/超时/取消）时注销；
/// 未注销的残留不会造成功能问题（再次 Cancel 是幂等的），只是占一个对象引用。</para>
/// </summary>
public static class SubAgentCancellationHub
{
    private static readonly ConcurrentDictionary<Guid, CancellationTokenSource> Running = new();

    /// <summary>登记一个取消句柄，返回用于注销的 id。</summary>
    public static Guid Register(CancellationTokenSource cts)
    {
        var id = Guid.NewGuid();
        if (cts != null) Running[id] = cts;
        return id;
    }

    /// <summary>任务结束时注销。</summary>
    public static void Unregister(Guid id) => Running.TryRemove(id, out _);

    /// <summary>取消所有仍在跑的后台子任务，返回实际触发取消的数量。</summary>
    public static int CancelAll()
    {
        var cancelled = 0;

        foreach (var kv in Running)
        {
            try
            {
                if (kv.Value.IsCancellationRequested) continue;
                kv.Value.Cancel();
                cancelled++;
            }
            catch
            {
                // 单个句柄取消失败不能影响其余任务
            }
        }

        return cancelled;
    }

    /// <summary>当前登记数（诊断用）。</summary>
    public static int RunningCount => Running.Count;
}
