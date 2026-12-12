using Core.Services;
using Agent.Middlewares;
using Agent.Services;
using Core.Events;
using Core.Models;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Microsoft.Extensions.AI;
using Prism.Events;

namespace Agent.Tools;

/// <summary>
/// 主 Agent 的委派入口:把"一个子 Agent"包成"一个工具".
///
/// <para>这是工具委派路线的核心取舍——控制权始终在主 Agent 手里:
/// 它调 <see cref="RunSubAgent"/>,子 Agent 跑完把结果当工具返回值交回来,用户看到的仍是一条对话.
/// 框架的 Handoff/GroupChat 会把发言权交出去,会话归属与审批署名都得重做,v1 不碰.</para>
///
/// <para>远端 Agent 已经是同构的先例:<c>A2AService.GetTools()</c> 把一个 A2A Agent 包成 AIFunction,
/// 这里只是本地版.</para>
/// </summary>
public sealed class SubAgentTools
{
    /// <summary>
    /// 连败提示阈值:同一次装配里某个 key 连续失败到这个数字,就不再教它"可以重派",
    /// 而是明确要求转述给用户.模型拿到一条失败结果后的默认动作是原样再派一次,
    /// 而一次委派动辄几分钟超时 —— 不设闸的话一句"跑一下登录用例"能连烧十几分钟还没结论.
    /// 只做提示,不做硬拒绝:真拒绝会把用户锁死(偶发一次网络失败就再也派不动这个 Agent,
    /// 而这轮装配不会再重建),失败该由用户决定,不该由计数器决定.
    /// </summary>
    private const int EscalateAfterFailures = 2;

    private readonly AgentRegistry _registry;
    private readonly SubAgentHost _host;

    /// <summary>
    /// 数据服务（2026-12-11）：只为拿 <c>WorkspaceRoot</c> 做派发前后快照比对。
    /// <para>可选注入 —— 测试与 verify-subagent 工具不传就不比对，不影响派发本身。</para>
    /// </summary>
    private readonly Core.Interfaces.IStorageService? _storage;

    /// <summary>
    /// 本次装配内各 key 的连续失败次数(成功即清零;取消不计).
    /// <para>★★★ P2:必须并发安全.v1 的异步委派靠 UI SynchronizationContext 把续体串在
    /// UI 线程上,用普通 Dictionary 恰好没出事;P2 起 <c>StartSubAgent</c> 走 Task.Run,
    /// 不同 key 的委派可能同时进 <see cref="FailureNote"/> —— 并发写 Dictionary 会
    /// 损坏内部桶甚至抛异常,把"连败提示"变成随机的委派失败.</para>
    /// </summary>
    private readonly ConcurrentDictionary<string, int> _consecutiveFailures =
        new(StringComparer.OrdinalIgnoreCase);

    public SubAgentTools(
        AgentRegistry registry,
        SubAgentHost host,
        Core.Interfaces.IStorageService? storage = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _storage = storage;
    }

    /// <summary>导出为可挂到 Agent 的函数集合.</summary>
    public IEnumerable<AIFunction> AsFunctions()
    {
        yield return AIFunctionFactory.Create(ListSubAgents);
        yield return AIFunctionFactory.Create(RunSubAgent);
        yield return AIFunctionFactory.Create(StartSubAgent);
        yield return AIFunctionFactory.Create(CheckSubAgent);
        yield return AIFunctionFactory.Create(CancelSubAgent);
        yield return AIFunctionFactory.Create(NoteDelegation);
        yield return AIFunctionFactory.Create(DelegationReport);
    }

    [Description("给一次已结束的派发补记失败原因与契约缺口（复核子代理回复后再填）。"
        + "cause 选填：brief=契约没写清 / env=环境问题 / capability=能力不够 / right_stop=该停。"
        + "gap 选填：scope=范围不清 / undecided=该现场自决却没说 / fact=事实没给全 / external=依赖外部 / conflict=与仓库现状冲突。"
        + "两者至少填一个；只补记，不改原始派发记录。")]
    public string NoteDelegation(
        [Description("RunSubAgent/StartSubAgent 返回的任务号；可从 DelegationReport 看最近任务")] string taskId,
        [Description("失败原因分类，见方法说明；没有就留空")] string? cause = null,
        [Description("契约缺口分类，见方法说明；没有就留空")] string? gap = null)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return "taskId 不能为空。";
        if (cause is null && gap is null) return "cause 和 gap 至少填一个。";

