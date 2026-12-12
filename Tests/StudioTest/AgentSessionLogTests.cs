using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 会话运行日志的看门人（2026-11-14）。
///
/// 它只做一件事：让「这一轮怎么结束的」在会话重开后仍然可读。
/// 三个必须成立的性质：
///   ① 追加写、坏行不毁整份（手工写坏一行，其它记录仍要读得出来）；
///   ② 会话之间隔离；
///   ③ 按**内容前缀**能把记录对回 UI 消息（不依赖序号——历史重建会丢空消息，序号不稳）。
/// </summary>
public class AgentSessionLogTests : IDisposable
{
    private readonly string _root;

    public AgentSessionLogTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-sess-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static AgentTurnRecord Rec(string head, string stop = "Cancelled") => new()
    {
        At = DateTimeOffset.Now,
        StopReason = stop,
        ToolCalls = 3,
        NoticeCode = "cancelled",
        NoticeText = "已停止生成（你点击了停止，或发起了新的请求）。",
        NoticeLevel = "Info",
        NoticeAction = "Continue",
        NoticeActionLabel = "继续生成",
        TextHead = head,
    };

    [Fact]
    public void RecordThenRead_RoundTrips()
    {
        AgentSessionLog.Record("s1", Rec("这是回复的开头"), _root);

        var records = AgentSessionLog.ReadRecent("s1", 8, _root);

        records.Should().HaveCount(1);
        records[0].NoticeCode.Should().Be("cancelled");
        records[0].NoticeText.Should().Contain("已停止生成");
        records[0].NoticeActionLabel.Should().Be("继续生成");
        records[0].ToolCalls.Should().Be(3);
        records[0].TextHead.Should().Be("这是回复的开头");
    }

    [Fact]
    public void BadLine_DoesNotBreakOtherRecords()
    {
        AgentSessionLog.Record("s1", Rec("第一条"), _root);
        File.AppendAllText(AgentSessionLog.PathOf("s1", _root), "{ 这不是合法 JSON" + Environment.NewLine);
        AgentSessionLog.Record("s1", Rec("第二条"), _root);

        var records = AgentSessionLog.ReadRecent("s1", 8, _root);

        records.Should().HaveCount(2, "单行坏数据只跳过自己，不能毁掉整份日志");
        records.Select(r => r.TextHead).Should().BeEquivalentTo(["第一条", "第二条"]);
    }

    [Fact]
    public void ReadRecent_ReturnsNewestFirst_AndCaps()
    {
        for (int i = 1; i <= 10; i++) AgentSessionLog.Record("s1", Rec($"第{i}条"), _root);

        var records = AgentSessionLog.ReadRecent("s1", 3, _root);

        records.Should().HaveCount(3);
        records[0].TextHead.Should().Be("第10条", "最新的在最前，方便恢复时优先匹配");
    }

    [Fact]
    public void Sessions_AreIsolated()
    {
        AgentSessionLog.Record("s1", Rec("甲的回复"), _root);

        AgentSessionLog.ReadRecent("s2", 8, _root).Should().BeEmpty();
    }

    [Fact]
    public void MissingSession_ReturnsEmpty_NotThrow()
    {
        AgentSessionLog.ReadRecent("never-existed", 8, _root).Should().BeEmpty();
    }

    [Fact]
    public void Matches_UsesContentPrefix_NotIndex()
    {
        var record = Rec("测试失败的原因是元素定位超时");

        // 历史重建后的消息正文可能带额外换行/空白——归一化后仍应命中
        AgentSessionLog.Matches(record, "测试失败的原因是元素定位超时\n\n第二段内容")
            .Should().BeTrue("前缀相同即视为同一条消息");

        AgentSessionLog.Matches(record, "另一条完全不同的回复").Should().BeFalse();
        AgentSessionLog.Matches(record, "").Should().BeFalse();
    }

    [Fact]
    public void Matches_ToleratesWhitespaceDifferences()
    {
        var record = new AgentTurnRecord { TextHead = AgentSessionLog.NormalizeHead("第一行\n\n第二行", 60) };
        record.TextHead.Should().Be("第一行 第二行", "空白要压缩成单空格，否则两侧对不上");

        AgentSessionLog.Matches(record, "  第一行   第二行  ").Should().BeTrue();
    }

    [Fact]
    public void EmptyHead_NeverMatches()
    {
        var record = Rec("");
        AgentSessionLog.Matches(record, "任意内容").Should().BeFalse("空内容的消息不该被恢复提示条");
    }

    // ── 2026-11-14 扩展：四类事件 + 耗时 + 结局从日志派生 ─────────────────────

