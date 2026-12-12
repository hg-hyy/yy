using System.Linq;
using Agent.Services;
using Agent.Tools;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 零上下文评审协议（2026-12-11，EGM Goldfish）。
///
/// <para>这套测试守的不是"评审能不能发现问题"，而是**决策纪律**：
/// 什么时候算完、改完要不要再看、评审没跑成能不能算通过、自评能不能冒充评审。
/// EGM 自己的数据说强模型裸跑已能找到 97–100% 的真问题 —— 价值不在检出率，
/// 所以判据全部围绕"模型会不会给自己放行"。</para>
/// </summary>
[Collection("ReviewState")]
public class ReviewProtocolTests : IDisposable
{
    private const string Reviewer = "code-reviewer";

    public ReviewProtocolTests() => ReviewProtocol.ResetAll();

    public void Dispose() => ReviewProtocol.ResetAll();

    // ── 评审者必须只读 ─────────────────────────────────────────────────────

    [Fact]
    public void Reviewer_tools_must_be_read_only()
    {
        ReviewProtocol.ValidateReviewerTools(["ReadFile", "SearchFiles", "ReadWorkspace"]).Should().BeNull();

        ReviewProtocol.ValidateReviewerTools(["ReadFile", "CreateFile"])
            .Should().Contain("只读").And.Contain("CreateFile",
                "评审者改文件 = 既当运动员又当裁判");

        ReviewProtocol.ValidateReviewerTools(["RunShellCommand"])
            .Should().NotBeNull("shell 能写任何东西，不能算只读");

        ReviewProtocol.ValidateReviewerTools([]).Should().NotBeNull("没有工具的评审只能凭印象说话");
    }

    [Fact]
    public void Unknown_tool_is_rejected_by_default()
    {
        // fail-closed：新增工具默认不可用于评审，避免"新加了个写工具，评审者顺手就能用"
        ReviewProtocol.ValidateReviewerTools(["ReadFile", "SomeNewTool"])
            .Should().Contain("SomeNewTool");
    }

    // ── 派出去到底能不能读到东西 ───────────────────────────────────────────

    [Fact]
    public void Reach_check_is_skipped_when_there_is_no_whitelist()
    {
        // parentVisible = null 表示全量模式（没有白名单），不该误报
        ReviewProtocol.ValidateReviewerReach(["ReadFile"], null).Should().BeNull();
    }

    [Fact]
    public void Reach_check_blocks_when_parent_whitelist_drops_the_read_tools()
    {
        var error = ReviewProtocol.ValidateReviewerReach(
            ["ReadFile", "SearchFiles"], parentVisible: ["CreateFile", "RunShellCommand"]);

        error.Should().Contain("ReadFile").And.Contain("勾选",
            "没勾读取工具时派出去只会回「我读不到文件」，白烧一次委派");
    }

    [Fact]
    public void Reach_check_passes_when_at_least_one_reader_survives()
    {
        ReviewProtocol.ValidateReviewerReach(
            ["ReadFile", "SearchFiles"], parentVisible: ["SearchFiles", "TodoRead"]).Should().BeNull();
    }

    [Fact]
    public void Reach_check_flags_a_definition_without_any_reader()
    {
        ReviewProtocol.ValidateReviewerReach(["GetCurrentDateTime"], parentVisible: ["GetCurrentDateTime"])
            .Should().Contain("读取工具", "只读但什么也看不见的评审者等于没派");
    }

    // ── 逐字转写是准入条件 ─────────────────────────────────────────────────

    [Fact]
    public void Clean_round_without_transcript_is_rejected()
    {
        var s = ReviewProtocol.Begin("t1", "改了 X", Reviewer);
        var error = ReviewProtocol.ValidateRecord(s, "task-1", ReviewProtocol.Verdict.Clean, "看了，没问题", []);
        error.Should().Contain("逐字转写", "写不出转写 = 没读懂，那一轮结论不可信");
    }

