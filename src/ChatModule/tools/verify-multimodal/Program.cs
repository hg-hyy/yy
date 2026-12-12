// ─────────────────────────────────────────────────────────────────────────────
// verify-multimodal —— 「chat 发图片」端到端探针 + 真实请求体取证
//
// 背景（2026-10-21 用户三连报障）：
//   ① 截图发送后消息中看不到；
//   ② 只有图片无法发送；
//   ③ AI 已经识别图片，但随后报 Service request failed. Status: 400。
// ①② 已从代码定位并修复（见本次提交），③ 需要**真实请求体**才能定位——
//    静态读代码、用 python 手工拼 payload 都复现不出来（图片在末轮 / 在历史里 /
//    带 tools / 带工具回合，逐一实测都通）。
//
// 所以这里做一件比断言更有用的事：**把产品真实的 HTTP 请求原样抓下来**。
//   1. 起一个本地 HttpListener（127.0.0.1:5591），把每个 POST /v1/chat/completions
//      的 body 原样落盘，再原样转发到配置里的真实端点（Authorization 透传），
//      状态码与响应体也回传；
//   2. 用**产品同一套参数**（AgentFactoryTools.GetBuiltinTools() 白名单过滤 +
//      run_shell + MaxOutputTokens=8192 + UseToolApproval）重建 Agent；
//   3. 以「文本 + 图片」的 ChatMessage 走 RunStreamingAsync —— 模型一旦调工具，
//      FunctionInvokingChatClient 会在**同一个枚举里**发起第二轮请求，
//      两轮 body 全被抓到；
//   4. 逐个 body 分析：图片 data URI 出现在第几条 message、是不是最后一条。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Services;
using System.Net;
using System.Net.Http;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.ClientModel;
using Agent.Middlewares;
using Agent.Services;
using Agent.Tools;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using Shared.Extensions;
using MEAI = Microsoft.Extensions.AI;

int pass = 0, fail = 0;
void Check(string name, bool ok, string? detail = null)
{
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}{(ok || detail == null ? "" : $"  [{detail}]")}");
    if (ok) pass++; else fail++;
}

string repoRoot;
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !File.Exists(Path.Combine(d.FullName, "TestStudio.slnx"))) d = d.Parent;
    if (d == null) { Console.WriteLine("FAIL  找不到仓库根"); return 1; }
    repoRoot = d.FullName;
}

// ── 1. 读产品真实模型配置（不打印任何密钥）──────────────────────────────────
string endpoint = "", apiKey = "", model = "";
{
    var cfgPath = Path.Combine(repoRoot, "src", "TestStudio", "bin", "Debug",
        "net10.0-windows10.0.19041.0", "TestStudio", "config.json");
    if (!File.Exists(cfgPath)) { Console.WriteLine($"FAIL  找不到 {cfgPath}"); return 1; }

    using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
    var models = doc.RootElement.GetProperty("aiModels");
    foreach (var m in models.EnumerateObject())
    {
        if (m.Value.GetProperty("isActive").GetBoolean())
        {
            endpoint = m.Value.GetProperty("endpoint").GetString() ?? "";
            apiKey = m.Value.GetProperty("apiKey").GetString() ?? "";
            model = m.Value.GetProperty("model").GetString() ?? "";
            Console.WriteLine($"  模型配置 [{m.Name}] model={model} endpoint={endpoint} keyLength={apiKey.Length}");
            break;
        }
    }
    if (endpoint.Length == 0) { Console.WriteLine("FAIL  没有激活模型"); return 1; }
}

// ── 2. 本地抓包转发代理 ─────────────────────────────────────────────────────
var captureDir = Path.Combine(Path.Combine(repoRoot, "tmp-multimodal-capture"));
Directory.CreateDirectory(captureDir);
var realUri = new Uri(endpoint.TrimEnd('/') + "/chat/completions");
var captured = new List<(int Seq, int Status, long Len, string Path)>();
var captureLock = new object();
int seq = 0;

