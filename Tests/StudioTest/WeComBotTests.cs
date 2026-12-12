using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using WeComBot.Dedup;
using WeComBot.Guard;
using WeComBot.Protocol;
using WeComBot.Sessions;
using WeComBot.Streaming;
using Xunit;

namespace StudioTest;

/// <summary>
/// 企微网关协议层（2026-12-10，P0）。
///
/// <para><b>为什么这一层必须先单测</b>：企微没有 C# SDK，帧格式全靠手抄官方文档；
/// 而"抄错一个字段名"的表现是**线上静默不回**（企微收到帧但不认），排查成本极高。
/// 这里把帧往返、幂等、配额、节流全钉死，后面接 WebSocket 时只需要关心连接本身。</para>
/// </summary>
public class WeComBotTests
{
    // ── 帧构造 ────────────────────────────────────────────────

    [Fact]
    public void Subscribe_frame_matches_the_official_shape()
    {
        var json = AibotFrames.Subscribe("BOT123", "SECRET456", "req-1");
        var root = JsonNode.Parse(json)!.AsObject();

        root["cmd"]!.GetValue<string>().Should().Be("aibot_subscribe");
        root["headers"]!["req_id"]!.GetValue<string>().Should().Be("req-1");
        root["body"]!["bot_id"]!.GetValue<string>().Should().Be("BOT123");
        root["body"]!["secret"]!.GetValue<string>().Should().Be("SECRET456");
    }

    [Fact]
    public void Stream_reply_carries_full_content_and_the_callback_req_id()
    {
        // 官方三条硬约束：msgtype=stream、content 全量、req_id 复用回调里的那个
        var json = AibotFrames.RespondStream("req-from-callback", "stream-1", "第一段", finish: false);
        var root = JsonNode.Parse(json)!.AsObject();

        root["cmd"]!.GetValue<string>().Should().Be("aibot_respond_msg");
        root["headers"]!["req_id"]!.GetValue<string>().Should().Be("req-from-callback");
        root["body"]!["msgtype"]!.GetValue<string>().Should().Be("stream");
        root["body"]!["stream"]!["id"]!.GetValue<string>().Should().Be("stream-1");
        root["body"]!["stream"]!["finish"]!.GetValue<bool>().Should().BeFalse();
        root["body"]!["stream"]!["content"]!.GetValue<string>().Should().Be("第一段");
    }

    // ── 帧解析 ────────────────────────────────────────────────

    [Fact]
    public void Msg_callback_parses_all_routing_fields()
    {
        const string json = """
        {
          "cmd": "aibot_msg_callback",
          "headers": { "req_id": "REQ-9" },
          "body": {
            "msgid": "MSG-1",
            "aibotid": "BOT",
            "chatid": "CHAT-7",
            "chattype": "group",
            "from": { "userid": "zhangsan" },
            "msgtype": "text",
            "text": { "content": "@RobotA 帮我看看构建" }
          }
        }
        """;

        var msg = MsgCallback.TryParse(AibotFrame.TryParse(json));
        msg.Should().NotBeNull();
        msg!.MsgId.Should().Be("MSG-1");
        msg.ReqId.Should().Be("REQ-9");
        msg.ChatId.Should().Be("CHAT-7");
        msg.IsGroup.Should().BeTrue();
        msg.UserId.Should().Be("zhangsan");
        msg.IsText.Should().BeTrue();
        msg.IsPlainUserMessage.Should().BeTrue("没有 compat_info 就是普通用户消息");
        msg.Text.Should().Contain("帮我看看构建");
    }

    [Fact]
    public void Callback_without_msgid_is_rejected()
    {
        // msgid 是幂等键。没有它就无法防重投 —— 宁可丢一条，也不能冒"重复执行"的险。
        const string json = """
        { "cmd": "aibot_msg_callback", "headers": { "req_id": "r" },
          "body": { "from": { "userid": "u" }, "msgtype": "text", "text": { "content": "hi" } } }
        """;

        MsgCallback.TryParse(AibotFrame.TryParse(json)).Should().BeNull();
    }