    [Fact]
    public void Transcript_alone_is_not_enough_when_findings_lack_evidence()
    {
        var s = ReviewProtocol.Begin("t2", "改了 X", Reviewer);
        var longTranscript = new string('转', ReviewProtocol.MinTranscriptChars + 10);

        ReviewProtocol.ValidateRecord(s, "task-1", ReviewProtocol.Verdict.Issues, longTranscript,
                [new ReviewProtocol.Finding { Severity = ReviewProtocol.Severity.Major, Title = "可能有问题", Evidence = "" }])
            .Should().Contain("证据", "没有锚点的问题是意见，不是评审");
    }

    [Fact]
    public void Verdict_must_match_findings()
    {
        var s = ReviewProtocol.Begin("t3", "改了 X", Reviewer);
        var transcript = new string('转', ReviewProtocol.MinTranscriptChars + 10);

        ReviewProtocol.ValidateRecord(s, "t", ReviewProtocol.Verdict.Clean, transcript,
            [new ReviewProtocol.Finding { Severity = ReviewProtocol.Severity.Nit, Title = "x", Evidence = "a.cs:1" }])
            .Should().Contain("clean");

        ReviewProtocol.ValidateRecord(s, "t", ReviewProtocol.Verdict.Issues, transcript, [])
            .Should().Contain("issues");
    }

    [Fact]
    public void Not_run_round_needs_no_transcript_but_never_counts_as_clean()
    {
        var s = ReviewProtocol.Begin("t4", "改了 X", Reviewer);

        ReviewProtocol.ValidateRecord(s, "task-1", ReviewProtocol.Verdict.NotRun, "", []).Should().BeNull();
        ReviewProtocol.Apply(s, "task-1", ReviewProtocol.Verdict.NotRun, []);

        s.CleanStreak.Should().Be(0);
        ReviewProtocol.CanSettle(s).Should().BeFalse("评审没跑成不能算通过");
        ReviewProtocol.Next(s).Should().Be(ReviewProtocol.NextAction.RunReviewer);
    }

    // ── 收敛：连续两轮 clean ───────────────────────────────────────────────

    [Fact]
    public void One_clean_round_is_not_settled()
    {
        var s = ReviewProtocol.Begin("t5", "改了 X", Reviewer);
        ReviewProtocol.Apply(s, "a", ReviewProtocol.Verdict.Clean, []);

        ReviewProtocol.CanSettle(s).Should().BeFalse("一轮 clean 可能只是这次没看仔细");
        ReviewProtocol.Next(s).Should().Be(ReviewProtocol.NextAction.RunReviewer);
    }

    [Fact]
    public void Two_consecutive_clean_rounds_settle()
    {
        var s = ReviewProtocol.Begin("t6", "改了 X", Reviewer);
        ReviewProtocol.Apply(s, "a", ReviewProtocol.Verdict.Clean, []);
        ReviewProtocol.Apply(s, "b", ReviewProtocol.Verdict.Clean, []);

        ReviewProtocol.CanSettle(s).Should().BeTrue();
        ReviewProtocol.Next(s).Should().Be(ReviewProtocol.NextAction.Settle);
    }

    [Fact]
    public void Issues_reset_the_streak()
    {
        var s = ReviewProtocol.Begin("t7", "改了 X", Reviewer);
        ReviewProtocol.Apply(s, "a", ReviewProtocol.Verdict.Clean, []);
        ReviewProtocol.Apply(s, "b", ReviewProtocol.Verdict.Issues,
            [new ReviewProtocol.Finding { Severity = ReviewProtocol.Severity.Blocker, Title = "空集合崩", Evidence = "x.cs:42" }]);

        s.CleanStreak.Should().Be(0);
        ReviewProtocol.Next(s).Should().Be(ReviewProtocol.NextAction.FixThenReview);
    }

    [Fact]
    public void Applied_fix_resets_streak_because_fix_is_not_settlement()
    {
        var s = ReviewProtocol.Begin("t8", "改了 X", Reviewer);
        ReviewProtocol.Apply(s, "a", ReviewProtocol.Verdict.Clean, []);
        ReviewProtocol.Apply(s, "b", ReviewProtocol.Verdict.Clean, []);
        ReviewProtocol.CanSettle(s).Should().BeTrue();

        ReviewProtocol.NoteFix(s);

        ReviewProtocol.CanSettle(s).Should().BeFalse("改过就要重新评：改动本身可能引入新问题");
        s.FixCount.Should().Be(1);
        ReviewProtocol.Next(s).Should().Be(ReviewProtocol.NextAction.RunReviewer);
    }

