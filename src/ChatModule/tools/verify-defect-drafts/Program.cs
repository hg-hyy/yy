using System.IO;
using System.Linq;
using Core.Enums;
using Core.Models;
using Core.Services;

// ─────────────────────────────────────────────────────────────────────────────
// 缺陷草稿的门禁(2026-11-18,L2 第 4 项下)
//
// 它防的是"自动建单反而把缺陷池弄脏":
// ① 环境/超时/缺预期也建单 ⇒ 人开始不信缺陷列表(比不建更糟);
// ② 重跑一次多一条 ⇒ 一夜跑十轮,缺陷池里十条同一个问题;
// ③ 草稿被当正式缺陷 ⇒ 报告与遗留统计被未确认的判断污染;
// ④ 执行期与报告期各写一套判据 ⇒ "缺陷单时多时少",查不出原因.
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

var vm = Read("src/TestModule/ViewModels/TestRunViewModel.cs");
var service = Read("src/Agent/Services/GenerateService.cs");
var draftSrc = Read("src/Core/Services/DefectDraftService.cs");
var triage = Read("src/Core/Services/FailureTriage.cs");
var doc = Read("docs/agent-audit-framework-2026-11-17.md");

var T0 = new DateTime(2026, 11, 18, 2, 0, 0, DateTimeKind.Local);

TestCaseItem Item(string id, TestCaseStatus status, string? error = null, TestFailureCode code = TestFailureCode.None)
{
    var item = new TestCaseItem
    {
        Id = id,
        Name = "登录-正常登录",
        Status = status,
        ErrorMessage = error,
        ActualResult = error,
        RawData = new Dictionary<string, object>(),
    };

    if (code != TestFailureCode.None)
    {
        item.TestCaseSteps.Add(new TestCaseStep
        {
            StepNumber = 3,
            EditableStepAction = "点击登录",
            Status = TestStepStatus.Blocked,
            FailureCode = code,
        });
    }

    return item;
}

TestCase Run(string runId, params TestCaseItem[] items) => new()
{
    Id = runId,
    SourceTestCaseId = "case-1",
    TestPlanId = "plan-1",
    TestCaseItemList = [.. items],
};

Console.WriteLine("── ① 判据只有一处（执行期与报告期同源） ───────────────────");

Check("D1 失败判据搬进 Core.FailureTriage",
    triage.Contains("public static bool WorthFiling(") && triage.Contains("public static TestFailureCode Classify("));

Check("D2 ViewModel 的四个判据方法改为转调（不再各写一套）",
    !vm.Contains("TestFailureCode.AssertionFailed =>")
    && vm.Contains("FailureTriage.WorthFiling(")
    && vm.Contains("FailureTriage.Classify("));

Check("D3 执行期建单改走统一构建器（不再内联 new TestBug）",
    vm.Contains("DefectDraftService.Build(")
    && !vm.Contains("var bugId = \"BUG-\" + DateTime.Now.ToString"));

Console.WriteLine();
Console.WriteLine("── ② 建不建：值得提 vs 污染缺陷池 ─────────────────────────");

var worth = Item("it-1", TestCaseStatus.Failed, "[断言失败]: 期望 2 实际 0", TestFailureCode.AssertionFailed);
var draft = DefectDraftService.Build(Run("run-1", worth), worth, "产品A", "V1.0", "tester", T0);

Check("D4 断言失败 ⇒ 建草稿，且标 IsDraft / [草稿] 前缀",
    draft is { IsDraft: true } && draft.Name.StartsWith("[草稿]"),
    draft?.Name ?? "null");

Check("D5 草稿带疑似来源与失败分类（确认时不用重新查日志）",
    draft?.SuspectSource.Contains("用例问题") == true && draft.FailureCategory == "断言失败");

var env = Item("it-2", TestCaseStatus.Failed, "登录失败", TestFailureCode.EnvironmentError);
Check("D6 环境问题 ⇒ 不建单（否则缺陷池被垃圾塞满）",
    DefectDraftService.Build(Run("run-2", env), env, "产品A", "V1.0", "tester", T0) is null);

var missing = Item("it-3", TestCaseStatus.Failed, "缺预期内容", TestFailureCode.MissingExpectation);
Check("D7 缺预期内容 ⇒ 不建单（那是用例缺陷，不是产品缺陷）",
    DefectDraftService.Build(Run("run-3", missing), missing, "产品A", "V1.0", "tester", T0) is null);

