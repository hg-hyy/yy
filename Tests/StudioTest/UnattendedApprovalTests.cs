using Agent.Services;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 无人值守的审批剔除判据（2026-11-18）。
///
/// <para>为什么要测：定时任务的 TaskAgent 在**定时器线程**执行，没有人会去点审批弹窗。
/// 判据写松了（该剔的没剔）→ 任务静默挂住，不报错、不超时、不留痕；
/// 写紧了（把免审批工具也剔了）→ 任务什么都干不了。两种都只表现为"定时任务跑了但没结果"。</para>
/// </summary>
public class UnattendedApprovalTests
{
    private static AIFunction MakePlain(string name) =>
        AIFunctionFactory.Create(() => "ok", name);

    [Fact]
    public void 被审批包装的工具判为需要审批()
    {
        var wrapped = new ApprovalRequiredAIFunction(MakePlain("SomeWrappedTool"));

        Assert.True(AgentFactory.ToolNeedsApproval(wrapped));
    }

    [Fact]
    public void 名字黑名单兜住工厂产生的需审批包装()
    {
        // AsAIFunction(requireApproval: true) 的运行时类型不保证是 ApprovalRequiredAIFunction，
        // 所以对这几个"一定需要人点头"的工具再用名字兜一层。
        Assert.True(AgentFactory.ToolNeedsApproval(MakePlain("RunShellCommand")));
        Assert.True(AgentFactory.ToolNeedsApproval(MakePlain("RunInTerminal")));
        Assert.True(AgentFactory.ToolNeedsApproval(MakePlain("ReadExternalFile")));
        Assert.True(AgentFactory.ToolNeedsApproval(MakePlain("WebSearch")));
    }

    [Fact]
    public void 免审批的编排类工具必须留下()
    {
        // 定时回归的主链路就是它：被误剔掉等于"定时任务永远跑不了"
        Assert.False(AgentFactory.ToolNeedsApproval(MakePlain("RunSelectedTestCases")));
        Assert.False(AgentFactory.ToolNeedsApproval(MakePlain("GetExecutionStatus")));
        Assert.False(AgentFactory.ToolNeedsApproval(MakePlain("ScheduleTask")));
    }

    [Fact]
    public void 空值不抛异常()
    {
        Assert.False(AgentFactory.ToolNeedsApproval(null!));
    }
}
