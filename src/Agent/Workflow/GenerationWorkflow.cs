using Core.Services;
using Core.Interfaces;
using Core.Models;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Newtonsoft.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Agent.Workflow;

/// <summary>
/// 通用生成请求.GenerateService 里每一种"AI 产出文档"的任务(测试方案 / 思维导图 /
/// 用例 / 冒烟 / 场景 / 接口 / 脚本 / 报告 / 流程)都通过它进入同一条工作流:
/// 生成 → AI 审计 → 评分闸门 →(不达标自动打回)→ 可选人工端口 → 输出.
///
/// ★ 与旧的 GenerateService.RunWorkflow 相比的三点差异:
///   1) TaskType / 提示词 / 阈值 / 是否人工审核全部参数化,不再写死 PLAN;
///   2) 新增 <see cref="Validate"/>:JSON 类任务(用例/场景/接口)在评分之前先做结构校验,
///      解析失败直接按 0 分打回,避免"评分很高但 JSON 根本解析不了"的假通过;
///   3) 携带 <see cref="CancellationToken"/>,后台任务可以真正取消(AI 调用与审计都可中断).
/// </summary>
public sealed class GenerationRequest
{
    /// <summary>任务类型标识(PLAN / MINDMAP / CASE / SMOKE / SCENARIO / API / SCRIPT / REPORT / FLOW).</summary>
    public string TaskType { get; init; } = "PLAN";

    /// <summary>给用户看的任务名,用于日志与审计提示词.</summary>
    public string Title { get; init; } = "测试文档";

    /// <summary>生成用提示词(已把所有占位符替换完的成品提示词).</summary>
    public string Prompt { get; init; } = string.Empty;

    /// <summary>审计时用于比对的原始需求摘要;留空则用 <see cref="Prompt"/>.</summary>
    public string RequirementBrief { get; init; } = string.Empty;

    /// <summary>额外的审计关注点(例如 JSON 结构要求),拼接进审计提示词.</summary>
    public string AuditFocus { get; init; } = string.Empty;

    /// <summary>是否进入人工审核端口.后台任务建议 false(不能弹模态框).</summary>
    public bool RequireHumanApproval { get; init; }

    /// <summary>通过分数线.</summary>
    public int PassScore { get; init; } = 80;

    /// <summary>自动打回的最大次数(含首次生成).</summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>结构校验:返回 null 表示通过,返回文本表示不通过的原因(按 0 分打回).</summary>
    public Func<string, string?>? Validate { get; init; }

    /// <summary>取消令牌.构造请求时就把调用方的 token 塞进来,执行器内部即可响应取消.</summary>
    public CancellationToken CancellationToken { get; init; } = CancellationToken.None;
}

/// <summary>
/// workflow 的**可序列化输入**（2026-11-29，checkpoint）。
///
/// <para><b>为什么要单独抽一个类型</b>：MAF 的 checkpoint 会把"排队中的消息"一起序列化，
/// 而 <see cref="GenerationRequest"/> 带两个不可序列化的成员——<see cref="GenerationRequest.Validate"/>
/// （delegate）和 <see cref="GenerationRequest.CancellationToken"/>（含等待句柄）。
/// 直接拿它当输入 ⇒ 一开 checkpoint 就抛序列化异常，或者更糟：delegate 被静默丢弃，
/// 恢复后"结构校验"悄悄失效（JSON 类任务会假通过）。</para>
///
/// <para>delegate 与 token 都只在**本次运行**有意义，本来就不该跨进程传递：
/// 它们由 <see cref="GenerationWorkflowRunner"/> 注入 executor 或在运行期取，不进消息体。</para>
/// </summary>
public sealed record GenerationInput
{
    public string TaskType { get; init; } = "PLAN";
    public string Title { get; init; } = "测试文档";
    public string Prompt { get; init; } = string.Empty;
    public string RequirementBrief { get; init; } = string.Empty;
    public string AuditFocus { get; init; } = string.Empty;
    public bool RequireHumanApproval { get; init; }
    public int PassScore { get; init; } = 80;
    public int MaxAttempts { get; init; } = 3;

