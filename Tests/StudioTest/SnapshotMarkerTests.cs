using System;
using System.Linq;
using Agent.Providers;
using FluentAssertions;
using MEAI = Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 历史快照标注（2026-12-11，历史污染治本）。
///
/// <para><b>要防的失效</b>：① "最新版本=X"被当裸事实写进历史，KB 更新后仍锚定模型；
/// ② 追溯类问题（"V2.36 的测试报告"）被误标 → 下次读历史里连追溯问题都带一堆噪声；
/// ③ 重复标注 → 每次读历史越来越长；④ 标注把原文弄丢 → 不可追溯。</para>
/// </summary>
public class SnapshotMarkerTests
{
    // 用东八区构造，避免测试机时区差异影响断言（Annotate 按本地时间标注）
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 13, 52, 0, TimeSpan.FromHours(8));

    [Fact]
    public void Current_version_claim_is_marked()
    {
        var text = "物联网开发平台最新的版本是 V2.38.261012。依据：《038_集成测试_...261012_功能测试报告》";

        var marked = SnapshotMarker.Annotate(text, T0);
        // Annotate 按本地时间标注 —— 用 T0 的本地时间算，不依赖测试机时区
        marked.Should().Contain($"【当时快照 {T0.ToLocalTime():yyyy-MM-dd HH:mm}】");
        marked.Should().Contain("以知识库最新检索为准");
        marked.Should().Contain(text, "原文完整保留，可追溯");
    }

    [Theory]
    [InlineData("当前版本 V2.38.261125")]
    [InlineData("目前最新的版是 V2.38.261125")]
    [InlineData("现行版本为 V2.38.261012")]
    public void Variants_are_recognized(string text)
        => SnapshotMarker.IsTimeSensitive(text).Should().BeTrue();

    [Theory]
    [InlineData("V2.36 的测试报告在《038_集成测试_...》", "追溯问题不含最新/当前")]
    [InlineData("这个版本修复了哪些漏洞？", "没有具体版本号")]
    [InlineData("最新版本有哪些新功能？", "没有给出版本号，不是结论")]
    public void Non_claims_are_not_marked(string text, string because)
    {
        SnapshotMarker.Annotate(text, T0).Should().Be(text, because);
    }

    [Fact]
    public void Marking_is_idempotent()
    {
        var once = SnapshotMarker.Annotate("最新版本 V2.38.261012", T0);
        var twice = SnapshotMarker.Annotate(once, T0.AddMinutes(5));

        twice.Should().Be(once, "重复读写历史不该越标越长");
    }

    [Fact]
    public void ApplyToMessage_marks_contents_not_text_property()
    {
        // ★ 真实历史里的 assistant 消息正文在 Contents 里，Text 属性是 null。
        //   只判 Text 会静默漏标 —— 这条钉住标注落点对 Contents 生效。
        var textContent = new MEAI.TextContent("物联网最新版本是 V2.38.261012");
        var msg = new MEAI.ChatMessage(MEAI.ChatRole.Assistant,
        [
            new MEAI.TextReasoningContent("用户在问版本，我看文档里是 261012"),
            textContent,
        ]);

        var marked = SnapshotMarker.ApplyToMessage(msg, T0);

        marked.Should().NotBeSameAs(msg, "要返回新对象，不动原消息(本轮给用户的回复不受影响)");
        var texts = marked.Contents.OfType<MEAI.TextContent>().ToList();
        texts.Should().ContainSingle();
        texts[0].Text.Should().Contain("【当时快照");
        // reasoning 不标 —— 那是模型思考，标它纯属噪声
        marked.Contents.OfType<MEAI.TextReasoningContent>().Single().Text.Should()
            .Be("用户在问版本，我看文档里是 261012");
    }

    [Fact]
    public void ApplyToMessage_leaves_user_messages_untouched()
    {
        var msg = new MEAI.ChatMessage(MEAI.ChatRole.User, "最新版本是多少");
        SnapshotMarker.ApplyToMessage(msg, T0).Should().BeSameAs(msg);
    }

    [Fact]
    public void Empty_text_is_untouched()
    {
        SnapshotMarker.Annotate(null, T0).Should().BeEmpty();
        SnapshotMarker.Annotate("", T0).Should().BeEmpty();
    }
}
