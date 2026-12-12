// ─────────────────────────────────────────────────────────────────────────────
// UiPerfTests —— 2026-11-15 P0 的运行时行为回归
//
// verify-ui-perf 钉的是「代码形状」，这里钉的是「形状真的按预期工作」：
//   · ChatItem 三条真源：流式期排版冻结、结束态一次性切、历史消息立刻可渲染；
//   · 流式预览：剥标记 + 超长限窗口；
//   · 审批截断、字符预算计入工具回执、日志队列顺序与不丢行。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Providers;
using Agent.Services;
using ChatModule.Helpers;
using Core.Models;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Shared.Helpers;
using Core.Helpers;
using System.IO;
using Xunit;

namespace StudioTest;

public class UiPerfTests
{
    [Fact]
    public void ChatItem_StreamingFreezesLayout_ButKeepsDataFresh()
    {
        var item = new ChatItem { Role = "AI", IsStreaming = true };

        item.Content = "# 标题\n**加粗** 正文";
        item.Content.Should().Contain("加粗");                 // 数据真源照常更新
        item.RenderedMarkdown.Should().BeEmpty();             // 排版真源冻结 ⇒ 不重解析

        item.Content = "# 标题\n**加粗** 正文（更长）";
        item.RenderedMarkdown.Should().BeEmpty();

        item.IsStreaming = false;
        item.RenderedMarkdown.Should().Be(item.Content);       // 结束时只切这一次
    }

    [Fact]
    public void ChatItem_NonStreamingAndHistoryMessagesRenderImmediately()
    {
        var user = new ChatItem { Role = "User", Content = "普通消息" };
        user.RenderedMarkdown.Should().Be("普通消息");

        var system = new ChatItem { Role = "System", Content = "系统提示", IsStreaming = true };
        system.RenderedMarkdown.Should().Be("系统提示");       // 非 AI 气泡不受流式冻结影响
    }

    [Fact]
    public void MarkdownPlainText_StripsMarkersWithoutLosingWords()
    {
        var text = MarkdownPlainText.ToReadable(
            "# 标题\n\n**加粗** 与 `代码` 和 [链接](https://example.com/a)\n\n- 列表项");

        text.Should().Contain("标题").And.Contain("加粗").And.Contain("代码")
            .And.Contain("链接").And.Contain("列表项");
        text.Should().NotContain("**").And.NotContain("](").And.NotContain("# 标题");
    }

    [Fact]
    public void MarkdownPlainText_LongReplyIsWindowed()
    {
        var preview = MarkdownPlainText.ToReadable(new string('x', 20_000));

        preview.Length.Should().BeLessThan(MarkdownPlainText.MaxSourceChars);
        preview.Should().Contain("完成后显示完整排版");
        MarkdownPlainText.ToReadable(null).Should().BeEmpty();
    }

    [Fact]
    public void TruncateForApproval_ShortTextUntouched_LongTextCapped()
    {
        AgentService.TruncateForApproval("echo hi").Should().Be("echo hi");
        AgentService.TruncateForApproval(null).Should().BeEmpty();

        var cut = AgentService.TruncateForApproval(new string('a', 9_000));
        cut.Length.Should().BeLessThan(AgentService.MaxApprovalPreviewChars + 200);
        cut.Should().Contain("仅显示前");
    }

    [Fact]
    public void TrimToBudget_CountsToolResultPayload()
    {
        // 旧口径把 tool 消息算成 0+32 字符 ⇒ 这三条全能塞进 200 预算；
        // 新口径把 5000 字符回执计入 ⇒ 更早触发裁剪（并因配对补偿多留一条）。
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Assistant, new string('a', 60)),
            new(ChatRole.User, "question"),
            new(ChatRole.Tool, new List<AIContent>
            {
                new FunctionResultContent("c1", new string('r', 5_000)),
            }),
        };

        var kept = VectorChatHistoryProvider.TrimToBudget(messages, 200);

        kept.Count.Should().BeLessThan(3, "工具回执的字符成本必须进入预算账本");
        kept.Should().Contain(messages[2], "至少保留本轮最新结果");
    }

    [Fact]
    public void AppLogFiles_QueuePreservesOrderAndNeverDropsLines()
    {
        const string name = "_studio_test_ui_perf.log";
        string path = AppLogFiles.PathOf(name);
        if (File.Exists(path)) File.Delete(path);

        try
        {
            AppLogFiles.AppendLine(name, "UI_PERF_L1");
            AppLogFiles.AppendLines(name, new[] { "UI_PERF_L2", "UI_PERF_L3" });
            AppLogFiles.FlushAll();

            string written = File.ReadAllText(path);
            written.Should().Contain("UI_PERF_L1").And.Contain("UI_PERF_L2").And.Contain("UI_PERF_L3");
            int i1 = written.IndexOf("UI_PERF_L1", System.StringComparison.Ordinal);
            int i2 = written.IndexOf("UI_PERF_L2", System.StringComparison.Ordinal);
            int i3 = written.IndexOf("UI_PERF_L3", System.StringComparison.Ordinal);
            (i1 < i2 && i2 < i3).Should().BeTrue("FIFO 写线程必须保序");
        }
        finally
        {
            AppLogFiles.FlushAll();
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