var listener = new HttpListener();
listener.Prefixes.Add("http://127.0.0.1:5591/");
listener.Start();
var acceptLoop = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        HttpListenerContext ctx;
        try { ctx = await listener.GetContextAsync(); }
        catch { break; }

        _ = Task.Run(async () =>
        {
            int mySeq;
            using (var ms = new MemoryStream())
            {
                await ctx.Request.InputStream.CopyToAsync(ms);
                var body = ms.ToArray();
                lock (captureLock) { mySeq = ++seq; }
                var file = Path.Combine(captureDir, $"{mySeq:00}.bin");
                File.WriteAllBytes(file, body);
                await File.WriteAllTextAsync(Path.Combine(captureDir, $"{mySeq:00}.headers.txt"),
                    $"POST {ctx.Request.RawUrl} HTTP/{ctx.Request.ProtocolVersion}\n" +
                    $"authorization: {ctx.Request.Headers["Authorization"]?.Length ?? 0} chars\n" +
                    $"content-type: {ctx.Request.ContentType}\nbody-bytes: {body.Length}\n");

                // 转发到真实端点
                int status;
                try
                {
                    using var fwd = new HttpClient();
                    var req = new HttpRequestMessage(HttpMethod.Post, realUri)
                    {
                        Content = new ByteArrayContent(body)
                    };
                    req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                    req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
                    using var resp = await fwd.SendAsync(req);
                    var respBytes = await resp.Content.ReadAsByteArrayAsync();
                    status = (int)resp.StatusCode;
                    ctx.Response.StatusCode = status;
                    ctx.Response.ContentType = resp.Content.Headers.ContentType?.ToString() ?? "application/json";
                    ctx.Response.ContentLength64 = respBytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(respBytes);
                }
                catch (Exception ex)
                {
                    status = -1;
                    var msg = Encoding.UTF8.GetBytes($"{{\"probe\":\"forward failed: {ex.Message}\"}}");
                    ctx.Response.StatusCode = 502;
                    ctx.Response.ContentLength64 = msg.Length;
                    await ctx.Response.OutputStream.WriteAsync(msg);
                }
                await ctx.Response.OutputStream.FlushAsync();
                lock (captureLock) captured.Add((mySeq, status, body.Length, file));
            }
        });
    }
});
Console.WriteLine($"  抓包代理已启动 http://127.0.0.1:5591/ → {realUri}");

// ── 3. 用产品同一套参数重建 Agent ───────────────────────────────────────────
var allTools = AgentFactoryTools.GetBuiltinTools();
// 产品 filterTools 真源：Toolconfig.json 的 lastEnabledTools ∪ coreTools
var toolCfg = Path.Combine(repoRoot, "src", "TestStudio", "bin", "Debug",
    "net10.0-windows10.0.19041.0", "TestStudio", "Toolconfig.json");
var enabled = new List<string>();
if (File.Exists(toolCfg))
{
    using var doc = JsonDocument.Parse(File.ReadAllText(toolCfg));
    if (doc.RootElement.TryGetProperty("lastEnabledTools", out var le))
        foreach (var t in le.EnumerateArray()) enabled.Add(t.GetString()!);
}
enabled.AddRange(new[] { "GetActiveToolsList", "ReadFile", "CreateFile", "ListDirectory", "RunScript", "RunShellCommand" });
var whitelist = enabled.Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
var filtered = allTools.Where(t => whitelist.Contains(t.Name)).ToList();
Console.WriteLine($"  工具白名单 {whitelist.Count} 个 → 实际装入 {filtered.Count} 个: {string.Join(", ", filtered.Select(t => t.Name))}");

// 用产品里第一张截图作为素材
var imgDir = Path.Combine(repoRoot, "src", "TestStudio", "bin", "Debug",
    "net10.0-windows10.0.19041.0", "TestStudio", "PastedImages");
var png = Directory.Exists(imgDir)
    ? Directory.GetFiles(imgDir, "*.png").OrderByDescending(File.GetLastWriteTime).FirstOrDefault()
    : null;
if (png == null) { Console.WriteLine($"FAIL  {imgDir} 下没有截图素材"); return 1; }
Console.WriteLine($"  图片素材: {Path.GetFileName(png)} ({new FileInfo(png).Length} bytes)");

var proxyClient = new OpenAIClient(new ApiKeyCredential("probe"),
        new OpenAIClientOptions { Endpoint = new Uri("http://127.0.0.1:5591/v1") })
    .GetChatClient(model).AsIChatClient();

var agent = proxyClient
    .AsAIAgent(new ChatClientAgentOptions
    {
        Name = "MultimodalProbe",
        ChatOptions = new ChatOptions
        {
            Instructions = "你是拥有15年自动化测试经验的高级测试专家，请根据提供的上下文和 SOP 执行任务。",
            Tools = [.. filtered],
            MaxOutputTokens = 8192,
        },
    })
    .AsBuilder()
    .Use(AgentMiddlewares.LogMiddleware, AgentMiddlewares.LogStreamingMiddleware)
    .UseToolApproval(new ToolApprovalAgentOptions())
    .Build();