    [Fact]
    public void FourEventKinds_AreWrittenInOrder_AndShareRunId()
    {
        var runId = AgentSessionLog.BeginRun("ev", _root);
        AgentSessionLog.RecordTool("ev", runId, AgentLogKind.ToolCall, "ReadFile", "c1", _root);
        AgentSessionLog.RecordTool("ev", runId, AgentLogKind.ToolResult, null, "c1", _root);
        AgentSessionLog.RecordEnd("ev", Rec("答复开头"), _root);

        var events = AgentSessionLog.ReadEvents("ev", _root);

        events.Select(e => e.Kind).Should().Equal(
            AgentLogKind.TurnStart, AgentLogKind.ToolCall, AgentLogKind.ToolResult, AgentLogKind.TurnEnd);
        events.Should().OnlyContain(e => e.RunId == runId, "同一次 run 的事件必须用 runId 串起来");
        events[1].ToolName.Should().Be("ReadFile");
        events[2].CallId.Should().Be("c1");
    }

    [Fact]
    public void RecordEnd_DerivesDuration_FromTurnStart()
    {
        AgentSessionLog.Record("dur", new AgentTurnRecord
        {
            Kind = AgentLogKind.TurnStart,
            RunId = "r-dur",
            At = DateTimeOffset.Now.AddSeconds(-2),
        }, _root);

        AgentSessionLog.RecordEnd("dur", Rec("耗时测试"), _root);

        var end = AgentSessionLog.DeriveOutcome("dur", _root)!;
        end.DurationMs.Should().NotBeNull("耗时必须从 turn/start 派生，不能只在内存里算");
        end.DurationMs!.Value.Should().BeGreaterThanOrEqualTo(1500);
    }

    [Fact]
    public void RecordEnd_DerivesToolCalls_FromToolCallEvents()
    {
        var runId = AgentSessionLog.BeginRun("calls", _root);
        AgentSessionLog.RecordTool("calls", runId, AgentLogKind.ToolCall, "ListDirectory", "c1", _root);
        AgentSessionLog.RecordTool("calls", runId, AgentLogKind.ToolResult, null, "c1", _root);
        AgentSessionLog.RecordTool("calls", runId, AgentLogKind.ToolCall, "ReadFile", "c2", _root);
        AgentSessionLog.RecordTool("calls", runId, AgentLogKind.ToolResult, null, "c2", _root);

        // 调用方给 0（内存计数丢失的场景），结局仍要从事件派生出来
        var record = Rec("工具调用统计");
        record.ToolCalls = 0;
        AgentSessionLog.RecordEnd("calls", record, _root);

        AgentSessionLog.DeriveOutcome("calls", _root)!.ToolCalls.Should().Be(2,
            "工具调用数从 tool/call 事件派生，重开会话也读得到");
    }

    [Fact]
    public void ReadRecent_ReturnsOnlyTurnEnds_ToolEventsDoNotCrowdOutOutcomes()
    {
        var runId = AgentSessionLog.BeginRun("crowd", _root);
        for (int i = 0; i < 12; i++)
            AgentSessionLog.RecordTool("crowd", runId, AgentLogKind.ToolCall, "T" + i, "c" + i, _root);
        AgentSessionLog.RecordEnd("crowd", Rec("唯一结局"), _root);

        var recent = AgentSessionLog.ReadRecent("crowd", 8, _root);

        recent.Should().ContainSingle("12 条工具事件不能把 turn/end 挤出最近 8 条");
        recent[0].TextHead.Should().Be("唯一结局");
    }

    [Fact]
    public void LastOpenRunId_IsNullAfterEnd()
    {
        var runId = AgentSessionLog.BeginRun("open", _root);
        AgentSessionLog.LastOpenRunId("open", _root).Should().Be(runId);

        AgentSessionLog.RecordEnd("open", Rec("闭合"), _root);
        AgentSessionLog.LastOpenRunId("open", _root).Should().BeNull();
    }

    [Fact]
    public void LegacyLineWithoutKind_IsStillATurnEnd()
    {
        // 旧版日志没有 kind 字段 ⇒ 反序列化时取默认值 turn/end，不能把老会话的提示条弄丢
        File.AppendAllText(AgentSessionLog.PathOf("legacy", _root),
            "{\"at\":\"2026-11-14T10:00:00+08:00\",\"stopReason\":\"Cancelled\",\"toolCalls\":2," +
            "\"noticeText\":\"已停止生成\",\"noticeLevel\":\"Info\",\"textHead\":\"旧记录的开头\"}" +
            Environment.NewLine);

        var recent = AgentSessionLog.ReadRecent("legacy", 8, _root);

        recent.Should().ContainSingle();
        recent[0].TextHead.Should().Be("旧记录的开头");
        recent[0].IsTurnEnd.Should().BeTrue();
    }