    public static GenerationInput From(GenerationRequest request) => new()
    {
        TaskType = request.TaskType,
        Title = request.Title,
        Prompt = request.Prompt,
        RequirementBrief = request.RequirementBrief,
        AuditFocus = request.AuditFocus,
        RequireHumanApproval = request.RequireHumanApproval,
        PassScore = request.PassScore,
        MaxAttempts = request.MaxAttempts,
    };
}

/// <summary>
/// ① 生成执行器.处理两种输入:初始 <see cref="GenerationInput"/>,以及被打回时的
/// <see cref="HumanDecision"/>(带上一版上下文与反馈意见).
/// 具体的 AI 调用由宿主注入委托,执行器本身不持有 Agent —— 便于单测与替换模型.
/// </summary>
[SendsMessage(typeof(TestPackage))]
internal sealed partial class GenerationDraftExecutor : Executor
{
    private readonly Func<GenerationRequest, string?, CancellationToken, Task<string>> _generate;
    private readonly ILogService _log;

    /// <summary>本次运行的请求.打回重生成时靠它还原原始提示词(不能拿 Requirement 顶替,
    /// 那是给审计看的摘要,不含模板/文档全文).</summary>
    private GenerationRequest? _request;

    /// <summary>
    /// 本次运行的完整请求（含 delegate / token），由 runner 在 <c>Build</c> 时注入。
    ///
    /// <para>消息体里只有 <see cref="GenerationInput"/>（可序列化）；两次生成之间需要的
    /// "完整请求"走这个字段。checkpoint 恢复时 runner 会重建图并重新注入，所以它不需要入盘。</para>
    /// </summary>
    public GenerationRequest? RuntimeRequest { get; init; }

    public GenerationDraftExecutor(
        Func<GenerationRequest, string?, CancellationToken, Task<string>> generate,
        ILogService log) : base("Generator")
    {
        _generate = generate;
        _log = log;
    }

    [MessageHandler]
    public async ValueTask<TestPackage> HandleAsync(GenerationInput input, IWorkflowContext context)
    {
        // 运行期注入优先；恢复场景（没有注入）用可序列化字段重建——只缺委托与 token，
        // 而它们不影响"生成什么"。
        var request = RuntimeRequest ?? new GenerationRequest
        {
            TaskType = input.TaskType,
            Title = input.Title,
            Prompt = input.Prompt,
            RequirementBrief = input.RequirementBrief,
            AuditFocus = input.AuditFocus,
            RequireHumanApproval = input.RequireHumanApproval,
            PassScore = input.PassScore,
            MaxAttempts = input.MaxAttempts,
        };
        _request = request;

        _log.AddLog("GenerationWorkflow", $"[{request.Title}] 第 1 次生成开始", "info");

        var content = await _generate(request, null, request.CancellationToken);

        return new TestPackage
        {
            TaskType = request.TaskType,
            Content = content,
            Requirement = string.IsNullOrWhiteSpace(request.RequirementBrief) ? request.Prompt : request.RequirementBrief,
            AttemptCount = 1,
        };
    }

    [MessageHandler]
    public async ValueTask<TestPackage> HandleAsync(HumanDecision decision, IWorkflowContext context)
    {
        // 打回时必须还原上下文:需求,尝试次数,上一版内容都在 PriorPackage 里
        var pkg = decision.PriorPackage ?? new TestPackage();
        var request = _request ?? new GenerationRequest();

        _log.AddLog("GenerationWorkflow",
            $"[{request.Title}] 第 {pkg.AttemptCount} 次打回后重新生成：{Shorten(decision.Feedback)}", "warning");

        // 打回反馈要能"看见"上一版,否则 AI 只能盲改
        var feedback = $"{decision.Feedback}\n\n【上一版内容】\n{Shorten(pkg.Content, 6000)}";

        var content = await _generate(request, feedback, request.CancellationToken);

        pkg.Content = content;
        pkg.AttemptCount++;
        pkg.Version++;

        return pkg;
    }