    [Fact]
    public void Compat_info_marks_non_user_messages()
    {
        // 来自智能助理调用/频道的消息不算"人在聊"，默认不处理，否则会自己触发自己
        const string json = """
        { "cmd": "aibot_msg_callback", "headers": { "req_id": "r" },
          "body": { "msgid": "m", "chattype": "single", "from": { "userid": "u" },
                    "msgtype": "text", "text": { "content": "x" },
                    "compat_info": { "source": "ai_assistant" } } }
        """;

        var msg = MsgCallback.TryParse(AibotFrame.TryParse(json));
        msg!.IsPlainUserMessage.Should().BeFalse();
        msg.CompatSource.Should().Be("ai_assistant");
    }

    [Fact]
    public void Garbage_input_is_not_an_exception()
    {
        AibotFrame.TryParse("not json").Should().BeNull();
        AibotFrame.TryParse("").Should().BeNull();
        AibotFrame.TryParse("[]").Should().BeNull();
        MsgCallback.TryParse(null).Should().BeNull();
    }

    // ── 群聊 @ 前缀 ───────────────────────────────────────────

    [Theory]
    [InlineData("@RobotA hello", "hello")]
    [InlineData("@RobotA   hello  ", "hello")]
    [InlineData("@RobotA @RobotB 两个都@", "两个都@")]
    [InlineData("@RobotA", "")]                 // 只 @ 不说话 ⇒ 空，调用方应当忽略
    [InlineData("没有@前缀", "没有@前缀")]
    [InlineData("", "")]
    public void Strip_mention_removes_leading_at_tokens(string input, string expected)
    {
        MsgCallback.StripMention(input).Should().Be(expected);
    }

    // ── 20480 字节上限 ────────────────────────────────────────

    [Fact]
    public void Short_content_passes_through_unchanged()
    {
        const string text = "短内容";
        StreamText.Truncate(text).Should().Be(text);
    }

    [Fact]
    public void Long_chinese_is_cut_within_byte_budget_and_never_splits_a_character()
    {
        // 中文 1 字 3 字节：7000 字 = 21000 字节 > 20480
        var text = new string('中', 7000);
        var result = StreamText.Truncate(text);

        Encoding.UTF8.GetByteCount(result).Should().BeLessThanOrEqualTo(StreamText.MaxBytes,
            "超限的帧会被企微拒掉，用户只看到半句话");
        result.Should().Contain("已截断");
        result.Should().NotContain("\uFFFD", "劈开多字节字符会产生替换符");
    }

    [Fact]
    public void Emoji_is_never_cut_in_half()
    {
        // emoji 是代理对（4 字节）。按 char 切会留下半个代理对。
        var text = string.Concat(Enumerable.Repeat("😀", 6000));
        var result = StreamText.Truncate(text);

        Encoding.UTF8.GetByteCount(result).Should().BeLessThanOrEqualTo(StreamText.MaxBytes);
        char.IsHighSurrogate(result[^1]).Should().BeFalse("末尾不能是孤立的代理对高半区");
    }

    [Fact]
    public void Zero_budget_returns_empty_instead_of_throwing()
    {
        StreamText.Truncate("abc", maxBytes: 0).Should().BeEmpty();
    }

    // ── 会话 key ──────────────────────────────────────────────

    [Fact]
    public void Group_and_direct_messages_get_different_keys()
    {
        var group = new MsgCallback("m1", "r1", "CHAT-1", "group", "zhangsan", "text", "x", null);
        var direct = new MsgCallback("m2", "r2", null, "single", "zhangsan", "text", "x", null);

        SessionKeys.For("acme", group).Should().Be("wecom:acme:group:CHAT-1");
        SessionKeys.For("acme", direct).Should().Be("wecom:acme:dm:zhangsan",
            "单聊没有 chatid（官方文档：仅群聊返回），只能用 userid 区分");
    }

    [Fact]
    public void Tenant_is_normalized_and_defaults()
    {
        var msg = new MsgCallback("m", "r", "C", "group", "u", "text", "x", null);

        SessionKeys.For(null, msg).Should().StartWith("wecom:default:");

        // 清洗的目标是"别让分隔符把 key 拆坏"，不是"只留 ASCII"——
        // 企业名可能是中文（中文算 LetterOrDigit，保留是对的）。
        var key = SessionKeys.For("ACME 公司/测试", msg);
        key.Should().NotContain(" ").And.NotContain("/");
        key.Should().StartWith("wecom:acme");
        key.Should().EndWith(":group:C");
        key.Split(':').Should().HaveCount(4, "key 的形状必须是 wecom:tenant:kind:id");
    }

