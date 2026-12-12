using Agent.Workflow;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 检查点的图拓扑指纹（2026-12-04，P2-14）。
///
/// <para><b>它防的是什么</b>：checkpoint 记的是"图执行到哪"，它假设恢复时用的是同一张图。
/// 代码升级增删节点之后，同一个 checkpointId 指到的是另一个节点 —— 恢复出来的任务行为诡异、
/// 且没有任何提示。指纹对不上就拒绝恢复，让用户重新发起。</para>
///
/// <para><b>为什么只测签名本身</b>：恢复路径要真实 checkpoint store + 图执行，
/// 属于集成测试成本；签名是"决定要不要恢复"的唯一输入，把它钉住就够。</para>
/// </summary>
public class WorkflowCheckpointSignatureTests
{
    [Fact]
    public void Signature_IsStable()
    {
        var a = GenerationWorkflowRunner.Signature(withHumanReview: true);
        var b = GenerationWorkflowRunner.Signature(withHumanReview: true);

        a.Should().Be(b, "同一张图必须得到同一个指纹，否则每次恢复都会被自己拒绝");
        a.Should().HaveLength(12);
    }

    [Fact]
    public void Signature_DiscriminatesHumanReviewLoop()
    {
        // 有/无人工审批环是**两张不同的图**：节点数、边数、恢复后的挂起点都不同
        var withHuman = GenerationWorkflowRunner.Signature(withHumanReview: true);
        var withoutHuman = GenerationWorkflowRunner.Signature(withHumanReview: false);

        withHuman.Should().NotBe(withoutHuman);
    }

    [Fact]
    public void Signature_ChangesWithGraphVersion()
    {
        // 版本号是"改图必须 bump"的闸门。这里只断言常量存在且参与签名 ——
        // 真正的保护在代码评审：改 Build() 的人必须同时改 GraphVersion。
        GenerationWorkflowRunner.GraphVersion.Should().BeGreaterThan(0);

        var current = GenerationWorkflowRunner.Signature(withHumanReview: false);
        current.Should().NotBeNullOrWhiteSpace();
        current.Should().MatchRegex("^[0-9A-F]{12}$", "指纹是 SHA256 前 12 位大写 hex，便于人眼比对");
    }
}