    private static string Shorten(string? text, int max = 400)
        => string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";
}

/// <summary>
/// ② AI 审计执行器.审计只产出评分与建议,绝不改写内容(改写会让 JSON 类任务直接崩).
/// 审计模型调用失败时降级为 0 分 + 明确建议,而不是抛异常打断整条工作流.
/// </summary>
[SendsMessage(typeof(TestPackage))]
internal sealed partial class GenerationAuditExecutor : Executor<TestPackage, TestPackage>
{
    private readonly Func<TestPackage, CancellationToken, Task<AIReviewResult>> _audit;
    private readonly ILogService _log;

    public GenerationAuditExecutor(
        Func<TestPackage, CancellationToken, Task<AIReviewResult>> audit,
        ILogService log) : base("Auditor")
    {
        _audit = audit;
        _log = log;
    }

    public override async ValueTask<TestPackage> HandleAsync(TestPackage package, IWorkflowContext context, CancellationToken ct = default)
    {
        try
        {
            package.AuditReport = await _audit(package, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.AddLog("GenerationWorkflow", $"审计失败，按 0 分处理：{ex.Message}", "error");
            package.AuditReport = new AIReviewResult { Passed = false, Score = "0", Suggestions = "审计模型调用失败：" + ex.Message };
        }

        return package;
    }
}

/// <summary>
/// ③ 评分闸门.三条出路:
///    达标 → 人工端口(需要人工时)或直接输出;
///    不达标且未超次数 → 自动打回生成器;
///    不达标但次数用尽 → 强制输出(附警告,绝不无限循环).
/// </summary>
[SendsMessage(typeof(TestPackage))]
[SendsMessage(typeof(HumanDecision))]
[YieldsOutput(typeof(string))]
internal sealed partial class GenerationGateExecutor : Executor<TestPackage>
{
    private readonly bool _requireHumanApproval;
    private readonly int _passScore;
    private readonly int _maxAttempts;
    private readonly Func<string, string?>? _validate;
    private readonly ILogService _log;

    public GenerationGateExecutor(bool requireHumanApproval, int passScore, int maxAttempts,
        Func<string, string?>? validate, ILogService log)
        : base("GateKeeper")
    {
        _requireHumanApproval = requireHumanApproval;
        _passScore = passScore;
        _maxAttempts = maxAttempts;
        _validate = validate;
        _log = log;
    }

    public override async ValueTask HandleAsync(TestPackage package, IWorkflowContext context, CancellationToken ct = default)
    {
        double score = ParseScore(package.AuditReport?.Score);

        // 结构校验失败(例如 JSON 解析不了)一律视为 0 分,避免"高分假通过"
        var structuralError = _validate?.Invoke(package.Content ?? string.Empty);
        if (!string.IsNullOrEmpty(structuralError)) score = 0;

        bool passed = score >= _passScore && string.IsNullOrEmpty(structuralError);

        if (passed || package.AttemptCount >= _maxAttempts)
        {
            if (!passed)
            {
                _log.AddLog("GenerationWorkflow",
                    $"已自动重试 {package.AttemptCount} 次仍未达标（{score} 分），放行并告警", "warning");
            }
            else
            {
                _log.AddLog("GenerationWorkflow", $"审计通过（{score} 分）", "success");
            }

            if (_requireHumanApproval)
                await context.SendMessageAsync(package, ct);      // → 人工端口
            else
                await context.YieldOutputAsync(package.Content, ct);  // → 直接输出内容(不是 Package 对象)
            return;
        }

        _log.AddLog("GenerationWorkflow",
            $"第 {package.AttemptCount} 次生成质量不佳（{score} 分），自动打回重写", "step");

        // ★ 计数只在一处自增:打回后由生成器(GenerationDraftExecutor)自增.
        //   这里再 ++ 会与生成器重复计数 → MaxAttempts 提前用尽,实际只生成 MaxAttempts-1 次.
        var feedback = !string.IsNullOrEmpty(structuralError)
            ? $"[结构校验失败] {structuralError}\n[审计建议] {package.AuditReport?.Suggestions}"
            : $"[系统第 {package.AttemptCount} 次打回] 评分 {score}，意见：{package.AuditReport?.Suggestions}";

        await context.SendMessageAsync(new HumanDecision
        {
            Approved = false,
            Feedback = feedback,
            PriorPackage = package,
        }, ct);
    }

