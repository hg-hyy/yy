using Agent.Middlewares;
using Core.Services;
using Agent.Providers;
using Agent.Services;
using Core.Interfaces;
using Core.Models;
using Microsoft.Agents.AI.Workflows;

namespace Agent.Workflow;

/// <summary>单步执行任务；RedirectNote 非空时表示人工下发了修改指令</summary>
public record StepJob(TestCaseItem Item, TestCaseStep Step, TestProvider Provider, string? RedirectNote = null);

/// <summary>单步执行结果</summary>
public record StepOutcome(TestCaseItem Item, TestCaseStep Step, TestProvider Provider, StepResult Result);

/// <summary>转人工审核请求（经 HumanReviewPort 以 RequestInfoEvent 送达外部世界）</summary>
public record HumanReviewRequest(StepJob Job, string Reason, int ManualCount);

/// <summary>人工审核决定（外部世界经 ExternalResponse 回传）</summary>
public record HumanReviewResponse(StepJob Job, HumanReviewAction Action, string? Note);

public enum HumanReviewAction { Retry, Redirect, Skip, ForcePass, Abort }

/// <summary>
/// AI 自愈期间值得固化的"动作类"工具（switch/wait/screenshot 等上下文类不固化）。
/// ★ 2026-10-16 修复：旧集合用 snake_case（click_by_text…）而 GetPlaywrightFunctions
///   反射导出的是 PascalCase 方法名（ClickByText/SmartClick…），OrdinalIgnoreCase 也
///   匹配不上（click_by_text ≠ ClickByText，差下划线）→ 捕获从未触发，AiRepairExecutor
///   的固化块是死代码。现按 PlaywrightTools 真实导出的 38 个工具名逐个核对。
/// </summary>
public static class RepairCapturePolicy
{
    public static readonly HashSet<string> ActionTools = new(StringComparer.OrdinalIgnoreCase)
    {
        // 点击族
        "SmartClick", "ForceClick", "JsClick", "ClickByText", "DoubleClick",
        // 输入族
        "SmartType", "TypeByPlaceholder", "TypeByLabel", "TypeByLabelJs",
        "TypeByNth", "TypeByAttribute", "TypeByCss", "ClearInput", "PressKey",
        // 下拉/勾选/上传/导航
        "SmartSelectOption", "Check", "Uncheck", "SmartSetInputFiles",
        "QuickNavigate", "ExportFile",
        // 悬停
        "SmartHover",
        // ★ 2026-11-09 兜底定位/翻页/滚动：AI 用它们修好的步骤必须能被固化，
        //   否则"修好了却记不住"——每次回放都重新自愈，token 白烧且永不收敛。
        //   SnapshotInteractive 是读类工具（只取状态、不改页面），刻意不入白名单：
        //   若它成为最后一个动作，说明这一步其实没做成，不该被固化。
        "ClickByIndex", "SwitchToPage", "ScrollPage",
    };

    public static bool IsActionTool(string? name) => name is not null && ActionTools.Contains(name);
}

/// <summary>
/// ① 步骤直接执行器（对应样例的处理器 Executor）。
/// 录制语句经 RecordedScriptRunner 直达 Playwright（Roslyn 编译执行）：
/// 无 AI、无工具分发、无登录判断——脚本即真相。
/// 执行机制由宿主以委托注入（脚本行→page），控制流归工作流图。
/// </summary>
[SendsMessage(typeof(StepOutcome))]
public sealed partial class ScriptRunnerExecutor : Executor<StepJob, StepOutcome>
{
    private readonly Func<TestProvider, TestCaseStep, TestCaseItem, CancellationToken, Task<StepResult>> _execOne;
    private readonly ILogService _logService;

    public ScriptRunnerExecutor(
        Func<TestProvider, TestCaseStep, TestCaseItem, CancellationToken, Task<StepResult>> execOne,
        ILogService logService) : base("ScriptRunner")
    {
        _execOne = execOne;
        _logService = logService;
    }