    [Fact]
    public void IsWeComKey_recognizes_its_own_keys_only()
    {
        SessionKeys.IsWeComKey("wecom:acme:group:C").Should().BeTrue();
        SessionKeys.IsWeComKey("web-abc").Should().BeFalse();
        SessionKeys.IsWeComKey(null).Should().BeFalse();
    }

    // ── 幂等 ──────────────────────────────────────────────────

    [Fact]
    public void Same_msgid_is_processed_once()
    {
        var store = new SeenStore(path: null);
        var now = DateTimeOffset.Parse("2026-12-10T21:00:00+08:00");

        store.TryRemember("MSG-1", now).Should().BeTrue("首次见到要处理");
        store.TryRemember("MSG-1", now.AddSeconds(3)).Should().BeFalse("重投必须丢弃");
        store.TryRemember("MSG-2", now).Should().BeTrue();
    }

    [Fact]
    public void Empty_msgid_is_refused()
    {
        var store = new SeenStore(path: null);
        store.TryRemember("", DateTimeOffset.Now).Should().BeFalse("没有幂等键就不敢处理");
        store.TryRemember("   ", DateTimeOffset.Now).Should().BeFalse();
    }

    [Fact]
    public void Records_older_than_retention_are_pruned()
    {
        var store = new SeenStore(path: null);
        var old = DateTimeOffset.Now.Subtract(SeenStore.Retention).AddDays(-1);

        // 先塞够 64 条触发清理逻辑（少量时不扫，避免每条都全表遍历）
        for (var i = 0; i < 70; i++) store.TryRemember($"old-{i}", old);
        store.Count.Should().Be(70, "少于阈值时不清理");

        store.TryRemember("fresh", DateTimeOffset.Now);
        store.Count.Should().Be(1, "过期记录应当被清掉，只留新的那条");
    }

    // ── 配额 ──────────────────────────────────────────────────

    [Fact]
    public void Group_quota_blocks_after_the_daily_limit()
    {
        var guard = new QuotaGuard(path: null) { GroupDailyLimit = 3 };
        var now = DateTimeOffset.Parse("2026-12-10T10:00:00+08:00");

        guard.TryConsume("group:C1", isGroup: true, now).Should().BeTrue();
        guard.TryConsume("group:C1", isGroup: true, now).Should().BeTrue();
        guard.TryConsume("group:C1", isGroup: true, now).Should().BeTrue();
        guard.TryConsume("group:C1", isGroup: true, now).Should().BeFalse("第 4 次超限");

        guard.UsedToday("group:C1", now).Should().Be(3);
        guard.TryConsume("group:C2", isGroup: true, now).Should().BeTrue("不同群互不影响");
    }

    [Fact]
    public void Quota_resets_next_day()
    {
        var guard = new QuotaGuard(path: null) { DirectDailyLimit = 1 };
        var day1 = DateTimeOffset.Parse("2026-12-10T23:59:00+08:00");
        var day2 = day1.AddMinutes(2);

        guard.TryConsume("dm:u1", isGroup: false, day1).Should().BeTrue();
        guard.TryConsume("dm:u1", isGroup: false, day1).Should().BeFalse();
        guard.TryConsume("dm:u1", isGroup: false, day2).Should().BeTrue("跨天重置");
    }

    [Fact]
    public void Zero_limit_means_unlimited()
    {
        var guard = new QuotaGuard(path: null) { GroupDailyLimit = 0 };
        for (var i = 0; i < 50; i++)
            guard.TryConsume("group:C", isGroup: true, DateTimeOffset.Now).Should().BeTrue();
    }

    // ── 流式节流 ──────────────────────────────────────────────

