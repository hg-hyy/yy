using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Agent.Providers;
using Core.Models;

// ─────────────────────────────────────────────────────────────────────────────
// 执行器无人值守语义的门禁(2026-11-18,L2 第 3 项)
//
// 它防的是三类"夜里停住 / 结论不可信":
// ① 单条执行默认进交互模式 ⇒ 只回归一条用例的夜间任务,是唯一会等人的那种;
// ② "还在跑"只报总条数 ⇒ 模型分不清卡住还是刚开始,只能反复查或重发(重复副作用);
// ③ 超时被当成失败 ⇒ 模型挑几页重跑,或者干脆写"全部通过".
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

var policySrc = Read("src/Core/Models/TestExecPolicy.cs");
var vm = Read("src/TestModule/ViewModels/TestRunViewModel.cs");
var tools = Read("src/Agent/Tools/BuiltinTools.cs");
var bridgeSrc = Read("src/Agent/Providers/TestBridgeProvider.cs");
var summarySrc = Read("src/Core/Models/TestRunSummary.cs");
var doc = Read("docs/agent-audit-framework-2026-11-17.md");

Console.WriteLine("── ① 判据：单条也能无人值守，但 off 优先 ──────────────────");

Check("U1 默认作用域是 batch（本地调一条仍可介人）",
    policySrc.Contains("DefaultScope = UnattendedScope.Batch"));

Check("U2 解析安全：认不出的值回 batch，不是 off（回 off 会让夜间跑批静默变回等人）",
    TestExecPolicy.ParseScope("乱写") == UnattendedScope.Batch
    && TestExecPolicy.ParseScope(null) == UnattendedScope.Batch
    && TestExecPolicy.ParseScope("off") == UnattendedScope.Off
    && TestExecPolicy.ParseScope("single") == UnattendedScope.Single);

TestExecPolicy.ConfigureForTests(UnattendedScope.Batch);
Check("U3 batch + 1 条 + 未显式要求 ⇒ 交互模式（历史行为不变）",
    !TestExecPolicy.Decide(false, 1).Unattended);

Check("U4 batch + 1 条 + 显式要求 ⇒ 无人值守（夜里只回归一条的核心场景）",
    TestExecPolicy.Decide(true, 1).Unattended);

Check("U5 batch + 3 条 ⇒ 无人值守",
    TestExecPolicy.Decide(false, 3).Unattended);

TestExecPolicy.ConfigureForTests(UnattendedScope.Single);
Check("U6 single 配置 ⇒ 单条也判红继续",
    TestExecPolicy.Decide(false, 1).Unattended);

TestExecPolicy.ConfigureForTests(UnattendedScope.Off);
Check("U7 off 优先于调用方请求（本地调试不该被 AI 覆盖）",
    !TestExecPolicy.Decide(true, 10).Unattended);

Console.WriteLine();
Console.WriteLine("── ② 超时不是失败：进度与文案 ──────────────────────────────");

TestExecPolicy.ResetForTests();

var bridge = new TestBridgeProvider();
bridge.BeginRun(10);
bridge.UpdateProgress(4);

var running = await bridge.WaitForRunAsync(TimeSpan.FromMilliseconds(120));

Check("U8 超时返回「仍在运行」快照，不抛异常",
    running.Running && !running.Cancelled && running.Total == 10);

Check("U9 快照带已完成条数（12/40 这类进度，模型才知道该等还是该查）",
    running.Completed == 4 && bridge.RunningProgress?.Completed == 4);

Check("U10 文案包含进度，并明确「不要重复发起」",
    running.Describe().Contains("进度 4/10") && running.Describe().Contains("不要重复启动"),
    running.Describe());

Check("U11 文案没有把「仍在运行」说成失败",
    !new[] { "失败", "错误" }.Any(running.Describe().Contains),
    running.Describe());

bridge.BeginRun(2);
Check("U12 开跑清零进度（不能继承上一轮）", bridge.RunningProgress?.Completed == 0);

var waiting = bridge.WaitForRunAsync(TimeSpan.FromSeconds(5));
await Task.Delay(30);
bridge.CompleteRun(new TestRunSummary(false, false, default, DateTimeOffset.Now, 1, 1, 0, 0, 0, []));
var finished = await waiting;

Check("U13 结束仍然事件驱动唤醒等待者（等待不是轮询，也不是固定死等）",
    !finished.Running && finished.Passed == 1 && finished.StartedAt != default);

Console.WriteLine();
Console.WriteLine("── ③ 接线：判定、参数、进度三处必须同时成立 ────────────────");

Check("U14 执行页判定走 TestExecPolicy（不再写 items.Count > 1）",
    vm.Contains("TestExecPolicy.Decide(") && !Regex.IsMatch(vm, @"_unattendedBatch\s*=\s*items\.Count\s*>\s*1"));

Check("U15 执行页解析导航参数 Unattended（AI 的显式要求要能传进来）",
    vm.Contains("TryGetValue<string>(\"Unattended\""));

Check("U16 显式要求只对本轮有效（跑完清掉，否则下一次手动单条也进无人值守）",
    vm.Contains("_forceUnattended = false;"));

Check("U17 每跑完一条更新进度（否则「仍在运行」永远只有总数）",
    vm.Contains("UpdateProgress(TestCaseItemQueue.Count"));

Check("U18 工具把 Unattended=1 带进导航参数",
    tools.Contains("&Unattended=1"));

Check("U19 等待上限可调且有夹取（长套件不必被迫分成多段）",
    tools.Contains("Math.Clamp(waitSeconds, 10, 1800)"),
    "写死 90 秒会让长套件在「还在跑」处被模型误判成失败");

Check("U20 状态查询带进度（模型据此判断该等还是该查日志）",
    tools.Contains("RunningProgress"));

Check("U21 桥提供 UpdateProgress 且只在运行中生效",
    bridgeSrc.Contains("public void UpdateProgress(int completed)")
    && bridgeSrc.Contains("if (_runStartedAt is null) return;"));

Check("U22 快照结构带 Completed（渲染层才能给出进度）",
    summarySrc.Contains("int Completed = 0"));

Check("U23 审计文档记录了这一项（含 unattended=off|single|batch）",
    doc.Contains("test-exec.txt") && doc.Contains("unattended=single"));

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
return fail == 0 ? 0 : 1;
