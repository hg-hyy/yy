using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 工作记忆的结构化条目（2026-12-04，调研报告 ① 方案 A）。
///
/// <para><b>验什么</b>：原来的 <c>memory.md</c> 是自由文本 —— 同一条结论写十遍就是十行，
/// 写在两处矛盾也没人管。改成条目后要保证三件事：</para>
/// <list type="number">
///   <item><description>同一结论再写 = <c>Proof++</c>，不是新增一行；</description></item>
///   <item><description>同一分钟内的重复（重试/重发）**不**虚增次数；</description></item>
///   <item><description>旧 <c>memory.md</c> 能无损迁移成条目（用户已积累的不能丢）。</description></item>
/// </list>
/// </summary>
public class WorkingMemoryEntryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"wm_{Guid.NewGuid():N}");
    private readonly WorkingMemoryService _svc;
    private const string Sid = "sess-1";

    public WorkingMemoryEntryTests()
    {
        _svc = new WorkingMemoryService(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void ReadWorkingMemory_Empty_ClarifiesHistoryIsSeparate()
    {
        // ★ 2026-12-10：空工作记忆不能让模型以为"没有上一轮"——历史由 VectorChatHistoryProvider
        //   另外提供，两者不是一回事。旧文案只说"还没有工作记忆"，模型据此对用户说"我不知道刚才聊了什么"。
        var tools = new Agent.Tools.WorkingMemoryTools(_svc, () => Sid);

        var text = tools.ReadWorkingMemory();

        text.Should().Contain("不代表没有历史");
        text.Should().Contain("对话原文仍会随请求提供");
    }

    [Fact]
    public void Append_CreatesEntry_WithProofOne()
    {
        _svc.Append(Sid, "用户偏好中文回答");

        var entries = _svc.LoadEntries(Sid);
        entries.Should().ContainSingle();
        entries[0].Text.Should().Be("用户偏好中文回答");
        entries[0].Proof.Should().Be(1);
        entries[0].Id.Should().StartWith("mem-");
    }

    [Fact]
    public void Append_SameConclusion_IncrementsProof()
    {
        _svc.Append(Sid, "索引走 FTS5 逐字预切");

        // 把"最后确认"推到 10 分钟前，模拟隔一轮再确认（同一分钟内按重试处理，不累加）
        var entries = _svc.LoadEntries(Sid);
        entries[0].LastConfirmed = DateTime.Now.AddMinutes(-10);
        _svc.SaveEntries(Sid, entries);

        _svc.Append(Sid, "索引走 FTS5 逐字预切");

        var after = _svc.LoadEntries(Sid);
        after.Should().ContainSingle("同一结论再确认不该新增一行");
        after[0].Proof.Should().Be(2);
    }

    [Fact]
    public void Append_SameMinute_DoesNotDoubleCount()
    {
        _svc.Append(Sid, "结论 A");
        _svc.Append(Sid, "结论 A");   // 同一分钟内 = 重试/重发

        _svc.LoadEntries(Sid)[0].Proof.Should().Be(1, "重试不该把确认次数刷上去");
    }

    [Fact]
    public void Append_WhitespaceDifferences_AreTreatedAsSame()
    {
        _svc.Append(Sid, "结论   带多余空格");

        var entries = _svc.LoadEntries(Sid);
        entries[0].LastConfirmed = DateTime.Now.AddMinutes(-10);
        _svc.SaveEntries(Sid, entries);

        _svc.Append(Sid, "  结论 带多余空格  ");

        _svc.LoadEntries(Sid).Should().ContainSingle("归一化后是同一句");
    }

    [Fact]
    public void Append_Evidence_Accumulates()
    {
        _svc.Append(Sid, "结论 B", "docs/a.md");

        var entries = _svc.LoadEntries(Sid);
        entries[0].LastConfirmed = DateTime.Now.AddMinutes(-10);
        _svc.SaveEntries(Sid, entries);

        _svc.Append(Sid, "结论 B", "工具 SearchDocs");

        var after = _svc.LoadEntries(Sid);
        after[0].Evidence.Should().BeEquivalentTo(["docs/a.md", "工具 SearchDocs"]);
    }

    [Fact]
    public void Load_RendersProofCount_AndSortsByProof()
    {
        _svc.Append(Sid, "低置信结论");
        _svc.Append(Sid, "高置信结论");

        var entries = _svc.LoadEntries(Sid);
        entries.First(e => e.Text == "高置信结论").Proof = 5;
        _svc.SaveEntries(Sid, entries);

        var text = _svc.Load(Sid);

        text.Should().Contain("确认 5 次");
        text.IndexOf("高置信结论", StringComparison.Ordinal)
            .Should().BeLessThan(text.IndexOf("低置信结论", StringComparison.Ordinal),
                "确认次数多的排前面 —— 注入时最重要的先被看到");
    }

    [Fact]
    public void LoadDetailed_IncludesEvidence_ButLoadDoesNot()
    {
        _svc.Append(Sid, "结论 C", "docs/b.md");

        _svc.Load(Sid).Should().NotContain("docs/b.md", "注入要省 token，证据只在工具里给");
        _svc.LoadDetailed(Sid).Should().Contain("docs/b.md");
    }

    [Fact]
    public void LegacyMarkdown_IsMigratedToListEntries()
    {
        // 模拟旧版本留下的 memory.md
        Directory.CreateDirectory(Path.Combine(_root, Sid));
        File.WriteAllText(_svc.GetMemoryPath(Sid),
            "# 会话工作记忆 sess-1\n\n- [2026-11-30 10:00] 旧结论一\n- [2026-11-30 11:00] 旧结论二\n");

        var entries = _svc.LoadEntries(Sid);

        entries.Should().HaveCount(2, "迁移要保住用户已有的每一条");
        entries[0].Text.Should().Be("旧结论一");
        entries[0].At.Should().Be(new DateTime(2026, 11, 30, 10, 0, 0), "旧格式里的时间戳要保留");
    }

    [Fact]
    public void Save_SplitsLinesIntoEntries_AndKeepsHeadingText()
    {
        _svc.Save(Sid, "## 标题\n\n第一条\n第二条\n");

        var entries = _svc.LoadEntries(Sid);

        // 标题不是"一条记忆"，但**内容不能丢** —— 直接跳过 `#` 行会让「# 新记忆」整段消失
        entries.Select(e => e.Text).Should().BeEquivalentTo(["标题", "第一条", "第二条"]);
        entries.Should().HaveCount(3, "整体覆盖后仍是结构化条目，不退回自由文本");
    }

    [Fact]
    public void Clear_RemovesBothFiles()
    {
        _svc.Append(Sid, "要清掉的结论");
        _svc.Clear(Sid);

        File.Exists(_svc.GetEntriesPath(Sid)).Should().BeFalse();
        File.Exists(_svc.GetMemoryPath(Sid)).Should().BeFalse();
        _svc.Load(Sid).Should().BeEmpty();
    }

    // ── 轮次存档与结论分离（方案 B，2026-12-05） ─────────────────────

    [Fact]
    public void AppendTurn_WritesTurnsFile_NotEntries()
    {
        _svc.AppendTurn(Sid, "登录超时怎么处理", "把阈值改到 3000ms");

        File.Exists(_svc.GetTurnsPath(Sid)).Should().BeTrue();
        File.Exists(_svc.GetEntriesPath(Sid)).Should().BeFalse("问答存档不该进 memory.json");
        _svc.LoadEntries(Sid).Should().BeEmpty();
    }

    [Fact]
    public void Load_HidesTurnLogs_ButLoadEntriesKeeps()
    {
        // 模拟旧数据：结论与问答混在一起
        _svc.SaveEntries(Sid,
        [
            new WorkingMemoryEntry { Id = "a", Text = "项目用 build.bat 构建", Proof = 2 },
            new WorkingMemoryEntry { Id = "b", Text = "问：这段代码什么意思 → 答：无" },
        ]);

        _svc.Load(Sid).Should().Contain("项目用 build.bat 构建")
            .And.NotContain("这段代码什么意思", "问答不该被注入");

        _svc.LoadEntries(Sid).Should().HaveCount(2, "底层数据还在（提纯/迁移要用）");
    }

    [Fact]
    public void Migration_MovesOldTurnLogsToTurnsFile()
    {
        // 旧版本留下的 memory.json：一条结论 + 两条问答
        _svc.SaveEntries(Sid,
        [
            new WorkingMemoryEntry { Id = "a", Text = "项目用 build.bat 构建", Proof = 1 },
            new WorkingMemoryEntry { Id = "b", Text = "问：怎么构建 → 答：build.bat" },
            new WorkingMemoryEntry { Id = "c", Text = "问：怎么跑测试 → 答：Test.exe" },
        ]);

        // 下一轮对话触发迁移
        _svc.AppendTurn(Sid, "新问题", "新回答");

        _svc.LoadEntries(Sid).Should().ContainSingle("迁完只剩结论");
        _svc.LoadEntries(Sid)[0].Text.Should().Be("项目用 build.bat 构建");

        var turns = _svc.LoadTurns(Sid, 10);
        turns.Should().Contain("怎么构建").And.Contain("怎么跑测试").And.Contain("新问题");
    }

    [Fact]
    public void MaxTurns_TrimsOldest()
    {
        for (int i = 0; i < WorkingMemoryService.MaxTurns + 5; i++)
            _svc.AppendTurn(Sid, $"问题{i:D3}");

        var turns = _svc.LoadTurns(Sid, 1000);
        turns.Should().NotContain("问题000", "最旧的要被裁掉");
        turns.Should().Contain($"问题{WorkingMemoryService.MaxTurns + 4:D3}", "最新的要留着");
    }

    [Fact]
    public void Clear_RemovesTurnsToo()
    {
        _svc.AppendTurn(Sid, "问题");
        _svc.Clear(Sid);

        File.Exists(_svc.GetTurnsPath(Sid)).Should().BeFalse();
    }

    [Fact]
    public void ViewFile_IsStillHumanReadable()
    {
        _svc.Append(Sid, "用户偏好中文回答");

        var view = File.ReadAllText(_svc.GetMemoryPath(Sid));

        view.Should().Contain("工作记忆");
        view.Should().Contain("用户偏好中文回答", "用户打开 memory.md 要能直接读");
    }
}
