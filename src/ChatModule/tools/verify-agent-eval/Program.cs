using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Agent.Eval;

// ─────────────────────────────────────────────────────────────────────────────
// 审计阶段二第 4 条的门禁:评测基线(2026-11-18)
//
// 为什么单独一套:评测最危险的不是"跑得慢",而是**静静失去意义**——
// ① 用例没有断言 ⇒ 永远通过;② 基线被回归覆盖 ⇒ 永远没回归;
// ③ 判据变了却还在比 ⇒ 结论是假的.这三件事都不报错.
//
// 这里跑的是**真代码**(EvalRunner / EvalBaselineStore / SessionMetrics),
// 只是执行体换成剧本化的假轨迹——不发网络,不连模型,和 verify-perf-vitals
// 用假 PerformanceObserver 真跑采集脚本是同一个思路.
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
bool Exists(string rel) => File.Exists(Path.Combine(root, rel));

var tempRoot = Path.Combine(Path.GetTempPath(), "ts-eval-" + Guid.NewGuid().ToString("N")[..8]);
EvalBaselineStore.RootOverride = tempRoot;

try
{
    Console.WriteLine("── ① 用例集：有断言、名字是真的 ─────────────────────────────");

    var cases = EvalCaseLoader.LoadDirectory(Path.Combine(root, "eval", "cases"));

    Check("E1 用例条目 ≥ 20（审计要求 20~50 条真实轨迹）", cases.Count >= 20, $"实际 {cases.Count} 条");
    Check("E2 用例本身合格（id 唯一 / prompt 非空 / 至少一条断言）",
        EvalCaseLoader.Validate(cases).Count == 0,
        string.Join("; ", EvalCaseLoader.Validate(cases).Take(3)));

    // 工具名必须真的存在:写错一个名字 ⇒ 这条用例永远不可能通过,而且不会报错
    var toolNames = CollectToolNames(root);
    var missingTools = cases
        .SelectMany(c => (c.MustCall ?? []).Select(n => (c.Id, n)))
        .Where(x => !toolNames.Contains(x.n))
        .ToList();

    Check("E3 mustCall 里每个工具都真实注册过（拼错名字 = 永远不可能通过）",
        missingTools.Count == 0,
        string.Join("; ", missingTools.Take(5).Select(x => $"{x.Id}: {x.n}")));

    Check("E4 mustNotCall 里的工具名也认识（否则这条断言是空的）",
        cases.SelectMany(c => c.MustNotCall ?? []).All(n => toolNames.Contains(n)),
        string.Join("; ", cases.SelectMany(c => c.MustNotCall ?? []).Where(n => !toolNames.Contains(n)).Take(5)));

    Console.WriteLine();
    Console.WriteLine("── ② 执行与判定 ────────────────────────────────────────────");

    var two = new[]
    {
        new EvalCase { Id = "a", Prompt = "p1", MustCall = ["SearchFiles"] },
        new EvalCase { Id = "b", Prompt = "p2", MustCall = ["ListLogs"] },
    };

    // 剧本:a 三次全过;b 只过两次(第三次没说话)
    int runCounter = 0;
    var runner = new EvalRunner((c, i, ct) =>
    {
        Interlocked.Increment(ref runCounter);
        return Task.FromResult(c.Id == "a"
            ? new EvalTrace { CalledTools = ["SearchFiles"], Rounds = 2, InputTokens = 1000, OutputTokens = 100, ElapsedMs = 500, Answered = true }
            : new EvalTrace { CalledTools = ["ListLogs"], Rounds = 3, InputTokens = 2000, OutputTokens = 200, ElapsedMs = 900, Answered = i < 2 });
    });

    var report = await runner.RunAsync(two, "fp-1");

    Check("E5 默认跑 3 次（一次通过可能是运气）", report.Runs == 6 && report.Cases.All(c => c.Runs == 3));
    Check("E6 汇总算术正确（成功率 / 平均轮次 / Token）",
        Math.Abs(report.SuccessRate - 5.0 / 6.0) < 0.001
        && Math.Abs(report.AvgRounds - 2.5) < 0.001
        && Math.Abs(report.AvgInputTokens - 1500) < 0.001,
        $"rate={report.SuccessRate:F3} rounds={report.AvgRounds} in={report.AvgInputTokens}");

    Check("E7 同一用例的失败原因被记下来（不是只少一个计数）",
        report.Cases.Single(c => c.Id == "b").Failures.Any(f => f.Contains("没有给出最终回答")));

    Check("E8 判定四条：缺工具 / 越界工具 / 空回答 / 执行异常",
        EvalRunner.Check(new EvalCase { MustCall = ["X"] }, new EvalTrace { Answered = true }) != null
        && EvalRunner.Check(new EvalCase { MustNotCall = ["X"] }, new EvalTrace { Answered = true, CalledTools = ["X"] }) != null
        && EvalRunner.Check(new EvalCase(), new EvalTrace { Answered = false }) != null
        && EvalRunner.Check(new EvalCase(), new EvalTrace { Answered = true, Error = "boom" }) != null
        && EvalRunner.Check(new EvalCase { MustCall = ["X"] }, new EvalTrace { Answered = true, CalledTools = ["X"] }) is null);

    Check("E9 执行体抛异常 ⇒ 记一条失败，不让整轮评测崩掉",
        await ThrowsButReported(new EvalRunner((_, _, _) => throw new InvalidOperationException("boom"))) == 0);

    Console.WriteLine();
    Console.WriteLine("── ③ 基线与回归 ────────────────────────────────────────────");

    var first = await RunWith(runner, two, "fp-same");
    var c1 = EvalBaselineStore.Record(first);

    Check("E10 首次评测：只写基线，不判回归", !c1.Comparable && !c1.Regressed && c1.Notes.Any(n => n.Contains("首次")));
    Check("E11 基线落盘且能读回（原子写：tmp + 替换）",
        ExistsUnder(tempRoot, "baseline_fp-same.json")
        && EvalBaselineStore.Load("fp-same")?.Report.Cases.Count == 2);

    var c2 = EvalBaselineStore.Record(await RunWith(runner, two, "fp-same"));
    Check("E12 与上次持平 ⇒ 不算回归，基线刷新", c2.Comparable && !c2.Regressed);

    var worse = new EvalRunner((c, _, _) => Task.FromResult(new EvalTrace { Answered = true, CalledTools = [c.MustCall[0]] }));
    var c3 = EvalBaselineStore.Record(await RunWith(worse, two, "fp-same", answeredFor: "a"));

    Check("E13 任一条用例成功数下降 ⇒ 判回归，并点名是哪条",
        c3.Regressed && c3.Reasons.Any(r => r.Contains("a")),
        string.Join("; ", c3.Reasons));

    Check("E14 回归时**不覆盖**基线（覆盖那一刻，变差就成了新的正常）",
        EvalBaselineStore.Load("fp-same")!.Report.Cases.Single(c => c.Id == "a").Passed == 3,
        "基线被回归结果刷新过 ⇒ 以后永远比不出回归");

    // 直接用"旧基线 + 新指纹的报告"比：Record() 按当前指纹取基线，取到的必然同指纹，
    // 所以这条路径只能从 Compare() 进去（这也正是它存在的理由：换了判据就别硬比）
    var changed = await runner.RunAsync(two, "fp-changed");
    var c4 = EvalBaselineStore.Compare(EvalBaselineStore.Load("fp-same"), changed);

    Check("E15 判据（指纹）变了 ⇒ 不可比，不硬比",
        !c4.Comparable && c4.Notes.Any(n => n.Contains("判据已变")),
        string.Join("; ", c4.Notes));

    var c5 = EvalBaselineStore.Record(new EvalReport
    {
        Fingerprint = "fp-same",
        Cases = [new EvalCaseReport { Id = "a", Runs = 3, Passed = 3, SuccessRate = 1, AvgRounds = 2, AvgInputTokens = 4000 }],
        Runs = 3, Passed = 3, SuccessRate = 1, AvgRounds = 2, AvgInputTokens = 4000,
    });
    Check("E16 成本上涨只提醒不判失败（多花钱换效果是决策，不是缺陷）",
        !c5.Regressed && c5.Notes.Any(n => n.Contains("平均输入")),
        string.Join("; ", c5.Notes));

    Check("E17 指纹随用例内容变化（改 prompt 就是改判据）",
        EvalRunner.Fingerprint(two) != EvalRunner.Fingerprint([new EvalCase { Id = "a", Prompt = "改过的", MustCall = ["SearchFiles"] }])
        && EvalRunner.Fingerprint(two) == EvalRunner.Fingerprint(two.Reverse().ToArray()),
        "顺序无关、内容敏感");

    // ★ 2026-12-04（P2-19a）：判据与环境都必须在指纹里。
    //   旧实现只看 Id/Prompt/MustCall/MustNotCall —— 改 rubric 或换 judge 模型都不会让指纹变，
    //   于是"尺子换了"被读成"产品变好/变差"。这类假结论一旦进了交接文档就没人再回头查。
    var strictCase = new EvalCase { Id = "m", Prompt = "看下日志", Metrics = new MetricReference { IdealSteps = 3 } };
    var looseCase = new EvalCase { Id = "m", Prompt = "看下日志", Metrics = new MetricReference { IdealSteps = 8 } };

    Check("E17b 判据（metrics）变化 ⇒ 指纹变（改 rubric 就是改尺子）",
        EvalRunner.Fingerprint([strictCase]) != EvalRunner.Fingerprint([looseCase]),
        "放宽 rubric 之后分数上涨，会被当成产品变好");

    Check("E17c 环境（judge / 提示词 / 工具集 / 计划模式）变化 ⇒ 指纹变",
        EvalRunner.Fingerprint([strictCase], new EvalEnv { JudgeModel = "haiku" })
        != EvalRunner.Fingerprint([strictCase], new EvalEnv { JudgeModel = "glm-4.6" })
        && EvalRunner.Fingerprint([strictCase], new EvalEnv { PromptHash = "11111111" })
        != EvalRunner.Fingerprint([strictCase], new EvalEnv { PromptHash = "22222222" })
        && EvalRunner.Fingerprint([strictCase], new EvalEnv { PlanMode = "plan" })
        != EvalRunner.Fingerprint([strictCase], new EvalEnv { PlanMode = "off" })
        && EvalRunner.Fingerprint([strictCase], new EvalEnv { Model = "a" })
        != EvalRunner.Fingerprint([strictCase], new EvalEnv { Model = "b" }),
        "换了判定器 / 被测模型却沿用同一指纹 ⇒ 两次分数不可比却被当成可比");

    Console.WriteLine();
    Console.WriteLine("── ④ 真实轨迹回算 ──────────────────────────────────────────");

    var okSession = Path.Combine(tempRoot, "ok.jsonl");
    Directory.CreateDirectory(tempRoot);
    File.WriteAllLines(okSession,
    [
        "{\"kind\":\"turn/start\",\"runId\":\"r1\"}",
        "{\"kind\":\"tool/call\",\"runId\":\"r1\",\"toolName\":\"SearchFiles\",\"callId\":\"call_1\"}",
        "{\"kind\":\"tool/result\",\"runId\":\"r1\",\"callId\":\"call_1\"}",
        "{\"kind\":\"turn/end\",\"runId\":\"r1\",\"durationMs\":1200,\"toolCalls\":1,\"inputTokens\":3000,\"outputTokens\":200,\"stopReason\":0,\"textHead\":\"找到了 3 个文件\"}",
        "{\"kind\":\"tool/call\",\"runId\":\"r1\",\"toolName\":\"ReadFile\",\"callId\":\"call_2\"}",
        "{\"kind\":\"turn/end\",\"runId\":\"r1\",\"durationMs\":800,\"toolCalls\":1,\"inputTokens\":1000,\"outputTokens\":100,\"stopReason\":0,\"textHead\":\"内容如下\"}",
    ]);

    var okTrace = SessionMetrics.FromFile(okSession)!;
    Check("E18 从会话日志回算：轮次 / Token / 工具名 / 是否给出回答",
        okTrace.Rounds == 2 && okTrace.InputTokens == 4000 && okTrace.OutputTokens == 300
        && okTrace.CalledTools.Count == 2 && okTrace.Answered && okTrace.Error is null,
        $"rounds={okTrace.Rounds} in={okTrace.InputTokens} tools={okTrace.CalledTools.Count} answered={okTrace.Answered}");

    var badSession = Path.Combine(tempRoot, "bad.jsonl");
    File.WriteAllLines(badSession,
    [
        "{\"kind\":\"tool/call\",\"runId\":\"r1\",\"toolName\":\"SearchFiles\"}",
        "{\"kind\":\"turn/end\",\"runId\":\"r1\",\"stopReason\":6,\"textHead\":\"\"}",
    ]);

    var badTrace = SessionMetrics.FromFile(badSession)!;
    Check("E19 「跑完工具一个字没说」不算成功（NoFinalAnswer 是真实事故形态）",
        !badTrace.Answered && badTrace.Error!.Contains("NoFinalAnswer"));

    // E19b（2026-11-29 / A）：零工具 + 零正文的空转，日志 stopReason=8(EmptyReply)。
    //   「端口占满」连问三轮只回半句就是这一形态 —— 必须明确报出来，不能当成功轮次。
    var emptyTurnSession = Path.Combine(tempRoot, "empty-turn.jsonl");
    File.WriteAllLines(emptyTurnSession,
    [
        "{\"kind\":\"turn/start\",\"runId\":\"r1\"}",
        "{\"kind\":\"turn/end\",\"runId\":\"r1\",\"toolCalls\":0,\"outputTokens\":679,\"stopReason\":8,\"textHead\":\"\"}",
    ]);
    var emptyTurnTrace = SessionMetrics.FromFile(emptyTurnSession)!;
    Check("E19b 「零工具+零正文」空转不算成功（EmptyReply，输出一半停住的日志形态）",
        !emptyTurnTrace.Answered && emptyTurnTrace.Error!.Contains("EmptyReply"),
        $"answered={emptyTurnTrace.Answered} error={emptyTurnTrace.Error}");

    File.WriteAllLines(Path.Combine(tempRoot, "empty.jsonl"), ["{\"kind\":\"turn/start\"}"]);
    Check("E20 只有半截日志 ⇒ 明确报「没有完成的轮次」，不伪造一条通过",
        SessionMetrics.FromFile(Path.Combine(tempRoot, "empty.jsonl"))?.Error?.Contains("没有完成的轮次") == true);

    Check("E21 日志读不了 ⇒ 返回 null（缺数据不是通过）",
        SessionMetrics.FromFile(Path.Combine(tempRoot, "不存在.jsonl")) is null);

    Console.WriteLine();
    Console.WriteLine("── ⑤ 不许偷偷变成「联网评测」 ──────────────────────────────");

    var gateSrc = Read("src/ChatModule/tools/verify-agent-eval/Program.cs");
    var runnerSrc = Read("src/Agent/Eval/EvalRunner.cs");

    // ★ 检查字符串会把自己写进源码（`!src.Contains("HttpClient")` 永远为假），
    //   所以拼出来再比：源码里 "System.Net." 与 "Http" 是分开的两段。
    var netPackage = "System.Net." + "Http";

    Check("E22 门禁本身不发网络请求（离线可跑）",
        !gateSrc.Contains(netPackage) && !gateSrc.Contains("Web" + "Request") && !runnerSrc.Contains(netPackage),
        "评测机器上不一定有外网/模型；门禁一旦联网就会变成随机失败");

    Check("E23 执行体是注入的（live / 剧本 / 回算共用同一条链路）",
        runnerSrc.Contains("Func<EvalCase, int, CancellationToken, Task<EvalTrace>>"));

    Check("E24 语义单测存在", Exists("Tests/StudioTest/AgentEvalTests.cs"));

    // ── ⑥ 产品入口：控制台 /eval（2026-12-02）─────────────────────────────
    var consoleVm = Read("src/LogModule/ViewModels/AgentConsoleViewModel.cs");
    var evalService = Read("src/Agent/Eval/EvalService.cs");
    var evalPaths = Read("src/Agent/Eval/EvalCasePaths.cs");

    Check("E25 控制台 /eval 真的接到 live 执行器（不是只有门禁能跑）",
        consoleVm.Contains("case \"/eval\"")
        && consoleVm.Contains("_evalService.RunAsync(")
        && consoleVm.Contains("IEvalService evalService")
        && evalService.Contains("LiveEvalExecutor.Create(")
        && evalService.Contains("EvalRunner.Fingerprint(")
        // 依赖方向：LogModule 不引用 Agent，所以必须走 Core 的接口。
        // ★ 2026-12-09：注册方式从"类型直注册"改成工厂注册（要顺带把判定器交进去），
        //   断言跟着改成"注册的是 Agent.Eval.EvalService 这个实现"，别钉具体语法。
        && Read("src/TestStudio/App.xaml.cs").Contains("new Agent.Eval.EvalService("),
        "只有门禁能跑 ⇒ 升级前后对比只能碰运气找历史日志；" +
        "LogModule 直接 new EvalRunner ⇒ 依赖方向反过来（它只引用 Tools）");

    Check("E26 用例目录三处都能找到，且随产品发布",
        evalPaths.Contains("DataRoot.Resolve()") && evalPaths.Contains("\"TestStudio\", \"eval\", \"cases\"")
        && evalPaths.Contains("TestStudio.slnx")
        && Read("src/Agent/Agent.csproj").Contains(@"TestStudio\eval\cases\"),
        "只认仓库路径 ⇒ 装好的产品里 /eval 永远说「没找到用例」，看起来像功能没做");

    Check("E27 摘要区分「未评分」与「0 分」，且失败用例有上限",
        Read("src/Agent/Eval/EvalDigestText.cs").Contains("未评分")
        && Read("src/Agent/Eval/EvalDigestText.cs").Contains("MaxFailedCases")
        && Exists("Tests/StudioTest/EvalConsoleWiringTests.cs"),
        "把「没做体检」显示成 0 分会让人按错误的数调参；不限条数则控制台刷屏");

    // ★ 2026-12-04（P2-19a）：环境探测必须**真的接在跑评测这条路上**。
    //   E17c 只证明"传进去会生效"，证明不了"有没有人传" —— 这两件事经常分开失效：
    //   字段加好了、重载写好了，调用点仍然用旧的那个重载，指纹里永远没有环境。
    Check("E28 /eval 真的把环境指纹传进判据（不是只加了个字段）",
        evalService.Contains("EvalEnv.Detect(judge?.ModelName)")
        && evalService.Contains("EvalRunner.Fingerprint(cases, env)")
        && evalService.Contains("judge: judge")
        && evalService.Contains("env: env"),
        "只加字段不改调用点 ⇒ 指纹里永远没有 judge/提示词/模型，可比性判断全部落空");

    // ★ 2026-12-09：E28 只证明"传了环境"，证明不了"判定器本身建得出来"。
    //   实测产品链路从来没 new 过判定器 ⇒ judge 恒 none、判定类指标恒 NeedsJudge，
    //   而指纹看起来"有 judge 字段"，是最典型的假绿。
    Check("E28b 组合根真的把判定器交给 /eval，且判定器自报模型名",
        Read("src/TestStudio/App.xaml.cs").Contains("CreateEvalJudge(\"eval\")")
        && Read("src/Agent/Eval/LlmMetricJudge.cs").Contains("public string ModelName")
        && Read("src/Agent/Services/AgentFactory.cs").Contains("new LlmMetricJudge(chat, _logService, ownerTag, modelName)"),
        "判定器没人创建 ⇒ 换了 judge 也看不出尺子换了");

    Check("E29 环境明细随报告落盘（事后能答出「差在哪」）",
        Read("src/Agent/Eval/EvalModels.cs").Contains("public string Env")
        && runnerSrc.Contains("Env = env?.ToString()"),
        "只存 16 位指纹，事后看到「指纹变了」也说不清是哪一项变的");

    Console.WriteLine();
    Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
    return fail == 0 ? 0 : 1;
}
finally
{
    try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
    EvalBaselineStore.RootOverride = null;
}

// ── 本地小工具 ───────────────────────────────────────────────────────────

static async Task<EvalReport> RunWith(EvalRunner runner, EvalCase[] cases, string fingerprint, string? answeredFor = null)
{
    // 用固定剧本重跑一遍:全部回答 + 调 mustCall;answeredFor 指定的用例改成"空回答",
    // 用来模拟"改了一版 prompt 之后某条用例开始失败".
    var r = new EvalRunner((c, _, _) => Task.FromResult(new EvalTrace
    {
        Answered = answeredFor is null || c.Id != answeredFor,
        CalledTools = [.. c.MustCall],
        Rounds = 2,
        InputTokens = 1000,
        OutputTokens = 100,
        ElapsedMs = 500,
    }));

    _ = runner;
    return await r.RunAsync(cases, fingerprint);
}

static async Task<int> ThrowsButReported(EvalRunner runner)
{
    var report = await runner.RunAsync([new EvalCase { Id = "boom", Prompt = "x", MustNotCall = ["Y"] }], "fp-throw");
    return report.Cases.Single().Passed;
}

static bool ExistsUnder(string dir, string name)
    => Directory.Exists(dir) && Directory.GetFiles(dir, "*.json").Any(f => Path.GetFileName(f) == name);

static HashSet<string> CollectToolNames(string root)
{
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // ① 工具实现的方法名(BuiltinTools / SearchTools / RemoteHostTools / SosTools / SubAgentTools…)
    foreach (var file in Directory.GetFiles(Path.Combine(root, "src", "Agent", "Tools"), "*.cs", SearchOption.AllDirectories))
    {
        foreach (Match m in Regex.Matches(File.ReadAllText(file), @"public\s+(?:static\s+)?(?:async\s+)?[\w<>,\[\]\.\?]+\s+(\w+)\s*\("))
            names.Add(m.Groups[1].Value);
    }

    // ② 路由目录里出现的工具名(局部类/匿名函数的工具只在这里有一份名字)
    var routing = Path.Combine(root, "src", "Agent", "Tools", "ToolRoutingCatalog.cs");
    if (File.Exists(routing))
    {
        foreach (Match m in Regex.Matches(File.ReadAllText(routing), "\"([A-Za-z_][A-Za-z0-9_]*)\""))
            names.Add(m.Groups[1].Value);
    }

    // ③ AgentFactory / AgentFactoryTools / 模式默认集里注册的名字
    foreach (var rel in new[]
             {
                 "src/Agent/Tools/AgentFactoryTools.cs",
                 "src/Agent/Services/AgentFactory.cs",
                 "src/ChatModule/ViewModels/ChatModeCatalog.cs",
             })
    {
        var path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path)) continue;

        foreach (Match m in Regex.Matches(File.ReadAllText(path), "nameof\\([\\w\\.]+\\.(\\w+)\\)"))
            names.Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(File.ReadAllText(path), "AIFunctionFactory\\.Create\\(\\s*(?:async\\s*)?[\\w\\.]*?(\\w+)\\s*[,)]"))
            names.Add(m.Groups[1].Value);

        foreach (Match m in Regex.Matches(File.ReadAllText(path), "\"([A-Za-z_][A-Za-z0-9_]*)\"\\s*,"))
            names.Add(m.Groups[1].Value);
    }

    return names;
}