    private static double ParseScore(string? score)
    {
        if (string.IsNullOrWhiteSpace(score)) return 0;
        var match = Regex.Match(score, @"\d+(\.\d+)?");
        return match.Success && double.TryParse(match.Value, out var v) ? v : 0;
    }
}

/// <summary>
/// ④ 人工端口:把待审内容以 RequestInfoEvent 抛给外部(UI),外部回传 HumanReviewResult 后继续.
/// </summary>
public static class GenerationReviewPort
{
    public static RequestPort<TestPackage, HumanReviewResult> Create()
        => RequestPort.Create<TestPackage, HumanReviewResult>("Human_Gateway");
}

/// <summary>
/// ⑤ 人工决策路由:通过 → 输出内容;不通过 → 带反馈回生成器.
/// </summary>
[SendsMessage(typeof(HumanDecision))]
[YieldsOutput(typeof(string))]
internal sealed partial class GenerationDecisionExecutor : Executor<HumanReviewResult>
{
    private readonly ILogService _log;

    public GenerationDecisionExecutor(ILogService log) : base("Decision_Node") => _log = log;

    public override async ValueTask HandleAsync(HumanReviewResult result, IWorkflowContext context, CancellationToken ct = default)
    {
        if (result.Decision?.Approved == true)
        {
            _log.AddLog("GenerationWorkflow", "人工审核通过，输出最终内容", "success");
            await context.YieldOutputAsync(result.Package.Content, ct);
            return;
        }

        _log.AddLog("GenerationWorkflow", $"人工打回：{result.Decision?.Feedback}", "warning");

        // 关键:把 Package 塞回 Decision,生成器才能拿到需求与尝试次数
        result.Decision ??= new HumanDecision();
        result.Decision.PriorPackage = result.Package;

        await context.SendMessageAsync(result.Decision, ct);
    }
}

/// <summary>
/// 生成工作流运行器.把"建图 + 跑流 + 处理人工请求 + 收集输出"封在一处,
/// GenerateService 只需要提供三个小委托(生成 / 审计 / 审批),不再各写一套图.
/// </summary>
public sealed class GenerationWorkflowRunner
{
    private readonly Func<GenerationRequest, string?, CancellationToken, Task<string>> _generate;
    private readonly Func<TestPackage, CancellationToken, Task<AIReviewResult>> _audit;
    private readonly Func<TestPackage, CancellationToken, Task<HumanDecision>>? _approve;
    private readonly ILogService _log;

    public GenerationWorkflowRunner(
        Func<GenerationRequest, string?, CancellationToken, Task<string>> generate,
        Func<TestPackage, CancellationToken, Task<AIReviewResult>> audit,
        ILogService log,
        Func<TestPackage, CancellationToken, Task<HumanDecision>>? approve = null)
    {
        _generate = generate;
        _audit = audit;
        _log = log;
        _approve = approve;
    }

