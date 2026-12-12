using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 审计 P0-1：副作用工具的幂等账本（2026-11-17）。
///
/// <para>要证明的就一件事：**同一条调用（会话 id + callId）重放时，不会再执行一遍**，
/// 而且回放的三态措辞不能混（做过 / 没执行 / 状态未知）。</para>
///
/// <para>三个状态各自对应一种真实事故：
/// ① 做过 ⇒ 回放结果（不发两次消息、不写两遍文件）；
/// ② 没执行（用户没批） ⇒ 如实说没做，别让模型以为完成；
/// ③ 只有 intent（崩在中间） ⇒ 既不能回放也不能重跑，只能"先去核实"。</para>
/// </summary>
public class ToolEffectIdempotencyTests : IDisposable
{
    private readonly string _session = "ut_" + Guid.NewGuid().ToString("N")[..10];

    public void Dispose()
    {
        try
        {
            var path = ToolEffectStore.PathOf(_session);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
        ToolEffectStore.ResetCacheForTests();
    }

    [Fact]
    public void FirstTime_ReturnsNull_SoCallerExecutes()
        => ToolEffectStore.Lookup(_session, "call_1").Should().BeNull();

    [Fact]
    public void IntentOnly_IsTheUnknownState_NotAReplay()
    {
        ToolEffectStore.RecordIntent(_session, "call_1", "SendEmail", "abc12345").Should().BeTrue();

        var entry = ToolEffectStore.Lookup(_session, "call_1");

        entry.Should().NotBeNull();
        entry!.HasOutcome.Should().BeFalse("只有 intent ⇒ 崩在「副作用已发生、结果未落盘」那一刻");
        ToolEffectStore.UnknownStateText("SendEmail")
            .Should().Contain("状态未知").And.Contain("先核实").And.Contain("不要直接重放");
    }

    [Fact]
    public void CompletedCall_ReplaysRecordedResult()
    {
        ToolEffectStore.RecordIntent(_session, "call_2", "CreateFile", "h1");
        ToolEffectStore.RecordOutcome(_session, "call_2", "CreateFile", "h1",
            executed: true, ok: true, result: "已创建 D:/out/a.txt");

        var entry = ToolEffectStore.Lookup(_session, "call_2")!;
        string text = ToolEffectStore.ReplayText(entry);

        entry.HasOutcome.Should().BeTrue();
        entry.Ok.Should().BeTrue();
        text.Should().Contain("已经执行完成").And.Contain("不要重复执行");
        text.Should().Contain("已创建 D:/out/a.txt");
    }

    [Fact]
    public void DeniedCall_IsRecordedAsNotExecuted()
    {
        ToolEffectStore.RecordIntent(_session, "call_3", "RemoteHostExec", "h2");
        ToolEffectStore.RecordOutcome(_session, "call_3", "RemoteHostExec", "h2",
            executed: false, ok: false, result: "已取消：用户没有批准这次远程执行。");

        string text = ToolEffectStore.ReplayText(ToolEffectStore.Lookup(_session, "call_3")!);

        text.Should().Contain("没有执行");
        text.Should().Contain("重新发起");
        text.Should().NotContain("已经执行完成", "把「没批」说成「做过」会让模型以为活干完了");
    }

    [Fact]
    public void FailedCall_SaysVerifyBeforeRetry()
    {
        ToolEffectStore.RecordIntent(_session, "call_4", "RunShellCommand", "h3");
        ToolEffectStore.RecordOutcome(_session, "call_4", "RunShellCommand", "h3",
            executed: true, ok: false, result: "Timeout 300s exceeded");

        string text = ToolEffectStore.ReplayText(ToolEffectStore.Lookup(_session, "call_4")!);

        text.Should().Contain("执行失败");
        text.Should().Contain("确认上次没留下副作用", "超时常常是「已经跑了、回执没回来」");
    }

    [Fact]
    public void SurvivesProcessRestart_ByReplayingFromDisk()
    {
        ToolEffectStore.RecordIntent(_session, "call_5", "SendMessage", "h4");
        ToolEffectStore.RecordOutcome(_session, "call_5", "SendMessage", "h4",
            executed: true, ok: true, result: "sent id=42");

        // 模拟进程重启：内存索引清空，只能靠磁盘
        ToolEffectStore.ResetCacheForTests();

        var entry = ToolEffectStore.Lookup(_session, "call_5");

        entry.Should().NotBeNull("重启后必须还能认出「这条做过」，否则会重发");
        entry!.Ok.Should().BeTrue();
        ToolEffectStore.ReplayText(entry).Should().Contain("sent id=42");
    }

    [Fact]
    public void IntentThenOutcome_KeepsOriginalIntentTime()
    {
        ToolEffectStore.RecordIntent(_session, "call_6", "Deploy", "h5");
        Thread.Sleep(20);
        ToolEffectStore.RecordOutcome(_session, "call_6", "Deploy", "h5", true, true, "ok");

        ToolEffectStore.ResetCacheForTests();
        var entry = ToolEffectStore.Lookup(_session, "call_6")!;

        entry.OutcomeAt.Should().NotBeNull();
        entry.OutcomeAt!.Value.Should().BeOnOrAfter(entry.IntentAt);
    }

    [Fact]
    public void LongResult_IsCappedButStillReplayable()
    {
        string huge = new string('x', ToolEffectStore.MaxStoredResultChars + 5000);

        ToolEffectStore.RecordIntent(_session, "call_7", "ReadBig", "h6");
        ToolEffectStore.RecordOutcome(_session, "call_7", "ReadBig", "h6", true, true, huge);

        var entry = ToolEffectStore.Lookup(_session, "call_7")!;

        entry.Result.Length.Should().BeLessThan(huge.Length);
        entry.Result.Should().Contain("结果过长");
        entry.Result.Should().StartWith("xxx");
    }

    [Fact]
    public void ArgsHash_IsStableAndSensitive()
    {
        ToolEffectStore.ArgsHash("""{"a":1}""").Should().Be(ToolEffectStore.ArgsHash("""{"a":1}"""));
        ToolEffectStore.ArgsHash("""{"a":1}""").Should().NotBe(ToolEffectStore.ArgsHash("""{"a":2}"""));
        ToolEffectStore.ArgsHash(null).Should().Be(ToolEffectStore.ArgsHash(""));
    }

    [Fact]
    public void SessionKey_AndPath_AreSafe()
    {
        ToolEffectStore.SessionKey(null).Should().Be("__global__");
        ToolEffectStore.SessionKey("  ").Should().Be("__global__");

        // 会话 id 里若混进文件名非法字符，不能拼出越界路径
        string path = ToolEffectStore.PathOf("a/b:c*d");
        Path.GetFileName(path).Should().NotContain("/").And.NotContain(":");
        path.Should().EndWith(".jsonl");
    }

    [Fact]
    public void RecoveredText_IsWhatTheModelSeesAfterRestart()
    {
        ToolEffectStore.RecordIntent(_session, "call_8", "SendEmail", "h7");
        ToolEffectStore.RecordOutcome(_session, "call_8", "SendEmail", "h7",
            executed: true, ok: true, result: "已发送，messageId=9");

        ToolEffectStore.ResetCacheForTests();
        var entry = ToolEffectStore.Lookup(_session, "call_8")!;

        string text = ToolEffectStore.RecoveredText(entry);

        text.Should().StartWith("[已恢复]");
        text.Should().Contain("不要重复执行");
        text.Should().Contain("messageId=9", "回放要给真实结果，模型才能接着往下走");
        text.Should().NotContain("状态未知", "账本明明知道结果，就不该再说不知道");
    }

    [Fact]
    public void EmptyCallId_IsIgnored_NotCrashing()
    {
        ToolEffectStore.RecordIntent(_session, "", "X", "h").Should().BeFalse();
        ToolEffectStore.RecordOutcome(_session, " ", "X", "h", true, true, "ok").Should().BeFalse();
        ToolEffectStore.Lookup(_session, null).Should().BeNull();
    }
}
