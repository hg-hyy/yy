using System;
using FluentAssertions;
using WeComBot.Streaming;
using Xunit;

namespace StudioTest;

/// <summary>
/// 摘要 + 按需展开（2026-12-11）。
///
/// <para><b>要防的失效</b>：① 短回复也被摘要（用户得多打一句"详细"才看到完整内容，
/// 纯属添堵）；② A 群展开 B 群的回复（会话串话）；③ 过期内容被当成当前的展开；
/// ④ 摘要里带半截 Markdown 围栏，手机端又重叠。</para>
/// </summary>
public class ReplyDigestTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Short_reply_is_sent_verbatim_and_not_cached()
    {
        var store = new ReplyDigestStore();
        var (send, digested) = store.Prepare("s1", "好的，已完成。", T0);

        digested.Should().BeFalse();
        send.Should().Be("好的，已完成。");
        store.TakeFull("s1", T0).Should().BeNull("短回复不该占缓存");
    }

    [Fact]
    public void Long_reply_is_digested_and_full_text_cached()
    {
        var store = new ReplyDigestStore();
        var full = "第一行结论\n第二行要点\n第三行依据\n" + new string('x', 400);

        var (send, digested) = store.Prepare("s1", full, T0);
        digested.Should().BeTrue();
        send.Should().Contain("第一行结论");
        send.Should().Contain("回复「详细」展开完整内容");
        send.Should().NotContain(new string('x', 400), "摘要里不该塞全文");

        store.TakeFull("s1", T0).Should().Be(full);
    }

    [Fact]
    public void Digest_skips_fences_and_table_separators()
    {
        var text = "结论先行\n```\njournalctl -b\n```\n| a | b |\n| --- | --- |\n## 小标题\n细节在这里";

        var digest = ReplyDigestStore.Digest(text, maxLines: 4);
        digest.Should().Contain("结论先行");
        digest.Should().Contain("小标题");
        digest.Should().NotContain("```");
        digest.Should().NotContain("| --- |", "表格分隔线会让手机端渲染错乱");
    }

    [Theory]
    [InlineData("详细")]
    [InlineData("详细。")]
    [InlineData(" 展开 ")]
    [InlineData("FULL")]
    [InlineData("more?")]
    public void Detail_triggers_are_recognized(string text)
        => ReplyDigestStore.IsDetailRequest(text).Should().BeTrue();

    [Theory]
    [InlineData("详细说说")]
    [InlineData("把这个讲详细点")]
    [InlineData("")]
    public void Near_misses_are_not_triggers(string text)
        => ReplyDigestStore.IsDetailRequest(text).Should().BeFalse("不能抢走正常问句");

    [Fact]
    public void Expired_entry_is_dropped()
    {
        var store = new ReplyDigestStore { Ttl = TimeSpan.FromMinutes(10) };
        store.Prepare("s1", new string('a', 400), T0);

        store.TakeFull("s1", T0.AddMinutes(11)).Should().BeNull();
        store.TakeFull("s1", T0).Should().BeNull("过期时已清除，之后再取也没有");
    }

    [Fact]
    public void Sessions_are_isolated()
    {
        var store = new ReplyDigestStore();
        store.Prepare("group:A", "A 的长回复 " + new string('a', 400), T0);
        store.Prepare("group:B", "B 的长回复 " + new string('b', 400), T0);

        store.TakeFull("group:A", T0)!.Should().Contain("A 的长回复");
        store.TakeFull("group:B", T0)!.Should().Contain("B 的长回复");
    }

    [Fact]
    public void New_short_reply_invalidates_old_long_one()
    {
        var store = new ReplyDigestStore();
        store.Prepare("s1", new string('a', 400), T0);
        store.Prepare("s1", "短回复", T0.AddSeconds(5));

        store.TakeFull("s1", T0.AddSeconds(5)).Should().BeNull(
            "上一轮的长回复已被新短回复取代，否则用户回「详细」会展开过期内容");
    }
}
