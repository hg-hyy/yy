using Xunit;

namespace StudioTest;

/// <summary>
/// 引擎管理器的状态是**进程级静态**的：<c>ConfigPathOverride</c>、<c>_owned</c>（moli）、
/// <c>_ownedChromium</c>。
///
/// <para><b>为什么要串行</b>：两个测试类并行跑时，A 类在 <c>Dispose</c> 里把
/// <c>ConfigPathOverride</c> 置回 null，B 类正读到一半的配置就变成"读真实数据根"⇒
/// 断言随机变红。实测（2026-12-06）：`BrowserEngineManagerTests.CommentsAndBlankLinesAreIgnored`
/// 在加上第二种引擎的测试类之后开始间歇失败，单独跑必过。</para>
/// </summary>
[CollectionDefinition("BrowserEngine", DisableParallelization = true)]
public class BrowserEngineCollectionDefinition
{
}
