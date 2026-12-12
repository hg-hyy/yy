using Agent.Workflow;
using Core.Enums;
using Core.Models;
using Microsoft.Agents.AI;
using Core.Services;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using System.Threading.Channels;

namespace Agent.Providers;

public class TestBridgeProvider : AIContextProvider
{
    public event Action? OnAbortRequested;

    /// <summary>
    /// 本进程里有没有人真正在执行（2026-11-22）。
    ///
    /// <para>判据是"有没有订阅中止请求"：<c>TestRunViewModel</c> 构造时会订阅，
    /// 独立宿主里没有任何订阅者 —— 那种情况下 <c>SendCommandAsync</c> 发出去没人接，
    /// 表现是"命令已下发但状态不动、最后超时"，看不出是架构问题。
    /// 所以工具层先用它判断要不要转发给桌面产品的执行后端。</para>
    /// </summary>
    public bool HasExecutor => OnAbortRequested is not null;

    // ✅ 新增:暴露当前等待人工决定的失败步骤信息,供 ChatAgent 感知
    public (int StepNumber, string StepAction, string Reason)? PendingHumanReview { get; private set; }
    public List<MenuItem> NavigationMenu { get; set; } = new();

    public string GetNavigationMap()
    {
        if (NavigationMenu == null || !NavigationMenu.Any())
            return "未获取到菜单";

        var sb = new StringBuilder();
        // 只取 ResourceType 为 "2" (页面) 的菜单给 AI 看,过滤掉目录
        var pages = NavigationMenu.Where(m => m.ResourceType == "2");
        foreach (var m in pages)
        {
            sb.AppendLine($"- {m.MenuNameAll}");
        }
        return sb.ToString();
    }
    public void IssueAbortAll(string reason = "")
    {
        LastCommand = new BridgeCommand
        {
            Type = BridgeCommandType.AbortAll,
            Payload = reason
        };
        OnAbortRequested?.Invoke();   // 通知所有订阅方
    }

    // ── 运行状态
    private bool _isExecutionRunning = false;
    public bool IsExecutionRunning
    {
        get => _isExecutionRunning;
        set
        {
            _isExecutionRunning = value;

            //  执行停止时清空当前步骤快照,避免 QueryCurrentStep() 返回过期数据
            if (!value)
            {
                CurrentStepSnapshot = null;
                SetWaiting(HumanGateKind.None);   // 停止时收起「放行」按钮（否则它会一直亮着）
            }

            //_logService.AddLog("AgentBridge", $@"测试引擎 {(value ? "正在运行" : "停止")}", "debug");
        }
    }

    // ── 模式切换 
    public event Action<bool>? OnModeChanged;

    private bool _stepByStepMode;
    public bool StepByStepMode
    {
        get => _stepByStepMode;
        set
        {
            if (_stepByStepMode == value) return;

            // ★★★ 2026-11-19：**无人值守时不接受"开步进"**。
            //   否则跑批途中有人（或模型）点了步进，下一步就停在门闩上等一个不会来的放行 ——
            //   表现是"定时任务跑到一半不动了"，且没有任何报错。
            if (value && _unattendedRun)
            {
                ReportStatus("本轮无人值守，步进放行不生效（没人放行会永久停住）；跑完后再开。");
                LogService.Instance.AddLog("Bridge",
                    "无人值守执行中收到「开步进」请求，已忽略", "warning");
                return;
            }

            _stepByStepMode = value;
            OnModeChanged?.Invoke(value);
        }
    }

    public void ReportModeChanged(bool stepByStep)
    {
        _stepByStepMode = stepByStep;
        OnModeChanged?.Invoke(stepByStep);
        ReportStatus(stepByStep
            ? "已切换为步进模式"
            : "已切换为自动模式");
    }

    // ── 本轮是否无人值守(2026-11-19) ──────────────────────────────────────
    //
    // 步进门和"失败转人工"必须用**同一个布尔**判断,否则会出现
    // "执行器说没人在场、桥接说要等人"⇒ 永久停在放行上(定时任务最常见的挂死形态).
    private bool _unattendedRun;

    /// <summary>本轮是否无人值守(由执行器按 <c>TestExecPolicy.Decide</c> 的结果写入).</summary>
    public bool UnattendedRun => _unattendedRun;

    /// <summary>
    /// 执行开始时由 VM 调用：把本轮"是否等人"的**最终判据**同步到桥接。
    /// <para>两边各算一次必然分叉（一个说有人、一个说没人 ⇒ 永久停在放行上），
    /// 所以步进开关也以此处为准：无人值守时强制落成 false，交互时按调用方的值来。</para>
    /// </summary>
    public void SetRunMode(bool unattended, bool stepByStep)
    {
        bool wasUnattended = _unattendedRun;
        _unattendedRun = unattended;

        bool effectiveStep = !unattended && stepByStep;

        if (_stepByStepMode != effectiveStep)
        {
            _stepByStepMode = effectiveStep;
            try { OnModeChanged?.Invoke(effectiveStep); } catch { }
        }

        if (unattended && stepByStep && !wasUnattended)
        {
            ReportStatus("⚠ 本轮无人值守：已临时忽略步进放行（没人放行会永久停住）。");
            LogService.Instance.AddLog("Bridge",
                "无人值守执行：步进放行本次不生效（避免无人应答时永久停住）", "warning");
        }
    }