        DelegationLedger.Shared.Note(
            taskId.Trim(),
            cause?.Trim().ToLowerInvariant(),
            gap?.Trim().ToLowerInvariant());
        return $"已补记 [{taskId}]：cause={cause ?? "-"} / gap={gap ?? "-"}。";
    }

    [Description("查派发台账：通过率、按子代理与原因的分布、最近明细。"
        + "想回答「契约质量有没有变好」「哪个子代理最不靠谱」时调用。"
        + "注意通过率不含取消/超时 —— 那不是质量问题。")]
    public string DelegationReport(
        [Description("可选：只看最近 N 天；留空看全部")] int? days = null,
        [Description("可选：列最近几条明细，默认 10")] int take = 10)
    {
        var stats = DelegationLedger.Shared.Stats(
            days is > 0 ? DateTimeOffset.Now.AddDays(-days.Value) : null);

        var sb = new StringBuilder();
        sb.AppendLine($"派发 {stats.Total} 次：pass {stats.Pass} / fail {stats.Fail} / unknown {stats.Unknown}；"
            + $"通过率 {stats.PassRate:P0}，平均 {stats.AvgSeconds:F1}s。");

        if (stats.ByChild.Count > 0)
            sb.AppendLine("按子 Agent：" + string.Join("、", stats.ByChild.OrderByDescending(kv => kv.Value)
                .Select(kv => $"{kv.Key} {kv.Value}")));
        if (stats.ByCause.Count > 0)
            sb.AppendLine("失败原因：" + string.Join("、", stats.ByCause.OrderByDescending(kv => kv.Value)
                .Select(kv => $"{kv.Key} {kv.Value}")));

        var recent = DelegationLedger.Shared.Read(Math.Clamp(take, 1, 50));
        if (recent.Count > 0)
        {
            sb.AppendLine("最近记录（新的在后）：");
            foreach (var r in recent)
                sb.AppendLine($"- [{r.Verdict}] {r.ChildName} {r.Seconds:F1}s"
                    + (r.Cause is null ? "" : $" · {r.Cause}")
                    + (string.IsNullOrEmpty(r.Preview) ? "" : $" · {Trim(r.Preview, 60)}"));
        }
        return sb.ToString().TrimEnd();
    }

    private static string Trim(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    /// <summary>
    /// 记账用的完整题面：先脱敏再截断（2026-12-11）。
    /// <para>顺序有意义：先脱敏可确保截断不会把一个 PII 占位符切两半；
    /// 截断放在后面则限制落盘体积。抽成内部纯函数便于单测，也避免把 Middlewares 依赖
    /// 散进记账逻辑。</para>
    /// </summary>
    internal static string BuildBrief(string task)
        => Trim(PiiRedactor.Redact(task), DelegationRecord.MaxBriefChars);

    [Description("列出可委派的子 Agent（key、职责、可用工具、shell 归属）。派活前先确认对方有没有你要求的工具，别把干不了的活派出去。")]
    public string ListSubAgents()
    {
        var catalog = _registry.CatalogForPrompt(_host.DeniedKeys);
        if (string.IsNullOrWhiteSpace(catalog)) return _registry.DescribeAvailable();

        var sb = new StringBuilder(catalog);
        if (_host.Depth + 1 >= SubAgentHost.MaxDelegationDepth)
            sb.Append("\n（委派深度已接近上限，本轮再往下派出的子 Agent 不能再派。）");

        var issues = _registry.LoadIssues;
        if (issues.Count > 0)
            sb.Append("\n\n定义加载提示：\n- ").Append(string.Join("\n- ", issues));
        return sb.ToString();
    }

    [Description("把一个完整、自包含的任务派给指定子 Agent，等它做完把结果交回来（同步，会一直阻塞到对方结束）。"
        + "task 里要写清目标、输入、验收标准，以及需要它先读共享工作区的哪几个槽位。"
        + "长任务（生成方案/用例/报告、出图、整套回归）优先用 StartSubAgent：同步委派期间主 Agent 被占住，用户问不了进度。"
        + "★ 返回值若以 [stopReason: error][isError: true] 开头，表示子级失败（isError=true）："
        + "这不是任务事实，不要引用其中的结论，也不要抛异常或原样无限重派；按文本里的处置建议继续，必要时如实转述给用户。")]
    public async Task<string> RunSubAgent(
        [Description("子 Agent 的 key 或别名，如 test-executor")] string agentKey,
        [Description("交给它的任务全文（自包含，对方看不到本对话历史）。"
            + "建议分小节写：【硬不变量】已核实、不可质疑的事实与验收命令；"
            + "【待核假设】你没亲手验证、需要它先只读确认的；"
            + "【现场自决】编号/命名/文件位置，让它按仓库现状定。简单任务不必分。")] string task,
        [Description("可选：必要的背景/约束/文件路径。没有就留空")] string? context = null,
        CancellationToken cancellationToken = default)
    {
        var gateError = ValidateDelegation(agentKey, task, out var descriptor);
        if (gateError != null) return SubAgentResultContract.FormatError(gateError);

        var prompt = BuildPrompt(task, context!);
        var snapshot = _host.StartTask(descriptor!.Key, descriptor.Name, Preview(task), descriptor.MaxTurns);

        // ★★★ 2026-11-16(四次深挖):同步委派也要可取消.
        //   旧实现只在异步路径登记取消句柄 ⇒ 同步委派的任务快照存在,却永远是
        //   "没有可用的取消句柄"——CancelSubAgent 与"停止按钮"的全局取消都覆盖不到它.
        //   挂一个 linked CTS:主链取消照常传播,CancelSubAgent 也能单独停掉这一次委派.
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _host.RegisterCancel(snapshot.Id, linkedCts);

        // ★ 2026-12-11：派发前后比对工作区 + 记派发台账。
        //   同步派发才有清晰的前后边界（异步在后台跑，完成边界要等 CheckSubAgent，
        //   挂到任务状态机里才知道，留待以后）。
        //   工具白名单是软约束 —— 子代理照样可能通过 RunShellCommand/脚本改文件，
        //   这里把事实摆出来，而不是等用户某天发现文件变了。
        var before = WorkspaceProbe.Capture(_storage?.WorkspaceRoot);
        try
        {
            var result = await ExecuteDelegationAsync(descriptor, prompt, linkedCts.Token, snapshot);

            var change = WorkspaceProbe.Diff(before, WorkspaceProbe.Capture(_storage?.WorkspaceRoot));
            RecordDelegation(descriptor, snapshot, change, task);
            return AppendWorkspaceChange(result, descriptor, change);
        }
        finally
        {
            // 执行体在所有结束路径都会 FinishTask(顺带摘句柄),这里兜底防挂留
            _host.ForgetCancel(snapshot.Id);
        }
    }

    [Description("异步委派：立刻返回 taskId，不阻塞主 Agent。之后用 CheckSubAgent 查进度、取结果。"
        + "适合要跑几分钟的活（生成方案/报告、出图、整套回归）：派完可以先回应用户、安排其它事，"
        + "等 CheckSubAgent 显示已完成再下结论。同一个子 Agent 的多件活会自动排队（实例复用）。")]
    public string StartSubAgent(
        [Description("子 Agent 的 key 或别名，如 test-executor")] string agentKey,
        [Description("交给它的任务全文（自包含，对方看不到本对话历史）。"
            + "建议分小节写：【硬不变量】已核实、不可质疑的事实与验收命令；"
            + "【待核假设】你没亲手验证、需要它先只读确认的；"
            + "【现场自决】编号/命名/文件位置，让它按仓库现状定。简单任务不必分。")] string task,
        [Description("可选：必要的背景/约束/文件路径。没有就留空")] string? context = null)
    {
        var gateError = ValidateDelegation(agentKey, task, out var descriptor);
        if (gateError != null) return SubAgentResultContract.FormatError(gateError);

        var prompt = BuildPrompt(task, context!);
        // ★★★ 2026-11-17:异步委派要**叫醒**父级.走到这里说明它不阻塞主 Agent 了,
        //   完成时发起它的那一轮很可能已经结束 —— 只发界面事件 + 写黑板的话,
        //   模型不主动 CheckSubAgent 就永远汇报不出来(用户看到"已完成"却等不到一句结论).
        //   同步路径(RunSubAgent)不置这个标记:它当场把结果当工具返回值交回去了.
        var snapshot = _host.StartTask(descriptor!.Key, descriptor.Name, Preview(task), descriptor.MaxTurns,
                                       notifyOnFinish: true);

        // ★★★ 2026-11-15 P2:现在显式 Task.Run,委派真正跑在线程池里.
        //   v1 不敢用,是因为 AgentService.ShowApprovalDialog 直接 Invoke UI Dispatcher,
        //   整条链必须沾着主 Agent 的 SynchronizationContext;P2 起审批统一走
        //   AgentApprovalChannel(认 Dispatcher 不认 SynchronizationContext +
        //   全局串行闸门 + 可取消),并行扇出时多个子 Agent 的审批会排队而不是抢弹窗.
        var cts = new CancellationTokenSource();
        _host.RegisterCancel(snapshot.Id, cts);

        // ★★★ 2026-11-16(四次深挖):Task.Run **不传** cts.Token.
        //   传了的话,"派出后立刻取消"会让任务在出生前就被取消 ⇒ 执行体一次都不跑,
        //   <c>FinishTask</c> 永远不会被调 ⇒ 快照永远停在"运行中"(重启才被标成中断).
        //   不传:执行体总能跑起来,由它自己在开头按取消态收尾(FinishTask(Cancelled)).
        var running = Task.Run(() => ExecuteDelegationAsync(descriptor, prompt, cts.Token, snapshot));
        // 观察异常,避免未处理任务异常;真正的失败文案由 ExecuteDelegationAsync 自己写进快照
        _ = running.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);

        return $"已异步派出：[{snapshot.Id}] {descriptor.Key}（{descriptor.Name}）\n"
             + $"任务：{snapshot.TaskPreview}\n\n"
             + "它正在后台跑。现在先告诉用户「已经开始、任务号是多少」，不要替它下结论；"
             + $"要进度或结果就调 CheckSubAgent(taskId: \"{snapshot.Id}\")。";
    }

    [Description("查异步委派任务：传 taskId 看某个任务的进度与结果；不传则列出最近的任务。"
        + "任务没结束就只报进度（第几步、在跑什么工具），**不要**臆测它的结论。")]
    public string CheckSubAgent(
        [Description("StartSubAgent 返回的任务号；留空则列最近任务")] string? taskId = null)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            var recent = _host.RecentTasks(10);
            if (recent.Count == 0) return "还没有委派任务记录。";

            var sb = new StringBuilder("最近的任务（新的在前）：\n");
            foreach (var t in recent)
                sb.AppendLine("- " + t.ToMarkdown(200).Replace("\n", " "));
            return sb.ToString().TrimEnd();
        }

        var snapshot = _host.FindTask(taskId);
        if (snapshot == null)
            return $"找不到任务 [{taskId}]。不传 taskId 调用一次可以看最近的任务号。";

        return snapshot.ToMarkdown();
    }

    [Description("取消一个运行中的异步委派任务。已经结束的任务不需要取消。")]
    public string CancelSubAgent(
        [Description("StartSubAgent 返回的任务号")] string taskId)
    {
        var snapshot = _host.FindTask(taskId);
        if (snapshot == null) return $"找不到任务 [{taskId}]。";
        if (snapshot.IsFinished) return $"任务 [{taskId}] 已经结束（{snapshot.State}），无需取消。";

        return _host.CancelTask(taskId)
            ? $"已请求取消 [{taskId}]（子 Agent 会在当前这一步结束后停下）。"
            : $"取消失败：[{taskId}] 没有可用的取消句柄，可能刚好结束。";
    }

    /// <summary>
    /// 从子 Agent 的回复里抽"## 产物"段(2026-11-05).
    ///
    /// <para>为什么不是解析 JSON:模型输出 JSON 的失败率不低,一段 Markdown 列表几乎不会写坏.
    /// 抽出来存进任务快照,<c>CheckSubAgent</c> 与界面就能直接看到"这次产出了什么",
    /// 不用主 Agent 从一段话里去猜路径.</para>
    /// </summary>
    private static string? ExtractArtifacts(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return null;

        var idx = answer.IndexOf("## 产物", StringComparison.Ordinal);
        if (idx < 0) return null;

        var sb = new StringBuilder();
        var lines = answer[idx..].Split('\n');
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("## ") || line.StartsWith("# ")) break;   // 到下一个标题为止
            if (line.StartsWith("- ") || line.StartsWith("* ")) sb.AppendLine(line);
        }

        return sb.Length > 0 ? sb.ToString().TrimEnd() : null;
    }

    /// <summary>委派前的前置校验(同步/异步共用).返回 null = 可以派.</summary>
    private string? ValidateDelegation(string agentKey, string task, out AgentDescriptor? descriptor)
    {
        descriptor = null;
        if (string.IsNullOrWhiteSpace(task)) return "task 为空，未委派。";

        descriptor = _registry.Find(agentKey);
        if (descriptor == null) return $"找不到子 Agent [{agentKey}]。{_registry.DescribeAvailable()}";

        // ★ 2026-11-05:禁止派给自己.子 Agent 的 host.ParentName 就是它自己的 key,
        //   而同一 key 的委派共用一把串行锁 —— 派给自己等于等自己放锁,会一直卡到
        //   TimeoutMins(25 分钟)才报超时,用户看到的却是"正在处理".
        if (string.Equals(descriptor.Key, _host.ParentName, StringComparison.OrdinalIgnoreCase))
            return $"不能把活派给 [{descriptor.Key}] 自己（同一实例同一把锁，会自锁到超时）。这一步请自己完成。";

        // 目录里没有它 ≠ 派不动:key 可能还留在历史对话里,模型会凭记忆硬派.
        if (_host.IsDenied(descriptor.Key))
            return $"子 Agent [{descriptor.Key}] 已被停用（工具面板里没勾选），不能派。这一步请你自己完成，或先向用户说明需要启用它。";

        if (_host.Depth + 1 >= SubAgentHost.MaxDelegationDepth)
            return $"委派深度已达上限 {SubAgentHost.MaxDelegationDepth}（主 → 子 → 孙），不能再往下派给 [{descriptor.Key}]。请自己完成这一步。";

        return null;
    }

    /// <summary>
    /// 一次委派的执行体(同步/异步共用).结果文案与失败处置都在这里,保证两条路径行为一致.
    /// </summary>
    private async Task<string> ExecuteDelegationAsync(
        AgentDescriptor descriptor,
        string prompt,
        CancellationToken cancellationToken,
        SubAgentTaskSnapshot snapshot)
    {
        // 同 key 串行:子 Agent 实例是复用的,内部有轨迹与会话历史,不能两件活同时跑.
        // 已取消就别排队:直接把取消信号送进执行体,保持"取消一路传到子 Agent"的语义
        // (harness 断言依赖它,也符合直觉——任务根本没开始,不该等锁).
        var gate = _host.GateFor(descriptor.Key);
        var gateTaken = false;

        if (!cancellationToken.IsCancellationRequested)
        {
            // 排队也要有上限:同一个子 Agent 的多件活共用一把锁,前面的任务最长跑 TimeoutMins(25 分钟).
            // 没有排队超时的话,第 3 件活要等 50 分钟才开始——用户看到的是"运行中 0 步".
            snapshot.CurrentTool = "排队中";

            using var queueCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            queueCts.CancelAfter(TimeSpan.FromMinutes(5));

            try
            {
                await gate.WaitAsync(queueCts.Token);
                gateTaken = true;
                snapshot.CurrentTool = null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _host.FinishTask(snapshot, SubAgentTaskState.Cancelled, "排队超过 5 分钟未轮到，已放弃（可稍后重试）");
                return $"（{descriptor.Key}）排队超过 5 分钟仍未轮到（同一个子 Agent 的活是串行的），本次不执行。稍后重试或换一个子 Agent。";
            }
            catch (OperationCanceledException)
            {
                _host.FinishTask(snapshot, SubAgentTaskState.Cancelled, "排队时被取消");
                throw;
            }
        }

        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(Math.Max(1, descriptor.TimeoutMins)));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            _host.RegisterCancel(snapshot.Id, linked);

            var sw = Stopwatch.StartNew();
            PublishActivity($"子 Agent「{descriptor.Name}」正在处理：{snapshot.TaskPreview}");

            AgentService? ran = null;
            string TraceTail() => ran?.BuildCallTrace() is { Length: > 0 } trace ? $"\n\n{trace}" : "";

            try
            {
                var agent = _host.Resolve(descriptor);
                ran = agent as AgentService;

                // ★★★ 2026-11-16(二次深挖):每次委派都必须用**干净会话**.
                //
                //   实例是按定义缓存的(避免重复建 LLM client / 工具表),但
                //   `AgentService._session` 会跟着实例活下来 —— 旧实现从不重置,于是
                //   **同一子 Agent 的第二件活会接着第一件的 60 条历史**:
                //     · 上下文污染:上一轮的任务描述,已被否掉的方案,别人的数据都还在;
                //     · token 翻倍:每次委派都白带一段与自己无关的历史(实测每轮 5k~15k 入);
                //     · 行为漂移:上一轮聊到一半的约束仍然生效,与本次任务矛盾时模型会挑错那条.
                //   串行闸门(GateFor)已保证同 key 不并发,所以这里重置是安全的.
                //
                //   旧的库行一并清掉:子 Agent 的会话是**临时**的(要留的事实由它自己
                //   写进共享工作区 / 工作记忆),不清就是一堆再也读不到的孤儿 key 让库无限涨.
                if (ran != null)
                {
                    // ★ 2026-11-16(四次深挖):键要从**活会话**上取.
                    //   `CurrentSessionDbKey` 只在 Export/Import 里赋值,子 Agent 从不走那两条路
                    //   ⇒ 恒为 null,"清上一轮库行"就永远清不到,库照样被孤儿 key 撑大.
                    var staleKey = ran.PeekSessionDbKey();
                    if (!string.IsNullOrWhiteSpace(staleKey))
                    {
                        try { await ran.DeleteHistoryAsync(staleKey, linked.Token); }
                        catch { /* 清理失败不影响本次委派(只是留了点垃圾数据) */ }
                    }
                    ran.ResetSession();
                    ran.StepObserver = (steps, tool) => _host.ReportStep(snapshot, steps, tool);
                }
                // 非 AgentService 实现(harness / 桩)没有会话概念,什么都不做.

                var answer = await agent.SendAsync(prompt, linked.Token, ToolApprovalMode.Default);
                sw.Stop();
                _consecutiveFailures.TryRemove(descriptor.Key, out _);

                // 成本可见:把这次委派的 token 与产物记进快照(CheckSubAgent 能查,界面能显示)
                if (ran != null)
                {
                    snapshot.PromptTokens = ran.LastPromptTokens;
                    snapshot.CompletionTokens = ran.LastCompletionTokens;
                }
                snapshot.Artifacts = ExtractArtifacts(answer ?? "");

                var cost = ran == null ? "" : $" · Token 入 {ran.LastPromptTokens}/出 {ran.LastCompletionTokens}";
                var head = $"（{descriptor.Key} · 用时 {sw.Elapsed.TotalSeconds:F1}s{cost}）";
                var text = string.IsNullOrWhiteSpace(answer)
                    ? $"{head} 该子 Agent 没有返回内容。关键事实可能已写进共享工作区，用 ReadWorkspace 复核。{TraceTail()}"
                    : $"{head}\n{answer}{TraceTail()}";

                _host.FinishTask(snapshot, SubAgentTaskState.Succeeded, text);

                // ★★★ 2026-12-07（G6）：SubagentStop 的**真实触发点**。
                //   只把事件名注册进 SupportedEvents 而不触发，等于用户配了 hook 永远不跑 ——
                //   那是最糟的一种"静默失效"：配置看着生效，实际什么都没发生。
                //   失败一律吞掉：hook 是可选增强，不能让它拖垮委派结果。
                try
                {
                    await new Core.Services.AgentHookEngine().RunAsync(
                        "SubagentStop",
                        $"{{\"key\":\"{descriptor.Key}\",\"state\":\"Succeeded\",\"seconds\":{sw.Elapsed.TotalSeconds:F1}}}",
                        descriptor.Key,
                        cancellationToken);
                }
                catch { /* hook 是可选增强 */ }

                return text;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 用户点了停止:原样抛给主 Agent 的调用链,别把它伪装成"任务失败".
                sw.Stop();
                _host.FinishTask(snapshot, SubAgentTaskState.Cancelled, "用户取消");
                throw;
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                var text = SubAgentResultContract.FormatError(
                    $"（{descriptor.Key} · 用时 {sw.Elapsed.TotalSeconds:F1}s）委派超时（上限 {descriptor.TimeoutMins} 分钟）已中止。"
                    + "它可能已经把阶段性事实写进共享工作区，先 ReadWorkspace 再决定要不要重派。"
                    + TraceTail() + FailureNote(descriptor.Key));
                _host.FinishTask(snapshot, SubAgentTaskState.TimedOut, text);
                return text;
            }
            catch (Exception ex)
            {
                sw.Stop();
                Core.Services.LogService.Instance.AddLog("SubAgent",
                    $"委派 [{descriptor.Key}] 失败：{ex}", "error");
                // ★ stopReason:error / isError:true —— 不抛异常(父级要能继续走),
                //   但必须是**结构化**失败,父级不能把这段文本当成功事实引用.
                var text = SubAgentResultContract.FormatError(
                    $"（{descriptor.Key} · 用时 {sw.Elapsed.TotalSeconds:F1}s）委派失败：{ex.Message}{TraceTail()}{FailureNote(descriptor.Key)}");
                _host.FinishTask(snapshot, SubAgentTaskState.Failed, text);
                return text;
            }
            finally
            {
                if (ran != null) ran.StepObserver = null;
                PublishActivity(null);
            }
        }
        finally
        {
            if (gateTaken) { try { gate.Release(); } catch { } }
        }
    }

    /// <summary>
    /// 失败后交回主 Agent 的处置建议(同时把连败计数 +1).
    /// 第一,二次还谈"要不要重派",第三次起只许"停下来告诉用户"——
    /// 委派失败不等于任务失败,把它伪装成前者就会让模型无限重试.
    /// </summary>
    private string FailureNote(string key)
    {
        // ★ P2:原子自增.普通 Dictionary 的"读 → 加一 → 写"在多个子 Agent 并发失败时
        //   会丢计数甚至损坏桶;AddOrUpdate 一次完成,连败软闸在线程池里也准.
        var fails = _consecutiveFailures.AddOrUpdate(key, 1, (_, done) => done + 1);

        return fails >= EscalateAfterFailures
            ? $"\n\n⚠️ [{key}] 本轮已连续失败 {fails} 次：不要再自动重派（一次动辄几分钟）。"
              + "把上面的过程与失败原因原样转述给用户，让他决定是改用别的方式还是放弃；这一步你能自己完成的就自己完成。"
            : "\n重派前先判断有没有副作用：上面过程里已经写过文件或跑过命令的，先 ReadWorkspace 复核现状再决定，别原样重跑。";
    }

    /// <summary>广播委派状态(payload 空 = 结束).没有 UI(harness/桩)时静默跳过,绝不因广播失败影响委派.</summary>
    private void PublishActivity(string? text)
    {
        try
        {
            _host.Emitter?.GetEvent<SubAgentActivityEvent>().Publish(text ?? "");
        }
        catch
        {
            // 界面提示是附属信息,不影响委派本身
        }
    }

    private static string Preview(string task)
    {
        var one = task.Trim().ReplaceLineEndings(" ");
        return one.Length > 60 ? one[..60] + "…" : one;
    }

    /// <summary>
    /// 把「背景 + 任务」拼成子 Agent 的完整提示词。
    /// 子 Agent 看不到主对话历史（隔离 + 省 token），所以任务必须自包含：
    /// 背景与任务分开标注，并要求把关键事实写回共享工作区，而不是等主 Agent 复述。
    ///
    /// <para><b>为什么加【读法】这一段</b>（2026-12-11，借鉴 rstack agent-lead 的契约七栏）：
    /// 模型对「硬不变量」**不会质疑** —— 把没核实的东西写进硬不变量，它会错得非常整齐
    /// （rstack DESIGN.md 原话：「有一次把一条没核实的环境规则写成了硬不变量，结果错得很整齐」）。
    /// 所以派活的一方要能表达「哪些核实过、哪些还要先验证」，接活的一方要知道怎么读。</para>
    ///
    /// <para><b>为什么是「读法」而不是「让子代理填七栏」</b>：七栏是**派活方写契约**用的模板，
    /// 不是执行方的工作。执行方只需要知道：标了硬不变量的别动、标了待核假设的先验证。</para>
    ///
    /// <para><b>为什么小节都是可选的</b>：简单任务（"读一下这个文件"）写三栏纯属浪费；
    /// 而【读法】明确写了"没有就按普通任务做"，所以不写也不会让子代理困惑。</para>
    /// </summary>
    /// <summary>
    /// 记一笔派发台账（2026-12-11）。
    ///
    /// <para><b>verdict 自动推断的边界</b>：成功 = pass，失败/超时 = fail，取消 = unknown。
    /// 取消不算失败 —— 用户主动停掉不是「它做错了」，混进去会把通过率算低。
    /// 而「为什么失败」（cause）只能人/父 agent 判断，这里留空，由 <c>DelegationLedger.Note</c> 补。</para>
    /// </summary>
    private void RecordDelegation(
        AgentDescriptor descriptor, SubAgentTaskSnapshot snapshot, WorkspaceChange? change, string task)
    {
        try
        {
            var state = snapshot.State switch
            {
                SubAgentTaskState.Succeeded => "succeeded",
                SubAgentTaskState.Failed => "failed",
                SubAgentTaskState.TimedOut => "timedout",
                SubAgentTaskState.Cancelled => "cancelled",
                _ => "unknown",
            };

            var verdict = state switch
            {
                "succeeded" => "pass",
                "failed" or "timedout" => "fail",
                _ => "unknown",
            };

            var seconds = snapshot.FinishedAt is { } finished
                ? (finished - snapshot.StartedAt).TotalSeconds
                : (DateTime.Now - snapshot.StartedAt).TotalSeconds;

            DelegationLedger.Shared.Record(new DelegationRecord
            {
                TaskId = snapshot.Id,
                ParentKey = _host.ParentName ?? "",
                ChildKey = descriptor.Key,
                ChildName = descriptor.Name,
                At = DateTimeOffset.Now,
                Seconds = Math.Max(0, seconds),
                State = state,
                Verdict = verdict,
                ChangedFiles = change is null
                    ? 0
                    : change.Added.Count + change.Modified.Count + change.Removed.Count,
                HeadMoved = change?.HeadChanged ?? false,
                Preview = snapshot.TaskPreview,
                // ★ 2026-12-11：完整题面（脱敏 + 截断）是回放题的唯一可靠来源。
                //   Preview 只有 60 字符，拿它生成回放题等于生成残题。
                Brief = BuildBrief(task),
            });
        }
        catch
        {
            // 记账失败不能影响派发
        }
    }

    /// <summary>
    /// 派发结束后比对工作区，有变化就附在结果后面（2026-12-11）。
    ///
    /// <para><b>为什么附在结果里而不是只写日志</b>：父 agent 是下一个决策者 —— 它要知道
    /// 「这次派发动了什么」才能判断要不要复核、要不要回退。只写日志等于把事实藏起来。</para>
    ///
    /// <para><b>为什么非 git 工作区直接跳过</b>：见 <see cref="WorkspaceProbe"/> 的说明 ——
    /// 扫 mtime 既慢又容易被构建产物刷屏，明确不做比做一个不准的好。</para>
    /// </summary>
    private string AppendWorkspaceChange(string result, AgentDescriptor descriptor, WorkspaceChange? change)
    {
        if (change is null) return result;

        // 工具白名单里明显没有写能力却动了文件 —— 这是「软约束失效」的实锤，措辞要重。
        var looksReadOnly = !descriptor.Tools.Any(IsWriteCapable);
        var tag = looksReadOnly ? "⚠ 越界改动" : "工作区变化";

        return result
             + Environment.NewLine + Environment.NewLine
             + $"[{tag}] 子 Agent「{descriptor.Name}」执行期间：{change.Describe()}"
             + (looksReadOnly
                 ? Environment.NewLine + "（它的工具白名单里没有写类工具，却出现了文件改动 —— 请复核这些路径。）"
                 : "");
    }

    /// <summary>
    /// 工具名是否具备「改文件」能力（保守清单，宁可漏判不可误判：
    /// 漏判只是少一个「越界」标签，误判会让正常施工被标成违规）。
    /// </summary>
    private static bool IsWriteCapable(string tool) => tool switch
    {
        "CreateFile" or "WriteFile" or "EditFile" or "ReplaceInFile" => true,
        "DeleteFile" or "MoveFile" or "CopyFile" or "AppendFile" => true,
        "RunShellCommand" or "RunScript" or "RunInTerminal" or "SendTerminalCommand" => true,
        "ExecuteCommand" or "WriteTextFile" or "SaveFile" => true,
        _ => false,
    };

    internal static string BuildPrompt(string task, string? context)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(context))
            sb.AppendLine("【背景/约束】").AppendLine(context.Trim()).AppendLine();

        sb.AppendLine("【任务】").AppendLine(task.Trim());
        sb.AppendLine();

        sb.AppendLine("【读法】任务里如果分了下面这些小节的，按对应规则对待；没有就按普通任务做：");
        sb.AppendLine("- 「硬不变量」= 已核实、不可质疑。不要顺手改，也不要因为你觉得有更好的写法就绕开。");
        sb.AppendLine("- 「待核假设」= 没被验证过。动手前先用只读方式确认；确认不成立就停下汇报，不要当成事实用。");
        sb.AppendLine("- 「现场自决」= 编号/命名/文件位置这类，你自己按仓库现状定，不要反问。");
        sb.AppendLine();
        sb.Append("完成后把关键事实（结论、产物路径、失败清单）用 PostWorkspace 写进共享工作区，再在回复里给出简要结果。");
        return sb.ToString();
    }
}