    [Fact]
    public void Aggregator_throttles_within_the_interval()
    {
        var agg = new StreamAggregator(intervalMs: 250);
        var t0 = DateTimeOffset.Parse("2026-12-10T21:00:00+08:00");

        agg.Append("第一");
        agg.TryFlush(t0, force: true).Should().Be("第一", "force 时不受间隔限制");

        agg.Append("段");
        agg.TryFlush(t0.AddMilliseconds(100)).Should().BeNull("没到 250ms 不该推");
        agg.TryFlush(t0.AddMilliseconds(300)).Should().Be("第一段",
            "content 是全量，不是增量");
    }

    [Fact]
    public void Aggregator_skips_flush_when_nothing_changed()
    {
        var agg = new StreamAggregator(intervalMs: 100);
        var t0 = DateTimeOffset.Parse("2026-12-10T21:00:00+08:00");

        agg.Append("x");
        agg.TryFlush(t0, force: true).Should().Be("x");
        agg.TryFlush(t0.AddSeconds(1)).Should().BeNull("内容没变，空推只会浪费配额");
    }

    [Fact]
    public void TakeFinal_returns_everything_even_without_new_content()
    {
        var agg = new StreamAggregator(intervalMs: 5000);
        agg.Append("完整回答");
        agg.TryFlush(DateTimeOffset.Now, force: true);

        agg.TakeFinal().Should().Be("完整回答", "结束流时必须把最终内容交出去");
    }

    [Fact]
    public void Reset_clears_state_for_the_next_message()
    {
        var agg = new StreamAggregator(intervalMs: 100);
        var t0 = DateTimeOffset.Parse("2026-12-10T21:00:00+08:00");

        agg.Append("上一条");
        agg.TryFlush(t0, force: true);
        agg.Reset();

        agg.Current.Should().BeEmpty();
        agg.Append("新一条");
        agg.TryFlush(t0.AddMilliseconds(200)).Should().Be("新一条");
    }

    // ── 流式 Markdown 降级（2026-12-11，手机端文字重叠） ────────────────

    [Fact]
    public void Intermediate_stream_frame_is_plain_text()
    {
        // 手机端边收边渲染：半截代码块/加粗会把后续文字吞进结构里，表现是重叠。
        var half = "3. 看日志：\n```\njournalctl -b -p err | tail -50\n重点看内核报错";

        var mid = StreamText.ForStream(half, finish: false);
        mid.Should().NotContain("```");
        mid.Should().Contain("journalctl -b -p err | tail -50", "命令本身要留住");
        mid.Should().Contain("重点看内核报错", "围栏没闭合时这行最容易被手机端吞掉");

        var frame = JsonNode.Parse(AibotFrames.RespondStream("req", "s1", half, finish: false))!;
        frame["body"]!["stream"]!["content"]!.GetValue<string>().Should().Be(mid);
    }

    [Fact]
    public void Final_stream_frame_keeps_markdown()
    {
        var full = "3. 看日志：\n```\njournalctl -b -p err\n```\n**重点看内核报错**";

        StreamText.ForStream(full, finish: true).Should().Be(full,
            "终态围栏已闭合，发原文让手机端渲染代码块与加粗");

        var frame = JsonNode.Parse(AibotFrames.RespondStream("req", "s1", full, finish: true))!;
        frame["body"]!["stream"]!["content"]!.GetValue<string>().Should().Be(full);
    }

    [Fact]
    public void Plain_text_conversion_keeps_numbering_and_bullets()
    {
        var text = "## 标题\n1. 第一条\n2. 第二条\n- 项目A\n| a | b |\n| --- | --- |\n| 1 | 2 |";

        var plain = StreamText.ForStream(text, finish: false);
        plain.Should().Contain("标题").And.NotContain("##");
        plain.Should().Contain("1. 第一条").And.Contain("2. 第二条");
        plain.Should().Contain("- 项目A", "项目符号是纯文本字符，保留");
        plain.Should().NotContain("| --- |", "表格分隔线会触发渲染，去掉");
    }

    [Fact]
    public void Intermediate_still_respects_byte_limit()
    {
        var huge = new string('中', 10000);   // 中文 3 字节/字
        var mid = StreamText.ForStream(huge, finish: false);
        Encoding.UTF8.GetByteCount(mid).Should().BeLessThanOrEqualTo(StreamText.MaxBytes);
    }
}