    /// <param name="checkpointSessionId">
    /// 非空时启用 checkpoint（落到 <see cref="CheckpointDirectory"/>）。**同一 id 的多次运行共用一个
    /// scope**，所以恢复时传同一个 id 即可。传空＝完全保持旧行为（零 IO）。
    /// </param>
    public async Task<GenerationResult> RunAsync(GenerationRequest request, string? checkpointSessionId = null)
    {
        var ct = request.CancellationToken;

        try
        {
            var workflow = Build(request);

            // ★ 2026-11-29(checkpoint)：输入必须是可序列化的 GenerationInput。
            //   GenerationRequest 带 delegate / CancellationToken，进 checkpoint 会序列化失败，
            //   或被静默丢弃（`Validate` 丢了 ⇒ JSON 类任务"结构校验"悄悄失效、假通过）。
            var input = GenerationInput.From(request);

            if (string.IsNullOrWhiteSpace(checkpointSessionId))
            {
                // 旧路径：不落 checkpoint，行为与历史逐字一致（零 IO、零文件）
                await using var plain = await InProcessExecution.RunStreamingAsync(
                    workflow, input, cancellationToken: ct);
                await plain.TrySendMessageAsync(new TurnToken(emitEvents: true));
                return await PumpAsync(plain, request, ct, checkpointSessionId: null);
            }

            var manager = CreateCheckpointManager();

            // 先记账再跑：真被 kill 时，"有哪些任务没跑完"只能靠这条记录
            WorkflowCheckpointJournal.Save(EntryOf(request, checkpointSessionId), _log);

            await using var run = await InProcessExecution.RunStreamingAsync(
                workflow, input, manager, checkpointSessionId, cancellationToken: ct);
            await run.TrySendMessageAsync(new TurnToken(emitEvents: true));

            _log.AddLog("GenerationWorkflow", $"[{request.Title}] checkpoint 已启用（{checkpointSessionId}）", "info");
            var result = await PumpAsync(run, request, ct, checkpointSessionId);

            // 结局落账：Completed 才清；失败/取消保留 3 天便于事后查原因
            WorkflowCheckpointJournal.UpdateStatus(checkpointSessionId,
                result.IsSuccess ? WorkflowCheckpointEntry.StatusCompleted : WorkflowCheckpointEntry.StatusFailed, _log);

            result.CheckpointSessionId = checkpointSessionId;
            return result;
        }
        catch (OperationCanceledException)
        {
            _log.AddLog("GenerationWorkflow", $"[{request.Title}] 已取消", "warning");
            return new GenerationResult { IsSuccess = false, Message = "生成已取消" };
        }
        catch (Exception ex)
        {
            _log.AddLog("GenerationWorkflow", $"[{request.Title}] 工作流崩溃：{ex}", "error");
            return new GenerationResult { IsSuccess = false, Message = ex.Message };
        }
    }

