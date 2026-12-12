using System.Text.RegularExpressions;

// ─────────────────────────────────────────────────────────────────────────────
// 审计 P0-1 的门禁:副作用工具的幂等账本(2026-11-17)
//
// 为什么单独一套:账本被绕过**不会报错**,只会让"重放做两遍"悄悄复活.
// 这里钉住装配与位置;语义(三态措辞,重启后回放,超长截断)由 ToolEffectIdempotencyTests 覆盖.
// 语义层面(三态措辞,重启后回放,超长截断)由 ToolEffectIdempotencyTests 覆盖.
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

var store = Read("src/Agent/Middlewares/ToolEffectStore.cs");
var mw = Read("src/Agent/Middlewares/AgentMiddlewares.cs");
var ledger = Read("src/Agent/Middlewares/ToolEffectLedger.cs");
var tables = Read("src/Agent/Middlewares/ReadOnlyCallCache.cs");
var planMode = Read("src/Core/Models/AgentPlanMode.cs");

Console.WriteLine("── ① 会话 id 取法（2026-12-04）──────────────────────────────");

// ★★★ 2026-12-04（P0-1 补刀）：会话 id 只允许一个取法。
//   2026-11-30 引入 AgentSessionScope 后，迁移只做了中间件与上下文笔记两处，
//   工具侧（只读命令授权 / 死信 / 任务账）仍在读进程级静态 —— 而流式入口又没建作用域，
//   于是桌面/Web 主路径上"作用域优先"全部失效，A 会话的只读批准会被 B 会话命中。
//   这条门禁扫的是**整个 src/Agent**：任何人再抄一遍 `Scope.Current ?? 全局` 都会红。
var legacyIdOffenders = new List<string>();
var agentRoot = Path.Combine(root, "src", "Agent");
foreach (var file in Directory.GetFiles(agentRoot, "*.cs", SearchOption.AllDirectories))
{
    var dir = Path.GetDirectoryName(file) ?? "";
    if (dir.Contains(Path.DirectorySeparatorChar + "obj") || dir.Contains(Path.DirectorySeparatorChar + "bin")) continue;

    foreach (var raw in File.ReadLines(file))
    {
        var line = raw.TrimStart();
        if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith("*", StringComparison.Ordinal)) continue;
        if (line.Contains("AgentPlanMode.CurrentSessionId", StringComparison.Ordinal))
            legacyIdOffenders.Add(Path.GetFileName(file) + ": " + line.Trim());
    }
}

Check("I14 会话 id 只有 AgentSessionScope.Effective 一个取法（禁止再直接读进程级静态）",
    legacyIdOffenders.Count == 0,
    "残留 " + legacyIdOffenders.Count + " 处：" + string.Join(" | ", legacyIdOffenders.Take(3)));

// ★★★ 2026-12-04：光有统一取法不够 —— 作用域必须真的被建立。
//   流式入口漏建作用域是这条链路上最隐蔽的一环：所有"作用域优先"的代码看起来都对，
//   运行期 Scope.Current 恒为 null，于是静默退回全局。
var agentServiceSrc = Read("src/Agent/Services/AgentService.cs");
var scopeUseCount = Regex.Matches(agentServiceSrc, @"AgentSessionScope\.Use\(").Count;
// ★★★ 2026-12-04（P0-2 循环合一）：只剩一个 run 外壳（SendStreamingImplAsync），
//   非流式走它 ⇒ **恰好一处**。旧断言要两处，那是双主循环时代的形状；
//   现在多一处反而说明又分叉了（而分叉的那条会静默丢掉作用域）。
Check("I15 唯一 run 外壳建立会话作用域（AgentSessionScope.Use 恰好 1 处）",
    scopeUseCount == 1,
    "找到 " + scopeUseCount + " 处：0 = 作用域丢了（记账与授权全部退回进程级静态），"
    + ">1 = 又长出第二条外壳");

// ★★★ 2026-12-04（P0-3 批次并行）：开关与让路闸必须成对存在。
//   只开开关 ⇒ 写工具并行，共享 page / 引擎单例会炸；
//   只加闸不开开关 ⇒ 白名单形同虚设（框架仍然全串行），性能问题看起来"修了其实没修"。
var factorySrc = Read("src/Agent/Services/AgentFactory.cs");
Check("I16 批次并行：框架开关打开，且中间件有逐工具让路闸",
    factorySrc.Contains("AllowConcurrentInvocation = true")
    && mw.Contains("ToolConcurrencyGate.EnterAsync")
    && File.Exists(Path.Combine(root, "src", "Agent", "Middlewares", "ToolConcurrencyGate.cs")),
    "两半缺一：要么并行裸奔（数据竞争），要么白名单不起作用（仍然全串行）");

Console.WriteLine("── ② 账本本身 ──────────────────────────────────────────────");

Check("I1 键 = 会话 id + callId（换新 callId 是新意图，不拦）",
    store.Contains("SessionKey") && store.Contains("callId.Trim()")
    && store.Contains("public static ToolEffectEntry? Lookup(string? sessionId, string? callId)"),
    "只按 callId 会把两个会话里的同名调用串成一条");

