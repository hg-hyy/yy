using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using WeComBot.Gateway;
using WeComBot.Protocol;
using Xunit;

namespace StudioTest;

/// <summary>
/// 卡片审批（2026-12-10，P3）。
///
/// <para><b>为什么这层必须测</b>：审批是唯一能拦住"群里任何人让它删文件"的闸门。
/// 判据错一条（比如把超时当成拒绝、把没通道当成用户拒绝、把 task_id 和 event_key 搞混）
/// 的后果是**静默放行或静默拦截**，两种都很难在生产里发现。</para>
/// </summary>
public class WeComApprovalTests
{
    // ── 卡片帧 ────────────────────────────────────────────────

    [Fact]
    public void Card_has_the_fields_wecom_requires()
    {
        var json = AibotFrames.ApprovalCard(
            reqId: "REQ-1",
            taskId: "task-1",
            title: "要执行命令",
            desc: "rm -rf build",
            details: [("工具", "RunShellCommand")],
            warnText: "本机执行");

        var root = JsonNode.Parse(json)!.AsObject();
        root["cmd"]!.GetValue<string>().Should().Be("aibot_respond_msg");
        root["headers"]!["req_id"]!.GetValue<string>().Should().Be("REQ-1",
            "必须复用原消息回调的 req_id，自己新生成的一律不认");

        var card = root["body"]!["template_card"]!.AsObject();
        card["card_type"]!.GetValue<string>().Should().Be("button_interaction");
        card["task_id"]!.GetValue<string>().Should().Be("task-1",
            "task_id 是回调原样带回的主键");
        card["card_action"]!["type"]!.GetValue<int>().Should().Be(0,
            "button_interaction 必须 0：整卡不跳转，点击全交给按钮");
        card["sub_title_text"]!.GetValue<string>().Should().Be("本机执行");

        var buttons = card["button_list"]!.AsArray();
        buttons.Should().HaveCount(2);
        buttons[0]!["key"]!.GetValue<string>().Should().Be(CardEvent.ApproveKey);
        buttons[1]!["key"]!.GetValue<string>().Should().Be(CardEvent.DenyKey);

        // ★ 按钮不能带 type：默认 0 是回调按钮，写 1 会变成跳转按钮（点了不回调）
        buttons[0]!.AsObject().ContainsKey("type").Should().BeFalse("回调按钮不能写 type");
    }

    [Fact]
    public void Card_details_are_capped_to_six_rows()
    {
        var details = Enumerable.Range(0, 10).Select(i => ($"k{i}", $"v{i}")).ToList();
        var json = AibotFrames.ApprovalCard("R", "T", "t", "d", details);
        var card = JsonNode.Parse(json)!["body"]!["template_card"]!.AsObject();

        card["horizontal_content_list"]!.AsArray().Should().HaveCount(6,
            "官方限制二级列表最多 6 条");
    }

    // ── 事件解析 ──────────────────────────────────────────────

    [Fact]
    public void Card_event_parses_key_and_task_id()
    {
        var ev = CardEvent.TryParse(EventFrame("approve", "task-9", "u1", "C1"));

        ev.Should().NotBeNull();
        ev!.EventKey.Should().Be("approve");
        ev.TaskId.Should().Be("task-9");
        ev.UserId.Should().Be("u1");
        ev.ChatId.Should().Be("C1");
        ev.IsApprove.Should().BeTrue();
    }

    [Theory]
    [InlineData("deny")]
    [InlineData("whatever")]      // 未知 key 一律按拒绝（fail-closed）
    public void Anything_but_approve_is_not_approval(string key)
    {
        CardEvent.TryParse(EventFrame(key, "t", "u", "C"))!.IsApprove.Should().BeFalse();
    }

    [Fact]
    public void Empty_event_key_is_not_a_valid_event()
    {
        // 缺 event_key 说明帧不完整 —— 当"非法事件"处理（TryParse 返回 null），
        // 而不是当"不是 approve"（那会悄悄拒绝一次可能合法的审批）。
        CardEvent.TryParse(EventFrame("", "t", "u", "C")).Should().BeNull();
    }

    [Fact]
    public void Enter_chat_event_is_not_a_card_event()
    {
        var frame = new AibotFrame
        {
            Cmd = AibotCmd.EventCallback,
            Body = new JsonObject
            {
                ["from"] = new JsonObject { ["userid"] = "u" },
                ["event"] = new JsonObject { ["eventtype"] = "enter_chat" },
            },
        };

        CardEvent.TryParse(frame).Should().BeNull();
    }

    // ── 审批流程 ──────────────────────────────────────────────

