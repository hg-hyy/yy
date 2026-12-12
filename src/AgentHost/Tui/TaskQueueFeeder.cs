using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AgentHost.Tui;

/// <summary>
/// 任务队列喂食器（2026-12-11）：TUI 空闲时自己去 DeskTodo 领任务，领到就把提示词
/// <see cref="ConsoleInputPump.Inject"/> 进去，等同于用户手敲。
///
/// <para><b>为什么走"注入输入"而不是另起一条执行路径</b>：TUI 的一轮已经包含渲染、
/// 工具审批、汇报、上下文管理。再造一条"自动跑"的分支等于把这一整套复制一遍，
/// 而且两边行为必然漂移（今晚刚在 DeskTodo 侧踩过同样的坑：进程内直调 vs 起子进程）。
/// 注入输入之后，"任务"和"我手打的一句话"在下游完全等价。</para>
///
/// <para><b>为什么用 DeskTodo.exe 而不是直连</b>：AgentHost 与 DeskTodo 是两个产品，
/// 没有共享程序集；CLI 是它公开的契约（78 个命令，状态机与判据校验都在里面）。
/// 这里只调三个：task-claim / task-done / task-fail。</para>
/// </summary>
internal sealed class TaskQueueFeeder : IDisposable
{
    private readonly ConsoleInputPump _pump;
    private readonly Action<string> _log;
    private readonly string _exe;
    private readonly string _actor;
    private readonly TimeSpan _idleInterval;
    /// <summary>验收时的工作目录：必须与 agent 干活的位置一致，否则"写了 A、去 B 找"。</summary>
    private readonly string _cwd;
    private readonly Thread _thread;
    private volatile bool _running = true;

    private int _pendingNumber;          // 0 = 当前没有在跑的任务
    /// <summary>心跳线程的取消源：一轮结束就停，下一轮重新起。</summary>
    private CancellationTokenSource? _beat;
    /// <summary>心跳周期。租约 60 分钟，30 秒一次足够覆盖任何抖动。</summary>
    private static readonly TimeSpan BeatInterval = TimeSpan.FromSeconds(30);
    private int _pendingSince;           // 防"注入了但用户又手动聊了一轮"的串号

    public TaskQueueFeeder(ConsoleInputPump pump, string actor, Action<string> log, string? exe = null)
    {
        _pump = pump;
        _actor = string.IsNullOrWhiteSpace(actor) ? "yy-tui" : actor.Trim();
        _log = log;
        _exe = exe ?? ResolveExe() ?? "";
        _idleInterval = TimeSpan.FromSeconds(2);
        _cwd = Core.Services.DataRoot.Resolve();
        _thread = new Thread(Loop) { IsBackground = true, Name = "task-queue" };
    }

    public bool Available => _exe.Length > 0;
    public string Executable => _exe;

    public void Start()
    {
        if (!Available)
        {
            _log("队列模式：找不到 DeskTodo.exe（设 DESKTODO_EXE 或把 DeskTodo 放进 PATH）");
            return;
        }
        // 启动先回收过期租约：上一个进程崩在"已认领"时，任务会永远卡着（认领只从 ready 挑）。
        // 由真相源做，执行器不碰状态 —— 与"验收在真相源侧"同一个理由。
        var reclaim = Run("task-reclaim");
        // 只在 payload 是对象时才读字段：不同命令的 payload 形状不同（裸数字/数组/对象），
        // 直接 TryGetProperty 会在非对象上抛 InvalidOperationException（实测崩过一次）。
        if (reclaim.Ok && reclaim.Payload is { ValueKind: System.Text.Json.JsonValueKind.Object } rp
            && rp.TryGetProperty("reclaimed", out var rc) && rc.ValueKind == System.Text.Json.JsonValueKind.Number
            && rc.GetInt32() > 0)
            _log($"回收了 {rc.GetInt32()} 条租约过期的任务");

        _thread.Start();
    }

    public void Dispose()
    {
        _running = false;
        StopHeartbeat();
        try { _thread.Join(TimeSpan.FromSeconds(2)); } catch { }
    }

    /// <summary>一轮结束时由 TUI 回调：把结果交回去，任务才真正进 review。</summary>
    public void OnTurnFinished(string? text)
    {
        var number = Interlocked.Exchange(ref _pendingNumber, 0);
        StopHeartbeat();
        if (number == 0) return;   // 这一轮不是任务（用户手输的），不动队列

        var report = string.IsNullOrWhiteSpace(text)
            ? "TUI 队列会话完成（详见终端输出）"
            : Trim(text!, 4000);
        var result = Run("task-done", number.ToString(), "--actor", _actor, "--report", report, "--review");
        if (!result.Ok)
        {
            _log($"#{number} 交回失败：{result.Error}");
            return;
        }

        // ★ 2026-12-11：交回之后立刻验收。验收由 DeskTodo 跑（不干活的那一侧），
        //   判据就是任务里的 verify: 行。--apply 让"通过即 done、不过即打回"闭环，
        //   否则任务停在 review 等人工 —— 队列就断在这里（实测 #23/#24 就是这样卡住的）。
        var verify = Run("task-verify", number.ToString(), "--actor", _actor + "-verify",
            "--apply", "--cwd", _cwd);
        if (!verify.Ok)
        {
            _log($"#{number} 验收失败：{verify.Error}");
            return;
        }
        if (verify.Payload is not { } vp) return;

        var passed = vp.TryGetProperty("passed", out var p) && p.GetBoolean();
        var hasChecks = vp.TryGetProperty("hasChecks", out var hc) && hc.GetBoolean();
        var state = vp.TryGetProperty("state", out var st) ? st.GetString() : null;
        var detail = vp.TryGetProperty("detail", out var d) ? d.GetString() : null;

        _log(!hasChecks
            ? $"#{number} 没有 verify: 判据，留在 review 等人工"
            : passed
                ? $"#{number} 验收通过 → {state}"
                : $"#{number} 验收未通过（{detail}）→ {state}");
    }