    [Fact]
    public void DeriveOutcome_IsTheNewestTurnEnd()
    {
        AgentSessionLog.Record("derive", Rec("第一条"), _root);
        AgentSessionLog.Record("derive", Rec("第二条"), _root);

        AgentSessionLog.DeriveOutcome("derive", _root)!.TextHead.Should().Be("第二条");
    }

    private static string CodeOnly(string relative)
    {
        var raw = File.ReadAllText(Path.Combine(TestRepo.Root(), relative), Encoding.UTF8);
        return string.Join("\n", raw.Replace("\r\n", "\n").Split('\n')
            .Select(line =>
            {
                var idx = line.IndexOf("//", System.StringComparison.Ordinal);
                return idx < 0 ? line : line[..idx];
            }));
    }

    [Fact]
    public void AgentService_WritesStartAndToolEvents()
    {
        var code = CodeOnly("src/Agent/Services/AgentService.cs");

        code.Should().Contain("BeginSessionRun()", "每轮必须有 turn/start，否则耗时无从派生");
        code.Should().Contain("AgentSessionLog.BeginRun(sid)");
        code.Should().Contain("AgentLogKind.ToolCall");
        code.Should().Contain("AgentLogKind.ToolResult");
    }

    [Fact]
    public void ChatPanel_DoesNotWriteTurnEndItself()
    {
        var chat = CodeOnly("src/ChatModule/ViewModels/ChatPanelViewModel.cs");
        var service = CodeOnly("src/Agent/Services/AgentService.cs");

        // ★ 2026-11-29(P2-31)：turn/end 统一由 AgentService 收口。
        //   旧实现只有 ChatPanel 写 ⇒ 控制台/Web/程序化调用每轮留一个开放的 turn/start，
        //   下一轮被崩溃恢复当成 interrupted。两处都写则一轮算成两轮。
        chat.Should().NotContain("AgentSessionLog.RecordEnd(",
            "每个 run 只能有一条 turn/end：UI 再写一条就把一轮统计成两轮");
        chat.Should().NotContain("AgentSessionLog.Record(CurrentSessionId");

        service.Should().Contain("AgentSessionLog.RecordEnd(",
            "收口必须在 AgentService：所有调用方（UI / 控制台 / Web / 子 Agent）都要有一条 end");
        service.Should().Contain("runId: _currentRunId",
            "必须显式带上自己的 runId，不能靠\"扫最后一个开放的 run\"（会关掉别人的）");
    }

    // ── 事件日志裁剪（2026-11-29）──────────────────────────────────────────

    [Fact]
    public void Trim_WithoutTurnEnd_DoesNotCut_OpenRun()
    {
        // 整个文件没有 turn/end（单一超长 run）时绝不裁——剪掉 turn/start 会留下
        // 孤儿 tool/call，CloseInterruptedRun 找不到闭合点，端点 400 / 副作用重放。
        var lines = Enumerable.Range(0, 3000)
            .Select(i => "{\"kind\":\"tool/call\",\"runId\":\"r1\"}").ToArray();
        AgentSessionLog.ComputeKeepFrom(lines).Should().Be(0);
    }

    [Fact]
    public void Trim_KeepsOpenPrefixAfterLastTurnEnd()
    {
        var keep = AgentSessionLog.MinKeepLines;
        var lines = new List<string>();
        // 大量已闭合历史
        for (int i = 0; i < keep * 2; i++)
            lines.Add("{\"kind\":\"tool/call\",\"runId\":\"old\"}");
        lines.Add("{\"kind\":\"turn/end\",\"runId\":\"old\"}");
        // 未闭合 run 的两条事件（必须被保留）
        lines.Add("{\"kind\":\"turn/start\",\"runId\":\"open\"}");
        lines.Add("{\"kind\":\"tool/call\",\"runId\":\"open\"}");

        var from = AgentSessionLog.ComputeKeepFrom(lines);
        from.Should().BeGreaterThan(0, "超限应当裁剪");
        var kept = lines.Skip(from).ToList();
        kept.Should().Contain("{\"kind\":\"turn/start\",\"runId\":\"open\"}",
            "未闭合 run 的 turn/start 必须留下，否则崩溃恢复找不到闭合点");
        kept.Should().Contain("{\"kind\":\"tool/call\",\"runId\":\"open\"}");
        kept.Count.Should().BeGreaterThanOrEqualTo(keep, "至少保留 MinKeepLines 条历史");
    }

    [Fact]
    public void Trim_BelowLimit_KeepsWholeFile()
    {
        var lines = Enumerable.Range(0, 10)
            .Select(i => "{\"kind\":\"turn/end\",\"runId\":\"x\"}").ToArray();
        // 起点已在文件头 ⇒ 不裁（返回 0）
        AgentSessionLog.ComputeKeepFrom(lines).Should().Be(0);
    }
}
