using Agent.Middlewares;
using Agent.Providers;
using Agent.Services;
using Agent.Tools;
using Core.Enums;
using Core.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Playwright;
using Newtonsoft.Json;
using OpenAI;
using System.ClientModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

// ════════════════════════════════════════════════════════════════
// verify-ai-repair — AI 自愈端到端验证（用户需求2：ai自愈必须能够解决问题）
//
// 做法：接活体 SUT（CDP 9222）→ 录制脚本 recorded.cs 铺登录态（登录交给脚本）
//       → 铺确定性前置态（点「日志管理」，确保故障目标页未打开）
//       → 注入故障步骤：点击不存在的菜单「数据查询X」
//       → 复刻 RunAiRepairAsync 的真实 LLM 自愈循环（同提示词/同工具/同中间件）
//       → 断言：AI 按菜单结构自纠正为「数据查询」并点击成功（页面活动菜单真实翻转）
//               且固化捕获到的是真实动作调用，而非 "[ai-repaired]" 占位符。
//
// 用法: dotnet run --project src/TestModule/tools/verify-ai-repair --
//        [--config <config.json>] [--fault <错误菜单名>] [--expect <正确菜单名>] [--max-rounds 3]
// 退出码: 0=自愈成功且固化健康  1=自愈失败/断言不过  2=环境错误
// ════════════════════════════════════════════════════════════════

// ── 参数 ──
string? configPath = null;
string fault = "数据查询X";
string expect = "数据查询";
int maxRounds = 3;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--config": configPath = args[++i]; break;
        case "--fault": fault = args[++i]; break;
        case "--expect": expect = args[++i]; break;
        case "--max-rounds": maxRounds = int.Parse(args[++i]); break;
        default:
            Console.WriteLine($"未知参数: {args[i]}");
            return 2;
    }
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null
        && !File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx"))
        && !Directory.Exists(Path.Combine(dir.FullName, ".git")))
        dir = dir.Parent;
    return dir?.FullName ?? Directory.GetCurrentDirectory();
}

static string Truncate(string? text, int maxLen)
{
    if (string.IsNullOrEmpty(text)) return "(空)";
    return text.Length <= maxLen ? text : text[..maxLen] + "...";
}

static string FilterThinking(string? input) =>
    string.IsNullOrEmpty(input) ? "" : Regex.Replace(input, @"<think>[\s\S]*?</think>", "", RegexOptions.IgnoreCase).Trim();

// 与产品地址脱敏（只留 origin），避免把 SUT 完整路由打进日志
static string SafeUrl(string url)
{
    if (string.IsNullOrEmpty(url)) return "";
    return Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) : url;
}

var root = FindRepoRoot();
configPath ??= Path.Combine(root, "src", "TestStudio", "bin", "Debug",
    "net10.0-windows10.0.19041.0", "TestStudio", "config.json");
if (!File.Exists(configPath))
{
    Console.WriteLine($"配置不存在: {configPath}（用 --config 指定）");
    return 2;
}

// ── 1. 读模型配置（与 AgentFactory.CreateTestAgent 按 AiTaskType.Test 解析同源） ──
var config = JsonConvert.DeserializeObject<ConfigModel>(await File.ReadAllTextAsync(configPath))!;
if (config.AiModels.Count == 0)
{
    Console.WriteLine("config.json 未配置任何 AI 模型");
    return 2;
}
var ai = AiModelResolver.Resolve(config.AiModels, AiTaskType.Test, config.LastModelName);
if (ai == null)
{
    Console.WriteLine("未能解析到 Test 任务类型的 AI 模型");
    return 2;
}
string modelKey = config.AiModels.FirstOrDefault(kv => ReferenceEquals(kv.Value, ai)).Key ?? "(已解析)";
if (string.IsNullOrWhiteSpace(ai.ApiKey) || string.IsNullOrWhiteSpace(ai.Endpoint))
{
    Console.WriteLine($"模型 {modelKey} 缺少 ApiKey/Endpoint");
    return 2;
}
string maskedKey = ai.ApiKey.Length <= 4 ? "****" : "****" + ai.ApiKey[^4..];
Console.WriteLine($"模型: {modelKey} -> {ai.Model} @ {ai.Endpoint} (Key: {maskedKey})");

