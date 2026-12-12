using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Newtonsoft.Json;
using Core.Services;

namespace Tools.Services;

public class TaskSchedulerService : ITaskSchedulerService
{
    // ★ 2026-10-28 路径铁律：定时任务配置放 {BaseDirectory}/TestStudio/scheduled_tasks.json
    private readonly string _filePath = Path.Combine(Core.Services.DataRoot.Resolve(), "scheduled_tasks.json");
    private List<ScheduledTask> _tasks = new();
    private readonly System.Timers.Timer _timer;
    private readonly Lazy<IAgentFactory> _agentFactory;
    private readonly IEventAggregator _ea;
    private readonly object _lock = new(); // 用于线程同步

    /// <summary>
    /// 轮询重入闸（0=空闲，1=上一轮还在跑）。
    /// <para><b>为什么必须有</b>：轮询间隔 10 秒，而一轮任务执行动辄几分钟。
    /// <c>Timer.Elapsed</c> 不管上一轮跑完没有都会继续触发 ⇒ 重叠轮次会并发拉 TaskAgent
    /// （两个 TaskAgent 抢同一个浏览器/同一批用例，结果互相污染，且两轮都往
    /// <c>scheduled_tasks.json</c> 写状态）。</para>
    /// </summary>
    private int _polling;

    /// <summary>
    /// 单次任务的总时限。跑一轮 55 条用例约 10 分钟，留足模型多轮与报告生成。
    /// <para>没有这条上限时，模型侧卡住（网络断、网关无响应）会让任务永远停在
    /// <c>Running</c>：既不重试也不报错，重复任务就此静默停摆。</para>
    /// </summary>
    private const int TaskTimeoutMinutes = 30;

    public TaskSchedulerService(Lazy<IAgentFactory> agentFactory, IEventAggregator ea)
    {
        _agentFactory = agentFactory;

        _ea = ea;

        // 1. 先从磁盘加载历史任务
        LoadTasks();

        // 2. 初始化定时器
        _timer = new System.Timers.Timer(10000); // 10秒扫描一次
        // ★ Elapsed 的处理器是 async void：里面的异常没有调用方接收，会直接逃到线程池
        //   （表现为"进程偶尔莫名崩溃/日志里只有 UnobservedTaskException"）。这里自己兜住。
        _timer.Elapsed += async (s, e) =>
        {
            try { await CheckAndExecuteTasks(); }
            catch (Exception ex)
            {
                try
                {
                    LogService.Instance.AddLog("Scheduler",
                        $"定时任务轮询异常（不影响已排任务）：{ex.Message}", "error");
                }
                catch { /* 记日志本身失败时不能再抛，否则 async void 又把异常丢回线程池 */ }
            }
        };
    }

    public void Start() => _timer.Start();

    // --- 补全的方法 ---

