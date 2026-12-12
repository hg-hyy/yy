// verify-mcp-timeout —— MCP 启动超时 / 初始化总预算 / 孤儿进程清理 验证
//
// 背景（2026-10-16「启动期无限重建 Agent 刷屏」事故）：
//   npx 冷下载（@playwright/mcp@latest 等首次可拖数分钟）与不可达 SSE 服务器
//   （TCP 挂起数十秒）串行阻塞 McpService.InitializeAsync → AgentFactory
//   迟迟不就绪（实测约 8 分钟）→ 用户已开跑测试，ChatPanel 却在每条
//   AgentToolsChangedEvent 上打「正在重建 Agent...」（就绪前只打日志不重建），
//   观感即无限重建循环。
//
// 本 harness 用「ping 127.0.0.1 -n 200」（约 199s 无响应）模拟挂起的 MCP 服务器：
//   T1 单服务器启动超时：StartServerAsync 应在 StartupTimeoutSeconds 内抛 TimeoutException；
//   T2 初始化总预算：InitializeAsync 整体有界，且 IsInitialized 必须为 true（工厂不就绪才是事故核心）；
//   T3 孤儿进程：超时后 ping 子进程应被释放（不残留）。

using System.Diagnostics;
using System.Text.Json;
using Agent.Services;
using Core.Enums;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Core.Models;
using Newtonsoft.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;
using Prism.Events;
using Shared.Services;
using Core.Services;
using Tools.Services;

// ── 0. 最小 AppDataRoot（BaseDirectory/TestStudio，与产品一致） ──
string appData = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestStudio");
Directory.CreateDirectory(appData);
File.WriteAllText(Path.Combine(appData, "config.json"),
    """{"currentWorkspaceName":"test","workspaces":{"test":{"name":"test","description":""}}}""");
// live 自检会写 mcp_state.json；不清掉会让下一轮把挂起服务器当成"已停用"跳过，测试失去确定性。
var harnessStatePath = Path.Combine(appData, "mcp_state.json");
if (File.Exists(harnessStatePath)) File.Delete(harnessStatePath);

var storage = new StorageService(new Lazy<IDocumentService>(() => null!), new EventAggregator());
string skillsDir = storage.GetFolder("", "", FolderCategory.SkillTemplates); // 自动创建目录

foreach (var (id, name) in new[] { ("hang_a", "挂起服务器A"), ("hang_b", "挂起服务器B") })
{
    // ping 永不响应 MCP initialize 握手 → 精确复现「挂起的 MCP 服务器」
    var json = JsonSerializer.Serialize(new
    {
        Id = id,
        Name = name,
        ImplementationType = "MCP",
        IsEnabled = true,
        McpServer = new
        {
            Transport = "stdio",
            Command = "ping",
            Args = new[] { "127.0.0.1", "-n", "200" },
            Env = new Dictionary<string, string>()
        }
    });
    File.WriteAllText(Path.Combine(skillsDir, $"{id}.json"), json);
}

int pass = 0, fail = 0;
void Check(bool ok, string name, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"  ✓ {name}{(detail.Length > 0 ? $" — {detail}" : "")}"); }
    else { fail++; Console.WriteLine($"  ✗ {name}{(detail.Length > 0 ? $" — {detail}" : "")}"); }
}

// ── T1：单服务器启动超时 ──
Console.WriteLine("T1 单服务器启动超时（StartupTimeoutSeconds=3）");
var pingBefore = Process.GetProcessesByName("ping").Length;
var svc = new McpService(storage, new EventAggregator()) { StartupTimeoutSeconds = 3 };
var skillA = storage.GetSkills().First(s => s.Id == "hang_a");

var sw = Stopwatch.StartNew();
bool timedOut = false;
try { await svc.StartServerAsync(skillA); }
catch (TimeoutException) { timedOut = true; }
sw.Stop();

Check(timedOut, "挂起服务器触发 TimeoutException", $"elapsed={sw.Elapsed.TotalSeconds:F1}s");
Check(sw.Elapsed.TotalSeconds < 15, "超时及时（远小于 ping 的 199s）");
Check(!svc.IsServerRunning("hang_a"), "超时后未注册为运行中");
Check(svc.GetMcpTools().Count == 0, "超时后无工具注册");

await Task.Delay(1200); // 给子进程退出留窗口
var pingAfter = Process.GetProcessesByName("ping").Length;
Check(pingAfter <= pingBefore, "无孤儿 ping 子进程", $"before={pingBefore} after={pingAfter}");

// ── T2：InitializeAsync 总预算 + 工厂就绪不被阻塞 ──
Console.WriteLine("T2 初始化总预算（StartupTimeout=3, InitBudget=2）");
var svc2 = new McpService(storage, new EventAggregator())
{
    StartupTimeoutSeconds = 3,
    InitBudgetSeconds = 2
};

sw.Restart();
await svc2.InitializeAsync();
sw.Stop();

