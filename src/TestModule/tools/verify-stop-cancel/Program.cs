using Agent.Middlewares;
using Agent.Providers;
using Agent.Workflow;
using Core.Models;
using Microsoft.Agents.AI.Workflows;
using Shared.Services;
using Core.Services;

// ════════════════════════════════════════════════════════════════
// verify-stop-cancel — STOP 取消链路验证（2026-10-16「点击停止无效」缺陷）
//
// 背景：TestRunView 点 STOP 后 _cts.Cancel() 到不了工作流图内执行器——
//   RunStepWorkflowAsync 调 InProcessExecution.RunStreamingAsync 时不传 token，
//   框架派生的执行器 ct 是死令牌 → AI 自愈循环/codegen 重试循环对取消免疫，
//   AI 一直调工具烧 token。
//
// 做法：搭真实 TestScriptWorkflow 图，注入假 aiRepair 委托（循环 Delay 观测 ct，
//   模拟"AI 一直在跑"），按 RunStepWorkflowAsync 的驱动模式跑三种形态：
//     CtOnly  RunStreamingAsync(ct)+WatchStreamAsync(ct)，无兜底
//             → 实测 1.15.0：观察流随 ct 结束，但执行器 ct 不取消（见下方结论）
//     Fixed   CtOnly + token.Register(CancelRunAsync) 双保险（产品定稿形态）
//             → 取消必须到达执行器（AI 循环真正断）
//     Legacy  全不传（旧缺陷形态）
//             → 取消到不了执行器（复现「点 STOP 无效、AI 空转烧 token」）
// 不依赖 LLM / SUT，全程 < 40s。
//
// 用法: dotnet run --project src/TestModule/tools/verify-stop-cancel
// 退出码: 0=取消链路健康（Fixed 生效且 Legacy 复现成功）  1=断言失败  2=环境错误
// ════════════════════════════════════════════════════════════════

// 重定向下 stdout 块缓冲会吞进度输出 → 强制自动刷新
var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
Console.SetOut(stdout);

static string Truncate(string? s, int n) => string.IsNullOrEmpty(s) ? "(空)" : s.Length <= n ? s : s[..n] + "…";
void Say(string msg) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {msg}");

int pass = 0, fail = 0;
void Check(bool ok, string name, string detail)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name} — {Truncate(detail, 200)}");
    if (ok) pass++; else fail++;
}

/// <summary>构造用例/步骤/Provider（步骤无 ToolName + 定位类失败文案 → 路由进 AI 自愈执行器）</summary>
static (TestCaseItem Item, TestCaseStep Step, TestProvider Provider) MakeJob()
{
    var step = new TestCaseStep
    {
        StepNumber = 1,
        StepAction = "点击一级菜单「数据查询」",
        ExpectedResult = "成功进入数据查询功能页面",
        AllowAiFallback = true,
    };
    var item = new TestCaseItem { Id = "STOP-CANCEL-01", Name = "停止取消链路验证" };
    item.TestCaseSteps.Add(step);
    var provider = new TestProvider { CurrentStep = step, TestCase = item };
    return (item, step, provider);
}

