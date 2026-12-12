using System.ServiceProcess;
using Core.Services;
using Core.Helpers;
using Agent.Web;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Tools.Services;

namespace AgentHost;

/// <summary>
/// TestStudio Agent 独立宿主（2026-11-21）。
///
/// <para>把「Agent + 工具 + HTTP/SSE 入口」搬出 WPF 进程：服务端不用选工作区、不用人点界面，
/// 崩了只影响服务本身。桌面面板仍在产品里跑，两边用不同会话 key，互不串历史。</para>
///
/// <para>两种跑法：</para>
/// <list type="bullet">
/// <item>控制台（开发/调试）：Ctrl+C 退出；</item>
/// <item>Windows 服务（部署）：<c>--service</c>，由 <c>install-host.ps1</c> 注册。</item>
/// </list>
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // ★★★ 2026-12-09（麒麟 V10 / glibc 2.31）：**必须在任何 SQLite 访问之前**定 provider。
        //   内置 libe_sqlite3.so 要 GLIBC_2.33/2.34，麒麟 V10 SP1 只有 2.31；
        //   这里在 Linux 上优先切系统 libsqlite3（失败自动回退内置）。
        //   放在 mcp 子命令之前也无妨：它只是查一下环境变量，零 I/O。
        SqliteBootstrap.EnsureInitialized();
        if (!string.Equals(SqliteBootstrap.Provider, "bundled", StringComparison.OrdinalIgnoreCase))
            Console.Error.WriteLine($"[sqlite] provider={SqliteBootstrap.Provider} version={SqliteBootstrap.Version}"
                                    + (SqliteBootstrap.Note is { Length: > 0 } note ? $"（{note}）" : ""));

        // ★ 2026-12-07：mcp 子命令（对齐 `claude mcp add`）。
        //   必须在 HostOptions.Parse 之前拦：那套解析器是"只认 --xxx、多余位置参数即报错"，
        //   `mcp add pixelwise -- npx -y pixelwise mcp` 会被它当成语法错误。
        //   这里也不进 HostPreparation：装一个服务器不需要初始化 Agent/MCP/RAG（那要几十秒）。
        if (args.Length > 0 && string.Equals(args[0], "mcp", StringComparison.OrdinalIgnoreCase))
            return Core.Services.McpCli.Run(args[1..], Console.Out, Console.Error);

        // ★★★ 2026-12-07（G8）：**只读 MCP server**（stdio）。
        //
        //   与上面那个 `mcp add` 不是一回事：那个是"装别人的 MCP server"（客户端），
        //   这个是"把本产品当 MCP server 给 AI IDE 用"（服务端）。
        //
        //   同样必须在 HostOptions.Parse 之前拦：那套解析器是"只认 --xxx、多余位置参数即报错"，
        //   `mcp-serve --data-root X` 会被它当成语法错误。
        //
        //   ★ 这个分支**不进 HostPreparation**：MCP server 只读数据根里的文件，
        //     不需要初始化 Agent / RAG / 浏览器（那要几十秒，而客户端有启动超时）。
        if (args.Length > 0 && string.Equals(args[0], "mcp-serve", StringComparison.OrdinalIgnoreCase))
        {
            using var mcpShutdown = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                mcpShutdown.Cancel();
            };

            return Agent.Mcp.McpServerRunner
                .RunAsync(ParseDataRootArg(args[1..]), mcpShutdown.Token)
                .GetAwaiter().GetResult();
        }

        // ★ 2026-12-08：权限分类器误判率评测（开关默认关着也要能量 —— 这正是"开之前先测"）。
        //   与 mcp 一样在 HostOptions.Parse 之前拦：那套解析器只认 --xxx，位置参数会报语法错误。
        if (args.Length > 0 && string.Equals(args[0], "permission-eval", StringComparison.OrdinalIgnoreCase))
            return PermissionEvalCli.RunAsync(args[1..]).GetAwaiter().GetResult();

        var options = HostOptions.Parse(args);
        if (options.ShowHelp)
        {
            HostOptions.PrintHelp();
            // ★ 2026-11-29(P2-21)：参数错误用**非零**退出码。旧实现一律 return 0，
            //   安装脚本/SCM 只会看到"程序正常退出"，服务起不来却查不出原因。
            return options.Errors.Count > 0 ? 2 : 0;
        }

        // ★ 2026-11-29：离线生成脱敏诊断包后退出。放在 HostLog.Init 之前——
        //   诊断包不该因为"这次导出"而刷新日志时间戳（会让"最后活动时间"失真）。
        if (options.DiagnosticsPath is not null)
        {
            Core.Services.DataRoot.Override = options.DataRoot;

            var result = Core.Diagnostics.DiagnosticsBundle.Create(
                string.IsNullOrWhiteSpace(options.DiagnosticsPath) ? null : options.DiagnosticsPath);

            Console.WriteLine((result.Ok ? "✔ " : "✘ ") + result.Message);
            if (result.ZipPath is not null) Console.WriteLine("  " + result.ZipPath);

            foreach (var item in result.Included) Console.WriteLine("  + " + item);
            foreach (var item in result.Excluded) Console.WriteLine("  - " + item);

            return result.Ok ? 0 : 1;
        }

        HostLog.Init(options.ResolvedDataRoot);

        // 批处理：准备 → 跑一轮 → 退出。放在服务分支之前——--cli 与 --service 互斥（Parse 已拦）。
        if (options.Cli)
        {
            // stdout 只留结果：初始化那 20 秒的日志走 stderr
            HostLog.ConsoleToError = true;
            using var cliShutdown = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                HostLog.Write("收到 Ctrl+C，正在停止...");
                cliShutdown.Cancel();
            };
            // ★ 2026-12-06：退出前收掉引擎。Chromium/moli 是本进程拉起的子进程，
            //   不收就会在无人值守机上越积越多（每个都占 9222 与一份 profile）。
            try { return CliRunner.RunAsync(options, cliShutdown.Token).GetAwaiter().GetResult(); }
            finally { Core.Services.BrowserEngineManager.Shutdown(); }
        }

        // 终端交互（2026-12-06）：准备 → REPL，直到 /exit 或 Ctrl+C。
        if (options.Tui)
        {
            using var tuiShutdown = new CancellationTokenSource();

            // ★ 2026-12-06：**Ctrl+C 的语义交给 TuiRunner**，这里不再注册。
            //   TUI 需要两级语义（有回合在跑＝中止本轮；空闲＝退出），而"有没有回合在跑"
            //   只有 TuiRunner 知道。在这里抢注册会把第一次 Ctrl+C 直接变成退出。
            try { return Tui.TuiRunner.RunAsync(options, tuiShutdown.Token).GetAwaiter().GetResult(); }
            finally { Core.Services.BrowserEngineManager.Shutdown(); }
        }

        // 企微智能机器人长连接（2026-12-10）：常驻、无界面，收到消息就交给 agent。
        // Ctrl+C 的语义交给 WeComRunner（优雅断开、不等工具跑完），这里只负责给令牌。
        if (options.WeCom)
        {
            using var wecomShutdown = new CancellationTokenSource();
            try { return WeCom.WeComRunner.RunAsync(options, wecomShutdown.Token).GetAwaiter().GetResult(); }
            finally { Core.Services.BrowserEngineManager.Shutdown(); }
        }

        if (options.RunAsService)
        {
            // ★ 2026-12-06：`--service` 是 Windows 服务外壳（SCM + ServiceBase）。
            //   Linux 上没有 SCM，旧实现会一路走到 ServiceBase.Run 抛 PlatformNotSupportedException
            //   （而且是在日志静默之后抛，现场只看到"进程退了、没有任何输出"）。
            //   明确拒绝并指路，比崩在半路好。
            if (!OperatingSystem.IsWindows())
            {
                HostLog.Write("✘ --service 只支持 Windows；Linux 请用 --tui（交互）或前台运行（无参）配合 systemd");
                return 2;
            }

            // 服务模式没有控制台：日志只进文件
            HostLog.Silent = true;
            System.ServiceProcess.ServiceBase.Run(new AgentHostService(options));
            return 0;
        }

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            HostLog.Write("收到 Ctrl+C，正在停止...");
            shutdown.Cancel();
        };

        return HostRunner.RunAsync(options, shutdown.Token).GetAwaiter().GetResult();
    }

    /// <summary>
    /// 从 <c>mcp-serve</c> 之后的参数里取 <c>--data-root</c>。
    /// <para>为什么不复用 <c>HostOptions.Parse</c>：那套解析器把"多余的位置参数"当语法错误，
    /// 而 MCP 客户端常常会把工作目录之类的东西附在命令后面。这里只认自己要的那个开关，
    /// 其余一概忽略 —— 对 stdio server 来说，"能起来"比"参数严格"重要得多。</para>
    /// </summary>
    private static string? ParseDataRootArg(string[] rest)
    {
        for (var i = 0; i < rest.Length - 1; i++)
            if (rest[i] is "--data-root" or "-d")
                return rest[i + 1];

        return null;
    }
}

