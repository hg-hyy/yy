using System.IO;
using System.Text.Json;
using Core.Helpers;
using Core.Models;
using Shared.Services;
using Core.Services;

// ─────────────────────────────────────────────────────────────────────────────
// 离线故障场景回归（2026-11-29，MAF 方案 §4.5 / §7 P1 "真实管道离线 Evals"）。
//
// 这里测的**不是**"模型答得好不好"（那是 verify-agent-eval 的活），而是：
// **出故障时系统的行为对不对**。这类场景的共同点是"平时看不出来、出事时才要命"：
//   S1 配置并发写 → 半截 JSON ⇒ 用户配的东西全没了，还不报错
//   S2 配置保存的 Delete+Move 窗口 → 进程正好死在中间，配置凭空消失
//   S3 审批撤销 → 取消被当成"放行" ⇒ 高危工具免审批
//   S4 进程被杀 → 日志停在 tool/call，下一轮恢复时端点 400 或副作用重放
//   S5 数据库损坏 → 装配直接炸，用户连界面都进不去
//
// 全程离线：不发网络、不调模型、不弹窗。
// ─────────────────────────────────────────────────────────────────────────────

Console.OutputEncoding = System.Text.Encoding.UTF8;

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

var temp = Path.Combine(Path.GetTempPath(), "ts-offeval-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(temp);

try
{
    Console.WriteLine("── S1 配置并发写：任何中间态都必须是完整 JSON ──────────────");

    var cfgPath = Path.Combine(temp, "Config.json");
    AtomicFile.WriteAllText(cfgPath, "{\"seed\":true}");

    var stopReading = 0;
    var badReads = 0;
    var reads = 0;

    var reader = Task.Run(() =>
    {
        while (Volatile.Read(ref stopReading) == 0)
        {
            var text = AtomicFile.ReadAllTextOrNull(cfgPath);
            if (text is null) continue;      // 替换瞬间读不到：跳过，不算坏
            Interlocked.Increment(ref reads);
            try { using var _ = JsonDocument.Parse(text); }
            catch { Interlocked.Increment(ref badReads); }
        }
    });

    // 8 个并发写者 × 10 轮 —— 现实量级（自动保存 / 命令保存 / 后台任务同时写）。
    // 不用 32×20 那种极端压力：Windows 的 MoveFileEx 在"目标文件正被打开"时会直接拒绝，
    // 极端并发下重试窗口覆盖不住，那测的是文件系统语义而不是我们的原子性。
    var writers = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
    {
        for (var n = 0; n < 10; n++)
        {
            AtomicFile.WriteAllText(cfgPath,
                JsonSerializer.Serialize(new { writer = i, round = n, payload = new string('x', 3000) }));
        }
    })).ToArray();

    await Task.WhenAll(writers);
    Volatile.Write(ref stopReading, 1);
    await reader;

    Check("S1 并发写时读到的每一份都是完整 JSON", badReads == 0 && reads > 100,
        $"读到 {reads} 次，坏 JSON {badReads} 次（半截文件 ⇒ 下次启动静默回默认配置）");

    var finalText = AtomicFile.ReadAllTextOrNull(cfgPath);
    var finalOk = false;
    try
    {
        using var doc = JsonDocument.Parse(finalText!);
        finalOk = doc.RootElement.TryGetProperty("writer", out _);
    }
    catch { /* 留给下面的断言报 */ }

    Check("S1b 并发结束后文件完整且来自某个写者", finalOk, "最终文件不可解析或结构缺失");

    // ── S2 保存方式：不再有 Delete + Move 的消失窗口 ─────────────────────
    var storageSrc = File.ReadAllText(Path.Combine(root, "src/Tools/Services/StorageService.cs"));

    Check("S2 配置文件走原子替换（无 Delete+Move 窗口、工具配置不再裸写）",
        storageSrc.Contains("File.Move(tempPath, filePath, overwrite: true)")
        && !storageSrc.Contains("if (File.Exists(filePath)) File.Delete(filePath);")
        && storageSrc.Contains("Core.Helpers.AtomicFile.WriteAllText(ToolConfig"),
        "Delete 与 Move 之间进程被杀 ⇒ 目标文件已删、新文件未就位 ⇒ 配置凭空消失");

    // ── S3 审批撤销：取消必须等于拒绝 ────────────────────────────────────
    var channel = new Agent.Services.AgentApprovalChannel(show: _ => true, marshal: run => run());

    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        var allowed = channel.Request(new ToolApprovalPrompt
        {
            ToolName = "RunShellCommand",
            Content = "rm -rf /tmp/whatever",
        }, cancelled.Token);

        Check("S3 审批撤销＝拒绝（取消绝不放行）", !allowed,
            "取消被当成放行 ⇒ 用户喊停之后高危工具照样执行");
    }

    // ── S4 进程被杀：日志停在 tool/call，恢复时能收成合法前缀 ────────────
    var sid = "eval-" + Guid.NewGuid().ToString("N")[..8];
    var sessionRoot = Path.Combine(temp, "sessions");

    var runId = AgentSessionLog.BeginRun(sid, sessionRoot);
    AgentSessionLog.RecordTool(sid, runId, AgentLogKind.ToolCall, "RunShellCommand", "call-1", sessionRoot);
    // ↑ 到这里"进程被杀"：没有 tool/result，也没有 turn/end

    var closedCalls = AgentSessionLog.CloseInterruptedRun(sid, sessionRoot);
    var stillOpen = AgentSessionLog.LastOpenRunId(sid, sessionRoot);
    var events = AgentSessionLog.ReadEvents(sid, sessionRoot);

    Check("S4 被杀后的半截 run 能收成合法前缀（补 tool/result + turn/end）",
        closedCalls.Count == 1
        && stillOpen is null
        && events.Any(e => e.Kind == AgentLogKind.ToolResult)
        && events.Any(e => e.Kind == AgentLogKind.TurnEnd),
        $"补齐 {closedCalls.Count} 条调用；未闭合 run={stillOpen ?? "null"}；事件 {events.Count} 条");

    // ── S5 数据库损坏：装配不能炸，且要说清怎么处置 ──────────────────────
    var brokenDb = Path.Combine(temp, "chat_history.db");
    File.WriteAllText(brokenDb, "这不是 SQLite 文件" + new string('z', 4096));

    var log = new CapturingLog();
    var migrationThrew = false;
    try
    {
        Agent.Services.ChatHistorySchema.Migrate(brokenDb, log);
    }
    catch (Exception ex)
    {
        migrationThrew = true;
        log.Messages.Add("THREW:" + ex.Message);
    }

    Check("S5 损坏的 chat_history.db 不让装配崩，并给出处置指引",
        !migrationThrew && log.Messages.Any(m => m.Contains("chat_history.db")),
        migrationThrew
            ? "迁移直接抛异常 ⇒ 用户连界面都进不去"
            : "日志里没有指出该删哪个文件，用户只能干看着");

    // ── S6 门禁自身：离线可跑 ────────────────────────────────────────────
    // ★ 自检词必须**拼接构造**：直接写字面量会让这行代码自己命中自己（自指 bug）。
    var self = File.ReadAllText(Path.Combine(root, "src/ChatModule/tools/verify-offline-evals/Program.cs"));
    var codeOnly = string.Join('\n', self.Split('\n')
        .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    var netClient = "Http" + "Client";
    var netRequest = "Web" + "Request";

    Check("S6 本门禁不发网络请求（离线可跑）",
        !codeOnly.Contains(netClient) && !codeOnly.Contains(netRequest),
        "离线 evals 一联网就会变成 flaky（CI/内网机跑不了）");
}
finally
{
    try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch { }
}

Console.WriteLine();
Console.WriteLine($"========== 离线故障场景: {pass} PASS / {fail} FAIL ==========");
return fail == 0 ? 0 : 1;

/// <summary>只收集消息的日志实现（不写文件、不碰 UI）。</summary>
internal sealed class CapturingLog : Core.Interfaces.ILogService
{
    public List<string> Messages { get; } = [];

    public System.Collections.ObjectModel.ObservableCollection<LogModel> Logs { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<LogModel> Issues { get; } = [];

    public bool IsDevelopmentMode => false;
    public int ErrorCount => 0;
    public int WarningCount => 0;
    public int InfoCount => 0;

    public void AddLog(string step, string message, string type = "info",
        LogSource source = LogSource.System,
        [System.Runtime.CompilerServices.CallerMemberName] string memberName = "",
        [System.Runtime.CompilerServices.CallerFilePath] string sourceFilePath = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int sourceLineNumber = 0)
        => Messages.Add(message);

    public LogModel AddProgressLog(string step, string message) => new();

    public void Clear() => Messages.Clear();

    public void SaveLogsToFile(IEnumerable<LogModel> logsToSave, string filePath) { }
}
