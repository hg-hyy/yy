using Agent.Tools;
using Core.Services;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Microsoft.Agents.AI;
using System.Text;

namespace Agent.Providers;

public class TestProvider : AIContextProvider, ITestAgentContext
{
    public TestBridgeProvider? Bridge { get; set; }
    public List<MenuItem> NavigationMenu => Bridge?.NavigationMenu ?? new();
    public PlaywrightTools ToolHandler { get; set; } = null!;
    public TestType CurrentType { get; set; } // API / Scenario / Performance
    public List<object> SharedHistory { get; set; } = new();
    public Dictionary<string, string> Variables { get; set; } = new();
    public Checkpoint? LastCheckpoint { get; set; }
    public int ManualCount { get; set; }
    public int MaxManualCount { get; set; } = 3;

    /// <summary>
    /// 本用例已用掉的自愈次数（★ 2026-10-29，与 <see cref="ManualCount"/> 一起每用例清零）。
    /// 预算见 <see cref="Core.Models.ExecutionPolicy.MaxSelfHealPerCase"/> ——
    /// 防止一条烂用例把整轮 token 烧光。
    /// </summary>
    public int SelfHealCount { get; set; }
    public bool IsInIframe { get; set; }

    public Dictionary<string, RepairCacheEntry> RepairCache { get; set; } = new();
    public Queue<string> TrialStepQueue { get; set; } = new();
    public bool IsLoggedIn { get; set; }
    public string LoggedInUser { get; set; } = "";
    public DateTime LoginTime { get; set; }

    public string CurrentUrl { get; set; } = "";
    public string CurrentMenu { get; set; } = "";
    public string CurrentSubMenu { get; set; } = "";
    public TestCaseItem? TestCase { get; set; }
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public string TypeHint { get; set; } = "";

    public TestCaseStep? CurrentStep { get; set; }
    public string? StepFailReason { get; set; }
    public List<StepExecutionSnapshot> History { get; } = new();

    private readonly HashSet<string> _completedActions = new();

    public void MarkCompleted(string actionType) => _completedActions.Add(actionType);
    public bool IsCompleted(string actionType) => _completedActions.Contains(actionType);
    public IReadOnlyList<string> GetCompletedKeys() =>
        _completedActions.OrderBy(x => x).ToList();

    public void MarkLoginCompleted(string? userName = null)
    {
        IsLoggedIn = true;
        LoginTime = DateTime.Now;
        LoggedInUser = userName ?? UserName;
        MarkCompleted("login_flow_finished"); // 增加一个更通用的标记

        MarkCompleted("login");
        MarkCompleted("input_username");
        MarkCompleted("input_password");
        MarkCompleted("click_login");
        MarkCompleted("wait_login_success");
        MarkCompleted("verify_login_success");
        MarkCompleted("assert_login");
        MarkCompleted("wait_for_selector_login");
    }

    // 提供一个格式化后的字符串供 AI 阅读
    public string GetNavigationMap()
    {
        if (!NavigationMenu.Any()) return "未获取到菜单结构。";
        var sb = new StringBuilder();
        foreach (var m in NavigationMenu)
        {
            sb.AppendLine($"- {m.MenuNameAll} (ID: {m.MenuCode}, Iframe: {m.IframeName}, 类型: {m.ResourceType})");
        }
        return sb.ToString();
    }

    public void RecordStep(
        TestCaseStep step, bool passed,
        string actualResult, string executedBy,
        string? stepFailReason = null)
    {
        var snapshot = History.FirstOrDefault(h => h.StepNumber == step.StepNumber);
        if (snapshot != null)
        {
            snapshot.Passed = passed;
            snapshot.ActualResult = actualResult;
            snapshot.FailReason = stepFailReason;
            snapshot.ExecutedBy = executedBy;
            snapshot.ExecutedAt = DateTime.Now;
        }
        else
        {
            History.Add(new StepExecutionSnapshot
            {
                StepNumber = step.StepNumber,
                StepAction = step.EditableStepAction ?? "",
                ExpectedResult = step.ExpectedResult ?? "",
                ActualResult = actualResult,
                Passed = passed,
                FailReason = stepFailReason,
                ExecutedBy = executedBy,
            });
        }
    }

