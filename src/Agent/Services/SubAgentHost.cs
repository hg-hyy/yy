using Core.Helpers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using Microsoft.Agents.AI.Tools.Shell;
using Microsoft.Extensions.AI;
using Prism.Events;

namespace Agent.Services;

/// <summary>
/// 一次委派所需的父侧上下文,由 <c>CreateChatAgent</c> 组装后交给 <see cref="SubAgentTools"/>.
///
/// <para><b>为什么不重建一份</b>:持久 shell(<c>LocalShellExecutor</c>)是**有状态进程**,
/// 主 Agent 已经有一个了.子 Agent 若各自 new,一次委派就多一个 pwsh 进程,
/// 而且 cwd/环境变量与主 Agent 分叉——出图脚本链(生成 → 校验 → 重跑)会找不到上一步的产物.
/// 所以这里传**引用**:只有 frontmatter 写了 <c>shell: persistent</c> 的子 Agent 才拿到它.</para>
///
/// <para><b>释放归属</b>:<see cref="PersistentShell"/> 由父 AgentService 释放.
/// 子 AgentService 构造时传的 disposables 必须为空列表,否则第一次委派结束就把主 Agent 的 shell 关掉.</para>
///
/// <para><b>实例复用</b>:同一个子 Agent 的定义与工具集不变时复用已建实例(<see cref="Resolve"/>),
/// 因为每次建 Agent 都要把整套工具 schema 重送一遍——这是委派路线上最主要的 token 开销.</para>
/// </summary>
public sealed class SubAgentHost
{
    /// <summary>委派深度上限:主(0) → 子(1) → 孙(2).孙以下不再挂 RunSubAgent.</summary>
    public const int MaxDelegationDepth = 2;

    private readonly ConcurrentDictionary<string, IAgentService> _cache = new(StringComparer.Ordinal);

    /// <summary>本 host 自身的深度:0 = 主 Agent 直接委派,1 = 子 Agent 再委派.</summary>
    public int Depth { get; init; }

    /// <summary>父 Agent 的名字(写进子 Agent 的 instructions,让它知道自己替谁干活).</summary>
    public string ParentName { get; init; } = "ChatAgent";

    /// <summary>共享的持久 shell;null = 本轮根本没有 shell(或该父 Agent 没建).</summary>
    public LocalShellExecutor? PersistentShell { get; init; }

    /// <summary>黑板实例(与父 Agent 同一个 → 主/子看到同一份事实).</summary>
    public SharedWorkspace? Workspace { get; init; }

    /// <summary>会话 id 提供者.当前与父 Agent 同口径(都返回 null = 默认分区),保证读写落在同一桶.</summary>
    public Func<string?> ConversationIdProvider { get; init; } = static () => null;

    /// <summary>
    /// ★ 2026-11-17:**真正的**会话 id(黑板分区用的 <see cref="ConversationIdProvider"/> 恒为 null,
    /// 那是刻意的单块白板语义,不能拿来当通知分区).
    /// <para>异步委派完成时,完成通知要投进发起它的那个会话的收件箱——用户此刻可能已经在看另一个对话,
    /// 投错分区就会在别人的对话里冒出一条"某某任务已完成".</para>
    /// </summary>
    public Func<string?> SessionIdProvider { get; init; } = static () => null;

    /// <summary>
    /// 通知与结果文件的根目录(null = <c>&lt;应用目录&gt;/logs</c>).
    /// <para>只为单测存在:绝不能让测试往用户真实日志目录里写几条"子 Agent 已完成".</para>
    /// </summary>
    public string? NoticesRoot { get; init; }

    /// <summary>
    /// 可分配给子 Agent 的工具池(已带审批包装;<b>不含</b> shell 工具).
    /// <para>★★★ 2026-11-15 P2:不再是"父白名单过滤后的那一份".它由
    /// <see cref="Agent.Tools.SubAgentToolGrant"/> 按"定义声明 = 独立授权"算出,
    /// 主 Agent 的 UI 勾选只决定自己这一轮能看到哪些 schema.</para>
    /// </summary>
    public IReadOnlyList<AIFunction> ToolPool { get; init; } = Array.Empty<AIFunction>();

    /// <summary>
    /// ★★★ P2:工具级全局否决名单.ToolPool 已过滤过一次,这里再带一份是为了在
    /// <c>CreateSubAgent</c> 的实例装配层做第二道 fail-closed —— 防止缓存复用 / 孙层
    /// 委派把旧的池对象带回来,绕过授权判定.
    /// </summary>
    public IReadOnlySet<string> DisabledTools { get; init; }
        = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>P2 兼容开关:true = 回到 v1"子 Agent 能力 ⊆ 父白名单"语义.</summary>
    public bool StrictWhitelist { get; init; }

