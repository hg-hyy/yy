namespace StudioTest;

/// <summary>
/// LRU / 释放时序测试必须**独占运行**（2026-12-04）。
///
/// <para><b>为什么</b>：<see cref="HostedAgentServiceTests"/> 里的断言是
/// 「构造线程 5 秒内起来」「释放 3 秒内完成」这类**调度时序**，而且用的是
/// <c>SpinWait.SpinUntil</c>（忙等，自己占着 CPU 不让）。
/// 并行全量（2800+ 条 + 后台 Task）时线程池一饿，被等的那个任务就永远等不到 ——
/// 表现为随机红一条、单跑却全绿。</para>
///
/// <para><b>为什么不改等待时间</b>：把 3s 提到 15s 只是把概率降低，
/// 忙等本身在并行下仍是负和（它抢 CPU，让被等者更难跑）。让这一类独占，
/// 是唯一不依赖"负载有多高"的解法。</para>
/// </summary>
[CollectionDefinition("HostedAgentTiming", DisableParallelization = true)]
public class HostedAgentTimingCollectionDefinition
{
}
