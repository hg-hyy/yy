using Agent.Providers;
using Agent.Tools;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// "选中日志再问 AI" 这条链（2026-11-19 复活）。
///
/// <para><b>它之前断在两处</b>：① <c>AskAiEvent</c> 全仓**没有订阅者** ——
/// 日志面板/编辑器右键/扫描页点了"询问 AI"什么都不发生；
/// ② <c>SelectedLogContextProvider</c> 注册着但 <c>SetSelectedLog</c> 没有调用方，
/// 每轮注入空。两处都是"看起来有、实际没有"，编译不报错。</para>
/// </summary>
public class SelectedLogWiringTests
{
    private static LogModel Log(string message, LogType type = LogType.Info)
        => new()
        {
            Message = message,
            LogType = type,
            CreatedAt = new DateTime(2026, 11, 19, 20, 30, 0),
            Timestamp = "20:30:00.000",
            StepName = "RunSelectedTestCases",
            MethodName = "ExecuteStep",
            LineNumber = 42,
        };

    // ── Provider 行为 ────────────────────────────────────────────────────

    [Fact]
    public void SelectedLogs_AreInjectedOnceOnly()
    {
        var provider = new SelectedLogContextProvider();
        provider.SetSelectedLogs([Log("步骤 1 失败：元素未找到"), Log("重试中")]);

        var first = provider.TakePendingInstructions();
        first.Should().NotBeNull();
        first.Should().Contain("步骤 1 失败");
        first.Should().Contain("重试中");
        first.Should().Contain("ExecuteStep:42", "来源要带上，否则模型不知道是哪条链");

        // 一次性：注入后立刻清空，十轮之后不该还背着半小时前那条日志
        provider.TakePendingInstructions().Should().BeNull();
    }

    [Fact]
    public void EmptySelection_InjectsNothing()
    {
        var provider = new SelectedLogContextProvider();
        provider.SetSelectedLogs([]);
        provider.TakePendingInstructions().Should().BeNull();

        provider.SetSelectedLog(null);
        provider.TakePendingInstructions().Should().BeNull();
    }

    [Fact]
    public void ManyLogs_AreCappedToKeepTheWindowClean()
    {
        var provider = new SelectedLogContextProvider();
        provider.SetSelectedLogs(Enumerable.Range(1, 20).Select(i => Log($"行 {i}")));

        var text = provider.TakePendingInstructions();
        text.Should().Contain("行 20", "多选时保留的是最后几条");
        text.Should().NotContain("行 1 ", "20 条只取 5 条，最早的不该挤占窗口");
        text.Should().Contain($"用户选中的 {SelectedLogContextProvider.MaxLogs} 条日志");
    }

    // ── 断链的两端都接上了吗 ──────────────────────────────────────────────

    [Fact]
    public void LogPanel_PublishesSelection()
    {
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "LogModule", "ViewModels", "LogPanelViewModel.cs"));
        code.Should().Contain("LogSelectionChangedEvent");
    }

    [Fact]
    public void AgentFactory_FeedsTheProvider()
    {
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"));
        code.Should().Contain("WireSelectedLogFeed");
        code.Should().Contain("SetSelectedLogs");
    }

    [Fact]
    public void ChatPanel_SubscribesAskAiEvent()
    {
        // 反向判据：这个订阅丢了，"询问 AI"就退回哑弹状态 —— 而它不会报任何错。
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs"));
        code.Should().Contain("_ea.GetEvent<AskAiEvent>().Subscribe");
        code.Should().Contain("SendChatMessageAsync()", "订阅后要真的发出去，不能只贴到输入框");
    }

    [Fact]
    public void UnknownSlashCommand_IsAnsweredLocally()
    {
        // 旧行为：/foo 静默落到模型（模型要么胡编"没有这个命令"，要么当路径去搜）。
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs"));
        code.Should().Contain("未知命令");
        code.Should().Contain("`/help`");
    }

    // ── 关键字触发（安全扫描 / SOS）───────────────────────────────────────

    [Fact]
    public void SecurityAndSos_AreKeywordTriggered()
    {
        // 用户原话就是 "安全扫描" / "sos"，这两句必须能命中对应组，
        // 否则工具在池子里却挂不上（"实现了但拿不到"的典型）。
        ToolRoutingCatalog.MatchGroups("对这台主机做安全扫描").Should()
            .Contain(IntentLexicon.RouteSecurityScan);
        ToolRoutingCatalog.MatchGroups("sos").Should()
            .Contain(IntentLexicon.RouteSos);

        // 且这两个组的工具确实在目录里（不是只有词、没有工具）
        // ★ 2026-12-06：安全扫描 18→7 合并后，组里是合并入口，不再是 StartSecurityScan/RunNmapScan。
        ToolRoutingCatalog.Groups[IntentLexicon.RouteSecurityScan].Should().Contain("SecScan");
        ToolRoutingCatalog.Groups[IntentLexicon.RouteSecurityScan].Should().Contain("SecThirdParty");
        // ★ 2026-12-06：SOS 22→8 合并后，组里是合并入口。
        ToolRoutingCatalog.Groups[IntentLexicon.RouteSos].Should().Contain("SosModify");
        ToolRoutingCatalog.Groups[IntentLexicon.RouteSos].Should().Contain("SosBrowse");
    }

    [Fact]
    public void CurrentTime_IsKeywordTriggered_NotAlwaysOn()
    {
        // 时间工具必须"问到才挂"：它不在 AlwaysOn 里，靠「定时任务」组的词触发。
        ToolRoutingCatalog.AlwaysOn.Should().NotContain("GetCurrentDateTime");
        ToolRoutingCatalog.MatchGroups("现在几点了").Should().Contain(IntentLexicon.RouteSchedule);
        ToolRoutingCatalog.MatchGroups("定个明天九点的任务").Should().Contain(IntentLexicon.RouteSchedule);
        ToolRoutingCatalog.Groups[IntentLexicon.RouteSchedule].Should().Contain("GetCurrentDateTime");
    }
}
