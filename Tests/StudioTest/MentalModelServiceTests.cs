using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 常驻答案提纯（2026-12-05，调研报告 ⑤ 来源 ①）。
///
/// <para><b>判定规则</b>（缺一不可）：跨 ≥2 个会话；累计 Proof ≥3；正文 &lt;500 字；
/// 无「这次 / 当前 / 本次 / 刚才」这类时效词。</para>
///
/// <para><b>为什么每条都要单独测</b>：这些条件任意一条放宽，都会让"一次性结论"混进
/// 常驻答案——而常驻答案是**每轮都注入**的，错一条就一直在误导模型，且没人会发现。</para>
/// </summary>
public class MentalModelServiceTests
{
    private static WorkingMemoryEntry E(string text, int proof, string? evidence = null, int minutesAgo = 0)
    {
        var e = new WorkingMemoryEntry
        {
            Id = "x", Text = text, Proof = proof,
            At = DateTime.Now.AddMinutes(-minutesAgo),
            LastConfirmed = DateTime.Now.AddMinutes(-minutesAgo),
        };
        if (evidence != null) e.Evidence.Add(evidence);
        return e;
    }

    private static List<MentalModelEntry> Extract(params (string SessionId, WorkingMemoryEntry Entry)[] items)
        => MentalModelService.Extract(items);

    [Fact]
    public void CrossSession_WithEnoughProof_IsPromoted()
    {
        var result = Extract(
            ("s1", E("这个项目用 build.bat 构建", 2, "AGENTS.md")),
            ("s2", E("这个项目用 build.bat 构建", 1, "docs/build.md")));

        result.Should().ContainSingle();
        result[0].Sessions.Should().Be(2);
        result[0].Proof.Should().Be(3);
        result[0].Evidence.Should().HaveCount(2, "跨会话的证据要合并");
    }

    [Fact]
    public void SingleSession_EvenWithManyProofs_IsRejected()
    {
        // 一个会话里刷十次 = 同一个上下文的自说自话，不是"复用"
        Extract(("s1", E("只在一次会话里反复确认的结论", 10))).Should().BeEmpty();
    }

    [Fact]
    public void TooFewProofs_IsRejected()
    {
        Extract(("s1", E("确认不足", 1)), ("s2", E("确认不足", 1))).Should().BeEmpty("累计只有 2 次");
    }

    [Fact]
    public void LongAnswers_AreRejected()
    {
        string longText = new string('长', MentalModelService.MaxEntryChars + 1);

        Extract(("s1", E(longText, 3)), ("s2", E(longText, 1)))
            .Should().BeEmpty("超过 500 字就不是答案，是文档 —— 该走 RAG");
    }

    [Theory]
    [InlineData("这次改用 FTS5 索引")]
    [InlineData("当前分支不能直接构建")]
    [InlineData("本次同步很慢")]
    [InlineData("刚才那个报错是权限问题")]
    public void TimelinessWords_AreRejected(string text)
    {
        Extract(("s1", E(text, 3)), ("s2", E(text, 1)))
            .Should().BeEmpty("带时效词的结论三个月后就不成立了");
    }

    [Fact]
    public void DifferentSessions_SameTextMerges()
    {
        // 三个会话各确认一次，归一化后是同一句（空格差异不算不同）
        var result = Extract(
            ("s1", E("用户偏好中文回答", 1)),
            ("s2", E("用户偏好中文回答 ", 1)),
            ("s3", E(" 用户偏好中文回答", 1)));

        result.Should().ContainSingle();
        result[0].Sessions.Should().Be(3);
        result[0].Proof.Should().Be(3);
    }

    [Fact]
    public void Results_AreOrderedBySessionBreadth()
    {
        var result = Extract(
            ("s1", E("两个会话确认三次", 2)),
            ("s2", E("两个会话确认三次", 1)),
            ("s1", E("三个会话确认三次", 1)),
            ("s2", E("三个会话确认三次", 1)),
            ("s3", E("三个会话确认三次", 1)));

        result.Should().HaveCount(2);
        result[0].Text.Should().Be("三个会话确认三次", "跨的会话越多越可信，排前面");
    }

    [Fact]
    public void Render_IncludesSessionsAndProof()
    {
        var text = MentalModelService.Render(
        [
            new MentalModelEntry { Text = "这个项目用 build.bat 构建", Proof = 5, Sessions = 3 },
        ]);

        text.Should().Contain("常驻答案");
        text.Should().Contain("3 个会话确认 5 次");
        text.Should().Contain("以当前内容为准", "要告诉模型：看到冲突时不盲信常驻答案");
    }

    [Fact]
    public void SaveAndLoad_RoundTrips()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mm_{Guid.NewGuid():N}");
        try
        {
            var entries = new List<MentalModelEntry>
            {
                new() { Text = "结论 A", Proof = 4, Sessions = 2, Evidence = ["docs/a.md"] },
            };

            MentalModelService.Save(entries, root);
            var loaded = MentalModelService.Load(root);

            loaded.Should().ContainSingle();
            loaded[0].Text.Should().Be("结论 A");
            loaded[0].Evidence.Should().Contain("docs/a.md");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void EmptySave_RemovesFile()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mm_{Guid.NewGuid():N}");
        try
        {
            MentalModelService.Save([new MentalModelEntry { Text = "x", Proof = 3, Sessions = 2 }], root);
            File.Exists(MentalModelService.PathOf(root)).Should().BeTrue();

            MentalModelService.Save(new List<MentalModelEntry>(), root);
            File.Exists(MentalModelService.PathOf(root)).Should().BeFalse("没有常驻答案时不该留空文件");
            MentalModelService.Load(root).Should().BeEmpty();
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void Refresh_ReadsAllSessions()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mm_{Guid.NewGuid():N}");
        try
        {
            var memory = new WorkingMemoryService(root);

            // 两个会话各写同一个结论，把它推过阈值
            memory.Append("s1", "这个项目用 build.bat 构建", "AGENTS.md");
            memory.Append("s2", "这个项目用 build.bat 构建");
            memory.Append("s2", "这个项目用 build.bat 构建");   // 同一分钟 ⇒ 不累加

            // 把 s2 的确认时间推远再确认一次，让它变成 2 次
            var e2 = memory.LoadEntries("s2");
            e2[0].LastConfirmed = DateTime.Now.AddMinutes(-10);
            memory.SaveEntries("s2", e2);
            memory.Append("s2", "这个项目用 build.bat 构建");

            var result = MentalModelService.Refresh(memory, root);

            result.Should().ContainSingle();
            result[0].Sessions.Should().Be(2);
            result[0].Proof.Should().Be(3);
            MentalModelService.Load(root).Should().ContainSingle("Refresh 要落盘");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
}
