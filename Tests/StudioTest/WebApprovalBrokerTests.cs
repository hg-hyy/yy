using System.Diagnostics;
using Agent.Web;
using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// Web 审批出口（2026-11-21）：SSE 推请求 + 回调 POST 回执。
///
/// <para>钉住四件"没做好就会出事"的事：</para>
/// <list type="number">
/// <item>没有通道时**立刻拒绝**，不许挂着等 —— 那会变成"静默停住"；</item>
/// <item>只有明确批准才放行，拒绝/超时/取消/无通道都不放行（fail-closed）；</item>
/// <item>四种结局分开记，不能把"没人回答"说成"用户拒绝"；</item>
/// <item>一条审批只能被答复一次，超时/断线后再点应当是"已失效"。</item>
/// </list>
/// </summary>
public class WebApprovalBrokerTests
{
    private static ToolApprovalPrompt Prompt(string tool = "RunShellCommand") => new()
    {
        ToolName = tool,
        Headline = "Agent 申请执行命令",
        Content = "rm -rf /tmp/x",
        IsCommand = true,
        Language = "bash",
        Warning = "不可撤销",
    };

    [Fact]
    public async Task 没有通道时立刻拒绝并记NoChannel()
    {
        var broker = new WebApprovalBroker("web-t1");
        var sw = Stopwatch.StartNew();

        var ok = await broker.AskAsync(Prompt(), timeoutSeconds: 30);

        ok.Should().BeFalse("没通道就是没人能批准，只能拒绝");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "不许挂着等超时——那就是静默停住");
        broker.LastOutcome.Should().Be(ToolApprovalOutcome.NoChannel);
    }

    [Fact]
    public async Task 批准才放行()
    {
        var broker = new WebApprovalBroker("web-t2");
        string? id = null;
        broker.AttachSink(req => id = req.Id);

        var task = broker.AskAsync(Prompt(), timeoutSeconds: 30);
        SpinWait.SpinUntil(() => id != null, TimeSpan.FromSeconds(2)).Should().BeTrue("请求必须被推给前端");

        broker.Resolve(id!, approved: true).Should().BeTrue();

        (await task).Should().BeTrue();
        broker.LastOutcome.Should().Be(ToolApprovalOutcome.Approved);
    }

    [Fact]
    public async Task 拒绝不放行()
    {
        var broker = new WebApprovalBroker("web-t3");
        string? id = null;
        broker.AttachSink(req => id = req.Id);

        var task = broker.AskAsync(Prompt(), timeoutSeconds: 30);
        SpinWait.SpinUntil(() => id != null, TimeSpan.FromSeconds(2));
        broker.Resolve(id!, approved: false).Should().BeTrue();

        (await task).Should().BeFalse();
        broker.LastOutcome.Should().Be(ToolApprovalOutcome.Denied);
    }

    [Fact]
    public async Task 超时按拒绝且记Timeout()
    {
        var broker = new WebApprovalBroker("web-t4");
        broker.AttachSink(_ => { /* 推出去，但没人回答 */ });

        var ok = await broker.AskAsync(Prompt(), timeoutSeconds: 1);

        ok.Should().BeFalse();
        broker.LastOutcome.Should().Be(ToolApprovalOutcome.Timeout, "超时是\"没人回答\"，不是\"用户拒绝\"");
    }

    [Fact]
    public async Task 断线时按取消结束()
    {
        var broker = new WebApprovalBroker("web-t5");
        broker.AttachSink(_ => { });

        var task = broker.AskAsync(Prompt(), timeoutSeconds: 30);
        await Task.Delay(100);
        broker.CancelAll();

        (await task).Should().BeFalse();
        broker.LastOutcome.Should().Be(ToolApprovalOutcome.Cancelled);
    }

    [Fact]
    public async Task 一条审批只能答复一次()
    {
        var broker = new WebApprovalBroker("web-t6");
        string? id = null;
        broker.AttachSink(req => id = req.Id);

        var task = broker.AskAsync(Prompt(), timeoutSeconds: 30);
        SpinWait.SpinUntil(() => id != null, TimeSpan.FromSeconds(2));

        broker.Resolve(id!, approved: true).Should().BeTrue();
        broker.Resolve(id!, approved: false).Should().BeFalse("已经答复过的 id 不能再改主意（前端据此提示已失效）");

        (await task).Should().BeTrue();
    }

    [Fact]
    public void 未知id返回false()
    {
        var broker = new WebApprovalBroker("web-t7");
        broker.Resolve("nope", approved: true).Should().BeFalse();
    }

    [Fact]
    public async Task 并发两条互不干扰()
    {
        var broker = new WebApprovalBroker("web-t8");
        var pushed = new List<WebApprovalRequest>();
        broker.AttachSink(req => { lock (pushed) pushed.Add(req); });

        var first = broker.AskAsync(Prompt("RunShellCommand"), timeoutSeconds: 30);
        var second = broker.AskAsync(Prompt("CreateFile"), timeoutSeconds: 30);

        SpinWait.SpinUntil(() => { lock (pushed) return pushed.Count == 2; }, TimeSpan.FromSeconds(2))
            .Should().BeTrue();

        WebApprovalRequest a, b;
        lock (pushed) { a = pushed[0]; b = pushed[1]; }
        a.Id.Should().NotBe(b.Id);

        broker.Resolve(a.Id, approved: true).Should().BeTrue();
        broker.Resolve(b.Id, approved: false).Should().BeTrue();

        (await first).Should().BeTrue();
        (await second).Should().BeFalse();
    }

    [Fact]
    public async Task 参数超长被截断()
    {
        var broker = new WebApprovalBroker("web-t9");
        WebApprovalRequest? pushed = null;
        broker.AttachSink(req => pushed = req);

        var prompt = Prompt();
        prompt.Content = new string('A', 20_000);

        var task = broker.AskAsync(prompt, timeoutSeconds: 30);
        SpinWait.SpinUntil(() => pushed != null, TimeSpan.FromSeconds(2));

        pushed!.Content.Length.Should().BeLessThan(6_000, "几万字符的参数不能整段塞进前端卡片");
        pushed.Content.Should().Contain("仅显示前");

        broker.Resolve(pushed.Id, approved: false);
        await task;
    }

    [Fact]
    public async Task 推送抛异常时按无通道拒绝()
    {
        var broker = new WebApprovalBroker("web-t10");
        broker.AttachSink(_ => throw new InvalidOperationException("SSE 已断开"));

        var ok = await broker.AskAsync(Prompt(), timeoutSeconds: 30);

        ok.Should().BeFalse();
        broker.LastOutcome.Should().Be(ToolApprovalOutcome.NoChannel);
        broker.PendingCount.Should().Be(0, "推送失败不能留下悬挂的审批");
    }

    // ── 方案审核（2026-11-22）────────────────────────────────────────
    // 方案审核靠 AskDetailedAsync 拿「结局 + 打回意见」：只拿 bool 分不清
    // "人点了打回"与"根本没人看到"，而两者的落盘语义完全不同
    // （Human ⇒ 方案不保存并带着意见重写；Timeout ⇒ 按无人值守放行并标 Review）。

    [Fact]
    public async Task 详细询问_人点打回时带回意见()
    {
        var broker = new WebApprovalBroker("web-t11");
        WebApprovalRequest? pushed = null;
        broker.AttachSink(r => pushed = r);

        var task = broker.AskDetailedAsync(Prompt("GenerateTestPlan"), timeoutSeconds: 30);
        pushed.Should().NotBeNull("请求应已推给前端");

        broker.Resolve(pushed!.Id, approved: false, "装置数量应以设计文档 53 套为准", out var outcome)
            .Should().BeTrue();

        var result = await task;
        result.Approved.Should().BeFalse();
        result.Outcome.Should().Be(ToolApprovalOutcome.Denied);
        result.Feedback.Should().Contain("53 套", "打回意见必须原样带回，否则模型只能重掷骰子");
        outcome.Should().Be(ToolApprovalOutcome.Denied);
    }

    [Fact]
    public async Task 详细询问_人点通过时无意见且记Approved()
    {
        var broker = new WebApprovalBroker("web-t12");
        WebApprovalRequest? pushed = null;
        broker.AttachSink(r => pushed = r);

        var task = broker.AskDetailedAsync(Prompt("GenerateTestPlan"), timeoutSeconds: 30);
        broker.Resolve(pushed!.Id, approved: true);

        var result = await task;
        result.Approved.Should().BeTrue();
        result.Outcome.Should().Be(ToolApprovalOutcome.Approved);
        result.Feedback.Should().BeNullOrEmpty("通过不需要意见");
    }

    [Fact]
    public async Task 详细询问_超时返回Timeout而不是Denied()
    {
        var broker = new WebApprovalBroker("web-t13");
        broker.AttachSink(_ => { });      // 推给前端但没人点

        var result = await broker.AskDetailedAsync(Prompt("GenerateTestPlan"), timeoutSeconds: 1);

        result.Approved.Should().BeFalse();
        result.Outcome.Should().Be(ToolApprovalOutcome.Timeout,
            "超时不是用户拒绝：方案审核要据此按无人值守放行并标 Review");
        result.Feedback.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task 详细询问_无通道返回NoChannel()
    {
        var broker = new WebApprovalBroker("web-t14");

        var result = await broker.AskDetailedAsync(Prompt("GenerateTestPlan"), timeoutSeconds: 30);

        result.Outcome.Should().Be(ToolApprovalOutcome.NoChannel);
    }
}
