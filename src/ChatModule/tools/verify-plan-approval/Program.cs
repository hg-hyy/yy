using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Core.Models;

// ─────────────────────────────────────────────────────────────────────────────
// 无人值守 L2 第 1 项的门禁:方案审核闸门必须有界(2026-11-18)
//
// 它防的不是"功能少一个",而是**整条链静默停住**:
// ① 审核端口裸 await ⇒ 人不在场时永不返回(不报错,不超时,不留痕);
// ② Dispatcher.Invoke ⇒ 弹窗把调用线程钉住,外层超时永远没机会执行;
// ③ 超时放行却不标来源 ⇒ "人点的通过"与"没人回答"同形,下游一律当已评审;
// ④ 默认改成自动放行 ⇒ 人工审核这个承诺被悄悄去掉.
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

var policy = Read("src/Core/Models/PlanApprovalPolicy.cs");
var service = Read("src/Agent/Services/GenerateService.cs");
var vm = Read("src/TestStudio/ViewModels/ApprovalViewModel.cs");
var xaml = Read("src/TestStudio/Views/ApprovalView.xaml");
var workflow = Read("src/Agent/Workflow/GenerationWorkflow.cs");
var decisionModel = Read("src/Core/Models/AgentModels.cs");
var doc = Read("docs/agent-audit-framework-2026-11-17.md");

Console.WriteLine("── ① 策略本身：默认等人、有上限、严格模式不放宽 ────────────");

Check("P1 默认模式是 ask（不是 auto）",
    PolicyDefaultIs("DefaultMode", "PlanApprovalMode.Ask"),
    "默认自动放行 = 把「人工审核」这个承诺悄悄去掉");

Check("P2 默认超时是 300s（短了会把正常审阅误判成无人）",
    PolicyDefaultIs("DefaultTimeoutSeconds", "300"));

Check("P3 超时夹取：0/负数回默认，过大有上限",
    CallClamp(0) == 300 && CallClamp(-5) == 300 && CallClamp(999_999) == 86_400 && CallClamp(1) == 1);

Check("P4 认不出的模式值回安全侧（ask），不是 auto",
    PlanApprovalPolicy.ParseMode("乱写") == PlanApprovalMode.Ask
    && PlanApprovalPolicy.ParseMode(null) == PlanApprovalMode.Ask);

Console.WriteLine();
Console.WriteLine("── ② 等待语义：真跑三条路径（含验收判据） ──────────────────");

// 验收判据:模拟无人(弹窗永不返回)⇒ 30s 内必须返回,且带来源
PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Ask, timeoutSeconds: 2);
var sw = Stopwatch.StartNew();
var (timeoutDecision, timeoutSource) = await PlanApprovalPolicy.WaitAsync(
    (_, _) => new TaskCompletionSource<HumanDecision?>().Task);
sw.Stop();

Check("P5 【验收】模拟无人：2s 超时内返回（旧实现永不返回，实测 < 30s）",
    sw.Elapsed < TimeSpan.FromSeconds(30),
    $"实测 {sw.Elapsed.TotalSeconds:F1}s");

Check("P6 【验收】超时放行且来源标成 timeout（可与人点的通过区分）",
    timeoutDecision.Approved && timeoutSource == ApprovalSource.Timeout
    && timeoutDecision.ApprovalSource == "timeout",
    $"approved={timeoutDecision.Approved} source={timeoutDecision.ApprovalSource}");

PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Auto);
bool prompted = false;
var autoSw = Stopwatch.StartNew();
var (autoDecision, autoSource) = await PlanApprovalPolicy.WaitAsync((_, _) =>
{
    prompted = true;
    return Task.FromResult<HumanDecision?>(null);
});
autoSw.Stop();

Check("P7 auto 模式不弹窗、立即返回、来源 auto",
    !prompted && autoSource == ApprovalSource.Auto && autoDecision.Approved
    && autoSw.Elapsed < TimeSpan.FromSeconds(1),
    $"prompted={prompted} source={autoSource} 耗时={autoSw.Elapsed.TotalMilliseconds:F0}ms");

PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Block, timeoutSeconds: 1);
var (blockDecision, blockSource) = await PlanApprovalPolicy.WaitAsync(
    (_, _) => new TaskCompletionSource<HumanDecision?>().Task);

Check("P8 block 模式超时不放行（要人签字的场景不能被偷偷放宽）",
    !blockDecision.Approved && blockSource == ApprovalSource.Blocked);

PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Ask, timeoutSeconds: 30);
var (humanDecision, humanSource) = await PlanApprovalPolicy.WaitAsync((_, _) =>
    Task.FromResult<HumanDecision?>(new HumanDecision { Approved = true, ApprovalSource = "human" }));

Check("P9 真人通过原样返回（不被策略改写）",
    humanDecision.Approved && humanSource == ApprovalSource.Human);

PlanApprovalPolicy.ConfigureForTests(PlanApprovalMode.Ask, timeoutSeconds: 30);
var noChannel = await PlanApprovalPolicy.WaitAsync(prompt: null);
Check("P10 无 UI 宿主（headless/门禁）按无人处理，不返回「继续等」",
    noChannel.Source == ApprovalSource.Timeout && noChannel.Decision.Approved);

