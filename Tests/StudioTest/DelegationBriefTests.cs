using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Agent.Middlewares;
using Agent.Services;
using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 派发台账的完整题面（2026-12-11，第 5 项"回放题接评测"的前置）。
///
/// <para><b>为什么先补这个</b>：台账原来只存 60 字符的 Preview（给 UI 显示用的），
/// 拿它生成回放题会得到"读一下这个文…"这种没法重跑的残题。完整题面是回放题的
/// 唯一可靠来源，必须先落盘，生成器才有东西可用。</para>
/// </summary>
[Collection("AppDataRoot")]
public class DelegationBriefTests
{
    [Fact]
    public void Brief_truncates_to_bound()
    {
        var task = new string('x', 5000);
        var brief = SubAgentTools.BuildBrief(task);

        brief.Should().HaveLength(DelegationRecord.MaxBriefChars + 1,
            "截断后加省略号 —— 上限是题面长度，不是含省略号的总长");
        brief.Should().EndWith("…");
    }

    [Fact]
    public void Brief_preserves_short_task_verbatim()
    {
        var task = "读 docs/design.md 的前 40 行，把标题带回来";
        SubAgentTools.BuildBrief(task).Should().Be(task, "短任务不该被加省略号或改写");
    }

    [Fact]
    public void Brief_redacts_pii_when_enabled()
    {
        var wasEnabled = PiiRedactor.Enabled;
        PiiRedactor.Enabled = true;
        try
        {
            // 手机号是 PiiRedactor 的既有规则；这里只验证"过了一遍脱敏"，
            // 具体占位符格式由 PiiRedactor 自己的测试负责。
            var brief = SubAgentTools.BuildBrief("把手机号 13812345678 写进报告");
            brief.Should().NotContain("13812345678", "回放题会落盘并交给模型重跑，不能带 PII");
        }
        finally
        {
            PiiRedactor.Enabled = wasEnabled;
        }
    }

    [Fact]
    public void Brief_survives_ledger_roundtrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ledger-brief-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "l.jsonl");
        try
        {
            var ledger = new DelegationLedger(path);
            ledger.Record(new DelegationRecord
            {
                TaskId = "t1", Verdict = "fail", State = "failed",
                Cause = "brief", Gap = "scope",
                Brief = "完整任务题面：检查 X 并报告 Y",
            });

            var r = ledger.Read().Should().ContainSingle().Subject;
            r.Brief.Should().Be("完整任务题面：检查 X 并报告 Y");
            r.Cause.Should().Be("brief");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Old_records_without_brief_still_load()
    {
        // 向后兼容：第 3 项落盘的老记录没有 brief 字段，反序列化后应是空串而非抛异常。
        var dir = Path.Combine(Path.GetTempPath(), "ledger-old-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "l.jsonl");
        try
        {
            File.WriteAllText(path,
                "{\"kind\":\"turn\",\"taskId\":\"old\",\"verdict\":\"fail\",\"cause\":\"env\"}"
                + Environment.NewLine, new UTF8Encoding(false));

            var r = new DelegationLedger(path).Read().Should().ContainSingle().Subject;
            r.TaskId.Should().Be("old");
            r.Brief.Should().BeEmpty("老记录没题面 —— 生成器应跳过它们，不能拿 Preview 顶替");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
