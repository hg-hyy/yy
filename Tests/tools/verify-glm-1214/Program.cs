// ============================================================
// verify-glm-1214 —— 复现并定位 TestStudio 产品 AI 链路的
//   GLM 400 "code 1214 messages 参数非法" 根因
//
// 背景（2026-10-23/24 用户两次报障）：
//   产品内 AI 报 "服务异常: HTTP 400 — {"error":{"code":"1214","message":"messages 参数非法"}}"。
//   第二次实录：AI 读完 skill 文档后，在多轮工具循环中途（读工作记忆时）撞上。
//   激活模型 = GLM-5.3 @ open.bigmodel.cn/api/coding/paas/v4（config.json）。
//
// 已实证的 GLM 端点行为（curl 直打，本机 key）：
//   · 纯文本 content                              → 200
//   · list content（text+image_url，多模态形态）   → 400 code 1210
//   · 无 user 角色消息（[system] / [system,assistant]）→ 400 code 1214 ← 用户报错原文
//
// 本程序做**框架级复现**：不起真实浏览器/不打真实 GLM，用本地 HttpListener
// 冒充 GLM 端点，让产品的真实管线（OpenAIClient → AsIChatClient →
// PipelineCompactionStrategy 四策略，参数与 AgentFactory.cs 430-436 逐字一致）
// 跑真实工具循环，抓取框架实际发出的 HTTP 请求体，直接回答：
//   Q1 多轮工具循环中 compaction 总结器是否发出**无 user 角色**的请求（= 1214 根因）？
//   Q2 带图片的 user 消息序列化是不是 list content（GLM 拒收形态）？
//   Q3 正常首轮（无触发）发出的 messages 长什么样（对照组）？
//
//   ★ 场景 C（2026-10-24 新增，对应用户第二次实录）：
//     短 user 消息 + 工具循环 12 轮（每轮结果 ~2500 字符，模拟读 SKILL.md/references）。
//     compaction 保留「最近组」时 user 组大概率在保留区内，被总结的旧跨度全是
//     assistant(tool_calls)+tool 组 ⇒ 总结器请求 [system(prompt), assistant, tool...]
//     **没有 user 角色** ⇒ GLM 400/1214。
//
// 退出码：0 = 复现完成且定位明确；1 = 断言失败。
// ============================================================
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using OpenAI;

// ---------- 1. 本地假 GLM 端点：记录请求体 + 脚本化响应 ----------
var captured = new List<(string Path, string Body)>();
int toolRoundsServed = 0;                 // 已服务的工具调用轮数
const int ToolLoopRounds = 12;            // 工具循环轮数（之后返回文本结束）
var listener = new HttpListener();
listener.Prefixes.Add("http://127.0.0.1:5599/v1/");
listener.Start();
var acceptLoop = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        HttpListenerContext ctx;
        try { ctx = await listener.GetContextAsync(); }
        catch { return; }
        string body;
        using (var sr = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
            body = await sr.ReadToEndAsync();
        lock (captured) captured.Add((ctx.Request.Url?.AbsolutePath ?? "?", body));

        // 判断是否为总结器请求（system 含 summarizer 提示词）
        bool isSummarizer = body.Contains("summarizer", StringComparison.OrdinalIgnoreCase);
        string resp;
        if (isSummarizer)
        {
            // 总结器：返回固定摘要文本（不驱动工具）
            resp = """
            {"id":"fake","object":"chat.completion","created":1,"model":"glm-5.3",
             "choices":[{"index":0,"finish_reason":"stop",
               "message":{"role":"assistant","content":"【摘要】前几轮读取了技能文档与符号真源。","reasoning_content":""}}],
             "usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
            """;
        }
        else
        {
            // 主对话：数历史里已有多少条 tool 结果，未满轮数就继续调工具
            int toolResults = 0;
            using (var doc = JsonDocument.Parse(body))
            {
                foreach (var m in doc.RootElement.GetProperty("messages").EnumerateArray())
                    if (m.GetProperty("role").GetString() == "tool") toolResults++;
            }
            if (toolResults < ToolLoopRounds)
            {
                Interlocked.Increment(ref toolRoundsServed);
                resp = """
                {"id":"fake","object":"chat.completion","created":1,"model":"glm-5.3",
                 "choices":[{"index":0,"finish_reason":"tool_calls",
                   "message":{"role":"assistant","content":"","reasoning_content":"","tool_calls":[{"id":"c1","type":"function","function":{"name":"read_doc","arguments":"{\"doc\":\"SKILL.md\"}"}}]}}],
                 "usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
                """;
            }
            else
            {
                resp = """
                {"id":"fake","object":"chat.completion","created":1,"model":"glm-5.3",
                 "choices":[{"index":0,"finish_reason":"stop",
                   "message":{"role":"assistant","content":"文档已读完，可以开始生成。","reasoning_content":""}}],
                 "usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
                """;
            }
        }
        var buf = Encoding.UTF8.GetBytes(resp);
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength64 = buf.Length;
        await ctx.Response.OutputStream.WriteAsync(buf);
        ctx.Response.OutputStream.Close();
    }
});

