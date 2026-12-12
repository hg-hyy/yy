// ─────────────────────────────────────────────────────────────────────────────
// SubAgentCompletionNoticeTests —— 异步委派跑完之后,agent 怎么知道(2026-11-17)
//
// 修的问题是"子 Agent 干完了却没人汇报":原来 FinishTask 只做两件事——
// 写黑板 + 发界面事件.模型不再主动调 CheckSubAgent 的话,结论就停在界面上,
// 用户看到"✅ 已完成",对话里却永远没有一句汇报.
//
// 现在接上后台作业那条链:结果落文件 → 收件箱(id = taskId)→ 界面叫醒.
// 这一组钉子只钉**会真出错的地方**:
//   ① 同步委派绝不能投通知(它当场把结论当工具返回值交回去了,再叫醒 = 汇报两遍);
//   ② 失败/取消/超时只让人知道,不叫醒(花一次模型调用去"汇报失败"没有产出);
//   ③ 通知里的结果路径必须真的能读到(先落盘再投递);
//   ④ FinishTask 是幂等的,投递也必须幂等(否则一次任务两条通知);
//   ⑤ 孙层 host 要落**同一分区**(漏了继承就是投进没人读的 __default__).
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using Core.Models;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

// 与 SubAgentHostRegistryTests 共享**进程级静态**登记表 ⇒ 必须同 collection 串行,
// 否则两个类各自 Reset 会互相搅乱落盘路径(见那边的注释).
[Collection("SubAgentHostRegistry")]
public class SubAgentCompletionNoticeTests : IDisposable
{
    private const string SessionId = "session-abc";

    private readonly string _dir;

    public SubAgentCompletionNoticeTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ts-subagent-notice-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        SubAgentHost.ResetRegistryForTests(Path.Combine(_dir, "subagent-tasks.json"));
    }

    public void Dispose()
    {
        SubAgentHost.ResetRegistryForTests(null);
        try { Directory.Delete(_dir, true); } catch { /* 临时目录 */ }
    }

    private SubAgentHost NewHost(int depth = 0, string parent = "ChatAgent") => new()
    {
        Depth = depth,
        ParentName = parent,
        SessionIdProvider = () => SessionId,
        // ★ 必须指到临时目录:绝不往用户真实 logs 里写"某某任务已完成"
        NoticesRoot = _dir,
    };

    private List<AgentInboxNotice> Pending()
        => AgentNoticeInbox.ReadPending(SessionId, _dir);

    // ── 异步:要投,要叫醒 ────────────────────────────────────────────────

    [Fact]
    public void AsyncTask_OnSuccess_PostsWakeableNotice_KeyedByTaskId()
    {
        var host = NewHost();
        var snapshot = host.StartTask("plan-writer", "方案员", "写一份实施方案", maxTurns: 5, notifyOnFinish: true);

        host.FinishTask(snapshot, SubAgentTaskState.Succeeded, "## 结论\n先改配置，再跑回归。");

        var pending = Pending();
        pending.Should().HaveCount(1);
        // id 必须就是 taskId:叫醒路径投过之后要能精确 ack 掉,否则下一轮开头补投第二遍
        pending[0].Id.Should().Be(snapshot.Id);
        pending[0].Kind.Should().Be("subagent");
        pending[0].Wake.Should().BeTrue();
        pending[0].SessionId.Should().Be(SessionId);
        pending[0].Body.Should().Contain("先改配置，再跑回归");
        pending[0].Title.Should().Contain("已完成");
    }

    [Fact]
    public void AsyncTask_ResultFile_IsReadableAndReferencedByNotice()
    {
        var host = NewHost();
        var snapshot = host.StartTask("plan-writer", "方案员", "写方案", 5, notifyOnFinish: true);
        var result = new string('结', 2000);   // 超过通知正文上限,必须靠文件补全

        host.FinishTask(snapshot, SubAgentTaskState.Succeeded, result);

        var notice = Pending().Single();
        notice.Body.Should().Contain("完整结果：");

        // 从正文里把路径抠出来,按模型的做法真的去读
        var path = notice.Body[(notice.Body.IndexOf("完整结果：", StringComparison.Ordinal) + 5)..]
                           .Split('\n')[0].Trim();
        File.Exists(path).Should().BeTrue("通知给了路径，文件就必须真的在；给一条读不到的路径比不给更糟");
        File.ReadAllText(path).Should().Be(result);

        // 结果文件按会话分区,且与通知同一个根目录(两条链各写一套规则迟早漂移)
        path.Should().Contain(AgentNoticeInbox.PartitionKey(SessionId));
    }

    // ── 同步:绝不能投 ───────────────────────────────────────────────────

    [Fact]
    public void SyncTask_OnSuccess_PostsNothing()
    {
        var host = NewHost();
        var snapshot = host.StartTask("plan-writer", "方案员", "写方案", 5);   // notifyOnFinish 默认 false

        host.FinishTask(snapshot, SubAgentTaskState.Succeeded, "结论正文");

        Pending().Should().BeEmpty(
            "同步委派当场把结论当工具返回值交回去了；再叫醒一次 = 同一件事汇报两遍");
    }

    // ── 失败:让人知道,但不叫醒 ─────────────────────────────────────────

    [Theory]
    [InlineData(SubAgentTaskState.Failed)]
    [InlineData(SubAgentTaskState.TimedOut)]
    [InlineData(SubAgentTaskState.Cancelled)]
    public void AsyncTask_NonSuccess_PostsNoticeWithoutWake(SubAgentTaskState state)
    {
        var host = NewHost();
        var snapshot = host.StartTask("plan-writer", "方案员", "写方案", 5, notifyOnFinish: true);

        host.FinishTask(snapshot, state, "失败了");

        var notice = Pending().Single();
        notice.Wake.Should().BeFalse("失败/取消不该花一次模型调用去「汇报失败」，用户自己看得见");
    }

    // ── 幂等 ─────────────────────────────────────────────────────────────

    [Fact]
    public void FinishTask_Twice_PostsOnlyOneNotice()
    {
        var host = NewHost();
        var snapshot = host.StartTask("plan-writer", "方案员", "写方案", 5, notifyOnFinish: true);

        host.FinishTask(snapshot, SubAgentTaskState.Succeeded, "第一次");
        host.FinishTask(snapshot, SubAgentTaskState.Succeeded, "第二次");

        // 四条结束路径(成功/异常/超时/取消)都可能来调 FinishTask,
        // 不幂等就会"超时之后又变成成功",通知也投两条
        Pending().Should().HaveCount(1);
        Pending()[0].Body.Should().Contain("第一次");
    }

    // ── 孙层:同一分区 ───────────────────────────────────────────────────

    [Fact]
    public void ChildHost_FinishTask_LandsInSameSessionPartition()
    {
        var parent = NewHost();
        var child = parent.ForChild(new AgentDescriptor { Key = "grandchild-parent", Name = "中层" });

        var snapshot = child.StartTask("leaf", "底层", "扫一遍日志", 5, notifyOnFinish: true);
        child.FinishTask(snapshot, SubAgentTaskState.Succeeded, "找到 3 处 error");

        // 漏了 SessionIdProvider 的继承 ⇒ 孙层通知落 __default__,界面按当前会话永远读不到
        Pending().Should().HaveCount(1);
        Pending()[0].SessionId.Should().Be(SessionId);
    }

    [Fact]
    public void ChildHost_KeepsDepthAndParentName()
    {
        var parent = NewHost();
        var child = parent.ForChild(new AgentDescriptor { Key = "mid", Name = "中层" });

        child.Depth.Should().Be(1);
        child.ParentName.Should().Be("mid");
        child.NoticesRoot.Should().Be(_dir);
    }
}
