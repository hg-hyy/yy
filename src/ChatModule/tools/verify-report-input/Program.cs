using System.IO;
using System.Linq;
using Core.Models;
using Core.Services;

// ─────────────────────────────────────────────────────────────────────────────
// 报告免 UI 选择 的门禁(2026-11-18,L2 第 4 项)
//
// 它防的是三类"有数据却出不了报告 / 出了报告却说错数据":
// ① 报告只认 UI 选择集 ⇒ 无人值守时没人点那两下,明明跑完了也说"请先选择执行结果";
// ② "最新一批"取错口径 ⇒ 报告写的是上周那次执行;
// ③ 方案配错 ⇒ 章节结构套到另一份需求上,结论与范围对不上,而且看不出来.
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0, fail = 0;

void Check(string name, bool ok, string? hint = null)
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

var service = Read("src/Agent/Services/GenerateService.cs");
var resolver = Read("src/Core/Services/ReportInputResolver.cs");
var doc = Read("docs/agent-audit-framework-2026-11-17.md");

var T0 = new DateTime(2026, 11, 18, 1, 0, 0, DateTimeKind.Local);

TestPlan Plan(string name, string id, DateTime modified, string? content = null) => new()
{
    Id = id,
    Name = name,
    Content = content ?? "# 方案",
    LastModifiedDate = modified,
};

TestCase Run(string id, string name, DateTime modified, string? planId = null) => new()
{
    Id = id,
    Name = name,
    LastModifiedDate = modified,
    TestPlanId = planId,
};

Console.WriteLine("── ① 接线：工具不再强制「先选中」 ────────────────────────────");

Check("R1 工具走统一解析器（判定不再散在工具里）",
    service.Contains("ReportInputResolver.Resolve("));

Check("R2 旧的「必须先选方案/执行结果」硬门槛已移除",
    !service.Contains("if (snapshot.TestPlan == null) return \"错误：请先选择测试方案。\"")
    && !service.Contains("请先选择至少一个测试执行结果"));

Check("R3 工具暴露 runIds / latest / planName（无人值守要能指定或兜底）",
    service.Contains("string? runIds = null") && service.Contains("bool latest = false") && service.Contains("string? planName = null"));

Check("R4 返回里带「数据来源」（报告说的是哪批数据，必须写出来）",
    service.Contains("数据来源："));

Check("R5 未人工审核的方案要传染到报告提示（与 L2 第 1 项同口径）",
    service.Contains("PlanApprovalPolicy.UnreviewedMarker") && service.Contains("未人工审核"));

Console.WriteLine();
Console.WriteLine("── ② 真跑解析：四条主路径 ────────────────────────────────");

var plans = new[] { Plan("功能方案", "p1", T0), Plan("性能方案", "p2", T0) };
var runs = new[]
{
    Run("run-old", "[测试结果]上周", T0, "p1"),
    Run("run-new", "[测试结果]今晚", T0.AddDays(1), "p2"),
};

var byLatest = ReportInputResolver.Resolve(null, null, plans, runs, latest: true);
Check("R6 latest 取最新一批（不是第一份，也不是全部）",
    byLatest.IsUsable && byLatest.Results.Single().Id == "run-new",
    byLatest.Describe());

Check("R7 方案跟随执行结果引用（run-new → p2），不取「最新方案」",
    byLatest.Plan?.Id == "p2",
    $"实际 {byLatest.Plan?.Name}");

var byId = ReportInputResolver.Resolve(null, null, plans, runs, runIds: "run-old");
Check("R8 runIds 可按 Id 精确指定（报告说的是哪次，能说清）",
    byId.Results.Single().Id == "run-old" && byId.Plan?.Id == "p1");

var byName = ReportInputResolver.Resolve(null, null, plans, runs, runIds: "今晚");
Check("R9 runIds 也接受名称片段（模型手里通常只有名称）",
    byName.Results.Single().Id == "run-new");

var selected = new[] { Run("sel-1", "[测试结果]人选的那份", T0) };
var bySelection = ReportInputResolver.Resolve(null, selected, plans, runs, latest: true);
Check("R10 UI 选择优先于 latest（人点了就按人点的来，交互不变）",
    bySelection.Results.Single().Id == "sel-1");

Console.WriteLine();
Console.WriteLine("── ③ 没有数据时：报错必须给出出路 ────────────────────────");

var empty = ReportInputResolver.Resolve(null, null, [], [], latest: true);
Check("R11 没有任何执行结果 ⇒ 明确说「先跑一次用例」，不猜",
    !empty.IsUsable && empty.Error!.Contains("还没有执行结果") && empty.Error.Contains("先跑一次用例"),
    empty.Error ?? "");

var noArgs = ReportInputResolver.Resolve(null, null, plans, runs);
Check("R12 三种来源都没给 ⇒ 错误里同时列出 latest / runIds / 选中",
    !noArgs.IsUsable && noArgs.Error!.Contains("latest") && noArgs.Error.Contains("runIds") && noArgs.Error.Contains("选中"),
    noArgs.Error ?? "");

var missing = ReportInputResolver.Resolve(null, null, plans, runs, runIds: "不存在的批次");
Check("R13 指定了不存在的批次 ⇒ 说清是哪个 + 给候选",
    !missing.IsUsable && missing.Error!.Contains("不存在的批次") && missing.Error.Contains("可用"),
    missing.Error ?? "");

var ambiguous = ReportInputResolver.Resolve(null, null, [Plan("V3 功能方案", "p1", T0), Plan("V3 性能方案", "p2", T0)],
    runs, planName: "V3", runIds: "run-new");
Check("R14 方案名模糊命中多份 ⇒ 要求说全名（不替用户挑）",
    !ambiguous.IsUsable && ambiguous.Error!.Contains("多份"),
    ambiguous.Error ?? "");

Console.WriteLine();
Console.WriteLine("── ④ 结果引用的方案优先于「最新方案」──────────────────────");

var oldPlan = Plan("被执行的方案", "p-old", T0);
var newPlan = Plan("刚生成没跑过的方案", "p-new", T0.AddDays(5));
var refRun = new[] { Run("run-1", "结果", T0.AddDays(1), "p-old") };

var refResolved = ReportInputResolver.Resolve(null, null, [oldPlan, newPlan], refRun, latest: true);
Check("R15 结果引用的是旧方案 ⇒ 用旧方案（章节结构与那次执行对应）",
    refResolved.Plan?.Id == "p-old",
    $"实际 {refResolved.Plan?.Name}");

var noRefRun = new[] { Run("run-2", "结果", T0.AddDays(1)) };
var fallback = ReportInputResolver.Resolve(null, null, [oldPlan, newPlan], noRefRun, latest: true);
Check("R16 结果没记方案 ⇒ 退到最新方案（不能因为缺引用就拒绝出报告）",
    fallback.Plan?.Id == "p-new");

Console.WriteLine();
Console.WriteLine("── ⑤ 文档与可读性 ────────────────────────────────────────");

Check("R17 来源描述可读（方案名 + 份数 + 来源）",
    byLatest.Describe().Contains("性能方案") && byLatest.Describe().Contains("来源"),
    byLatest.Describe());

Check("R18 审计文档记录了这一项（runIds / latest 的优先级）",
    doc.Contains("ReportInputResolver") && doc.Contains("latest=true"));

Check("R19 解析器没有偷偷「猜一个执行结果」：runIds 未命中时不回退 latest",
    !resolver.Contains("missing.Count > 0 && latest"),
    "指定了批次却回退到最新，会产出「看起来对、实际是另一次执行」的报告");

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
return fail == 0 ? 0 : 1;