    [Fact]
    public async Task Approve_button_lets_the_tool_run()
    {
        var sender = new FakeSender();
        var broker = new WeComApprovalBroker(sender);

        WeComApprovalBroker.EnterContext(new WeComApprovalBroker.ApprovalContext("REQ-1", "C1", "u1", "k"));
        try
        {
            var asking = broker.AskAsync(Prompt(), timeoutSeconds: 5);

            await WaitUntil(() => sender.Count > 0);
            var taskId = sender.CardTaskId();
            broker.HandleCardEvent(EventFrame(CardEvent.ApproveKey, taskId, "u1", "C1")).Should().BeTrue();

            (await asking).Should().BeTrue("点了允许就该放行");
            broker.LastOutcome.Should().Be(ToolApprovalOutcome.Approved);
        }
        finally { WeComApprovalBroker.ExitContext(); }
    }

    [Fact]
    public async Task Deny_button_blocks_the_tool()
    {
        var sender = new FakeSender();
        var broker = new WeComApprovalBroker(sender);

        WeComApprovalBroker.EnterContext(new WeComApprovalBroker.ApprovalContext("REQ-1", "C1", "u1", "k"));
        try
        {
            var asking = broker.AskAsync(Prompt(), timeoutSeconds: 5);

            await WaitUntil(() => sender.Count > 0);
            broker.HandleCardEvent(EventFrame(CardEvent.DenyKey, sender.CardTaskId(), "u1", "C1"));

            (await asking).Should().BeFalse("点了拒绝就该拦");
            broker.LastOutcome.Should().Be(ToolApprovalOutcome.Denied);
        }
        finally { WeComApprovalBroker.ExitContext(); }
    }

    [Fact]
    public async Task Timeout_is_reported_as_timeout_not_denied()
    {
        // ★ 区分 Timeout 与 Denied 是排障的关键：前者是"没人管"，后者是"人明确拒绝"
        var broker = new WeComApprovalBroker(new FakeSender());

        WeComApprovalBroker.EnterContext(new WeComApprovalBroker.ApprovalContext("R", "C", "u", "k"));
        try
        {
            var allowed = await broker.AskAsync(Prompt(), timeoutSeconds: 1);

            allowed.Should().BeFalse();
            broker.LastOutcome.Should().Be(ToolApprovalOutcome.Timeout);
        }
        finally { WeComApprovalBroker.ExitContext(); }
    }

    [Fact]
    public async Task No_context_means_no_channel_not_user_denial()
    {
        // 不是从 IM 消息进来的调用（比如 CLI 直调）：不能记成"用户拒绝"
        var broker = new WeComApprovalBroker(new FakeSender());

        var allowed = await broker.AskAsync(Prompt(), timeoutSeconds: 5);

        allowed.Should().BeFalse();
        broker.LastOutcome.Should().Be(ToolApprovalOutcome.NoChannel);
    }

    [Fact]
    public async Task Unmatched_click_is_ignored_quietly()
    {
        var broker = new WeComApprovalBroker(new FakeSender());

        // 用户点了很早以前的卡片：匹配不到是正常的，不该抛
        broker.HandleCardEvent(EventFrame(CardEvent.ApproveKey, "stale-task", "u", "C"))
              .Should().BeFalse();
    }

    [Fact]
    public async Task Two_concurrent_approvals_do_not_cross()
    {
        // 同一时刻两个审批（两个群/两条消息）：靠 task_id 分辨，不能串
        var sender = new FakeSender();
        var broker = new WeComApprovalBroker(sender);

        WeComApprovalBroker.EnterContext(new WeComApprovalBroker.ApprovalContext("R1", "C1", "u1", "k1"));
        var first = broker.AskAsync(Prompt("RunShellCommand"), timeoutSeconds: 5);

        await WaitUntil(() => sender.Count >= 1);
        var firstTask = sender.CardTaskId(0);

        WeComApprovalBroker.EnterContext(new WeComApprovalBroker.ApprovalContext("R2", "C2", "u2", "k2"));
        var second = broker.AskAsync(Prompt("CreateFile"), timeoutSeconds: 5);

        await WaitUntil(() => sender.Count >= 2);
        var secondTask = sender.CardTaskId(1);
        WeComApprovalBroker.ExitContext();

        firstTask.Should().NotBe(secondTask, "每次审批必须有独立的 task_id");

        // 只批准第二个
        broker.HandleCardEvent(EventFrame(CardEvent.ApproveKey, secondTask, "u2", "C2"));
        broker.HandleCardEvent(EventFrame(CardEvent.DenyKey, firstTask, "u1", "C1"));

        (await first).Should().BeFalse();
        (await second).Should().BeTrue();
    }