// ── 2. 提示词（execution.md，与 RunAiRepairAsync 的替换完全一致） ──
var promptPath = Path.Combine(root, "src", "Agent", "Resources", "Prompts", "execution.md");
if (!File.Exists(promptPath))
{
    Console.WriteLine($"提示词不存在: {promptPath}");
    return 2;
}
var prompt = (await File.ReadAllTextAsync(promptPath))
    .Replace("{{url}}", config.UserConfig.Url)
    .Replace("{{user}}", config.UserConfig.Username)
    .Replace("{{pass}}", config.UserConfig.Password);

// ── 3. 接活体 SUT ──
using var playwright = await Playwright.CreateAsync();
Microsoft.Playwright.IBrowser browser;
try
{
    browser = await playwright.Chromium.ConnectOverCDPAsync("http://127.0.0.1:9222");
}
catch (Exception ex)
{
    Console.WriteLine($"CDP 连接失败（请先以 9222 调试端口启动 SUT 浏览器）: {ex.Message}");
    return 2;
}
var page = browser.Contexts.SelectMany(c => c.Pages)
    .FirstOrDefault(p => !p.Url.StartsWith("extension://") && !p.Url.Contains("background"))
    ?? await browser.Contexts[0].NewPageAsync();
Console.WriteLine($"SUT: {SafeUrl(page.Url)}");

// ── 4. 登录态：未登录则跑录制脚本（登录交给 playwright 脚本，执行链不判断） ──
async Task<int> MenuCountAsync()
{
    try { return await page.Locator("li.el-menu-item").CountAsync(); }
    catch { return 0; }
}

if (await MenuCountAsync() == 0)
{
    Console.WriteLine("SUT 未登录 → 先执行录制脚本完成登录...");
    var scriptPath = Path.Combine(root, "src", "TestModule", "tools", "e2e", "recorded.cs");
    if (!File.Exists(scriptPath))
    {
        Console.WriteLine($"录制脚本不存在: {scriptPath}");
        return 2;
    }
    var pre = await new RecordedScriptRunner().RunAsync(await File.ReadAllTextAsync(scriptPath), page);
    Console.WriteLine($"录制脚本: {pre.PassedCount}/{pre.Lines.Count}" +
        (pre.FirstFailure is { } pf ? $"，首败 L{pf.LineNumber}" : "，全通"));
    if (await MenuCountAsync() == 0)
    {
        Console.WriteLine("录制脚本执行后仍未登录，无法继续");
        return 2;
    }
}
else
{
    Console.WriteLine("SUT 已登录（一级菜单已渲染）");
}

// ── 5. 铺确定性前置态：点「日志管理」，确保故障目标页面尚未打开 ──
try
{
    await page.Locator("li.el-menu-item").Filter(new() { HasText = "日志管理" }).ClickAsync();
    await page.WaitForTimeoutAsync(1500);
}
catch (Exception ex)
{
    Console.WriteLine($"铺前置态失败（点「日志管理」）: {ex.Message}");
    return 2;
}

async Task<string> ActiveMenuAsync() => await page.EvaluateAsync<string>(
    "() => [...document.querySelectorAll('li.el-menu-item')]" +
    ".filter(i => i.className.includes('is-active'))" +
    ".map(i => i.textContent.trim()).join('|')");
string before = await ActiveMenuAsync();
Console.WriteLine($"前置态活动菜单: {before}");

// ── 6. 故障注入 + Agent 组装（镜像 AgentFactory.CreateTestAgent / RunAiRepairAsync） ──
var tools = new PlaywrightTools(new StubPerf());
tools.SetPage(page);

var faultStep = new TestCaseStep
{
    StepNumber = 1,
    StepAction = $"点击一级菜单「{fault}」",
    ExpectedResult = $"成功进入{expect}功能页面",
};
var caseItem = new TestCaseItem { Id = "AI-REPAIR-01", Name = "AI自愈故障注入验证" };
caseItem.TestCaseSteps.Add(faultStep);

