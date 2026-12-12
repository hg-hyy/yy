using System.IO;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 「插话无效」报障的静态契约看门人（2026-11-14 第二轮）。
///
/// 线上证据（TestStudio.log 19:40:36）：插话**入队成功**、UI 也显示「已插入」，
/// 但模型之后又发两次请求继续调 ListDirectory，回答仍是原任务内容。
/// 根因不是「没入队」，而是：插话以裸文本追加在工具结果后面，模型在长上下文里
/// 把它当普通上下文；同时用户完全看不到「插话何时被采纳」。
///
/// 本套件钉住修复的四个环节，防止改一处漏一处：
///   ① 两个消费点（循环开头 / 答完 break 前）都必须包装强语义 + 发回执；
///   ② run 结束后的竞态窗口必须续跑一轮，不能静默清空；
///   ③ UI 必须订阅回执并切换角标；
///   ④ 瞬态状态不得进会话快照。
/// </summary>
public class SteerEffectivenessContractTests
{
    private static string RepoRoot() => TestRepo.Root();

    private static string AgentCode()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "Agent", "Services", "AgentService.cs"));

    private static string VmCode()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs"));

    private static string PanelXaml()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "ChatModule", "Views", "ChatPanel.xaml"));

    private static string ChatItemCode()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "Core", "Models", "ChatItem.cs"));

    [Fact]
    public void BothConsumptionPoints_WrapSteerWithInterruptSemantics()
    {
        var code = AgentCode();

        // 定义 1 处 + 循环开头 1 处 + 答完 break 前 1 处 = 至少 3。
        // 只改一处就会留下「某条路径插话仍是裸文本」的死角。
        Regex.Matches(code, @"BuildSteerMessage\(").Count.Should().BeGreaterThanOrEqualTo(3,
            "循环开头消费与答完后的残留消费都必须走强语义包装");
        Regex.Matches(code, @"NotifySteerApplied\(").Count.Should().BeGreaterThanOrEqualTo(4,
            "两处消费 + run 结束竞态收口都要发回执（另 1 处是方法定义）");
    }

    [Fact]
    public void SteerMessage_DeclaresPriorityStopAndAck()
    {
        var code = AgentCode();

        code.Should().Contain("优先级高于此前所有目标");
        code.Should().Contain("请立即停止执行原任务");
        code.Should().Contain("先用一句话确认",
            "要求模型先确认，用户才能在新一轮回复里立刻看到插话被采纳");
    }

    [Fact]
    public void RunEnd_DoesNotSilentlyDropLateSteer()
    {
        var code = AgentCode();
        // ★ 2026-12-04：产品已拆成 SendStreamingAsync → SendStreamingImplAsync →
        //   SendStreamingCoreAsync 三层。结束标记必须取「方法定义」而不是「调用」，
        //   否则 shell 会在 Impl 内部第一次 Core 调用处截断，把竞态续跑那段切掉。
        var shell = code[
            code.IndexOf("public async Task SendStreamingAsync(", StringComparison.Ordinal)
            ..code.IndexOf("private async Task SendStreamingCoreAsync(", StringComparison.Ordinal)];

        shell.Should().Contain("var leftover = DrainSteer()",
            "Core 返回后要再取一次队列：插话可能恰好在 break 之后到达");
        shell.Should().Contain("SendStreamingCoreAsync(string.Join",
            "残留插话必须续跑一轮，而不是被 finally 清掉");
        shell.Should().Contain("!ct.IsCancellationRequested", "用户已停止时不要擅自续跑");
        shell.Should().Contain("onReasoning, null, null",
            "续跑不能重复触发 onCompleted，否则会覆盖第一轮的结构化结局");
        shell.Should().Contain("仍有 {kept} 条插话未被消费",
            "真正来不及消费的要留日志，不能像旧实现那样无声无息");
    }

    [Fact]
    public void AppliedReceipt_IsPublishedAndSubscribed()
    {
        var agent = AgentCode();
        var vm = VmCode();
        var events = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Core", "Events", "AppEvents.cs"));

        events.Should().Contain("class AgentSteerAppliedEvent : PubSubEvent<string>");
        agent.Should().Contain("GetEvent<Core.Events.AgentSteerAppliedEvent>().Publish(text)");
        vm.Should().Contain("GetEvent<Core.Events.AgentSteerAppliedEvent>().Subscribe(OnSteerApplied");
        vm.Should().Contain("pending.SteerApplied = true");
    }

    [Fact]
    public void SteerBadge_ShowsAppliedState()
    {
        var item = ChatItemCode();
        var xaml = PanelXaml();

        item.Should().Contain("public bool SteerApplied");
        item.Should().Contain("public string SteerBadgeText");
        item.Should().Contain("↪ 已生效");
        xaml.Should().Contain("Text=\"{Binding SteerBadgeText}\"",
            "旧写法是写死的「将在下一个工具边界生效」，用户永远看不出到底生效没有");
        xaml.Should().NotContain("Text=\"↪ 已插入（将在下一个工具边界生效）\"");
    }

    [Fact]
    public void TransientState_IsNotPersisted()
    {
        var item = ChatItemCode();

        item.Should().Contain("[Newtonsoft.Json.JsonIgnore]");
        var applied = item.IndexOf("public bool SteerApplied", StringComparison.Ordinal);
        applied.Should().BeGreaterThan(0);
        item[(applied - 120)..applied].Should().Contain("JsonIgnore",
            "SteerApplied 是 UI 瞬态，进快照会让重开的会话一直显示「已生效」");
    }
}
