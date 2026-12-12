using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 生成期输入队列（2026-12-10，对齐 Claude Code 的 Enter 排队 + Esc 中断）。
///
/// <para>这两条判据是交互契约：Enter 只排队不打断，Esc 中断并立即送出；
/// 空行不算排队（否则连按回车会灌一堆空消息）。</para>
/// </summary>
public class TuiMessageQueueTests
{
    [Fact]
    public void Enter_queues_in_input_order()
    {
        var q = new TuiMessageQueue();
        q.Enqueue("第一条").Should().BeTrue();
        q.Enqueue("第二条").Should().BeTrue();
        q.Enqueue("第三条").Should().BeTrue();

        q.Drain().Should().Equal("第一条", "第二条", "第三条");
        q.Count.Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void Empty_lines_are_not_queued(string? text)
    {
        var q = new TuiMessageQueue();
        q.Enqueue(text).Should().BeFalse();
        q.Count.Should().Be(0);
    }

    [Fact]
    public void Drain_at_turn_end_sends_everything_in_order()
    {
        var q = new TuiMessageQueue();
        q.Enqueue("A"); q.Enqueue("B");

        // 轮次结束：全部按输入顺序送出
        q.Drain().Should().Equal("A", "B");
    }

    [Fact]
    public void Interrupt_sends_queued_then_nothing_else()
    {
        var q = new TuiMessageQueue();
        q.Enqueue("排队1"); q.Enqueue("排队2");

        // Esc：保留排队内容并立即送出
        q.DrainForInterrupt().Should().Equal("排队1", "排队2");
    }

    [Fact]
    public void Interrupt_with_empty_queue_sends_the_draft()
    {
        var q = new TuiMessageQueue();

        // 没有排队时，Esc 送草稿（用户打到一半没回车的字），否则 Esc 白按
        q.DrainForInterrupt("我打到一半的话").Should().Equal("我打到一半的话");
    }

    [Fact]
    public void Interrupt_prefers_queue_over_draft()
    {
        var q = new TuiMessageQueue();
        q.Enqueue("已排队");

        // 已有排队时草稿不重复发（草稿的内容其实已作为排队行提交过了）
        q.DrainForInterrupt("草稿").Should().Equal("已排队");
    }

    [Fact]
    public void Empty_interrupt_sends_nothing()
    {
        var q = new TuiMessageQueue();
        q.DrainForInterrupt().Should().BeEmpty();
        q.DrainForInterrupt("   ").Should().BeEmpty();
    }

    [Fact]
    public void Clear_drops_pending_messages_for_session_switch()
    {
        var q = new TuiMessageQueue();
        q.Enqueue("旧会话的排队");
        q.Clear();
        q.Drain().Should().BeEmpty();
    }
}