    /// <summary>
    /// 执行中**必须挂载**的工具名(2026-11-19)。
    ///
    /// <para><b>为什么需要它</b>:工具按意图关键词动态挂载，"继续""放行"这种短语
    /// 命中不了「测试步进编排」组（词表里是"放行"+"步骤"、"继续"+"测试"这类组合词）。
    /// 实测日志：引擎停在步骤 1 等放行，而本轮挂载的 19 个工具里**根本没有
    /// <c>ProceedToNextStep</c>** ⇒ 用户说"继续"之后模型只能回一句话，引擎继续停着；
    /// 用户必须换一种说法再发一次，工具才被挂上。</para>
    ///
    /// <para>判据只依赖执行态，与用户措辞无关：只要引擎在跑，状态查询与放行工具就在手边。</para>
    /// </summary>
    public IReadOnlyCollection<string> RequiredToolNames
    {
        get
        {
            if (!IsExecutionRunning) return Array.Empty<string>();

            var names = new List<string> { "GetExecutionStatus" };

            // 有等待中的步骤 / 等待人工决策 / 步进模式 ⇒ 放行与干预工具必须可用
            if (StepByStepMode || CurrentStepSnapshot is not null || PendingHumanReview is not null)
            {
                names.AddRange(new[]
                {
                    "QueryCurrentTestStep", "ProceedToNextStep", "SkipCurrentStep", "RedirectCurrentStep",
                    "ForceStepPass", "AbortTestCase", "StopAllTests", "SetExecutionMode",
                    "PauseTestExecution", "ResumeTestExecution",
                });
            }

            return names;
        }
    }

    // ── 本轮执行的"结果通道"(2026-11-15)
    //
    // 旧状态只有 IsExecutionRunning 一个布尔:模型问"跑完没"只能得到"运行中/空闲",
    // 问"结果如何"则完全没有答案 —— 于是它要么反复轮询,要么编一个结论.
    // 这里由 TestRunViewModel 在开始/结束时推快照,工具侧只读.
    private readonly object _runGate = new();
    private readonly List<TaskCompletionSource<TestRunSummary>> _runWaiters = new();
    private DateTimeOffset? _runStartedAt;
    private int _runTotal;

    /// <summary>本轮已完成条数(每跑完一条由 VM 更新).</summary>
    private int _runCompleted;

    /// <summary>当前正在跑的用例名(由 VM 在每条用例开始时写入).</summary>
    private string? _currentItem;

    /// <summary>记录"正在跑哪条用例"(2026-11-19).没有它,模型只能知道"有测试在跑",不知道跑的是哪一条。</summary>
    public void SetCurrentItem(string? name)
    {
        lock (_runGate) _currentItem = name;
    }

    /// <summary>当前用例名;没在跑或没设置时为 null.</summary>
    public string? CurrentItem
    {
        get { lock (_runGate) return _currentItem; }
    }

    /// <summary>最近一次执行的结果快照;从没跑过为 null.</summary>
    public TestRunSummary? LastRun { get; private set; }

    /// <summary>本轮已经跑了多久;没有在跑为 null(供状态查询用).</summary>
    public TimeSpan? RunningFor
    {
        get { lock (_runGate) return _runStartedAt is { } t ? DateTimeOffset.Now - t : null; }
    }

    /// <summary>运行中的进度(已完成 / 总数);没在跑为 null.</summary>
    public (int Completed, int Total)? RunningProgress
    {
        get
        {
            lock (_runGate)
                return _runStartedAt is null ? null : (_runCompleted, _runTotal);
        }
    }

    /// <summary>执行开始时由 VM 调用(记开始时间与总数,供"还在跑"时描述).</summary>
    public void BeginRun(int total)
    {
        lock (_runGate)
        {
            _runStartedAt = DateTimeOffset.Now;
            _runTotal = total;
            _runCompleted = 0;
            _currentItem = null;
        }
    }

    /// <summary>
    /// 每跑完一条用例更新进度(2026-11-18).
    /// <para>只写数字,不唤醒等待者——等待者要的是"结束"这个事实,不是中间态.
    /// 用途是让"仍在运行"的返回带上 <c>已完成/总数</c>,模型据此判断该继续等还是该查日志.</para>
    /// </summary>
    public void UpdateProgress(int completed)
    {
        lock (_runGate)
        {
            if (_runStartedAt is null) return;   // 没在跑:忽略迟到的进度
            _runCompleted = Math.Max(0, completed);
        }
    }

