// ─────────────────────────────────────────────────────────────────────────────
// ApprovalLogTests —— 审批「请求」与「决定」落日志（2026-11-16，借鉴 MAF DevUI）
//
// 补的是什么：现在只有 turn/request，回答不了「用户当时批的是哪个调用、理由是什么、
// 犹豫了多久」。DevUI 的原话值得抄：服务端保存原请求，决定才能对上界面上那个调用。
//
// 这里钉住三件事：
//   ① 请求与决定是**两条**记录（合成一条时，决定写坏会把请求一起带走）；
//   ② 只有 access 或 decision 至少填一个才落盘（否则日志里会出现无法解释的空行）；
//   ③ approval 不进 turn/end 的派生口径（ReadRecent 不能被它污染）。
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

public class ApprovalLogTests
{
    private const string Session = "sess-a";
    private const string Run = "run-1";

    private static string NewTempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-approval-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private static void Ask(string root, string callId = "call-1", string tool = "run_command")
        => AgentSessionLog.RecordApproval(Session, new AgentTurnRecord
        {
            RunId = Run,
            At = DateTimeOffset.Now,
            CallId = callId,
            ToolName = tool,
            Access = "explicit",
            ArgsHash = "0123456789abcdef",
        }, root);

    private static void Decide(string root, string decision, string? reason,
        string callId = "call-1", string tool = "run_command")
        => AgentSessionLog.RecordApproval(Session, new AgentTurnRecord
        {
            RunId = Run,
            At = DateTimeOffset.Now,
            CallId = callId,
            ToolName = tool,
            Decision = decision,
            Reason = reason,
            DurationMs = 1234,
        }, root);

    // ── ① 请求 + 决定成对，且能按 callId 配上 ─────────────────────────────────

    [Fact]
    public void RequestAndDecision_AreTwoRecords_MatchedByCallId()
    {
        var root = NewTempRoot();
        try
        {
            Ask(root);
            Decide(root, "allow", null);

            var all = AgentSessionLog.ReadApprovals(Session, Run, root);

            all.Should().HaveCount(2, "请求与决定必须分开落：合成一条时决定写坏会把请求一起带走");
            all[0].Access.Should().Be("explicit");
            all[0].Decision.Should().BeNull();
            all[1].Access.Should().BeNull();
            all[1].Decision.Should().Be("allow");

            all.Select(a => a.CallId).Distinct().Should().ContainSingle()
                .Which.Should().Be("call-1", "决定必须对得上服务端记录的那次调用");
            all[1].DurationMs.Should().Be(1234);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void DeniedDecision_KeepsTheReason()
    {
        var root = NewTempRoot();
        try
        {
            Ask(root);
            Decide(root, "deny", "用户拒绝了这次调用。");

            var deny = AgentSessionLog.ReadApprovals(Session, Run, root).Single(a => a.Decision == "deny");

            deny.Reason.Should().Be("用户拒绝了这次调用。",
                "理由是回给模型的唯一形态，事后复盘「模型为什么改道」只能靠它");
        }
        finally { Cleanup(root); }
    }

    // ── ② 空记录不落盘 ───────────────────────────────────────────────────────

    [Fact]
    public void ApprovalWithoutAccessOrDecision_IsNotWritten()
    {
        var root = NewTempRoot();
        try
        {
            AgentSessionLog.RecordApproval(Session, new AgentTurnRecord
            {
                RunId = Run,
                At = DateTimeOffset.Now,
                CallId = "call-x",
            }, root);

            AgentSessionLog.ReadApprovals(Session, Run, root).Should().BeEmpty();
        }
        finally { Cleanup(root); }
    }

    // ── ③ 不污染结局派生 ─────────────────────────────────────────────────────

    [Fact]
    public void Approval_DoesNotPolluteTurnEndDerivation()
    {
        var root = NewTempRoot();
        try
        {
            AgentSessionLog.RecordEnd(Session, new AgentTurnRecord
            {
                At = DateTimeOffset.Now,
                StopReason = "completed",
            }, root);

            Ask(root);
            Decide(root, "allow", null);

            AgentSessionLog.ReadRecent(Session, 8, root).Should().HaveCount(1);
            AgentSessionLog.DeriveOutcome(Session, root)!.StopReason.Should().Be("completed");
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void ReadApprovals_FiltersByRun()
    {
        var root = NewTempRoot();
        try
        {
            Ask(root);
            AgentSessionLog.RecordApproval(Session, new AgentTurnRecord
            {
                RunId = "run-2",
                At = DateTimeOffset.Now,
                CallId = "call-2",
                Access = "regular",
            }, root);

            AgentSessionLog.ReadApprovals(Session, Run, root).Should().ContainSingle();
            AgentSessionLog.ReadApprovals(Session, null, root).Should().HaveCount(2);
        }
        finally { Cleanup(root); }
    }

    // ── ④ 空字段不写（老行形态不受影响）────────────────────────────────────────

    [Fact]
    public void NullReason_IsOmittedFromJson()
    {
        var root = NewTempRoot();
        try
        {
            Decide(root, "allow", null);

            var line = File.ReadAllLines(AgentSessionLog.PathOf(Session, root)).Last();

            line.Should().Contain("\"decision\":\"allow\"");
            line.Should().NotContain("\"reason\"", "省掉 null 才是既有行的形态；写一堆 null 会把日志撑大");
        }
        finally { Cleanup(root); }
    }

    // ── 审批持久化绑定（2026-11-29）：nonce / expiresAt / owner 可落盘读回 ──────

    [Fact]
    public void Approval_IsBoundToOwnerNonceAndExpiry()
    {
        var root = NewTempRoot();
        try
        {
            var expires = DateTimeOffset.Now.AddMinutes(5);
            AgentSessionLog.RecordApproval(Session, new AgentTurnRecord
            {
                RunId = Run, At = DateTimeOffset.Now, CallId = "c9",
                ToolName = "run_command", Access = "explicit",
                ArgsHash = "abcdef0123456789",
                Owner = "测试执行员", Nonce = "deadbeefdeadbeef", ExpiresAt = expires,
            }, root);

            var req = AgentSessionLog.ReadApprovals(Session, Run, root).Single();

            req.Owner.Should().Be("测试执行员", "审批要能回答'批的是谁'");
            req.Nonce.Should().Be("deadbeefdeadbeef", "nonce 防重放，决定时必须回带比对");
            req.ExpiresAt.Should().BeCloseTo(expires, TimeSpan.FromSeconds(1),
                "有效期冻结在请求时刻，过期即失效");
        }
        finally { Cleanup(root); }
    }
}
