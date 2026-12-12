using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using WeComBot.Dedup;
using WeComBot.Gateway;
using WeComBot.Guard;
using WeComBot.Protocol;
using WeComBot.Streaming;
using Xunit;

namespace StudioTest;

/// <summary>
/// 消息编排（2026-12-10，P2）。
///
/// <para><b>这里测的是"顺序与判据"</b>：幂等、白名单、配额、会话串行、流式合并、异常兜底。
/// 连接与 agent 都是假的 —— 真实网络和模型在联调阶段验，这里只保证"每条分支都按预期走"。</para>
/// </summary>
public class WeComGatewayTests
{
    // ── 正常流 ────────────────────────────────────────────────

    [Fact]
    public async Task Answers_with_ack_then_full_content_then_finish()
    {
        var sender = new FakeSender();
        var agent = new FakeAgent(chunks: ["你", "好", "，世界"]);
        var gateway = Build(sender, agent);

        await gateway.HandleAsync(Frame("M1", "帮我看看"), CancellationToken.None);

        var frames = sender.Parsed();
        frames.Should().HaveCountGreaterThanOrEqualTo(2);

        // 第一帧必须是"正在处理…"（finish=false）：用户看不到反馈会以为没收到
        frames[0]["body"]!["stream"]!["finish"]!.GetValue<bool>().Should().BeFalse();
        frames[0]["body"]!["stream"]!["content"]!.GetValue<string>().Should().Be("正在处理…");

        // 最后一帧 finish=true 且内容是**全量**（官方要求，不是增量）
        var last = frames[^1];
        last["body"]!["stream"]!["finish"]!.GetValue<bool>().Should().BeTrue();
        last["body"]!["stream"]!["content"]!.GetValue<string>().Should().Be("你好，世界");

        // 所有帧复用同一个 req_id（回调里的那个）与同一个 stream.id
        frames.Select(f => f["headers"]!["req_id"]!.GetValue<string>()).Distinct()
              .Should().ContainSingle().Which.Should().Be("REQ-1");
        frames.Select(f => f["body"]!["stream"]!["id"]!.GetValue<string>()).Distinct()
              .Should().ContainSingle("同一条流式消息必须用同一个 id");
    }

    // ── 摘要 + 按需展开（2026-12-11） ─────────────────────────

    [Fact]
    public async Task Long_reply_finishes_with_digest_not_full_text()
    {
        var sender = new FakeSender();
        var agent = new FakeAgent(chunks: [new string('x', 400)]);
        var gateway = Build(sender, agent);

        await gateway.HandleAsync(Frame("M1", "写点长的"), CancellationToken.None);

        var last = sender.Parsed()[^1];
        var content = last["body"]!["stream"]!["content"]!.GetValue<string>();
        content.Should().Contain("回复「详细」展开完整内容");
        content.Should().NotContain(new string('x', 400));
    }

    [Fact]
    public async Task Detail_request_sends_cached_full_text_without_calling_agent()
    {
        var sender = new FakeSender();
        var agent = new FakeAgent(chunks: ["第一行结论\n第二行\n第三行\n" + new string('x', 400)]);
        var digests = new ReplyDigestStore();
        var gateway = Build(sender, agent, digests: digests);

        await gateway.HandleAsync(Frame("M1", "写点长的"), CancellationToken.None);
        var agentCallsBefore = agent.Calls;
        sender.Clear();

        await gateway.HandleAsync(Frame("M2", "详细"), CancellationToken.None);

        agent.Calls.Should().Be(agentCallsBefore, "「详细」只是重发全文，不该再跑一次模型");
        var frames = sender.Parsed();
        frames.Should().ContainSingle();
        frames[0]["body"]!["stream"]!["content"]!.GetValue<string>().Should().Contain(new string('x', 400));
    }

    [Fact]
    public async Task Detail_without_cache_says_so()
    {
        var sender = new FakeSender();
        var gateway = Build(sender, new FakeAgent(chunks: ["hi"]));

        await gateway.HandleAsync(Frame("M1", "详细"), CancellationToken.None);

        var content = sender.Parsed()[^1]["body"]!["stream"]!["content"]!.GetValue<string>();
        content.Should().Contain("没有可展开的回复");
    }

    [Fact]
    public async Task Intermediate_frames_are_throttled_not_one_per_chunk()
    {
        var sender = new FakeSender();
        // 一次吐出 200 个片段；250ms 内不该出现 200 帧（content 全量 ⇒ 平方级流量）
        var agent = new FakeAgent(chunks: Enumerable.Range(0, 200).Select(i => i.ToString()).ToArray());
        var gateway = Build(sender, agent);

        await gateway.HandleAsync(Frame("M1", "x"), CancellationToken.None);

        sender.Count.Should().BeLessThan(20, "流式帧必须合并，不能逐 token 推");
    }

