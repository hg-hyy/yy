// ─────────────────────────────────────────────────────────────────────────────
// AgentRunOutcomeTests —— P0-2「结局结构化」的看门人（2026-11-14）
//
// 背景：截断 / 审批熔断 / 连续全拒 / 取消 这四种情况以前都是往气泡正文里拼一句中文
// （AgentService 三处 onChunk + ChatPanel 一处 finalText）。代价是：提示活在 UI 内存里
// （重开会话即消失）、没法给按钮、文案不可本地化、污染复制与导出。
//
// 这一组测试钉住三件事，缺一个「结构化」就退化成文案：
//   ① 语义：CanContinue / IsNormal 与 chat-demo 的 canContinueReply 同口径；
//   ② 契约：代码里不许再把 ⚠️ 提示写进 onChunk、也不许再往正文拼中断标记；
//   ③ 呈现：XAML 的提示条确实绑了 Notice，且「继续」按钮有可达的命令。
//
// 断言方式：纯逻辑用单测；跨文件契约用静态扫描（与 BackgroundTaskUiTests 同手法）。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Models;
using FluentAssertions;
using System.ComponentModel;
using System.IO;
using Xunit;

namespace StudioTest;

public class AgentRunOutcomeTests
{
    private static string RepoRoot() => TestRepo.Root();

    // ── ① 语义 ────────────────────────────────────────────────────────────────

    [Fact]
    public void CanContinue_MatchesChatDemoSemantics()
    {
        // 正常结束：没有可续的东西（模型已经把话说完了）
        AgentRunOutcome.Completed("答完了").CanContinue.Should().BeFalse();

        // 输出被截断：可续（chat-demo 的 done + max_tokens）
        AgentRunOutcome.Truncated().CanContinue.Should().BeTrue();
        AgentRunOutcome.Truncated().StopReason.Should().Be(AgentStopReason.OutputLength);

        // ★ 2026-11-14 第四条：截断但本轮跑过工具 ⇒ 不给续写。
        //   再发一句「继续」大概率让它把刚做过的动作重做一遍（跑脚本 / 改文件）。
        new AgentRunOutcome { StopReason = AgentStopReason.OutputLength, ToolCallCount = 2 }
            .CanContinue.Should().BeFalse("跑过工具的截断不应提供继续入口");

        // 审批到上限即便跑过工具也必须可续——那是「暂停」，继续执行正是用户想要的
        new AgentRunOutcome { StopReason = AgentStopReason.ApprovalLimit, ToolCallCount = 5 }
            .CanContinue.Should().BeTrue("审批熔断是暂停，不按工具调用否决");

        // 审批到上限：任务是「暂停」，可续
        AgentRunOutcome.ApprovalLimit(60).CanContinue.Should().BeTrue();
        AgentRunOutcome.ApprovalLimit(60).Status.Should().Be(AgentRunStatus.Stopped);

        // 连续全拒：模型在死磕被拒工具，续也没用 —— 必须先改指令
        AgentRunOutcome.DenialLoop(3).CanContinue.Should().BeFalse();
        AgentRunOutcome.DenialLoop(3).Notice!.Action.Should().Be(AgentNoticeAction.AdjustInstruction);

        // 用户取消：多数是手滑，允许继续
        AgentRunOutcome.Cancelled().CanContinue.Should().BeTrue();

        // 失败：续写只会把同一个错误再打一遍
        AgentRunOutcome.Failed("HTTP 400").CanContinue.Should().BeFalse();
        AgentRunOutcome.Failed("HTTP 400").Status.Should().Be(AgentRunStatus.Error);
    }

    [Fact]
    public void RunBudgetExhausted_IsStopped_WithoutContinueButton()
    {
        // ★ 2026-12-04（P1-8）：运行预算终结必须是一个**显式结局**。
        //   旧实现里闸门只置 FunctionInvocationContext.Terminate，回到 AgentService
        //   看到的是一次"正常结束" ⇒ 用户以为答完了、评测统计不到预算触顶率。
        AgentStopReason.BudgetExhausted.Should().NotBe(AgentStopReason.GoalBudgetExhausted,
            "goal 预算（用户设的目标轮次）与 run 预算（产品硬闸）是两件事");

        var iterations = AgentNotice.RunBudgetExhausted("iterations", 40);
        iterations.Code.Should().Be("run-budget-exhausted");
        iterations.Level.Should().Be(AgentNoticeLevel.Warning);
        iterations.HasContinueAction.Should().BeFalse("预算是硬闸，给「继续」会立刻再撞一次");
        iterations.Text.Should().Contain("40");

        // 成本闸带金额（微元 → ¥），0 上限不会出现在这个分支
        var cost = AgentNotice.RunBudgetExhausted("cost", 0, 12_500_000);
        cost.Text.Should().Contain("¥12.50");

        // 未知类别不抛，退回通用文案且带上限值
        var unknown = AgentNotice.RunBudgetExhausted("whatever", 7);
        unknown.Text.Should().Contain("7");
    }