Check("I2 执行前记 intent、执行后记 outcome（effect sandwich 的两头都在）",
    store.Contains("RecordIntent") && store.Contains("RecordOutcome")
    && store.Contains("\"e\":\"intent\"") && store.Contains("\"e\":\"outcome\""));

Check("I3 追加写 + 刷盘（崩溃后能读到「做过」这条，才谈得上不重复）",
    store.Contains("FileMode.Append") && store.Contains("Flush(flushToDisk: true)"),
    "读改写整份 JSON ⇒ 半截文件就是静默清空（本项目已经栽过一次）");

Check("I4 三种命中的措辞分开（做过 / 没执行 / 状态未知）",
    store.Contains("不要重复执行") && store.Contains("没有执行") && store.Contains("状态未知"),
    "把「没批」说成「做过」会让模型以为活干完了；把「未知」说成「失败」会让它重跑");

Check("I5 保留期与结果上限都有界",
    store.Contains("RetentionDays = 7") && store.Contains("MaxStoredResultChars = 64_000"));

Console.WriteLine();
Console.WriteLine("── ② 接线：位置与范围 ────────────────────────────────────");

int intentAt = mw.IndexOf("ToolEffectStore.RecordIntent", StringComparison.Ordinal);
int execAt = mw.IndexOf("// 执行工具", StringComparison.Ordinal);

Check("I6 intent 在**执行之前**记（否则崩溃窗口里没有任何痕迹）",
    intentAt > 0 && execAt > intentAt,
    "放在 next 之后 ⇒ 副作用已经发生、账本却还是空的");

Check("I6b 正常路径**不做静默跳过**（供应商会复用 call_1 这类编号）",
    !mw.Contains("return ToolEffectStore.ReplayText")
    && !mw.Contains("idempotent: replayed"),
    "静默跳过 ⇒ 模型以为干了、其实没干，比重复执行更难发现");

Check("I6c 崩溃恢复时按账本回放**真实结果**，而不是一律「状态未知」",
    Read("src/Agent/Services/AgentService.cs").Contains("ToolEffectStore.Lookup(sid, call.CallId)")
    && Read("src/Agent/Services/AgentService.cs").Contains("ToolEffectStore.RecoveredText(entry)")
    && store.Contains("[已恢复]"), 
    "只知道「有调用没结果」时，模型要么重跑（做两遍）要么卡住（其实已经做完了）");

Check("I7 只对明确有副作用的工具记账（只读走同参短路，未知不拦）",
    mw.Contains("ToolEffectLedger.Classify(functionName) == ToolEffect.SideEffect"),
    "对所有工具记账 ⇒ AskUser/RequestTools 这类会被回放成旧答案");

Check("I8 成功路径与异常路径都记 outcome",
    Regex.Matches(mw, "RecordOutcome\\(").Count >= 2
    && mw.Contains("executed: true, ok: false, result: ex.Message"),
    "只在成功时记 ⇒ 超时（命令其实已跑）会被当成没执行，重放就做第二遍");

Check("I9 会话 id 复用既有委托，不新造一个 provider",
    planMode.Contains("public static string? CurrentSessionId")
    // ★★★ 2026-12-04：取法收敛到 AgentSessionScope.Effective（作用域优先、全局兜底）。
    //   断言从「中间件里出现静态 id」改为「出现统一入口且不再直接读静态」——
    //   否则下一次有人再抄一遍 `Scope.Current ?? 全局`，这条门禁照样绿。
    && mw.Contains("AgentSessionScope.Effective")
    && !mw.Contains("Core.Models.AgentPlanMode.CurrentSessionId")
    && mw.Contains("AccountingSessionId()")
    && !mw.Contains("SetSessionIdProvider("),
    "两个 provider 必然不同步：切会话后一个变了、另一个还指着旧会话；"
    + "少了作用域优先那一步 ⇒ 并发会话下账记到别人头上（不报错，只是记错人）");

Check("I10 被拒（用户没批）记为「没执行」，不记为「做过」",
    mw.Contains("LooksDenied") && mw.Contains("executed: !denied"));

Console.WriteLine();
Console.WriteLine("── ③ 与既有副作用口径一致 ────────────────────────────────");

Check("I11 副作用判据仍只有一处（复用 ToolEffectLedger，不新写一张表）",
    mw.Contains("ToolEffectLedger.Classify") && ledger.Contains("ReadOnlyCallCache.IsMutating"),
    "再抄一份表必然漂移，而漂移代价是「多一次重复副作用」");

Check("I13 危险工具真的在副作用表里（未登记 = 静默失效）",
    new[]
    {
        "RemoteHostExec", "RemoteHostCopy",            // 远程执行/传输
        "SosDelete", "SosRename", "SosCheckOutFile",   // 文档库写
        "ScheduleTask", "CreateSchedule",              // 定时任务
        "ForceStepPass", "ProceedToNextStep",          // 执行状态机
        "BrowserClick", "BrowserEval",                 // 浏览器动作
    }.All(n => tables.Contains($"\"{n}\"")),
    "未登记 ⇒ ① 超时后自动重跑一次 ② 账本不覆盖 ⇒ 崩溃恢复不知道做没做过");