    // ── 幂等 ──────────────────────────────────────────────────

    [Fact]
    public async Task Duplicate_msgid_is_answered_once()
    {
        var sender = new FakeSender();
        var gateway = Build(sender, new FakeAgent(chunks: ["ok"]));

        await gateway.HandleAsync(Frame("M1", "hi"), CancellationToken.None);
        var afterFirst = sender.Count;

        await gateway.HandleAsync(Frame("M1", "hi"), CancellationToken.None);

        sender.Count.Should().Be(afterFirst, "重投连「收到」都不该回，否则用户看到两条");
    }

    // ── 过滤 ──────────────────────────────────────────────────

    [Fact]
    public async Task Mention_only_message_is_ignored()
    {
        var sender = new FakeSender();
        var gateway = Build(sender, new FakeAgent(chunks: ["不该出现"]));

        await gateway.HandleAsync(Frame("M1", "@RobotA"), CancellationToken.None);

        sender.Count.Should().Be(0, "只 @ 不说话不该回，否则群里刷屏");
    }

    [Fact]
    public async Task Non_user_messages_are_ignored()
    {
        var sender = new FakeSender();
        var gateway = Build(sender, new FakeAgent(chunks: ["不该出现"]));

        // compat_info 存在 = 智能助理调用/频道，不是人在聊
        await gateway.HandleAsync(Frame("M1", "hi", compatSource: "ai_assistant"), CancellationToken.None);

        sender.Count.Should().Be(0, "不拦会自己触发自己");
    }

    [Fact]
    public async Task Non_text_messages_are_ignored()
    {
        var sender = new FakeSender();
        var gateway = Build(sender, new FakeAgent(chunks: ["不该出现"]));

        await gateway.HandleAsync(Frame("M1", "hi", msgType: "image"), CancellationToken.None);

        sender.Count.Should().Be(0, "P0~P4 只做文本");
    }

    // ── 白名单 ────────────────────────────────────────────────

    [Fact]
    public async Task Unknown_user_is_denied_without_running_the_agent()
    {
        var sender = new FakeSender();
        var agent = new FakeAgent(chunks: ["不该出现"]);
        var gateway = Build(sender, agent, allowed: ["boss"]);

        await gateway.HandleAsync(Frame("M1", "hi", userId: "stranger"), CancellationToken.None);

        agent.Calls.Should().Be(0, "越权必须在调模型之前拦住");
        sender.Parsed()[0]["body"]!["stream"]!["content"]!.GetValue<string>()
              .Should().Contain("没有权限");
    }

    [Fact]
    public async Task Empty_allow_list_means_no_restriction()
    {
        var sender = new FakeSender();
        var agent = new FakeAgent(chunks: ["ok"]);
        var gateway = Build(sender, agent, allowed: []);

        await gateway.HandleAsync(Frame("M1", "hi", userId: "anyone"), CancellationToken.None);

        agent.Calls.Should().Be(1);
    }

    // ── 配额 ──────────────────────────────────────────────────

    [Fact]
    public async Task Quota_exhaustion_replies_instead_of_calling_the_agent()
    {
        var sender = new FakeSender();
        var agent = new FakeAgent(chunks: ["ok"]);
        var quota = new QuotaGuard(path: null) { GroupDailyLimit = 1 };
        var gateway = Build(sender, agent, quota: quota);

        await gateway.HandleAsync(Frame("M1", "第一次"), CancellationToken.None);
        await gateway.HandleAsync(Frame("M2", "第二次"), CancellationToken.None);

        agent.Calls.Should().Be(1, "超限不该再调模型（等模型跑完再算就晚了）");
        sender.Parsed()[^1]["body"]!["stream"]!["content"]!.GetValue<string>()
              .Should().Contain("额度");
    }

    // ── 会话串行 ──────────────────────────────────────────────

    [Fact]
    public async Task Same_chat_is_serialized_but_different_chats_are_parallel()
    {
        var sender = new FakeSender();
        var agent = new FakeAgent(chunks: ["ok"], workMs: 60);
        var gateway = Build(sender, agent);

        var t1 = gateway.HandleAsync(Frame("M1", "a", chatId: "C1"), CancellationToken.None);
        var t2 = gateway.HandleAsync(Frame("M2", "b", chatId: "C1"), CancellationToken.None);
        var t3 = gateway.HandleAsync(Frame("M3", "c", chatId: "C2"), CancellationToken.None);

        await Task.WhenAll(t1, t2, t3);

        agent.Calls.Should().Be(3);
        agent.MaxConcurrent.Should().Be(2,
            "同群串行（不能乱序），不同群可以并行");
    }