    /// <summary>
    /// 从检查点恢复（进程被杀 / 重启后继续，**包括挂着的人工审批**）。
    ///
    /// <para>用同一个 <paramref name="checkpointSessionId"/> 取最新检查点。恢复后 pending 的
    /// <c>RequestInfoEvent</c> 会重新抛出来——这是"审批不因重启而丢失"的唯一机制，
    /// 所以这边的事件处理必须与 <see cref="RunAsync"/> 完全一致（共用 <see cref="PumpAsync"/>）。</para>
    /// </summary>
    public async Task<GenerationResult> ResumeAsync(GenerationRequest request, string checkpointSessionId)
    {
        var ct = request.CancellationToken;

        try
        {
            if (string.IsNullOrWhiteSpace(checkpointSessionId))
                return new GenerationResult { IsSuccess = false, Message = "未提供检查点会话 id" };

            var manager = CreateCheckpointManager();
            var info = await manager.GetLatestCheckpointAsync(checkpointSessionId, ct);
            if (info is null)
            {
                _log.AddLog("GenerationWorkflow", $"[{request.Title}] 找不到可恢复的检查点（{checkpointSessionId}）", "warning");
                return new GenerationResult { IsSuccess = false, Message = "找不到可恢复的检查点" };
            }

            var workflow = Build(request);

            // ★★★ 2026-12-04（P2-14）：恢复前先比对图拓扑指纹。
            //   checkpoint 里存的是"旧图上的执行位置"，代码升级改了节点/边之后，
            //   同一个 checkpointId 指到的是另一个节点 —— 硬恢复出来的任务行为诡异且无提示。
            //   这里 fail-closed：拓扑不一致就不恢复，让用户重新发起（重新生成比错误恢复便宜）。
            var entry = WorkflowCheckpointJournal.Load(checkpointSessionId);
            var expectedSignature = Signature(request.RequireHumanApproval);
            if (entry?.GraphSignature is { Length: > 0 } savedSignature
                && !string.Equals(savedSignature, expectedSignature, StringComparison.Ordinal))
            {
                _log.AddLog("GenerationWorkflow",
                    $"[{request.Title}] 检查点的图拓扑与当前版本不一致（{savedSignature} → {expectedSignature}），"
                    + "已放弃恢复（旧检查点记的是旧图上的执行位置，硬恢复会跑到错误的节点）。请重新发起生成。",
                    "warning");
                return new GenerationResult
                {
                    IsSuccess = false,
                    Message = "工作流拓扑已变更，检查点不可恢复；请重新发起生成。",
                };
            }
            if (entry is { GraphSignature: null })
            {
                // 旧记录（本字段引入之前写的）：允许恢复，但要留痕，避免"看起来校验过"
                _log.AddLog("GenerationWorkflow",
                    $"[{request.Title}] 旧检查点无拓扑指纹，按兼容处理（本次恢复后补写）", "info");
            }

            // 恢复也是一次"承接下来跑"：先把账本回到 running，避免"恢复中再被杀"时状态停在旧值
            entry ??= EntryOf(request, checkpointSessionId);
            entry.Status = WorkflowCheckpointEntry.StatusRunning;
            entry.GraphSignature = expectedSignature;   // 旧记录补齐，后续恢复才有得比
            WorkflowCheckpointJournal.Save(entry, _log);

            await using var run = await InProcessExecution.ResumeStreamingAsync(
                workflow, info, manager, cancellationToken: ct);

            _log.AddLog("GenerationWorkflow", $"[{request.Title}] 从检查点恢复（{info.CheckpointId}）", "info");
            var result = await PumpAsync(run, request, ct, checkpointSessionId);

            WorkflowCheckpointJournal.UpdateStatus(checkpointSessionId,
                result.IsSuccess ? WorkflowCheckpointEntry.StatusCompleted : WorkflowCheckpointEntry.StatusFailed, _log);

            result.CheckpointSessionId = checkpointSessionId;
            return result;
        }
        catch (OperationCanceledException)
        {
            _log.AddLog("GenerationWorkflow", $"[{request.Title}] 恢复已取消", "warning");
            return new GenerationResult { IsSuccess = false, Message = "生成已取消" };
        }
        catch (Exception ex)
        {
            _log.AddLog("GenerationWorkflow", $"[{request.Title}] 恢复失败：{ex}", "error");
            return new GenerationResult { IsSuccess = false, Message = ex.Message };
        }
    }

    /// <summary>
    /// 把一次请求映射成账本条目。
    ///
    /// <para>delegate / CancellationToken **不落盘**；只额外记一个 <c>HadValidator</c> 事实，
    /// 让恢复方知道"这次任务原本有结构校验，现在没有了"。</para>
    /// </summary>
    private static WorkflowCheckpointEntry EntryOf(GenerationRequest request, string sessionId) => new()
    {
        SessionId = sessionId,
        TaskType = request.TaskType,
        Title = request.Title,
        Prompt = request.Prompt,
        RequirementBrief = request.RequirementBrief,
        AuditFocus = request.AuditFocus,
        RequireHumanApproval = request.RequireHumanApproval,
        PassScore = request.PassScore,
        MaxAttempts = request.MaxAttempts,
        HadValidator = request.Validate is not null,
        Status = WorkflowCheckpointEntry.StatusRunning,
        GraphSignature = Signature(request.RequireHumanApproval),
    };