var provider = new TestProvider
{
    ToolHandler = tools,
    CurrentStep = faultStep,
    StepFailReason = $"点击失败：页面上未找到文本为「{fault}」的菜单项（strict mode：0 处匹配）。" +
                     "菜单名可能已变更或录入有误，请按提示词中的菜单结构纠正后重试。",
    TestCase = caseItem,
    UserName = config.UserConfig.Username,
    Password = config.UserConfig.Password,
    CurrentUrl = page.Url,
};

// token 计量：挂在 chat client 层，捕获自愈循环内每一次 LLM 调用（含工具往返）
long inTok = 0, outTok = 0;
int callN = 0;
async Task<ChatResponse> CaptureUsage(
    IEnumerable<ChatMessage> messages, ChatOptions? options, IChatClient inner, CancellationToken ct)
{
    var r = await inner.GetResponseAsync(messages, options, ct);
    if (r.Usage is { } u)
    {
        Interlocked.Add(ref inTok, u.InputTokenCount ?? 0);
        Interlocked.Add(ref outTok, u.OutputTokenCount ?? 0);
        int n = Interlocked.Increment(ref callN);
        int msgs = messages.Count();
        Console.WriteLine($"  [token #{n}] 输入 {u.InputTokenCount ?? 0} / 输出 {u.OutputTokenCount ?? 0}"
            + (u.CachedInputTokenCount is { } c && c > 0 ? $" / 缓存命中 {c}" : "")
            + $" | 消息数 {msgs}");
    }
    return r;
}

async IAsyncEnumerable<ChatResponseUpdate> CaptureUsageStreaming(
    IEnumerable<ChatMessage> messages, ChatOptions? options, IChatClient inner,
    [EnumeratorCancellation] CancellationToken ct)
{
    await foreach (var u in inner.GetStreamingResponseAsync(messages, options, ct))
        yield return u;
}

var chatClient = new OpenAIClient(
        new ApiKeyCredential(ai.ApiKey),
        new OpenAIClientOptions { Endpoint = new Uri(ai.Endpoint), NetworkTimeout = TimeSpan.FromMinutes(2) })
    .GetChatClient(ai.Model)
    .AsIChatClient()
    .AsBuilder()
    .Use(CaptureUsage, CaptureUsageStreaming)   // 本 harness 的 token 计量（成对委托，MEAI 要求）
    .Use(AgentMiddlewares.UsageMiddleware, AgentMiddlewares.UsageStreamingMiddleware)
    .Use(AgentMiddlewares.ChatClientMiddleware, AgentMiddlewares.ChatClientStreamingMiddleware)
    .Build();

// 与 CreateTestAgent 的差异：无 KnowledgeSkillContextProvider（需 StorageService/工作区，
// 只注入知识技能上下文，不影响菜单修复能力）；Bridge=null（无指挥官调度）。
// 工具集与 CreateTestAgent 同一策略：ToolSetPolicy.Select（核心集+按步骤条件追加）。
var agent = chatClient
    .AsAIAgent(new ChatClientAgentOptions
    {
        Name = "TestAgent",
        ChatOptions = new ChatOptions
        {
            Instructions = prompt,
            Tools = [.. ToolSetPolicy.Select(DynamicToolProvider.GetPlaywrightFunctions(tools).ToList(), provider.CurrentStep)],
        },
        AIContextProviders = [provider],
        ChatHistoryProvider = new InMemoryChatHistoryProvider(),
    })
    .AsBuilder()
    .Use(AgentMiddlewares.ToolCallMiddleware)   // 固化捕获钩子所在层
    .Build();

