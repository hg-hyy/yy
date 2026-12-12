using Agent.Providers;
using Core.Enums;
using Core.Models;
using System.ComponentModel;

namespace Agent.Tools;

public class ChatAgentOrchestrationTools
{
    private readonly TestBridgeProvider _bridge;

    public bool StepByStepMode { get; set; } = false;

    public ChatAgentOrchestrationTools(TestBridgeProvider bridge)
    {
        _bridge = bridge;
    }



    [Description("测试用例某步骤失败等待人工介入时，确认该步骤视为已通过，跳过实际验证继续下一步")]
    public async Task<string> ForceStepPass([Description("确认理由")] string note = "")
    {
        await _bridge.SendCommandAsync(new BridgeCommand { Type = BridgeCommandType.ForcePass, Payload = note });
        return "已确认步骤通过，测试引擎将继续执行。";
    }


    // 工具：AI 识别意图后调用
    [Description(
        "切换测试执行模式。" +
        "stepByStep=true：步进模式，每步执行前等待用户确认；" +
        "stepByStep=false：自动模式，连续执行不等待。" +
        "用户说「一步一步来」「每步让我确认」「手动模式」时传 true；" +
        "用户说「自动跑」「不用确认了」「连续执行」时传 false。")]
    public string SetExecutionMode(bool stepByStep, string? reason = null)
    {
        bool changed = _bridge.StepByStepMode != stepByStep;
        _bridge.StepByStepMode = stepByStep;
        _bridge.ReportStatus(stepByStep ? "🔵 已切换为步进模式" : "🟢 已切换为自动模式");

        if (!changed)
            return stepByStep ? "当前已经是步进模式了。" : "当前已经是自动模式了。";

        return stepByStep
            ? $"已切换为步进模式。{reason}每步执行前我会先告知步骤内容，等你回复后再执行。"
            : $"已切换为自动模式。{reason}测试将自动连续执行，你随时可以发指令干预。";
    }

    [Description("查看测试 Agent 当前等待执行的步骤详情")]
    public string QueryCurrentTestStep() =>
        _bridge.QueryCurrentStep();

    [Description("放行当前步骤，让测试 Agent 继续执行")]
    public async Task<string> ProceedToNextStep(
        [Description("可选：对测试 Agent 的额外提示")] string? note = null) =>
        await _bridge.ProceedToNextStep(note);

    [Description("开启步进模式：每步执行前等待你的确认")]
    public string EnableStepByStepMode()
    {
        _bridge.StepByStepMode = true;
        return "已开启步进模式，每步执行前我会先告知你步骤内容，等你确认后再执行。";
    }

    [Description("关闭步进模式，测试 Agent 自动连续执行后续步骤")]
    public string DisableStepByStepMode()
    {
        _bridge.StepByStepMode = false;
        return "已关闭步进模式，测试将自动连续执行。";
    }

    [Description("暂停正在执行的自动化测试，等待进一步指令")]
    public async Task<string> PauseTestExecution()
    {
        await _bridge.IssuePauseAsync();
        return "已发送暂停指令，测试执行将在当前步骤结束后暂停。";
    }

    [Description("继续执行已暂停的自动化测试")]
    public async Task<string> ResumeTestExecution()
    {
        await _bridge.IssueResumeAsync();
        return "已发送继续指令。";
    }

    [Description("跳过当前正在执行的测试步骤")]
    public async Task<string> SkipCurrentStep(
        [Description("跳过原因")] string reason)
    {
        await _bridge.IssueSkipStepAsync(reason);
        return $"已指令跳过当前步骤，原因: {reason}";
    }

    [Description("修改当前步骤的执行方式，用新的指令替换原有操作")]
    public async Task<string> RedirectCurrentStep(
        [Description("新的执行指令，例如：改为点击'取消'按钮而不是'确认'")] string newInstruction)
    {
        await _bridge.IssueRedirectStepAsync(newInstruction);
        return $"已修改当前步骤指令: {newInstruction}";
    }

    [Description("向测试 Agent 注入额外的上下文信息或提示")]
    public async Task<string> InjectTestContext(
        [Description("要注入的上下文，例如：当前页面已在登录状态，跳过所有登录操作")] string context)
    {
        await _bridge.InjectContextAsync(context);
        return $"已注入上下文: {context}";
    }

    [Description("中止当前测试用例的执行")]
    public async Task<string> AbortTestCase(
        [Description("中止原因")] string reason)
    {
        await _bridge.SendCommandAsync(new BridgeCommand
        {
            Type = BridgeCommandType.AbortCase,
            Payload = reason
        });
        return $"已发送中止指令，原因: {reason}";
    }

    [Description("立即停止所有正在运行和等待中的测试任务，关闭整个测试流程。")]
    public async Task<string> StopAllTests([Description("停止的原因")] string reason)
    {
        await _bridge.SendCommandAsync(new BridgeCommand
        {
            Type = BridgeCommandType.AbortAll,
            Payload = reason
        });

        _bridge.ReportStatus($"🛑 测试已由 AI 指令全局停止，原因: {reason}");
        return $"已发送全局停止指令。所有后续用例将不再执行。";
    }
}