    public override async ValueTask<StepOutcome> HandleAsync(StepJob job, IWorkflowContext context, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(job.RedirectNote))
        {
            job.Provider.StepFailReason = $"[人工指令重定向] {job.RedirectNote}";
            _logService.AddLog("StepWorkflow", $"应用人工重定向: {job.RedirectNote}", "human");
        }

        var result = await _execOne(job.Provider, job.Step, job.Item, ct);
        return new StepOutcome(job.Item, job.Step, job.Provider, result);
    }
}

/// <summary>
/// ② AI 自愈执行器（对应样例 CustomAgentExecutors：Executor 拥有 Agent 实例）。
/// 步骤失败且允许降级时进入：多轮带上下文重试，[FINISH] 时把 AI 真实调用的
/// 动作工具固化进 RepairCache（修复旧实现存 "[ai-repaired]"/"{}" 占位符的缺陷——
/// 占位符一旦命中会把步骤改成不可执行的工具名，固化即损坏）。
/// </summary>
[SendsMessage(typeof(StepOutcome))]
public sealed partial class AiRepairExecutor : Executor<StepOutcome, StepOutcome>
{
    private readonly Func<TestProvider, TestCaseStep, TestCaseItem, CancellationToken, Task<StepResult>> _aiRepair;
    private readonly ILogService _logService;

    public AiRepairExecutor(
        Func<TestProvider, TestCaseStep, TestCaseItem, CancellationToken, Task<StepResult>> aiRepair,
        ILogService logService) : base("AiRepair")
    {
        _aiRepair = aiRepair;
        _logService = logService;
    }

    public override async ValueTask<StepOutcome> HandleAsync(StepOutcome outcome, IWorkflowContext context, CancellationToken ct = default)
    {
        // ★ 2026-12-10（P3 分诊）：先判失败类别，只有"脚本问题"才值得改脚本自愈。
        //   环境/超时/缺预期/人工跳过/熔断 去改脚本 = 白烧 token，还可能把本来正确的脚本
        //   改坏（下次真失败时反而修不回来）。分类器复用 Core.Services.FailureTriage
        //   （关键词规则，零成本、已被缺陷单流程使用）。
        var code = Core.Services.FailureTriage.Classify(outcome.Result.Message);
        var worthRepair = code is Core.Enums.TestFailureCode.ElementNotFound
            or Core.Enums.TestFailureCode.AssertionFailed
            or Core.Enums.TestFailureCode.NavigationFailed
            or Core.Enums.TestFailureCode.ToolError;   // ToolError 是兜底类，含"未知"，保守起见仍自愈
        if (!worthRepair)
        {
            var category = Core.Services.FailureTriage.CategoryName(code);
            _logService.AddLog("StepWorkflow",
                $"步骤 {outcome.Step.StepNumber} 失败分类={category}，跳过 AI 自愈（改脚本无效）", "warning");
            outcome.Result.Message = $"[{category}] {outcome.Result.Message}";
            return outcome;
        }

        _logService.AddLog("StepWorkflow",
            $"步骤 {outcome.Step.StepNumber} 录制执行失败（分类={Core.Services.FailureTriage.CategoryName(code)}），进入 AI 自愈",
            "warning");

        var repaired = await _aiRepair(outcome.Provider, outcome.Step, outcome.Item, ct);

        // 固化：AI 自愈成功 → 把真实调用写进缓存（供同轮后续重放直接复用）。
        // IsConfirmed=true：AI 修复是带真实回读校验的成功调用，同轮重试即可信；
        // 跨轮持久化仍是 TODO（StorageService.SaveRepairCache）。
        if (repaired.IsSuccess && AgentMiddlewares.TryTakeCapturedActionCall(out var name, out var args))
        {
            outcome.Provider.RepairCache[outcome.Step.ToolName] = new RepairCacheEntry
            {
                OriginalToolName = outcome.Step.ToolName,
                OriginalToolArgs = outcome.Step.ToolArgs,
                RepairedToolName = name,
                RepairedToolArgs = args,
                IsConfirmed = true,
            };
            _logService.AddLog("StepWorkflow",
                $"修复路径已记录: [{outcome.Step.ToolName}] → [{name}]", "success");
        }

        return outcome with { Result = repaired };
    }
}