    /// <summary>
    /// ★★★ 2026-12-04（P2-14）：图拓扑版本号。
    ///
    /// <para><b>改 <see cref="Build"/> 里的节点或边时必须 +1</b> —— 这是恢复安全的前提。
    /// 旧 checkpoint 记的是旧图上的执行位置，拓扑一变，同一个 checkpointId 指到的就是别的节点。</para>
    /// </summary>
    public const int GraphVersion = 2;

    /// <summary>
    /// 图拓扑指纹（节点 + 边 + 版本号）。恢复前比对；不匹配就**不恢复**，让用户重新发起。
    ///
    /// <para><b>为什么手写而不是从 Workflow 对象反射</b>：MAF 的 <c>Workflow</c> 不暴露边清单，
    /// 而且"拓扑"里真正决定兼容性的就是 <see cref="Build"/> 里那几行 —— 写在这里，
    /// 改图的人一定看得见（与 <see cref="Build"/> 相邻），比反射可靠。</para>
    /// </summary>
    public static string Signature(bool withHumanReview)
    {
        var topology = withHumanReview
            ? "generator>auditor>gate>generator;gate>port>decision>generator"
            : "generator>auditor>gate>generator";
        var raw = $"v{GraphVersion}|{topology}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..12];
    }

    /// <summary>checkpoint 落盘目录（跟随 <c>--data-root</c>）。</summary>
    public static string CheckpointDirectory =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "workflow-checkpoints");

    /// <summary>
    /// 按目录路径缓存的 manager（**必须复用，不能每次 new**）。
    ///
    /// <para>★ 2026-11-29 实测：<c>FileSystemJsonCheckpointStore</c> 会对目录**独占加锁**，
    /// 同进程再建第二个实例直接抛 "The store at ... is already in use by another process"。
    /// 也就是说"每次运行都 new 一个 manager"在产品里表现为：**第二个 workflow 一启动就失败**，
    /// 而且报错信息指向"另一个进程"，极难联想到是自己。</para>
    ///
    /// <para>按路径分区保证：同一数据根只有一个 store；测试/多数据根各自独立。</para>
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CheckpointManager> ManagerCache
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 建（或取）checkpoint 管理器（文件系统 JSON store）。
    ///
    /// <para><b>必须传自定义 JsonSerializerOptions</b>：MAF 文档明确 "must be provided if using
    /// custom types in messages or state"——我们的消息全是自定义 DTO，不传就会在写检查点时炸。</para>
    /// </summary>
    public static CheckpointManager CreateCheckpointManager()
    {
        var dirPath = Path.GetFullPath(CheckpointDirectory);
        return ManagerCache.GetOrAdd(dirPath, path =>
        {
            var dir = new DirectoryInfo(path);
            dir.Create();
            return CheckpointManager.CreateJson(new FileSystemJsonCheckpointStore(dir), CheckpointJsonOptions);
        });
    }

    /// <summary>
    /// 测试用：清空 manager 缓存。
    ///
    /// <para>注意 <see cref="CheckpointManager"/> **不是 <see cref="IDisposable"/>**，
    /// 目录锁会持有到进程结束——所以清空之后**不要**再用同一路径新开 store（会撞锁）。
    /// 这个方法只用于"测试结束、换数据根"的场景。</para>
    /// </summary>
    public static void ResetCheckpointManagersForTests() => ManagerCache.Clear();

