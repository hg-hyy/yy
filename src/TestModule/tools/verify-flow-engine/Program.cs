using Shared.Services;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Tools.Services;

// ════════════════════════════════════════════════════════════════
// verify-flow-engine — FlowView 流程引擎端到端回归（离线）
//
// 覆盖：
//   T1 登录 → 相对 URL → 带 Token/Cookie 的 HTTP → 断言 → 条件分支
//   T2 断言失败阻断下游（失败节点之后的节点保持 Idle）
//   T3 Loop：_loop 循环体 + _out 退出，3 次迭代与变量累积
//   T4 Parallel → ParallelJoin，汇合后继续
//   T5 Switch 值匹配到 default 分支
//   T6 UI 节点全链路（BrowserOpen/Navigate/Wait/Find/GetText/Input/Click/Select/Screenshot）
//   T7 UI 失败阻断下游
//   T8 Script 节点（IFlowScriptRunner 接线）+ SQLite 查询/更新
//   T9 取消：Delay 中取消 → 节点 Skipped、流程 Failed
//   T10 Trigger 未连线时回退 Start
//   T11 真实 Chromium 冒烟（可选：FLOW_LIVE_UI=1）
//   T12 真实 SUT 登录流程（可选：FLOW_LIVE_SUT=1，账号取自 UserConfig）
//   T13 流程文件创建/保存/读取（Id、路径、历史文件修复、空 Id 拒绝）
//
// 不依赖 SUT / 浏览器 / LLM：本地 TcpListener 假服务 + 假 IFlowAutomation。
// 用法: dotnet run --project src/TestModule/tools/verify-flow-engine
// 退出码: 0=全部通过  1=存在失败
// ════════════════════════════════════════════════════════════════

var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
Console.SetOut(stdout);

int pass = 0, fail = 0;

void Check(bool ok, string name, string detail)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name} — {Trunc(detail, 240)}");
    if (ok) pass++; else fail++;
}

static string Trunc(string? s, int n)
    => string.IsNullOrEmpty(s) ? "(空)" : s.Length <= n ? s : s[..n] + "…";

static string? FindRepoRoot()
{
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir != null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx")))
            return dir.FullName;
        dir = dir.Parent;
    }
    return null;
}

static FlowNode N(string id, NodeType type, string title = "")
    => new() { Id = id, Type = type, Title = title };

static void OutPorts(FlowNode n, params string[] labels)
{
    if (labels.Length == 0)
    {
        n.OutputPorts.Add(new NodePort { Id = n.Id + "_out", Label = "→", OwnerNodeId = n.Id });
        return;
    }
    foreach (var label in labels)
        n.OutputPorts.Add(new NodePort { Id = $"{n.Id}_{label}", Label = label, OwnerNodeId = n.Id });
}

static void Link(FlowModel g, FlowNode from, FlowNode to, string? suffix = null, string label = "")
{
    string portId = suffix == null ? $"{from.Id}_out" : $"{from.Id}_{suffix}";
    g.Connections.Add(new FlowConnection
    {
        Id = Guid.NewGuid().ToString("N"),
        SourceNodeId = from.Id,
        SourcePortId = portId,
        TargetNodeId = to.Id,
        Label = label
    });
}

static void Add(FlowModel g, params FlowNode[] nodes)
{
    foreach (var node in nodes) g.Nodes.Add(node);
}

static FlowNode Assertion(string id, string path, string op, string expected)
{
    var n = N(id, NodeType.Assertion);
    n.Config.AssertPath = path;
    n.Config.AssertOperator = op;
    n.Config.AssertExpected = expected;
    return n;
}

static FlowNode SetVar(string id, string name, string value)
{
    var n = N(id, NodeType.SetVariable);
    n.Config.VariableName = name;
    n.Config.VariableValue = value;
    return n;
}

static FlowService NewService(FakeAutomation automation, FakeScriptRunner? scripts, string? baseUrl)
    => new(null!, null!, automation, null, scripts) { BaseUrlOverride = baseUrl };

await using var server = new MockHttpServer();
Console.WriteLine($"假服务已启动: {server.BaseUrl}");