    // ── 异常兜底 ──────────────────────────────────────────────

    [Fact]
    public async Task Agent_failure_still_finishes_the_stream()
    {
        var sender = new FakeSender();
        var agent = new FakeAgent(chunks: null, throwOn: new InvalidOperationException("模型挂了"));
        var gateway = Build(sender, agent);

        await gateway.HandleAsync(Frame("M1", "hi"), CancellationToken.None);

        var last = sender.Parsed()[^1];
        last["body"]!["stream"]!["finish"]!.GetValue<bool>().Should().BeTrue(
            "出错也要 finish，否则消息一直转圈");
        last["body"]!["stream"]!["content"]!.GetValue<string>().Should().Contain("模型挂了",
            "要告诉用户出了什么事，不能静默");
    }

    [Fact]
    public async Task Empty_answer_falls_back_to_a_hint()
    {
        var sender = new FakeSender();
        var gateway = Build(sender, new FakeAgent(chunks: []));

        await gateway.HandleAsync(Frame("M1", "hi"), CancellationToken.None);

        sender.Parsed()[^1]["body"]!["stream"]!["content"]!.GetValue<string>()
              .Should().Contain("没有生成内容");
    }

    [Fact]
    public async Task Gateway_never_throws_on_bad_frames()
    {
        var gateway = Build(new FakeSender(), new FakeAgent(chunks: ["ok"]));

        await gateway.HandleAsync(new AibotFrame { Cmd = "aibot_event_callback" }, CancellationToken.None);
        await gateway.HandleAsync(new AibotFrame { Cmd = AibotCmd.MsgCallback, Body = null }, CancellationToken.None);
    }

    // ── 构造 ──────────────────────────────────────────────────

    private static WeComGateway Build(
        FakeSender sender,
        FakeAgent agent,
        IReadOnlyList<string>? allowed = null,
        QuotaGuard? quota = null,
        ReplyDigestStore? digests = null)
        => new(
            new WeComGatewayOptions
            {
                Tenant = "t",
                AllowedUsers = (allowed ?? []).ToHashSet(),
                StreamIntervalMs = 30,
            },
            new SeenStore(path: null),
            quota ?? new QuotaGuard(path: null),
            _ => agent,
            sender,
            digests: digests);

    /// <summary>造一条群聊文本消息帧。</summary>
    private static AibotFrame Frame(
        string msgId,
        string content,
        string chatId = "C1",
        string userId = "u1",
        string msgType = "text",
        string? compatSource = null)
    {
        var body = new JsonObject
        {
            ["msgid"] = msgId,
            ["chatid"] = chatId,
            ["chattype"] = "group",
            ["from"] = new JsonObject { ["userid"] = userId },
            ["msgtype"] = msgType,
        };

        if (msgType == "text") body["text"] = new JsonObject { ["content"] = content };
        if (compatSource is not null) body["compat_info"] = new JsonObject { ["source"] = compatSource };

        return new AibotFrame { Cmd = AibotCmd.MsgCallback, ReqId = "REQ-1", Body = body };
    }

    private sealed class FakeSender : IFrameSender
    {
        private readonly List<string> _sent = new();

        public int Count { get { lock (_sent) return _sent.Count; } }

        public void Clear() { lock (_sent) _sent.Clear(); }

        public Task<bool> SendAsync(string frame, CancellationToken ct)
        {
            lock (_sent) _sent.Add(frame);
            return Task.FromResult(true);
        }

        public List<JsonObject> Parsed()
        {
            lock (_sent) return _sent.Select(s => JsonNode.Parse(s)!.AsObject()).ToList();
        }
    }

    private sealed class FakeAgent(string[]? chunks, Exception? throwOn = null, int workMs = 0) : IChatAgent
    {
        private int _calls;
        private int _concurrent;
        private int _maxConcurrent;

        public int Calls => Volatile.Read(ref _calls);
        public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

        public async Task SendStreamingAsync(string text, Action<string> onChunk, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);

            var now = Interlocked.Increment(ref _concurrent);
            int seen;
            while (now > (seen = Volatile.Read(ref _maxConcurrent)))
                Interlocked.CompareExchange(ref _maxConcurrent, now, seen);

            try
            {
                if (workMs > 0) await Task.Delay(workMs, ct);

                foreach (var chunk in chunks ?? []) onChunk(chunk);

                if (throwOn is not null) throw throwOn;
            }
            finally
            {
                Interlocked.Decrement(ref _concurrent);
            }
        }
    }
}