Check(svc2.IsInitialized, "初始化完成后 IsInitialized=true（工厂不就绪才是事故核心）");
Check(sw.Elapsed.TotalSeconds < 15, "初始化整体有界", $"elapsed={sw.Elapsed.TotalSeconds:F1}s");
Check(!svc2.IsServerRunning("hang_a") && !svc2.IsServerRunning("hang_b"), "两个挂起服务器都未运行");
Check(svc2.GetAllSkillIds().Count == 0, "无服务器注册");

// 日志可见性：超时与预算跳过都必须有明确日志（用户可自助）
bool sawTimeout = LogService.Instance.Logs.Any(l => l.Message.Contains("启动超时"));
bool sawBudget = LogService.Instance.Logs.Any(l => l.Message.Contains("总预算"));
Check(sawTimeout, "超时日志可见");
Check(sawBudget, "预算用尽跳过日志可见");

// ── T4：SSE 挂起端点快速失败（★ 2026-11-28「配置 SSE 连接超时」回归） ──
// 用只接受 TCP 连接、永不回 HTTP 响应的本地端点模拟不可达 SSE server。
// 修复前：SDK 默认 30s 连接超时 + AutoDetect 双重探测 + 默认 60s 握手，
//         一直耗到外层 StartupTimeoutSeconds=90s 才报错；
// 修复后：显式 Sse 模式 + 15s 连接 / 25s 握手，应在 40s 内失败。
Console.WriteLine("T4 SSE 挂起端点快速失败（ConnectionTimeout=15s）");
var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
listener.Start();
int ssePort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
var acceptTask = listener.AcceptTcpClientAsync();
_ = Task.Run(async () =>
{
    try
    {
        var client = await acceptTask;
        await Task.Delay(TimeSpan.FromMinutes(2)); // 保持挂起，不回任何 HTTP 响应
        client.Dispose();
    }
    catch { /* 端点已停止 */ }
});

var sseJson = JsonSerializer.Serialize(new
{
    Id = "hang_sse",
    Name = "挂起 SSE",
    ImplementationType = "MCP",
    IsEnabled = true,
    McpServer = new
    {
        Transport = "sse",
        Url = $"http://127.0.0.1:{ssePort}/sse",
        Headers = new Dictionary<string, string>()
    }
});
File.WriteAllText(Path.Combine(skillsDir, "hang_sse.json"), sseJson);

var svc3 = new McpService(storage, new EventAggregator()); // 外层保持默认 90s
var skillSse = storage.GetSkills().First(s => s.Id == "hang_sse");
sw.Restart();
Exception? sseEx = null;
try { await svc3.StartServerAsync(skillSse); }
catch (Exception ex) { sseEx = ex; }
sw.Stop();
listener.Stop();

Check(sw.Elapsed.TotalSeconds < 40,
    "SSE 挂起端点在连接/握手预算内快速失败（非 90s 外层超时）",
    $"elapsed={sw.Elapsed.TotalSeconds:F1}s, ex={sseEx?.GetType().Name}: {sseEx?.Message}");
Check(!svc3.IsServerRunning("hang_sse"), "SSE 失败后未注册为运行中");

// ── T5~T7：粘贴 mcpServers JSON 解析（★ 2026-11-28「配置太复杂，只要粘贴」） ──
// 注意：这里的 token 用占位符，真实凭据不进测试代码/日志。
Console.WriteLine("T5~T7 粘贴 JSON 解析（stdio / sse / 单对象 / 非法 url）");
string stdioPaste = """
{
  "mcpServers": {
    "kb-agent": {
      "command": "C:\\Users\\Administrator\\Desktop\\test_daily_report\\.venv\\Scripts\\python.exe",
      "args": ["C:\\Users\\Administrator\\Desktop\\test_daily_report\\backend\\scripts\\kb_mcp_server.py"],
      "env": {
        "KB_AGENT_BASE_URL": "http://127.0.0.1:8010",
        "KB_AGENT_KEY": "REPLACE_ME",
        "KB_AGENT_TIMEOUT": "90"
      }
    }
  }
}
""";
var (p5Ok, p5Entries, p5Err) = McpConfigPasteParser.Parse(stdioPaste);
var p5 = p5Entries.FirstOrDefault();
Check(p5Ok && p5Entries.Count == 1 && p5?.Transport == "stdio",
    "stdio 格式识别为 stdio", p5Err);
Check(p5 != null && p5.Command.Contains(".venv\\Scripts\\python.exe") &&
      p5.Args.Length == 1 && p5.Args[0].EndsWith("kb_mcp_server.py") &&
      p5.Env["KB_AGENT_KEY"] == "REPLACE_ME" && p5.Env["KB_AGENT_TIMEOUT"] == "90",
    "stdio command/args/env 完整解析（含 Windows 反斜杠）");