    protected override ValueTask<AIContext> ProvideAIContextAsync(
         InvokingContext context, CancellationToken ct = default)
    {

        // LogService.Instance.AddLog("AgentContextProvider", $"构建测试执行上下文，当前步骤: {CurrentStep?.StepNumber} - {CurrentStep?.StepAction}", "debug");

        var sb = new StringBuilder();

        // ── 静态块（用例内不变，前置；动态块后置——前缀缓存友好，见 2026-10-16 token 优化） ──
        sb.AppendLine("# 测试用例全局定义");

        if (TestCase != null)
        {
            sb.AppendLine("## 基础信息");
            sb.AppendLine($"- 用例名称: {TestCase.DisplayName}");
            sb.AppendLine($"- 登录状态: {(IsLoggedIn ? "已登录" : "未登录")}");
            sb.AppendLine($"- 当前 URL: {CurrentUrl}");
            // 口令脱敏：仅当本步骤确实涉及登录时才下发明文（其余步骤 AI 不需要凭证，
            // 明文每轮全量进上下文既是 token 浪费也是泄露面）
            bool needSecret = CurrentStep != null && (
                (CurrentStep.EditableStepAction ?? "").Contains("登录", StringComparison.Ordinal) ||
                (CurrentStep.EditableStepAction ?? "").Contains("账号", StringComparison.Ordinal) ||
                (CurrentStep.EditableStepAction ?? "").Contains("密码", StringComparison.Ordinal) ||
                (CurrentStep.EditableStepAction ?? "").Contains("口令", StringComparison.Ordinal));
            sb.AppendLine(needSecret
                ? $"- 账号/密码: {UserName} / {Password}"
                : "- 账号/密码: (已脱敏，本步骤无需登录凭证)");
            sb.AppendLine();
            sb.AppendLine("## 菜单");
            sb.AppendLine();
            sb.AppendLine($"{GetNavigationMap()}");
            // 完整步骤预览压缩为单行（AI 需要全局观，但不需要每条占一行）
            sb.AppendLine("## 完整步骤预览");
            sb.AppendLine();
            sb.AppendLine(string.Join("；", TestCase.TestCaseSteps.Select(s =>
                s.StepNumber == CurrentStep?.StepNumber ? $"[当前] 步骤{s.StepNumber}:{s.EditableStepAction}" : $"步骤{s.StepNumber}:{s.EditableStepAction}")));
            sb.AppendLine();
        }

        if (Bridge != null)
        {
            sb.AppendLine("## 指挥官实时调度 (最高优先级)");
            sb.AppendLine($"- 当前执行模式: {(Bridge.StepByStepMode ? "步进模式" : "自动模式")}");

            if (Bridge.LastCommand?.Type == BridgeCommandType.RedirectStep)
            {
                sb.AppendLine("- 【覆盖指令】: 指挥官已下令修改此步骤。请忽略原始操作，执行以下动作：");
                sb.AppendLine($"  >>> {Bridge.LastCommand.Payload} <<<");
            }
            if (!string.IsNullOrEmpty(Bridge.LastExecutionError))
            {
                sb.AppendLine($"- 【重试警报】: 上一次执行该步骤时失败了，错误为: {Bridge.LastExecutionError}");
                sb.AppendLine("- 请分析失败原因，尝试更稳健的定位策略。");
            }
            sb.AppendLine();
        }

        if (History.Any())
        {
            sb.AppendLine("## 已执行历史");
            sb.AppendLine("（失败步骤的原因会影响后续操作，请参考）");
            foreach (var snap in History.OrderBy(h => h.StepNumber))
            {
                string by = snap.ExecutedBy switch
                {
                    "ai" => "AI",
                    "codegen" => "录制",
                    "human" => "人工",
                    _ => "跳过"
                };
                sb.AppendLine($"{snap.StepNumber}. {snap.StepAction}  ({by})");
                if (!snap.Passed && snap.FailReason != null)
                    sb.AppendLine($"   └─ 失败原因: {snap.FailReason}");
            }
            sb.AppendLine();
        }

        if (CurrentStep != null)
        {
            sb.AppendLine("## 当前待执行步骤");
            sb.AppendLine($"- 编号: {CurrentStep.StepNumber} / {TestCase?.TestCaseSteps.Count}");
            sb.AppendLine($"- 动作: {CurrentStep.EditableStepAction}");
            sb.AppendLine($"- 预期: {(CurrentStep.HasExpectedResult ? CurrentStep.ExpectedResult : "（未声明，仅校验操作能完成）")}");
            if (!string.IsNullOrEmpty(CurrentStep.ToolName))
                sb.AppendLine($"- 录制工具: {CurrentStep.ToolName}  参数: {CurrentStep.ToolArgs}");
            if (!string.IsNullOrEmpty(StepFailReason))
                sb.AppendLine($"- 录制失败原因: {StepFailReason}");
            sb.AppendLine();
        }

        // ── 页面框架（iframe）状态：AI 自愈必须知道当前操作上下文在哪个框架里 ──
        // （帧切换详细纪律见执行提示词，这里只给当前事实，避免静态规则每轮重复）
        bool inFrame = IsInIframe || (ToolHandler?.IsInIframe ?? false);
        string frameUrl = ToolHandler?.CurrentFrameUrl ?? "";
        sb.AppendLine("## 当前框架状态");
        sb.AppendLine($"- 当前上下文: {(inFrame ? "iframe 内容区" : "主页面")}" +
                      (inFrame && !string.IsNullOrEmpty(frameUrl) ? $" (URL: {frameUrl})" : ""));
        sb.AppendLine();

        if (CurrentType == TestType.Scenario)
        {
            sb.AppendLine("# 业务场景约束");
            sb.AppendLine("- 这是一个端到端的业务流，步骤之间存在强数据依赖。");
            sb.AppendLine("- 请确保每一步的操作都为下一步准备好了必要的数据环境。");
        }

        var completed = GetCompletedKeys();
        if (completed.Any())
            sb.AppendLine("- 已完成操作（遇到同类步骤直接回复 [FINISH]）: "
                          + string.Join(", ", completed));
        sb.AppendLine();

        sb.AppendLine("## 执行准则");
        sb.AppendLine("1. 严禁重复登录：已登录时遇到输入账号/密码/点击登录的步骤，立即回复 [FINISH]。");
        sb.AppendLine("2. 工具驱动：必须通过调用 Playwright 工具来操作，不要只给出文本分析。");
        sb.AppendLine("3. 任务完成回复 [FINISH]，失败回复 [BLOCKED]: <详细原因>。");

        return ValueTask.FromResult(new AIContext { Instructions = sb.ToString() });
    }
}