    [Fact]
    public void Cap_escalates_to_user_instead_of_self_approving()
    {
        var s = ReviewProtocol.Begin("t9", "改了 X", Reviewer);
        for (var i = 0; i < ReviewProtocol.MaxRounds; i++)
            ReviewProtocol.Apply(s, $"t{i}", ReviewProtocol.Verdict.Issues,
                [new ReviewProtocol.Finding { Severity = ReviewProtocol.Severity.Major, Title = "还在", Evidence = "x.cs:1" }]);

        ReviewProtocol.Next(s).Should().Be(ReviewProtocol.NextAction.EscalateToUser);
        ReviewProtocol.ValidateRecord(s, "t-last", ReviewProtocol.Verdict.Clean,
                new string('转', ReviewProtocol.MinTranscriptChars + 10), [])
            .Should().Contain("上限", "到顶就不能再记了，必须交回用户");
    }

    // ── 解析 ───────────────────────────────────────────────────────────────

    [Fact]
    public void Findings_parse_from_three_columns()
    {
        ReviewProtocol.TryParseFindings("Blocker|空集合崩|Foo.cs:42\nNit|命名|Bar.cs:7", out var list)
            .Should().BeNull();
        list.Should().HaveCount(2);
        list[0].Severity.Should().Be(ReviewProtocol.Severity.Blocker);
        list[0].Evidence.Should().Be("Foo.cs:42");
        list[1].Severity.Should().Be(ReviewProtocol.Severity.Nit);

        ReviewProtocol.TryParseFindings("Critical|很严重|a.cs:1", out _).Should().Contain("Blocker",
            "只有三档，第四档会让「算不算问题」变成争论");
        ReviewProtocol.TryParseFindings("Blocker|标题", out _).Should().Contain("三列");
    }

    // ── 工具：同上下文自评必须被拒 ─────────────────────────────────────────

    private static AgentDescriptor ReviewerDescriptor(params string[] tools) => new()
    {
        Key = Reviewer,
        Name = "代码评审员",
        Tools = tools.Length > 0 ? tools : ["ReadFile", "SearchFiles"],
    };

    private static ReviewTools Tools(AgentDescriptor? descriptor, DelegationLedger ledger)
        => new(() => "sess-review", key =>
                string.Equals(key, descriptor?.Key, StringComparison.OrdinalIgnoreCase) ? descriptor : null,
            ledger);

    [Fact]
    public void Tool_rejects_reviewer_with_write_tools()
    {
        var tool = Tools(ReviewerDescriptor("ReadFile", "CreateFile"), new DelegationLedger(null));
        var reply = tool.ReviewRound("begin", target: "改了 X", reviewer: Reviewer);

        reply.Should().StartWith("✗").And.Contain("只读");
    }

    [Fact]
    public void Tool_refuses_begin_when_parent_whitelist_hides_read_tools()
    {
        // 模拟"用户面板里没勾 ReadFile"：派出去也是空手，应该在 begin 就拦住
        var tool = new ReviewTools(
            () => "sess-review",
            key => string.Equals(key, Reviewer, StringComparison.OrdinalIgnoreCase) ? ReviewerDescriptor() : null,
            new DelegationLedger(null),
            () => ["CreateFile", "RunShellCommand"]);

        var reply = tool.ReviewRound("begin", target: "改了 X", reviewer: Reviewer);

        reply.Should().StartWith("✗").And.Contain("ReadFile").And.Contain("勾选");
        ReviewProtocol.Get("sess-review").Should().BeNull("被拦住时不该留下半开的评审会话");
    }

    [Fact]
    public void Tool_rejects_record_without_a_real_delegation()
    {
        var ledger = new DelegationLedger(null);   // 台账里什么都没有
        var tool = Tools(ReviewerDescriptor(), ledger);
        tool.ReviewRound("begin", target: "改了 X", reviewer: Reviewer).Should().StartWith("✓");

        var reply = tool.ReviewRound("record", taskId: "made-up-id", verdict: "clean",
            transcript: new string('转', ReviewProtocol.MinTranscriptChars + 10));

        reply.Should().StartWith("✗").And.Contain("同上下文",
            "没有派发记录 = 没换上下文 = 自评，不能算评审");
    }