using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
bool cancelledProperly = false;
try
{
    await PlanApprovalPolicy.WaitAsync((_, _) => new TaskCompletionSource<HumanDecision?>().Task, cts.Token);
}
catch (OperationCanceledException) { cancelledProperly = true; }

Check("P11 取消抛 OperationCanceledException（不能伪造成「无人值守放行」）", cancelledProperly);

Console.WriteLine();
Console.WriteLine("── ③ 标记与状态：放行必须留痕，人工通过要能清掉 ──────────");

var marked = PlanApprovalPolicy.PrependMarker("# 方案\n正文", ApprovalSource.Timeout, new DateTime(2026, 11, 18, 3, 0, 0));
var markedTwice = PlanApprovalPolicy.PrependMarker(marked, ApprovalSource.Timeout, new DateTime(2026, 11, 18, 4, 0, 0));

Check("P12 标记写在文档头且幂等（重复调用不插两份）",
    marked.StartsWith("> ⚠ ") && markedTwice == marked && marked.Contains(PlanApprovalPolicy.UnreviewedMarker),
    markedTwice.Split(PlanApprovalPolicy.UnreviewedMarker).Length - 1 == 2
        ? "标记出现两次：幂等被破坏，方案头会越跑越长"
        : "");

Check("P13 人工通过会清掉遗留标记（否则等于对读者说谎）",
    !PlanApprovalPolicy.PrependMarker(marked, ApprovalSource.Human, DateTime.Now)
        .Contains(PlanApprovalPolicy.UnreviewedMarker));

Console.WriteLine();
Console.WriteLine("── ④ 接线：三处必须同时成立 ──────────────────────────────");

Check("P14 GenerateService 的审核端口走策略，不再裸 await",
    service.Contains("PlanApprovalPolicy.WaitAsync(")
    && !Regex.IsMatch(service, @"return\s+await\s+tcs\.Task\s*;"),
    "裸 await tcs.Task 就是「人不在场时整链停住」的根因");

// ★ 2026-12-12：弹窗调度已从裸 Dispatcher.BeginInvoke 抽到 UiThread.Run（内部 ctx.Post，
//   仍是非阻塞派发）。断言跟着换锚点：看 GenerateService 用 UiThread.Run、
//   且 UiThread.Run 用的是 Post 而不是 Send —— 行为判据不变（调用线程不能被钉住）。
var uiThread = Read("src/Core/Helpers/UiThread.cs");   // 这个套件没有 CodeOnly，直接读原文
Check("P15 弹窗走非阻塞派发（Post 语义；同步 Invoke 会把调用线程钉住，超时永远不生效）",
    service.Contains("UiThread.Run(")
    && !Regex.IsMatch(service, @"Dispatcher\.Invoke\s*\(")
    && Regex.IsMatch(uiThread, @"ctx\.Post\s*\("),
    "同步 Invoke 下，外层 Task.WhenAny 拿不到执行机会");

Check("P16 弹窗自己也会到点关闭（服务侧放弃等待后窗口不能留在屏幕上）",
    vm.Contains("RequestClose.Invoke") && vm.Contains("countdownTimer")
    && vm.Contains("ApprovalSource = \"timeout\""),
    "只有窗口自己知道怎么关；服务侧只能放弃等待");

Check("P17 倒计时可见（自动放行不能悄悄发生）",
    xaml.Contains("{Binding AutoPassHint}") && vm.Contains("AutoPassHint"));

Check("P18 超时/自动放行把标记写进内容本身（不只写日志）",
    Regex.IsMatch(service, @"PrependMarker\(package\.Content"));

Check("P19 方案保存时按来源置状态：人工=Approved，其余=Review",
    service.Contains("DocStatus.Approved : DocStatus.Review"));

Check("P20 每次生成前重置来源（否则上一轮的 timeout 会泄漏到这一轮）",
    Regex.IsMatch(service, @"GenerateTestPlan[\s\S]{0,400}_lastPlanApprovalSource\s*=\s*PlanApprovalPolicy\.SourceToString\(ApprovalSource\.Human\)"));

Check("P21 HumanDecision 带 ApprovalSource（只有布尔值时两者同形）",
    decisionModel.Contains("public string ApprovalSource"));

Check("P22 无审核通道的自动放行也标来源（runner 的兜底分支）",
    workflow.Contains("ApprovalSource = PlanApprovalPolicy.SourceToString(ApprovalSource.Auto)"));

Check("P23 配置文件可运维（logs/plan-approval.txt + 环境变量覆盖）",
    policy.Contains("plan-approval.txt") && policy.Contains("TESTSTUDIO_PLAN_APPROVAL_MODE"));

Check("P24 审计文档记录了这一项的边界与用法", doc.Contains("plan-approval.txt"));

Check("P25 工具返回里也说明「未审核」（只写方案头，Agent 会照常汇报「已生成」）",
    service.Contains("该方案未经人工审核"),
    "用户看到的往往是工具返回摘要，而不是方案正文");

PlanApprovalPolicy.ResetForTests();

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
return fail == 0 ? 0 : 1;

bool PolicyDefaultIs(string member, string value)
    => Regex.IsMatch(policy, $@"public\s+const\s+[\w\.]+\s+{member}\s*=\s*{Regex.Escape(value)}\s*;");

int CallClamp(int input) => PlanApprovalPolicy.Clamp(input);