    /// <summary>执行结束时由 VM 调用:存快照并唤醒所有等待者.</summary>
    public void CompleteRun(TestRunSummary summary)
    {
        TaskCompletionSource<TestRunSummary>[] waiters;
        lock (_runGate)
        {
            // VM 不必自己记开始时间:没填就用 BeginRun 记的那个
            if (summary.StartedAt == default)
                summary = summary with { StartedAt = _runStartedAt ?? DateTimeOffset.Now };

            LastRun = summary;
            _runStartedAt = null;
            _currentItem = null;
            waiters = _runWaiters.ToArray();
            _runWaiters.Clear();
        }

        foreach (var w in waiters) w.TrySetResult(summary);
    }

    /// <summary>
    /// 等本次执行结束(最多 <paramref name="timeout"/>).超时返回"仍在运行"的快照,
    /// **不抛异常**——调用方(工具)要把这个状态如实告诉模型.
    /// </summary>
    public async Task<TestRunSummary> WaitForRunAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        TaskCompletionSource<TestRunSummary> waiter;
        DateTimeOffset startedAt;
        int total;
        int completed;

        lock (_runGate)
        {
            // 已经跑完且没有新一轮在跑:直接给结果
            if (LastRun is { Running: false } done && _runStartedAt is null) return done;

            startedAt = _runStartedAt ?? DateTimeOffset.Now;
            total = _runTotal;
            completed = _runCompleted;
            waiter = new TaskCompletionSource<TestRunSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
            _runWaiters.Add(waiter);
        }

        var delay = Task.Delay(timeout, ct);
        var finished = await Task.WhenAny(waiter.Task, delay).ConfigureAwait(false);

        if (ReferenceEquals(finished, waiter.Task)) return await waiter.Task.ConfigureAwait(false);