    /// <summary>该工具是否被全局否决(大小写不敏感).实例装配层的唯一判据.</summary>
    public bool IsToolDisabled(string toolName)
        => DisabledTools.Contains(toolName);

    /// <summary>父 Agent 处于"绕过审批"模式时,子 Agent 同样不在中间件层产生审批请求.</summary>
    public bool AutoApproveAllTools { get; init; }

    /// <summary>建实例的委托(指向 <c>AgentFactory.CreateSubAgent</c>).</summary>
    public Func<AgentDescriptor, SubAgentHost, IAgentService>? Factory { get; init; }

    /// <summary>本轮生效的子 Agent 定义(主 Agent 的委派目录也从它生成).</summary>
    public AgentRegistry? Registry { get; init; }

    /// <summary>
    /// 界面广播(可空 = 无 UI 的 harness/桩).委派开始与结束时发
    /// <c>SubAgentActivityEvent</c>:一次委派要跑几十秒到几分钟,
    /// 不写出"谁在干哪件事",用户观感就是主 Agent 卡死了.
    /// </summary>
    public IEventAggregator? Emitter { get; init; }

    /// <summary>
    /// 用户在工具面板取消勾选的子 Agent key.两层作用:目录里不出现(模型看不到就不会试),
    /// 硬派(凭记忆写 key)也直接拒绝——只有目录过滤是不够的,key 会留在历史对话里.
    /// </summary>
    public IReadOnlyList<string> DeniedKeys { get; init; } = Array.Empty<string>();

    /// <summary>该 key 是否被用户停用(大小写不敏感,与 <c>Find</c> 同口径).</summary>
    public bool IsDenied(string key)
        => DeniedKeys.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>已建子 Agent 数(harness 用它断言"同一定义只建一次").</summary>
    public int CreatedCount => _cache.Count;

    // ── 异步委派:任务登记 + 同 key 串行 + 进度广播(2026-11-04)────────────

    /// <summary>
    /// 同 key 的委派必须串行:<see cref="Resolve"/> 复用同一个 AgentService 实例,
    /// 而实例内部有 <c>_callTrace</c> / 内存会话历史——两件活同时跑会把轨迹和上下文搅在一起.
    /// 同步 <c>RunSubAgent</c> 与异步 <c>StartSubAgent</c> 共用这把锁.
    /// <para>★ 按 host 实例分表是对的:父与孙是**不同的实例**(各自的 <c>_cache</c>),不存在共享实例.</para>
    /// </summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _agentGates = new(StringComparer.Ordinal);

    // ★★★ 2026-11-16(四次深挖):任务登记表与取消登记表改为**进程级**.
    //
    //   原来是实例字段,而每个 host(主 / 孙层各自 ForChild 出来的)都有一份,
    //   却共用**同一个落盘文件**(<see cref="StorePath"/> 是静态的):
    //     ① 父与孙两把 <c>_persistLock</c> 是不同对象 ⇒ 并发写同一个 json,谁后写谁赢;
    //     ② 孙层委派的任务在父侧 <c>CheckSubAgent / CancelSubAgent</c> 里**根本看不见**
    //        (父的登记表里没有),查进度,取消都落空;
    //     ③ 父在孙加载之后又结束了一件活 ⇒ 孙 Persist 时整表覆盖,父那条记录丢失.
    //   一个进程只有一份任务事实,登记表就该是进程级的.
    private static readonly List<SubAgentTaskSnapshot> _tasks = new();
    private static readonly object _taskLock = new();
    private static bool _loaded;

    /// <summary>运行中任务的取消句柄(<c>CancelSubAgent</c> 用).</summary>
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> _cancels = new(StringComparer.Ordinal);

    /// <summary>taskId → 全局取消登记表里的 id("停止按钮"要能一起取消后台任务).</summary>
    private static readonly ConcurrentDictionary<string, Guid> _hubIds = new(StringComparer.Ordinal);

    /// <summary>★★★ P2:多个子 Agent 并发结束时可能同时 Persist,串行化文件写入.
    /// ★ 2026-11-16:必须是 static —— 落盘文件是进程级唯一的,锁却按实例分就形同虚设.</summary>
    private static readonly object _persistLock = new();

