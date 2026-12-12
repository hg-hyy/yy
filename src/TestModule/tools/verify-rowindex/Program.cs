using System.Text.Json;
using Agent.Services;
using Agent.Tools;
using Core.Interfaces;
using Core.Models;
using Microsoft.Playwright;

// ★ 临时验证 harness（验证后删除）——「弹窗同构输入框 row/index 机制」端到端验证
//
// 背景（用户痛点）：富岛网关「新建连接配置」弹窗的链接配置表格，
// 新增行的输入框没有 placeholder/name/id，N 行 × 6 列全是 .el-input__inner，
// prompt 层写多少规则都无法区分 → 产品侧加了机制：
//   ① 可见 .el-dialog 自动成为作用域（不会误点主页面同 class 表单）
//   ② row    = .el-table__row 第 N 行（0 起）
//   ③ index  = 作用域内第 N 个（0 起）
//   ④ scope  = auto/dialog/page
// 本 harness 用**产品真实的 PlaywrightTools.ExecuteToolAsync 分发链** +
// **产品真实的 PlaywrightCodegenService.ParseGeneratedCode 解析器**，
// 对复刻 SUT 结构的本地 mock 页回放，并以 DOM 实值校验落位（防假绿）。
//
// SUT（192.168.18.149）当前离线，故用 mock 页替代；机制代码路径与真实环境完全一致。

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"  [PASS] {name}"); }
    else { fail++; Console.WriteLine($"  [FAIL] {name}  {detail}"); }
}

// ── 附加模式：--parse-file <路径> ──
// 把任意录制产物（如 tools/e2e/recorded.cs）喂给产品真实解析器，打印步骤签名。
// 用法：dotnet run --project src/TestModule/tools/verify-rowindex -- --parse-file <绝对路径>
// 用途：录制链验收（"录得到"还要"解析得回"），不启动浏览器，秒回。
if (args.Length == 2 && args[0] == "--parse-file")
{
    var pf = args[1];
    if (!File.Exists(pf)) { Console.WriteLine($"文件不存在: {pf}"); Environment.Exit(2); }
    var svcPf = new PlaywrightCodegenService(null!, null!, null!);
    var stepsPf = svcPf.ParseGeneratedCode(File.ReadAllText(pf));
    Console.WriteLine($"parse-file: {pf}");
    Console.WriteLine($"steps={stepsPf.Count}");
    foreach (var s in stepsPf)
        Console.WriteLine($"  {s.ToolName,-18} {string.Join(" ", s.Args.Select(kv => $"{kv.Key}={kv.Value}"))}");
    Environment.Exit(stepsPf.Count > 0 ? 0 : 3);
}

var dir = AppContext.BaseDirectory;
using var pw = await Playwright.CreateAsync();

// ★ D3：Playwright 自带 Chromium 的目录名跟版本绑定（本机只有 chromium-1248 而工具要 1228），
//   旧实现直接 LaunchAsync 会抛 "Executable doesn't exist" → 只能靠手工 junction 骗过去。
//   现在三级兜底：自带 Chromium → 系统 Edge（Channel=msedge）→ 给出可照抄的修复指引。
var browser = await LaunchBrowserAsync(pw);
await using var _browserLease = browser;

