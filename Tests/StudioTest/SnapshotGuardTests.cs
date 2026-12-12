using System.Collections.Generic;
using System.Linq;
using Agent.Providers;
using FluentAssertions;
using MEAI = Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 历史读取侧快照护栏（2026-12-11）。守"历史里的旧时效结论不得当事实引用"的通用判据。
/// </summary>
public class SnapshotGuardTests
{
    private static MEAI.ChatMessage Assistant(string text, bool annotated = false)
    {
        var body = annotated ? SnapshotMarker.Annotate(text, System.DateTimeOffset.Now) : text;
        return new MEAI.ChatMessage(MEAI.ChatRole.Assistant, body);
    }

    [Fact]
    public void Inserts_guard_when_history_has_annotated_conclusion()
    {
        var history = new List<MEAI.ChatMessage>
        {
            new(MEAI.ChatRole.User, "物联网最新版本？"),
            Assistant("最新版本是 V2.38.261012", annotated: true),
        };

        var result = SnapshotGuard.Apply(history);

        result.Should().HaveCount(3);
        result[0].Role.Should().Be(MEAI.ChatRole.System);
        var text = string.Join("", result[0].Contents.OfType<MEAI.TextContent>().Select(c => c.Text));
        text.Should().Contain("历史快照护栏");
        text.Should().Contain("禁止当作当前事实");
        text.Should().Contain("必须先用工具");
        // 原消息完整保留、顺序不变
        result[1].Text.Should().Be("物联网最新版本？");
    }

    [Fact]
    public void No_annotated_history_is_untouched()
    {
        var history = new List<MEAI.ChatMessage>
        {
            new(MEAI.ChatRole.User, "你好"),
            Assistant("你好，我是助手"),
        };

        var result = SnapshotGuard.Apply(history);

        result.Should().BeSameAs(history, "没有快照标注时不复制、不插入，零开销");
    }

    [Fact]
    public void Annotation_in_user_message_does_not_trigger()
    {
        // 标注只可能来自 assistant；用户消息里出现同样文字不算历史快照结论
        var history = new List<MEAI.ChatMessage>
        {
            new(MEAI.ChatRole.User, "【当时快照 2026-12-11】这是用户自己打的"),
        };

        SnapshotGuard.Apply(history).Should().BeSameAs(history);
    }

    [Fact]
    public void Applying_twice_is_idempotent()
    {
        var history = new List<MEAI.ChatMessage>
        {
            Assistant("最新版本是 V2.38.261012", annotated: true),
        };

        var once = SnapshotGuard.Apply(history);
        var twice = SnapshotGuard.Apply(once);

        twice.Should().HaveCount(2, "重复注入不能每轮叠一条声明（每轮都发=白付 token）");
    }

    [Fact]
    public void Empty_history_is_untouched()
    {
        var empty = new List<MEAI.ChatMessage>();
        SnapshotGuard.Apply(empty).Should().BeEmpty();
    }
}