Check("I12 单测存在（语义层由测试兜，不靠门禁读代码）",
    File.Exists(Path.Combine(root, "Tests", "StudioTest", "ToolEffectIdempotencyTests.cs")));

// ─────────────────────────────────────────────────────────────────────────────
// ④ 阶段一第 2 条:退避重试 + 死信队列(DLQ)
//    为什么同一套门禁:它与账本共用"什么算失败/什么算副作用"两套判据,
//    拆成两套一定漂移 —— 漂移代价是"重试了不该重试的"或"失败了没人知道".
// ─────────────────────────────────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── ④ 退避与死信 ──────────────────────────────────────────");

var dead = Read("src/Agent/Middlewares/DeadLetterStore.cs");
var retry = Read("src/Agent/Middlewares/ToolRetryPolicy.cs");
var tools = Read("src/Agent/Tools/AgentFactoryTools.cs");
var builtin = Read("src/Agent/Tools/BuiltinTools.cs");
var modeCatalog = Read("src/ChatModule/ViewModels/ChatModeCatalog.cs");
var routing = Read("src/Agent/Tools/ToolRoutingCatalog.cs");
var panel = Read("src/ChatModule/ViewModels/ChatPanelViewModel.cs");

Check("D1 退避表是 1s/5s/30s，且次数由表长推出来（不各写一份）",
    retry.Contains("[1_000, 5_000, 30_000]") && retry.Contains("DelaysMs.Length + 1"),
    "两处各写一份必然错配：退避涨到 30 秒了，却只试两次");

Check("D2 有副作用的工具默认不自动重试（超时常常是「已经跑了」）",
    mw.Contains("(!mutating || retryOptions.MutatingRetry)"),
    "把 Timeout 当「没执行」直接重跑 ⇒ 写两遍文件 / 跑两遍部署");

Check("D3 退避可取消（用户点停止后不许继续试）",
    mw.Contains("await ToolRetryPolicy.DelayAsync(attempt, cancellationToken)")
    && mw.Contains("catch (OperationCanceledException)"),
    "用 Task.Delay 不带令牌 ⇒ 停止按钮失效 30 秒");

Check("D4 死信只收「值得重来但这次不该再试」的（failure.Retryable）",
    mw.Contains("if (failure.Retryable && !cancellationToken.IsCancellationRequested)")
    && mw.Contains("DeadLetterStore.Record("),
    "参数错 / 要登录 / 被限流也进死信 ⇒ 队列变垃圾场，模型不再看它");

Check("D5 同一工具 + 同一参数只留一条，次数取最大",
    dead.Contains("Math.Max(attempts, existing?.Attempts ?? 0)") && dead.Contains("IdFor"),
    "按 callId 记账 ⇒ 每次调用都新开一条，列表刷成几十条");

Check("D6 成功即销账（不指望模型记得清理）",
    mw.Contains("DeadLetterStore.TryResolve(") && dead.Contains("\"e\":\"resolved\""),
    "死信只增不减 ⇒ 用户看到一堆早就办完的事");

Check("D7 死信追加写 + 刷盘（崩溃后仍查得到）",
    dead.Contains("FileMode.Append") && dead.Contains("Flush(flushToDisk: true)"));

Check("D8 存档参数有上限（死信是重投凭证，不是结果归档）",
    dead.Contains("MaxStoredArgsChars = 4_000") && dead.Contains("Cap("),
    "不截断 ⇒ 一次 rg 的全量参数把日志目录撑爆");

Check("D9 回给模型的文案说清「怎么重投」与「先核实」",
    mw.Contains("[dead-letter]") && mw.Contains("ListDeadLetters") && mw.Contains("不要盲目重跑"),
    "只说「已记入死信」⇒ 模型不知道该去查，等于没记");

Check("D10 读取入口四处都登记了（漏一处 = 面板没有 = 模型说没这个工具）",
    tools.Contains("BuiltinTools.ListDeadLetters")
    && modeCatalog.Contains("\"ListDeadLetters\"")
    && routing.Contains("\"ListDeadLetters\"")
    && panel.Contains("nameof(BuiltinTools.ListDeadLetters)"),
    "构造 / 默认勾选 / 每轮挂载 / 面板锁定 是四套表");

var versionMatch = Regex.Match(modeCatalog, @"DefaultToolsVersion\s*=\s*(\d+)");
int toolsVersion = versionMatch.Success ? int.Parse(versionMatch.Groups[1].Value) : 0;

Check("D11 默认集版本跟着升（不升 ⇒ 老配置永远看不到新工具）",
    toolsVersion >= 7,
    $"当前 {toolsVersion}：ListDeadLetters 是 v7 引入的；以后每加一个默认工具都要继续 +1");

Check("D12 语义测试存在", File.Exists(Path.Combine(root, "Tests", "StudioTest", "DeadLetterTests.cs")));

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
return fail == 0 ? 0 : 1;