// 诊断（VERIFY_AI_REPAIR_DIAG=1）：打印 instructions/工具 schema 的序列化体积，定位 token 大头
if (Environment.GetEnvironmentVariable("VERIFY_AI_REPAIR_DIAG") == "1")
{
    var allFns = DynamicToolProvider.GetPlaywrightFunctions(tools).ToList();
    var pickedFns = ToolSetPolicy.Select(allFns, provider.CurrentStep).ToList();
    long SchemaChars(IEnumerable<AIFunction> fns) => fns.Sum(f =>
        (f.Name?.Length ?? 0) + (f.Description?.Length ?? 0) + f.JsonSchema.ToString().Length);
    long fullChars = SchemaChars(allFns), pickedChars = SchemaChars(pickedFns);
    Console.WriteLine($"[DIAG] 全量 {allFns.Count} 工具 schema {fullChars} 字符（粗估 {fullChars / 2} tok）"
        + $" → 裁剪后 {pickedFns.Count} 工具 {pickedChars} 字符（粗估 {pickedChars / 2} tok）"
        + $"，省 {(fullChars - pickedChars) / 2} tok/次"
        + $" | instructions {prompt.Length} 字符（粗估 {prompt.Length / 2} tok）");
    Console.WriteLine($"[DIAG] 裁剪后工具: {string.Join(", ", pickedFns.Select(f => f.Name))}");
}

var session = await agent.CreateSessionAsync();

