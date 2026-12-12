namespace StudioTest;

/// <summary>
/// 改静态 <see cref="Core.Models.ReviewProtocol"/> 会话状态的测试必须独占运行（2026-12-11）。
///
/// <para>与 <see cref="GrillModeStateCollectionDefinition"/> 同一个理由：会话表是进程级静态字典，
/// 构造函数里的 <c>ResetAll()</c> 会把并行跑的另一方刚 <c>Begin</c> 的评审清掉，
/// 表现为"单跑全绿、全量偶发红"，而错误信息（找不到会话）与真实原因无关。</para>
/// </summary>
[CollectionDefinition("ReviewState", DisableParallelization = true)]
public class ReviewStateCollectionDefinition
{
}