    [Fact]
    public async Task Card_uses_the_current_message_req_id()
    {
        var sender = new FakeSender();
        var broker = new WeComApprovalBroker(sender);

        WeComApprovalBroker.EnterContext(new WeComApprovalBroker.ApprovalContext("REQ-42", "C", "u", "k"));
        try
        {
            var asking = broker.AskAsync(Prompt(), timeoutSeconds: 5);
            await WaitUntil(() => sender.Count > 0);

            sender.Parsed()[0]["headers"]!["req_id"]!.GetValue<string>()
                  .Should().Be("REQ-42", "审批卡片也要复用当前消息的 req_id");

            broker.HandleCardEvent(EventFrame(CardEvent.DenyKey, sender.CardTaskId(), "u", "C"));
            await asking;
        }
        finally { WeComApprovalBroker.ExitContext(); }
    }

    // ── 辅助 ──────────────────────────────────────────────────

    private static ToolApprovalPrompt Prompt(string tool = "RunShellCommand") => new()
    {
        ToolName = tool,
        Headline = "要执行一条命令",
        Content = "rm -rf build",
        IsCommand = true,
        Warning = "本机执行，不可撤销",
    };

    [Theory]
    [InlineData(CardEvent.ApproveKey, "已允许")]
    [InlineData(CardEvent.DenyKey, "已拒绝")]
    public async Task Clicking_button_updates_card_to_final_state(string key, string expectedText)
    {
        // ★ 2026-12-11：点完按钮不更新卡片，那张"允许/拒绝"卡片就会永久可点击地
        //   留在聊天界面。官方要求用事件 req_id 在 5 秒内发 aibot_respond_update_msg。
        var sender = new FakeSender();
        var broker = new WeComApprovalBroker(sender);

        WeComApprovalBroker.EnterContext(new WeComApprovalBroker.ApprovalContext("REQ-9", "C", "u", "k"));
        try
        {
            var asking = broker.AskAsync(Prompt(), timeoutSeconds: 5);
            await WaitUntil(() => sender.Count > 0);
            var taskId = sender.CardTaskId();

            broker.HandleCardEvent(EventFrame(key, taskId, "u", "C"));
            await asking;

            sender.Count.Should().Be(2, "原卡片 1 帧 + 点击后的更新 1 帧");
            var update = sender.Parsed()[1];
            update["cmd"]!.GetValue<string>().Should().Be("aibot_respond_update_msg");
            update["headers"]!["req_id"]!.GetValue<string>().Should().Be("EV-1",
                "更新必须用事件回调的 req_id，不是原消息的");
            var body = update["body"]!;
            body["response_type"]!.GetValue<string>().Should().Be("update_template_card");
            var card = body["template_card"]!;
            card["task_id"]!.GetValue<string>().Should().Be(taskId, "task_id 要匹配被更新的卡片");
            card["replace_text"]!.GetValue<string>().Should().Be(expectedText,
                "replace_text 让按钮变灰不可点击 —— 这是卡片不再常驻可点的关键");
        }
        finally { WeComApprovalBroker.ExitContext(); }
    }

    private static AibotFrame EventFrame(string eventKey, string taskId, string userId, string? chatId)
    {
        var body = new JsonObject
        {
            ["from"] = new JsonObject { ["userid"] = userId },
            ["msgtype"] = "event",
            ["event"] = new JsonObject
            {
                ["eventtype"] = "template_card_event",
                ["template_card_event"] = new JsonObject
                {
                    ["card_type"] = "button_interaction",
                    ["event_key"] = eventKey,
                    ["task_id"] = taskId,
                },
            },
        };

        if (chatId is not null) body["chatid"] = chatId;

        return new AibotFrame { Cmd = AibotCmd.EventCallback, ReqId = "EV-1", Body = body };
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("等待条件超时");
    }

    private sealed class FakeSender : IFrameSender
    {
        private readonly List<string> _sent = new();

        public int Count { get { lock (_sent) return _sent.Count; } }

        public Task<bool> SendAsync(string frame, CancellationToken ct)
        {
            lock (_sent) _sent.Add(frame);
            return Task.FromResult(true);
        }

        public List<JsonObject> Parsed()
        {
            lock (_sent) return _sent.Select(s => JsonNode.Parse(s)!.AsObject()).ToList();
        }

        /// <summary>取第 n 张卡片的 task_id（断言"点的是哪一次审批"）。</summary>
        public string CardTaskId(int index = 0)
        {
            var card = Parsed()[index]["body"]!["template_card"]!;
            return card["task_id"]!.GetValue<string>();
        }
    }
}