    [Fact]
    public void IsNormal_OnlyWhenNoNoticeAndCompleted()
    {
        AgentRunOutcome.Completed("ok").IsNormal.Should().BeTrue();
        AgentRunOutcome.Truncated().IsNormal.Should().BeFalse();
        AgentRunOutcome.ApprovalLimit(60).IsNormal.Should().BeFalse();
        AgentRunOutcome.Cancelled().IsNormal.Should().BeFalse();
    }

    [Fact]
    public void Notices_CarryMachineReadableCodeAndActionableLabel()
    {
        // Code 是日志与看门人的锚点：改文案不该改 Code
        AgentRunOutcome.Truncated().Notice!.Code.Should().Be("output-truncated");
        AgentRunOutcome.ApprovalLimit(60).Notice!.Code.Should().Be("approval-limit");
        AgentRunOutcome.DenialLoop(3).Notice!.Code.Should().Be("denial-streak");
        AgentRunOutcome.Cancelled().Notice!.Code.Should().Be("cancelled");
        AgentRunOutcome.Failed("x").Notice!.Code.Should().Be("failure");

        // 可续的结局必须带按钮文字，否则 UI 只能画一个点不动的按钮
        foreach (var outcome in new[]
                 {
                     AgentRunOutcome.Truncated(),
                     AgentRunOutcome.ApprovalLimit(60),
                     AgentRunOutcome.Cancelled(),
                 })
        {
            outcome.Notice!.HasContinueAction.Should().BeTrue($"{outcome.Notice.Code} 应可续");
            outcome.Notice.ActionLabel.Should().NotBeNullOrWhiteSpace();
        }

        // 跑过工具的截断：换成另一套文案，且**不带**按钮
        var afterTools = AgentNotice.OutputTruncatedAfterTools();
        afterTools.Code.Should().Be("output-truncated-after-tools");
        afterTools.HasContinueAction.Should().BeFalse();
        afterTools.Text.Should().Contain("已执行过工具");

        // 上限数值要进文案（用户看到 60 才知道自己撞的是哪条闸）
        AgentRunOutcome.ApprovalLimit(60).Notice!.Text.Should().Contain("60");
        AgentRunOutcome.DenialLoop(3).Notice!.Text.Should().Contain("3");
    }

    [Fact]
    public void LevelKey_StableForXamlTriggers()
    {
        // XAML 的 DataTrigger 按字符串比，LevelKey 改名字等于悄悄换掉配色
        AgentNotice.Warn("w").LevelKey.Should().Be("Warning");
        AgentNotice.Error("e").LevelKey.Should().Be("Error");
        AgentNotice.Info("i").LevelKey.Should().Be("Info");
    }

    // ── ② 契约：不许再把提示拼进正文 ──────────────────────────────────────────

