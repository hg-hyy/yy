using Agent.Media;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// WebM **流式形态**的容器解析（2026-12-01 审计）。
///
/// <para><b>要钉住的是什么</b>：<c>MediaRecorder</c> 分片录制 / WebRTC 落地时，<c>Segment</c>
/// 与每个 <c>Cluster</c> 的长度字段都是"未知"（size 全 1），语义是"内容直到父级结尾"。
/// 旧实现对此**递归**处理 —— 于是 Cluster(n+1) 变成 Cluster(n) 的子节点，遍历深度随
/// Cluster 数线性增长，撞到 <c>DepthLimit(8)</c> 之后剩下的包被**静默丢弃**：
/// 60 秒的录音只解出前 7 秒，函数还返回 true。</para>
///
/// <para>容器由 <see cref="TestWebm.RemuxIntoUnknownSizeClusters"/> 用真实夹具重组，
/// 音频块原样搬 —— 所以"解出来还是 440Hz、时长还是全部"仍然是对声音本身的断言。</para>
/// </summary>
public class WebmStreamingContainerTests
{
    [Fact]
    public void UnknownSizeClusters_AreAllDecoded_NotJustTheFirstEight()
    {
        var source = File.ReadAllBytes(TestWebm.FixturePath("tone-1s.webm"));

        // 20 个未知长度 Cluster × 3 个 60ms 的 Opus 包 ≈ 3.6 秒
        var streamed = TestWebm.RemuxIntoUnknownSizeClusters(source, clusters: 20, blocksPerCluster: 3);

        AudioTranscoder.TryToWav(streamed, "audio/webm", out var wav, out var error, out var truncated)
            .Should().BeTrue(error);

        truncated.Should().BeFalse("3.6 秒远没到 180 秒上限，被标成截断就说明解错了");

        var seconds = TestWebm.ReadPcm(wav).Length / 16_000.0;
        seconds.Should().BeInRange(3.2, 4.0,
            "每个包 60ms；深度上限切断时只剩前 8 个 Cluster（~1.4 秒）");
    }
}