    /// <summary>checkpoint 的 JSON 配置：大小写不敏感 + 允许字段（DTO 是 public 属性，默认即可）。</summary>
    private static readonly System.Text.Json.JsonSerializerOptions CheckpointJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    /// <summary>事件泵：Run / Resume 共用，保证两条路径的事件语义完全一致。</summary>
    private async Task<GenerationResult> PumpAsync(Microsoft.Agents.AI.Workflows.StreamingRun run,
        GenerationRequest request, CancellationToken ct, string? checkpointSessionId)
    {
        await foreach (var evt in run.WatchStreamAsync(ct))
        {
                switch (evt)
                {
                    case ExecutorCompletedEvent completed when completed.ExecutorId == "Auditor":
                        if (completed.Data is TestPackage audited)
                        {
                            _log.AddLog("GenerationWorkflow",
                                $"AI 预审完成，评分：{audited.AuditReport?.Score}，建议：{audited.AuditReport?.Suggestions}", "ai");
                        }
                        break;

                    case RequestInfoEvent reqEvt:
                        if (reqEvt.Request.TryGetDataAs<TestPackage>(out var pkg))
                        {
                            // ★ 落"等审批"状态：进程如果在这个窗口被 kill，重启后
                            //   ListResumable 才能把这条任务捞出来（这是 pending approval 持久化的另一半）。
                            if (!string.IsNullOrWhiteSpace(checkpointSessionId))
                                WorkflowCheckpointJournal.UpdateStatus(checkpointSessionId,
                                    WorkflowCheckpointEntry.StatusWaitingApproval, _log);

                            // ★ 2026-11-18:没有审核通道 = 自动放行,但**必须标来源**.
                            //   不标的话它与"人点了通过"完全同形,下游只能当已评审.
                            var decision = _approve is null
                                ? new HumanDecision
                                {
                                    Approved = true,
                                    ApprovalSource = PlanApprovalPolicy.SourceToString(ApprovalSource.Auto),
                                    Feedback = "无人工审核通道，自动通过",
                                }
                                : await _approve(pkg, ct);

                            var response = reqEvt.Request.CreateResponse(new HumanReviewResult
                            {
                                Package = pkg,
                                Decision = decision,
                            });
                            await run.SendResponseAsync(response);
                        }
                        break;

                    case WorkflowErrorEvent error:
                        _log.AddLog("GenerationWorkflow", $"工作流异常：{error.Exception?.Message}", "error");
                        return new GenerationResult
                        {
                            IsSuccess = false,
                            Message = error.Exception?.Message ?? "工作流执行异常",
                        };

                    case WorkflowOutputEvent output:
                        var content = output.Data?.ToString() ?? string.Empty;
                        return new GenerationResult
                        {
                            IsSuccess = !string.IsNullOrWhiteSpace(content),
                            Message = content,
                            Summary = $"经 AI 审计工作流产出（{request.Title}）",
                        };
                }
            }

            _log.AddLog("GenerationWorkflow", $"[{request.Title}] 工作流未产出结果", "warning");
            return new GenerationResult { IsSuccess = false, Message = "工作流未产出结果" };
    }

    private Microsoft.Agents.AI.Workflows.Workflow Build(GenerationRequest request)
    {
        // ★ 注入完整请求（含 delegate / token）：消息体里只有可序列化的 GenerationInput，
        //   "这次运行用哪个生成委托"走这个字段，不入盘；恢复时本方法会重建图并重新注入。
        var generator = new GenerationDraftExecutor(_generate, _log) { RuntimeRequest = request };
        var auditor = new GenerationAuditExecutor(_audit, _log);
        var gate = new GenerationGateExecutor(request.RequireHumanApproval, request.PassScore,
            request.MaxAttempts, request.Validate, _log);

        var builder = new WorkflowBuilder(generator)
            .AddEdge(generator, auditor)      // 生成 → 审计
            .AddEdge(auditor, gate)           // 审计 → 闸门
            .AddEdge(gate, generator);        // 不达标 → 打回生成(自愈环)

        if (request.RequireHumanApproval)
        {
            var port = GenerationReviewPort.Create();
            var decision = new GenerationDecisionExecutor(_log);

            builder = builder
                .AddEdge(gate, port)          // 达标 → 人工端口
                .AddEdge(port, decision)      // 人工回传 → 决策
                .AddEdge(decision, generator) // 打回 → 重新生成(人工环)
                .WithOutputFrom(decision);
        }
        else
        {
            builder = builder.WithOutputFrom(gate);
        }

        return builder.Build();
    }
}