    /// <summary>任务快照保留上限(含已结束)——只用于查询,不是审计日志.</summary>
    private const int MaxTaskHistory = 100;

    /// <summary>任务快照落盘位置(跨进程重启后仍能查到"上次那件活怎么了").</summary>
    private static string StorePath => Path.Combine(AgentService.AppDataRoot, "subagent-tasks.json");

    /// <summary>测试用:把落盘指到临时目录(绝不能让单测写坏用户真实的任务记录).</summary>
    private static string? _storePathOverride;

    private static string StorePathResolved => _storePathOverride ?? StorePath;

    public SemaphoreSlim GateFor(string agentKey)
        => _agentGates.GetOrAdd(agentKey, _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// 首次访问时把落盘的任务读回来(2026-11-05).
    /// <b>状态为 Running 的一律改成 Interrupted</b>:进程都重启了,那些任务不可能还在跑,
    /// 谎报"运行中"会让用户一直等一个永远不会来的结果.
    ///
    /// <para>★★★ 2026-11-16(四次深挖):加载必须**整个**在 <c>_taskLock</c> 里完成.
    /// 旧写法是"锁内翻 <c>_loaded</c> → 锁外读文件 → 再进锁填充"——
    /// 线程 A 翻完标记正在读文件的窗口里,线程 B 已经 <c>StartTask</c> 把新快照塞进列表;
    /// A 读完后 <c>_tasks.Clear()</c> 会把 B 的活**整条抹掉**(登记表里没了,Persist 也写不回去).
    /// 并行扇出首次登记时就会撞上.</para>
    /// </summary>
    private void EnsureLoaded()
    {
        lock (_taskLock)
        {
            if (_loaded) return;
            _loaded = true;

            try
            {
                var path = StorePathResolved;
                if (!File.Exists(path)) return;

                var saved = Newtonsoft.Json.JsonConvert.DeserializeObject<List<SubAgentTaskSnapshot>>(
                    File.ReadAllText(path));
                if (saved == null || saved.Count == 0) return;

                foreach (var task in saved.Where(t => t.State == SubAgentTaskState.Running))
                {
                    task.State = SubAgentTaskState.Interrupted;
                    task.Result = "进程重启，任务中断（结果不可知）";
                    task.FinishedAt ??= DateTime.Now;
                }

                _tasks.Clear();
                _tasks.AddRange(saved.TakeLast(MaxTaskHistory));

                Core.Services.LogService.Instance.AddLog("SubAgent",
                    $"已恢复 {saved.Count} 条任务记录（未完成的标记为中断）", "info");
            }
            catch (Exception ex)
            {
                Core.Services.LogService.Instance.AddLog("SubAgent",
                    $"任务记录恢复失败（不影响本次运行）：{ex.Message}", "warning");
            }
        }
    }

    /// <summary>写入磁盘.只在开始/结束这类低频节点调用,进度更新不落盘.</summary>
    private void Persist()
    {
        try
        {
            // ★★★ 2026-11-17:**序列化必须在锁内**完成.
            //   旧写法 `lock { snapshot = _tasks.ToList(); }` 只复制了列表,没复制元素,
            //   真正的 JSON 序列化发生在锁外 ⇒ 正好撞上 FinishTask 改 State/Result/FinishedAt
            //   时会写出"State 已终态,FinishedAt 还是 null"这种自相矛盾的快照,
            //   重启后 EnsureLoaded 会把它当 Running 再标一次 Interrupted.
            string json;
            lock (_taskLock) json = Newtonsoft.Json.JsonConvert.SerializeObject(_tasks);

            // ★ P2:两个子 Agent 同时收尾时不能并发写同一个 json(IOException / 半截文件).
            // ★ 2026-11-16:锁改 static —— 文件是进程级唯一的,锁按实例分就拦不住父子两个 host 并发写.
            // ★ 2026-11-17:写 tmp 再原子替换.直接覆盖写时进程被杀会留下**半截 json**,
            //   EnsureLoaded 反序列化失败 ⇒ 整份子 Agent 任务历史丢失(catch 里只记一行日志).
            var path = StorePathResolved;
            lock (_persistLock)
            {
                var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch { /* 落盘失败不影响任务本身 */ }
    }

    public SubAgentTaskSnapshot StartTask(
        string agentKey, string agentName, string taskPreview, int maxTurns, bool notifyOnFinish = false)
    {
        EnsureLoaded();
        var snapshot = new SubAgentTaskSnapshot
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            AgentKey = agentKey,
            AgentName = agentName,
            TaskPreview = taskPreview,
            MaxTurns = maxTurns,
            SessionId = SafeSessionId(),
            NotifyOnFinish = notifyOnFinish,
        };

        lock (_taskLock)
        {
            _tasks.Add(snapshot);
            if (_tasks.Count > MaxTaskHistory)
                _tasks.RemoveRange(0, _tasks.Count - MaxTaskHistory);
        }

        Persist();
        return snapshot;
    }

    /// <summary>推进进度并广播给界面(子 Agent 的步进回调里调).</summary>
    public void ReportStep(SubAgentTaskSnapshot snapshot, int steps, string? tool)
    {
        lock (_taskLock)
        {
            snapshot.Steps = steps;
            snapshot.CurrentTool = tool;
        }

        try
        {
            Emitter?.GetEvent<Core.Events.SubAgentProgressEvent>().Publish(
                (snapshot.AgentKey, snapshot.Id, steps, snapshot.MaxTurns, tool));
        }
        catch { /* 无 UI 的 harness 里不该因此失败 */ }
    }

    /// <summary>标记任务结束(完成/失败/超时/取消),并广播完成通知.</summary>
    public void FinishTask(SubAgentTaskSnapshot snapshot, SubAgentTaskState state, string? result)
    {
        lock (_taskLock)
        {
            if (snapshot.IsFinished) return;
            snapshot.State = state;
            snapshot.Result = result;
            snapshot.FinishedAt = DateTime.Now;
        }

        _cancels.TryRemove(snapshot.Id, out _);
        if (_hubIds.TryRemove(snapshot.Id, out var hubId))
            SubAgentCancellationHub.Unregister(hubId);
        Persist();

        // ★ 2026-11-04:完成即通知.用户不必盯着,聊天里会出现一条系统消息;
        //   同时把摘要写进共享工作区,主 Agent 下一轮 ReadWorkspace 就能看到——
        //   异步任务的价值就在这:不阻塞,但结果不会丢.
        var elapsed = (snapshot.FinishedAt!.Value - snapshot.StartedAt).TotalSeconds;
        var sessionId = snapshot.SessionId ?? SafeSessionId();

        try
        {
            Workspace?.Post(ConversationIdProvider(), $"subagent/{snapshot.Id}",
                snapshot.ToMarkdown(1500), $"subagent:{snapshot.AgentKey}");
        }
        catch { /* 黑板不可用不影响通知 */ }

        // ★★★ 2026-11-17:异步委派完成 = 一条**跨轮次**通知(与后台作业同一条链).
        //   在此之前它只发界面事件 + 写黑板:模型若没再主动 CheckSubAgent,这件事就停在那儿——
        //   用户看到"✅ 已完成",却永远等不到 agent 的一句汇报.
        //   ★ 同步委派不投(NotifyOnFinish=false):它当场就把结果当工具返回值交回去了.
        //   ★ 先落盘再投递:通知里带着结果文件路径,读不到路径的通知比没有更糟.
        if (snapshot.NotifyOnFinish)
        {
            var resultPath = WriteResultFile(sessionId, snapshot, result);
            PostCompletionNotice(sessionId, snapshot, state, result, resultPath, elapsed);
        }

        try
        {
            Emitter?.GetEvent<Core.Events.SubAgentTaskCompletedEvent>().Publish(
                (snapshot.Id, sessionId, snapshot.AgentKey, snapshot.AgentName,
                 state, result, elapsed, snapshot.NotifyOnFinish));
        }
        catch { /* 无 UI 的 harness 里静默 */ }
    }

    /// <summary>会话 id 取不到不能把完成通知整条拖死(通知失败最多是没人汇报,抛异常会污染委派结果).</summary>
    private string? SafeSessionId()
    {
        try { return SessionIdProvider(); } catch { return null; }
    }

    /// <summary>
    /// 完整结论落文件.通知只带摘要与路径,细节由模型按需读——与后台作业同一套纪律
    /// (一次子 Agent 的结论几千字,全塞进通知会把下一轮上下文挤爆).
    /// </summary>
    private string? WriteResultFile(string? sessionId, SubAgentTaskSnapshot snapshot, string? result)
    {
        if (string.IsNullOrWhiteSpace(result)) return null;

        try
        {
            var dir = Path.Combine(
                NoticesRoot ?? Core.Helpers.AppLogFiles.LogsDirectory,
                "subagents",
                Core.Services.AgentNoticeInbox.PartitionKey(sessionId));
            Directory.CreateDirectory(dir);

            var path = Path.Combine(dir, $"{snapshot.Id}.txt");
            // 原子替换:写一半被杀时,模型按路径读到的是半句话——比读不到更糟.
            var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(tmp, result, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        catch (Exception ex)
        {
            LogQuietly($"写子 Agent 结果文件失败（通知仍会发出）：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 投一条收件箱通知,让"本轮已结束"的异步委派也能把 agent 叫回来.
    /// <para>★ 只有成功才置 <c>wake</c>:失败/取消/超时只让人知道——花一次模型调用去"汇报失败"
    /// 没有产出,用户自己能看到红字(与后台作业的口径一致).</para>
    /// </summary>
    private void PostCompletionNotice(
        string? sessionId, SubAgentTaskSnapshot snapshot, SubAgentTaskState state,
        string? result, string? resultPath, double elapsed)
    {
        try
        {
            var title = $"子 Agent「{snapshot.AgentName}」任务 {snapshot.Id} {SubAgentTaskSnapshot.StateTextOf(state)}";
            Core.Services.AgentNoticeInbox.Post(
                sessionId, "subagent", title,
                BuildNoticeBody(snapshot, state, result, resultPath, elapsed),
                wake: state == SubAgentTaskState.Succeeded,
                rootDir: NoticesRoot,
                // ★ 用 taskId 当通知 id:叫醒路径投过之后能精确 ack 掉,
                //   否则下一轮开头 AppendPendingNotices 会把同一件事再讲一遍.
                id: snapshot.Id);
        }
        catch (Exception ex)
        {
            LogQuietly($"投递子 Agent 完成通知失败：{ex.Message}");
        }
    }

    private static string BuildNoticeBody(
        SubAgentTaskSnapshot snapshot, SubAgentTaskState state,
        string? result, string? resultPath, double elapsed)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"任务：{snapshot.TaskPreview}");
        sb.AppendLine($"状态：{SubAgentTaskSnapshot.StateTextOf(state)} · 用时 {elapsed:F0}s · {snapshot.Steps} 步"
                      + (snapshot.PromptTokens + snapshot.CompletionTokens > 0
                          ? $" · token 入 {snapshot.PromptTokens}/出 {snapshot.CompletionTokens}"
                          : ""));

        if (!string.IsNullOrWhiteSpace(snapshot.Artifacts))
            sb.AppendLine("产物：" + snapshot.Artifacts!.Trim().Replace("\n", " "));

        if (!string.IsNullOrWhiteSpace(result))
        {
            var text = result!.Replace("\r", "").Trim();
            sb.AppendLine("结论：");
            sb.AppendLine(text.Length > 800 ? text[..800] + "\n…（已截断，完整结论见结果文件）" : text);
        }

        if (!string.IsNullOrWhiteSpace(resultPath))
            sb.Append($"完整结果：{resultPath}");

        return sb.ToString().TrimEnd();
    }

    private static void LogQuietly(string message)
    {
        try { Core.Services.LogService.Instance.AddLog("SubAgent", message, "warning"); }
        catch { /* 日志服务在 harness 里可能不可用 */ }
    }

    public void RegisterCancel(string taskId, CancellationTokenSource cts)
    {
        // ★ 2026-11-17:同一个 taskId 再注册时要先摘掉上一条的 hub 登记.
        //   `_hubIds[id] = ...` 是覆盖写,旧 id 留在 SubAgentCancellationHub 的静态表里
        //   就再也没人注销 —— "全局取消"时会去 cancel 一个早已结束任务的令牌.
        if (_hubIds.TryRemove(taskId, out var previousHub))
            SubAgentCancellationHub.Unregister(previousHub);

        _cancels[taskId] = cts;
        _hubIds[taskId] = SubAgentCancellationHub.Register(cts);
    }

    /// <summary>取消一个运行中的任务.返回 false = 不存在或已结束.</summary>
    public bool CancelTask(string taskId)
    {
        if (!_cancels.TryRemove(taskId, out var cts)) return false;
        try { cts.Cancel(); } catch { }
        return true;
    }

    /// <summary>
    /// 只摘掉取消句柄,不动任务状态(<see cref="FinishTask"/> 会做完整收尾;
    /// 本方法给"执行体自己保证收尾"的调用方兜底,防止句柄在字典里挂着不走).
    /// </summary>
    public void ForgetCancel(string taskId)
    {
        _cancels.TryRemove(taskId, out _);
        if (_hubIds.TryRemove(taskId, out var hubId))
            SubAgentCancellationHub.Unregister(hubId);
    }

    /// <summary>
    /// 测试用:清空进程级任务登记表,并把落盘指到临时目录.
    /// ★ 绝不能让单测写坏用户真实的 <c>subagent-tasks.json</c>.
    /// </summary>
    internal static void ResetRegistryForTests(string? storePathOverride)
    {
        lock (_taskLock)
        {
            _tasks.Clear();
            _cancels.Clear();
            _hubIds.Clear();
            _storePathOverride = storePathOverride;
            _loaded = false;   // 指到新路径后允许重新加载(临时文件不存在 ⇒ 空表)
        }
    }

    /// <summary>按 id 找任务(大小写不敏感,容忍模型写错大小写).</summary>
    public SubAgentTaskSnapshot? FindTask(string taskId)
    {
        EnsureLoaded();
        if (string.IsNullOrWhiteSpace(taskId)) return null;

        lock (_taskLock)
        {
            return _tasks.LastOrDefault(t => string.Equals(t.Id, taskId.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>最近的 N 个任务(新的在前).</summary>
    public IReadOnlyList<SubAgentTaskSnapshot> RecentTasks(int take = 10)
    {
        EnsureLoaded();
        lock (_taskLock)
        {
            return _tasks.AsEnumerable().Reverse().Take(Math.Max(1, take)).ToList();
        }
    }

    /// <summary>取(或首次建)某定义的子 Agent 实例.定义改了 → 缓存键变 → 自动重建.</summary>
    public IAgentService Resolve(AgentDescriptor descriptor)
    {
        var create = Factory ?? throw new InvalidOperationException("SubAgentHost 未设置 Factory 委托。");
        return _cache.GetOrAdd(CacheKey(descriptor), _ => create(descriptor, this));
    }

    /// <summary>
    /// 缓存键带上 tools 与 shell 的内容签名:用户改了 md(哪怕 key 没变)也不会命中旧实例,
    /// 避免"定义了新工具但子 Agent 手里还是老一套"这种最难查的失配.
    ///
    /// <para>★★ 2026-11-15(P2,T6):**再带上定义正文的哈希**.旧键只有
    /// <c>key|shell|maxTurns|tools</c> 四个 frontmatter 字段,而注释写的是"改了 md 也不会命中"
    /// —— 改职责 / 纪律 / 交付格式(正文)必须重启才生效,正是最难自查的那类"改了没反应".</para>
    /// </summary>
    public static string CacheKey(AgentDescriptor d)
        => $"{d.Key}|{d.Shell}|{d.MaxTurns}|{string.Join(",", d.Tools.OrderBy(t => t, StringComparer.Ordinal))}"
           + $"|{BodyHash(d.Instructions)}";

    /// <summary>正文哈希(FNV-1a 64,够用且不需要加密库;只用于缓存键,不做安全用途).</summary>
    private static string BodyHash(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "0";

        // 统一换行:Windows 编辑器可能把 LF 改成 CRLF,正文语义没变却会让缓存全部失效.
        var normalized = text.Replace("\r\n", "\n");
        ulong hash = 14695981039346656037UL;
        foreach (var ch in normalized)
        {
            hash ^= ch;
            hash *= 1099511628211UL;
        }

        return hash.ToString("x16");
    }

    /// <summary>
    /// 为本子 Agent 再生成一层 host(深度 +1,署名换成它自己的 key,其余全部透传).
    /// 只有 frontmatter 显式把 <c>RunSubAgent</c> 写进 tools 的子 Agent 才会拿到它.
    /// </summary>
    public SubAgentHost ForChild(AgentDescriptor descriptor) => new()
    {
        Depth = Depth + 1,
        ParentName = descriptor.Key,
        PersistentShell = PersistentShell,
        Workspace = Workspace,
        ConversationIdProvider = ConversationIdProvider,
        // ★ 2026-11-17:孙层完成任务也要回到**同一个**会话的收件箱——
        //   漏了这一行,孙的完成通知会落到 __default__ 分区,界面按当前会话读不到.
        SessionIdProvider = SessionIdProvider,
        NoticesRoot = NoticesRoot,
        ToolPool = ToolPool,
        DisabledTools = DisabledTools,
        StrictWhitelist = StrictWhitelist,
        AutoApproveAllTools = AutoApproveAllTools,
        Factory = Factory,
        Registry = Registry,
        Emitter = Emitter,
        DeniedKeys = DeniedKeys,
    };
}
