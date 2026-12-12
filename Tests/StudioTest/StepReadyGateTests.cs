// ─────────────────────────────────────────────────────────────────────────────
// StepReadyGateTests —— 步骤就绪门（2026-10-30）
//
// 用户实测：「网络卡的时候存在问题，测试步骤太快，页面还没渲染」。
//
// 病根不在"没有 sleep"，而在**用固定 sleep 猜页面状态**：
// 旧实现里散落着 Task.Delay(300/500/600/800/1500)，都是按快网猜的数字；
// 网络一慢就必然不够，而调大了快网又白等。正确做法是问页面"你还在动吗"。
//
// 门本身是一段注入的 JS（MutationObserver），纯单元测试跑不了；
// 这里锁的是**边界行为**：没有页面时不能抛、配 0 必须能整体关掉、默认值必须合理。
// 真正的渲染判定交给实机验证（日志 `[就绪门] 步骤 N 前等待渲染稳定 Xms`）。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

// 会改静态配置，禁止与其它测试并行（铁律 31：共享状态的测试类同 Collection）
[Collection("Sequential-ReadyGate")]
public class StepReadyGateTests
{
    [Fact]
    public async Task AwaitPageReady_ShouldReturnZero_WhenNoPageBound()
    {
        // 没绑定页面（还没 start / 已 stop）时不能抛，否则每步都会炸
        var tools = new PlaywrightTools(null!);
        (await tools.AwaitPageReadyAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AwaitPageReady_ShouldReturnZero_WhenGateDisabledByMaxWait()
    {
        int oldQuiet = PlaywrightTools.StepReadyQuietMs;
        int oldMax = PlaywrightTools.StepReadyMaxWaitMs;
        try
        {
            PlaywrightTools.StepReadyMaxWaitMs = 0;      // 0 = 关闭
            var tools = new PlaywrightTools(null!);
            (await tools.AwaitPageReadyAsync()).Should().Be(0);
        }
        finally
        {
            PlaywrightTools.StepReadyQuietMs = oldQuiet;
            PlaywrightTools.StepReadyMaxWaitMs = oldMax;
        }
    }

    [Fact]
    public async Task AwaitPageReady_ShouldReturnZero_WhenGateDisabledByQuiet()
    {
        int oldQuiet = PlaywrightTools.StepReadyQuietMs;
        try
        {
            PlaywrightTools.StepReadyQuietMs = 0;        // 0 = 关闭
            var tools = new PlaywrightTools(null!);
            (await tools.AwaitPageReadyAsync()).Should().Be(0);
        }
        finally
        {
            PlaywrightTools.StepReadyQuietMs = oldQuiet;
        }
    }

    [Fact]
    public void Defaults_ShouldBeSane()
    {
        // 静默窗口必须 > 0：为 0 等于门失效
        PlaywrightTools.StepReadyQuietMs.Should().BeGreaterThan(0);
        // 上限必须远大于静默窗口，否则慢网永远只会撞上限、等于固定 sleep
        PlaywrightTools.StepReadyMaxWaitMs.Should().BeGreaterThan(PlaywrightTools.StepReadyQuietMs * 5);
        // 上限也不能无边界：一轮几十步，8s 已经是"页面彻底卡死"的容忍线
        PlaywrightTools.StepReadyMaxWaitMs.Should().BeLessThanOrEqualTo(15000);
    }
}
