using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agent.Services;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 后台作业:**本轮结束之后还能跑完,还能把结果交回去**——这才是它存在的理由.
/// 测点集中在"会静默丢结果"的几处:完成信号,通知落盘,结果文件,重启后的第三态.
/// </summary>
public class BackgroundJobTests : IDisposable
{
    private readonly string _root;
    private readonly string _jobsDir;
    private readonly string _noticesDir;

    public BackgroundJobTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-bgjob-" + Guid.NewGuid().ToString("N"));
        _jobsDir = Path.Combine(_root, "jobs");
        _noticesDir = Path.Combine(_root, "notices");
        Directory.CreateDirectory(_jobsDir);
        Directory.CreateDirectory(_noticesDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private BackgroundJobService NewService() => new(null, _jobsDir, _noticesDir);

    [Fact]
    public async Task Succeeded_PublishesNotice_AndWritesResultFile()
    {
        var svc = NewService();

        var job = svc.Start("s1", "search", "找 error", _ => Task.FromResult(
            new BackgroundJobResult("命中 2 处", "a.txt:1: error\nb.txt:2: error")));

        var done = await WaitForId(svc, job.Id);

        done.State.Should().Be(BackgroundJobState.Succeeded);
        done.ResultPath.Should().NotBeNull();
        File.Exists(done.ResultPath!).Should().BeTrue();
        File.ReadAllText(done.ResultPath!).Should().Contain("b.txt:2: error");

        var pending = AgentNoticeInbox.ReadPending("s1", _noticesDir);
        pending.Should().ContainSingle(n => n.Title == "找 error");
        pending[0].Wake.Should().BeTrue("成功的结果值得把 agent 叫醒");
        pending[0].Body.Should().Contain("命中 2 处");
        pending[0].Body.Should().Contain("完整结果");
    }

    [Fact]
    public async Task Failed_MarksState_AndDoesNotWake()
    {
        var svc = NewService();

        var job = svc.Start("s1", "search", "会失败", _ => throw new InvalidOperationException("磁盘炸了"));
        var done = await WaitForId(svc, job.Id);

        done.State.Should().Be(BackgroundJobState.Failed);
        done.Error.Should().Contain("磁盘炸了");

        var pending = AgentNoticeInbox.ReadPending("s1", _noticesDir);
        pending.Should().ContainSingle();
        pending[0].Wake.Should().BeFalse("失败只让人知道，不值得花一次模型调用");
    }

    [Fact]
    public async Task Cancelled_IsDistinctFromFailed()
    {
        var svc = NewService();
        var started = new ManualResetEventSlim(false);

        var job = svc.Start("s1", "search", "长活", async ct =>
        {
            started.Set();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new BackgroundJobResult("不该到这里");
        });

        started.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
        svc.Cancel(job.Id).Should().BeTrue();

        var done = await WaitForId(svc, job.Id);
        done.State.Should().Be(BackgroundJobState.Cancelled);
        done.Error.Should().BeNull("取消不是失败，不该伪装成错误");
    }

    /// <summary>
    /// ★ Task.Run 故意不传令牌那条纪律的回归:派出后立刻取消,任务体**仍然要跑起来并自己收尾**,
    /// 否则快照永远停在"运行中",重启才被标成中断.
    /// </summary>
    [Fact]
    public async Task CancelImmediately_StillFinishesWithCancelledState()
    {
        var svc = NewService();

        var job = svc.Start("s1", "search", "秒取消", ct =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new BackgroundJobResult("做了"));
        });

        svc.Cancel(job.Id);
        var done = await WaitForId(svc, job.Id);