/// <summary>宿主启动主流程（控制台与 Windows 服务共用同一份）。</summary>
internal static class HostRunner
{
    public static async Task<int> RunAsync(HostOptions options, CancellationToken shutdown, Action? onReady = null)
    {
        Action<string> log = HostLog.Write;

        // 初始化交给 HostPreparation：--cli 批处理入口共用同一段，只是最后一步不同。
        var prep = await HostPreparation.PrepareAsync(options, shutdown);
        if (prep.ExitCode is int exitCode) return exitCode;

        await using var prepared = prep.Host!;
        var composition = prepared.Composition!;
        var storage = composition.Services.GetRequiredService<IStorageService>();
        var factory = composition.Services.GetRequiredService<IAgentFactory>();
        var hosted = composition.Services.GetRequiredService<IHostedAgentService>();

        try
        {
            // ── 身份/配额（2026-11-26）───────────────────────────────────
            // 身份文件里的 default/用户级配额优先；命令行只给没写配额的人兜底。
            var defaultQuota = new Agent.Web.UserQuota(options.QuotaRequests, options.QuotaTokens);
            var identity = string.IsNullOrWhiteSpace(options.IdentityPath)
                ? Agent.Web.HostIdentity.Empty(defaultQuota)
                : Agent.Web.HostIdentity.Load(options.IdentityPath!, defaultQuota);
            if (identity.HasUsers)
                log($"个人身份: {identity.UserNames.Count} 人，按人记账与限额（/metrics 可查）");
            if (identity.CredentialUsers > 0)
                log($"个人模型凭据: {identity.CredentialUsers} 人（仅用于各自的 Agent，接口不回显）");

            // ★ 2026-11-26：配额落库。同一数据根 = 同一份日额度，重启不清零、多实例不放大。
            //   放在 AppDataRoot 下（跟 config/chat_history 同一处），部署时别给两个实例指不同根。
            var quotaDb = Path.Combine(storage.AppDataRoot, "quota.db");
            using var quotaStore = new Agent.Web.SqliteQuotaStore(quotaDb);
            var quotaTracker = new Agent.Web.UserQuotaTracker(identity, quotaStore);
            log($"配额账: {quotaDb}（跨重启持久，同根多实例共享）");

            // 告警：不配规则就是空引擎（不起定时器、不发 webhook）
            var alerts = string.IsNullOrWhiteSpace(options.AlertsPath)
                ? new Agent.Web.AlertEngine()
                : Agent.Web.AlertEngine.Load(options.AlertsPath!, log);
            if (alerts.Enabled) log($"告警: {alerts.Rules.Count} 条规则已加载（每分钟评估，/v1/alerts 可查）");

            // ── 起 HTTP/SSE 入口 ────────────────────────────────────────
            await using var web = AgentWebHost.Start(hosted, factory, options.Urls, options.Token, log, storage,
                toolsetProbe: options.ToolsetProbe,
                // 日志接口：远端排障只能靠它（服务内部异常在页面上看不见）
                logService: composition.Services.GetService(typeof(Core.Interfaces.ILogService)) as Core.Interfaces.ILogService,
                identity: identity, quotaTracker: quotaTracker, alerts: alerts,
                grpcUrl: options.GrpcUrl,
                // AG-UI 的 SUBAGENT_* 事件源：SubAgentTaskCompletedEvent（带 SessionId，可精确过滤会话）
                eventAggregator: composition.Services.GetService(typeof(Prism.Events.IEventAggregator))
                    as Prism.Events.IEventAggregator);

            log($"✔ 监听 {web.Url}");

            // 告诉服务外壳"真的在监听了"（OnStart 靠它决定是成功还是标记启动失败）
            try { onReady?.Invoke(); } catch { }
            log($"  健康检查  GET  {web.Url}/healthz");
            log($"  会话列表  GET  {web.Url}/v1/sessions");
            log($"  对话      POST {web.Url}/v1/chat        {{\"key\":\"s1\",\"text\":\"你好\"}}");
            log($"  审批回执  POST {web.Url}/v1/approvals/{{id}}  {{\"approved\":true}}");
            log($"  监控      GET  {web.Url}/metrics   （Prometheus 文本，同 token）");
            log(identity.HasUsers
                ? $"  鉴权: 个人令牌已启用（{identity.UserNames.Count} 人），页面不注入共享令牌"
                : options.Token is null
                    ? "  鉴权: 未启用（只监听本机时可用；对外必须加 --token 或 --identity）"
                    : "  鉴权: Bearer / X-Api-Key 已启用");

            try
            {
                await Task.Delay(Timeout.Infinite, shutdown);
            }
            catch (OperationCanceledException)
            {
                // 正常退出路径（Ctrl+C / 服务停止）
            }

            log("正在释放 Agent 实例...");
            try
            {
                // ★ 2026-11-29(P2-19)：用**异步**版本等释放完成。
                //   AgentService 只实现 IAsyncDisposable，同步 DisposeAll 只能"启动 + 限时等"；
                //   MCP 连接 / HttpClient / 临时目录的关闭在慢盘上经常超过几秒，
                //   SCM 停服务时进程被掐断 ⇒ 这些 Dispose 静默丢失。
                await hosted.DisposeAllAsync();

                if (hosted.LastReleaseTimedOut)
                {
                    log($"⚠ 部分 Agent 实例在 {Agent.Services.HostedAgentService.ReleaseTimeout.TotalSeconds:F0}s 内未完成释放，已继续停止");
                }
            }
            finally
            {
                try { Core.Services.BrowserEngineManager.Shutdown(); } catch { /* 回收失败不影响退出 */ }

                // ★ P2-19：AppLogFiles 是"单后台写线程 + 队列"，进程直接退出会丢掉最后一批
                //   （工具事件 / 审批 / 结局）。必须显式排空。
                Core.Helpers.AppLogFiles.FlushAll();
            }
            log("已退出");
            return 0;
        }
        catch (Exception ex)
        {
            log("✘ 启动失败：" + ex);
            return 1;
        }
    }
}
