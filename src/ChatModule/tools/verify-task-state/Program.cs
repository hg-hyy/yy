using System.IO;
using System.Linq;
using Core.Services;

// ─────────────────────────────────────────────────────────────────────────────
// 审计 P1-2 的门禁：长任务状态账（2026-11-18）
//
// 为什么单独一套：任务账的失效方式全是"静默"的——
// ① 缺第三态 ⇒ 崩溃那一步被记成失败 ⇒ 重跑重复副作用（或记成成功 ⇒ 谎报完成）；
// ② 写盘不原子 ⇒ 半截 JSON ⇒ 任务凭空消失；
// ③ 恢复不幂等 ⇒ 每次启动把状态再改一遍；
// ④ 工具没进四套表 ⇒ 模型根本拿不到它。
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0, fail = 0;

void Check(string name, bool ok, string hint = "")
{
    if (ok) { pass++; Console.WriteLine($"PASS {name}"); }
    else
    {
        fail++;
        Console.WriteLine($"FAIL {name}");
        if (!string.IsNullOrWhiteSpace(hint)) Console.WriteLine("     " + hint);
    }
}

string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "TestStudio.slnx")) && root.Length > 3)
    root = Path.GetDirectoryName(root)!;

string Read(string rel) => File.ReadAllText(Path.Combine(root, rel));

var storeSrc = Read("src/Core/Services/TaskStateStore.cs");
var versionSrc = Read("src/Core/Helpers/VersionStamp.cs");
var atomicSrc = Read("src/Core/Helpers/AtomicFile.cs");
var toolsSrc = Read("src/Agent/Tools/TaskTools.cs");
var factorySrc = Read("src/Agent/Services/AgentFactory.cs");
var factoryTools = Read("src/Agent/Tools/AgentFactoryTools.cs");
var modeCatalog = Read("src/ChatModule/ViewModels/ChatModeCatalog.cs");
var routing = Read("src/Agent/Tools/ToolRoutingCatalog.cs");
var panel = Read("src/ChatModule/ViewModels/ChatPanelViewModel.cs");

var tempRoot = Path.Combine(Path.GetTempPath(), "ts-vts-" + Guid.NewGuid().ToString("N")[..8]);
TaskStateStore.RootOverride = tempRoot;

