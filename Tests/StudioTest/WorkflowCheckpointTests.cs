using System.IO;
using Agent.Workflow;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Shared.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// Workflow checkpoint（2026-11-29，MAF 方案 §4.2 / §7 P1）。
///
/// <para>要证明的是三件事，缺一条这个功能就没有意义：</para>
/// <para>1. 跑到"等人工审批"时，检查点**已经落盘**（不是等流程结束才写）；</para>
/// <para>2. 中断（取消 / 进程被杀）不会把已写的检查点抹掉；</para>
/// <para>3. 恢复时 pending 的 <c>RequestInfoEvent</c> **会重新抛出来** ——
/// 否则"审批不因重启而丢失"只是句口号。</para>
/// </summary>
[Collection("AppDataRoot")]
public class WorkflowCheckpointTests
{
    [Fact]
    public async Task Checkpoint_IsPersistedWhileWaitingForApproval_AndResumeReplaysTheRequest()
    {
        var original = DataRoot.Override;
        var root = Path.Combine(Path.GetTempPath(), "ts-ckpt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        try
        {
            DataRoot.Override = root;
            var sid = "wf-" + Guid.NewGuid().ToString("N")[..8];

            // ── 第一次：跑到人工端口就"人没点"──────────
            // ★ 这里**故意不取消、不等待**：真实场景是"进程被 kill"，run 没有机会写
            //   "已结束"的检查点。若在测试里 Cancel，MAF 会把 run 收成终态，
            //   恢复时自然没有 pending 请求可重放 —— 那测的就不是我们要保证的东西了。
            var reachedApproval = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var runner = new GenerationWorkflowRunner(
                generate: (_, _, _) => Task.FromResult("生成的内容"),
                audit: (_, _) => Task.FromResult(new AIReviewResult { Passed = true, Score = "95" }),
                log: LogService.Instance,
                approve: async (_, ct) =>
                {
                    reachedApproval.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);   // 永不返回 = 人不点
                    return new HumanDecision();
                });

            _ = runner.RunAsync(new GenerationRequest
            {
                Title = "ckpt",
                Prompt = "p",
                RequireHumanApproval = true,
            }, sid);

            await reachedApproval.Task.WaitAsync(TimeSpan.FromSeconds(15));

            // ── 检查点必须已经存在（不是等结束才写）────────────────────────────
            GenerationWorkflowRunner.CheckpointDirectory.Should().NotBeNullOrEmpty();
            Directory.Exists(GenerationWorkflowRunner.CheckpointDirectory).Should().BeTrue(
                "启用 checkpoint 后目录必须被创建");

            var checkpointFiles = Directory
                .EnumerateFiles(GenerationWorkflowRunner.CheckpointDirectory, "*", SearchOption.AllDirectories)
                .ToList();

            checkpointFiles.Should().NotBeEmpty(
                "等待人工响应时必须已经写过检查点——否则进程被杀就全丢了");

            // ── 第二次：恢复，pending 审批应重新抛出 ─────────────────────────────
            var approveCalls = 0;
            var resumedRunner = new GenerationWorkflowRunner(
                generate: (_, _, _) => Task.FromResult("生成的内容"),
                audit: (_, _) => Task.FromResult(new AIReviewResult { Passed = true, Score = "95" }),
                log: LogService.Instance,
                approve: (_, _) =>
                {
                    approveCalls++;
                    return Task.FromResult(new HumanDecision { Approved = true, ApprovalSource = "human" });
                });

            var resumed = await resumedRunner.ResumeAsync(new GenerationRequest
            {
                Title = "ckpt",
                Prompt = "p",
                RequireHumanApproval = true,
            }, sid).WaitAsync(TimeSpan.FromSeconds(25));

            approveCalls.Should().Be(1,
                $"恢复后必须重新抛出 pending 的审批请求，否则人永远等不到这个弹窗；"
                + $"resumed=[{resumed.Message}] files=[{string.Join("|", checkpointFiles.Select(Path.GetFileName))}]");
            resumed.IsSuccess.Should().BeTrue(resumed.Message);
            resumed.Message.Should().Contain("生成的内容");
            resumed.CheckpointSessionId.Should().Be(sid);
        }
        finally
        {
            // store 会对目录加独占锁：先释放 manager，再删临时目录
            GenerationWorkflowRunner.ResetCheckpointManagersForTests();
            DataRoot.Override = original;
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Journal_ListsOnlyResumable_AndRecordsTheValidatorLoss()
    {
        var original = DataRoot.Override;
        var root = Path.Combine(Path.GetTempPath(), "ts-journal-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        try
        {
            DataRoot.Override = root;

            WorkflowCheckpointJournal.Save(new WorkflowCheckpointEntry
            {
                SessionId = "a",
                Title = "跑一半被杀",
                Prompt = "原始提示词",
                Status = WorkflowCheckpointEntry.StatusRunning,
                HadValidator = true,
            });
            WorkflowCheckpointJournal.Save(new WorkflowCheckpointEntry
            {
                SessionId = "b",
                Title = "已办完",
                Status = WorkflowCheckpointEntry.StatusCompleted,
            });
            WorkflowCheckpointJournal.Save(new WorkflowCheckpointEntry
            {
                SessionId = "c",
                Title = "等审批",
                Status = WorkflowCheckpointEntry.StatusWaitingApproval,
            });

            var resumable = WorkflowCheckpointJournal.ListResumable();

            resumable.Select(e => e.SessionId).Should().BeEquivalentTo(new[] { "a", "c" },
                "只有 running / waiting-approval 才值得在重启后提示");

            var a = resumable.Single(e => e.SessionId == "a");
            a.HadValidator.Should().BeTrue("delegate 不落盘，必须把这个能力损失记下来");
            a.ToRequest().Validate.Should().BeNull("恢复出来的请求不能假装还有结构校验器");
            a.ToRequest().Prompt.Should().Be("原始提示词");

            // 状态流转：完成之后就不再出现在"可恢复"里
            WorkflowCheckpointJournal.UpdateStatus("a", WorkflowCheckpointEntry.StatusCompleted);
            WorkflowCheckpointJournal.ListResumable().Should().ContainSingle()
                .Which.SessionId.Should().Be("c");
        }
        finally
        {
            WorkflowCheckpointJournal.ClearForTests();
            GenerationWorkflowRunner.ResetCheckpointManagersForTests();
            DataRoot.Override = original;
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Journal_IgnoresEntriesOlderThanTheWindow()
    {
        var original = DataRoot.Override;
        var root = Path.Combine(Path.GetTempPath(), "ts-journal-old-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        try
        {
            DataRoot.Override = root;

            WorkflowCheckpointJournal.Save(new WorkflowCheckpointEntry
            {
                SessionId = "old",
                Title = "四天前的",
                Status = WorkflowCheckpointEntry.StatusRunning,
                CreatedAt = DateTimeOffset.Now.AddDays(-4),
            });

            WorkflowCheckpointJournal.ListResumable(maxAgeHours: 72).Should().BeEmpty(
                "太老的记录对应的 checkpoint 多半已被清理，列出来只会让人点了没反应");
        }
        finally
        {
            WorkflowCheckpointJournal.ClearForTests();
            GenerationWorkflowRunner.ResetCheckpointManagersForTests();
            DataRoot.Override = original;
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RunWithoutCheckpoint_CreatesNoFiles()
    {
        // 不传 sessionId 时行为必须与历史一致：零 IO、零文件（默认路径不能有副作用）
        var original = DataRoot.Override;
        var root = Path.Combine(Path.GetTempPath(), "ts-ckpt-none-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        try
        {
            DataRoot.Override = root;

            var runner = new GenerationWorkflowRunner(
                generate: (_, _, _) => Task.FromResult("内容"),
                audit: (_, _) => Task.FromResult(new AIReviewResult { Passed = true, Score = "90" }),
                log: LogService.Instance);

            var result = await runner.RunAsync(new GenerationRequest
            {
                Title = "nockpt",
                Prompt = "p",
            }).WaitAsync(TimeSpan.FromSeconds(20));

            result.IsSuccess.Should().BeTrue(result.Message);
            result.CheckpointSessionId.Should().BeNull();
            Directory.Exists(GenerationWorkflowRunner.CheckpointDirectory).Should().BeFalse(
                "没启用 checkpoint 就不该建目录");
        }
        finally
        {
            GenerationWorkflowRunner.ResetCheckpointManagersForTests();
            DataRoot.Override = original;
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