// ---------- 2. 复刻产品管线（AgentFactory.cs 404-454 / 427-436 + GLM 兼容中间件） ----------
// 修复验证：summarizerChatClient 经产品 GlmCompatibilityMiddleware.Wrap 包装（与 AgentFactory 接线一致）。
// 第一遍不包装（复现 1214）→ 第二遍包装（验证修复）由命令行参数 --fix 切换。
bool withFix = args.Contains("--fix");

var client = new OpenAIClient(
    new System.ClientModel.ApiKeyCredential("fake-key-not-used"),
    new OpenAIClientOptions { Endpoint = new Uri("http://127.0.0.1:5599/v1"), NetworkTimeout = Timeout.InfiniteTimeSpan });

IChatClient BuildClient() => withFix
    ? Agent.Middlewares.GlmCompatibilityMiddleware.Wrap(
        client.GetChatClient("glm-5.3").AsIChatClient())
    : client.GetChatClient("glm-5.3").AsIChatClient();

IChatClient summarizerChatClient = BuildClient()
    .AsBuilder().Build();

var compactionPipeline = new PipelineCompactionStrategy(
    new ToolResultCompactionStrategy(CompactionTriggers.MessagesExceed(7)),
    new SummarizationCompactionStrategy(summarizerChatClient, CompactionTriggers.TokensExceed(0x4000)),
    new SlidingWindowCompactionStrategy(CompactionTriggers.TurnsExceed(10)),
    new TruncationCompactionStrategy(CompactionTriggers.TokensExceed(0x8000)));

var chatClient = BuildClient()
    .AsBuilder()
    .UseAIContextProviders(new CompactionProvider(compactionPipeline))
    .Build();

// ---------- 3. 场景 C：短 user + 工具循环（对应用户实录几何） ----------
var agentOptions = new ChatClientAgentOptions
{
    Name = "glm-1214-probe",
    ChatOptions = new ChatOptions
    {
        Instructions = "你是拥有15年自动化测试经验的高级测试专家，请根据提供的上下文和 SOP 执行任务。",
        MaxOutputTokens = 8192,
        Tools =
        [
            // 假 read_doc：每轮返回 ~2500 字符（模拟读 SKILL.md / references / 符号真源）
            AIFunctionFactory.Create((string doc) =>
                $"【{doc}】" + string.Concat(Enumerable.Range(0, 700).Select(i => $"第{i}行：符号端口坐标与版面纪律内容，含中文与标点。")),
                "read_doc", "读取技能文档"),
        ],
    },
    ChatHistoryProvider = new InMemoryChatHistoryProvider(),
};

var agent = chatClient.AsAIAgent(agentOptions);
var session = await agent.CreateSessionAsync();

// 短 user 消息（实录原话风格）——user 组会被 compaction 留在「最近保留组」
var rC = await agent.RunAsync("帮我生成电机正反转电气原理图，带自锁互锁和指示灯。", session);
Console.WriteLine($"场景 C 完成：{rC.Text?[..Math.Min(40, rC.Text?.Length ?? 0)]}…（工具轮次 {toolRoundsServed}）");

// ---------- 4. 场景 B：多模态 user 消息（复刻 AgentService.BuildUserMessage） ----------
byte[] tinyJpeg = Convert.FromBase64String(
    "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AfwD/2Q==");
var multimodal = new ChatMessage(ChatRole.User, new List<AIContent>
{
    new TextContent("这张图里是什么错误？"),
    new DataContent(tinyJpeg, "image/jpeg"),
});
var rB = await agent.RunAsync(multimodal, session);

// ---------- 5. 分析 ----------
listener.Stop();
await acceptLoop;