    /// <summary>
    /// 从 JSON 文件加载任务列表
    /// </summary>
    private void LoadTasks()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_filePath))
                {
                    _tasks = new List<ScheduledTask>();
                    return;
                }

                string json = File.ReadAllText(_filePath);
                _tasks = JsonConvert.DeserializeObject<List<ScheduledTask>>(json) ?? new List<ScheduledTask>();

                // 清理逻辑：如果软件关闭期间有任务过期了但还没执行，标记为失败或重置
                foreach (var task in _tasks.Where(t => t.Status == ScheduledTaskStatus.Running))
                {
                    task.Status = ScheduledTaskStatus.Waiting; // 重启后恢复为等待状态
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("Scheduler", $"加载任务列表失败: {ex.Message}", "error");
                _tasks = new List<ScheduledTask>();
            }
        }
    }

    /// <summary>
    /// 将任务列表持久化到磁盘
    /// </summary>
    private void SaveTasks()
    {
        lock (_lock)
        {
            try
            {
                string dir = Path.GetDirectoryName(_filePath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string json = JsonConvert.SerializeObject(_tasks, Formatting.Indented);
                File.WriteAllText(_filePath, json);
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("Scheduler", $"保存任务列表失败: {ex.Message}", "error");
            }
        }
    }

    /// <summary>
    /// 获取所有任务（返回副本以防遍历时被修改）
    /// </summary>
    public List<ScheduledTask> GetTasks()
    {
        lock (_lock)
        {
            return _tasks.ToList();
        }
    }

    /// <summary>
    /// 取消指定任务
    /// </summary>
    public bool CancelTask(string taskId)
    {
        lock (_lock)
        {
            var task = _tasks.FirstOrDefault(t => t.Id == taskId);

            // 只有等待中的任务可以取消
            if (task != null && task.Status == ScheduledTaskStatus.Waiting)
            {
                task.Status = ScheduledTaskStatus.Cancelled;
                SaveTasks();
                LogService.Instance.AddLog("Scheduler", $"任务已取消: {task.Name}", "info");
                return true;
            }
            return false;
        }
    }

    public string AddTask(string name, DateTime time, string toolName, object args, int intervalMinutes = 0)
    {
        var task = new ScheduledTask
        {
            Id = Guid.NewGuid().ToString("N").Substring(0, 8), // 简短ID方便AI识别
            Name = name,
            ScheduledTime = time,
            ToolName = toolName,
            ArgumentsJson = JsonConvert.SerializeObject(args),
            Status = ScheduledTaskStatus.Waiting,
            // ★ 2026-11-18：0 = 单次（旧行为），>0 = 每 N 分钟重复，执行完自动排下一次
            IntervalMinutes = Math.Max(0, intervalMinutes)
        };

        lock (_lock)
        {
            _tasks.Add(task);
            SaveTasks();
        }

        LogService.Instance.AddLog("Scheduler",
            task.IsRepeating
                ? $"AI 已创建重复任务: {name}（首跑 {time:G}，之后每 {task.IntervalMinutes} 分钟）"
                : $"AI 已创建定时任务: {name} (执行时间: {time:G})",
            "success");
        return task.Id;
    }

    private async Task CheckAndExecuteTasks()
    {
        // 上一轮还没跑完就跳过本次轮询：任务执行以分钟计，而轮询是 10 秒一次。
        // 不加这道闸，重叠轮次会并发拉 TaskAgent，抢同一台浏览器、往同一个状态文件写。
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            await CheckAndExecuteTasksCore();
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private async Task CheckAndExecuteTasksCore()
    {
        List<ScheduledTask> tasksToRun;

        lock (_lock)
        {
            var now = DateTime.Now;
            tasksToRun = _tasks.Where(t => t.Status == ScheduledTaskStatus.Waiting && t.ScheduledTime <= now).ToList();
        }

        foreach (var task in tasksToRun)
        {
            // 更新状态为运行中
            lock (_lock) { task.Status = ScheduledTaskStatus.Running; task.ExecutionTime = DateTime.Now; }
            SaveTasks();

            // 发布事件通知 UI 更新状态（比如变颜色）
            _ea.GetEvent<TaskStatusChangedEvent>().Publish(task);

            try
            {
                // ★★★ 2026-12-08（A2'）：**每次执行一个 run 作用域**。
                //   作用域内 StorageService 把报告类目录解析到 `TestReports/<runId>`，
                //   于是并发任务不再互相覆盖同名报告，且产物天然按 run 归档。
                //   只包"执行"这一段：任务排队/持久化不在作用域里（否则状态文件也会被当成产物）。
                var runId = TaskRunScope.NewRunId(task.Id, DateTime.Now);
                task.LastRunId = runId;

                using (TaskRunScope.Use(runId))
                {
                    // ★★ 2026-11-19：**不能只看"没抛异常"就记 Completed**。
                    //   SendAsync 返回的是模型的一句自然语言，不是工具结果 —— 工具返回
                    //   "错误：浏览器未就绪"、或"通过 11 / 失败 1"，旧实现照样记 Completed，
                    //   于是无人值守时用户每天看到绿灯、报告里却什么都没有。
                    //   结论判读收敛到 TaskOutcome.Parse（prompt 要求模型给 [TASK_OK]/[TASK_FAIL] 标记）。
                    var (ok, detail) = await ExecuteToolInternal(task.ToolName, task.ArgumentsJson);

                    lock (_lock)
                    {
                        task.Status = ok ? ScheduledTaskStatus.Completed : ScheduledTaskStatus.Failed;
                        task.LastResult = detail;
                    }
                }

                // 产物登记：把这次真正落过盘的目录里的文件记进任务账（"这一次跑出了什么"）
                RecordRunArtifacts(task, runId);
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    task.Status = ScheduledTaskStatus.Failed;
                    task.LastResult = $"执行异常: {ex.Message}";
                }
            }
            finally
            {
                // ★ 2026-11-18：重复任务排下一次。
                //   三个判据：
                //   ① **无论成功失败都要排** —— 否则一次环境故障（设备没开、口令过期）
                //      就把"每天跑"永久停掉，而故障恰恰是最常见的情况；
                //   ② 基准用「上次计划时间」而不是 now（见 ScheduledTask.NextOccurrence），
                //      否则一轮跑 9 分钟的套件每天往后漂 9 分钟；
                //   ③ 关机期间错过的点**跳过不补**，否则开机会连跑好几轮。
                //   重置 Status 前先留一份 LastStatus：Status 必须回到 Waiting 才会再次触发，
                //   但那样就丢失了"上一轮成功没有"。
                var next = task.NextOccurrence(DateTime.Now);
                if (next.HasValue)
                {
                    lock (_lock)
                    {
                        task.LastStatus = task.Status;
                        task.ScheduledTime = next.Value;
                        task.Status = ScheduledTaskStatus.Waiting;
                    }
                    LogService.Instance.AddLog("Scheduler",
                        $"任务[{task.Name}] 已排下一次：{next.Value:yyyy-MM-dd HH:mm}（上次 {task.LastStatus}）", "info");
                }

                SaveTasks();
                _ea.GetEvent<TaskStatusChangedEvent>().Publish(task);
            }
        }
    }

    /// <summary>
    /// 把本次 run 的产物登记进任务账（2026-12-08）。
    ///
    /// <para><b>为什么要有</b>：定时任务最常被追问的是"昨晚那轮的报告在哪"。此前只有一句
    /// <see cref="ScheduledTask.LastResult"/> 的自然语言，报告文件与哪一次执行对应、跑出了几个，
    /// 全靠人去目录里按时间猜。这里把 runId + 实际落盘文件记进 <see cref="TaskStateStore"/>，
    /// 于是"这一次跑出了什么"可查、可复算。</para>
    ///
    /// <para><b>失败不影响任务</b>：登记是审计增强，写不进去最多少一条记录，
    /// 不能让"报告已经生成成功"被判成失败。</para>
    /// </summary>
    private static void RecordRunArtifacts(ScheduledTask task, string runId)
    {
        try
        {
            var files = new List<string>();
            foreach (var dir in TaskRunScope.DirectoriesOf(runId))
            {
                if (!Directory.Exists(dir)) continue;

                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    if (files.Count >= TaskStateStore.MaxArtifactsPerStep) break;
                    files.Add(file);
                }
                if (files.Count >= TaskStateStore.MaxArtifactsPerStep) break;
            }

            var title = $"{task.Name}（{task.ToolName}）";
            TaskStateStore.Create(
                runId, title, kind: "scheduled",
                steps: [title],
                artifacts: files);

            TaskStateStore.SetStatus(
                runId,
                task.Status == ScheduledTaskStatus.Completed ? TaskRunStatus.Succeeded : TaskRunStatus.Failed,
                task.LastResult);

            LogService.Instance.AddLog("Scheduler",
                $"任务[{task.Name}] 本次产物 {files.Count} 个（run {runId}）", "info");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Scheduler",
                $"任务[{task.Name}] 产物登记失败（不影响执行结果）：{ex.Message}", "warning");
        }
        finally
        {
            // 进程长期运行，字典不能只增不减
            TaskRunScope.Forget(runId);
        }
    }

    private async Task<(bool Ok, string Result)> ExecuteToolInternal(string toolName, string argsJson)
    {
        var factory = _agentFactory.Value;

        // ★★ 2026-11-18：第三个参数 IsSkillsEnabled 必须为 true。
        //   skill 不是"被调用"的，而是**注入**到 Instructions 的（SkillService.BuildSkillContext）。
        //   为 false 时模型根本看不到任何 skill —— 定时任务里"按 sut-regression 的流程跑回归"
        //   这件事就无从谈起，只能照 prompt 里那个 toolName 硬调，等于把流程知识丢在门外。
        //   （第四个参数 McpEnabled 仍为 false：定时任务不该依赖外部 MCP 服务，那会引入网络不确定性。）
        // ★ 2026-11-18：无人值守 —— 需审批的工具在**装配期**就被剔除。
        //   否则审批请求没有人可点，任务会静默挂住（不报错、不超时、不留痕）。
        var taskAgent = factory.CreateChatAgent("TaskAgent", "你是任务调度专家", true, false,
            excludeApprovalRequiredTools: true);

        // 构建一个能让 Agent 明白要调用工具的 Prompt
        // ★ 2026-11-19：要求它以固定标记结尾 —— 结论判读靠标记，不靠猜自然语言。
        string prompt = $"[SYSTEM_TASK] 请立即调用工具 {toolName}，参数为 {argsJson}。\n"
                      + $"未配置、未就绪之类的前置问题也照实报告，不要假装执行过。\n{Core.Models.TaskOutcome.FormatInstruction}";

        // ★ 总时限：模型侧卡住时若没有上限，任务会永远停在 Running，
        //   重复任务就此静默停摆（不重试、不报错、不发通知）。
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(TaskTimeoutMinutes));

        // ★★ 2026-11-19：**整轮包进"无人值守"作用域**。
        //   产品 UI 一般是在的，不加这一层时 AskUser 会判成"有人"并真的弹窗 ——
        //   半夜弹一个"请选择方案"，没人点，白等满 120 秒超时。AsyncLocal 作用域只影响
        //   本次任务流，不会影响同时进行的用户对话（那个该弹还是要弹）。
        using var unattended = AskUserPolicy.EnterUnattended();
        try
        {
            var reply = await taskAgent.SendAsync(prompt, cts.Token);
            return Core.Models.TaskOutcome.Parse(reply);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 与终端超时同一口径：说清"可能还在跑"，别让用户直接重跑
            return (false, $"执行超时（{TaskTimeoutMinutes} 分钟）：任务可能仍在后台运行，"
                         + "也可能卡在模型调用上。先确认状态，不要直接重跑。");
        }
    }
}