/// <summary>
/// ③ 熔断门（对应样例 JudgeExecutor）：成功→输出；失败且允许降级→AI 自愈；
/// 不允许降级或人工次数用尽→人工端口/终止。
/// </summary>
[SendsMessage(typeof(StepOutcome))]
[SendsMessage(typeof(HumanReviewRequest))]
[YieldsOutput(typeof(StepOutcome))]
public sealed partial class ReviewGateExecutor : Executor<StepOutcome>
{
    private readonly ILogService _logService;

    public ReviewGateExecutor(ILogService logService) : base("ReviewGate") => _logService = logService;

    public override async ValueTask HandleAsync(StepOutcome outcome, IWorkflowContext context, CancellationToken ct = default)
    {
        if (outcome.Result.IsSuccess)
        {
            await context.YieldOutputAsync(outcome, ct);
            return;
        }

        var provider = outcome.Provider;

        // 允许 AI 兜底的失败 → 先去自愈（人工是最后手段）
        //
        // ★ 2026-10-29 二次定版：唯一判定入口 ExecutionPolicy.CanSelfHeal(step, 失败文案, 用例已用次数)。
        //   判据四项同时满足：范围（off/仅定位类/全部）+ 失败性质（定位类才修）+ 每步预算 + 每用例预算。
        //   旧实现要求「全局开关 + 步骤显式 AllowAiFallback」，两者都为 false 时直接转人工，
        //   用户体感是"自愈莫名没了"——现在无论修不修，都写清楚原因。
        string failureText = outcome.Result?.Message ?? "";
        bool canHeal = Core.Models.ExecutionPolicy.CanSelfHeal(
            outcome.Step, failureText, provider.SelfHealCount, out string healReason);

        _logService.AddLog("StepWorkflow",
            canHeal
                ? $"步骤 {outcome.Step.StepNumber} 失败（定位类）→ 进入 AI 自愈"
                  + $"（本用例已用 {provider.SelfHealCount}/{Core.Models.ExecutionPolicy.MaxSelfHealPerCase}）"
                : $"步骤 {outcome.Step.StepNumber} 不自愈：{healReason}"
                  + $"｜失败：{Truncate(failureText, 120)}"
                  + $"（策略：{Core.Models.ExecutionPolicy.Describe()}）",
            canHeal ? "warning" : "info");

        if (canHeal && provider.ManualCount < provider.MaxManualCount)
        {
            outcome.Step.SelfHealAttempts++;
            provider.SelfHealCount++;
            await context.SendMessageAsync(outcome, ct);
            return;
        }

        // 熔断：达到最大人工介入次数，不再等待，直接判定失败
        if (provider.ManualCount >= provider.MaxManualCount)
        {
            _logService.AddLog("StepWorkflow",
                $"步骤 {outcome.Step.StepNumber} 已达最大人工介入次数({provider.MaxManualCount})，强制中止", "warning");

            await context.YieldOutputAsync(new StepOutcome(outcome.Item, outcome.Step, provider,
                StepResult.Fail($"熔断: 人工介入已达上限({provider.MaxManualCount})", outcome.Result.ExecutedBy)), ct);
            return;
        }

        provider.ManualCount++;
        var job = new StepJob(outcome.Item, outcome.Step, provider);
        await context.SendMessageAsync(new HumanReviewRequest(job, outcome.Result.Message, provider.ManualCount), ct);
    }