    /// <summary>
    /// 跑一轮期间续租（2026-12-12）。
    ///
    /// <para>认领给了 60 分钟租约，一轮跑超了 SweepExpired 就回收成 ready，
    /// 另一个执行器再领一次 —— 双跑。--cli 路径靠 Worker 的 Heartbeat 解决，
    /// 队列模式之前没有。</para>
    /// </summary>
    private void StartHeartbeat(int number)
    {
        StopHeartbeat();
        var cts = new CancellationTokenSource();
        _beat = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(BeatInterval, token).ConfigureAwait(false);
                    var beat = Run("task-heartbeat", number.ToString(), "--actor", _actor, "--lease", "60");
                    if (!beat.Ok)
                    {
                        _log($"#{number} 续租失败：{beat.Error}");
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log($"#{number} 心跳异常：{ex.Message}"); }
        }, token);
    }

    private void StopHeartbeat()
    {
        try { _beat?.Cancel(); } catch { }
        try { _beat?.Dispose(); } catch { }
        _beat = null;
    }

    // ── 主循环 ─────────────────────────────────────────────────────────────

    private void Loop()
    {
        while (_running)
        {
            try
            {
                if (Volatile.Read(ref _pendingNumber) == 0 && TryClaim(out var number, out var prompt))
                {
                    Volatile.Write(ref _pendingNumber, number);
                    Volatile.Write(ref _pendingSince, Environment.TickCount);
                    // 不再打印"已认领"：注入的提示词本身就是一条用户消息，看得见；
            // 后台线程直写控制台会和提示符抢行，堆出空行（用户实测反馈）。
                    // ★ 会话隔离：每个任务一条新会话。否则任务 N+1 带着任务 N 的历史 ——
                    //   成本翻倍，前一个任务的死路还会被继承（实测上下文已到 174k）。
                    //   注入 /new 走同一条输入队列，等价于用户手敲。
                    _pump.Inject("/new");

                    StartHeartbeat(number);
                    _pump.Inject(prompt);
                }
            }
            catch (Exception ex)
            {
                _log("队列轮询异常：" + ex.Message);
            }
            Thread.Sleep(_idleInterval);
        }
    }

    private bool TryClaim(out int number, out string prompt)
    {
        number = 0;
        prompt = "";

        var result = Run("task-claim", "--actor", _actor, "--lease", "60");
        if (!result.Ok || result.Payload is not { } payload) return false;
        if (!payload.TryGetProperty("task", out var task)) return false;

        number = task.TryGetProperty("number", out var n) ? n.GetInt32() : 0;
        if (number <= 0) return false;

        var title = task.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var detail = task.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "";
        var checks = "";
        if (task.TryGetProperty("criteria", out var c) && c.ValueKind == JsonValueKind.Object
            && c.TryGetProperty("checks", out var ch))
            checks = ch.GetString() ?? "";

        prompt = BuildPrompt(number, title, detail, checks);
        return true;
    }

    /// <summary>
    /// 任务提示词：把"板子上的任务"翻译成"一句话需求"。
    /// 判据要原样带上 —— agent 需要知道"什么算做完"，否则它会自己发明一个标准。
    /// </summary>
    private static string BuildPrompt(int number, string title, string detail, string checks)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"【DeskTodo 任务 #{number}】{title}");
        if (!string.IsNullOrWhiteSpace(checks))
        {
            sb.AppendLine();
            sb.AppendLine("完成判据（做完要能通过）：");
            sb.AppendLine(checks.Trim());
        }
        if (!string.IsNullOrWhiteSpace(detail))
        {
            sb.AppendLine();
            sb.AppendLine(detail.Trim());
        }
        sb.AppendLine();
        sb.AppendLine("做完直接说明改了什么、怎么验证的；收尾（提交 review）由外壳代做，你不用调 DeskTodo 命令。");
        return sb.ToString().TrimEnd();
    }

    // ── CLI 调用 ───────────────────────────────────────────────────────────

    private sealed record CliResult(bool Ok, string? Error, JsonElement? Payload);

    private CliResult Run(params string[] args)
    {
        if (!Available) return new CliResult(false, "找不到 DeskTodo.exe", null);
        try
        {
            var psi = new ProcessStartInfo(_exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // ★ 无控制台宿主起子进程必须给一根关掉的 stdin 管道，否则子进程 exit=5
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null) return new CliResult(false, "无法启动 DeskTodo.exe", null);
            try { proc.StandardInput.Close(); } catch { }

            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(30000))
            {
                try { proc.Kill(true); } catch { }
                return new CliResult(false, "DeskTodo 命令超时", null);
            }

            var line = stdout.Split('\n').Select(x => x.Trim())
                .LastOrDefault(x => x.StartsWith('{'));
            if (line is null)
                return new CliResult(false, $"命令没有返回 JSON（退出码 {proc.ExitCode}）：{stderr.Trim()}", null);

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
            var error = root.TryGetProperty("error", out var e) ? e.GetString() : null;
            var payload = root.TryGetProperty("payload", out var p) ? p.Clone() : (JsonElement?)null;
            return new CliResult(ok, error, payload);
        }
        catch (Exception ex)
        {
            return new CliResult(false, ex.Message, null);
        }
    }

    private static string Trim(string text, int max)
        => text.Length <= max ? text : text[^max..];

    /// <summary>找 DeskTodo.exe：环境变量优先，其次 PATH。</summary>
    private static string? ResolveExe()
    {
        var configured = Environment.GetEnvironmentVariable("DESKTODO_EXE");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), "DeskTodo.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }
}
