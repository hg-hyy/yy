using Agent.Tools;
using Core.Services;
using FluentAssertions;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest;

/// <summary>
/// 多 Agent 共享工作区（黑板）的回归锁。
///
/// 它存在的理由：命令桥只能传"继续/跳过/中止"，传不了"哪几条用例挂了、错误原文是什么"。
/// 报告侧要么去猜，要么再问一遍用户。黑板把事实放在中间，谁都能读。
/// </summary>
public class SharedWorkspaceTests
{
    [Fact]
    public void Post_ThenRead_ShouldReturnContentWithAuthor()
    {
        var ws = new SharedWorkspace();
        ws.Post(null, "execution/summary", "3 条通过 / 1 条失败", "TestAgent").Should().BeTrue();

        var text = ws.Read(null, "execution/summary");
        text.Should().NotBeNull();
        text.Should().Contain("3 条通过").And.Contain("TestAgent");
    }

    [Fact]
    public void Post_ShouldOverwriteSameSlot_NotAppend()
    {
        var ws = new SharedWorkspace();
        ws.Post(null, "execution/summary", "第一版", "TestAgent");
        ws.Post(null, "execution/summary", "第二版", "TestAgent");

        var snap = ws.Snapshot(null);
        snap.Should().Contain("第二版");
        snap.Should().NotContain("第一版", "同一槽位是覆盖语义，否则执行进度会无限膨胀");
    }

    [Fact]
    public void Snapshot_ShouldKeepMultipleSlots_AndTagThem()
    {
        var ws = new SharedWorkspace();
        ws.Post(null, "execution/summary", "跑了 4 条", "TestAgent");
        ws.Post(null, "execution/failures", "步骤7：期望'提交成功' 实际'必填项未填'", "TestAgent");

        var snap = ws.Snapshot(null);
        snap.Should().Contain("execution/summary").And.Contain("execution/failures");
    }

    [Fact]
    public void Post_ShouldRejectEmptyKeyOrContent()
    {
        var ws = new SharedWorkspace();
        ws.Post(null, "", "x").Should().BeFalse();
        ws.Post(null, "k", "  ").Should().BeFalse();
        ws.IsEmpty(null).Should().BeTrue();
    }

    [Fact]
    public void Post_ShouldTruncateOversizedContent()
    {
        var ws = new SharedWorkspace();
        ws.Post(null, "log", new string('x', SharedWorkspace.MaxEntryChars + 500));

        ws.Read(null, "log")!.Length.Should()
          .BeLessThan(SharedWorkspace.MaxEntryChars + 100, "单条超长必须截断，别把别人的上下文挤爆");
    }

    [Fact]
    public void Snapshot_ShouldKeepNewestWhenOverBudget_AndSaySo()
    {
        var ws = new SharedWorkspace();
        for (int i = 0; i < 10; i++)
            ws.Post(null, $"slot/{i}", new string('y', 900));

        var snap = ws.Snapshot(null, 2000);
        snap.Should().Contain("未列出", "截断必须明说，否则读的一方以为那就是全部");
        snap.Length.Should().BeLessThan(4000);
    }

    [Fact]
    public void RemoveAndClear_ShouldWork()
    {
        var ws = new SharedWorkspace();
        ws.Post(null, "a", "1");
        ws.Post(null, "b", "2");

        ws.Remove(null, "a").Should().BeTrue();
        ws.Read(null, "a").Should().BeNull();
        ws.IsEmpty(null).Should().BeFalse();

        ws.Clear(null);
        ws.IsEmpty(null).Should().BeTrue();
        ws.Snapshot(null).Should().BeEmpty();
    }

    [Fact]
    public void Conversations_ShouldBeIsolated()
    {
        var ws = new SharedWorkspace();
        ws.Post("conv-a", "k", "A 的内容");
        ws.Post("conv-b", "k", "B 的内容");

        ws.Read("conv-a", "k").Should().Contain("A 的内容");
        ws.Read("conv-b", "k").Should().Contain("B 的内容");
    }

    [Fact]
    public void Tools_ShouldShareOneBoard_AndSignOwnEntries()
    {
        var ws = new SharedWorkspace();
        var testAgent = new SharedWorkspaceTools(ws, static () => null, "TestAgent");
        var chatAgent = new SharedWorkspaceTools(ws, static () => null, "ChatAgent");

        testAgent.PostWorkspace("execution/summary", "4 条：3 通过 1 失败").Should().Contain("已写入");

        // 指挥侧读到执行侧写的事实
        var read = chatAgent.ReadWorkspace("execution/summary");
        read.Should().Contain("3 通过").And.Contain("TestAgent", "读回时要能分清是谁写的");
    }

    [Fact]
    public void Tools_ShouldExposeExactlyTwoFunctions_WithStableNames()
    {
        var tools = new SharedWorkspaceTools(new SharedWorkspace(), static () => null, "TestAgent")
                    .AsFunctions().Select(f => f.Name).ToArray();

        // 名字进的是工具白名单与提示词，改名会被 verify-* 和 SOP 一起漏掉
        tools.Should().BeEquivalentTo(["ReadWorkspace", "PostWorkspace"]);
    }

    [Fact]
    public void Tools_ShouldBeThreadSafe_UnderParallelWrites()
    {
        var ws = new SharedWorkspace();
        var tools = new SharedWorkspaceTools(ws, static () => null, "TestAgent");

        Parallel.For(0, 200, i => tools.PostWorkspace($"slot/{i % 8}", $"第 {i} 次"));

        ws.IsEmpty(null).Should().BeFalse();
        ws.Snapshot(null).Should().NotBeNull();
    }
}
