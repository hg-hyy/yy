namespace StudioTest;

/// <summary>
/// 数据根相关的测试必须**独占运行**（2026-12-04）。
///
/// <para><b>问题</b>：<c>DataRoot.Override</c> / <c>TESTSTUDIO_DATA_ROOT</c> 是**进程级静态**，
/// 而 <c>AppLogFiles.LogsDirectory</c> 这类入口每次调用都重新读它。此前 `[Collection("AppDataRoot")]`
/// 只是同名隐式分组 —— collection 内部串行，但**整个 collection 仍可与其他测试并行**。
/// 于是重定向生效的那几百毫秒里，`RuntimeLogTests` / `DeadLetterTests` 读到的日志目录
/// 突然变成 <c>ts-rebase-xxxx</c>，断言全红（单跑却 8/8 通过）。</para>
///
/// <para><b>为什么是 DisableParallelization 而不是给每个测试加 Override</b>：
/// 读数据根的测试远多于写它的（任何读日志/死信/会话的用例都算），
/// 逐个 Override 既啰嗦又会漏；把"改全局的那一组"标成独占，是唯一不依赖枚举的解法。</para>
///
/// <para><b>代价</b>：全量并行会在这组测试上退化为串行。它们的总耗时约 10 秒，
/// 换来的是"并行全量与串行全量结果一致" —— 值得。</para>
/// </summary>
[CollectionDefinition("AppDataRoot", DisableParallelization = true)]
public class AppDataRootCollectionDefinition
{
}