static async Task<IBrowser> LaunchBrowserAsync(IPlaywright pw)
{
    try
    {
        return await pw.Chromium.LaunchAsync(new() { Headless = true });
    }
    catch (Exception ex) when (ex.Message.Contains("Executable doesn't exist")
                               || ex.Message.Contains("executable", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("⚠ 未找到 Playwright 自带 Chromium（多半是浏览器版本与包不匹配），改用系统 Edge 通道…");
    }

    try
    {
        // Edge 在 Windows 上必然存在，且不需要下载 —— 本工具只用 DOM/事件，不依赖 Chromium 特有行为
        return await pw.Chromium.LaunchAsync(new() { Headless = true, Channel = "msedge" });
    }
    catch (Exception ex2)
    {
        Console.WriteLine($"⚠ 系统 Edge 通道也起不来：{ex2.Message}");
        Console.WriteLine();
        Console.WriteLine("请按下面任一种方式修复后重跑：");
        Console.WriteLine("  1) 装匹配版本的浏览器：  dotnet tool run playwright install chromium");
        Console.WriteLine("  2) 复用已有浏览器目录：  set PLAYWRIGHT_BROWSERS_PATH=%USERPROFILE%\\AppData\\Local\\ms-playwright");
        Console.WriteLine("  3) 直接用系统 Edge：     给本工具加环境变量 PLAYWRIGHT_CHANNEL=msedge");
        Environment.Exit(2);
        throw;
    }
}
var page = await browser.NewPageAsync();
await page.GotoAsync(new Uri(Path.Combine(dir, "mock.html")).AbsoluteUri);
await page.WaitForTimeoutAsync(600);

var tools = new PlaywrightTools(new StubPerf());
tools.SetPage(page);

async Task<string> Run(string tool, object args)
    => await tools.ExecuteToolAsync(tool, JsonSerializer.Serialize(args), CancellationToken.None);

// DOM 实值读取（防假绿：只信页面里的值，不信工具返回的话术）
// ★ 必须限定 .el-dialog：主页也有 .el-table__row，不限定就会读到主页表格（正是本机制要防的错）
async Task<string> Val(string js) => await page.EvaluateAsync<string>(js);
Task<string> RowInput(int row, int idx) =>
    Val($"() => document.querySelectorAll('.el-dialog .el-table__row')[{row}].querySelectorAll('input')[{idx}].value");
Task<string> PageInput(int i) =>
    Val($"() => document.querySelectorAll('.page-form input')[{i}].value");
Task<string> PageTableInput(int row, int idx) =>
    Val($"() => document.querySelectorAll('#page-table .el-table__row')[{row}].querySelectorAll('input')[{idx}].value");
Task<bool> DialogOpen() =>
    page.EvaluateAsync<bool>("() => document.querySelector('.el-dialog__wrapper').classList.contains('open')");

Console.WriteLine("========== T1 打开弹窗（click_by_text，弹窗未开 → 走核心策略） ==========");
var r1 = await Run("click_by_text", new { text = "新建" });
Check("T1.1 click_by_text 新建 成功", !r1.Contains("[点击失败]") && !r1.Contains("未找到"), r1);
Check("T1.2 弹窗已打开", await DialogOpen());

Console.WriteLine("\n========== T2 核心痛点：row/index 精确定位（第1行第3列 = 用户名列） ==========");
var r2 = await Run("type", new { selector = "input", row = 0, index = 2, text = "USER_A" });
Check("T2.1 type row=0/index=2 返回成功", r2.Contains("[输入成功]"), r2);
Check("T2.2 第1行第3列实值 = USER_A", await RowInput(0, 2) == "USER_A", await RowInput(0, 2));
Check("T2.3 第2行同列未被污染（仍为空）", await RowInput(1, 2) == "", await RowInput(1, 2));
Check("T2.4 第1行其他列未被污染", await RowInput(0, 0) == "" && await RowInput(0, 5) == "");
Check("T2.5 主页面 3 个同 class 输入全为空（弹窗作用域生效）",
    await PageInput(0) == "" && await PageInput(1) == "" && await PageInput(2) == "");
// ★ 回归守护：主页也有 .el-table__row，缺 .el-dialog 前缀就会错打到主页表格
Check("T2.6 主页表格同格未被污染（.el-dialog 前缀必需）",
    await PageTableInput(0, 2) == "" && await PageTableInput(1, 2) == "");

Console.WriteLine("\n========== T3 第2行同列填不同值（证明行间不串值） ==========");
var r3 = await Run("type", new { selector = "input", row = 1, index = 2, text = "USER_B" });
Check("T3.1 type row=1/index=2 返回成功", r3.Contains("[输入成功]"), r3);
Check("T3.2 第2行第3列实值 = USER_B", await RowInput(1, 2) == "USER_B", await RowInput(1, 2));
Check("T3.3 第1行第3列保持 USER_A（未被清洗）", await RowInput(0, 2) == "USER_A", await RowInput(0, 2));

Console.WriteLine("\n========== T4 末行末列 + assert 值断言（产品断言工具带 row/index） ==========");
var r4 = await Run("type", new { selector = "input", row = 2, index = 5, text = "T30" });
Check("T4.1 type row=2/index=5 返回成功", r4.Contains("[输入成功]"), r4);
Check("T4.2 第3行第6列实值 = T30", await RowInput(2, 5) == "T30", await RowInput(2, 5));
var r4b = await Run("assert", new { selector = "input", row = 1, index = 2, type = "value", expected = "USER_B" });
Check("T4.3 assert value row=1/index=2 断言成功", r4b.Contains("[断言成功]"), r4b);
var r4c = await Run("assert", new { selector = "input", row = 0, index = 2, type = "value", expected = "WRONG" });
Check("T4.4 assert 错误期望值必须失败（防假绿）", r4c.Contains("[断言失败]"), r4c);

Console.WriteLine("\n========== T5 歧义反馈：无 row/index 时告诉 AI 匹配多处 ==========");
// 诊断：直接用与 HasVisibleDialogAsync 相同的 JS 判定弹窗可见性（隔离 mock 问题 vs 产品问题）
var dlgJs = await page.EvaluateAsync<string>(@"() => {
    const sels = ['.el-dialog__wrapper', '.el-dialog', '[role=dialog]', '.ly-global-modal', '.el-message-box'];
    for (const sel of sels) {
        for (const w of document.querySelectorAll(sel)) {
            const s = getComputedStyle(w);
            const r = w.getBoundingClientRect();
            if (s.display !== 'none' && s.visibility !== 'hidden' && r.width > 0 && r.height > 0)
                return 'visible:' + sel;
        }
    }
    return 'hidden';
}");
Console.WriteLine($"  [诊断] HasVisibleDialogAsync 同款 JS 判定: {dlgJs} (classList open={await DialogOpen()})");
// 诊断2：Playwright EvaluateAsync<string> 收到 JS 布尔时的行为（假设：抛异常被 catch 吞 → 恒 false）
try
{
    var boolAsStr = await page.EvaluateAsync<string>("() => true");
    Console.WriteLine($"  [诊断2] EvaluateAsync<string>(()=>true) = [{boolAsStr}] (len={boolAsStr.Length})");
}
catch (Exception ex)
{
    Console.WriteLine($"  [诊断2] EvaluateAsync<string>(()=>true) 抛异常: {ex.GetType().Name}: {ex.Message}");
}
var r5 = await Run("click", new { selector = "button" });
Check("T5.1 click 弹窗内 button 提示匹配多处", r5.Contains("匹配 2 处") && r5.Contains("row/index"), r5);
// 有作用域时 .el-dialog >> button 首匹配 = 确定 → 弹窗关闭。
// 这恰是作用域生效的证据：若无 .el-dialog 前缀，首匹配会是主页的「新建」按钮。
Check("T5.2 点到的是弹窗内「确定」（弹窗已关，证明作用域前缀生效）", !await DialogOpen());
// 恢复弹窗打开态供后续用例
await Run("click_by_text", new { text = "新建" });
await page.WaitForTimeoutAsync(300);
Check("T5.3 弹窗重新打开", await DialogOpen());

Console.WriteLine("\n========== T6 scope=page 强制页面作用域 ==========");
var r6 = await Run("type", new { selector = ".el-input__inner", scope = "page", text = "PAGE_VAL" });
Check("T6.1 scope=page 输入成功", r6.Contains("[输入成功]"), r6);
Check("T6.2 主页面第一个输入实值 = PAGE_VAL", await PageInput(0) == "PAGE_VAL", await PageInput(0));
Check("T6.3 弹窗内输入未被写入", await RowInput(0, 2) == "USER_A");

Console.WriteLine("\n========== T7 scope=dialog 但无弹窗 → 作用域错误 ==========");
// 先关弹窗（点取消）
await Run("click_by_text", new { text = "取消" });
await page.WaitForTimeoutAsync(300);
Check("T7.0 弹窗已关闭", !await DialogOpen());
var r7 = await Run("type", new { selector = "input", row = 0, index = 0, scope = "dialog", text = "X" });
Check("T7.1 返回 [作用域错误]", r7.Contains("[作用域错误]") && r7.Contains("没有可见弹窗"), r7);

Console.WriteLine("\n========== T8 click_by_text 弹窗优先（打开态点取消只点弹窗内的） ==========");
await Run("click_by_text", new { text = "新建" });
await page.WaitForTimeoutAsync(300);
var r8 = await Run("click_by_text", new { text = "取消" });
Check("T8.1 click_by_text 取消 成功", !r8.Contains("[点击失败]") && !r8.Contains("未找到"), r8);
Check("T8.2 弹窗已关闭（证明点的是弹窗内取消）", !await DialogOpen());

Console.WriteLine("\n========== T9 iframe 内同构输入（SUT 真实场景：弹窗在 iframe 里） ==========");
var r9a = await Run("switch_to_iframe", new { index = 0 });
Check("T9.1 switch_to_iframe 成功", !r9a.Contains("失败"), r9a);
var r9b = await Run("click_by_text", new { text = "新建" });
Check("T9.2 iframe 内点击新建", !r9b.Contains("[点击失败]") && !r9b.Contains("未找到"), r9b);
var frame = page.Frames.First(f => f.Url.Contains("mock-frame"));
var frameDlgOpen = await frame.EvaluateAsync<bool>("() => document.querySelector('.el-dialog__wrapper').classList.contains('open')");
Check("T9.3 iframe 内弹窗已打开", frameDlgOpen);
var r9c = await Run("type", new { selector = "input", row = 1, index = 3, text = "FRAME_B" });
Check("T9.4 iframe 内 type row=1/index=3 成功", r9c.Contains("[输入成功]"), r9c);
var fv = await frame.EvaluateAsync<string>("() => document.querySelectorAll('.el-table__row')[1].querySelectorAll('input')[3].value");
Check("T9.5 iframe 第2行第4列实值 = FRAME_B", fv == "FRAME_B", fv);
var fv0 = await frame.EvaluateAsync<string>("() => document.querySelectorAll('.el-table__row')[0].querySelectorAll('input')[3].value");
Check("T9.6 iframe 第1行同列未被污染", fv0 == "", fv0);
var fp = await frame.EvaluateAsync<string>("() => document.querySelectorAll('.frame-form input')[0].value");
Check("T9.7 iframe 内主页面级输入未被污染", fp == "", fp);
// 回到主页面
await Run("switch_to_main_frame", new { });

Console.WriteLine("\n========== T10 解析器往返：recorded.cs 的 Nth 链 → row/index ==========");
var svc = new PlaywrightCodegenService(null!, null!, null!);
var recorded = string.Join("\n",
    "await page.Locator(\".el-dialog .el-table__row\").Nth(1).Locator(\"input\").Nth(2).FillAsync(\"USER_B\");",
    "await page.FrameLocator(\"iframe\").Locator(\".el-table__row\").Nth(0).Locator(\"input\").Nth(3).FillAsync(\"FRAME_A\");",
    "await Expect(page.Locator(\".el-dialog .el-table__row\").Nth(1).Locator(\"input\").Nth(2)).ToHaveValueAsync(\"USER_B\");");
var steps = svc.ParseGeneratedCode(recorded);
var fillStep = steps.FirstOrDefault(s => s.RawLine.Contains("USER_B") && s.ToolName is "type" or "fill");
Check("T10.1 解析出 Fill 步骤", fillStep != null, $"steps={steps.Count}");
if (fillStep != null)
{
    Check("T10.2 selector 提取为 input", fillStep.Args.GetValueOrDefault("selector") == "input", fillStep.Args.GetValueOrDefault("selector"));
    Check("T10.3 row=1", fillStep.Args.GetValueOrDefault("row") == "1", fillStep.Args.GetValueOrDefault("row"));
    Check("T10.4 index=2", fillStep.Args.GetValueOrDefault("index") == "2", fillStep.Args.GetValueOrDefault("index"));
    Check("T10.5 value=USER_B", fillStep.Args.GetValueOrDefault("text") == "USER_B" || fillStep.Args.GetValueOrDefault("value") == "USER_B",
        string.Join(",", fillStep.Args.Select(kv => kv.Key + "=" + kv.Value)));
}
var frameFill = steps.FirstOrDefault(s => s.ToolName == "type" && s.RawLine.Contains("FRAME_A"));
Check("T10.6 iframe 行 Fill 步骤解析出 row=0/index=3",
    frameFill != null && frameFill.Args.GetValueOrDefault("row") == "0" && frameFill.Args.GetValueOrDefault("index") == "3",
    frameFill == null ? "null" : string.Join(",", frameFill.Args.Select(kv => kv.Key + "=" + kv.Value)));
Check("T10.7 iframe 行前自动补 switch_to_iframe",
    steps.Any(s => s.ToolName == "switch_to_iframe" && s.RawLine.Contains("FRAME_A")));
var expectStep = steps.FirstOrDefault(s => s.ToolName == "assert" && s.RawLine.Contains("USER_B"));
Check("T10.8 Expect 断言步骤带 row=1/index=2",
    expectStep != null && expectStep.Args.GetValueOrDefault("row") == "1" && expectStep.Args.GetValueOrDefault("index") == "2",
    expectStep == null ? "null" : string.Join(",", expectStep.Args.Select(kv => kv.Key + "=" + kv.Value)));

Console.WriteLine("\n========== T11 幂等覆盖：同目标二次输入后者生效 ==========");
await Run("click_by_text", new { text = "新建" });
await page.WaitForTimeoutAsync(300);
await Run("type", new { selector = "input", row = 0, index = 2, text = "FIRST" });
await Run("type", new { selector = "input", row = 0, index = 2, text = "SECOND" });
Check("T11.1 二次输入覆盖为 SECOND", await RowInput(0, 2) == "SECOND", await RowInput(0, 2));
Check("T11.2 其他行不受影响", await RowInput(1, 2) == "USER_B" && await RowInput(2, 2) == "");

Console.WriteLine("\n========== T12 完整录制形态解析（record-flow.mjs 会产出的全形态） ==========");
var fullRecorded = string.Join("\n",
    "await page.GotoAsync(\"https://192.168.18.149/login\");",
    "await page.GetByPlaceholder(\"请输入登录名\").FillAsync(\"administrator\");",
    "await page.GetByRole(AriaRole.Button, new() { Name = \"登录\" }).ClickAsync();",
    "await page.Locator(\"li.el-menu-item\").Filter(new() { HasText = \"数据查询\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe\").GetByPlaceholder(\"请输入标签点\").FillAsync(\"C.D.TAG1\");",
    "await page.FrameLocator(\"iframe\").GetByRole(AriaRole.Button, new() { Name = \"查询\" }).ClickAsync();",
    "await page.Locator(\"li.el-menu-item\").Filter(new() { HasText = \"采集配置\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe\").GetByRole(AriaRole.Button, new() { Name = \"新建\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe\").Locator(\".el-dialog .el-table__row\").Nth(1).Locator(\"input\").Nth(2).FillAsync(\"USER_B\");",
    "await Expect(page.FrameLocator(\"iframe\").Locator(\".el-table__body\")).ToContainTextAsync(\"ns=2;s=C.D.TAG1\");");
var fs2 = svc.ParseGeneratedCode(fullRecorded);
Check("T12.1 步骤数合理（含自动补 switch）", fs2.Count >= 10, $"steps={fs2.Count}");
Check("T12.2 placeholder 登录名解析", fs2.Any(s => s.ToolName == "type"
    && s.Args.GetValueOrDefault("selector") == "placeholder:请输入登录名"
    && s.Args.GetValueOrDefault("text") == "administrator"));
Check("T12.3 登录按钮 → click_by_text", fs2.Any(s => s.ToolName == "click_by_text"
    && s.Args.GetValueOrDefault("text") == "登录"));
Check("T12.4 Filter(HasText) 菜单 → :has-text 选择器", fs2.Any(s => s.ToolName == "click_by_text"
    && s.Args.GetValueOrDefault("text") == "数据查询"));
Check("T12.5 iframe 标签点 → 前面补了 switch_to_iframe",
    fs2.Any(s => s.ToolName == "switch_to_iframe" && s.Args.GetValueOrDefault("selector") == "iframe"));
Check("T12.6 iframe 查询按钮", fs2.Any(s => s.ToolName == "click_by_text"
    && s.Args.GetValueOrDefault("text") == "查询"));
var modalStep = fs2.FirstOrDefault(s => s.ToolName == "type" && s.RawLine.Contains("USER_B"));
Check("T12.7 弹窗链式输入 row=1/index=2",
    modalStep != null && modalStep.Args.GetValueOrDefault("row") == "1" && modalStep.Args.GetValueOrDefault("index") == "2"
    && modalStep.Args.GetValueOrDefault("selector") == "input");
Check("T12.8 表格文本断言（无 Nth 时 selector 不被篡改）",
    fs2.Any(s => s.ToolName == "assert" && s.Args.GetValueOrDefault("selector") == ".el-table__body"
        && s.Args.GetValueOrDefault("expected") == "ns=2;s=C.D.TAG1"));

Console.WriteLine("\n========== T13 帧选择器归一化（录制动态 id → 稳定态，单一真源） ==========");
void Norm(string? input, string? expect)
    => Check($"T13 NormalizeFrameSelector({input ?? "null"}) = {expect ?? "null"}",
        PlaywrightCodegenService.NormalizeFrameSelector(input) == expect,
        PlaywrightCodegenService.NormalizeFrameSelector(input) ?? "null");
Norm("#sframe611", "iframe");
Norm("iframe#sframe611", "iframe");
Norm("iframe[name='radpFrame611']", "iframe[name^='radpFrame']");
Norm("iframe[name=\"radpFrame617\"]", "iframe[name^='radpFrame']");
Norm("iframe", "iframe");
Norm("iframe[name^='radpFrame']", "iframe[name^='radpFrame']");
Norm("url=/scwg/", "url=/scwg/");
Norm("name=radpFrame", "name=radpFrame");
Norm("iframe >> nth=0", "iframe >> nth=0");
Norm("#main-frame", "#main-frame");                 // 无运行期编号 → 不动
Norm("iframe[name='step2']", "iframe[name='step2']"); // 仅 1 位数字 → 不动
Norm(null, null);
Norm("", null);

Console.WriteLine("\n========== T14 解析器：动态帧选择器归一化落库 + 不每行补 switch ==========");
// 真实场景：SUT 菜单导航后 codegen 对同一帧重新捕获，运行期编号会变（611 → 617），
// 归一化后必须是同一稳定形态，否则每行都补一个 switch
var dynInline = string.Join("\n",
    "await page.FrameLocator(\"iframe[name='radpFrame611']\").GetByRole(AriaRole.Button, new() { Name = \"查询\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe[name='radpFrame617']\").GetByText(\"新建\").ClickAsync();");
var dynSteps = svc.ParseGeneratedCode(dynInline);
var dynSwitch = dynSteps.Where(s => s.ToolName == "switch_to_iframe").ToList();
Check("T14.1 两条不同运行期编号的 FrameLocator 行只补 1 个 switch（归一化后同帧）",
    dynSwitch.Count == 1, $"switches={dynSwitch.Count}");
Check("T14.2 switch 选择器归一化为 iframe[name^='radpFrame']",
    dynSwitch.Count == 1 && dynSwitch[0].Args.GetValueOrDefault("selector") == "iframe[name^='radpFrame']",
    dynSwitch.Count > 0 ? dynSwitch[0].Args.GetValueOrDefault("selector") : "none");
Check("T14.3 两个点击步骤都保留",
    dynSteps.Count(s => s.ToolName == "click_by_text") == 2, $"steps={dynSteps.Count}");
var dynIdSteps = svc.ParseGeneratedCode(
    "await page.FrameLocator(\"iframe#sframe611\").GetByRole(AriaRole.Button, new() { Name = \"查询\" }).ClickAsync();");
Check("T14.3b 动态 id 形态 → iframe",
    dynIdSteps.Count(s => s.ToolName == "switch_to_iframe" && s.Args.GetValueOrDefault("selector") == "iframe") == 1,
    string.Join(" | ", dynIdSteps.Select(s => s.ToolName)));
var defDyn = "var frameLocator = page.FrameLocator(\"#sframe608\");\n" +
             "await frameLocator.GetByText(\"查询\").ClickAsync();";
var defSteps = svc.ParseGeneratedCode(defDyn);
Check("T14.4 定义行动态 id → switch_to_iframe(selector=iframe)",
    defSteps.Count >= 2 && defSteps[0].ToolName == "switch_to_iframe"
    && defSteps[0].Args.GetValueOrDefault("selector") == "iframe",
    defSteps.Count > 0 ? defSteps[0].ToolName + "/" + defSteps[0].Args.GetValueOrDefault("selector") : "none");
Check("T14.5 续行继承帧上下文（不重复补 switch）",
    defSteps.Count == 2 && defSteps[1].ToolName == "click_by_text", $"steps={defSteps.Count}");

Console.WriteLine("\n========== T15 MergeFrameContext：证据补全 / 冗余去重 / 无证据不插 ==========");
var origMenuFrame = string.Join("\n",
    "await page.Locator(\"li.el-menu-item\").Filter(new() { HasText = \"采集配置\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe[name='radpFrame611']\").GetByPlaceholder(\"请输入标签点\").FillAsync(\"C.D.TAG1\");",
    "await page.FrameLocator(\"iframe[name='radpFrame611']\").GetByRole(AriaRole.Button, new() { Name = \"查询\" }).ClickAsync();");
var origSteps = svc.ParseGeneratedCode(origMenuFrame);
var menuTexts = new List<string> { "系统概览", "数据查询", "采集配置", "发布配置", "报警管理", "日志管理", "设备管理", "系统管理", "个人中心", "配置中心", "超级管理员" };

static ToolCallStep S(string tool, Dictionary<string, string> args) => new() { ToolName = tool, Args = args };

// A：AI 丢了全部 switch → 按录制证据补（用归一化稳定选择器，不是 index=0）
var aiA = new List<ToolCallStep>
{
    S("click_by_text", new() { ["text"] = "采集配置" }),
    S("type", new() { ["selector"] = "placeholder:请输入标签点", ["text"] = "C.D.TAG1" }),
    S("click_by_text", new() { ["text"] = "查询" }),
};
var mA = PlaywrightCodegenService.MergeFrameContext(aiA, origSteps, menuTexts);
Check("T15.1 AI 丢 switch → 按证据补 1 个", mA.Count(s => s.ToolName == "switch_to_iframe") == 1,
    string.Join(" | ", mA.Select(s => s.ToolName)));
Check("T15.2 补的是归一化稳定选择器 iframe[name^='radpFrame']（非 index=0）",
    mA.Any(s => s.ToolName == "switch_to_iframe" && s.Args.GetValueOrDefault("selector") == "iframe[name^='radpFrame']"),
    string.Join(" | ", mA.Where(s => s.ToolName == "switch_to_iframe").Select(s => string.Join(",", s.Args.Select(kv => kv.Key + "=" + kv.Value)))));
Check("T15.3 switch 落在 type 之前、菜单点击之后（菜单不被带进 iframe）",
    mA.FindIndex(s => s.ToolName == "switch_to_iframe") == 1 && mA[0].ToolName == "click_by_text",
    string.Join(" | ", mA.Select(s => s.ToolName)));

// B：AI 自己插了带动态 id 的 switch → 归一化 + 不重复
var aiB = new List<ToolCallStep>
{
    S("click_by_text", new() { ["text"] = "采集配置" }),
    S("switch_to_iframe", new() { ["selector"] = "iframe[name='radpFrame611']" }),
    S("type", new() { ["selector"] = "placeholder:请输入标签点", ["text"] = "C.D.TAG1" }),
    S("switch_to_iframe", new() { ["selector"] = "iframe[name='radpFrame611']" }),
    S("click_by_text", new() { ["text"] = "查询" }),
};
var mB = PlaywrightCodegenService.MergeFrameContext(aiB, origSteps, menuTexts);
Check("T15.4 AI 重复插同目标 switch → 去重成 1 个",
    mB.Count(s => s.ToolName == "switch_to_iframe") == 1,
    string.Join(" | ", mB.Select(s => s.ToolName)));
Check("T15.5 保留的 switch 选择器已归一化",
    mB.Any(s => s.ToolName == "switch_to_iframe" && s.Args.GetValueOrDefault("selector") == "iframe[name^='radpFrame']"));

// C：主页面重复切回 → 删
var aiC = new List<ToolCallStep>
{
    S("switch_to_main_frame", new()),
    S("click_by_text", new() { ["text"] = "采集配置" }),
};
var mC = PlaywrightCodegenService.MergeFrameContext(aiC, origSteps, menuTexts);
Check("T15.6 已在主页面时的 switch_to_main_frame 被删除", mC.Count(s => s.ToolName == "switch_to_main_frame") == 0,
    string.Join(" | ", mC.Select(s => s.ToolName)));

// D：无录制证据 → 不插（交给回放侧兜底，避免盲目 index=0）
var mD = PlaywrightCodegenService.MergeFrameContext(
    new List<ToolCallStep> { S("type", new() { ["selector"] = "input", ["text"] = "X" }) },
    new List<ToolCallStep>(), menuTexts);
Check("T15.7 无证据不插任何 switch", mD.Count == 1 && mD[0].ToolName == "type",
    string.Join(" | ", mD.Select(s => s.ToolName)));

// E：菜单步骤在帧内 → 强制切回主页面
var aiE = new List<ToolCallStep>
{
    S("switch_to_iframe", new() { ["selector"] = "iframe" }),
    S("click_by_text", new() { ["text"] = "采集配置" }),
};
var mE = PlaywrightCodegenService.MergeFrameContext(aiE, origSteps, menuTexts);
Check("T15.8 帧内点菜单 → 补 switch_to_main_frame",
    mE.Count(s => s.ToolName == "switch_to_main_frame") == 1 && mE[^1].ToolName == "click_by_text",
    string.Join(" | ", mE.Select(s => s.ToolName)));

Console.WriteLine("\n========== T16 ComputeFrameContexts：变量形态定义行 + 续行继承 ==========");
var ctxCode = string.Join("\n",
    "await page.Locator(\"li.el-menu-item\").Filter(new() { HasText = \"采集配置\" }).ClickAsync();",
    "var frameLocator = page.FrameLocator(\"iframe[name='radpFrame611']\");",
    "await frameLocator.GetByPlaceholder(\"请输入标签点\").FillAsync(\"C.D.TAG1\");",
    "await page.Locator(\"li.el-menu-item\").Filter(new() { HasText = \"数据查询\" }).ClickAsync();");
var ctxSteps = svc.ParseGeneratedCode(ctxCode);
var ctxs = PlaywrightCodegenService.ComputeFrameContexts(ctxSteps);
Check("T16.1 帧上下文序列 = [null, iframe, iframe, null, null]",
    ctxs.Count == 5 && ctxs[0] == null && ctxs[1] == "iframe[name^='radpFrame']"
    && ctxs[2] == "iframe[name^='radpFrame']" && ctxs[3] == null && ctxs[4] == null,
    string.Join(",", ctxs.Select(c => c ?? "主页面")));
Check("T16.2 page. 直接调用前自动补 switch_to_main_frame",
    ctxSteps.Any(s => s.ToolName == "switch_to_main_frame"));

Console.WriteLine("\n========== T17 SwitchToIframe 幂等（治 AI 反复切换） ==========");
// 先确保主弹窗关闭（T11 留下打开态）且回到主页面
await Run("click_by_text", new { text = "取消" });
await page.WaitForTimeoutAsync(200);
var r17a = await Run("switch_to_iframe", new { index = 0 });
Check("T17.1 首次切换成功", r17a.Contains("已切换"), r17a);
var r17b = await Run("switch_to_iframe", new { index = 0 });
Check("T17.2 重复 index=0 → 无需重复切换", r17b.Contains("无需重复切换"), r17b);
var r17c = await Run("switch_to_iframe", new { selector = "iframe#content-frame" });
Check("T17.3 同帧另一形态 selector → 无需重复切换", r17c.Contains("无需重复切换"), r17c);
var r17d = await Run("switch_to_main_frame", new { });
Check("T17.4 切回主页面成功", r17d.Contains("切换到主页面成功"), r17d);
var r17e = await Run("switch_to_main_frame", new { });
Check("T17.5 重复切回 → 无需重复切换", r17e.Contains("无需重复切换"), r17e);

Console.WriteLine("\n========== T18 死选择器兜底（录制到的动态 id 回放时已失效） ==========");
var r18a = await Run("switch_to_iframe", new { selector = "iframe#sframe999" });
Check("T18.1 动态 id 失效 → 稳定态兜底成功", r18a.Contains("已切换") || r18a.Contains("无需重复切换"), r18a);
Check("T18.2 兜底信息说明原选择器未命中", r18a.Contains("未命中"), r18a);
await Run("switch_to_main_frame", new { });
var r18b = await Run("switch_to_iframe", new { selector = "iframe[name='radpFrame999']" });
Check("T18.3 动态 name 失效 → 唯一可见帧兜底成功", r18b.Contains("唯一可见 iframe"), r18b);
Check("T18.4 兜底后确在 iframe 内", tools.CurrentFrameUrl.Contains("mock-frame"), tools.CurrentFrameUrl);
await Run("switch_to_main_frame", new { });

Console.WriteLine("\n========== T19 陈旧帧自愈（SUT 重建 iframe 元素后无需 AI 手动重切） ==========");
await Run("switch_to_iframe", new { index = 0 });
var oldFrameRef = page.Frames.First(f => f.Url.Contains("mock-frame"));
// 整体替换 iframe 元素（SUT 菜单导航同款：旧元素摘掉、新元素同 src 重新加载）
await page.EvaluateAsync(@"() => {
    const old = document.getElementById('content-frame');
    const fresh = document.createElement('iframe');
    fresh.id = 'content-frame';
    fresh.src = 'mock-frame.html';
    old.replaceWith(fresh);
}");
// 等旧帧 execution context 真正销毁。
// ★ 不能只等协议层 detachment——渲染进程在 detach 后仍会短暂保留旧 context，
//   此刻点击会"成功"落在将死的旧文档上（正是自愈机制要拦的假成功）。
for (int i = 0; i < 50; i++)
{
    try { await oldFrameRef.EvaluateAsync<string>("() => document.readyState"); }
    catch { break; }   // context 已销毁
    await page.WaitForTimeoutAsync(200);
}
// 再等新帧加载完成
for (int i = 0; i < 60; i++)
{
    try
    {
        var fr = page.Frames.FirstOrDefault(f => f.Url.Contains("mock-frame"));
        if (fr != null && await fr.EvaluateAsync<string>("() => document.readyState") == "complete") break;
    }
    catch { /* 新帧还在导航 */ }
    await page.WaitForTimeoutAsync(200);
}
bool oldCtxDead;
try { await oldFrameRef.EvaluateAsync<string>("() => 1"); oldCtxDead = false; }
catch { oldCtxDead = true; }
Console.WriteLine($"  [诊断] 旧帧 context 已销毁={oldCtxDead}, 产品当前帧 URL={tools.CurrentFrameUrl}");
var r19 = await Run("click", new { selector = "#frame-btn-new" });
Check("T19.1 帧被替换后点击自动恢复成功（无需手动重切）", r19.Contains("[点击成功]"), r19);
var newFrame = page.Frames.First(f => f.Url.Contains("mock-frame"));
var frameDlgAfterHeal = await newFrame.EvaluateAsync<bool>(
    "() => document.getElementById('frame-dlg-wrap').classList.contains('open')");
Check("T19.2 点击真实落在新帧内（弹窗已开）", frameDlgAfterHeal);
Check("T19.3 当前帧引用已更新到新帧", !ReferenceEquals(tools._currentFrame, oldFrameRef)
    && tools.CurrentFrameUrl.Contains("mock-frame"), tools.CurrentFrameUrl);
await Run("switch_to_main_frame", new { });

Console.WriteLine("\n========== T20 PostProcessSteps：证据式帧合并（替代盲目 index=0） ==========");
// postrule.md 的内容副本（与 src/Agent/Resources/Prompts/postrule.md 保持同步）
var postruleJson = """
{
  "rules": [
    { "name": "auto_switch_iframe_before_content", "desc": "帧上下文校正", "enabled": true,
      "triggerTools": ["click_by_text","type","wait_for_modal","assert","get_text"],
      "insertBefore": {"tool":"switch_to_iframe","args":{"index":"0"},"comment":"进入内容区 iframe"} },
    { "name": "auto_switch_main_before_menu", "desc": "点击菜单前切回主页面", "enabled": true,
      "menuTexts": ["系统概览","数据查询","采集配置","发布配置","报警管理","日志管理","设备管理","系统管理","个人中心","配置中心","超级管理员"],
      "insertBefore": {"tool":"switch_to_main_frame","args":{},"comment":"退出 iframe"} },
    { "name": "auto_wait_modal_after_new", "desc": "新建后等弹窗", "enabled": true,
      "triggerTexts": ["新建","编辑","添加","创建","查看","详情"],
      "insertAfter": {"tool":"wait_for_modal","args":{},"comment":"等待弹窗加载"} },
    { "name": "auto_screenshot_at_end", "desc": "末尾截图", "enabled": true }
  ]
}
""";
var svc2 = new PlaywrightCodegenService(new StubPrompt(postruleJson), null!, null!);
var postMi = typeof(PlaywrightCodegenService).GetMethod("PostProcessSteps",
    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

// 场景 1：AI 自己乱插 index=0（还重复插）→ 去重 + 不把菜单步骤带进 iframe
var aiNoisy = new List<ToolCallStep>
{
    S("click_by_text", new() { ["text"] = "采集配置" }),
    S("switch_to_iframe", new() { ["index"] = "0" }),
    S("type", new() { ["selector"] = "placeholder:请输入标签点", ["text"] = "C.D.TAG1" }),
    S("switch_to_iframe", new() { ["index"] = "0" }),
    S("click_by_text", new() { ["text"] = "查询" }),
};
var post1 = (List<ToolCallStep>)postMi.Invoke(svc2, new object[] { aiNoisy, origSteps })!;
Check("T20.1 AI 重复插的 switch 被去重（只剩 1 个）",
    post1.Count(s => s.ToolName == "switch_to_iframe") == 1,
    string.Join(" | ", post1.Select(s => s.ToolName)));
Check("T20.2 菜单点击前没有 switch（不被盲目带进 iframe）",
    post1[0].ToolName == "click_by_text" && post1[0].Args.GetValueOrDefault("text") == "采集配置",
    string.Join(" | ", post1.Select(s => s.ToolName)));
Check("T20.3 末尾自动截图保留", post1.Count(s => s.ToolName == "screenshot") == 1);

// 场景 2：AI 丢全部 switch → 按录制证据补归一化选择器（而非 index=0）
var post2 = (List<ToolCallStep>)postMi.Invoke(svc2, new object[] { aiA, origSteps })!;
Check("T20.4 证据补全：恰好 1 个 switch",
    post2.Count(s => s.ToolName == "switch_to_iframe") == 1,
    string.Join(" | ", post2.Select(s => s.ToolName)));
Check("T20.5 补的选择器是录制归一化形态 iframe[name^='radpFrame']",
    post2.Any(s => s.ToolName == "switch_to_iframe" && s.Args.GetValueOrDefault("selector") == "iframe[name^='radpFrame']"),
    string.Join(" | ", post2.Where(s => s.ToolName == "switch_to_iframe").Select(s => string.Join(",", s.Args.Select(kv => kv.Key + "=" + kv.Value)))));
Check("T20.6 不再出现 index=0 盲目插入", !post2.Any(s => s.ToolName == "switch_to_iframe" && s.Args.ContainsKey("index")));

Console.WriteLine("\n========== T21 禁假绿：动作真失败必须报失败（WithCancellationAsync 异常传播） ==========");
// ★ 守护 2026-10-16 修复：旧 WithCancellationAsync 用 ContinueWith(_ => true) 包装，
//   续作恒成功 → 原任务异常被吞 → 点击/输入实际失败却报"成功"（假绿）。
//   本用例在主页面上点/填一个必然不存在的元素，必须拿到失败话术。
var r21 = await Run("click", new { selector = "#definitely-not-exist-xyz" });
Check("T21.1 点击不存在的元素必须报 [点击失败]", r21.Contains("[点击失败]"), r21);
var r21b = await Run("type", new { selector = "#definitely-not-exist-xyz", text = "X" });
Check("T21.2 向不存在的元素输入必须报 [输入失败]", r21b.Contains("[输入失败]"), r21b);
Check("T21.3 失败信息带当前上下文提示（主页面）", r21.Contains("当前在主页面"), r21);

Console.WriteLine("\n========== T22 录制链：el-select 下拉形态 + GetByPlaceholder 点击解析 ==========");
// ★ 守护 2026-10-16 修复（e2e 实录 record-daily.mjs 驱动）：
//   ① 点击分支原先不收 GetByPlaceholder(...).ClickAsync() → "展开下拉"行被
//      TryParsePlaywrightLine 返回 null 静默丢弃 → 回放跳过展开直接点选项必失败。
//   ② SUT（富岛网关）下拉全是 Element UI .el-select（原生 select 为 0），
//      选项无 role、popper 挂在 .el-select 内部 → 录制形态=点击 input 展开 +
//      点击 .el-select-dropdown__item 选项（Filter(HasText) → click_by_text）。
//   ③ Expect 断言正则旧硬编码 `\)\)\.To`（选择器括号须紧跟 Expect 括号）→
//      `...Locator(".el-table__row").First).ToBeVisibleAsync()` 整行匹配失败
//      被静默丢弃 → 3 条断言只活 1 条（T22.7 旧实现实测 asserts=1，即反向验证）。
//      已放宽为 `\)\.To`，容忍链式 .First/.Nth(n)/.Filter(...)。
// 反向验证记录：打回①修复后 T22.1/T22.3 立即 FAIL（展开行消失）。
// 本快照镜像 tools/e2e/recorded.cs「日常开发」场景（口令掩码）。
var dailyRecorded = string.Join("\n",
    "await page.GotoAsync(\"https://192.168.18.149/login\");",
    "await page.GetByPlaceholder(\"请输入登录名\").FillAsync(\"administrator\");",
    "await page.GetByPlaceholder(\"请输入密码\").FillAsync(\"***\");",
    "await page.GetByRole(AriaRole.Button, new() { Name = \"登录\" }).ClickAsync();",
    "await page.Locator(\"li.el-menu-item\").Filter(new() { HasText = \"数据查询\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe\").GetByPlaceholder(\"请输入标签点\").FillAsync(\"C.D.TAG1\");",
    "await page.FrameLocator(\"iframe\").GetByPlaceholder(\"请选择质量\").ClickAsync();",
    "await page.FrameLocator(\"iframe\").Locator(\".el-select-dropdown__item\").Filter(new() { HasText = \"All\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe\").GetByRole(AriaRole.Button, new() { Name = \"查询\" }).ClickAsync();",
    "await Expect(page.FrameLocator(\"iframe\").Locator(\".el-table__body\")).ToContainTextAsync(\"C.D.TAG1\");",
    "await page.FrameLocator(\"iframe\").GetByPlaceholder(\"请选择采集源\").ClickAsync();",
    "await page.FrameLocator(\"iframe\").Locator(\".el-select-dropdown__item\").Filter(new() { HasText = \"wincc177\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe\").GetByRole(AriaRole.Button, new() { Name = \"查询\" }).ClickAsync();",
    "await Expect(page.FrameLocator(\"iframe\").Locator(\".el-table__row\").First).ToBeVisibleAsync();",
    "await page.Locator(\"li.el-menu-item\").Filter(new() { HasText = \"日志管理\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe\").GetByPlaceholder(\"请输入消息内容\").FillAsync(\"login\");",
    "await page.FrameLocator(\"iframe\").Locator(\".el-form-item\").Filter(new() { HasText = \"功能模块\" }).GetByPlaceholder(\"请选择\").ClickAsync();",
    "await page.FrameLocator(\"iframe\").Locator(\".el-select-dropdown__item:visible\").Filter(new() { HasText = \"全部\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe\").GetByRole(AriaRole.Button, new() { Name = \"查询\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe\").GetByRole(AriaRole.Button, new() { Name = \"重置\" }).ClickAsync();",
    "await page.Locator(\"li.el-menu-item\").Filter(new() { HasText = \"报警管理\" }).ClickAsync();",
    "await page.FrameLocator(\"iframe\").GetByPlaceholder(\"请输入描述\").FillAsync(\"日常开发\");",
    "await page.FrameLocator(\"iframe\").GetByRole(AriaRole.Button, new() { Name = \"查询\" }).ClickAsync();",
    "await Expect(page.FrameLocator(\"iframe\").Locator(\".el-pagination__total\")).ToBeVisibleAsync();");
var daily = svc.ParseGeneratedCode(dailyRecorded);

Console.WriteLine("  [诊断] 日常开发场景步骤签名（掩码快照过产品真实解析器，等价 --parse-file）:");
foreach (var s in daily)
{
    // 诊断只打结构签名：text 值可能是账号/口令等敏感输入，url 含内网 SUT 地址，均不打印
    var argDump = string.Join(" ", s.Args
        .Where(kv => kv.Key != "text" && kv.Key != "url")
        .Select(kv => $"{kv.Key}={(kv.Value.Contains("192.168") ? "<sut>" : kv.Value)}"));
    Console.WriteLine($"    {s.ToolName,-18} {argDump}");
}

var openQuality = daily.FirstOrDefault(s => s.ToolName == "click"
    && s.Args.GetValueOrDefault("selector") == "placeholder:请选择质量");
Check("T22.1 GetByPlaceholder 点击解析为 click(placeholder:…)（修复前该行被静默丢弃）",
    openQuality != null,
    openQuality == null ? "null（展开行丢失）" : string.Join(",", openQuality.Args.Select(kv => kv.Key + "=" + kv.Value)));
Check("T22.2 质量选项行 → click_by_text(\"All\")",
    daily.Any(s => s.ToolName == "click_by_text" && s.Args.GetValueOrDefault("text") == "All"),
    string.Join(" | ", daily.Where(s => s.ToolName == "click_by_text").Select(s => s.Args.GetValueOrDefault("text"))));
Check("T22.2b 采集源选项行 → click_by_text(\"wincc177\")",
    daily.Any(s => s.ToolName == "click_by_text" && s.Args.GetValueOrDefault("text") == "wincc177"));
Check("T22.3 三条展开行全部存活（无静默丢弃）",
    daily.Count(s => s.ToolName == "click"
        && (s.Args.GetValueOrDefault("selector") ?? "").StartsWith("placeholder:")) == 3,
    $"placeholder-clicks={daily.Count(s => s.ToolName == "click" && (s.Args.GetValueOrDefault("selector") ?? "").StartsWith("placeholder:"))}");
Check("T22.4 标签点 fill 前补 switch_to_iframe(selector=iframe)",
    daily.Any(s => s.ToolName == "switch_to_iframe" && s.Args.GetValueOrDefault("selector") == "iframe"));
var logMenuIdx = daily.FindIndex(s => s.ToolName == "click_by_text" && s.Args.GetValueOrDefault("text") == "日志管理");
Check("T22.5 日志管理菜单点击前切回主页面（菜单不能被带进 iframe）",
    logMenuIdx > 0 && daily[logMenuIdx - 1].ToolName == "switch_to_main_frame",
    string.Join(" | ", daily.Select(s => s.ToolName)));
Check("T22.6 日常开发场景步骤数合理（24 行录制 + 自动补 switch ≥ 27）",
    daily.Count >= 27, $"steps={daily.Count}");
Check("T22.7 三处断言全部保留（ToContainText + 2×ToBeVisible）",
    daily.Count(s => s.ToolName == "assert") == 3,
    $"asserts={daily.Count(s => s.ToolName == "assert")}");

Console.WriteLine($"\n========== 汇总: {pass} PASS / {fail} FAIL ==========");
await browser.CloseAsync();
Environment.Exit(fail == 0 ? 0 : 1);