    [Fact]
    public void AgentService_StreamingPath_DoesNotAppendNoticesToContent()
    {
        var path = Path.Combine(RepoRoot(), "src", "Agent", "Services", "AgentService.cs");
        File.Exists(path).Should().BeTrue($"AgentService 必须存在: {path}");

        var source = File.ReadAllText(path);

        int start = source.IndexOf("public async Task SendStreamingAsync", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, "SendStreamingAsync 必须还在（改签名等于改了 6 个校验工具的前提）");

        int end = source.IndexOf("private static void SplitThink", StringComparison.Ordinal);
        end.Should().BeGreaterThan(start, "段落结束标记 SplitThink 必须仍在方法之后");

        var segment = source[start..end];

        // 这四种提示以前是 onChunk("⚠️ …") 拼进正文的
        segment.Should().NotContain("onChunk($", "提示不许再以 onChunk 拼接的方式进正文");
        segment.Should().NotContain("⚠️", "正文里不该出现 ⚠️ 这类系统提示（应走 AgentNotice）");

        // 结构化收集点必须存在（否则前面的「不许」可以靠什么都不做通过）
        segment.Should().Contain("outcomeNotices.Add", "结局必须被结构化收集，而不是丢弃");
        // 熔断比截断严重：必须插队首，否则 UI 只显示首条时会报错「截断」而不是「审批到上限」
        segment.Should().Contain("outcomeNotices.Insert(0", "更严重的结局必须排在提示列表首位");
        segment.Should().Contain("onCompleted?.Invoke", "结局必须通过 onCompleted 带出");
        segment.Should().Contain("AgentStopReason.OutputLength", "截断必须落成结束原因");
        segment.Should().Contain("AgentStopReason.ApprovalLimit", "审批熔断必须落成结束原因");
        segment.Should().Contain("AgentStopReason.DenialStreak", "连续全拒必须落成结束原因");

        // ★ 2026-11-14 第四条：本轮工具调用必须被统计，并影响「能不能继续」
        segment.Should().Contain("toolCallCount", "必须统计本轮工具调用数（截断后能否续写取决于它）");
        segment.Should().Contain("OutputTruncatedAfterTools", "跑过工具的截断必须换一套不带按钮的提示");
        segment.Should().Contain("ToolCallCount = toolCallCount", "结局必须把工具调用数带出去");
    }

    [Fact]
    public void ChatPanel_DoesNotSpliceInterruptOrErrorIntoContent()
    {
        var path = Path.Combine(RepoRoot(), "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs");
        var source = File.ReadAllText(path);

        // ★ 铁律：正文只放模型输出。中断标记 / 服务异常文案都属于「结局」，走 ChatItem.Notice。
        source.Should().NotContain("任务已中断", "取消标记必须改成 AgentNotice.Cancelled()");
        source.Should().NotContain("❌ **服务异常**", "异常文案必须改成 AgentNotice.Error()");

        // 必须真的把结局挂到气泡上（两个发送路径都要）
        source.Should().Contain("aiItem.Notice = notice");
        source.Should().Contain("Notice = outcome?.Notice");
        source.Should().Contain("onCompleted: o => outcome = o");
    }

    // ── ③ 呈现：提示条与「继续」按钮在 XAML 里真的接上了 ──────────────────────

    [Fact]
    public void AiMessageTemplate_RendersNoticeWithContinueButton()
    {
        var path = Path.Combine(RepoRoot(), "src", "ChatModule", "Views", "ChatPanel.xaml");
        var xaml = File.ReadAllText(path);

        xaml.Should().Contain("x:Name=\"NoticeDisplay\"", "AI 气泡必须有一条独立提示条");
        xaml.Should().Contain("Visibility=\"{Binding HasNotice", "提示条显隐必须由 ChatItem.HasNotice 驱动");
        xaml.Should().Contain("Text=\"{Binding Notice.Text}\"");
        xaml.Should().Contain("Notice.HasContinueAction", "「继续」按钮显隐要跟 Action 走");
        xaml.Should().Contain("Data.ContinueGenerationCommand", "按钮必须绑到 ViewModel 的命令");
        xaml.Should().Contain("Notice.LevelKey", "配色分支必须存在（Warning/Error/Info 是三套语义）");
    }

    [Fact]
    public void ChatItem_NoticeChange_RaisesHasNotice()
    {
        var item = new ChatItem();
        item.HasNotice.Should().BeFalse();

        var raised = new List<string>();
        ((INotifyPropertyChanged)item).PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "");

        item.Notice = AgentNotice.Cancelled();

        // ★ 铁律 19：派生属性不通知 = 提示条永远不出现（只在真机才看得出来）
        raised.Should().Contain(nameof(ChatItem.HasNotice));
        item.HasNotice.Should().BeTrue();

        item.Notice = null;
        item.HasNotice.Should().BeFalse();
    }

    [Fact]
    public void ContinueGenerationCommand_ExistsAndSendsContinue()
    {
        // 命令在 ctor 里初始化；这里只钉「存在 + 发的是『继续』」，避免把 VM 整个构造起来
        var path = Path.Combine(RepoRoot(), "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs");
        var source = File.ReadAllText(path);

        source.Should().Contain("public DelegateCommand ContinueGenerationCommand { get; }");
        source.Should().Contain("ContinueGenerationCommand = new DelegateCommand(");
        source.Should().Contain("AskAiAssistant(\"继续\")");
    }
}