    [Fact]
    public void Tool_accepts_record_backed_by_a_matching_delegation()
    {
        var ledger = new DelegationLedger(null);
        ledger.Record(new DelegationRecord
        {
            Kind = "turn",
            TaskId = "task-42",
            ChildKey = Reviewer,
            ChildName = "代码评审员",
            State = "done",
            Verdict = "pass",
        });

        var tool = Tools(ReviewerDescriptor(), ledger);
        tool.ReviewRound("begin", target: "改了 X", reviewer: Reviewer).Should().StartWith("✓");

        var reply = tool.ReviewRound("record", taskId: "task-42", verdict: "clean",
            transcript: new string('转', ReviewProtocol.MinTranscriptChars + 10));

        reply.Should().StartWith("✓").And.Contain("第 1 轮");
        reply.Should().Contain("派评审者", "一轮 clean 还不够，下一步仍是再评一轮");
    }

    [Fact]
    public void Tool_rejects_record_from_a_different_reviewer()
    {
        var ledger = new DelegationLedger(null);
        ledger.Record(new DelegationRecord { Kind = "turn", TaskId = "task-7", ChildKey = "someone-else" });

        var tool = Tools(ReviewerDescriptor(), ledger);
        tool.ReviewRound("begin", target: "改了 X", reviewer: Reviewer);

        tool.ReviewRound("record", taskId: "task-7", verdict: "clean",
                transcript: new string('转', ReviewProtocol.MinTranscriptChars + 10))
            .Should().Contain("someone-else", "换了评审者，上一轮的 clean 不能顺延");
    }

    [Fact]
    public void Tool_applied_clears_the_streak()
    {
        var ledger = new DelegationLedger(null);
        ledger.Record(new DelegationRecord { Kind = "turn", TaskId = "a", ChildKey = Reviewer });
        ledger.Record(new DelegationRecord { Kind = "turn", TaskId = "b", ChildKey = Reviewer });

        var tool = Tools(ReviewerDescriptor(), ledger);
        tool.ReviewRound("begin", target: "改了 X", reviewer: Reviewer);
        var transcript = new string('转', ReviewProtocol.MinTranscriptChars + 10);
        tool.ReviewRound("record", taskId: "a", verdict: "clean", transcript: transcript);
        tool.ReviewRound("record", taskId: "b", verdict: "clean", transcript: transcript)
            .Should().Contain("已收敛");

        tool.ReviewRound("applied").Should().Contain("清零");
        tool.ReviewRound("status").Should().Contain("派评审者");
    }

    // ── 随包发布的评审者定义本身也要守约 ───────────────────────────────────

    [Fact]
    public void Shipped_reviewer_definition_is_read_only()
    {
        // 定义即权限清单：有人给 code-reviewer 加一个 CreateFile，评审就变成"既评又改"。
        // 这条直接读随包 md，不依赖注册表扫描路径（测试环境里发行库不一定存在）。
        var path = FindRepoFile("src/Agent/Templates/DefaultAgents/code-reviewer.md");
        var lines = File.ReadAllLines(path);

        var tools = new List<string>();
        var inTools = false;
        foreach (var line in lines)
        {
            if (line.StartsWith("tools:", StringComparison.Ordinal)) { inTools = true; continue; }
            if (inTools && line.StartsWith("  - ", StringComparison.Ordinal))
            {
                tools.Add(line[4..].Trim());
                continue;
            }
            if (inTools && line.Length > 0 && !line.StartsWith(' ')) break;   // 下一个顶层键
        }

        tools.Should().NotBeEmpty("定义里必须显式声明工具，否则注册表直接拒载");
        ReviewProtocol.ValidateReviewerTools(tools).Should().BeNull();
        File.ReadAllText(path).Should().Contain("逐字转写", "转写要求是评审协议的第一条判据");
    }

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("找不到仓库文件：" + relative);
    }
}