// ── T1 登录 + HTTP + 断言 + 条件 ─────────────────────────────────
{
    server.Reset();
    var automation = new FakeAutomation();
    var engine = NewService(automation, null, server.BaseUrl);

    var g = new FlowModel { Name = "T1 登录+HTTP+断言+条件" };
    var start = N("start", NodeType.Start);
    var login = N("login", NodeType.Login);
    var http = N("http", NodeType.HttpRequest);
    var assertCode = Assertion("assertCode", "$.code", "equals", "200");
    var cond = N("cond", NodeType.Condition);
    var assertTrue = Assertion("assertTrue", "__last_status_code__", "equals", "200");
    var logFalse = N("logFalse", NodeType.Log);
    var setDone = SetVar("setDone", "done", "true");
    var assertDone = Assertion("assertDone", "${done}", "equals", "true");
    var end = N("end", NodeType.End);

    foreach (var n in new[] { start, login, http, assertCode, assertTrue, logFalse, setDone, assertDone, end })
        OutPorts(n);
    OutPorts(cond, "true", "false");

    login.Config.LoginUrl = "/api/auth/login";
    login.Config.Username = "tester";
    login.Config.Password = "secret";   // gate-ok: fake-credential（harness 里的占位值，不是真实凭据）
    login.Config.TokenPath = "$.token";

    http.Config.HttpUrl = "/api/users";
    http.Config.OutputVariable = "users";

    cond.Config.ConditionExpression = "$.code == 200";
    logFalse.Config.LogMessage = "错误分支被误执行";

    Add(g, start, login, http, assertCode, cond, assertTrue, logFalse, setDone, assertDone, end);
    Link(g, start, login);
    Link(g, login, http);
    Link(g, http, assertCode);
    Link(g, assertCode, cond);
    Link(g, cond, assertTrue, "true");
    Link(g, cond, logFalse, "false");
    Link(g, assertTrue, setDone);
    Link(g, setDone, assertDone);
    Link(g, assertDone, end);
    Link(g, logFalse, end);

    var progress = new CollectingProgress();
    await engine.ExecuteAsync(g, progress, CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T1 流程状态 Passed", g.Status.ToString());
    Check(server.LoginCalls == 1, "T1 登录请求到达假服务", $"login={server.LoginCalls}");
    Check(server.UsersAuthorized, "T1 HTTP 携带 Bearer Token + Cookie", $"users={server.UsersCalls}, authorized={server.UsersAuthorized}");
    Check(automation.AuthToken == "tok-123", "T1 浏览器鉴权同步 Token", automation.AuthToken ?? "(null)");
    Check(automation.AuthCookies.Any(c => c.Name == "SESSION" && c.Value == "abc123"),
        "T1 浏览器鉴权同步 Cookie", string.Join(",", automation.AuthCookies.Select(c => $"{c.Name}={c.Value}")));
    Check(assertCode.Status == NodeStatus.Success && assertDone.Status == NodeStatus.Success,
        "T1 断言链全部通过", $"{assertCode.Status}/{assertDone.Status}");
    Check(cond.ResultText.Contains("True"), "T1 条件走 true 分支", cond.ResultText);
    Check(logFalse.Status == NodeStatus.Idle && progress.CountFor(logFalse.Id) == 0,
        "T1 false 分支未执行", $"status={logFalse.Status}, events={progress.CountFor(logFalse.Id)}");
    Check(setDone.ResultText == "done = true", "T1 SetVariable 生效", setDone.ResultText);
}

// ── T2 断言失败阻断下游 ──────────────────────────────────────────
{
    var automation = new FakeAutomation();
    var engine = NewService(automation, null, server.BaseUrl);

    var g = new FlowModel { Name = "T2 断言失败" };
    var start = N("start", NodeType.Start);
    var http = N("http", NodeType.HttpRequest);
    var bad = Assertion("bad", "$.code", "equals", "999");
    var after = SetVar("after", "reached", "yes");
    var end = N("end", NodeType.End);

    foreach (var n in new[] { start, http, bad, after, end }) OutPorts(n);
    http.Config.HttpUrl = "/api/public";

    Add(g, start, http, bad, after, end);
    Link(g, start, http);
    Link(g, http, bad);
    Link(g, bad, after);
    Link(g, after, end);

    var progress = new CollectingProgress();
    await engine.ExecuteAsync(g, progress, CancellationToken.None);

    Check(g.Status == TestFlowStatus.Failed, "T2 流程状态 Failed", g.Status.ToString());
    Check(bad.Status == NodeStatus.Failed, "T2 断言节点 Failed", bad.ResultText);
    Check(after.Status == NodeStatus.Idle && end.Status == NodeStatus.Idle,
        "T2 失败节点下游未执行", $"after={after.Status}, end={end.Status}");
    Check(bad.ResultText.Contains("期望:999"), "T2 失败信息含期望/实际", bad.ResultText);
}

// ── T3 Loop 循环体 + 退出分支 ───────────────────────────────────
{
    var automation = new FakeAutomation();
    var engine = NewService(automation, null, server.BaseUrl);

    var g = new FlowModel { Name = "T3 Loop" };
    var start = N("start", NodeType.Start);
    var initAcc = SetVar("initAcc", "acc", "");
    var setItems = SetVar("setItems", "items", "[\"a\",\"b\",\"c\"]");
    var loop = N("loop", NodeType.Loop);
    var append = SetVar("append", "acc", "${acc}-${item}");
    var assertAcc = Assertion("assertAcc", "${acc}", "equals", "-a-b-c");
    var end = N("end", NodeType.End);

    foreach (var n in new[] { start, initAcc, setItems, append, assertAcc, end }) OutPorts(n);
    OutPorts(loop, "loop", "out");

    loop.Config.LoopDataSource = "items";
    loop.Config.LoopVariable = "item";

    Add(g, start, initAcc, setItems, loop, append, assertAcc, end);
    Link(g, start, initAcc);
    Link(g, initAcc, setItems);
    Link(g, setItems, loop);
    Link(g, loop, append, "loop");
    Link(g, append, loop);
    Link(g, loop, assertAcc, "out");
    Link(g, assertAcc, end);

    var progress = new CollectingProgress();
    await engine.ExecuteAsync(g, progress, CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T3 流程状态 Passed", g.Status.ToString());
    Check(loop.Status == NodeStatus.Success && loop.ResultText.Contains("共 3 次"),
        "T3 循环执行 3 次", loop.ResultText);
    Check(append.ResultText == "acc = -a-b-c", "T3 循环变量逐次累积", append.ResultText);
    Check(assertAcc.Status == NodeStatus.Success, "T3 退出分支断言通过", assertAcc.ResultText);
    Check(end.Status == NodeStatus.Success, "T3 退出后执行 End", end.Status.ToString());
}

// ── T4 Parallel → ParallelJoin ──────────────────────────────────
{
    var automation = new FakeAutomation();
    var engine = NewService(automation, null, server.BaseUrl);

    var g = new FlowModel { Name = "T4 Parallel" };
    var start = N("start", NodeType.Start);
    var parallel = N("parallel", NodeType.Parallel);
    var setA = SetVar("setA", "a", "1");
    var setB = SetVar("setB", "b", "2");
    var join = N("join", NodeType.ParallelJoin);
    var assertBoth = Assertion("assertBoth", "${a}${b}", "equals", "12");
    var end = N("end", NodeType.End);

    foreach (var n in new[] { start, setA, setB, join, assertBoth, end }) OutPorts(n);
    OutPorts(parallel, "p1", "p2");

    Add(g, start, parallel, setA, setB, join, assertBoth, end);
    Link(g, start, parallel);
    Link(g, parallel, setA, "p1");
    Link(g, parallel, setB, "p2");
    Link(g, setA, join);
    Link(g, setB, join);
    Link(g, join, assertBoth);
    Link(g, assertBoth, end);

    var progress = new CollectingProgress();
    await engine.ExecuteAsync(g, progress, CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T4 流程状态 Passed", g.Status.ToString());
    Check(setA.Status == NodeStatus.Success && setB.Status == NodeStatus.Success,
        "T4 两个并行分支均执行", $"setA={setA.Status}, setB={setB.Status}");
    Check(parallel.ResultText.Contains("2 个并行分支"), "T4 Parallel 结果", parallel.ResultText);
    Check(join.Status == NodeStatus.Success && assertBoth.Status == NodeStatus.Success,
        "T4 汇合后继续执行", $"join={join.Status}, assert={assertBoth.Status}");
}

// ── T5 Switch default 分支 ──────────────────────────────────────
{
    var automation = new FakeAutomation();
    var engine = NewService(automation, null, server.BaseUrl);

    var g = new FlowModel { Name = "T5 Switch" };
    var start = N("start", NodeType.Start);
    var setKind = SetVar("setKind", "kind", "B");
    var sw = N("sw", NodeType.Switch);
    var assertA = Assertion("assertA", "${kind}", "equals", "B");
    var logDefault = N("logDefault", NodeType.Log);
    var end = N("end", NodeType.End);

    foreach (var n in new[] { start, setKind, assertA, logDefault, end }) OutPorts(n);
    OutPorts(sw, "A", "default");
    sw.Config.SwitchExpression = "${kind}";
    logDefault.Config.LogMessage = "default 分支";

    Add(g, start, setKind, sw, assertA, logDefault, end);
    Link(g, start, setKind);
    Link(g, setKind, sw);
    Link(g, sw, assertA, "A");
    Link(g, sw, logDefault, "default");
    Link(g, assertA, end);
    Link(g, logDefault, end);

    var progress = new CollectingProgress();
    await engine.ExecuteAsync(g, progress, CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T5 流程状态 Passed", g.Status.ToString());
    Check(logDefault.Status == NodeStatus.Success, "T5 命中 default 分支", sw.ResultText);
    Check(assertA.Status == NodeStatus.Idle, "T5 A 分支未执行", assertA.Status.ToString());
}

// ── T6 UI 节点全链路 ────────────────────────────────────────────
{
    var automation = new FakeAutomation();
    var engine = NewService(automation, null, server.BaseUrl);

    var g = new FlowModel { Name = "T6 UI 自动化" };
    var start = N("start", NodeType.Start);
    var browser = N("browser", NodeType.BrowserOpen);
    var nav = N("nav", NodeType.Navigate);
    var wait = N("wait", NodeType.WaitElement);
    var find = N("find", NodeType.FindElement);
    var text = N("text", NodeType.GetText);
    var input = N("input", NodeType.Input);
    var click = N("click", NodeType.Click);
    var select = N("select", NodeType.Select);
    var shot = N("shot", NodeType.Screenshot);
    var assertText = Assertion("assertText", "${titleText}", "contains", "Hello");
    var end = N("end", NodeType.End);

    foreach (var n in new[] { start, browser, nav, wait, find, text, input, click, select, shot, assertText, end })
        OutPorts(n);

    browser.Config.BrowserType = "Chrome";
    browser.Config.NavigateUrl = "data:text/html,<h1 id='title'>Hello Flow</h1>";
    nav.Config.NavigateUrl = "/console";
    wait.Config.Selector = "#title";
    find.Config.Selector = "#title";
    find.Config.OutputVariable = "titleElement";
    // GetText 留空 selector，验证 __last_element_selector__ 兜底
    text.Config.OutputVariable = "titleText";
    input.Config.InputValue = "hello ${titleText}";
    click.Config.Selector = "#btn";
    select.Config.Selector = "#lang";
    select.Config.SelectValue = "zh";
    shot.Config.ScreenshotPath = "artifacts/ui.png";

    Add(g, start, browser, nav, wait, find, text, input, click, select, shot, assertText, end);
    Link(g, start, browser);
    Link(g, browser, nav);
    Link(g, nav, wait);
    Link(g, wait, find);
    Link(g, find, text);
    Link(g, text, input);
    Link(g, input, click);
    Link(g, click, select);
    Link(g, select, shot);
    Link(g, shot, assertText);
    Link(g, assertText, end);

    var progress = new CollectingProgress();
    await engine.ExecuteAsync(g, progress, CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T6 流程状态 Passed", g.Status.ToString());
    Check(automation.Calls.Contains("ensure:Chrome"), "T6 BrowserOpen 调用 EnsureReady", string.Join(" | ", automation.Calls.Take(4)));
    Check(automation.Calls.Any(c => c.StartsWith("navigate:data:text/html")), "T6 data URL 直接导航", automation.Calls.FirstOrDefault(c => c.StartsWith("navigate:")) ?? "");
    Check(automation.Calls.Contains($"navigate:{server.BaseUrl}/console"), "T6 相对地址按 BaseUrl 解析", automation.Calls.FirstOrDefault(c => c.Contains("/console")) ?? "");
    Check(automation.Calls.Contains("text:#title"), "T6 GetText 继承 FindElement 选择器", string.Join(" | ", automation.Calls));
    Check(input.ResultText == "输入值: hello Hello Flow", "T6 Input 模板替换", input.ResultText);
    Check(automation.Calls.Contains("click:#btn") && automation.Calls.Contains("select:#lang=zh"),
        "T6 Click/Select 调用", string.Join(" | ", automation.Calls));
    Check(shot.ResultText.Contains("ui.png"), "T6 Screenshot 路径", shot.ResultText);
    Check(assertText.Status == NodeStatus.Success, "T6 UI 文本断言通过", assertText.ResultText);
}

// ── T7 UI 失败阻断下游 ──────────────────────────────────────────
{
    var automation = new FakeAutomation();
    automation.Missing.Add("#missing");
    var engine = NewService(automation, null, server.BaseUrl);

    var g = new FlowModel { Name = "T7 UI 失败" };
    var start = N("start", NodeType.Start);
    var wait = N("wait", NodeType.WaitElement);
    var after = N("after", NodeType.Log);
    var end = N("end", NodeType.End);

    foreach (var n in new[] { start, wait, after, end }) OutPorts(n);
    wait.Config.Selector = "#missing";
    after.Config.LogMessage = "不应执行";

    Add(g, start, wait, after, end);
    Link(g, start, wait);
    Link(g, wait, after);
    Link(g, after, end);

    var progress = new CollectingProgress();
    await engine.ExecuteAsync(g, progress, CancellationToken.None);

    Check(g.Status == TestFlowStatus.Failed, "T7 流程状态 Failed", g.Status.ToString());
    Check(wait.Status == NodeStatus.Failed && wait.ResultText.Contains("等待元素失败"),
        "T7 UI 失败信息冒泡", wait.ResultText);
    Check(after.Status == NodeStatus.Idle && end.Status == NodeStatus.Idle,
        "T7 UI 失败阻断下游", $"after={after.Status}, end={end.Status}");
}

// ── T8 Script + SQLite ─────────────────────────────────────────
{
    var dbPath = Path.Combine(Path.GetTempPath(), $"flow_engine_{Guid.NewGuid():N}.db");
    try { SQLitePCL.Batteries_V2.Init(); } catch { }

    await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
    {
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT);" +
            "INSERT INTO people (id, name) VALUES (1, 'Alice'), (2, 'Bob');";
        await cmd.ExecuteNonQueryAsync();
    }

    var automation = new FakeAutomation();
    var scripts = new FakeScriptRunner();
    var engine = NewService(automation, scripts, server.BaseUrl);

    var g = new FlowModel { Name = "T8 Script+SQLite" };
    var start = N("start", NodeType.Start);
    var script = N("script", NodeType.Script);
    var assertScript = Assertion("assertScript", "${scriptOut}", "equals", "SCRIPT_OK");
    var query = N("query", NodeType.Database);
    var assertRows = Assertion("assertRows", "${rows}", "contains", "Alice");
    var update = N("update", NodeType.Database);
    var query2 = N("query2", NodeType.Database);
    var assertUpdated = Assertion("assertUpdated", "${rows2}", "contains", "Alicia");
    var end = N("end", NodeType.End);

    foreach (var n in new[] { start, script, assertScript, query, assertRows, update, query2, assertUpdated, end })
        OutPorts(n);

    script.Config.ScriptCode = "return 1 + 1;";
    script.Config.OutputVariable = "scriptOut";

    query.Config.DbType = "SQLite";
    query.Config.DbConnectionString = dbPath;
    query.Config.SqlQuery = "SELECT name FROM people ORDER BY id";
    query.Config.OutputVariable = "rows";

    update.Config.DbType = "SQLite";
    update.Config.DbConnectionString = dbPath;
    update.Config.SqlQuery = "UPDATE people SET name='Alicia' WHERE id=1";

    query2.Config.DbType = "SQLite";
    query2.Config.DbConnectionString = dbPath;
    query2.Config.SqlQuery = "SELECT name FROM people ORDER BY id";
    query2.Config.OutputVariable = "rows2";

    Add(g, start, script, assertScript, query, assertRows, update, query2, assertUpdated, end);
    Link(g, start, script);
    Link(g, script, assertScript);
    Link(g, assertScript, query);
    Link(g, query, assertRows);
    Link(g, assertRows, update);
    Link(g, update, query2);
    Link(g, query2, assertUpdated);
    Link(g, assertUpdated, end);

    var progress = new CollectingProgress();
    await engine.ExecuteAsync(g, progress, CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T8 流程状态 Passed", g.Status.ToString());
    Check(scripts.Codes.Count == 1, "T8 Script 节点调用执行器", string.Join(" | ", scripts.Codes));
    Check(script.ResultText.Contains("SCRIPT_OK"), "T8 Script 返回值入变量", script.ResultText);
    Check(query.ResultText.Contains("查询完成 | 2 行"), "T8 SQLite SELECT", query.ResultText);
    Check(update.ResultText.Contains("影响 1 行"), "T8 SQLite UPDATE", update.ResultText);
    Check(assertUpdated.Status == NodeStatus.Success, "T8 更新后复查", assertUpdated.ResultText);
}

// ── T8b 真实 Roslyn 脚本执行器（不是假实现）─────────────────────
{
    var runner = new Agent.Services.FlowScriptRunner();
    var vars = new Dictionary<string, object> { ["base"] = 40 };

    string result = await runner.ExecuteAsync(
        "Set(\"answer\", Str(\"base\") + \"2\"); Result = Vars[\"answer\"];",
        vars,
        CancellationToken.None);

    Check(result == "402", "T8b Roslyn 基本脚本 + Globals 读写", result);
    Check(vars.TryGetValue("answer", out var answer) && answer?.ToString() == "402",
        "T8b 脚本 Set() 回写变量", answer?.ToString() ?? "(null)");

    string jsonResult = await runner.ExecuteAsync(
        "var o = Newtonsoft.Json.Linq.JObject.Parse(\"{\\\"a\\\":1}\"); Result = (int)o[\"a\"] + 1;",
        new Dictionary<string, object>(),
        CancellationToken.None);

    Check(jsonResult == "2", "T8b Roslyn 引用 Newtonsoft.Json", jsonResult);
}

// ── T9 取消 ────────────────────────────────────────────────────
{
    var automation = new FakeAutomation();
    var engine = NewService(automation, null, server.BaseUrl);

    var g = new FlowModel { Name = "T9 取消" };
    var start = N("start", NodeType.Start);
    var delay = N("delay", NodeType.Delay);
    var end = N("end", NodeType.End);
    foreach (var n in new[] { start, delay, end }) OutPorts(n);
    delay.Config.DelayMs = 30000;

    Add(g, start, delay, end);
    Link(g, start, delay);
    Link(g, delay, end);

    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
    bool threw = false;
    try
    {
        await engine.ExecuteAsync(g, new CollectingProgress(), cts.Token);
    }
    catch (OperationCanceledException)
    {
        threw = true;
    }

    Check(threw, "T9 取消抛出 OperationCanceledException", threw ? "已取消" : "未取消");
    Check(delay.Status == NodeStatus.Skipped, "T9 执行中节点标记 Skipped", delay.Status.ToString());
    Check(end.Status == NodeStatus.Idle, "T9 取消后不继续执行", end.Status.ToString());
    Check(g.Status == TestFlowStatus.Failed, "T9 流程状态 Failed", g.Status.ToString());
}

// ── T10 Trigger 未连线回退 Start ───────────────────────────────
{
    var automation = new FakeAutomation();
    var engine = NewService(automation, null, server.BaseUrl);

    var g = new FlowModel { Name = "T10 Trigger 回退" };
    var trigger = N("trigger", NodeType.Trigger);
    var start = N("start", NodeType.Start);
    var log = N("log", NodeType.Log);
    var end = N("end", NodeType.End);
    foreach (var n in new[] { trigger, start, log, end }) OutPorts(n);
    log.Config.LogMessage = "回退成功";

    Add(g, trigger, start, log, end);
    Link(g, start, log);
    Link(g, log, end);

    var progress = new CollectingProgress();
    await engine.ExecuteAsync(g, progress, CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T10 流程状态 Passed", g.Status.ToString());
    Check(log.Status == NodeStatus.Success, "T10 从 Start 开始执行", log.ResultText);
    Check(trigger.Status == NodeStatus.Idle, "T10 未连线的 Trigger 未执行", trigger.Status.ToString());
}

// ── T11 真实 Chromium 冒烟（可选：FLOW_LIVE_UI=1）──────────────
if (Environment.GetEnvironmentVariable("FLOW_LIVE_UI") == "1")
{
    string htmlPath = Path.Combine(Path.GetTempPath(), $"flow_live_{Guid.NewGuid():N}.html");
    string shotName = $"flow-live-{Guid.NewGuid():N}.png";
    await File.WriteAllTextAsync(htmlPath, """
        <!doctype html>
        <html>
        <head><meta charset="utf-8"><title>Flow Live</title></head>
        <body>
          <h1 id="title">Hello Flow</h1>
          <button id="btn" onclick="document.getElementById('out').textContent='clicked'">Go</button>
          <div id="out">idle</div>
          <select id="lang">
            <option value="zh">中文</option>
            <option value="en">English</option>
          </select>
        </body>
        </html>
        """, Encoding.UTF8);

    var automation = new Agent.Services.FlowBrowserAutomation(new StubPerf());
    var engine = new FlowService(null!, null!, automation, null, null);

    var g = new FlowModel { Name = "T11 真实 Chromium" };
    var start = N("start", NodeType.Start);
    var browser = N("browser", NodeType.BrowserOpen);
    var wait = N("wait", NodeType.WaitElement);
    var find = N("find", NodeType.FindElement);
    var text = N("text", NodeType.GetText);
    var click = N("click", NodeType.Click);
    var delay = N("delay", NodeType.Delay);
    var text2 = N("text2", NodeType.GetText);
    var select = N("select", NodeType.Select);
    var shot = N("shot", NodeType.Screenshot);
    var assertTitle = Assertion("assertTitle", "${titleText}", "contains", "Hello");
    var assertOut = Assertion("assertOut", "${outText}", "equals", "clicked");
    var close = N("close", NodeType.CloseBrowser);
    var end = N("end", NodeType.End);

    foreach (var n in new[] { start, browser, wait, find, text, click, delay, text2, select, shot, assertTitle, assertOut, close, end })
        OutPorts(n);

    browser.Config.BrowserType = "Headless";
    browser.Config.NavigateUrl = new Uri(htmlPath).AbsoluteUri;
    wait.Config.Selector = "#title";
    find.Config.Selector = "#title";
    text.Config.OutputVariable = "titleText";
    click.Config.Selector = "#btn";
    delay.Config.DelayMs = 400;
    text2.Config.Selector = "#out";
    text2.Config.OutputVariable = "outText";
    select.Config.Selector = "#lang";
    select.Config.SelectValue = "en";
    shot.Config.ScreenshotPath = shotName;

    Add(g, start, browser, wait, find, text, click, delay, text2, select, shot, assertTitle, assertOut, close, end);
    Link(g, start, browser);
    Link(g, browser, wait);
    Link(g, wait, find);
    Link(g, find, text);
    Link(g, text, click);
    Link(g, click, delay);
    Link(g, delay, text2);
    Link(g, text2, select);
    Link(g, select, shot);
    Link(g, shot, assertTitle);
    Link(g, assertTitle, assertOut);
    Link(g, assertOut, close);
    Link(g, close, end);

    bool liveThrew = false;
    string liveError = "";
    try
    {
        using var liveCts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await engine.ExecuteAsync(g, new CollectingProgress(), liveCts.Token);
    }
    catch (Exception ex)
    {
        liveThrew = true;
        liveError = ex.Message;
    }
    finally
    {
        try { await automation.CloseAsync(CancellationToken.None); } catch { }
    }

    Check(!liveThrew, "T11 真实 Chromium 执行未抛异常", liveThrew ? liveError : "ok");
    Check(g.Status == TestFlowStatus.Passed, "T11 真实浏览器流程 Passed", g.Status.ToString());
    Check(text.ResultText.Contains("Hello Flow"), "T11 真实浏览器读取标题", text.ResultText);
    Check(assertOut.Status == NodeStatus.Success, "T11 点击后文本变化", assertOut.ResultText);
    Check(select.Status == NodeStatus.Success, "T11 原生 select 选择", select.ResultText);

    string shotPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestStudio", "Screenshots", shotName);
    Check(File.Exists(shotPath), "T11 截图文件落盘", shotPath);
    try { File.Delete(shotPath); } catch { }
    try { File.Delete(htmlPath); } catch { }
}
else
{
    Console.WriteLine("  [SKIP] T11 真实 Chromium 冒烟（设置 FLOW_LIVE_UI=1 运行）");
}

// ── T12 真实 SUT 登录流程（可选：FLOW_LIVE_SUT=1）──────────────
if (Environment.GetEnvironmentVariable("FLOW_LIVE_SUT") == "1")
{
    string? configPath = Environment.GetEnvironmentVariable("SUT_CONFIG");
    if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
    {
        var root = FindRepoRoot();
        if (root != null)
            configPath = Path.Combine(root, "src", "TestStudio", "bin", "Debug",
                "net10.0-windows10.0.19041.0", "TestStudio", "config.json");
    }

    if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
    {
        Console.WriteLine("  [SKIP] T12 真实 SUT 登录（未找到 config.json；可用 SUT_CONFIG/SUT_URL/SUT_USER/SUT_PASS）");
    }
    else
    {
        using var cfg = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(configPath));
        var uc = cfg.RootElement.GetProperty("UserConfig");
        string loginUrl = Environment.GetEnvironmentVariable("SUT_URL")
                          ?? uc.GetProperty("Url").GetString() ?? "";
        string sutUser = Environment.GetEnvironmentVariable("SUT_USER")
                         ?? uc.GetProperty("Username").GetString() ?? "";
        string sutPass = Environment.GetEnvironmentVariable("SUT_PASS")
                         ?? uc.GetProperty("Password").GetString() ?? "";

        if (string.IsNullOrWhiteSpace(loginUrl) || string.IsNullOrWhiteSpace(sutUser) || string.IsNullOrWhiteSpace(sutPass))
        {
            Console.WriteLine("  [SKIP] T12 真实 SUT 登录（UserConfig 缺少 Url/Username/Password）");
        }
        else
        {
            var automation = new Agent.Services.FlowBrowserAutomation(new StubPerf());
            var engine = new FlowService(null!, null!, automation, null, null);

            var g = new FlowModel { Name = "T12 真实 SUT 登录" };
            var start = N("start", NodeType.Start);
            var browser = N("browser", NodeType.BrowserOpen);
            var waitUser = N("waitUser", NodeType.WaitElement);
            var inputUser = N("inputUser", NodeType.Input);
            var inputPass = N("inputPass", NodeType.Input);
            var clickLogin = N("clickLogin", NodeType.Click);
            var waitMenu = N("waitMenu", NodeType.WaitElement);
            var getMenu = N("getMenu", NodeType.GetText);
            var shot = N("shot", NodeType.Screenshot);
            var assertLogin = Assertion("assertLogin", "${loginMenuText}", "contains", "数据查询");
            var close = N("close", NodeType.CloseBrowser);
            var end = N("end", NodeType.End);

            foreach (var n in new[] { start, browser, waitUser, inputUser, inputPass, clickLogin, waitMenu, getMenu, shot, assertLogin, close, end })
                OutPorts(n);

            string userSelector = "input[placeholder=\"请输入登录名\"]";
            string passSelector = "input[placeholder=\"请输入密码\"]";
            string menuSelector = "li.el-menu-item:has-text(\"数据查询\")";
            string shotName = $"sut-login-{Guid.NewGuid():N}.png";

            browser.Config.BrowserType = "Headless";
            browser.Config.NavigateUrl = loginUrl;
            waitUser.Config.Selector = userSelector;
            waitUser.Config.WaitTimeout = 30_000;
            inputUser.Config.Selector = userSelector;
            inputUser.Config.InputValue = sutUser;
            inputPass.Config.Selector = passSelector;
            inputPass.Config.InputValue = sutPass;
            clickLogin.Config.Selector = "button:has-text(\"登录\")";
            waitMenu.Config.Selector = menuSelector;
            waitMenu.Config.WaitTimeout = 30_000;
            getMenu.Config.Selector = menuSelector;
            getMenu.Config.OutputVariable = "loginMenuText";
            shot.Config.ScreenshotPath = shotName;

            Add(g, start, browser, waitUser, inputUser, inputPass, clickLogin, waitMenu, getMenu, shot, assertLogin, close, end);
            Link(g, start, browser);
            Link(g, browser, waitUser);
            Link(g, waitUser, inputUser);
            Link(g, inputUser, inputPass);
            Link(g, inputPass, clickLogin);
            Link(g, clickLogin, waitMenu);
            Link(g, waitMenu, getMenu);
            Link(g, getMenu, shot);
            Link(g, shot, assertLogin);
            Link(g, assertLogin, close);
            Link(g, close, end);

            bool sutThrew = false;
            string sutError = "";
            try
            {
                using var liveCts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await engine.ExecuteAsync(g, new CollectingProgress(), liveCts.Token);
            }
            catch (Exception ex)
            {
                sutThrew = true;
                sutError = ex.Message;
            }
            finally
            {
                try { await automation.CloseAsync(CancellationToken.None); } catch { }
            }

            Console.WriteLine($"  [INFO] T12 目标: {loginUrl}  用户: {sutUser}");
            Check(!sutThrew, "T12 登录流程执行未抛异常", sutThrew ? sutError : "ok");
            Check(g.Status == TestFlowStatus.Passed, "T12 流程 Passed", g.Status.ToString());
            Check(waitUser.Status == NodeStatus.Success, "T12 登录页已加载", waitUser.ResultText);
            Check(clickLogin.Status == NodeStatus.Success, "T12 已点击登录", clickLogin.ResultText);
            Check(waitMenu.Status == NodeStatus.Success, "T12 登录成功（进入主界面）", waitMenu.ResultText);
            Check(getMenu.ResultText.Contains("数据查询"), "T12 读取到登录后菜单", getMenu.ResultText);
            Check(assertLogin.Status == NodeStatus.Success, "T12 断言登录成功", assertLogin.ResultText);
            Check(!g.Nodes.Any(n => !string.IsNullOrEmpty(n.ResultText)
                                    && n.ResultText.Contains(sutPass, StringComparison.Ordinal)),
                "T12 密码未写入节点日志", "ok");

            string shotPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestStudio", "Screenshots", shotName);
            Check(File.Exists(shotPath), "T12 登录后截图落盘", shotPath);
        }
    }
}
else
{
    Console.WriteLine("  [SKIP] T12 真实 SUT 登录（设置 FLOW_LIVE_SUT=1 运行）");
}

// ── T13 流程文件创建/保存/读取（StorageService 回归）────────────
{
    var store = new StorageService(
        new Lazy<IDocumentService>(() => throw new InvalidOperationException("T13 不需要文档服务")),
        new Prism.Events.EventAggregator());

    string wsName = "verify_ws_" + Guid.NewGuid().ToString("N")[..8];
    string productName = "VerifyProduct";
    string versionName = "V9.9";

    var ws = new WorkspaceModel { Name = wsName, LastProductName = productName };
    var product = new ProductModel { ProductName = productName };
    var version = new VersionModel { VersionNumber = versionName };
    product.ProductVersions.Add(version);
    product.ActiveVersionModel = version;
    ws.ProductModels.Add(productName, product);
    store.ConfigModel.Workspaces.Add(wsName, ws);
    store.ConfigModel.CurrentWorkspaceName = wsName;

    string flowDir = store.GetFolder(wsName, productName, versionName, FolderCategory.FlowGraph);
    Check(Directory.Exists(flowDir), "T13 FlowGraph 目录可创建", flowDir);

    string flowId = Guid.NewGuid().ToString("N");
    var saved = new FlowModel
    {
        Id = flowId,
        Name = "T13 保存回归",
        Type = TestType.Performance,
        Description = "创建/保存/读取",
        Origin = TestFlowGraph.Generate,
        CreateBy = "AI",
        ImportOrCreatedDate = "2026-10-25 10:00:00",
        LastModifiedDate = DateTime.Now,
        Status = TestFlowStatus.NotRun
    };
    var n1 = N("n1", NodeType.Start, "开始");
    var n2 = N("n2", NodeType.HttpRequest, "请求");
    OutPorts(n1);
    OutPorts(n2);
    Add(saved, n1, n2);
    Link(saved, n1, n2);
    saved.Variables["token"] = "abc";
    n2.Config.HttpUrl = "/api/ping";

    bool saveThrew = false;
    string saveErr = "";
    try { store.SaveFlowGraph(saved); }
    catch (Exception ex) { saveThrew = true; saveErr = ex.Message; }
    Check(!saveThrew, "T13 首次保存成功", saveThrew ? saveErr : "ok");

    string expectedFile = Path.Combine(flowDir, flowId + ".json");
    Check(File.Exists(expectedFile), "T13 保存文件名 = <Id>.json", expectedFile);

    JObject? raw = File.Exists(expectedFile) ? JObject.Parse(File.ReadAllText(expectedFile)) : null;
    Check(raw != null
          && raw.Value<JArray>("Nodes")?.Count == 2
          && raw.Value<JObject>("Variables")?.Value<string>("token") == "abc"
          && raw["Type"] != null,
        "T13 磁盘 JSON 含节点/变量/类型",
        raw == null ? "(文件不存在)" : raw.ToString(Newtonsoft.Json.Formatting.None));

    var loaded = store.GetFlowGraphs().FirstOrDefault(f => f.Id == flowId);
    Check(loaded != null, "T13 GetFlowGraphs 能读回流程", loaded == null ? "(未找到)" : loaded.Name);
    Check(loaded?.FilePath == expectedFile, "T13 读回 FilePath 指向实际文件", loaded?.FilePath ?? "(null)");
    Check(loaded != null
          && loaded.Nodes.Count == 2
          && loaded.Connections.Count == 1
          && loaded.Variables.TryGetValue("token", out var tokenVal)
          && tokenVal?.ToString() == "abc"
          && loaded.Type == TestType.Performance,
        "T13 读回节点/连线/变量/类型完整",
        loaded == null ? "(null)" : $"nodes={loaded.Nodes.Count}, conns={loaded.Connections.Count}, type={loaded.Type}");

    // 历史文件缺 Id/Name（早期保存 bug）→ 读取时按文件名修复
    string legacyStem = "legacy-" + Guid.NewGuid().ToString("N")[..6];
    string legacyFile = Path.Combine(flowDir, legacyStem + ".json");
    File.WriteAllText(legacyFile,
        "{\"name\":\"\",\"nodes\":[{\"id\":\"a\",\"type\":\"Start\"}],\"connections\":[]}");
    var legacy = store.GetFlowGraphs().FirstOrDefault(f => f.FilePath == legacyFile);
    Check(legacy != null && legacy.Id == legacyStem && legacy.Name == legacyStem,
        "T13 历史流程缺 Id/Name 自动修复",
        legacy == null ? "(未找到)" : $"id={legacy.Id}, name={legacy.Name}");

    // 无 Id 保存必须被拒绝，且不能生成伪文件
    bool emptyIdRejected = false;
    try { store.SaveFlowGraph(new FlowModel { Name = "无 Id" }); }
    catch (InvalidOperationException) { emptyIdRejected = true; }
    Check(emptyIdRejected
          && !File.Exists(Path.Combine(flowDir, ".json"))
          && Directory.GetFiles(flowDir, "*.json").Length == 2,
        "T13 空 Id 保存被拒绝且不落盘",
        emptyIdRejected ? "抛出 InvalidOperationException" : "未抛异常");

    // 没有工作空间/产品/版本时保存必须报错（旧代码会写坏目录）
    store.ConfigModel.CurrentWorkspaceName = null;
    store.ConfigModel.Workspaces.Clear();
    bool noContextRejected = false;
    string noCtxErr = "";
    try { store.SaveFlowGraph(saved); }
    catch (InvalidOperationException ex) { noContextRejected = true; noCtxErr = ex.Message; }
    Check(noContextRejected && noCtxErr.Contains("保存目录"),
        "T13 未选产品/版本保存被拒绝", noContextRejected ? noCtxErr : "未抛异常");

    try { Directory.Delete(Path.Combine(store.WorkspacesRoot, wsName), true); } catch { }
}

// ── T14 执行连线高亮 ────────────────────────────────────────────
{
    var automation = new FakeAutomation();
    var engine = NewService(automation, null, server.BaseUrl);

    var g = new FlowModel { Name = "T14 连线高亮" };
    var start = N("start", NodeType.Start);
    var cond = N("cond", NodeType.Condition);
    var yes = SetVar("yes", "branch", "true");
    var no = SetVar("no", "branch", "false");
    var end = N("end", NodeType.End);
    foreach (var n in new[] { start, yes, no, end }) OutPorts(n);
    OutPorts(cond, "true", "false");
    cond.Config.ConditionExpression = "1 == 1";

    Add(g, start, cond, yes, no, end);
    Link(g, start, cond);
    Link(g, cond, yes, "true");
    Link(g, cond, no, "false");
    Link(g, yes, end);
    Link(g, no, end);

    var startEdge = g.Connections.First(c => c.SourceNodeId == start.Id);
    var trueEdge = g.Connections.First(c => c.SourceNodeId == cond.Id && c.TargetNodeId == yes.Id);
    var falseEdge = g.Connections.First(c => c.SourceNodeId == cond.Id && c.TargetNodeId == no.Id);
    var endEdge = g.Connections.First(c => c.SourceNodeId == yes.Id);

    await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T14 流程状态 Passed", g.Status.ToString());
    Check(startEdge.IsActive && trueEdge.IsActive && endEdge.IsActive,
        "T14 已执行连线高亮",
        $"{startEdge.IsActive}/{trueEdge.IsActive}/{endEdge.IsActive}");
    Check(!falseEdge.IsActive, "T14 未走分支连线保持暗色", falseEdge.IsActive.ToString());
}

// ── T15 WebSocket 节点（本地 echo 服务）─────────────────────────
{
    await using var wsServer = new EchoWebSocketServer();

    var engine = new FlowService(null!, null!, new FakeAutomation(), null, null);
    var g = new FlowModel { Name = "T15 WebSocket" };
    var start = N("start", NodeType.Start);
    var connect = N("ws_connect", NodeType.WebSocket);
    var send = N("ws_send", NodeType.WebSocket);
    var recv = N("ws_recv", NodeType.WebSocket);
    var assertWs = Assertion("assertWs", "${ws_message}", "equals", "echo:hello");
    var close = N("ws_close", NodeType.WebSocket);
    var end = N("end", NodeType.End);
    foreach (var n in new[] { start, connect, send, recv, assertWs, close, end }) OutPorts(n);

    connect.Config.WsOperation = "Connect";
    connect.Config.WsConnectionName = "ws1";
    connect.Config.WsUrl = wsServer.Url;
    send.Config.WsOperation = "Send";
    send.Config.WsConnectionName = "ws1";
    send.Config.WsSendMessage = "hello";
    recv.Config.WsOperation = "Receive";
    recv.Config.WsConnectionName = "ws1";
    recv.Config.WsTimeoutMs = 5000;
    recv.Config.OutputVariable = "ws_message";
    close.Config.WsOperation = "Close";
    close.Config.WsConnectionName = "ws1";

    Add(g, start, connect, send, recv, assertWs, close, end);
    Link(g, start, connect);
    Link(g, connect, send);
    Link(g, send, recv);
    Link(g, recv, assertWs);
    Link(g, assertWs, close);
    Link(g, close, end);

    await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T15 WebSocket 流程 Passed", g.Status.ToString());
    Check(connect.Status == NodeStatus.Success && close.Status == NodeStatus.Success,
        "T15 WebSocket 连接/关闭", $"{connect.Status}/{close.Status}");
    Check(recv.ResultText.Contains("echo:hello"), "T15 WebSocket 收到回显", recv.ResultText);
    Check(assertWs.Status == NodeStatus.Success, "T15 WebSocket 断言通过", assertWs.ResultText);
}

// ── T16 MQTT 节点（本地最小 broker）──────────────────────────────
{
    await using var broker = new MiniMqttBroker();

    var engine = new FlowService(null!, null!, new FakeAutomation(), null, null);
    var g = new FlowModel { Name = "T16 MQTT" };
    var start = N("start", NodeType.Start);
    var connect = N("mqtt_connect", NodeType.Mqtt);
    var subscribe = N("mqtt_sub", NodeType.Mqtt);
    var assertMqtt = Assertion("assertMqtt", "${mqtt_message}", "equals", "hello-from-broker");
    var publish = N("mqtt_pub", NodeType.Mqtt);
    var disconnect = N("mqtt_disconnect", NodeType.Mqtt);
    var end = N("end", NodeType.End);
    foreach (var n in new[] { start, connect, subscribe, assertMqtt, publish, disconnect, end }) OutPorts(n);

    connect.Config.MqttOperation = "Connect";
    connect.Config.MqttConnectionName = "mqtt1";
    connect.Config.MqttServer = broker.Url;
    subscribe.Config.MqttOperation = "Subscribe";
    subscribe.Config.MqttConnectionName = "mqtt1";
    subscribe.Config.MqttTopic = "test/topic";
    subscribe.Config.MqttTimeoutMs = 5000;
    subscribe.Config.OutputVariable = "mqtt_message";
    publish.Config.MqttOperation = "Publish";
    publish.Config.MqttConnectionName = "mqtt1";
    publish.Config.MqttTopic = "test/out";
    publish.Config.MqttPayload = "hello-from-client";
    disconnect.Config.MqttOperation = "Disconnect";
    disconnect.Config.MqttConnectionName = "mqtt1";

    Add(g, start, connect, subscribe, assertMqtt, publish, disconnect, end);
    Link(g, start, connect);
    Link(g, connect, subscribe);
    Link(g, subscribe, assertMqtt);
    Link(g, assertMqtt, publish);
    Link(g, publish, disconnect);
    Link(g, disconnect, end);

    await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T16 MQTT 流程 Passed", g.Status.ToString());
    Check(subscribe.ResultText.Contains("hello-from-broker"), "T16 MQTT 收到订阅消息", subscribe.ResultText);
    Check(assertMqtt.Status == NodeStatus.Success, "T16 MQTT 断言通过", assertMqtt.ResultText);
    Check(broker.Published.Any(p => p.Topic == "test/out" && p.Payload == "hello-from-client"),
        "T16 MQTT 发布到达 broker", string.Join(" | ", broker.Published.Select(p => $"{p.Topic}:{p.Payload}")));
}

// ── T17 文件/数据驱动：CSV / Excel / JSON + Loop 数据源 ──────────
{
    string dir = Path.Combine(Path.GetTempPath(), "flow-data-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    string csvPath = Path.Combine(dir, "users.csv");
    string xlsxPath = Path.Combine(dir, "users.xlsx");
    string jsonPath = Path.Combine(dir, "config.json");

    try
    {
        var engine = NewService(new FakeAutomation(), null, server.BaseUrl);
        var g = new FlowModel { Name = "T17 文件数据驱动" };
        var start = N("start", NodeType.Start);
        var writeCsv = N("write_csv", NodeType.FileData);
        var readCsv = N("read_csv", NodeType.FileData);
        var extractName = N("extract_name", NodeType.Extractor);
        var assertName = Assertion("assert_name", "${first_name}", "equals", "Alice");
        var loop = N("loop_rows", NodeType.Loop);
        var assertRow = Assertion("assert_row", "${row.name}", "notEmpty", "");
        var writeXlsx = N("write_xlsx", NodeType.FileData);
        var readXlsx = N("read_xlsx", NodeType.FileData);
        var extractAge = N("extract_age", NodeType.Extractor);
        var assertAge = Assertion("assert_age", "${second_age}", "equals", "25");
        var writeJson = N("write_json", NodeType.FileData);
        var readJson = N("read_json", NodeType.FileData);
        var assertJson = Assertion("assert_json", "$.ok", "isTrue", "");
        var deleteCsv = N("delete_csv", NodeType.FileData);
        var existsCsv = N("exists_csv", NodeType.FileData);
        var assertDeleted = Assertion("assert_deleted", "${csv_exists}", "equals", "false");
        var end = N("end", NodeType.End);

        foreach (var n in new[]
        {
            start, writeCsv, readCsv, extractName, assertName, assertRow,
            writeXlsx, readXlsx, extractAge, assertAge, writeJson, readJson,
            assertJson, deleteCsv, existsCsv, assertDeleted, end
        }) OutPorts(n);
        OutPorts(loop, "loop", "out");

        writeCsv.Config.FileOperation = "Write";
        writeCsv.Config.FilePath = csvPath;
        writeCsv.Config.FileFormat = "CSV";
        writeCsv.Config.FileHasHeader = true;
        writeCsv.Config.FileData =
            "[{\"name\":\"Alice\",\"age\":\"30\"},{\"name\":\"Bob\",\"age\":\"25\"}]";

        readCsv.Config.FileOperation = "Read";
        readCsv.Config.FilePath = csvPath;
        readCsv.Config.FileFormat = "Auto";
        readCsv.Config.FileHasHeader = true;
        readCsv.Config.OutputVariable = "file_rows";

        extractName.Config.ExtractorType = "JsonPath";
        extractName.Config.ExtractorPattern = "$[0].name";
        extractName.Config.ExtractorSource = "file_rows";
        extractName.Config.OutputVariable = "first_name";

        loop.Config.LoopDataSource = "file_rows";
        loop.Config.LoopVariable = "row";

        writeXlsx.Config.FileOperation = "Write";
        writeXlsx.Config.FilePath = xlsxPath;
        writeXlsx.Config.FileFormat = "Excel";
        writeXlsx.Config.FileSheet = "Users";
        writeXlsx.Config.FileHasHeader = true;
        writeXlsx.Config.FileData =
            "[{\"name\":\"Alice\",\"age\":\"30\"},{\"name\":\"Bob\",\"age\":\"25\"}]";

        readXlsx.Config.FileOperation = "Read";
        readXlsx.Config.FilePath = xlsxPath;
        readXlsx.Config.FileFormat = "Excel";
        readXlsx.Config.FileSheet = "Users";
        readXlsx.Config.FileHasHeader = true;
        readXlsx.Config.OutputVariable = "excel_rows";

        extractAge.Config.ExtractorType = "JsonPath";
        extractAge.Config.ExtractorPattern = "$[1].age";
        extractAge.Config.ExtractorSource = "excel_rows";
        extractAge.Config.OutputVariable = "second_age";

        writeJson.Config.FileOperation = "Write";
        writeJson.Config.FilePath = jsonPath;
        writeJson.Config.FileFormat = "JSON";
        writeJson.Config.FileData = "{\"ok\":true}";

        readJson.Config.FileOperation = "Read";
        readJson.Config.FilePath = jsonPath;
        readJson.Config.FileFormat = "JSON";

        deleteCsv.Config.FileOperation = "Delete";
        deleteCsv.Config.FilePath = csvPath;

        existsCsv.Config.FileOperation = "Exists";
        existsCsv.Config.FilePath = csvPath;
        existsCsv.Config.OutputVariable = "csv_exists";

        Add(g, start, writeCsv, readCsv, extractName, assertName, loop, assertRow,
            writeXlsx, readXlsx, extractAge, assertAge, writeJson, readJson,
            assertJson, deleteCsv, existsCsv, assertDeleted, end);

        Link(g, start, writeCsv);
        Link(g, writeCsv, readCsv);
        Link(g, readCsv, extractName);
        Link(g, extractName, assertName);
        Link(g, assertName, loop);
        Link(g, loop, assertRow, "loop");
        Link(g, assertRow, loop);
        Link(g, loop, writeXlsx, "out");
        Link(g, writeXlsx, readXlsx);
        Link(g, readXlsx, extractAge);
        Link(g, extractAge, assertAge);
        Link(g, assertAge, writeJson);
        Link(g, writeJson, readJson);
        Link(g, readJson, assertJson);
        Link(g, assertJson, deleteCsv);
        Link(g, deleteCsv, existsCsv);
        Link(g, existsCsv, assertDeleted);
        Link(g, assertDeleted, end);

        await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);

        Check(g.Status == TestFlowStatus.Passed, "T17 文件流程 Passed", g.Status.ToString());
        Check(File.Exists(xlsxPath), "T17 Excel 写入成功", xlsxPath);
        Check(!File.Exists(csvPath), "T17 CSV 删除成功", csvPath);
        Check(assertName.Status == NodeStatus.Success, "T17 CSV 解析首行", assertName.ResultText);
        Check(loop.Status == NodeStatus.Success && loop.ResultText.Contains("2 次"),
            "T17 Loop 数据源 2 行", loop.ResultText);
        Check(assertAge.Status == NodeStatus.Success, "T17 Excel 读写正常", assertAge.ResultText);
        Check(assertJson.Status == NodeStatus.Success, "T17 JSON 读取断言", assertJson.ResultText);
        Check(assertDeleted.Status == NodeStatus.Success, "T17 Exists 返回 false", assertDeleted.ResultText);
    }
    finally
    {
        try { Directory.Delete(dir, true); } catch { }
    }
}

// ── T18 进程 / Shell ────────────────────────────────────────────
{
    var engine = NewService(new FakeAutomation(), null, server.BaseUrl);
    var g = new FlowModel { Name = "T18 进程" };
    var start = N("start", NodeType.Start);
    var echo = N("echo", NodeType.Process);
    var assertEcho = Assertion("assert_echo", "${process_output}", "contains", "hello-process");
    var exit7 = N("exit7", NodeType.Process);
    var assertExit = Assertion("assert_exit", "${__last_exit_code__}", "equals", "7");
    var end = N("end", NodeType.End);
    foreach (var n in new[] { start, echo, assertEcho, exit7, assertExit, end }) OutPorts(n);

    echo.Config.ProcessCommand = "echo hello-process";
    echo.Config.ProcessUseShell = true;
    echo.Config.ProcessTimeoutMs = 10000;
    echo.Config.ProcessFailOnNonZero = true;
    echo.Config.OutputVariable = "process_output";

    exit7.Config.ProcessCommand = "exit /b 7";
    exit7.Config.ProcessUseShell = true;
    exit7.Config.ProcessTimeoutMs = 10000;
    exit7.Config.ProcessFailOnNonZero = false;

    Add(g, start, echo, assertEcho, exit7, assertExit, end);
    Link(g, start, echo);
    Link(g, echo, assertEcho);
    Link(g, assertEcho, exit7);
    Link(g, exit7, assertExit);
    Link(g, assertExit, end);

    await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T18 进程流程 Passed", g.Status.ToString());
    Check(assertEcho.Status == NodeStatus.Success, "T18 stdout 输出", assertEcho.ResultText);
    Check(assertExit.Status == NodeStatus.Success, "T18 退出码变量", assertExit.ResultText);
}

// ── T19 TCP 客户端（本地 echo 服务）──────────────────────────────
{
    await using var tcpServer = new EchoTcpServer();

    var engine = NewService(new FakeAutomation(), null, server.BaseUrl);
    var g = new FlowModel { Name = "T19 TCP" };
    var start = N("start", NodeType.Start);
    var connect = N("tcp_connect", NodeType.TcpUdp);
    var send = N("tcp_send", NodeType.TcpUdp);
    var recv = N("tcp_recv", NodeType.TcpUdp);
    var assertTcp = Assertion("assert_tcp", "${tcp_message}", "equals", "hello-tcp");
    var close = N("tcp_close", NodeType.TcpUdp);
    var end = N("end", NodeType.End);
    foreach (var n in new[] { start, connect, send, recv, assertTcp, close, end }) OutPorts(n);

    connect.Config.SocketProtocol = "TCP";
    connect.Config.SocketOperation = "Connect";
    connect.Config.SocketConnectionName = "tcp1";
    connect.Config.SocketHost = "127.0.0.1";
    connect.Config.SocketPort = tcpServer.Port;
    send.Config.SocketProtocol = "TCP";
    send.Config.SocketOperation = "Send";
    send.Config.SocketConnectionName = "tcp1";
    send.Config.SocketData = "hello-tcp\n";
    send.Config.SocketEncoding = "UTF8";
    recv.Config.SocketProtocol = "TCP";
    recv.Config.SocketOperation = "Receive";
    recv.Config.SocketConnectionName = "tcp1";
    recv.Config.SocketTerminator = "\\n";
    recv.Config.SocketTimeoutMs = 5000;
    recv.Config.OutputVariable = "tcp_message";
    close.Config.SocketProtocol = "TCP";
    close.Config.SocketOperation = "Close";
    close.Config.SocketConnectionName = "tcp1";

    Add(g, start, connect, send, recv, assertTcp, close, end);
    Link(g, start, connect);
    Link(g, connect, send);
    Link(g, send, recv);
    Link(g, recv, assertTcp);
    Link(g, assertTcp, close);
    Link(g, close, end);

    await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T19 TCP 流程 Passed", g.Status.ToString());
    Check(recv.ResultText.Contains("hello-tcp"), "T19 TCP 收到回显", recv.ResultText);
    Check(assertTcp.Status == NodeStatus.Success, "T19 TCP 断言通过", assertTcp.ResultText);
}

// ── T20 UDP 客户端（本地 echo 服务）──────────────────────────────
{
    await using var udpServer = new EchoUdpServer();

    var engine = NewService(new FakeAutomation(), null, server.BaseUrl);
    var g = new FlowModel { Name = "T20 UDP" };
    var start = N("start", NodeType.Start);
    var bind = N("udp_bind", NodeType.TcpUdp);
    var send = N("udp_send", NodeType.TcpUdp);
    var recv = N("udp_recv", NodeType.TcpUdp);
    var assertUdp = Assertion("assert_udp", "${udp_message}", "equals", "udp:hello-udp");
    var close = N("udp_close", NodeType.TcpUdp);
    var end = N("end", NodeType.End);
    foreach (var n in new[] { start, bind, send, recv, assertUdp, close, end }) OutPorts(n);

    bind.Config.SocketProtocol = "UDP";
    bind.Config.SocketOperation = "Bind";
    bind.Config.SocketConnectionName = "udp1";
    bind.Config.SocketLocalPort = 0;
    send.Config.SocketProtocol = "UDP";
    send.Config.SocketOperation = "Send";
    send.Config.SocketConnectionName = "udp1";
    send.Config.SocketHost = "127.0.0.1";
    send.Config.SocketPort = udpServer.Port;
    send.Config.SocketData = "hello-udp";
    recv.Config.SocketProtocol = "UDP";
    recv.Config.SocketOperation = "Receive";
    recv.Config.SocketConnectionName = "udp1";
    recv.Config.SocketTimeoutMs = 5000;
    recv.Config.OutputVariable = "udp_message";
    close.Config.SocketProtocol = "UDP";
    close.Config.SocketOperation = "Close";
    close.Config.SocketConnectionName = "udp1";

    Add(g, start, bind, send, recv, assertUdp, close, end);
    Link(g, start, bind);
    Link(g, bind, send);
    Link(g, send, recv);
    Link(g, recv, assertUdp);
    Link(g, assertUdp, close);
    Link(g, close, end);

    await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T20 UDP 流程 Passed", g.Status.ToString());
    Check(recv.ResultText.Contains("udp:hello-udp"), "T20 UDP 收到回显", recv.ResultText);
    Check(assertUdp.Status == NodeStatus.Success, "T20 UDP 断言通过", assertUdp.ResultText);
}

// ── T21 PostgreSQL（可选：FLOW_TEST_PG_CONN）────────────────────
{
    string? pgConn = Environment.GetEnvironmentVariable("FLOW_TEST_PG_CONN");
    if (string.IsNullOrWhiteSpace(pgConn))
    {
        Console.WriteLine("  [SKIP] T21 PostgreSQL — 未设置 FLOW_TEST_PG_CONN");
    }
    else
    {
        var engine = NewService(new FakeAutomation(), null, server.BaseUrl);
        var g = new FlowModel { Name = "T21 PostgreSQL" };
        var start = N("start", NodeType.Start);
        var query = N("pg_query", NodeType.Database);
        var assertPg = Assertion("assert_pg", "$[0].name", "equals", "pg");
        var end = N("end", NodeType.End);
        foreach (var n in new[] { start, query, assertPg, end }) OutPorts(n);

        query.Config.DbType = "PostgreSQL";
        query.Config.DbConnectionString = pgConn;
        query.Config.SqlQuery = "SELECT 1 AS id, 'pg' AS name";
        query.Config.OutputVariable = "pg_rows";

        Add(g, start, query, assertPg, end);
        Link(g, start, query);
        Link(g, query, assertPg);
        Link(g, assertPg, end);

        await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);

        Check(g.Status == TestFlowStatus.Passed, "T21 PostgreSQL 流程 Passed", g.Status.ToString());
        Check(assertPg.Status == NodeStatus.Success, "T21 PostgreSQL 查询断言", assertPg.ResultText);
    }
}

// ── T22 Kafka（可选：FLOW_TEST_KAFKA_BOOTSTRAP + TOPIC）─────────
{
    string? bootstrap = Environment.GetEnvironmentVariable("FLOW_TEST_KAFKA_BOOTSTRAP");
    string? topic = Environment.GetEnvironmentVariable("FLOW_TEST_KAFKA_TOPIC");
    if (string.IsNullOrWhiteSpace(bootstrap) || string.IsNullOrWhiteSpace(topic))
    {
        Console.WriteLine("  [SKIP] T22 Kafka — 未设置 FLOW_TEST_KAFKA_BOOTSTRAP / FLOW_TEST_KAFKA_TOPIC");
    }
    else
    {
        var engine = NewService(new FakeAutomation(), null, server.BaseUrl);
        var g = new FlowModel { Name = "T22 Kafka" };
        var start = N("start", NodeType.Start);
        var produce = N("kafka_produce", NodeType.Kafka);
        var consume = N("kafka_consume", NodeType.Kafka);
        var assertKafka = Assertion("assert_kafka", "${kafka_message}", "equals", "hello-kafka");
        var close = N("kafka_close", NodeType.Kafka);
        var end = N("end", NodeType.End);
        foreach (var n in new[] { start, produce, consume, assertKafka, close, end }) OutPorts(n);

        produce.Config.KafkaOperation = "Produce";
        produce.Config.KafkaConnectionName = "kafka1";
        produce.Config.KafkaBootstrapServers = bootstrap;
        produce.Config.KafkaTopic = topic;
        produce.Config.KafkaMessage = "hello-kafka";
        produce.Config.KafkaTimeoutMs = 15000;

        consume.Config.KafkaOperation = "Consume";
        consume.Config.KafkaConnectionName = "kafka1";
        consume.Config.KafkaBootstrapServers = bootstrap;
        consume.Config.KafkaTopic = topic;
        consume.Config.KafkaGroupId = "flow-test-" + Guid.NewGuid().ToString("N")[..8];
        consume.Config.KafkaAutoOffsetReset = "Earliest";
        consume.Config.KafkaTimeoutMs = 20000;
        consume.Config.OutputVariable = "kafka_message";

        close.Config.KafkaOperation = "Close";
        close.Config.KafkaConnectionName = "kafka1";

        Add(g, start, produce, consume, assertKafka, close, end);
        Link(g, start, produce);
        Link(g, produce, consume);
        Link(g, consume, assertKafka);
        Link(g, assertKafka, close);
        Link(g, close, end);

        await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);

        Check(g.Status == TestFlowStatus.Passed, "T22 Kafka 流程 Passed", g.Status.ToString());
        Check(assertKafka.Status == NodeStatus.Success, "T22 Kafka 收发断言", assertKafka.ResultText);
    }
}

// ── T23 Modbus TCP：引擎自带从站仿真 ↔ 主站本地闭环 ───────────────
// 数采网关测试的两个方向都在这里：Simulate 扮演被采集的现场设备，
// 主站读写扮演采集方——预置值/字节序/类型解释/断链重连全链路跑真协议。
// 协议节点的配置写法：键名取自描述子，值一律字符串（和界面/AI 存的形状一致）。
static void ProtoCfg(FlowNode n, string key, string val)
{
    if (string.IsNullOrEmpty(n.Config.ProtocolKey)) n.Config.ProtocolKey = "modbus_tcp";
    switch (key)
    {
        case "protocol": n.Config.ProtocolKey = val; return;
        case "op": n.Config.ProtocolOperation = val; return;
        case "conn": n.Config.ProtocolConnectionName = val; return;
        case "timeout": n.Config.ProtocolTimeoutMs = int.Parse(val); return;
    }
    var entry = n.Config.ProtocolParams.FirstOrDefault(
        e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
    if (entry == null) n.Config.ProtocolParams.Add(new KeyValueEntry { Key = key, Value = val });
    else entry.Value = val;
}

{
    var probe = new TcpListener(IPAddress.Loopback, 0);
    probe.Start();
    int mbPort = ((IPEndPoint)probe.LocalEndpoint).Port;
    probe.Stop();

    var engine = NewService(new FakeAutomation(), null, server.BaseUrl);
    var g = new FlowModel { Name = "T23 Modbus" };
    var start = N("start", NodeType.Start);
    var sim = N("mb_sim", NodeType.Protocol);
    var conn = N("mb_conn", NodeType.Protocol);
    var readHr = N("mb_read_hr", NodeType.Protocol);
    var assertHr = Assertion("assert_hr42", "${hr42}", "equals", "1234");
    var readCoils = N("mb_read_coils", NodeType.Protocol);
    var assertPreset = Assertion("assert_coil_preset", "${coils08}", "equals", "0,0,0,0,0,1,0,0,0");
    var writeFloat = N("mb_write_float", NodeType.Protocol);
    var readFloat = N("mb_read_float", NodeType.Protocol);
    var assertFloat = Assertion("assert_float32", "${__last_protocol_decoded__}", "equals", "3.14159");
    var writeCoil = N("mb_write_coil", NodeType.Protocol);
    var readCoil20 = N("mb_read_coil20", NodeType.Protocol);
    var assertCoil = Assertion("assert_coil20", "${coil20}", "equals", "1");
    var stopConn = N("mb_stop_conn", NodeType.Protocol);
    var reconnectRead = N("mb_reconnect_read", NodeType.Protocol);
    var assertReconnect = Assertion("assert_reconnect", "${hr42_again}", "equals", "1234");
    var stopSim = N("mb_stop_sim", NodeType.Protocol);
    var end = N("end", NodeType.End);

    foreach (var n in new[]
             {
                 start, sim, conn, readHr, assertHr, readCoils, assertPreset, writeFloat, readFloat,
                 assertFloat, writeCoil, readCoil20, assertCoil, stopConn, reconnectRead,
                 assertReconnect, stopSim, end
             })
        OutPorts(n);

    void Mb(FlowNode n, string op, string connName)
    {
        ProtoCfg(n, "op", System.Convert.ToString(op, System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(n, "conn", System.Convert.ToString(connName, System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(n, "host", System.Convert.ToString("127.0.0.1", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(n, "port", System.Convert.ToString(mbPort, System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(n, "unitId", System.Convert.ToString(1, System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(n, "timeout", System.Convert.ToString(3000, System.Globalization.CultureInfo.InvariantCulture)!);
    }

    Mb(sim, "Simulate", "sim1");
    ProtoCfg(sim, "preset", System.Convert.ToString("HR42=1234, CO5=1", System.Globalization.CultureInfo.InvariantCulture)!);
    Mb(conn, "Connect", "mb1");
    Mb(readHr, "ReadHoldingRegisters", "mb1");
    ProtoCfg(readHr, "address", System.Convert.ToString(42, System.Globalization.CultureInfo.InvariantCulture)!);
    ProtoCfg(readHr, "count", System.Convert.ToString(1, System.Globalization.CultureInfo.InvariantCulture)!);
    readHr.Config.OutputVariable = "hr42";
    Mb(readCoils, "ReadCoils", "mb1");
    ProtoCfg(readCoils, "address", System.Convert.ToString(0, System.Globalization.CultureInfo.InvariantCulture)!);
    ProtoCfg(readCoils, "count", System.Convert.ToString(9, System.Globalization.CultureInfo.InvariantCulture)!);
    readCoils.Config.OutputVariable = "coils08";
    Mb(writeFloat, "WriteRegister", "mb1");
    ProtoCfg(writeFloat, "address", System.Convert.ToString(100, System.Globalization.CultureInfo.InvariantCulture)!);
    ProtoCfg(writeFloat, "valueType", System.Convert.ToString("Float32", System.Globalization.CultureInfo.InvariantCulture)!);
    ProtoCfg(writeFloat, "value", System.Convert.ToString("3.14159", System.Globalization.CultureInfo.InvariantCulture)!);
    Mb(readFloat, "ReadHoldingRegisters", "mb1");
    ProtoCfg(readFloat, "address", System.Convert.ToString(100, System.Globalization.CultureInfo.InvariantCulture)!);
    ProtoCfg(readFloat, "count", System.Convert.ToString(2, System.Globalization.CultureInfo.InvariantCulture)!);
    ProtoCfg(readFloat, "valueType", System.Convert.ToString("Float32", System.Globalization.CultureInfo.InvariantCulture)!);
    Mb(writeCoil, "WriteCoil", "mb1");
    ProtoCfg(writeCoil, "address", System.Convert.ToString(20, System.Globalization.CultureInfo.InvariantCulture)!);
    ProtoCfg(writeCoil, "value", System.Convert.ToString("1", System.Globalization.CultureInfo.InvariantCulture)!);
    Mb(readCoil20, "ReadCoils", "mb1");
    ProtoCfg(readCoil20, "address", System.Convert.ToString(20, System.Globalization.CultureInfo.InvariantCulture)!);
    ProtoCfg(readCoil20, "count", System.Convert.ToString(1, System.Globalization.CultureInfo.InvariantCulture)!);
    readCoil20.Config.OutputVariable = "coil20";
    Mb(stopConn, "Disconnect", "mb1");
    Mb(reconnectRead, "ReadHoldingRegisters", "mb1");   // 未连接 ⇒ 按本节点配置自动重连
    ProtoCfg(reconnectRead, "address", System.Convert.ToString(42, System.Globalization.CultureInfo.InvariantCulture)!);
    ProtoCfg(reconnectRead, "count", System.Convert.ToString(1, System.Globalization.CultureInfo.InvariantCulture)!);
    reconnectRead.Config.OutputVariable = "hr42_again";
    Mb(stopSim, "Disconnect", "sim1");

    Add(g, start, sim, conn, readHr, assertHr, readCoils, assertPreset, writeFloat, readFloat,
        assertFloat, writeCoil, readCoil20, assertCoil, stopConn, reconnectRead, assertReconnect,
        stopSim, end);
    Link(g, start, sim);
    Link(g, sim, conn);
    Link(g, conn, readHr);
    Link(g, readHr, assertHr);
    Link(g, assertHr, readCoils);
    Link(g, readCoils, assertPreset);
    Link(g, assertPreset, writeFloat);
    Link(g, writeFloat, readFloat);
    Link(g, readFloat, assertFloat);
    Link(g, assertFloat, writeCoil);
    Link(g, writeCoil, readCoil20);
    Link(g, readCoil20, assertCoil);
    Link(g, assertCoil, stopConn);
    Link(g, stopConn, reconnectRead);
    Link(g, reconnectRead, assertReconnect);
    Link(g, assertReconnect, stopSim);
    Link(g, stopSim, end);

    await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);

    Check(g.Status == TestFlowStatus.Passed, "T23 Modbus 全流程 Passed", g.Status + " | " + readHr.ResultText);
    Check(sim.Status == NodeStatus.Success && sim.ResultText.Contains("从站仿真已启动"),
        "T23 从站仿真启动", sim.ResultText);
    Check(assertHr.Status == NodeStatus.Success, "T23 预置保持寄存器 HR42=1234 读回", readHr.ResultText);
    Check(assertPreset.Status == NodeStatus.Success, "T23 预置线圈 CO5=1 落在正确偏移", readCoils.ResultText);
    Check(assertFloat.Status == NodeStatus.Success, "T23 Float32 跨 2 寄存器写出后读回",
        readFloat.ResultText);
    Check(assertCoil.Status == NodeStatus.Success, "T23 写线圈 20=1 后读回", readCoil20.ResultText);
    Check(assertReconnect.Status == NodeStatus.Success, "T23 断开后读写自动重连",
        reconnectRead.ResultText);
    Check(stopSim.ResultText.Contains("已断开"), "T23 Disconnect 关仿真", stopSim.ResultText);
}

// ── T24 Modbus 配置错误：先报"配错了"而不是"连不上" ────────────────
// 拆成 3 张小图：流程里失败节点不向下游传播，串在一张图上后面根本不会执行。
{
    var engine = NewService(new FakeAutomation(), null, server.BaseUrl);

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    // 24a 点数超协议上限（对端端口也没人监听）：必须先检出配置错，而不是报连接被拒
    {
        int port = FreePort();
        var g = new FlowModel { Name = "T24a 点数上限" };
        var start = N("start", NodeType.Start);
        var bad = N("mb_bad_count", NodeType.Protocol);
        var end = N("end", NodeType.End);
        foreach (var n in new[] { start, bad, end }) OutPorts(n);
        ProtoCfg(bad, "op", System.Convert.ToString("ReadHoldingRegisters", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "conn", System.Convert.ToString("mb_a", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "host", System.Convert.ToString("127.0.0.1", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "port", System.Convert.ToString(port, System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "count", System.Convert.ToString(200, System.Globalization.CultureInfo.InvariantCulture)!);
        Add(g, start, bad, end);
        Link(g, start, bad);
        Link(g, bad, end);

        await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);
        Check(bad.Status == NodeStatus.Failed && bad.ResultText.Contains("1~125"),
            "T24 点数超协议上限先于建连被拦下", bad.ResultText);
    }

    // 24b 同一连接名：主站读写不能静默拆掉网关正在采集的仿真
    {
        int port = FreePort();
        var g = new FlowModel { Name = "T24b 同名仿真保护" };
        var start = N("start", NodeType.Start);
        var sim = N("mb_sim_b", NodeType.Protocol);
        var bad = N("mb_read_on_sim", NodeType.Protocol);
        var end = N("end", NodeType.End);
        foreach (var n in new[] { start, sim, bad, end }) OutPorts(n);
        ProtoCfg(sim, "op", System.Convert.ToString("Simulate", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(sim, "conn", System.Convert.ToString("simB", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(sim, "host", System.Convert.ToString("127.0.0.1", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(sim, "port", System.Convert.ToString(port, System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(sim, "unitId", System.Convert.ToString(1, System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "op", System.Convert.ToString("ReadCoils", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "conn", System.Convert.ToString("simB", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "host", System.Convert.ToString("127.0.0.1", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "port", System.Convert.ToString(port, System.Globalization.CultureInfo.InvariantCulture)!);
        Add(g, start, sim, bad, end);
        Link(g, start, sim);
        Link(g, sim, bad);
        Link(g, bad, end);

        await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);
        Check(sim.Status == NodeStatus.Success, "T24 负面用例的仿真起得来", sim.ResultText);
        Check(bad.Status == NodeStatus.Failed && bad.ResultText.Contains("从站仿真"),
            "T24 主站读写不会静默拆掉同名仿真", bad.ResultText);
    }

    // 24c 端口有人听但 Unit ID 无人应答：给超时诊断，而不是让节点挂死
    {
        int port = FreePort();
        var g = new FlowModel { Name = "T24c 无应答超时" };
        var start = N("start", NodeType.Start);
        var sim = N("mb_sim_c", NodeType.Protocol);
        var bad = N("mb_bad_unit", NodeType.Protocol);
        var end = N("end", NodeType.End);
        foreach (var n in new[] { start, sim, bad, end }) OutPorts(n);
        ProtoCfg(sim, "op", System.Convert.ToString("Simulate", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(sim, "conn", System.Convert.ToString("simC", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(sim, "host", System.Convert.ToString("127.0.0.1", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(sim, "port", System.Convert.ToString(port, System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(sim, "unitId", System.Convert.ToString(1, System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "op", System.Convert.ToString("ReadHoldingRegisters", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "conn", System.Convert.ToString("mb_c", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "host", System.Convert.ToString("127.0.0.1", System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "port", System.Convert.ToString(port, System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "unitId", System.Convert.ToString(88, System.Globalization.CultureInfo.InvariantCulture)!);
        ProtoCfg(bad, "timeout", System.Convert.ToString(1500, System.Globalization.CultureInfo.InvariantCulture)!);
        Add(g, start, sim, bad, end);
        Link(g, start, sim);
        Link(g, sim, bad);
        Link(g, bad, end);

        await engine.ExecuteAsync(g, new CollectingProgress(), CancellationToken.None);
        Check(bad.Status == NodeStatus.Failed && bad.ResultText.Contains("有效应答"),
            "T24 无应答给超时诊断而不是挂死", bad.ResultText);
    }
}


Console.WriteLine();
Console.WriteLine($"结果: {pass} 通过, {fail} 失败");
return fail == 0 ? 0 : 1;

// ════════════════════════════ 测试辅助类型 ════════════════════════════

sealed class CollectingProgress : IProgress<NodeExecutionEvent>
{
    private readonly List<NodeExecutionEvent> _events = new();

    public void Report(NodeExecutionEvent value)
    {
        lock (_events) _events.Add(value);
    }

    public int CountFor(string nodeId)
    {
        lock (_events) return _events.Count(e => e.NodeId == nodeId);
    }
}

sealed class FakeAutomation : IFlowAutomation
{
    public bool IsAvailable => true;
    public string CurrentUrl { get; private set; } = "";
    public List<string> Calls { get; } = new();
    public HashSet<string> Missing { get; } = new(StringComparer.Ordinal);
    public string? AuthToken { get; private set; }
    public List<FlowCookie> AuthCookies { get; } = new();
    public string? AuthBaseUrl { get; private set; }

    private static Task<FlowAutomationResult> R(FlowAutomationResult r) => Task.FromResult(r);

    public Task<FlowAutomationResult> EnsureReadyAsync(string browserType, CancellationToken ct)
    {
        Calls.Add($"ensure:{browserType}");
        return R(FlowAutomationResult.Ok($"已就绪 {browserType}"));
    }

    public Task<FlowAutomationResult> NavigateAsync(string url, CancellationToken ct)
    {
        Calls.Add($"navigate:{url}");
        CurrentUrl = url;
        return R(FlowAutomationResult.Ok("导航成功"));
    }

    public Task<FlowAutomationResult> FindElementAsync(string selector, int timeoutMs, CancellationToken ct)
    {
        Calls.Add($"find:{selector}");
        return Missing.Contains(selector)
            ? R(FlowAutomationResult.Fail($"未找到元素 {selector}"))
            : R(FlowAutomationResult.Ok("查找成功", selector));
    }

    public Task<FlowAutomationResult> ClickAsync(string selector, CancellationToken ct)
    {
        Calls.Add($"click:{selector}");
        return R(FlowAutomationResult.Ok("点击成功"));
    }

    public Task<FlowAutomationResult> InputAsync(string selector, string value, CancellationToken ct)
    {
        Calls.Add($"input:{selector}={value}");
        return R(FlowAutomationResult.Ok("输入成功"));
    }

    public Task<FlowAutomationResult> SelectAsync(string selector, string value, CancellationToken ct)
    {
        Calls.Add($"select:{selector}={value}");
        return R(FlowAutomationResult.Ok("选择选项成功"));
    }

    public Task<FlowAutomationResult> UploadAsync(string selector, string filePath, CancellationToken ct)
    {
        Calls.Add($"upload:{selector}={filePath}");
        return R(FlowAutomationResult.Ok("上传文件成功"));
    }

    public Task<FlowAutomationResult> WaitForElementAsync(string selector, int timeoutMs, CancellationToken ct)
    {
        Calls.Add($"wait:{selector}");
        return Missing.Contains(selector)
            ? R(FlowAutomationResult.Fail($"等待超时 {selector}"))
            : R(FlowAutomationResult.Ok("等待元素成功"));
    }

    public Task<FlowAutomationResult> ScrollAsync(string selector, string direction, int amount, CancellationToken ct)
    {
        Calls.Add($"scroll:{selector}:{direction}:{amount}");
        return R(FlowAutomationResult.Ok("滚动成功"));
    }

    public Task<FlowAutomationResult> GetTextAsync(string selector, CancellationToken ct)
    {
        Calls.Add($"text:{selector}");
        return R(FlowAutomationResult.Ok("读取成功", "Hello Flow"));
    }

    public Task<FlowAutomationResult> GetAttributeAsync(string selector, string attribute, CancellationToken ct)
    {
        Calls.Add($"attr:{selector}:{attribute}");
        return R(FlowAutomationResult.Ok("读取属性成功", "attr-value"));
    }

    public Task<FlowAutomationResult> ScreenshotAsync(string path, CancellationToken ct)
    {
        Calls.Add($"shot:{path}");
        return R(FlowAutomationResult.Ok("截图成功", path));
    }

    public Task<FlowAutomationResult> SwitchFrameAsync(string target, bool byUrl, CancellationToken ct)
    {
        Calls.Add($"frame:{target}:{byUrl}");
        return R(FlowAutomationResult.Ok("切换成功"));
    }

    public Task<FlowAutomationResult> SwitchToMainFrameAsync(CancellationToken ct)
    {
        Calls.Add("frame:main");
        return R(FlowAutomationResult.Ok("切换主文档成功"));
    }

    public Task<FlowAutomationResult> SetAuthAsync(
        string? token,
        IReadOnlyList<FlowCookie> cookies,
        string baseUrl,
        CancellationToken ct)
    {
        AuthToken = token;
        AuthCookies.Clear();
        AuthCookies.AddRange(cookies);
        AuthBaseUrl = baseUrl;
        Calls.Add($"auth:{baseUrl}");
        return R(FlowAutomationResult.Ok("鉴权同步成功"));
    }

    public Task CloseAsync(CancellationToken ct)
    {
        Calls.Add("close");
        return Task.CompletedTask;
    }
}

sealed class FakeScriptRunner : IFlowScriptRunner
{
    public List<string> Codes { get; } = new();

    public Task<string> ExecuteAsync(
        string code,
        IDictionary<string, object> variables,
        CancellationToken ct)
    {
        Codes.Add(code);
        return Task.FromResult("SCRIPT_OK");
    }
}

/// <summary>PlaywrightTools 构造依赖；本 harness 不跑菜单抓取路径。</summary>
sealed class StubPerf : IPerfTestService
{
    public Task<List<MenuItem>> FetchMenuItemAsync(object page, CancellationToken ct = default)
        => throw new NotSupportedException();

    public List<MenuItem> ParseMenuResponse(string responseBody)
        => throw new NotSupportedException();

    public Task<List<MenuItem>> ParseMenuFromDomAsync(object page)
        => throw new NotSupportedException();

    public Task<PerformanceRecord> ClickMenuAndMeasureAsync(
        object page, MenuItem menu, CancellationToken ct = default)
        => throw new NotSupportedException();
}

/// <summary>本地 HTTP/1.1 假服务（TcpListener，避免 HttpListener 的 URL ACL 要求）。</summary>
sealed class MockHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    private int _loginCalls;
    private int _usersCalls;
    private int _publicCalls;
    private volatile bool _usersAuthorized;

    public MockHttpServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public int LoginCalls => Volatile.Read(ref _loginCalls);
    public int UsersCalls => Volatile.Read(ref _usersCalls);
    public int PublicCalls => Volatile.Read(ref _publicCalls);
    public bool UsersAuthorized => _usersAuthorized;

    public void Reset()
    {
        Interlocked.Exchange(ref _loginCalls, 0);
        Interlocked.Exchange(ref _usersCalls, 0);
        Interlocked.Exchange(ref _publicCalls, 0);
        _usersAuthorized = false;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, false, 8192, leaveOpen: true);

                string? requestLine = await reader.ReadLineAsync();
                if (string.IsNullOrWhiteSpace(requestLine)) return;

                var parts = requestLine.Split(' ');
                if (parts.Length < 2) return;
                string method = parts[0];
                string rawPath = parts[1];

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                {
                    int idx = line.IndexOf(':');
                    if (idx > 0) headers[line[..idx].Trim()] = line[(idx + 1)..].Trim();
                }

                int length = headers.TryGetValue("Content-Length", out var lenText)
                              && int.TryParse(lenText, out var len) ? len : 0;
                string body = "";
                if (length > 0)
                {
                    var buffer = new char[length];
                    int read = 0;
                    while (read < length)
                    {
                        int n = await reader.ReadAsync(buffer, read, length - read);
                        if (n == 0) break;
                        read += n;
                    }
                    body = new string(buffer, 0, read);
                }

                var (status, responseBody, extraHeaders) = Route(method, rawPath, headers, body);
                byte[] bodyBytes = Encoding.UTF8.GetBytes(responseBody);
                string head =
                    $"HTTP/1.1 {status} {Reason(status)}\r\n" +
                    "Content-Type: application/json; charset=utf-8\r\n" +
                    $"Content-Length: {bodyBytes.Length}\r\n" +
                    "Connection: close\r\n" +
                    extraHeaders +
                    "\r\n";

                await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                await stream.WriteAsync(bodyBytes);
                await stream.FlushAsync();
            }
            catch
            {
                // 假服务吞掉连接级异常，避免干扰测试结果
            }
        }
    }

    private (int status, string body, string extraHeaders) Route(
        string method,
        string rawPath,
        Dictionary<string, string> headers,
        string body)
    {
        string path = rawPath.Split('?')[0];

        switch (path)
        {
            case "/api/auth/login":
                Interlocked.Increment(ref _loginCalls);
                string user = "", pwd = "";
                try
                {
                    var json = JObject.Parse(body);
                    user = json.Value<string>("username") ?? "";
                    pwd = json.Value<string>("password") ?? "";
                }
                catch { }

                if (method != "POST" || user != "tester" || pwd != "secret")
                    return (401, "{\"code\":401,\"message\":\"bad credentials\"}", "");

                return (200, "{\"code\":200,\"token\":\"tok-123\"}",
                    "Set-Cookie: SESSION=abc123; Path=/; HttpOnly\r\n");

            case "/api/users":
                Interlocked.Increment(ref _usersCalls);
                string auth = headers.TryGetValue("Authorization", out var a) ? a : "";
                string cookie = headers.TryGetValue("Cookie", out var c) ? c : "";
                bool authorized = auth == "Bearer tok-123" && cookie.Contains("SESSION=abc123");
                _usersAuthorized = authorized;
                return authorized
                    ? (200, "{\"code\":200,\"data\":[{\"id\":1,\"name\":\"Alice\"},{\"id\":2,\"name\":\"Bob\"}]}", "")
                    : (401, "{\"code\":401,\"message\":\"unauthorized\"}", "");

            case "/api/public":
                Interlocked.Increment(ref _publicCalls);
                return (200, "{\"code\":200,\"message\":\"public\"}", "");

            case "/api/boom":
                return (500, "{\"code\":500,\"message\":\"boom\"}", "");

            default:
                return (404, "{\"code\":404,\"message\":\"not found\"}", "");
        }
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        401 => "Unauthorized",
        404 => "Not Found",
        500 => "Internal Server Error",
        _ => "OK"
    };

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _acceptLoop; } catch { }
        _cts.Dispose();
    }
}

sealed class EchoWebSocketServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();

    public string Url { get; }

    public EchoWebSocketServer()
    {
        int port = GetFreePort();
        Url = $"ws://127.0.0.1:{port}/echo/";
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/echo/");
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch { return; }

            if (!context.Request.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                context.Response.Close();
                continue;
            }

            _ = HandleAsync(context);
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        WebSocket? socket = null;
        try
        {
            var wsContext = await context.AcceptWebSocketAsync(null);
            socket = wsContext.WebSocket;
            var buffer = new byte[4096];

            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                    break;
                }

                string text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                string echo = "echo:" + text;
                await socket.SendAsync(
                    new ArraySegment<byte>(Encoding.UTF8.GetBytes(echo)),
                    WebSocketMessageType.Text, true, _cts.Token);
            }
        }
        catch { }
        finally
        {
            try { socket?.Dispose(); } catch { }
        }
    }

    private static int GetFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); _listener.Close(); } catch { }
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}

sealed class MiniMqttBroker : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<(string Topic, string Payload)> _published = new();
    private readonly object _gate = new();

    public string Url { get; }

    public IReadOnlyList<(string Topic, string Payload)> Published
    {
        get { lock (_gate) return _published.ToList(); }
    }

    public MiniMqttBroker()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Url = $"mqtt://127.0.0.1:{port}";
        _ = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = HandleClientAsync(client);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var (header, payload) = await ReadPacketAsync(stream, _cts.Token);
                    if (header == 0 && payload.Length == 0) return;

                    int type = header >> 4;
                    int qos = (header >> 1) & 0x03;

                    switch (type)
                    {
                        case 1: // CONNECT
                            await stream.WriteAsync(new byte[] { 0x20, 0x02, 0x00, 0x00 }, _cts.Token);
                            break;

                        case 8: // SUBSCRIBE
                            ushort packetId = payload.Length >= 2
                                ? (ushort)((payload[0] << 8) | payload[1])
                                : (ushort)0;
                            await stream.WriteAsync(new byte[]
                            {
                                0x90, 0x03,
                                (byte)(packetId >> 8), (byte)(packetId & 0xFF),
                                0x00
                            }, _cts.Token);
                            await stream.WriteAsync(
                                BuildPublish("test/topic", "hello-from-broker"), _cts.Token);
                            break;

                        case 3: // PUBLISH from client
                            await RecordPublishAsync(stream, header, payload, qos);
                            break;

                        case 12: // PINGREQ
                            await stream.WriteAsync(new byte[] { 0xD0, 0x00 }, _cts.Token);
                            break;

                        case 14: // DISCONNECT
                            return;
                    }
                }
            }
            catch { }
        }
    }

    private async Task RecordPublishAsync(NetworkStream stream, byte header, byte[] payload, int qos)
    {
        if (payload.Length < 2) return;

        int topicLength = (payload[0] << 8) | payload[1];
        if (payload.Length < 2 + topicLength) return;

        string topic = Encoding.UTF8.GetString(payload, 2, topicLength);
        int offset = 2 + topicLength;
        ushort packetId = 0;

        if (qos > 0 && payload.Length >= offset + 2)
        {
            packetId = (ushort)((payload[offset] << 8) | payload[offset + 1]);
            offset += 2;
        }

        string body = offset <= payload.Length
            ? Encoding.UTF8.GetString(payload, offset, payload.Length - offset)
            : "";

        lock (_gate) _published.Add((topic, body));

        if (qos == 1)
        {
            await stream.WriteAsync(new byte[]
            {
                0x40, 0x02,
                (byte)(packetId >> 8), (byte)(packetId & 0xFF)
            }, _cts.Token);
        }
    }

    private static byte[] BuildPublish(string topic, string message)
    {
        var topicBytes = Encoding.UTF8.GetBytes(topic);
        var messageBytes = Encoding.UTF8.GetBytes(message);
        int remaining = 2 + topicBytes.Length + messageBytes.Length;

        using var packet = new MemoryStream();
        packet.WriteByte(0x30);
        WriteVarInt(packet, remaining);
        packet.WriteByte((byte)(topicBytes.Length >> 8));
        packet.WriteByte((byte)(topicBytes.Length & 0xFF));
        packet.Write(topicBytes);
        packet.Write(messageBytes);
        return packet.ToArray();
    }

    private static void WriteVarInt(Stream stream, int value)
    {
        do
        {
            byte digit = (byte)(value % 128);
            value /= 128;
            if (value > 0) digit |= 0x80;
            stream.WriteByte(digit);
        } while (value > 0);
    }

    private static async Task<(byte Header, byte[] Payload)> ReadPacketAsync(
        NetworkStream stream, CancellationToken ct)
    {
        var single = new byte[1];
        if (!await ReadExactAsync(stream, single, 1, ct))
            return (0, Array.Empty<byte>());

        byte header = single[0];
        int multiplier = 1;
        int length = 0;
        int digit;

        do
        {
            if (!await ReadExactAsync(stream, single, 1, ct))
                return (0, Array.Empty<byte>());

            digit = single[0];
            length += (digit & 0x7F) * multiplier;
            multiplier *= 128;

            if (multiplier > 128 * 128 * 128)
                throw new InvalidDataException("MQTT remaining length 非法");
        } while ((digit & 0x80) != 0);

        var payload = new byte[length];
        if (length > 0 && !await ReadExactAsync(stream, payload, length, ct))
            return (0, Array.Empty<byte>());

        return (header, payload);
    }

    private static async Task<bool> ReadExactAsync(
        NetworkStream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int current = await stream.ReadAsync(buffer.AsMemory(read, count - read), ct);
            if (current == 0) return false;
            read += current;
        }
        return true;
    }

    public ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}

sealed class EchoTcpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public int Port { get; }

    public EchoTcpServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = HandleAsync(client);
            }
            catch (OperationCanceledException) { break; }
            catch { break; }
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var buffer = new byte[4096];
                while (!_cts.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(buffer, _cts.Token);
                    if (read == 0) break;
                    await stream.WriteAsync(buffer.AsMemory(0, read), _cts.Token);
                }
            }
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { await _loop; } catch { }
        _cts.Dispose();
    }
}

sealed class EchoUdpServer : IAsyncDisposable
{
    private readonly UdpClient _server = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public int Port { get; }

    public EchoUdpServer()
    {
        Port = ((IPEndPoint)_server.Client.LocalEndPoint!).Port;
        _loop = LoopAsync();
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var received = await _server.ReceiveAsync(_cts.Token);
                string payload = Encoding.UTF8.GetString(received.Buffer);
                byte[] reply = Encoding.UTF8.GetBytes("udp:" + payload);
                await _server.SendAsync(reply, received.RemoteEndPoint, _cts.Token);
            }
            catch (OperationCanceledException) { break; }
            catch { break; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        try { _server.Dispose(); } catch { }
        try { await _loop; } catch { }
        _cts.Dispose();
    }
}