try
{
    Console.WriteLine("── ① 状态与写盘 ────────────────────────────────────────────");

    Check("T1 有第三态 Interrupted（既非成功也非失败）",
        storeSrc.Contains("Interrupted,") && storeSrc.Contains("既不是成功也不是失败"),
        "没有第三态 ⇒ 崩溃那一步只能记成失败（重跑重复副作用）或成功（谎报完成）");

    // 2026-12-02：写盘从 store 里挪进了 VersionedFile（比版本 → 盖修订号 → 原子替换），
    // 所以这里要同时看两段：store 走的是那条路，原子性由 AtomicFile 保证。
    Check("T2 写盘是原子替换（tmp + File.Move overwrite）",
        storeSrc.Contains("VersionedFile.Write")
        && atomicSrc.Contains("File.Move(temp, destination, overwrite: true)"),
        "直接 File.WriteAllText ⇒ 半截 JSON ⇒ 任务凭空消失");

    Check("T3 一个任务一个文件，且有保留期与上限",
        storeSrc.Contains("public static string PathFor(string taskId)")
        && storeSrc.Contains("RetentionDays = 30")
        && storeSrc.Contains("MaxSteps = 50")
        && storeSrc.Contains("MaxArtifactsPerStep = 20"));

    Console.WriteLine();
    Console.WriteLine("── ② 真跑一遍：账要能回答「试过几次 / 留下什么」 ───────────");

    var id = "gate-" + Guid.NewGuid().ToString("N")[..6];
    var task = TaskStateStore.Create(id, "门禁任务", "s-gate", "gate", ["准备", "执行", "收尾"]);

    Check("T4 建账落了步骤且初始为待办",
        task.Steps.Count == 3 && task.Steps.All(s => s.Status == TaskStepStatus.Pending && s.Attempts == 0));

    TaskStateStore.BeginStep(id, "s1");
    TaskStateStore.BeginStep(id, "s1");   // 重入
    var afterBegin = TaskStateStore.Load(id)!;

    Check("T5 重入不重复计次（begin 两次仍是第 1 次）",
        afterBegin.Steps[0].Status == TaskStepStatus.Running && afterBegin.Steps[0].Attempts == 1);

    TaskStateStore.FailStep(id, "s1", "Timeout", "第一次超时", retryable: true);
    var afterRetry = TaskStateStore.Load(id)!;

    Check("T6 可重试的失败退回待办、整任务不判死",
        afterRetry.Steps[0].Status == TaskStepStatus.Pending
        && afterRetry.Steps[0].ErrorCode == "Timeout"
        && afterRetry.Status != TaskRunStatus.Failed);

    TaskStateStore.BeginStep(id, "s1");
    TaskStateStore.CompleteStep(id, "s1", ["D:/out/a.json"]);
    var afterDone = TaskStateStore.Load(id)!;

    Check("T7 完成留下产物与次数（这是日志推不出来的两件事）",
        afterDone.Steps[0].Status == TaskStepStatus.Succeeded
        && afterDone.Steps[0].Attempts == 2
        && afterDone.Steps[0].Artifacts.Contains("D:/out/a.json"));

    TaskStateStore.BeginStep(id, "s2");
    TaskStateStore.SetStatus(id, TaskRunStatus.Running);

    Console.WriteLine();
    Console.WriteLine("── ③ 重启恢复 ──────────────────────────────────────────────");

    int recovered = TaskStateStore.RecoverInterrupted();
    var afterRecover = TaskStateStore.Load(id)!;

    Check("T8 正在跑的任务被标成 Interrupted，且步骤退回待办并留标记",
        recovered >= 1
        && afterRecover.Status == TaskRunStatus.Interrupted
        && afterRecover.Steps[1].Status == TaskStepStatus.Pending
        && afterRecover.Steps[1].ErrorCode == "Interrupted",
        "只改任务不改步骤 ⇒ 那一步永远卡在 Running（BeginStep 的重入保护会挡住重试）");

    Check("T9 恢复幂等（再调一次不改动任何东西）", TaskStateStore.RecoverInterrupted() == 0);

    TaskStateStore.BeginStep(id, "s2");
    Check("T10 恢复后能继续跑，且次数接着数",
        TaskStateStore.Load(id)!.Steps[1].Attempts == 2
        && TaskStateStore.Load(id)!.Status == TaskRunStatus.Running);

    File.WriteAllText(TaskStateStore.PathFor("corrupt-" + id), "{ 半截");
    Check("T11 坏文件读成 null，不抛（读账不能带崩主流程）",
        TaskStateStore.Load("corrupt-" + id) is null);

    Console.WriteLine();
    Console.WriteLine("── ④ 工具与登记（漏一处 = 模型拿不到）──────────────────────");

    var toolText = Agent.Tools.TaskTools.TaskBegin("门禁工具任务", ["一步"]);
    Check("T12 TaskBegin 返回任务号与步骤概览",
        toolText.Contains("task-") && toolText.Contains("0/1 步完成"),
        toolText);

    Check("T13 不存在的任务，错误文案给出下一步（TaskBegin / TaskList）",
        Agent.Tools.TaskTools.TaskUpdate("task-nope", "done").Contains("TaskBegin")
        && Agent.Tools.TaskTools.TaskUpdate("task-nope", "done").Contains("TaskList"));

    Check("T14 四处登记齐全（构造 / 默认集 / 每轮挂载 / 面板锁定）",
        factoryTools.Contains("TaskTools.TaskBegin")
        && modeCatalog.Contains("\"TaskBegin\"")
        && routing.Contains("\"TaskBegin\"")
        && panel.Contains("\"TaskBegin\""),
        "漏一处 ⇒ 明明有却拿不到，且不报错");

    var versionMatch = System.Text.RegularExpressions.Regex.Match(modeCatalog, @"DefaultToolsVersion\s*=\s*(\d+)");
    int toolsVersion = versionMatch.Success ? int.Parse(versionMatch.Groups[1].Value) : 0;

    Check("T15 默认集版本跟着升（≥8，以后继续 +1）",
        toolsVersion >= 8,
        $"当前 {toolsVersion}：TaskBegin 是 v8 引入的");

    Check("T16 启动时做一次恢复（静态闸门，失败不影响装配）",
        factorySrc.Contains("TaskStateStore.RecoverInterrupted()")
        && factorySrc.Contains("_taskRecoveryDone")
        && factorySrc.Contains("不影响启动"));

    Check("T17 语义单测存在", File.Exists(Path.Combine(root, "Tests", "StudioTest", "TaskStateStoreTests.cs")));

    Console.WriteLine();
    Console.WriteLine("── ⑤ 跨源版本号：写回之前比 observedAt / version ────────────");

    // 场景：桌面端与 Web 宿主共用一个数据根，两边都在推进同一份账。
    var verId = "ver-" + Guid.NewGuid().ToString("N")[..6];
    TaskStateStore.Create(verId, "并发账", "s-gate", "gate", ["准备", "执行"]);

    var stale = TaskStateStore.Load(verId)!;      // A 读到第 1 版
    TaskStateStore.BeginStep(verId, "s1");        // B 推进了一步（A 看不到）
    stale.Title = "过期的写回";

    Check("T18 旧快照写回被拒，磁盘上保留别人那份",
        !TaskStateStore.Save(stale)
        && TaskStateStore.Load(verId)!.Title == "并发账"
        && TaskStateStore.Load(verId)!.Steps[0].Status == TaskStepStatus.Running,
        "接受旧快照 ⇒ 最后写赢：别人的推进被静默抹掉（原来就是这样，一个字都不报）");

    var json = File.ReadAllText(TaskStateStore.PathFor(verId));

    Check("T19 落盘带 revision / observedAt / owner（比对与判活都要）",
        json.Contains("\"revision\"") && json.Contains("\"observedAt\"")
        && json.Contains("\"owner\"") && json.Contains("\"pid\""),
        "没有 revision 就只能比时间；没有 owner 就分不清「上次崩了」和「别人正在跑」");

    var liveId = "live-" + Guid.NewGuid().ToString("N")[..6];
    TaskStateStore.Create(liveId, "别人在跑", "s-gate", "gate", ["准备"]);
    TaskStateStore.BeginStep(liveId, "s1");

    // 把 owner 改成"另一个进程"（直接改盘，等价于另一个进程写下的账）
    var liveNode = System.Text.Json.Nodes.JsonNode
        .Parse(File.ReadAllText(TaskStateStore.PathFor(liveId)))!.AsObject();
    liveNode["owner"] = new System.Text.Json.Nodes.JsonObject
    {
        ["pid"] = Core.Helpers.ProcessIdentity.Current.Pid + 1,
        ["startedAt"] = DateTime.Now.AddMinutes(-5),
    };
    File.WriteAllText(TaskStateStore.PathFor(liveId), liveNode.ToJsonString());

    TaskStateStore.ProcessAliveOverride = _ => true;
    try { TaskStateStore.RecoverInterrupted(); }
    finally { TaskStateStore.ProcessAliveOverride = null; }

    Check("T20 另一个活进程正在跑的任务不被判成中断",
        TaskStateStore.Load(liveId)!.Status == TaskRunStatus.Running,
        "错判 ⇒ 模型读到「结果未知，重跑前先核实产物」，把副作用重做一遍");

    TaskStateStore.ProcessAliveOverride = _ => false;
    try { TaskStateStore.RecoverInterrupted(); }
    finally { TaskStateStore.ProcessAliveOverride = null; }

    Check("T21 持有者进程没了就照旧恢复（不是一律不敢动）",
        TaskStateStore.Load(liveId)!.Status == TaskRunStatus.Interrupted,
        "只会跳过活进程；进程真没了还不敢恢复 ⇒ 任务永久卡在 Running");

    Check("T22 冲突之后重读重放（Mutate 有重试上限，不是直接覆盖）",
        storeSrc.Contains("MaxMutateAttempts")
        && storeSrc.Contains("WriteOutcome.Conflict")
        && storeSrc.Contains("VersionedFile.Write")
        && versionSrc.Contains("current.Revision == expected.Revision"),
        "撞上冲突就放弃 ⇒ 两边的推进只留一边；直接覆盖 ⇒ 就是本门禁要防的那个 bug");

    var verTests = Path.Combine(root, "Tests", "StudioTest", "TaskStateVersionTests.cs");
    Check("T23 版本比对的语义单测存在", File.Exists(verTests));

    // ── T24/T25 业务接线（2026-12-02，审计 C3 的后半条）──────────────────────
    var runVm = Read("src/TestModule/ViewModels/TestRunViewModel.cs");
    var runLedger = Read("src/TestModule/Execution/TestRunLedger.cs");

    Check("T24 用例执行接账：一处建账、四条退出路径都结清",
        // 建账必须在抢到 test-exec 之后：没抢到 = 根本没开始跑
        runVm.IndexOf("TryAcquire(\"test-exec\"", StringComparison.Ordinal) >= 0
        && runVm.IndexOf("TryAcquire(\"test-exec\"", StringComparison.Ordinal)
           < runVm.IndexOf("TestRunLedger.Start(", StringComparison.Ordinal)
        && runVm.Contains("TestRunLedger.Cancel(_runTaskId")
        && runVm.Contains("TestRunLedger.Finish(_runTaskId, ok: false")
        && runVm.Contains("TestRunLedger.Finish(_runTaskId, ok: true)")
        && runVm.Contains("TestRunLedger.Skip(_runTaskId, TestRunLedger.PhaseCases"),
        "只建账不结账 ⇒ 账永远 Running，下次启动被恢复成 Interrupted；" +
        "被停止的那轮记成「逐条执行已完成」⇒ 用户以为剩下的是没测而不是没跑");

    Check("T25 进度用 TaskStep.Note 覆盖写（不是 artifacts 追加）",
        storeSrc.Contains("public static bool SetStepNote(")
        && storeSrc.Contains("[JsonPropertyName(\"note\")]")
        && runLedger.Contains("TaskStateStore.SetStepNote(")
        && runVm.Contains("done % 5 == 0")
        && !runLedger.Contains("AddArtifact(taskId!, StepId(phase), $\"已跑"),
        "进度塞 artifacts ⇒ 20 条上限会把最新一条挤掉（最需要的恰好丢掉）；" +
        "每条用例都写一次 ⇒ 每条一次 CAS 全量重写账文件");

    Console.WriteLine();
    Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
    return fail == 0 ? 0 : 1;
}
finally
{
    try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
    TaskStateStore.RootOverride = null;
    TaskStateStore.ResetForTests();
}