// ── 7. 自愈循环（逐字复刻 RunAiRepairAsync 的多轮推进逻辑） ──
Console.WriteLine($"\n── AI 自愈开始（注入故障：点击「{fault}」，期望纠正为「{expect}」，最多 {maxRounds} 轮）──");
using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
AgentMiddlewares.BeginRepairCapture();
string lastReply = "";
AgentVerdict verdict = new(VerdictKind.InProgress);
bool finished = false;
try
{
    for (int round = 1; round <= maxRounds && !finished; round++)
    {
        // RefreshPageContext 等价：每轮刷新 URL/框架状态，避免拿过期上下文重复错策略
        provider.CurrentUrl = page.Url;
        provider.IsInIframe = tools.IsInIframe;

        string p = round == 1
            ? "请根据上下文执行当前测试步骤。"
            : $"请继续执行。上一轮你的回复是：「{Truncate(lastReply, 500)}」。" +
              "如未真正完成，请更换定位策略后重试；完成回复 [FINISH]，无法完成回复 [BLOCKED]: <原因>。";

        AgentResponse resp;
        try
        {
            resp = await agent.RunAsync(p, session, cancellationToken: cts.Token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            verdict = new AgentVerdict(VerdictKind.ApiError, ex.Message);
            break;
        }

        foreach (var m in resp.Messages)
            foreach (var c in m.Contents)
            {
                if (c is FunctionCallContent fc)
                {
                    var argText = fc.Arguments is { } fa
                        ? string.Join(", ", fa.Select(a => $"{a.Key}={a.Value}"))
                        : "";
                    Console.WriteLine($"  [R{round} 工具调用] {fc.Name}({Truncate(argText, 150)})");
                }
                else if (c is FunctionResultContent fr)
                {
                    Console.WriteLine($"  [R{round} 工具结果] {Truncate(fr.Result?.ToString(), 200)}");
                }
            }

        lastReply = FilterThinking(resp.Text);
        Console.WriteLine($"  [R{round} AI 回复] {Truncate(lastReply, 300)}");
        verdict = ParseVerdict(lastReply);

        if (verdict.Kind == VerdictKind.Finish) finished = true;
        else if (verdict.Kind is VerdictKind.Blocked or VerdictKind.ApiError) break;
    }
}
finally
{
    AgentMiddlewares.EndRepairCapture();
}

// ── 8. 断言 ──
string after;
try
{
    after = await ActiveMenuAsync();
}
catch (Exception ex)
{
    Console.WriteLine($"\n[SUT 页面已关闭] 收尾读取活动菜单失败: {ex.Message}");
    Console.WriteLine("（CDP 目标消失——SUT 浏览器被关闭或崩溃；请重开调试浏览器后重跑）");
    return 2;
}
bool captured = AgentMiddlewares.TryTakeCapturedActionCall(out var capName, out var capArgs);

Console.WriteLine("\n── 验证结果 ──");
Console.WriteLine($"自愈结论      : {(finished ? "[FINISH] 步骤完成" : $"[{verdict.Kind}] {Truncate(verdict.Reason, 200)}")}");
Console.WriteLine($"修复前活动菜单: {before}");
Console.WriteLine($"修复后活动菜单: {after}");
Console.WriteLine($"Token 消耗    : 输入 {inTok} / 输出 {outTok} / 合计 {inTok + outTok}（{maxRounds} 轮内全部 LLM 调用累计）");
Console.WriteLine(captured
    ? $"固化捕获      : {capName}  args={Truncate(capArgs, 200)}"
    : "固化捕获      : (无动作类工具调用——修复未产生可固化路径)");

bool menuFixed = after.Contains(expect, StringComparison.OrdinalIgnoreCase)
              && !after.Contains(fault, StringComparison.OrdinalIgnoreCase);
bool captureHealthy = captured && !capName.Contains("ai-repaired") && !capArgs.Contains("ai-repaired");

bool pass = finished && menuFixed && captureHealthy;
Console.WriteLine();
Console.WriteLine($"  自愈完成(FINISH)          : {(finished ? "✓" : "✗")}");
Console.WriteLine($"  页面真实翻转到「{expect}」  : {(menuFixed ? "✓" : "✗")}");
Console.WriteLine($"  固化捕获为真实动作调用     : {(captureHealthy ? "✓" : "✗")}");
Console.WriteLine($"\n结论: {(pass ? "AI 自愈验证通过——故障步骤被真实修复，固化路径为真实调用" : "AI 自愈验证未通过")}");
return pass ? 0 : 1;

// ── 判定逻辑（从 TestRunViewModel 逐字复刻，保证与产品同一把尺） ──
AgentVerdict ParseVerdict(string text)
{
    if (string.IsNullOrWhiteSpace(text))
        return new(VerdictKind.Thinking);

    if (IsFinishSignal(text))
        return new(VerdictKind.Finish);

    if (text.Contains("[BLOCKED]"))
    {
        string reason = text.Split("[BLOCKED]:").LastOrDefault()?.Trim()
                        ?? text.Replace("[BLOCKED]", "").Trim();
        return new(VerdictKind.Blocked, reason);
    }

    if (text.StartsWith("[API_ERROR]") || text.StartsWith("[AI_ERROR]"))
        return new(VerdictKind.ApiError, text);

    return new(VerdictKind.InProgress);
}

bool IsFinishSignal(string? content)
{
    if (string.IsNullOrWhiteSpace(content)) return false;

    if (content.StartsWith("✗") || content.StartsWith("Error") ||
        content.StartsWith("错误") || (content.Contains("失败") && !content.Contains("FINISH")))
        return false;

    if (content.StartsWith("✓")) return true;

    foreach (Match m in Regex.Matches(content, @"\[(.*?)\]"))
    {
        string group = m.Groups[1].Value;
        if (Regex.IsMatch(group, @"未.{0,2}(完成|成功|finish|success)", RegexOptions.IgnoreCase))
            continue;
        if (Regex.IsMatch(group, @"(finish|success|完成|成功)", RegexOptions.IgnoreCase))
            return true;
    }

    foreach (var rawLine in content.Split('\n'))
    {
        var line = rawLine.Trim();
        if (line.Length == 0) continue;
        if (Regex.IsMatch(line, @"未收到|尚未|没有|还未|等待|除非|并未|未能", RegexOptions.IgnoreCase))
            continue;
        if (Regex.IsMatch(line, @"^(FINISH|SUCCESS)\b", RegexOptions.IgnoreCase))
            return true;
        if (Regex.IsMatch(line, @"^[\s\-*#>]*(FINISH|SUCCESS)[\s*。.!！]*$", RegexOptions.IgnoreCase))
            return true;
    }

    string cleanContent = content.Trim().ToLower();
    if (cleanContent == "完成" || cleanContent == "成功" || cleanContent == "已完成")
        return true;

    return false;
}

enum VerdictKind { Finish, Blocked, ApiError, Thinking, InProgress }

record AgentVerdict(VerdictKind Kind, string Reason = "");