int pass = 0, fail = 0;
void Ok(string name, bool cond, string extra = "")
{
    if (cond) { pass++; Console.WriteLine($"PASS  {name}{(extra.Length > 0 ? "   [" + extra + "]" : "")}"); }
    else { fail++; Console.WriteLine($"FAIL  {name}{(extra.Length > 0 ? "   [" + extra + "]" : "")}"); }
}

Console.WriteLine($"\n共捕获 {captured.Count} 个请求体：\n");
var dumpDir = Path.Combine(Path.GetTempPath(), "glm-1214-dumps");
Directory.CreateDirectory(dumpDir);
int dumpIdx = 0;
var noUserSummarizer = new List<string>();
foreach (var (path, body) in captured)
{
    File.WriteAllText(Path.Combine(dumpDir, $"req{dumpIdx++:00}.json"), body);
    using var doc = JsonDocument.Parse(body);
    var msgs = doc.RootElement.GetProperty("messages");
    var roles = new List<string>();
    bool hasUser = false, isSummarizer = false;
    foreach (var m in msgs.EnumerateArray())
    {
        var role = m.GetProperty("role").GetString() ?? "?";
        var kind = m.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array ? "list" : "text";
        roles.Add($"{role}:{kind}");
        if (role == "user") hasUser = true;
        if (role == "system" && m.TryGetProperty("content", out var sc) && sc.ValueKind == JsonValueKind.String
            && sc.GetString()!.Contains("summarizer", StringComparison.OrdinalIgnoreCase)) isSummarizer = true;
    }
    var tag = isSummarizer ? "  ← 总结器请求" : "";
    Console.WriteLine($"  #{dumpIdx - 1:D2} messages[{msgs.GetArrayLength()}] = [{string.Join(", ", roles)}]{tag}");
    if (isSummarizer && !hasUser)
        noUserSummarizer.Add($"[{string.Join(",", roles)}]");
}
Console.WriteLine($"完整请求体已 dump 到 {dumpDir}");

Console.WriteLine();
// Q1：GLM 1214 判据 = messages 中没有 user 角色消息（curl 实证）。
// 无 --fix：期望复现（>0 个无 user 总结器请求）；带 --fix：期望修复生效（=0，中间件注入合成 user）。
foreach (var s in noUserSummarizer) Console.WriteLine($"  ⚠ 无 user 的总结器请求：{s}");
Console.WriteLine($"模式：{(withFix ? "带 GlmCompatibilityMiddleware 修复" : "未修复（复现形态）")}");
Ok(withFix
    ? "Q1 修复验证：中间件生效，无 user 请求数为 0（合成 user 已注入）"
    : "Q1 复现：工具循环中 compaction 总结器发出无 user 角色的请求（= GLM 400/1214 根因）",
   withFix ? noUserSummarizer.Count == 0 : noUserSummarizer.Count > 0,
   $"{noUserSummarizer.Count} 个");

// Q2：多模态 list content
bool hasListContent = captured.Any(c =>
{
    try
    {
        using var doc = JsonDocument.Parse(c.Body);
        foreach (var m in doc.RootElement.GetProperty("messages").EnumerateArray())
            if (m.TryGetProperty("content", out var ct) && ct.ValueKind == JsonValueKind.Array) return true;
    }
    catch { }
    return false;
});
// Q2：多模态 list content。
// 无 --fix：期望捕获到 list（复现 1210 隐患）；带 --fix：期望 list 已被展平（修复生效）。
Ok(withFix
    ? "Q2 修复验证：中间件生效，多模态 list content 已展平为纯文本（无 list 残留）"
    : "Q2 复现：存在 list 型 content 请求（= GLM 1210 根因，多模态）",
   withFix ? !hasListContent : hasListContent);

Console.WriteLine($"\n══════ 合计：{pass} PASS / {fail} FAIL ══════");
Console.WriteLine(noUserSummarizer.Count > 0
    ? "结论①（1214 根因实锤）：工具循环中 compaction 把旧 assistant/tool 组交给总结器时，\n" +
      "  user 组在「最近保留组」里不在被总结跨度内 ⇒ 总结器请求无 user 角色 ⇒ GLM 400/1214。\n" +
      "  修复方向：总结器客户端前加 GLM 兼容中间件——无 user 时注入合成 user 消息。"
    : "结论①：本次未复现无 user 总结器请求（几何不同）。");
Console.WriteLine(hasListContent
    ? "结论②：多模态图片消息以 list content 发送 → GLM coding 端点 400/1210。"
    : "结论②：本次未捕获 list content。");
return fail == 0 ? 0 : 1;