    private static string Truncate(string? s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}

/// <summary>
/// ④ 人工审核端口（RequestPort，替代旧 Bridge 指令桥）。
/// 收到 HumanReviewRequest 即向外部世界发 RequestInfoEvent；
/// 外部（UI）回传 HumanReviewResponse 后沿边流向 HumanDecisionExecutor。
/// </summary>
public static class HumanReviewPort
{
    public static RequestPort<HumanReviewRequest, HumanReviewResponse> Create()
        => RequestPort.Create<HumanReviewRequest, HumanReviewResponse>("HumanReview");
}

/// <summary>
/// ⑤ 人工决定路由（对应样例 DecisionExecutor）：重试/重定向→回步骤执行器；
/// 跳过/强制通过→输出；中止→失败输出。
/// </summary>
[SendsMessage(typeof(StepJob))]
[YieldsOutput(typeof(StepOutcome))]
public sealed partial class HumanDecisionExecutor : Executor<HumanReviewResponse>
{
    private readonly ILogService _logService;

    public HumanDecisionExecutor(ILogService logService) : base("HumanDecision") => _logService = logService;

    public override async ValueTask HandleAsync(HumanReviewResponse resp, IWorkflowContext context, CancellationToken ct = default)
    {
        var job = resp.Job;

        switch (resp.Action)
        {
            case HumanReviewAction.Retry:
                _logService.AddLog("StepWorkflow", "人工指令: 重试当前步骤", "human");
                await context.SendMessageAsync(job with { RedirectNote = null }, ct);
                break;

            case HumanReviewAction.Redirect:
                _logService.AddLog("StepWorkflow", $"人工指令: 重定向 -> {resp.Note}", "human");
                await context.SendMessageAsync(job with { RedirectNote = resp.Note }, ct);
                break;

            case HumanReviewAction.Skip:
                // ★ 用 Skip 而不是 Ok：跳过是"没验成"，不是"验过了"。
                //   旧实现记成成功 → 步骤状态是 ✅ → 报告出现假绿（实测假绿率最高 75.6%）。
                await context.YieldOutputAsync(new StepOutcome(job.Item, job.Step, job.Provider,
                    StepResult.Skip($"[人工跳过] {resp.Note}")), ct);
                break;

            case HumanReviewAction.ForcePass:
                await context.YieldOutputAsync(new StepOutcome(job.Item, job.Step, job.Provider,
                    StepResult.Ok($"[人工确认通过] {resp.Note}", "human")), ct);
                break;

            case HumanReviewAction.Abort:
            default:
                await context.YieldOutputAsync(new StepOutcome(job.Item, job.Step, job.Provider,
                    StepResult.Fail($"人工中止: {resp.Note}", "human")), ct);
                break;
        }
    }
}

/// <summary>
/// 测试执行工作流工厂（对应样例 WorkflowFactory.BuildWorkflow）。
/// 图：ScriptRunner → ReviewGate ⇄ AiRepair（自愈环）
///                      ↘ HumanReviewPort → HumanDecision → ScriptRunner（人工环）
/// </summary>
public static class TestScriptWorkflow
{
    public static Microsoft.Agents.AI.Workflows.Workflow Build(
        Func<TestProvider, TestCaseStep, TestCaseItem, CancellationToken, Task<StepResult>> execOne,
        Func<TestProvider, TestCaseStep, TestCaseItem, CancellationToken, Task<StepResult>> aiRepair,
        ILogService logService)
    {
        var scriptRunner = new ScriptRunnerExecutor(execOne, logService);
        var reviewGate = new ReviewGateExecutor(logService);
        var aiRepairEx = new AiRepairExecutor(aiRepair, logService);
        var humanPort = HumanReviewPort.Create();
        var humanDecision = new HumanDecisionExecutor(logService);

        return new WorkflowBuilder(scriptRunner)
            .AddEdge(scriptRunner, reviewGate)
            .AddEdge(reviewGate, aiRepairEx)      // 失败且允许降级 → AI 自愈
            .AddEdge(aiRepairEx, reviewGate)      // 自愈结果回门复审（自愈环）
            .AddEdge(reviewGate, humanPort)       // 需人工 → 请求端口
            .AddEdge(humanPort, humanDecision)    // 人工回传 → 决定路由
            .AddEdge(humanDecision, scriptRunner) // 重试/重定向 → 回到执行器（人工环）
            .WithOutputFrom(reviewGate)
            .WithOutputFrom(humanDecision)
            .Build();
    }
}