        done.IsFinished.Should().BeTrue();
        done.State.Should().Be(BackgroundJobState.Cancelled);
    }

    [Fact]
    public async Task ResultFilePath_IsStable_AndFindable()
    {
        var svc = NewService();
        var job = svc.Start("s1", "search", "T", _ => Task.FromResult(new BackgroundJobResult("ok")));
        await WaitForId(svc, job.Id);

        var found = svc.Find(job.Id);
        found.Should().NotBeNull();
        found!.ResultPath.Should().BeNull("没给 FullText 就没有结果文件，别造一个空文件骗人");
    }

    [Fact]
    public void Find_UnknownId_ReturnsNull() => NewService().Find("bg-nope").Should().BeNull();

    [Fact]
    public async Task Recent_ListsNewestFirst()
    {
        var svc = NewService();
        var a = svc.Start("s1", "search", "A", _ => Task.FromResult(new BackgroundJobResult("a")));
        await WaitForId(svc, a.Id);
        var b = svc.Start("s1", "search", "B", _ => Task.FromResult(new BackgroundJobResult("b")));
        await WaitForId(svc, b.Id);

        var recent = svc.Recent("s1");
        recent.Should().HaveCountGreaterThanOrEqualTo(2);
        recent[0].Title.Should().Be("B");
    }

    [Fact]
    public async Task Recent_IsScopedToSession()
    {
        var svc = NewService();
        var a = svc.Start("s1", "search", "A", _ => Task.FromResult(new BackgroundJobResult("a")));
        await WaitForId(svc, a.Id);

        svc.Recent("s2").Should().BeEmpty();
    }

    /// <summary>
    /// ★ 重启后"运行中"必须变成 Interrupted:它既不是成功也不是失败,
    /// 当成任一种都会让下一轮做出错误判断(重跑一次有副作用的活,或者相信一份不存在的结果).
    /// </summary>
    [Fact]
    public async Task Restart_MarksRunningJobAsInterrupted()
    {
        var svc = NewService();
        var gate = new ManualResetEventSlim(false);

        var job = svc.Start("s1", "search", "跑到一半", async _ =>
        {
            gate.Wait(TimeSpan.FromSeconds(5));
            return new BackgroundJobResult("done");
        });

        // 等它真的进 Running(索引里写的是 Running 才会在重启时被判为中断)
        await Task.Delay(200);

        var restarted = NewService();          // 模拟进程重启:同一目录,新实例
        var loaded = restarted.Find(job.Id);

        loaded.Should().NotBeNull("索引要落盘，否则重启后连「跑过什么」都不知道");
        loaded!.State.Should().Be(BackgroundJobState.Interrupted);
        loaded.Summary.Should().Contain("结果未知");

        gate.Set();
        await WaitForId(svc, job.Id);
    }

    /// <summary>
    /// ★★★ 2026-11-17:**新进程第一次 Start 不能把历史索引冲掉**.
    /// 旧实现 SaveIndex 直接从内存 `_jobs` 过滤,而新进程的 `_jobs` 只有刚建的那条
    /// (索引还没被任何人读过)⇒ 一次 WriteAllText 就把历史索引整份覆盖.
    /// 结果文件还在,但"重启后还能查到上次任务"这个功能静默失效,没有任何报错.
    /// </summary>
    [Fact]
    public async Task FirstStartInNewProcess_DoesNotWipeHistoricalIndex()
    {
        var first = NewService();
        var old = first.Start("s1", "search", "上一轮进程里的任务",
            _ => Task.FromResult(new BackgroundJobResult("old result")));
        await WaitForId(first, old.Id);

        // 模拟重启:新实例,同一目录,**没人调用过 Find/Recent**(索引尚未加载)
        var restarted = NewService();
        var fresh = restarted.Start("s1", "search", "新进程里的任务",
            _ => Task.FromResult(new BackgroundJobResult("new result")));
        await WaitForId(restarted, fresh.Id);

        // 再从磁盘冷读一遍(第三个实例),历史与新任务都必须在
        var cold = NewService();
        cold.Find(old.Id).Should().NotBeNull("第一次 SaveIndex 把历史索引覆盖掉了");
        cold.Find(fresh.Id).Should().NotBeNull();
    }

    [Fact]
    public async Task CompletionEvent_FiresExactlyOncePerJob()
    {
        var svc = NewService();
        var count = 0;
        svc.Completed += _ => Interlocked.Increment(ref count);

        var job = svc.Start("s1", "search", "一次性", _ => Task.FromResult(new BackgroundJobResult("x")));
        await WaitForId(svc, job.Id);
        await Task.Delay(100);

        count.Should().Be(1, "完成事件重复触发会让界面放两次音、起两轮对话");
    }

    [Fact]
    public async Task EmptySummary_StillProducesNotice()
    {
        var svc = NewService();
        var job = svc.Start("s1", "search", "空结果", _ => Task.FromResult(new BackgroundJobResult("")));
        await WaitForId(svc, job.Id);

        AgentNoticeInbox.ReadPending("s1", _noticesDir).Should().ContainSingle();
    }

    /// <summary>
    /// 通知 id 必须等于 jobId:叫醒路径投完之后要用它对上 ack;
    /// 用随机 id 的话,本轮开头补投会再讲一遍同一件事(用户看到两次汇报).
    /// </summary>
    [Fact]
    public async Task NoticeId_EqualsJobId_SoWakePathCanAckIt()
    {
        var svc = NewService();
        var job = svc.Start("s1", "search", "对齐 id", _ => Task.FromResult(new BackgroundJobResult("x")));
        await WaitForId(svc, job.Id);

        var pending = AgentNoticeInbox.ReadPending("s1", _noticesDir);
        pending.Should().ContainSingle();
        pending[0].Id.Should().Be(job.Id);

        AgentNoticeInbox.MarkRead("s1", [job.Id], _noticesDir);
        AgentNoticeInbox.ReadPending("s1", _noticesDir).Should().BeEmpty("叫醒投过之后就不该被补投第二遍");
    }

    /// <summary>
    /// 等某条任务结束。
    ///
    /// <para><b>2026-12-12：加"先查状态 + 轮询兜底"</b>。原实现只订阅 <c>Completed</c> 事件，
    /// 而调用方是"先 Start 再等"——任务若在订阅前就结束了，事件永远不会再来，
    /// 只能干等 15 秒超时（全量并行负载下概率性复现，审计里那条 1 failed 就是它）。</para>
    ///
    /// <para>修法不是加超时（那是掩盖），而是**同时**看真相：订阅事件 + 轮询服务状态，
    /// 谁先到用谁。</para>
    /// </summary>
    private static async Task<BackgroundJob> WaitForId(BackgroundJobService svc, string jobId)
    {

        var tcs = new TaskCompletionSource<BackgroundJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(BackgroundJob job) { if (job.Id == jobId) tcs.TrySetResult(job); }

        svc.Completed += OnCompleted;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                // ① 已经结束（订阅前就完成的情况走这条）
                if (svc.Find(jobId) is { } current && current.IsFinished) return current;

                // ② 等事件或 200ms，谁先到用谁
                var finished = await Task.WhenAny(tcs.Task, Task.Delay(200));
                if (finished == tcs.Task) return await tcs.Task;
            }

            if (svc.Find(jobId) is { } last && last.IsFinished) return last;
            throw new TimeoutException($"任务 {jobId} 在 15 秒内没有进入终态");
        }
        finally
        {
            svc.Completed -= OnCompleted;
        }
    }
}