string ssePaste = """
{
  "mcpServers": {
    "kb-agent": {
      "url": "http://127.0.0.1:8010/api/v1/agent/mcp/sse",
      "headers": {
        "Authorization": "Bearer REPLACE_ME"
      }
    }
  }
}
""";
var (p6Ok, p6Entries, p6Err) = McpConfigPasteParser.Parse(ssePaste);
var p6 = p6Entries.FirstOrDefault();
Check(p6Ok && p6Entries.Count == 1 && p6?.Transport == "sse" &&
      p6.Url.EndsWith("/sse") && p6.Headers["Authorization"] == "Bearer REPLACE_ME",
    "sse 格式识别 url/headers", p6Err);

var (p7Ok, p7Entries, _) = McpConfigPasteParser.Parse("""{"command":"npx","args":["-y","x"]}""");
Check(p7Ok && p7Entries.Count == 1 && p7Entries[0].Name == "MCP 服务器" && p7Entries[0].Args.Length == 2,
    "直接粘贴单个服务器对象（无 mcpServers 外壳）也可识别");
var (p8Ok, _, p8Err) = McpConfigPasteParser.Parse("""{"mcpServers":{"x":{"url":"ftp://bad"}}}""");
Check(!p8Ok && p8Err.Contains("http/https"), "非法 url 给出明确错误", p8Err);

// ── T9（可选）：真实服务连通性。设置 MCP_LIVE_SKILL_PATH 指向产品 skill json 才跑，
//    凭据从文件读取，不进源码/日志；用于排查「Initialization timed out」这类协议不匹配。
var livePath = Environment.GetEnvironmentVariable("MCP_LIVE_SKILL_PATH");
if (!string.IsNullOrWhiteSpace(livePath) && File.Exists(livePath))
{
    Console.WriteLine("T9 真实 MCP 服务连通性（opt-in）");
    SkillModel? liveSkill = null;
    try { liveSkill = JsonConvert.DeserializeObject<SkillModel>(File.ReadAllText(livePath)); }
    catch (Exception ex) { Check(false, "live 配置可反序列化", ex.Message); }

    if (liveSkill?.McpServer != null)
    {
        var liveSvc = new McpService(storage, new EventAggregator());
        sw.Restart();
        try
        {
            await liveSvc.StartServerAsync(liveSkill);
            sw.Stop();
            var liveTools = liveSvc.GetToolsForServer(liveSkill.Id);
            Console.WriteLine("live 工具名: " + string.Join(", ", liveTools.Select(t => t.Name)));
            Check(liveSvc.IsServerRunning(liveSkill.Id), "live 服务启动成功",
                $"elapsed={sw.Elapsed.TotalSeconds:F1}s tools={liveTools.Count}");
            Check(storage.ToolModel.IsMcpEnabled, "live 启动自动打开 MCP 工具总闸");
            Check(!liveTools.Any(t => t.Name.StartsWith("kb_http_", StringComparison.OrdinalIgnoreCase)),
                "live MCP 工具与 HTTP 直连工具不撞名");
            await liveSvc.DisposeAsync();
        }
        catch (Exception ex)
        {
            sw.Stop();
            Check(false, "live 服务启动成功",
                $"elapsed={sw.Elapsed.TotalSeconds:F1}s ex={ex.GetType().Name}: {ex.Message}");
        }
    }
    else Check(false, "live 配置含 mcpServer", livePath);
}
else
{
    Console.WriteLine("T9 真实 MCP 服务连通性：跳过（未设置 MCP_LIVE_SKILL_PATH）");
}

// ── T10：MCP 总闸运行时切换必须即时生效 + 落盘（源码级回归，UI 层无法在无头 harness 实例化）。
//    三处缺一不可：快照字段、脱节比对、关面板落盘。少一处就会出现「勾选后要重启才生效」。
try
{
    // 从输出目录向上找仓库内的 ChatPanelViewModel.cs，避免硬编码绝对路径
    string? panelPath = null;
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
    {
        var candidate = Path.Combine(dir.FullName, "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs");
        if (File.Exists(candidate)) { panelPath = candidate; break; }
    }
    Check(panelPath != null, "T10 定位 ChatPanelViewModel.cs 源码", panelPath ?? "未找到");
    var panelSrc = panelPath == null ? "" : File.ReadAllText(panelPath);
    Check(panelSrc.Contains("_agentBuiltWithMcp") && panelSrc.Contains("_agentBuiltWithMcp = IsMcpEnabled"),
        "T10a MCP 总闸纳入 Agent 构建快照");
    Check(panelSrc.Contains("_agentBuiltWithMcp != IsMcpEnabled"),
        "T10b 脱节检测比对 MCP 总闸（切换后即时重建）");
    Check(panelSrc.Contains("SaveToolConfiguration();") && panelSrc.Contains("工具面板关闭"),
        "T10c 关闭工具面板时落盘总闸（重启不回退）");
}
catch (Exception ex)
{
    Check(false, "T10 源码回归可读", ex.Message);
}

Console.WriteLine($"\n结果：{pass} 通过 / {fail} 失败");
return fail == 0 ? 0 : 1;
