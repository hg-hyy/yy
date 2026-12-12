namespace StudioTest;

/// <summary>
/// 改静态 <see cref="Core.Models.GrillMode"/> 状态（以及顺带改 <c>DataRoot.Override</c>）的测试
/// 必须**独占运行**（2026-12-11）。
///
/// <para><b>问题</b>：<c>GrillMode.Sessions</c> 是进程级静态字典，而两个测试类都会在构造函数里
/// <c>ResetAll()</c> —— 并行跑时一方的 Reset 会把另一方刚 <c>Start</c> 的会话清掉，
/// 表现为"单跑全绿、全量偶发红"，且错误信息（找不到会话）与真实原因（被别的测试清了）无关。</para>
///
/// <para>与 <see cref="AppDataRootCollectionDefinition"/> 同一个思路：把"改全局的那一组"
/// 标成独占，比给每个用例加锁更不容易漏。锁定卡测试还要改 <c>DataRoot.Override</c>
/// 指向临时目录，同样需要独占。</para>
/// </summary>
[CollectionDefinition("GrillModeState", DisableParallelization = true)]
public class GrillModeStateCollectionDefinition
{
}