var passed = Item("it-4", TestCaseStatus.Passed);
Check("D8 通过的用例 ⇒ 不建单",
    DefectDraftService.Build(Run("run-4", passed), passed, "产品A", "V1.0", "tester", T0) is null);

var ambiguous = Item("it-5", TestCaseStatus.Failed, "等待超时，随后断言失败", TestFailureCode.AssertionFailed);
Check("D9 结构化的失败码优先于文案猜测（避免两套判据打架）",
    DefectDraftService.Build(Run("run-5", ambiguous), ambiguous, "产品A", "V1.0", "tester", T0)
        ?.FailureCode == nameof(TestFailureCode.AssertionFailed));

Console.WriteLine();
Console.WriteLine("── ③ 幂等：跑十轮也只有一条 ──────────────────────────────");

var runId = "run-abcdef123456";
var itemId = "item-999";
Check("D10 Id 由「批次 + 用例项」决定，不含时间戳",
    DefectDraftService.DraftId(runId, itemId) == DefectDraftService.DraftId(runId, itemId)
    && !DefectDraftService.DraftId(runId, itemId).Contains("BUG-2"),
    DefectDraftService.DraftId(runId, itemId));

var existing = new[] { new TestBug { Id = "x", RunId = "run-6", TestCaseItemId = "it-6" } };
var target = Item("it-6", TestCaseStatus.Failed, "[断言失败]", TestFailureCode.AssertionFailed);
var saved = new List<TestBug>();
var dedup = DefectDraftService.EnsureCore(existing, [Run("run-6", target)], "产品A", "V1.0", "tester", T0, saved.Add);

Check("D11 同批次同用例项已有草稿 ⇒ 跳过，不重复建",
    dedup.Created == 0 && dedup.SkippedExisting == 1 && saved.Count == 0);

var twice = new List<TestBug>();
var first = DefectDraftService.EnsureCore([], [Run("run-7", Item("it-7", TestCaseStatus.Failed, "[断言失败]", TestFailureCode.AssertionFailed))],
    "产品A", "V1.0", "tester", T0, twice.Add);
var second = DefectDraftService.EnsureCore(twice, [Run("run-7", Item("it-7", TestCaseStatus.Failed, "[断言失败]", TestFailureCode.AssertionFailed))],
    "产品A", "V1.0", "tester", T0, twice.Add);

Check("D12 连调两次：第一次建 1 条，第二次 0 条（报告生成五次也安全）",
    first.Created == 1 && second.Created == 0 && twice.Count == 1);

var badSave = DefectDraftService.EnsureCore([], [Run("run-8", Item("it-8", TestCaseStatus.Failed, "[断言失败]", TestFailureCode.AssertionFailed))],
    "产品A", "V1.0", "tester", T0, _ => throw new IOException("磁盘满了"));
Check("D13 落盘失败要报出来（不静默吞掉）",
    badSave.Created == 0 && badSave.Error?.Contains("磁盘满了") == true,
    badSave.Error ?? "");

Console.WriteLine();
Console.WriteLine("── ④ 报告侧：草稿单列、统计排除 ──────────────────────────");

Check("D14 报告生成前补建草稿（历史批次/手工结果也能有草稿）",
    service.Contains("DefectDraftService.EnsureDrafts("));

Check("D15 报告缺陷表把草稿单列为「草稿（待确认）」",
    service.Contains("b.IsDraft ? \"草稿（待确认）\" : \"新发现\""));

Check("D16 草稿不计入「遗留未修」（未确认的判断不该抬高版本风险）",
    service.Contains(".Where(b => !b.IsDraft)"));

Check("D17 报告返回里带草稿结论（建了几条 / 跳过几条）",
    service.Contains("draftResult.Describe()"));

Check("D18 草稿是确定性 Id，且不带非法文件名字符",
    draftSrc.Contains("BUG-DRAFT-") && draftSrc.Contains("char.IsLetterOrDigit"));

Check("D19 审计文档记录了这一项（草稿而非正式单的理由）",
    doc.Contains("DefectDraftService") && doc.Contains("IsDraft"));

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
return fail == 0 ? 0 : 1;