/// <summary>
/// 跑一轮图驱动。返回（执行器是否观测到取消, 观察流结束耗时ms, 是否抛出OCE, 是否错误事件, 是否硬超时）。
/// </summary>
async Task<(bool ObservedCancel, long ElapsedMs, bool ThrewOce, bool ErrorEvent, bool TimedOut)> DriveRunAsync(
    Mode mode, TimeSpan cancelAfter, TimeSpan hardTimeout)
{
    var (item, step, provider) = MakeJob();

    // 假 AI 自愈：循环 Delay 观测 ct——模拟"AI 一直在调用工具"的长循环
    var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var aiRepairEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    var workflow = TestScriptWorkflow.Build(
        // ★ 失败文案必须是「定位类」：2026-10-29 起自愈唯一判据是 ExecutionPolicy.CanSelfHeal
        //   （范围 + 失败性质 + 预算），不再看步骤上的 AllowAiFallback 历史标记。
        //   文案写「执行失败」会被判成断言类 → 根本不进自愈环 → 本 harness 取消不到东西。
        execOne: (p, s, i, ct) => Task.FromResult(StepResult.Fail("录制执行失败（测试注入）：未找到元素「一级菜单 数据查询」")),
        aiRepair: async (p, s, i, ct) =>
        {
            aiRepairEntered.TrySetResult();
            try
            {
                for (var n = 0; n < 600; n++)          // 最多 ~60s，远超取消点
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(100, ct);
                }
                return StepResult.Fail("循环走完仍未取消（不该发生）");
            }
            catch (OperationCanceledException)
            {
                observed.TrySetResult();                // 取消确实到达了执行器
                throw;
            }
        },
        LogService.Instance);

    using var cts = new CancellationTokenSource();
    await using StreamingRun run = mode == Mode.Legacy
        ? await InProcessExecution.RunStreamingAsync(workflow, new StepJob(item, step, provider))
        : await InProcessExecution.RunStreamingAsync(workflow, new StepJob(item, step, provider),
            cancellationToken: cts.Token);
    Say($"run 已创建（mode={mode}）");

    // Fixed 双保险：用户 token 取消即取消整个 run（框架对 RunStreamingAsync token →
    // 执行器 ct 的传播跨版本不稳，这是保证执行器循环真断的兜底）
    using var runCancelReg = mode == Mode.Fixed
        ? cts.Token.Register(static r => _ = ((StreamingRun)r!).CancelRunAsync(), run)
        : default;

    await run.TrySendMessageAsync(new TurnToken(emitEvents: true));

    // 进入执行器后 cancelAfter 触发取消（模拟用户点 STOP）
    _ = Task.Run(async () =>
    {
        await aiRepairEntered.Task;
        await Task.Delay(cancelAfter);
        Say("触发取消（模拟用户点击 STOP）");
        await cts.CancelAsync();
    });

    var sw = System.Diagnostics.Stopwatch.StartNew();
    bool threwOce = false, errorEvent = false, timedOut = false;
    using var hardCts = new CancellationTokenSource(hardTimeout);
    try
    {
        await foreach (var evt in (mode == Mode.Legacy
            ? run.WatchStreamAsync()
            : run.WatchStreamAsync(cancellationToken: cts.Token)).WithCancellation(hardCts.Token))
        {
            if (evt is WorkflowErrorEvent) errorEvent = true;
            if (evt is RequestInfoEvent reqEvt && reqEvt.Request.TryGetDataAs<HumanReviewRequest>(out _))
            {
                // 人工端口挂起等待响应：直接回 Abort，避免观察流无限期暂停
                await run.SendResponseAsync(reqEvt.Request.CreateResponse(
                    new HumanReviewResponse(new StepJob(item, step, provider), HumanReviewAction.Abort, "harness 自动中止")));
            }
        }
        Say("观察流结束");

        // 复刻产品 RunStepWorkflowAsync 的收尾：观察流结束后若 token 已取消 → 上抛 OCE
        // （ExecuteTestCaseItem 重置步骤状态后上抛 → ExecuteTestCase 记录「已停止」并复位 UI）
        if (mode != Mode.Legacy)
            cts.Token.ThrowIfCancellationRequested();
    }
    catch (OperationCanceledException) when (hardCts.IsCancellationRequested)
    {
        timedOut = true;
        Say($"观察流 {hardTimeout.TotalSeconds}s 硬超时（未自然结束）");
    }
    catch (OperationCanceledException)
    {
        threwOce = true;
        Say("观察流抛出 OperationCanceledException（可上抛收尾链）");
    }

    sw.Stop();

    // 传播宽限：框架对取消的执行器传播可能是 eventual（数 ms），给 2s 落地窗口
    var grace = Task.Delay(TimeSpan.FromSeconds(2));
    var finished = await Task.WhenAny(observed.Task, grace);
    bool observedCancel = observed.Task.IsCompletedSuccessfully;

    if (mode == Mode.Legacy && !observedCancel)
    {
        // 旧形态：观察流不会自己结束（run 还在死循环里跑）→ 强制取消收尾，模拟宿主行为。
        // ★ 必须在断言「未观测到取消」之后才做——CancelRunAsync 本身就会取消执行器 ct。
        await run.CancelRunAsync();
        try
        {
            await foreach (var _ in run.WatchStreamAsync()
                .WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token)) { }
        }
        catch { /* 收尾忽略 */ }
        Say("旧形态已强制 CancelRunAsync 收尾");
    }

    return (observedCancel, sw.ElapsedMilliseconds, threwOce, errorEvent, timedOut);
}

Say("── A. CtOnly（RunStreamingAsync token + WatchStreamAsync token，无兜底）──");
var ctOnly = await DriveRunAsync(Mode.CtOnly, TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(6));
Check(!ctOnly.ObservedCancel, "CtOnly 形态执行器收不到取消（记录框架语义，不作断言）",
    ctOnly.ObservedCancel
        ? "执行器观测到了取消（本版本框架 token 有传播）"
        : "执行器未观测到取消——证明 RunStreamingAsync token 不足以断执行器，需 CancelRunAsync 兜底");

Say("\n── B. Fixed（产品定稿：token.Register(CancelRunAsync) 双保险）──");
var fixed1 = await DriveRunAsync(Mode.Fixed, TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(8));
Check(fixed1.ObservedCancel, "取消到达 AI 自愈执行器",
    fixed1.ObservedCancel ? "执行器 ct 在取消后观测到 OperationCanceledException" : "执行器未观测到取消");
Check(!fixed1.TimedOut && fixed1.ElapsedMs < 5000, "观察流取消后及时结束",
    $"耗时 {fixed1.ElapsedMs}ms（阈值 5000ms，timedOut={fixed1.TimedOut}）");
Check(fixed1.ThrewOce || fixed1.ErrorEvent, "取消可被宿主收尾链感知",
    $"threwOCE={fixed1.ThrewOce} errorEvent={fixed1.ErrorEvent}（OCE 上抛或错误事件任一即可被 ExecuteTestCase 记录「已停止」）");

Say("\n── C. Legacy 反向验证（全不传 token，复现线上缺陷）──");
var legacy1 = await DriveRunAsync(Mode.Legacy, TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(4));
Check(!legacy1.ObservedCancel, "旧形态取消到不了执行器（缺陷复现）",
    legacy1.ObservedCancel
        ? "取消竟到达了执行器——与旧缺陷现象不符，需复查"
        : "宽限内执行器未观测到取消——正是「点 STOP 无效、AI 空转烧 token」的根因形态");

Console.WriteLine($"\n══════ 汇总: {pass} PASS / {fail} FAIL ══════");
Console.WriteLine(fail == 0
    ? "结论: STOP 取消链路健康——Fixed 形态取消可达图内执行器，旧形态缺陷已复现确认"
    : "结论: 取消链路存在断点，按 FAIL 项排查");
return fail == 0 ? 0 : 1;

enum Mode { CtOnly, Fixed, Legacy }