// ── 4. 真跑「文本 + 图片」：直接调产品的 AgentService.SendStreamingAsync ────
string userText = "这段代码什么意思？";
var sb = new StringBuilder();
try
{
    await new AgentService(agent, new ProbeLogService()).SendStreamingAsync(
        userText, c => sb.Append(c), ToolApprovalMode.Auto, CancellationToken.None, null,
        new[] { png });
}
catch (Exception ex)
{
    Console.WriteLine($"  ⚠ 运行抛出：{ex}");
}

await Task.Delay(400); // 等抓包 flush

Console.WriteLine();
Console.WriteLine("── 抓到的请求 ──");
foreach (var (s, status, len, path) in captured.OrderBy(c => c.Seq))
    Console.WriteLine($"  #{s:00} status={status} bodyBytes={len} → {Path.GetFileName(path)}");

// ── 5. 分析每个请求体：图片出现在第几条、是否最后一条 ──────────────────────
Console.WriteLine();
Console.WriteLine("── 图片位置分析（OpenAI /chat/completions）──");
foreach (var (s, status, len, path) in captured.OrderBy(c => c.Seq))
{
    var json = File.ReadAllText(path);
    using var doc = JsonDocument.Parse(json);
    var msgs = doc.RootElement.GetProperty("messages");
    int idx = 0, lastIdx = msgs.GetArrayLength() - 1;
    var lines = new List<string>();
    foreach (var m in msgs.EnumerateArray())
    {
        var role = m.GetProperty("role").GetString();
        var content = m.GetProperty("content");
        var kinds = new List<string>();
        bool hasImage = false;
        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                var ty = item.GetProperty("type").GetString();
                kinds.Add(ty!);
                if (ty == "image_url") hasImage = true;
            }
        }
        else
        {
            kinds.Add("string");
        }
        var extra = m.TryGetProperty("tool_calls", out var tc) ? $"+tool_calls({tc.GetArrayLength()})" : "";
        if (m.TryGetProperty("tool_call_id", out _)) extra += "+toolCallId";
        if (m.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
            extra += $"+reasoning({rc.GetString()?.Length ?? 0}chars)";
        if (hasImage) extra += "  <<<<< IMAGE";
        lines.Add($"      [{idx}] {role} [{string.Join(",", kinds)}] {extra}");
        idx++;
    }
    Console.WriteLine($"  #{s:00} status={status} messages={lastIdx + 1}{((msgs.GetArrayLength() > 0) ? "" : "")}");
    foreach (var l in lines) Console.WriteLine(l);
}

// ── 6. 回放：把抓到的请求体原样再打一次真实端点，标出 400 ───────────────────
if (captured.Count > 0)
{
    Console.WriteLine();
    Console.WriteLine("── 原样回放到真实端点 ──");
    foreach (var (s, _, _, path) in captured.OrderBy(c => c.Seq))
    {
        var body = File.ReadAllBytes(path);
        try
        {
            using var fwd = new HttpClient();
            var req = new HttpRequestMessage(HttpMethod.Post, realUri) { Content = new ByteArrayContent(body) };
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
            using var resp = await fwd.SendAsync(req);
            var txt = await resp.Content.ReadAsStringAsync();
            var code = (int)resp.StatusCode;
            Console.WriteLine($"  #{s:00} → HTTP {code} {(code == 200 ? "OK" : txt.Length > 300 ? txt[..300] : txt)}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  #{s:00} → EXC {ex.Message}");
        }
    }
}

listener.Stop();
Console.WriteLine();
Console.WriteLine($"========== 汇总: {pass} PASS / {fail} FAIL ==========");
Console.WriteLine($"抓包目录: {captureDir}");
return 0;

/// <summary>ILogService 打桩：把产品日志回显到控制台（便于看见 Auto-Approved / 异常）。</summary>
internal sealed class ProbeLogService : ILogService
{
    public System.Collections.ObjectModel.ObservableCollection<LogModel> Logs { get; } = new();
    public System.Collections.ObjectModel.ObservableCollection<LogModel> Issues { get; } = new();
    public bool IsDevelopmentMode => true;
    public int ErrorCount { get; private set; }
    public int WarningCount { get; private set; }
    public int InfoCount { get; private set; }

    public void AddLog(string step, string message, string type = "info", LogSource source = LogSource.System,
        string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0)
    {
        if (type is "error" or "warning") Console.WriteLine($"    [{step}] {message}");
        if (type == "error") ErrorCount++;
        else if (type == "warning") WarningCount++;
        else InfoCount++;
    }

    public LogModel AddProgressLog(string step, string message) => new() { StepName = step, Message = message };
    public void Clear() { }
    public void SaveLogsToFile(IEnumerable<LogModel> logsToSave, string filePath) { }
}