        lock (_runGate) _runWaiters.Remove(waiter);
        return TestRunSummary.RunningSnapshot(startedAt, total, completed);
    }

    // ── 当前步骤快照 
    public StepSnapshot? CurrentStepSnapshot;
    public string? LastExecutionError { get; set; }

    //  新增公开清理方法,TestRunViewModel 每步完成后调用
    public void ClearCurrentStep()
    {
        CurrentStepSnapshot = null;
        LastExecutionError = null;
    }

    // ── 步进门控 TCS 
    private volatile TaskCompletionSource<BridgeCommand>? _stepGateTcs;

    /// <summary>门闩为什么在等（2026-11-19）：界面据此决定按钮文案与语义。</summary>
    public enum HumanGateKind
    {
        /// <summary>没在等。</summary>
        None,

        /// <summary>步进放行：这一步还没执行，等人点「放行」。</summary>
        StepClearance,

        /// <summary>失败决策：这一步已经失败，等人判断"重试 / 跳过 / 中止"。</summary>
        FailureDecision,
    }

    /// <summary>门闩开合变化（2026-11-19）：界面据此显示/收起「放行/重试/跳过/中止」。</summary>
    public event Action<HumanGateKind>? OnHumanGateChanged;

    /// <summary>
    /// 需要 Agent 接管一个阻塞（2026-11-19）。
    /// <para><b>为什么要有它</b>：功能测试阻塞时，过去只会"等人工面板"——
    /// 模型根本没被唤醒，自然谈不上"判断是定位类还是断言类"。
    /// 这里把阻塞当成一次**唤醒请求**抛给聊天侧，由 ChatPanel 起一轮。</para>
    /// </summary>
    public event Action<string>? OnAgentWakeRequested;

    /// <summary>当前门闩类型（NONE=没在等）。</summary>
    public HumanGateKind CurrentGate { get; private set; } = HumanGateKind.None;

    /// <summary>当前是否停在门闩上等人（界面按钮用）。</summary>
    public bool IsWaitingForHuman => CurrentGate != HumanGateKind.None;

    private void SetWaiting(HumanGateKind kind)
    {
        if (CurrentGate == kind) return;

        CurrentGate = kind;
        try { OnHumanGateChanged?.Invoke(kind); } catch { }
    }

    public async Task<BridgeDecision> WaitForClearanceAsync(
        TestCaseStep step, CancellationToken token)
    {

        // 无论何种模式,先检查中止命令(最高优先级)
        if (LastCommand?.Type == BridgeCommandType.AbortAll)
        {
            return new()
            {
                ShouldAbort = true,
                AbortReason = LastCommand.Payload ?? "聊天指令中止"
            };
        }

        // 更新当前步骤快照(聊天侧可查询)
        CurrentStepSnapshot = new StepSnapshot
        {
            StepNumber = step.StepNumber,
            StepAction = step.EditableStepAction ?? "",
            ExpectedResult = step.ExpectedResult ?? "",
            WaitingAt = DateTime.Now
        };

        // ── 步进模式:阻塞,等聊天 Agent 明确放行 
        // ★ 2026-11-19：加 `&& !_unattendedRun` 这一道是**兜底**：正常路径上
        //   SetRunMode / StepByStepMode setter 已经把"无人值守时的步进"关掉了，
        //   这里是最后一道（比如别人直接改字段/未来新增入口），宁可少等也不要永久停住。
        if (StepByStepMode && !_unattendedRun)
        {
            ReportStatus($"[步进确认] 准备执行步骤 {step.StepNumber}：{step.EditableStepAction}");
            LogService.Instance.AddLog("Bridge",
                $"等待用户确认步骤 {step.StepNumber}...", "notice");

            // ★ 2026-11-19：**抢跑要接住**。用户可能在门闩建立之前就点了「放行」
            //   （界面按钮在两步之间是亮着的，聊天指令也可能早到几百毫秒）。
            //   这类命令落在队列里，而步进分支只等 TCS —— 不先看一眼就等于丢了，
            //   表现是"我明明点了放行，它还是停着"。
            if (_commandChannel.Reader.TryRead(out var early) && early.Type != BridgeCommandType.Pause)
            {
                _lastCommand = early;
                LogService.Instance.AddLog("Bridge",
                    $"步骤 {step.StepNumber} 收到提前下发的指令（{early.Type}），直接生效", "notice");
                return BuildDecisionFromCommand(early);
            }

            _stepGateTcs = new TaskCompletionSource<BridgeCommand>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            SetWaiting(HumanGateKind.StepClearance);
            try
            {
                // ★ 2026-11-19：**不能一次 await 到底**。
                //   步进模式下没人放行时，旧实现会静默停住（不报错、不超时、不留痕），
                //   看起来就是"卡住了"。这里每 120 秒补一条状态，让聊天面板和日志都留痕，
                //   用户至少知道"它在等第 3 步放行"，而不是猜程序死了。
                var gate = _stepGateTcs.Task;
                var startedAt = DateTime.Now;
                while (true)
                {
                    var reminder = Task.Delay(TimeSpan.FromSeconds(120), token);
                    var done = await Task.WhenAny(gate, reminder);

                    if (ReferenceEquals(done, gate))
                    {
                        var gateCmd = await gate;
                        _stepGateTcs = null;
                        return BuildDecisionFromCommand(gateCmd);
                    }

                    token.ThrowIfCancellationRequested();

                    ReportStatus($"[步进确认] 仍在等待放行：步骤 {step.StepNumber}"
                                 + $"（已等 {(DateTime.Now - startedAt).TotalSeconds:F0} 秒）。"
                                 + "点「放行」或回复「放行」才会继续。");
                }
            }
            catch (TimeoutException)
            {
                ReportStatus("步进模式等待超时，请尽快下发指令。");
                throw;
            }
            finally
            {
                // 无论放行/取消/异常都要收起界面上的按钮，否则它会一直亮着
                SetWaiting(HumanGateKind.None);
            }
        }
        else if (StepByStepMode && _unattendedRun)
        {
            // 说清楚"为什么这次不等" —— 否则用户会以为步进被悄悄吃了
            ReportStatus($"[步进确认] 本轮无人值守：步骤 {step.StepNumber} 不等待放行，直接执行。");
        }

        // ── 普通模式:推送状态,消费队列中已有的命令 
        ReportStatus(
            $"步骤 {step.StepNumber} 就绪: {step.EditableStepAction}\n" +
            $"预期: {(step.HasExpectedResult ? step.ExpectedResult : "（未声明，仅校验操作能完成）")}\n" +
            $"回复 [执行] 继续，或直接下发指令修改此步骤。");

        return await ConsumeCommandsAsync(token);
    }

    // ── 命令发送 
    public async Task SendCommandAsync(BridgeCommand cmd)
    {
        _lastCommand = cmd;

        // ★★★ 2026-11-19：**门闩正在等 ⇒ 命令交给它，不再入队。**
        //   旧实现两边都做：门闩被放行了，同一条 Resume 还留在命令队列里。
        //   下一条用例第一次进 `ConsumeCommandsAsync` 时会读到它 —— 效果是
        //   "上一步的放行把下一步也放行了"，步进等于被偷跑一步（现场极难复现）。
        if (_stepGateTcs is { } gate && gate.TrySetResult(cmd)) return;

        await _commandChannel.Writer.WriteAsync(cmd);
    }

    public async Task<string> ProceedToNextStep(
        [Description("可选备注，会注入测试 Agent 上下文")] string? note = null)
    {
        if (!string.IsNullOrEmpty(note))
            _injectedContexts.Enqueue(note);

        var cmd = new BridgeCommand { Type = BridgeCommandType.Resume, Payload = note };
        await SendCommandAsync(cmd);
        return "已放行，测试 Agent 开始执行该步骤。";
    }

    public string QueryCurrentStep()
    {
        var snap = CurrentStepSnapshot;
        if (snap == null) return "当前没有等待中的测试步骤。";

        return $"测试 Agent 正在等待步骤 {snap.StepNumber}:\n" +
               $"- 操作: {snap.StepAction}\n" +
               $"- 预期: {(Core.Models.TestCase.HasMeaningfulExpectation(snap.ExpectedResult) ? snap.ExpectedResult : "（未声明，仅校验操作能完成）")}\n" +
               $"- 等待时长: {(DateTime.Now - snap.WaitingAt).TotalSeconds:F0}s";
    }

    private static BridgeDecision BuildDecisionFromCommand(BridgeCommand cmd) =>
        cmd.Type switch
        {
            BridgeCommandType.SkipStep => new() { ShouldSkip = true, SkipReason = cmd.Payload ?? "" },
            BridgeCommandType.RedirectStep => new() { ShouldRedirect = true, RedirectPayload = cmd.Payload ?? "" },
            BridgeCommandType.AbortCase => new() { ShouldAbort = true, AbortReason = cmd.Payload ?? "聊天指令中止" },
            // 步进模式下 AbortAll 现在可以正确生成决策
            BridgeCommandType.AbortAll => new() { ShouldAbortAll = true, AbortReason = cmd.Payload ?? "全部终止" },
            _ => new()   // Resume / InjectContext → 正常执行
        };


    /// <summary>等人工决定的时限（默认 300s）。超时**判失败**，不再"静默跳过"。</summary>
    public static TimeSpan HumanDecisionTimeout { get; set; } = TimeSpan.FromSeconds(300);

    /// <summary>
    /// 阻塞等待 ChatAgent 下发针对当前失败步骤的处理指令.
    /// 与 WaitForClearanceAsync 不同:这里无论是否步进模式,都必须等到明确指令.
    ///
    /// <para><b>2026-11-19 的三处变化</b>:</para>
    /// <list type="number">
    /// <item>**唤醒 Agent**（<see cref="OnAgentWakeRequested"/>）：阻塞不再只是"等人点"。
    ///   过去模型根本没被叫醒，于是"判断这是定位类还是断言类"这件事无人可做 ——
    ///   用户看到的就是"卡住了，AI 一句话都没有"。</item>
    /// <item>**有界**：超过 <see cref="HumanDecisionTimeout"/> 判失败并留痕。
    ///   旧实现由界面倒计时 300s 后自动"放弃"=**跳过**，报告里会出现一条没人认领的"跳过"。</item>
    /// <item>**状态可见**：门闩类型对外暴露（<see cref="CurrentGate"/>），界面据此把按钮写成
    ///   「重试（我已处理）」而不是笼统的「放行」。</item>
    /// </list>
    /// </summary>
    public async Task<(HumanReviewAction Action, string? Note)> RequestHumanDecisionAsync(
        TestCaseStep step, string reason, CancellationToken token)
    {

        PendingHumanReview = (step.StepNumber, step.EditableStepAction ?? "", reason);
        CurrentStepSnapshot = new StepSnapshot
        {
            StepNumber = step.StepNumber,
            StepAction = step.EditableStepAction ?? "",
            ExpectedResult = step.ExpectedResult ?? "",
            WaitingAt = DateTime.Now
        };

        ReportStatus(
            $"❗ 步骤 {step.StepNumber} 执行失败：{reason}\n" +
            $"你可以：重试（我已手动处理） / 跳过 / 中止；也可以直接在聊天里让我判断怎么处理。");

        LogService.Instance.AddLog("Bridge", $"等待人工指令处理步骤 {step.StepNumber} 的失败: {reason}", "human");

        // ★ 唤醒 Agent：把"阻塞"当成一次需要它判断的事件抛给聊天侧。
        WakeAgentForBlock(step, reason);

        _stepGateTcs = new TaskCompletionSource<BridgeCommand>(TaskCreationOptions.RunContinuationsAsynchronously);

        // ★ 2026-11-19：用户可能在失败面板出现之前就点了「放行/重试」（界面按钮在两步之间是亮的），
        //   或聊天指令早到几百毫秒。这类命令落在队列里，若不被接住就等于丢了。
        if (_commandChannel.Reader.TryRead(out var early) && early.Type != BridgeCommandType.Pause)
            _stepGateTcs.TrySetResult(early);

        SetWaiting(HumanGateKind.FailureDecision);

        // 超时用**独立的 CTS**：不能把调用方的 token 取消与"我们自己不等了"混成一个信号，
        // 否则分不清"用户点了停止"（要抛）与"没人来"（按判失败收尾）。
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        waitCts.CancelAfter(HumanDecisionTimeout);

        try
        {
            var gate = _stepGateTcs.Task;
            var startedAt = DateTime.Now;

            while (true)
            {
                var reminder = Task.Delay(TimeSpan.FromSeconds(120), waitCts.Token);
                var done = await Task.WhenAny(gate, reminder);

                if (ReferenceEquals(done, gate))
                {
                    var cmd = await gate;
                    var action = cmd.Type switch
                    {
                        BridgeCommandType.SkipStep => HumanReviewAction.Skip,
                        BridgeCommandType.RedirectStep => HumanReviewAction.Redirect,
                        BridgeCommandType.ForcePass => HumanReviewAction.ForcePass,
                        BridgeCommandType.AbortCase or BridgeCommandType.AbortAll => HumanReviewAction.Abort,
                        _ => HumanReviewAction.Retry, // Resume 视为"重试/我已手动处理"
                    };
                    return (action, cmd.Payload);
                }

                if (waitCts.IsCancellationRequested)
                {
                    // 用户按了停止：照常抛，由执行链收尾成"被中止"
                    token.ThrowIfCancellationRequested();
                    break;   // 我们自己的超时
                }

                ReportStatus($"[人工决策] 步骤 {step.StepNumber} 仍在等你决定（已等 {(DateTime.Now - startedAt).TotalSeconds:F0} 秒）："
                             + "重试（我已手动处理） / 跳过 / 中止");
            }

            // ── 超时：判失败，**不是跳过** ──────────────────────────────
            ReportStatus($"[人工决策] 步骤 {step.StepNumber} 等了 {HumanDecisionTimeout.TotalSeconds:F0} 秒无人处理 → 判失败，继续下一条。");
            LogService.Instance.AddLog("Bridge",
                $"步骤 {step.StepNumber} 人工决策超时（{HumanDecisionTimeout.TotalSeconds:F0}s 无人处理），判失败",
                "warning");

            return (HumanReviewAction.Abort,
                $"等待人工 {HumanDecisionTimeout.TotalSeconds:F0} 秒无人处理：判失败（不是跳过）");
        }
        finally
        {
            // 取消/异常/超时都必须清理,避免残留 PendingHumanReview 误导 ChatAgent
            _stepGateTcs = null;
            PendingHumanReview = null;
            SetWaiting(HumanGateKind.None);
        }
    }

    /// <summary>
    /// 把一次阻塞抛给聊天侧（谁订阅谁起一轮）。没有订阅者（无 UI 宿主）时什么都不做 ——
    /// 无人值守/定时任务本就不该指望有人来处理，那种情况由策略直接判红。
    /// </summary>
    private void WakeAgentForBlock(TestCaseStep step, string reason)
    {
        try
        {
            // 只有交互模式才唤醒：无人值守时唤醒了也没人看，还白烧一轮 token
            if (_unattendedRun) return;
            if (OnAgentWakeRequested is null) return;

            string expected = Core.Models.TestCase.HasMeaningfulExpectation(step.ExpectedResult)
                ? step.ExpectedResult
                : "（未声明）";

            string prompt =
                $"[测试阻塞] 功能测试停在步骤 {step.StepNumber}，请判断类型并接管：\n"
                + $"- 步骤动作：{step.EditableStepAction}\n"
                + $"- 预期结果：{expected}\n"
                + $"- 失败原因：{reason}\n"
                + "- 请按顺序判断：\n"
                + "  1) **定位类**（元素没找到/超时/iframe 层错）→ 用 Playwright 工具重新定位并完成该步，"
                + "然后调用 ProceedToNextStep 让执行链重试验证；\n"
                + "  2) **断言/业务类**（结果不符）→ 不要自愈（自愈断言=篡改结论），向用户说明"
                + "「期望 vs 实际」并给出选项：重试 / 跳过 / 中止；\n"
                + "  3) **环境类**（登录失效/5xx/菜单未获取/模型不可用）→ 说明原因，建议停止整批，不要继续跑。\n"
                + "- 用户在功能测试页也能直接点按钮（重试/跳过/中止），不需要等你。\n"
                + "- 不要重复发起整套用例；判断完给一句话结论。";

            OnAgentWakeRequested(prompt);
            LogService.Instance.AddLog("Bridge", $"已唤醒 Agent 处理步骤 {step.StepNumber} 的阻塞", "ai");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Bridge", $"唤醒 Agent 失败（不影响等人处理）: {ex.Message}", "warning");
        }
    }


    // ── 命令通道 
    private readonly Channel<BridgeCommand> _commandChannel =
        Channel.CreateBounded<BridgeCommand>(
            new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropOldest });

    // ── 最后一条命令 
    private BridgeCommand? _lastCommand;

    // 返回类型改为可空 BridgeCommand?(原为非空,与字段类型不符)
    public BridgeCommand? LastCommand
    {
        get => _lastCommand;
        set
        {
            if (_lastCommand == value) return;
            _lastCommand = value;
        }
    }

    // ── 暂停控制 
    private volatile TaskCompletionSource<bool>? _pauseTcs;
    private readonly SemaphoreSlim _pauseLock = new(1, 1);

    // ── 注入上下文队列 
    private readonly ConcurrentQueue<string> _injectedContexts = new();

    // ── 状态反馈事件 
    public event Action<string>? OnStatusUpdate;

    // ── 暂停 / 恢复 / 跳过 / 重定向 
    public async Task IssuePauseAsync()
    {
        await _pauseLock.WaitAsync();
        try
        {
            if (_pauseTcs == null || _pauseTcs.Task.IsCompleted)
                _pauseTcs = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
        }
        finally { _pauseLock.Release(); }

        await SendCommandAsync(new BridgeCommand { Type = BridgeCommandType.Pause });
    }

    public async Task IssueResumeAsync()
    {
        _pauseTcs?.TrySetResult(true);
        await SendCommandAsync(new BridgeCommand { Type = BridgeCommandType.Resume });
    }

    public async Task IssueSkipStepAsync(string reason = "") =>
        await SendCommandAsync(new BridgeCommand
        {
            Type = BridgeCommandType.SkipStep,
            Payload = reason
        });

    public async Task IssueRedirectStepAsync(string newInstruction) =>
        await SendCommandAsync(new BridgeCommand
        {
            Type = BridgeCommandType.RedirectStep,
            Payload = newInstruction
        });

    public async Task InjectContextAsync(string context)
    {
        _injectedContexts.Enqueue(context);
        await SendCommandAsync(new BridgeCommand
        {
            Type = BridgeCommandType.InjectContext,
            Payload = context
        });
    }

    public async Task IssueModifyPlanAsync(string planJson) =>
        await SendCommandAsync(new BridgeCommand
        {
            Type = BridgeCommandType.ModifyPlan,
            Payload = planJson
        });

    public async Task<BridgeDecision> ConsumeCommandsAsync(CancellationToken token)
    {
        var decision = new BridgeDecision();

        while (_commandChannel.Reader.TryRead(out var cmd))
        {
            _lastCommand = cmd;

            switch (cmd.Type)
            {
                case BridgeCommandType.SkipStep:
                    decision.ShouldSkip = true;
                    decision.SkipReason = cmd.Payload ?? "聊天指令跳过";
                    break;

                case BridgeCommandType.RedirectStep:
                    decision.ShouldRedirect = true;
                    decision.RedirectPayload = cmd.Payload ?? "";
                    break;

                case BridgeCommandType.AbortCase:
                    decision.ShouldAbort = true;
                    decision.AbortReason = cmd.Payload ?? "聊天指令中止";
                    break;

                // AbortAll 原来被静默丢弃,现在正确设置 ShouldAbortAll
                case BridgeCommandType.AbortAll:
                    decision.ShouldAbortAll = true;
                    decision.AbortReason = cmd.Payload ?? "全部终止";
                    break;

                case BridgeCommandType.ModifyPlan:
                    decision.HasPlanUpdate = true;
                    decision.PlanUpdateJson = cmd.Payload ?? "";
                    break;

                case BridgeCommandType.InjectContext:
                    // 已入队,ProvideAIContextAsync 会读取
                    break;
            }

            // AbortAll/AbortCase 不需要继续消费后续命令,立即返回
            if (decision.ShouldAbortAll || decision.ShouldAbort)
                return decision;
        }

        // ── 暂停处理(阻塞直到 Resume)
        await _pauseLock.WaitAsync(token);
        var tcs = _pauseTcs;
        _pauseLock.Release();

        if (tcs != null && !tcs.Task.IsCompleted)
        {
            ReportStatus("⏸ 执行已暂停，等待指令继续...");
            await tcs.Task.WaitAsync(token);
            ReportStatus("▶ 继续执行");
        }

        return decision;
    }

    public void ReportStatus(string message) =>
        OnStatusUpdate?.Invoke(message);

    /// <summary>
    /// 把"引擎此刻在做什么、为什么停着、该调哪个工具"写进每轮上下文（2026-11-19）。
    /// <para>只在 <see cref="ProvideAIContextAsync"/> 里调用；数据全部来自本类已有状态，
    /// 不额外依赖 UI —— 无界面宿主（无人值守）里同样成立。</para>
    /// </summary>
    private void AppendEngineState(StringBuilder sb)
    {
        var snap = CurrentStepSnapshot;
        var runningFor = RunningFor;
        var progress = RunningProgress;

        if (!IsExecutionRunning)
        {
            sb.AppendLine("- 模式：" + (StepByStepMode ? "步进" : "自动"));
            sb.AppendLine("- 说明：当前没有功能测试在跑。要发起执行用 RunSelectedTestCases"
                          + "（**名称留空 = 全部用例集连续跑完**；也可写多个名字，逗号分隔）。");
            return;
        }

        sb.AppendLine("- 模式：" + (StepByStepMode
            ? "步进（每步执行前等你放行）"
            : "自动（连续执行，失败按策略判红或等人工）"));

        var item = CurrentItem;
        if (!string.IsNullOrWhiteSpace(item))
            sb.AppendLine($"- 正在跑：「{item}」");

        if (runningFor is { } t)
        {
            sb.AppendLine($"- 已运行：{t.TotalSeconds:F0} 秒"
                          + (progress is { Total: > 0 } p ? $"，进度 {p.Completed}/{p.Total}" : ""));
        }

        if (snap is not null)
        {
            string expected = Core.Models.TestCase.HasMeaningfulExpectation(snap.ExpectedResult)
                ? snap.ExpectedResult
                : "（未声明，仅校验操作能完成）";
            sb.AppendLine($"- 当前步骤：第 {snap.StepNumber} 步 {snap.StepAction}"
                          + $"｜预期：{expected}"
                          + $"｜已等待 {(DateTime.Now - snap.WaitingAt).TotalSeconds:F0} 秒");
        }

        if (StepByStepMode && snap is not null)
        {
            // 阻塞态必须**显式点名工具**：只说"运行中"，模型会答"好的，正在执行"然后什么都不做，
            // 而引擎其实一直停在同一个断点上 —— 用户看到的就是"步进模式没反应"。
            sb.AppendLine();
            sb.AppendLine("## ⏸ 步进模式：引擎停在这一步，等你放行（这是当前唯一该做的事）");
            sb.AppendLine("- 看这一步的细节：QueryCurrentTestStep");
            sb.AppendLine("- 放行：ProceedToNextStep（可带一句 note 给测试 Agent）");
            sb.AppendLine("- 跳过：SkipCurrentStep(reason)");
            sb.AppendLine("- 换做法：RedirectCurrentStep(newInstruction)");
            sb.AppendLine("- 中止这一条：AbortTestCase(reason)；全部停止：StopAllTests(reason)");
            sb.AppendLine("- **不要**只回复「好的，继续」而不调用工具：不调工具它就真的停着不动。");
        }
        else
        {
            sb.AppendLine("- 提示：测试正在跑，**不要重复调用 RunSelectedTestCases**；"
                          + "要结果用 GetExecutionStatus（跑完会带失败明细：哪条、第几步、期望/实际）。");
        }
    }

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var sb = new StringBuilder();

        // ✅ 新增:待决策提示,放在最显眼位置
        if (PendingHumanReview is { } pending)
        {
            sb.AppendLine("## ⚠️ 测试执行等待人工决策（最高优先级）");
            sb.AppendLine($"- 失败步骤: {pending.StepNumber} - {pending.StepAction}");
            sb.AppendLine($"- 失败原因: {pending.Reason}");
            sb.AppendLine("- 请根据用户指示调用以下工具之一处理：ProceedToNextStep(重试) / " +
                           "RedirectCurrentStep(重定向) / SkipCurrentStep(跳过) / " +
                           "ForceStepPass(强制通过) / AbortTestCase(中止)");
            sb.AppendLine();
        }

        // 1. 注入探测到的菜单地图(这是关键!)
        if (NavigationMenu != null && NavigationMenu.Any())
        {
            sb.AppendLine("## 当前系统导航菜单");
            sb.AppendLine("你可以直接使用 `quick_navigate` 跳转到以下任何菜单，系统会自动处理 Iframe 切换：");
            foreach (var m in NavigationMenu)
            {
                sb.AppendLine($"- {m.MenuNameAll}");
            }
            sb.AppendLine("【强制规则】：操作上述功能必须使用 `quick_navigate`。");
            sb.AppendLine();
        }


        sb.AppendLine($"[引擎状态]: {(IsExecutionRunning ? "运行中" : "空闲")}");

        // ── 引擎状态块（2026-11-19）────────────────────────────────────────
        // ★ 为什么必须写全：过去只有一行"[引擎状态]: 运行中"。
        //   于是"用户点了步进模式，引擎在第 2 步等你放行"这件事，模型完全看不见 ——
        //   它既不知道该问 QueryCurrentTestStep，也不知道"放行"是当前唯一该做的事，
        //   只能回一句"测试正在运行中"然后等用户再催。这就是"步进链路断开"的体感来源。
        //   判据优先级：等放行/等决策（阻塞态）> 正在跑 > 空闲。
        AppendEngineState(sb);
        sb.AppendLine();

        bool hasContent = false;

        // 最后一条有意义的命令
        if (_lastCommand != null &&
            _lastCommand.Type != BridgeCommandType.None &&
            _lastCommand.Type != BridgeCommandType.Pause &&
            _lastCommand.Type != BridgeCommandType.Resume)
        {
            sb.AppendLine("## 指挥官最新指令");
            sb.AppendLine($"- 指令类型: {_lastCommand.Type}");
            if (!string.IsNullOrEmpty(_lastCommand.Payload))
                sb.AppendLine($"- 指令内容: {_lastCommand.Payload}");
            sb.AppendLine("- 请严格遵守此指令执行当前步骤。");
            sb.AppendLine();
            hasContent = true;
        }

        // 用 TryDequeue 消费队列,而非 ToArray(只读取不消费)
        var contexts = new List<string>();
        while (_injectedContexts.TryDequeue(out var testProvider))
            contexts.Add(testProvider);

        if (contexts.Count > 0)
        {
            sb.AppendLine("## 聊天上下文");
            foreach (var c in contexts)
                sb.AppendLine($"- {c}");
            sb.AppendLine();
            hasContent = true;
        }

        //if (!hasContent)
        //    return ValueTask.FromResult(new AIContext
        //    {
        //        Instructions = sb.ToString(),
        //        Messages =
        //        [
        //            new MEAI.ChatMessage(
        //                ChatRole.System,
        //                $"引擎状态: {(IsExecutionRunning ? "运行中" : "空闲")}.")
        //        ]
        //    });

        return ValueTask.FromResult(new AIContext { Instructions = sb.ToString() });
    }
}
