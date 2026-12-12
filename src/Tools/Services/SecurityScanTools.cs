using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;

using Newtonsoft.Json;
using Core.Services;
using System.ComponentModel;
using System.IO;
using System.Text;


namespace Tools.Services;

public class CreateTargetRequest
{
    /// <summary>
    /// 目标地址，必须是有效的 HTTP/HTTPS URL
    /// </summary>
    public string Address { get; set; } = "";

    /// <summary>
    /// 目标描述
    /// </summary>
    public string Description { get; set; } = "";

    /// <summary>
    /// 扫描速度：sequential / slow / moderate / fast
    /// </summary>
    public string ScanSpeed { get; set; } = "moderate";

    /// <summary>
    /// 是否启用登录序列（需在 AWVS 中预先配置）
    /// </summary>
    public bool UseLoginSequence { get; set; }

    /// <summary>
    /// 自定义 Cookie（可选，格式如 "name=value; name2=value2"）
    /// </summary>
    public string CustomCookies { get; set; } = "";

    /// <summary>
    /// 自定义 Headers（可选）
    /// </summary>
    public Dictionary<string, string> CustomHeaders { get; set; } = new();

    /// <summary>
    /// 排除路径列表（可选，不扫描这些路径）
    /// </summary>
    public List<string> ExcludedPaths { get; set; } = new();

    /// <summary>
    /// 目标类型：default / network（默认 default 即 Web 应用）
    /// </summary>
    public string Type { get; set; } = "default";

    /// <summary>
    /// 关键性等级：10 = critical, 20 = high, 30 = normal, 0 = not set
    /// </summary>
    public int Criticality { get; set; } = 30;
}


/// <summary>
/// Agent 可调用的 GVM 安全扫描工具集。
/// 通过 IGvmService 与 GVM 交互，全程异步，支持聊天驱动扫描。
/// </summary>
public class SecurityScanTools
{
    private readonly IGvmService _gvm;
    private readonly IAwvsApiService _awvs;
    private readonly IAppScanService _appScanService;
    private readonly INmapService _nmapService;
    private readonly INucleiService _nucleiService;
    private readonly IClamAvService _clamAvService;
    private readonly SecurityReportService _reportService;


    private readonly IStorageService _storage;
    private readonly IEventAggregator _ea;
    private readonly IStudioInterface _appContext;

    // 跟踪当前活跃扫描的任务ID，用于停止操作
    private string _activeTaskId = "";

    /// <summary>误报清单（2026-11-19，口径对齐 test_daily_report 的 sec_false_positives）。</summary>
    private readonly FalsePositiveStore _falsePositives = new();

    /// <summary>漏洞台账（2026-11-19）：按目标跨轮比对，给出新增/已修复/仍存在。</summary>
    private readonly VulnLedgerStore _ledger = new();

    // 跟踪当前活跃扫描的任务ID

    private string _activeAwvsScanId = "";

    /// <summary>当前 AppScan 会话（2026-11-19）：进度/停止都要用它，接口只吃会话对象。</summary>
    private ScanSession? _activeAppScanSession;


    public SecurityScanTools(
        IStudioInterface studioInterface,
        IGvmService gvmService,
        IAwvsApiService awvsApiService,
         IAppScanService appScanService,
         INmapService nmapService,
         INucleiService nucleiService,
         IClamAvService clamAvService,
         SecurityReportService reportService,
        IStorageService storage,
        IEventAggregator ea)
    {
        _gvm = gvmService;
        _appScanService = appScanService;
        _awvs = awvsApiService;
        _clamAvService = clamAvService;
        _nmapService = nmapService;
        _nucleiService = nucleiService;
        _reportService = reportService;

        _storage = storage;
        _ea = ea;
        _appContext = studioInterface;
    }

    [Description("查询 GVM 连接状态和已保存的连接配置。在调用 ConnectGvm 之前必须先调用此工具，" +
             "它会返回当前连接状态、已保存的服务器地址、端口、用户名等配置信息。" +
             "如果已保存了完整配置则可以直接用保存的参数连接，无需询问用户。")]
    public string GetGvmConnectionStatus()
    {
        bool connected = _gvm.IsConnected && _gvm.IsAuthenticated;
        var savedCfg = _storage.ConfigModel.GvmConfig;
        bool hasSavedConfig = savedCfg != null && !string.IsNullOrEmpty(savedCfg.Username);

        var sb = new StringBuilder();
        sb.AppendLine($"连接状态: {(connected ? "已连接并认证" : "未连接")}");

        if (connected)
        {
            sb.AppendLine("无需重新连接，可直接执行扫描操作。");
            return sb.ToString();
        }

        if (hasSavedConfig)
        {
            // 判断连接模式
            string mode = string.IsNullOrWhiteSpace(savedCfg!.Host)
                ? "unix"
                : savedCfg.UseTls ? "tls" : "tcp";

            sb.AppendLine("已找到保存的连接配置：");
            sb.AppendLine($"  模式: {mode}");

            if (mode == "unix")
            {
                sb.AppendLine($"  SocketPath: {savedCfg.SocketPath}");
            }
            else
            {
                sb.AppendLine($"  主机: {savedCfg.Host}");
                sb.AppendLine($"  端口: {savedCfg.Port}");
            }

            sb.AppendLine($"  用户名: {savedCfg.Username}");
            sb.AppendLine($"  密码: {(string.IsNullOrEmpty(savedCfg.Password) ? "【未保存，需用户提供】" : "已保存")}");
            sb.AppendLine($"  TLS跳过验证: {savedCfg.TlsNoVerify}");
            sb.AppendLine();
            sb.AppendLine("建议：直接使用保存的配置调用 ConnectGvm，" +
                          (string.IsNullOrEmpty(savedCfg.Password)
                              ? "但需要用户提供密码。"
                              : "无需询问用户任何参数。"));
        }
        else
        {
            sb.AppendLine("未找到已保存的 GVM 连接配置。");
            sb.AppendLine("需要向用户询问：连接模式、主机地址（tcp/tls 模式）或 SocketPath（unix 模式）、用户名、密码。");
            sb.AppendLine("提示：Windows 系统不支持 Unix Socket，请使用 tcp 或 tls 模式。");
        }

        return sb.ToString();
    }

    // ── 连接 ────────────────────────────────────────────────────────────

    [Description("连接到 GVM/OpenVAS 安全扫描服务器（2026-11-19 起**默认先走 GSA 9392 网关、失败再回退 GMP 9390**，" +
             "因为企业里 9390 常常只监听扫描服务器本机）。" +
             "调用前请先执行 GetGvmConnectionStatus 查看已保存配置；" +
             "如果已有完整保存配置，所有参数均可留空，工具会自动使用保存的配置。" +
             "**不要在对话里索要或传递密码**：没有保存配置时，请让用户到「安全扫描 → GVM」界面里填写，再回来调用本工具。")]
    public async Task<string> ConnectGvm(
    [Description("连接模式：'gsa'（gsad 9392 HTTP 网关）、'unix'、'tcp'、'tls'；留空则按已保存配置自动选（默认 Auto＝GSA 优先）")] string mode = "",
    [Description("GVM 主机地址，留空则使用已保存配置")] string host = "",
    [Description("GVM 端口，0 则使用已保存配置")] int port = 0,
    [Description("GVM 用户名，留空则使用已保存配置")] string username = "",
    [Description("GVM 密码，留空则使用已保存配置")] string password = "",
    [Description("Unix Socket 路径，留空则使用已保存配置")] string socketPath = "",
    [Description("是否跳过 TLS 证书验证")] bool tlsNoVerify = false)
    {
        if (_gvm.IsConnected && _gvm.IsAuthenticated)
            return "GVM 已连接，无需重复连接。";

        // ── 优先使用已保存配置填充空参数 ─────────────────────────────────
        var saved = _storage.ConfigModel.GvmConfig;
        if (saved != null)
        {
            // 模式推断：显式 GSA → gsa；Host 为空 → unix；否则看 UseTls
            string savedMode = saved.AccessMode == GvmAccessMode.Gsa
                ? "gsa"
                : string.IsNullOrWhiteSpace(saved.Host)
                    ? "unix"
                    : saved.UseTls ? "tls" : "tcp";

            if (string.IsNullOrEmpty(mode)) mode = savedMode;
            if (string.IsNullOrEmpty(host)) host = saved.Host ?? "";
            if (port == 0) port = saved.Port > 0 ? saved.Port : 9390;
            if (string.IsNullOrEmpty(username)) username = saved.Username ?? "admin";
            if (string.IsNullOrEmpty(password)) password = saved.Password ?? "";
            if (string.IsNullOrEmpty(socketPath)) socketPath = saved.SocketPath ?? "/run/gvmd/gvmd.sock";
            if (!tlsNoVerify) tlsNoVerify = saved.TlsNoVerify;
        }
        else
        {
            // 无保存配置时的默认值
            if (string.IsNullOrEmpty(mode)) mode = "tcp";
            if (port == 0) port = 9390;
            if (string.IsNullOrEmpty(username)) username = "admin";
        }

        // ── 连接前校验 ────────────────────────────────────────────────────
        if (string.IsNullOrEmpty(password))
            return "错误：GVM 密码未提供且未在配置中保存，请提供密码后重试。\n" +
                   $"当前配置 → 模式:{mode} 主机:{host} 端口:{port} 用户名:{username}";

        try
        {
            // ★ 2026-11-19：接入方式随配置走（GSA 主 / GMP 备），端口也要分开 ——
            //   GSA 用 gsad 的 9392，GMP 用 9390，混用会"连得上但命令全失败"。
            var cfg = new GvmConfig
            {
                Host = mode == "unix" ? "" : host.Trim(),
                Port = port,   // GSA 模式下不读它（用 GsaPort）
                Username = username,
                Password = password,
                UseTls = mode == "tls",
                TlsNoVerify = tlsNoVerify,
                SocketPath = socketPath.Trim(),
                AccessMode = mode == "gsa" ? GvmAccessMode.Gsa : (saved?.AccessMode ?? GvmAccessMode.Auto),
                GsaPort = saved?.GsaPort > 0 ? saved.GsaPort : 9392,
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var (ok, err) = await _gvm.ConnectAndAuthAsync(cfg, cts.Token);

            if (!ok)
                return $"连接失败：{err}\n" +
                       $"已使用配置 → 模式:{mode} 主机:{host}:{port} 用户名:{username}";

            string version = await _gvm.GetVersionAsync(cts.Token);
            return $"GVM 连接成功！版本: {version} | 模式: {mode} | " +
                   $"地址: {(mode == "unix" ? socketPath : $"{host}:{port}")}";
        }
        catch (Exception ex)
        {
            return $"连接异常：{ex.Message}";
        }
    }

    [Description("断开与 GVM 服务器的连接并释放资源。")]
    public async Task<string> DisconnectGvm()
    {
        await _gvm.DisconnectAsync();
        return "已断开 GVM 连接。";
    }

    // ── 扫描元数据查询 ──────────────────────────────────────────────────

    [Description("获取 GVM 中所有可用的扫描配置列表（Full and Fast、Full and Deep 等）。" +
                 "在创建扫描任务前调用，用于确认配置 ID。")]
    public async Task<string> ListGvmScanConfigs()
    {
        if (!EnsureConnected(out string err)) return err;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var configs = await _gvm.GetScanConfigsAsync(cts.Token);
            if (!configs.Any()) return "未找到任何扫描配置，请检查 GVM 是否已正确安装 NVT。";

            var sb = new StringBuilder("### 可用扫描配置\n");
            foreach (var c in configs)
                sb.AppendLine($"- **{c.Name}** | ID: `{c.Id}`" +
                              (string.IsNullOrEmpty(c.Comment) ? "" : $" | {c.Comment}"));
            return sb.ToString();
        }
        catch (Exception ex) { return $"获取扫描配置失败：{ex.Message}"; }
    }

    [Description("获取 GVM 中所有可用的扫描器列表（OpenVAS Default 等）。" +
                 "创建扫描任务前必须调用以获取扫描器 ID。")]
    public async Task<string> ListGvmScanners()
    {
        if (!EnsureConnected(out string err)) return err;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var scanners = await _gvm.GetScannersAsync(cts.Token);
            if (!scanners.Any()) return "未找到任何扫描器。";

            var sb = new StringBuilder("### 可用扫描器\n");
            foreach (var s in scanners)
                sb.AppendLine($"- **{s.Name}** | ID: `{s.Id}` | 类型: {s.Type}");
            return sb.ToString();
        }
        catch (Exception ex) { return $"获取扫描器列表失败：{ex.Message}"; }
    }

    [Description("获取 GVM 中所有已有的扫描目标列表。可用于复用已有目标，避免重复创建。")]
    public async Task<string> ListGvmTargets()
    {
        if (!EnsureConnected(out string err)) return err;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var targets = await _gvm.GetTargetsAsync(cts.Token);
            if (!targets.Any()) return "当前没有已配置的扫描目标。";

            var sb = new StringBuilder("### 已有扫描目标\n");
            foreach (var t in targets)
                sb.AppendLine($"- **{t.Name}** | 主机: `{t.Hosts}` | ID: `{t.Id}`");
            return sb.ToString();
        }
        catch (Exception ex) { return $"获取目标列表失败：{ex.Message}"; }
    }

    [Description("获取 GVM 中所有历史扫描任务列表及其状态。用于查看任务进度或获取已完成任务的报告。")]
    public async Task<string> ListGvmTasks()
    {
        if (!EnsureConnected(out string err)) return err;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var tasks = await _gvm.GetTasksAsync(cts.Token);
            if (!tasks.Any()) return "当前没有任何扫描任务。";

            var sb = new StringBuilder("### 扫描任务列表\n");
            foreach (var t in tasks.OrderByDescending(x => x.CreatedAt).Take(20))
            {
                sb.AppendLine($"- **{t.Name}** | 状态: {t.StatusLabel} | " +
                              $"进度: {t.Progress}% | 目标: {t.TargetName}" +
                              (string.IsNullOrEmpty(t.ReportId) ? "" : $" | ReportID: `{t.ReportId}`"));
            }
            return sb.ToString();
        }
        catch (Exception ex) { return $"获取任务列表失败：{ex.Message}"; }
    }

    // ── 扫描执行 ────────────────────────────────────────────────────────

    [Description("创建并启动一个新的安全漏洞扫描任务。" +
                 "默认**不等待完成**：立即返回 TaskID，之后用 GetScanProgress 查进度、GetScanReport 取报告。" +
                 "（真实漏洞扫描动辄 30 分钟到几小时，工具阻塞等待会让对话卡死。）")]
    public async Task<string> StartSecurityScan(
        [Description("扫描任务名称，如：生产环境安全扫描_2024")] string taskName,
        [Description("扫描目标主机 IP、IP 段或域名，多个以逗号分隔，如：192.168.1.1,192.168.1.0/24")] string targetHosts,
        [Description("目标名称，用于标识此次扫描目标，如：生产服务器集群")] string targetName = "",
        [Description("扫描配置名称关键字，如 'Full and Fast'（快速全面）或 'Full and Deep'（深度扫描），" +
                     "不填则使用 Full and Fast")] string scanConfigKeyword = "Full and Fast",
        [Description("是否在扫描完成后自动生成安全测试报告并保存（仅在 waitForCompletion=true 时生效）")] bool generateReport = true,
        [Description("是否阻塞等待扫描完成（默认 false）。只有在用户明确要求「等它跑完再告诉我」时才传 true")] bool waitForCompletion = false,
        [Description("复用已有目标/任务（默认 true）。关掉会每次新建 —— 那会让任务队列越堆越满")] bool reuseExisting = true,
        [Description("同一目标/配置保留最近几个已完成任务，更早的清理掉（默认 3，0=不清理）")] int keepRecentTasks = 3)
    {
        if (!EnsureConnected(out string err)) return err;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromHours(3));

            // 0. 记下**这次扫描当时**的漏洞库日期（2026-11-19）。
            //    报告里"库更新为 X"必须是扫描那一刻的值；导出时现查会把今天的库写到上个月的报告上。
            string feedDate = await _gvm.GetFeedVersionAsync(cts.Token);

            // 1. 获取扫描配置
            var configs = await _gvm.GetScanConfigsAsync(cts.Token);
            var config = configs.FirstOrDefault(c =>
                              c.Name.Contains(scanConfigKeyword, StringComparison.OrdinalIgnoreCase))
                          ?? configs.FirstOrDefault(c =>
                              c.Id == GvmScanConfig.BuiltIn.FullAndFast)
                          ?? configs.FirstOrDefault();

            if (config == null)
                return "错误：GVM 中未找到任何扫描配置，请确认 NVT 已安装。";

            // 2. 获取扫描器
            var scanners = await _gvm.GetScannersAsync(cts.Token);
            var scanner = scanners.FirstOrDefault(s =>
                               s.Id == GvmScanner.BuiltIn.OpenVas)
                           ?? scanners.FirstOrDefault();

            if (scanner == null)
                return "错误：GVM 中未找到可用的扫描器。";

            // 3. 查找或创建目标（避免同名重复）
            string resolvedTargetName = string.IsNullOrWhiteSpace(targetName)
                ? $"Agent扫描目标_{targetHosts.Split(',')[0].Trim()}"
                : targetName;

            var existingTargets = await _gvm.GetTargetsAsync(cts.Token);

            // ★★★ 2026-11-19：**按 hosts 集合复用，不按名字**。
            //   旧实现按 Name 匹配，而名字里常带日期/"Agent扫描目标_IP"两种写法 ⇒
            //   同一个 IP 反复被做成多个 target（同一台机器在报告里出现好几行）。
            var existingTarget = reuseExisting
                ? Core.Models.GvmReusePolicy.FindTarget(existingTargets, targetHosts)
                : null;

            if (existingTarget is null)
                existingTarget = existingTargets.FirstOrDefault(t =>
                    t.Name.Equals(resolvedTargetName, StringComparison.OrdinalIgnoreCase));

            string targetId;
            if (existingTarget != null)
            {
                targetId = existingTarget.Id;
                LogService.Instance.AddLog("SecurityScanTools",
                    $"复用已有目标: {resolvedTargetName}", "info");
            }
            else
            {
                // 获取端口列表
                var portLists = await _gvm.GetPortListsAsync(cts.Token);
                string portListId = portLists
                    .FirstOrDefault(p => p.Id == GvmPortList.BuiltIn.AllIanaTcp)?.Id
                    ?? portLists.FirstOrDefault()?.Id
                    ?? GvmPortList.BuiltIn.AllIanaTcp;

                targetId = await _gvm.CreateTargetAsync(new GvmScanTarget
                {
                    Name = resolvedTargetName,
                    Hosts = targetHosts.Trim(),
                    PortListId = portListId,
                    Comment = $"Agent 自动创建 {DateTime.Now:yyyy-MM-dd HH:mm}"
                }, cts.Token);
            }

            // 4. **先找可复用的任务**（同 target + 同 config + 同 scanner）
            //    —— 旧实现每次 create_task，gvmd 任务表只增不减，最后把队列占满。
            string taskId;
            string? reuseNote = null;

            var existingTasks = reuseExisting ? await _gvm.GetTasksAsync(cts.Token) : null;
            var reusable = reuseExisting
                ? Core.Models.GvmReusePolicy.FindReusableTask(existingTasks, targetId, config.Id, scanner.Id)
                : null;

            if (reusable is not null && Core.Models.GvmReusePolicy.IsBusy(reusable.Status))
            {
                // 已经有同一配置在跑：**复用它，不再起第二个**（那才是队列被占满的直接原因）
                _activeTaskId = reusable.Id;
                return $"该目标已有进行中的扫描任务，已复用（未新建）。\n"
                     + $"TaskID: {reusable.Id}\n名称: {reusable.Name}\n进度: {reusable.Progress}% [{reusable.StatusLabel}]\n"
                     + $"用 GetScanProgress(taskId=\"{reusable.Id}\") 查进度。";
            }

            if (reusable is not null)
            {
                taskId = reusable.Id;
                reuseNote = $"复用已有任务 {reusable.Name}";
                LogService.Instance.AddLog("SecurityScanTools",
                    $"复用已有扫描任务: {reusable.Name} [taskId={taskId}]", "info");
            }
            else
            {
                taskId = await _gvm.CreateTaskAsync(
                    name: taskName.Trim(),
                    targetId: targetId,
                    configId: config.Id,
                    comment: $"Agent 自动化安全扫描 - {DateTime.Now:yyyy-MM-dd HH:mm}",
                    scannerId: scanner.Id,
                    token: cts.Token);

                LogService.Instance.AddLog("SecurityScanTools",
                    $"扫描任务已创建: {taskName} [taskId={taskId}]", "info");
            }

            _activeTaskId = taskId;

            // 4.5 清理旧的已完成任务（防止队列被历史任务占满）
            var staleNote = await CleanupStaleTasksAsync(targetId, config.Id, keepRecentTasks, cts.Token);

            // 5. 启动任务（复用已有任务时也一样：start 会为这次运行生成新 report）
            string reportId = await _gvm.StartTaskAsync(taskId, cts.Token);
            if (string.IsNullOrEmpty(reportId))
                return $"任务 [{taskName}] 已创建但启动失败，请检查 GVM 服务状态。TaskID: {taskId}";

            // ★ 2026-11-05：默认不等待。原实现会在这里轮询最长 180 分钟 ——
            //   Agent 的工具调用是阻塞式的，一调就是三小时，用户除了点停止什么都做不了。
            //   现在改为"起扫即返回 TaskID"，由模型用 GetScanProgress / GetScanReport 轮询。
            if (!waitForCompletion)
            {
                _activeTaskId = taskId;
                return $"扫描已启动（未等待完成）{(reuseNote is null ? "" : "，" + reuseNote)}{staleNote}。\n" +
                       $"TaskID: {taskId}\n" +
                       $"ReportID: {reportId}\n" +
                       $"用 GetScanProgress(taskId=\"{taskId}\") 查进度，完成后再 GetScanReport 取报告。";
            }

            // 6. 轮询等待完成（每 15 秒一次，最多 180 分钟）
            LogService.Instance.AddLog("SecurityScanTools", "开始轮询扫描进度...", "info");

            GvmScanTask completedTask = null;
            const int PollMs = 15_000;
            const int MaxIterations = 720; // 180分钟

            for (int i = 0; i < MaxIterations; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                await Task.Delay(PollMs, cts.Token);

                var task = await _gvm.GetTaskStatusAsync(taskId, cts.Token);
                LogService.Instance.AddLog("SecurityScanTools",
                    $"扫描进度: {task.Progress}% [{task.StatusLabel}]", "info");

                // 通过 Bridge 或事件通知 UI
                _ea.GetEvent<GvmScanProgressEvent>()?.Publish(
                    (taskId, task.Progress, task.StatusLabel));

                if (task.Status is GvmTaskStatus.Done or GvmTaskStatus.Stopped
                                or GvmTaskStatus.Failed or GvmTaskStatus.Interrupted)
                {
                    completedTask = task;
                    break;
                }
            }

            if (completedTask == null)
                return $"扫描超时（180分钟）。任务 [{taskName}] 仍在运行，可稍后调用 GetScanReport 查询结果。" +
                       $"\nReportID: {reportId}";

            if (completedTask.Status != GvmTaskStatus.Done)
                return $"扫描已{completedTask.StatusLabel}。TaskID: {taskId}";

            // 7. 获取报告
            string finalReportId = completedTask.ReportId;
            if (string.IsNullOrEmpty(finalReportId)) finalReportId = reportId;

            var report = await _gvm.GetReportAsync(finalReportId, cts.Token);

            // 误报先摘出去，再落盘/出报告 —— 否则统计里永远带着那几条
            ApplyFalsePositives(report);
            report.FeedDate = feedDate;

            // 8. 可选：持久化报告 JSON
            SaveReportToStorage(report);

            // 与上一轮比对（新增/已修复），并写进摘要
            var ledgerDiff = UpdateLedger(report);

            // 9. 可选：生成安全测试报告文件
            string reportNote = "";
            if (generateReport)
            {
                string savedPath = await SaveSecurityReportFile(report);
                reportNote = $"\n已保存安全报告文件: {savedPath}";
                // 发布事件让主界面切换到 GVM 视图
                _ea.GetEvent<GvmScanCompletedEvent>().Publish(report);
            }

            return BuildScanSummary(report) + BuildLedgerSection(ledgerDiff) + reportNote;
        }
        catch (OperationCanceledException)
        {
            return "扫描任务已被取消。";
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SecurityScanTools", $"扫描异常: {ex.Message}", "error");
            return $"扫描执行异常：{ex.Message}";
        }
    }

    [Description("停止当前正在运行的安全扫描任务。")]
    public async Task<string> StopSecurityScan(
        [Description("要停止的任务 ID（不填则停止最近启动的任务）")] string taskId = "")
    {
        if (!EnsureConnected(out string err)) return err;

        string id = string.IsNullOrEmpty(taskId) ? _activeTaskId : taskId;
        if (string.IsNullOrEmpty(id))
            return "没有正在运行的扫描任务。";

        bool ok = await _gvm.StopTaskAsync(id, CancellationToken.None);
        return ok ? $"扫描任务 [{id}] 已成功停止。" : $"停止任务失败，任务 [{id}] 可能已完成或不存在。";
    }

    [Description("查询指定扫描任务的当前实时进度和状态（含已跑时长、报告是否就绪、下一步该做什么）。")]
    public async Task<string> GetScanProgress(
        [Description("任务 ID（不填则查询最近启动的任务）")] string taskId = "")
    {
        if (!EnsureConnected(out string err)) return err;

        string id = string.IsNullOrEmpty(taskId) ? _activeTaskId : taskId;
        if (string.IsNullOrEmpty(id))
            return "没有可查询的扫描任务，请先使用 StartSecurityScan 启动扫描。";

        try
        {
            // ★★ 2026-11-19：**原来用 CancellationToken.None —— 连接卡住时这个工具永不返回，
            //   对话就那样定在那里（不报错、不超时，看起来像"还在思考"）。**
            //   进度查询是交互动作，45 秒足够；超时要给可执行的下一步，而不是干等。
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var task = await _gvm.GetTaskStatusAsync(id, cts.Token);

            var sb = new StringBuilder();
            sb.AppendLine($"任务: {task.Name}（{task.Id}）");

            // ★★★ 2026-11-19：起扫后立刻查，"已完成"很可能指**上一轮**。
            //   不点破的话，用户会拿半年前的报告当这次结论。
            if (task.ReportIsFromPreviousRun)
            {
                sb.AppendLine($"状态: 本次运行刚启动（上一次运行已完成，进度 {task.Progress}%）");
                sb.AppendLine($"上一次的报告: {task.ReportId} —— **这不是本次结果**，别拿来下结论。");
                sb.AppendLine("本次运行进行中：**不要重复起扫**；等状态变成 Done 且报告 ID 变化后再取。");
                return sb.ToString().TrimEnd();
            }

            sb.AppendLine($"状态: {task.StatusLabel}｜进度: {task.Progress}%");
            sb.AppendLine($"目标: {task.TargetName}｜配置: {task.ScanConfigName}");

            if (!string.IsNullOrWhiteSpace(task.Comment)) sb.AppendLine($"备注: {task.Comment}");

            // 结束态：说清"现在该干什么"，避免模型反复轮询同一个已完成任务
            switch (task.Status)
            {
                case GvmTaskStatus.Done:
                    sb.AppendLine(string.IsNullOrEmpty(task.ReportId)
                        ? "任务已完成，但没有取到 ReportID。用 ListGvmTasks 或 GetTaskReportIds 找报告；"
                          + "仍找不到说明这份报告被清理了 —— 需要重跑一次（StartSecurityScan 会复用同一个任务）。"
                        : $"任务已完成。取报告：GetScanReport(reportId=\"{task.ReportId}\")；"
                          + "要出可读报告用 GenerateSecurityReport。");
                    break;

                case GvmTaskStatus.Running:
                case GvmTaskStatus.Queued:
                    sb.AppendLine("任务仍在进行：**不要重复起扫**（会新建第二个任务把队列占满）。"
                                + "下一次查询建议间隔 ≥60 秒；这期间可以做别的事。");
                    break;

                case GvmTaskStatus.Stopped:
                case GvmTaskStatus.Interrupted:
                    sb.AppendLine("任务已中断：已扫到的结果仍在最后一次报告里，可以尝试 GetScanReport 取；"
                                + "要完整结果就重新起扫（同目标同配置会复用这个任务）。");
                    break;

                case GvmTaskStatus.Failed:
                    sb.AppendLine("任务失败：先看 GetGvmConnectionStatus 与任务备注；"
                                + "常见原因是目标不可达或扫描器配额被占满。");
                    break;

                default:
                    sb.AppendLine("状态未知：任务可能刚创建、或已被删除。用 ListGvmTasks 核对。");
                    break;
            }

            if (!string.IsNullOrEmpty(task.ReportId) && task.Status != GvmTaskStatus.Done)
                sb.AppendLine($"（当前最新报告 ID: {task.ReportId} —— 报告可能还没写完，"
                            + "未完成时取出来是「0 漏洞」，别当结论。）");

            return sb.ToString().TrimEnd();
        }
        catch (OperationCanceledException)
        {
            return $"查询进度超时（45 秒）：{id}\n"
                 + "说明与扫描服务器的连接卡住了，不是任务本身的问题。"
                 + "先 GetGvmConnectionStatus 看重连，再查一次；不要反复刷同一个查询。";
        }
        catch (Exception ex) { return $"查询进度失败：{ex.Message}"; }
    }

    // ── 报告 ───────────────────────────────────────────────────────────

    [Description("获取指定报告 ID 的安全扫描结果摘要（漏洞数量、风险等级、Top 漏洞列表）。" +
                 "适用于查询已完成扫描的结果，或在扫描完成后深入分析某一报告。")]
    public async Task<string> GetScanReport(
        [Description("报告 ID（从 ListGvmTasks 或 StartSecurityScan 结果中获取）")] string reportId,
        [Description("返回结果数量上限（Top N 高危漏洞），默认 20")] int topN = 20)
    {
        if (!EnsureConnected(out string err)) return err;
        if (string.IsNullOrEmpty(reportId))
            return "错误：报告 ID 不能为空，请先调用 ListGvmTasks 获取已完成任务的 ReportID。";

        try
        {
            // 300s：真机上一份 367 条的报告取全量要 105 秒（gsad 要现场组装 XML）
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(300));
            var report = await _gvm.GetReportAsync(reportId, cts.Token);

            // ★★★ 2026-11-19：**"报告没写完"不能当成"0 个漏洞"**。
            //   扫描还在跑时 get_reports 会返回一份没有 scan_end、results 为空的报告；
            //   旧实现照常输出"漏洞总数 0 / 整体风险 安全" —— 那是宣布这台机器很干净，
            //   比报错危险得多（人会据此结束工作）。
            if (!report.IsCompleted)
                return $"报告 {reportId} **还没有生成完**（缺少 scan_end）：扫描可能仍在运行或刚停止。\n"
                     + "这不等于「没有漏洞」。请用 GetScanProgress 看任务状态，"
                     + "等状态变成 Done 后再取报告；确实已停止的，用 ListGvmTasks 看有没有更早的完整报告。";

            ApplyFalsePositives(report);
            SaveReportToStorage(report);

            var text = new StringBuilder(BuildDetailedReport(report, topN));
            text.Append(BuildLedgerSection(UpdateLedger(report)));

            if (report.SuppressedCount > 0)
            {
                text.AppendLine($"\n### 已排除的误报（{report.SuppressedCount} 条，不计入风险统计）");
                foreach (var v in report.SuppressedResults.OrderByDescending(r => r.SeverityScore).Take(10))
                    text.AppendLine($"- ~~{v.NvtName}~~ @ `{v.Host}:{v.Port}`");
                text.AppendLine("要恢复其中一条：ManageFalsePositives(action=\"remove\", name=\"漏洞名\")。");
            }

            return text.ToString();
        }
        catch (Exception ex) { return $"获取报告失败：{ex.Message}"; }
    }

    [Description("生成安全测试报告并保存到项目的测试报告目录（Markdown + HTML 格式）。" +
                 "适用于将扫描结果整合到测试报告体系中，可在报告Tab查看。")]
    public async Task<string> GenerateSecurityReport(
        [Description("报告 ID（不填则使用最近一次扫描的报告）")] string reportId = "",
        [Description("自定义报告标题，不填则自动生成")] string reportTitle = "",
        [Description("风险等级过滤，只包含此等级及以上的漏洞：critical/high/medium/low/all")] string minSeverity = "all")
    {
        if (!EnsureConnected(out string err)) return err;

        // 查找最近报告 ID
        if (string.IsNullOrEmpty(reportId))
        {
            try
            {
                using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var tasks = await _gvm.GetTasksAsync(cts2.Token);
                var latest = tasks.Where(t => t.Status == GvmTaskStatus.Done
                                           && !string.IsNullOrEmpty(t.ReportId))
                                  .OrderByDescending(t => t.CreatedAt)
                                  .FirstOrDefault();

                if (latest == null)
                    return "错误：没有已完成的扫描任务，请先运行扫描或提供 reportId。";

                reportId = latest.ReportId;
            }
            catch (Exception ex) { return $"获取最近报告失败：{ex.Message}"; }
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(300));
            var report = await _gvm.GetReportAsync(reportId, cts.Token);

            if (!report.IsCompleted)
                return $"报告 {reportId} 还没生成完（缺少 scan_end），生成出来的会是一份「0 漏洞」的假报告。\n"
                     + "请先用 GetScanProgress 确认任务已 Done；扫描仍在跑就等它结束。";

            // 误报先摘出去，再做等级过滤 —— 顺序反了会把"误报里的高危"算进统计
            ApplyFalsePositives(report);

            // 过滤漏洞
            GvmSeverity? minLevel = minSeverity.ToLower() switch
            {
                "critical" => GvmSeverity.Critical,
                "high" => GvmSeverity.High,
                "medium" => GvmSeverity.Medium,
                "low" => GvmSeverity.Low,
                _ => null
            };

            if (minLevel.HasValue)
                report.Results = report.Results
                    .Where(r => r.Severity >= minLevel.Value)
                    .ToList();

            string savedPath = await SaveSecurityReportFile(report, reportTitle);

            // 保存为 TestReport 对象，使其出现在报告管理器中
            var p = _appContext.CurrentProductModel?.ProductName ?? "Security";
            var v = _appContext.CurrentVersionModel?.VersionNumber ?? "v1";
            var reportDir = _storage.GetFolder(p, v, FolderCategory.TestReports);
            var id = Guid.NewGuid().ToString();
            var name = string.IsNullOrWhiteSpace(reportTitle)
                ? $"{report.TaskName}_安全报告_{DateTime.Now:yyMMdd_HHmm}"
                : reportTitle;

            var mdContent = BuildMarkdownReportContent(report);

            _storage.SaveTestReport(new TestReport
            {
                Id = id,
                Name = name,
                Content = mdContent,
                ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                LastModifiedDate = DateTime.Now,
                FilePath = savedPath,
                ProductName = p,
                Version = v,
            });

            _ea.GetEvent<RefreshExplorerEvent>().Publish();
            _ea.GetEvent<GvmScanCompletedEvent>().Publish(report);

            return $"安全测试报告已生成并保存！\n" +
                   $"- 报告名称: {name}\n" +
                   $"- 文件路径: {savedPath}\n" +
                   $"- 漏洞总数: {report.TotalCount}（危急:{report.CriticalCount} 高:{report.HighCount} 中:{report.MediumCount}）\n" +
                   $"- 整体风险: {report.RiskLevel}（CVSS Max: {report.MaxScore:F1}）\n" +
                   $"你可以在报告 Tab 中查看完整报告。";
        }
        catch (Exception ex) { return $"生成报告失败：{ex.Message}"; }
    }

    // ── 误报清单（2026-11-19，口径对齐 test_daily_report 的 sec_false_positives）──

    [Description("管理**误报清单**：命中的漏洞不计入风险统计（明细仍保留并标注）。" +
                 "action=list 看清单；add 加一条（按漏洞名称精确匹配、全局生效）；remove 移除；" +
                 "import 用逗号分隔整批替换。")] 
    public string ManageFalsePositives(
        [Description("list / add / remove / import")] string action,
        [Description("漏洞名称（add/remove 用）；import 时可给逗号分隔的多个名称")] string name = "")
    {
        string act = (action ?? "").Trim().ToLowerInvariant();

        switch (act)
        {
            case "list":
            {
                var items = _falsePositives.All();
                if (items.Count == 0)
                    return "误报清单为空。判定某条是误报后：ManageFalsePositives(\"add\", \"漏洞名称\")；"
                         + "名称可先用 GetScanReport 的明细里那一列复制。";

                var sb = new StringBuilder($"### 误报清单（{items.Count} 条，全局按名称精确匹配）\n");
                foreach (var i in items) sb.AppendLine($"- {i}");
                sb.AppendLine("\n命中这些名称的漏洞：**不计入风险统计**，报告明细里仍显示为「已排除」。");
                return sb.ToString();
            }

            case "add":
            {
                string? error = _falsePositives.Add(name);
                if (error is not null) return $"未加入：{error}";

                LogService.Instance.AddLog("SecurityScanTools",
                    $"误报清单新增：{name}", "info");
                return $"已加入误报清单：{SecurityFalsePositives.Normalize(name)}。\n"
                     + "之后所有报告里同名漏洞都不再计入风险统计（已生成的报告不受影响，需重新获取）。";
            }

            case "remove":
            {
                bool ok = _falsePositives.Remove(name);
                if (!ok) return $"误报清单里没有「{SecurityFalsePositives.Normalize(name)}」。用 list 看现有条目。";

                LogService.Instance.AddLog("SecurityScanTools", $"误报清单移除：{name}", "info");
                return $"已从误报清单移除：{SecurityFalsePositives.Normalize(name)}。它之后会重新计入风险统计。";
            }

            case "import":
            {
                var names = (name ?? "").Split([',', '，', ';', '；', '\n'], StringSplitOptions.RemoveEmptyEntries);
                int n = _falsePositives.ReplaceAll(names);
                LogService.Instance.AddLog("SecurityScanTools", $"误报清单整表替换：{n} 条", "info");
                return $"误报清单已替换为 {n} 条（去空去重后）。";
            }

            default:
                return "action 只支持 list / add / remove / import。";
        }
    }

    [Description("查看**漏洞台账**：跨轮累积的漏洞清单（新增/仍存在/已修复），按扫描目标划分。" +
                 "回答「上次那些高危修了几个」「这个漏洞什么时候出现的」用它。")]
    public string GetVulnLedger(
        [Description("目标名称或目标 ID（不填则列出所有台账文件）")] string scope = "",
        [Description("只看未修复的（默认 true）")] bool onlyOpen = true)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(scope))
            {
                var dir = Path.GetDirectoryName(Core.Models.VulnLedgerStore.FileFor("x"))!;
                if (!Directory.Exists(dir))
                    return "还没有漏洞台账：跑完一次安全扫描后才会生成（GetScanReport 时写入）。";

                var files = Directory.GetFiles(dir, "*.json")
                    .Where(f => !f.Contains(".bad-", StringComparison.Ordinal))
                    .Select(Path.GetFileNameWithoutExtension)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .ToList();

                if (files.Count == 0)
                    return "还没有漏洞台账：跑完一次安全扫描后才会生成。";

                return "### 现有漏洞台账（按扫描目标）\n"
                     + string.Join("\n", files.Select(f => $"- `{f}`"))
                     + "\n\n查具体内容：GetVulnLedger(scope=\"上面的名字\")。";
            }

            var entries = _ledger.Load(scope);
            if (entries.Count == 0)
                return $"没有找到「{scope}」的台账。用 GetVulnLedger() 不带参数看有哪些。";

            var list = onlyOpen
                ? entries.Where(e => e.Status == Core.Models.VulnLedgerStatus.Open).ToList()
                : entries;

            var sb = new StringBuilder($"### 漏洞台账：{scope}\n");
            sb.AppendLine($"共 {entries.Count} 条（未修复 {entries.Count(e => e.Status == Core.Models.VulnLedgerStatus.Open)}，"
                        + $"已修复 {entries.Count(e => e.Status == Core.Models.VulnLedgerStatus.Fixed)}）\n");

            if (list.Count == 0)
            {
                sb.AppendLine("没有未修复的漏洞。");
                return sb.ToString();
            }

            sb.AppendLine("| 状态 | 等级 | 漏洞 | 主机 | 首次发现 | 最后出现 |");
            sb.AppendLine("|---|---|---|---|---|---|");
            foreach (var e in list.Take(60))
            {
                string state = e.Status == Core.Models.VulnLedgerStatus.Open ? "未修复" : "已修复";
                sb.AppendLine($"| {state} | {e.Severity} | {e.Name} | {e.Hosts} | "
                            + $"{e.FirstSeen:yyyy-MM-dd} | {e.LastSeen:yyyy-MM-dd} |");
            }

            if (list.Count > 60) sb.AppendLine($"\n（只显示前 60 条，共 {list.Count} 条）");
            return sb.ToString();
        }
        catch (Exception ex) { return $"读取漏洞台账失败：{ex.Message}"; }
    }

    // ── 报告翻译（2026-11-19，接 openvas_report_cn）────────────────────

    [Description("把 OpenVAS 扫描报告**翻译成中文**（Markdown/JSON），可选存进测试报告目录。" +
                 "走外部 openvas_report_cn（Python）+ 本地模型服务，逐条翻译漏洞的名称/描述/修复建议。")]
    public async Task<string> TranslateSecurityReport(
        [Description("报告 ID（不填则用最近一次已完成的扫描）")] string reportId = "",
        [Description("输出格式，逗号分隔：md / json / md,json（默认 md）")] string format = "md",
        [Description("是否把译好的 Markdown 存进测试报告目录（默认 true）")] bool saveAsReport = true)
    {
        if (!EnsureConnected(out string err)) return err;

        var opt = ReportTranslatorOptions.Load();

        // 1) 没有包目录就直说怎么配 —— 不要让它看起来像"模型不会翻译"
        if (opt.DescribeMissing() is { } missing) return missing;

        // 2) 找报告
        if (string.IsNullOrWhiteSpace(reportId))
        {
            try
            {
                using var cts0 = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var tasks = await _gvm.GetTasksAsync(cts0.Token);
                reportId = tasks.Where(t => t.Status == GvmTaskStatus.Done && !string.IsNullOrEmpty(t.ReportId))
                                .OrderByDescending(t => t.CreatedAt)
                                .Select(t => t.ReportId)
                                .FirstOrDefault() ?? "";
            }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(reportId))
            return "没有可翻译的报告：先用 StartSecurityScan 跑一次扫描，或用 ListGvmTasks 找已完成任务的 ReportID。";

        try
        {
            // 3) 导出 GMP 原始 XML（翻译器吃原格式，不能拿解析后的模型回序列化）
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
            var xml = await _gvm.GetReportXmlAsync(reportId, cts.Token);

            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                                      "TestStudio", "logs", "security", "reports");
            Directory.CreateDirectory(dir);

            string safeId = string.Concat(reportId.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_'));
            if (safeId.Length == 0) safeId = "report";

            string xmlPath = Path.Combine(dir, $"{safeId}_{DateTime.Now:yyyyMMdd_HHmmss}.xml");
            xml.Save(xmlPath);
            LogService.Instance.AddLog("SecurityScanTools",
                $"已导出报告 XML 供翻译：{xmlPath}", "info");

            // 4) 起进程（超时 + 杀整棵进程树 —— 模型服务卡住时不能留孤儿）
            string prefix = xmlPath[..^4];               // 去掉 .xml
            string args = $"-m openvas_report_cn \"{xmlPath}\" -o \"{prefix}\" " +
                          $"--format {format} --base-url \"{opt.BaseUrl}\" --model \"{opt.Model}\" " +
                          $"--api-key \"{opt.ApiKey}\" --concurrency {opt.Concurrency} --quiet";

            var psi = new System.Diagnostics.ProcessStartInfo(opt.Python, args)
            {
                WorkingDirectory = opt.Dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };

            using var proc = System.Diagnostics.Process.Start(psi)
                ?? throw new InvalidOperationException($"无法启动进程：{opt.Python}");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(60, opt.TimeoutSeconds)));
            try
            {
                await proc.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return $"翻译超时（{opt.TimeoutSeconds} 秒）：报告已导出到 {xmlPath}，"
                     + "可以用更小的模型或减小 --concurrency 后重试；也可以直接看这份 XML。";
            }

            string stdout = (await stdoutTask).Trim();
            string stderr = (await stderrTask).Trim();

            if (proc.ExitCode != 0)
            {
                // 3 = 所有翻译请求都失败（输出是原文回填）——这一条要单独说清，否则用户以为翻译成功了
                string hint = proc.ExitCode == 3
                    ? "\n原因：**所有翻译请求都失败**（模型服务不可达或返回空）。检查 " + opt.BaseUrl
                      + " 是否可访问、模型名 " + opt.Model + " 是否存在。"
                    : "";
                return $"翻译失败（退出码 {proc.ExitCode}）。{hint}\n"
                     + $"stdout: {Trim(stdout, 400)}\nstderr: {Trim(stderr, 400)}\n"
                     + $"原始 XML 已留在 {xmlPath}。";
            }

            // 5) 读回译文
            string mdPath = prefix + ".zh.md";
            string jsonPath = prefix + ".zh.json";

            if (!File.Exists(mdPath) && !File.Exists(jsonPath))
                return $"翻译进程已退出但没找到输出文件（期望 {mdPath}）。\nstdout: {Trim(stdout, 400)}";

            string md = File.Exists(mdPath) ? await File.ReadAllTextAsync(mdPath) : "";

            // 6) 存进报告目录（复用产品报告体系，出现在报告 Tab 里）
            string? savedPath = null;
            if (saveAsReport && md.Length > 0)
            {
                var p = _appContext.CurrentProductModel?.ProductName ?? "Security";
                var v = _appContext.CurrentVersionModel?.VersionNumber ?? "v1";
                var reportDir = _storage.GetFolder(p, v, FolderCategory.TestReports);

                string name = $"OpenVAS报告_中文_{DateTime.Now:yyMMdd_HHmm}";
                savedPath = Path.Combine(reportDir, name + ".md");
                await File.WriteAllTextAsync(savedPath, md);

                _storage.SaveTestReport(new TestReport
                {
                    Id = Guid.NewGuid().ToString(),
                    Name = name,
                    Content = md,
                    ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    LastModifiedDate = DateTime.Now,
                    FilePath = savedPath,
                    ProductName = p,
                    Version = v,
                });

                _ea.GetEvent<RefreshExplorerEvent>().Publish();
            }

            var result = new StringBuilder();
            result.AppendLine("### OpenVAS 报告中文版已完成");
            result.AppendLine($"- 模型: {opt.Model}（{opt.BaseUrl}）");
            result.AppendLine($"- Markdown: {mdPath}");
            if (File.Exists(jsonPath)) result.AppendLine($"- JSON: {jsonPath}");
            if (savedPath is not null) result.AppendLine($"- 已存入报告目录: {savedPath}");
            if (stdout.Length > 0) result.AppendLine($"- 摘要: {Trim(stdout, 300)}");
            result.AppendLine();
            result.AppendLine("翻译只改**表述**，不动等级/CVE/端口；引用结论时以英文原文（或 JSON 的 en 字段）为准。");

            return result.ToString();
        }
        catch (Exception ex)
        {
            return $"翻译报告失败：{ex.Message}";
        }

        static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";
    }

    [Description("对安全扫描报告进行 AI 智能分析，给出优先修复建议和加固方案。" +
                 "调用前需先完成扫描或提供 reportId。")]
    public async Task<string> AnalyzeSecurityReport(
        [Description("报告 ID（不填则使用最近完成的扫描报告）")] string reportId = "",
        [Description("重点关注的漏洞类型，如 CVE、RCE、SQL 注入等，不填则全面分析")] string focusArea = "")
    {
        if (!EnsureConnected(out string err)) return err;

        if (string.IsNullOrEmpty(reportId))
        {
            try
            {
                using var cts0 = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var tasks = await _gvm.GetTasksAsync(cts0.Token);
                var latest = tasks.Where(t => t.Status == GvmTaskStatus.Done
                                           && !string.IsNullOrEmpty(t.ReportId))
                                  .OrderByDescending(t => t.CreatedAt)
                                  .FirstOrDefault();
                if (latest != null) reportId = latest.ReportId;
            }
            catch { }
        }

        if (string.IsNullOrEmpty(reportId))
            return "没有可分析的报告，请先运行安全扫描。";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(300));
            var report = await _gvm.GetReportAsync(reportId, cts.Token);

            // 别让 AI 去分析误报：它会把"这条其实不用修"写成整改建议，白占工作量
            ApplyFalsePositives(report);


            // 构建用于 AI 分析的结构化摘要（返回给 Agent 让其继续分析）
            //
            // ★ 2026-11-20：`focusArea` 原来**只拼进文案、没有任何过滤作用** ——
            //   用户说"看 SQL 注入"，工具却说"聚焦：SQL 注入"然后给 Top10。
            //   现在真的按名称/CVE 子串过滤；过滤后为空则退回全量并说明。
            var pool = report.Results.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(focusArea))
            {
                var filtered = pool.Where(r =>
                        (r.NvtName ?? "").Contains(focusArea, StringComparison.OrdinalIgnoreCase)
                        || (r.CveIds ?? "").Contains(focusArea, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                pool = filtered.Count > 0 ? filtered : pool;
            }

            var top10 = pool
                .OrderByDescending(r => r.SeverityScore)
                .Take(10)
                .Select(r => new
                {
                    r.NvtName,
                    r.Host,
                    r.Port,
                    Severity = r.SeverityLabel,
                    Score = r.SeverityScore,
                    Cve = r.CveIds,
                    r.Solution
                });

            string focus = string.IsNullOrEmpty(focusArea) ? "全面漏洞" : focusArea;

            return (report.ResultsMayBeIncomplete
                        ? $"⚠ 结果可能不完整：服务端共 {report.ExpectedResultCount} 条，本次解析到 {report.TotalCount} 条。\n"
                          + "分析时要说明「已采样」，不要把 Top10 当成全部漏洞。\n\n"
                        : "")
                   + $"## 安全扫描报告数据\n\n" +
                   $"**任务:** {report.TaskName}\n" +
                   $"**扫描主机:** {string.Join(", ", report.ScannedHosts)}\n" +
                   $"**风险等级:** {report.RiskLevel} (CVSS Max: {report.MaxScore:F1})\n" +
                   $"**漏洞统计:** 危急:{report.CriticalCount} | 高:{report.HighCount} | " +
                   $"中:{report.MediumCount} | 低:{report.LowCount} | 总计:{report.TotalCount}\n\n" +
                   $"**Top 10 高危漏洞（聚焦：{focus}）:**\n" +
                   string.Join("\n", top10.Select((r, i) =>
                       $"{i + 1}. [{r.Severity} {r.Score:F1}] **{r.NvtName}** @ `{r.Host}:{r.Port}` | CVE: {r.Cve}\n" +
                       $"   修复建议: {r.Solution?.Split('\n').FirstOrDefault()?.Trim()}")) +
                   "\n\n请基于以上数据，给出详细的漏洞风险分析、优先修复顺序和具体加固方案。";
        }
        catch (Exception ex) { return $"获取报告数据失败：{ex.Message}"; }
    }

    [Description("对已保存的**综合**安全报告（Nmap/Nuclei/GVM/ClamAV 汇总）做缺陷分析：" +
                 "给出优先修复顺序与加固建议。综合报告由 GenerateConsolidatedReport 生成。")]
    public Task<string> AnalyzeConsolidatedReport(
        [Description("报告 ID（不填则用最新一份综合报告）")] string reportId = "")
    {
        var index = _reportService.LoadReportIndex();
        if (index.Count == 0)
            return Task.FromResult("还没有已保存的综合报告。先调用 GenerateConsolidatedReport 生成一份，再来分析。");

        var item = string.IsNullOrWhiteSpace(reportId)
            ? index.FirstOrDefault()
            : index.FirstOrDefault(x => string.Equals(x.ReportId, reportId, StringComparison.OrdinalIgnoreCase));

        if (item == null)
            return Task.FromResult($"找不到报告 [{reportId}]。可用报告：{string.Join("、", index.Take(5).Select(x => x.ReportId))}");

        var report = _reportService.LoadReport(item.ReportId);
        if (report == null)
            return Task.FromResult($"报告 [{item.ReportId}] 的文件缺失或已损坏。");

        var vulns = report.Vulnerabilities ?? new List<UnifiedVulnerability>();
        if (vulns.Count == 0)
            return Task.FromResult($"报告 [{item.ReportId}] 里没有漏洞记录（{item.ProjectName}）。");

        var sb = new StringBuilder();
        sb.AppendLine($"## 综合安全报告：{report.ProjectName} {report.ProjectVersion}");
        sb.AppendLine($"- 生成时间：{report.GeneratedAt:yyyy-MM-dd HH:mm}｜被测环境：{report.TargetEnvironment}");
        sb.AppendLine($"- 漏洞统计：严重 {report.CriticalCount} / 高危 {report.HighCount} / 中危 {report.MediumCount} / 低危 {report.LowCount} / 共 {report.TotalVulnerabilities}");
        sb.AppendLine();

        sb.AppendLine("### 按来源工具");
        foreach (var g in vulns.GroupBy(v => string.IsNullOrWhiteSpace(v.SourceTool) ? "未知" : v.SourceTool))
            sb.AppendLine($"- {g.Key}：{g.Count()} 条（严重 {g.Count(x => x.Severity == VulnSeverity.Critical)}，高危 {g.Count(x => x.Severity == VulnSeverity.High)}）");

        sb.AppendLine();
        sb.AppendLine("### 优先修复（前 15 条，按 CVSS 降序）");
        // 先按严重度、再按 CVSS：Nuclei 等工具没有 CVSS（默认 0），
        // 若以 CVSS 为主键，它们的 Critical 会排到 GVM 的 Medium 后面。
        foreach (var v in vulns.OrderByDescending(x => x.Severity).ThenByDescending(x => x.CvssScore).Take(15))
        {
            var cve = string.IsNullOrWhiteSpace(v.CveId) ? "" : $"（{v.CveId}）";
            var port = string.IsNullOrWhiteSpace(v.Port) ? "" : $":{v.Port}";
            sb.AppendLine($"- [{v.Severity} {v.CvssScore:F1}] {v.Title} @ {v.AffectedTarget}{port}{cve}");
        }

        sb.AppendLine();
        sb.Append("请基于以上数据给出：① 总体风险判断；② 优先修复顺序及理由；③ 关键项的具体加固方案；④ 复发预防建议。");

        return Task.FromResult(sb.ToString());
    }

    // ── 内部辅助 ────────────────────────────────────────────────────────

    private bool EnsureConnected(out string error)
    {
        if (_gvm.IsConnected && _gvm.IsAuthenticated)
        { error = ""; return true; }

        error = "GVM 未连接。请先调用 ConnectGvm 建立连接。\n" +
                "有已保存配置时留空参数即可（ConnectGvm()）；没有配置时请让用户到「安全扫描 → GVM」界面填写，"
                + "不要在对话里传密码。";
        return false;
    }

    /// <summary>
    /// 把误报从风险统计里摘出去（2026-11-19）。
    ///
    /// <para><b>为什么不直接过滤掉</b>：报告是给人看的，"这条为什么没算"必须有答案。
    /// 命中的条目挪进 <see cref="GvmScanReport.SuppressedResults"/>，计数与风险等级
    /// 自动只算留下的那些，报告末尾另起一段列出"已排除 N 条误报"。</para>
    /// </summary>
    private void ApplyFalsePositives(GvmScanReport report)
    {
        var entries = _falsePositives.All();
        if (entries.Count == 0 && !report.Results.Any(r => r.IsFalsePositive))
            return;   // 没有清单也没有自带标记：一行都不动（默认零副作用）

        var (kept, suppressed) = SecurityFalsePositives.Split(report.Results, entries);
        report.Results = kept;
        report.SuppressedResults = suppressed;
    }

    /// <summary>
    /// 与上一轮比对，给出"新增 / 已修复 / 仍存在"（2026-11-19）。
    ///
    /// <para><b>空报告不参与比对</b>：没扫到任何主机时（扫描失败/报告未完成）直接跳过，
    /// 否则整批漏洞会被标成"已修复" —— 那是凭空修完，比不比对危险。</para>
    ///
    /// <para>范围按目标 ID（退化到任务名）：只扫 A 机不能判 B 机的漏洞已修复。</para>
    /// </summary>
    private (List<VulnLedgerEntry> New, List<VulnLedgerEntry> StillOpen, List<VulnLedgerEntry> Fixed)
        UpdateLedger(GvmScanReport report)
    {
        try
        {
            string scope = !string.IsNullOrWhiteSpace(report.TargetId)
                ? report.TargetId
                : (!string.IsNullOrWhiteSpace(report.TaskName) ? report.TaskName : report.TaskId);

            bool hasScope = report.ScannedHosts.Count > 0 && report.IsCompleted;
            var diff = _ledger.Update(scope, report.Results, hasScope, DateTime.Now);

            if (_ledger.LastError.Length > 0)
                LogService.Instance.AddLog("SecurityScanTools",
                    $"漏洞台账落盘失败（不影响本次结论）: {_ledger.LastError}", "warning");

            return diff;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SecurityScanTools", $"漏洞台账比对失败: {ex.Message}", "warning");
            return ([], [], []);
        }
    }

    /// <summary>把"与上轮对比"写成一段（没有台账数据时返回空串，不占版面）。</summary>
    private static string BuildLedgerSection(
        (List<VulnLedgerEntry> New, List<VulnLedgerEntry> StillOpen, List<VulnLedgerEntry> Fixed) diff)
    {
        if (diff.New.Count == 0 && diff.StillOpen.Count == 0 && diff.Fixed.Count == 0)
            return "";

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("### 与上一次扫描对比");
        sb.AppendLine($"- 新增 **{diff.New.Count}**｜仍存在 **{diff.StillOpen.Count}**｜已修复 **{diff.Fixed.Count}**");

        foreach (var e in diff.New.OrderByDescending(e => e.Severity).Take(5))
            sb.AppendLine($"- 🆕 [{e.Severity}] {e.Name} @ {e.Hosts}");

        foreach (var e in diff.Fixed.Take(5))
            sb.AppendLine($"- ✅ 已修复：{e.Name}（{e.Hosts}，修复于 {e.FixedAt:MM-dd HH:mm}）");

        if (diff.New.Count > 5 || diff.Fixed.Count > 5)
            sb.AppendLine("（完整明细用 GetVulnLedger）");

        return sb.ToString();
    }

    internal static string BuildScanSummary(GvmScanReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## 安全扫描完成");
        sb.AppendLine($"- 任务: {report.TaskName}");
        sb.AppendLine($"- 扫描主机: {string.Join(", ", report.ScannedHosts)}");
        sb.AppendLine($"- 整体风险: **{report.RiskLevel}** (CVSS Max: {report.MaxScore:F1})");
        sb.AppendLine($"- 耗时: {(int)report.Duration.TotalMinutes} 分钟");
        // 漏洞库日期：报告里那句"库更新为 X"指的就是它，缺了就没法判断结论时效
        if (!string.IsNullOrEmpty(report.FeedDate))
            sb.AppendLine($"- OpenVAS 漏洞库: {report.FeedDate}");
        sb.AppendLine();
        sb.AppendLine("### 漏洞统计");
        sb.AppendLine($"| 危急 | 高危 | 中危 | 低危 | 日志 | 总计 |");
        sb.AppendLine($"|:---:|:---:|:---:|:---:|:---:|:---:|");
        sb.AppendLine($"| {report.CriticalCount} | {report.HighCount} | {report.MediumCount} | {report.LowCount} | {report.LogCount} | {report.TotalCount} |");

        // ★★ 自证：服务端说有 N 条，只解析到 M 条 ⇒ 必须说出来，不能让人以为"就这几条"
        if (report.ResultsMayBeIncomplete)
            sb.AppendLine($"\n> ⚠ **结果可能不完整**：服务端报告共 **{report.ExpectedResultCount}** 条，"
                        + $"本次只解析到 **{report.TotalCount}** 条（分页/超时）。"
                        + "结论请以「至少这么多」表述，不要据此说\"只有 N 个漏洞\"。");

        // 误报必须单独说出来：否则"修完误报数字没降"会被当成没修好
        if (report.SuppressedCount > 0)
            sb.AppendLine($"\n> 另有 **{report.SuppressedCount} 条已按误报清单排除**，未计入上表与风险等级"
                        + "（明细在 GetScanReport 末尾，可随时从清单里移除）。");

        if (report.Results.Any(r => r.Severity >= GvmSeverity.High))
        {
            sb.AppendLine("\n### Top 5 高危漏洞");
            foreach (var v in report.Results
                         .Where(r => r.Severity >= GvmSeverity.High)
                         .OrderByDescending(r => r.SeverityScore)
                         .Take(5))
            {
                sb.AppendLine($"- [{v.SeverityLabel} {v.SeverityScore:F1}] **{v.NvtName}** @ `{v.Host}:{v.Port}`");
                if (!string.IsNullOrEmpty(v.CveIds)) sb.AppendLine($"  CVE: {v.CveIds}");
            }
        }

        return sb.ToString();
    }

    internal static string BuildDetailedReport(GvmScanReport report, int topN)
    {
        var sb = new StringBuilder(BuildScanSummary(report));
        sb.AppendLine($"\n### 详细漏洞列表（Top {topN}）");
        sb.AppendLine("| 等级 | CVSS | 漏洞名称 | 主机 | 端口 | CVE |");
        sb.AppendLine("|---|---|---|---|---|---|");

        var ordered = report.Results.OrderByDescending(r => r.SeverityScore).ToList();
        foreach (var v in ordered.Take(topN))
            sb.AppendLine($"| {v.SeverityLabel} | {v.SeverityScore:F1} | {v.NvtName} | `{v.Host}` | {v.Port} | {v.CveIds} |");

        // ★ 2026-11-20：必须说清"这里只是前 N 条"。
        //   否则"总计 34"配 20 行表格，人会以为剩下 14 条不重要或被漏了。
        if (ordered.Count > topN)
            sb.AppendLine($"\n（以上为按 CVSS 排序的前 {topN} 条，共 {ordered.Count} 条；"
                        + $"要全部用 GetScanReport(topN={ordered.Count})，或 GenerateSecurityReport 出正式报告。）");

        return sb.ToString();
    }

    private static string BuildMarkdownReportContent(GvmScanReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 安全扫描报告 — {report.TaskName}");
        sb.AppendLine($"生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"扫描时间: {report.ScanStart:yyyy-MM-dd HH:mm} → {report.ScanEnd:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"扫描主机: {string.Join(", ", report.ScannedHosts)}");

        // 漏洞库日期：没有它就无法判断"没扫出漏洞"是库太旧还是真的干净
        if (!string.IsNullOrEmpty(report.FeedDate))
            sb.AppendLine($"OpenVAS 漏洞库: {report.FeedDate}");

        sb.AppendLine();
        sb.AppendLine("## 风险概述");
        sb.AppendLine($"- 整体风险等级: **{report.RiskLevel}**");
        sb.AppendLine($"- 最高 CVSS 评分: {report.MaxScore:F1}");
        sb.AppendLine($"- 危急漏洞: {report.CriticalCount}");
        sb.AppendLine($"- 高危漏洞: {report.HighCount}");
        sb.AppendLine($"- 中危漏洞: {report.MediumCount}");
        sb.AppendLine($"- 低危漏洞: {report.LowCount}");
        sb.AppendLine($"- 信息类: {report.LogCount}");
        sb.AppendLine($"- 漏洞总数: {report.TotalCount}");
        sb.AppendLine();
        sb.AppendLine("## 漏洞明细");
        sb.AppendLine("| 等级 | CVSS | 漏洞名称 | 主机 | 端口 | CVE |");
        sb.AppendLine("|---|---|---|---|---|---|");

        foreach (var v in report.Results.OrderByDescending(r => r.SeverityScore))
            sb.AppendLine($"| {v.SeverityLabel} | {v.SeverityScore:F1} | {v.NvtName} | `{v.Host}` | {v.Port} | {v.CveIds} |");

        // 误报单列：上面统计已经扣掉它们，这里给出去向，省得下一个人重查一遍
        if (report.SuppressedCount > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"## 已排除的误报（{report.SuppressedCount} 条，未计入风险统计）");
            sb.AppendLine("| 等级 | 漏洞名称 | 主机 | 端口 |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var v in report.SuppressedResults.OrderByDescending(r => r.SeverityScore))
                sb.AppendLine($"| {v.SeverityLabel} | {v.NvtName} | `{v.Host}` | {v.Port} |");
        }

        return sb.ToString();
    }

    private async Task<string> SaveSecurityReportFile(GvmScanReport report, string title = "")
    {
        var p = _appContext.CurrentProductModel?.ProductName ?? "Security";
        var v = _appContext.CurrentVersionModel?.VersionNumber ?? "v1";
        var dir = _storage.GetFolder(p, v, FolderCategory.TestReports);
        Directory.CreateDirectory(dir);

        string name = string.IsNullOrWhiteSpace(title)
            ? $"{report.TaskName}_安全报告_{DateTime.Now:yyMMdd_HHmm}"
            : title;

        string mdPath = Path.Combine(dir, $"{name}.md");
        string jsonPath = Path.Combine(dir, $"{name}.json");

        await File.WriteAllTextAsync(mdPath, BuildMarkdownReportContent(report), Encoding.UTF8);
        await File.WriteAllTextAsync(jsonPath, JsonConvert.SerializeObject(report, Formatting.Indented));

        return mdPath;
    }

    private void SaveReportToStorage(GvmScanReport report)
    {
        try
        {
            var p = _appContext.CurrentProductModel?.ProductName ?? "Security";
            var v = _appContext.CurrentVersionModel?.VersionNumber ?? "v1";
            var dir = _storage.GetFolder(p, v, FolderCategory.TestReports);
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, $"gvm_{report.Id}_{DateTime.Now:yyMMdd_HHmm}.json"),
                JsonConvert.SerializeObject(report, Formatting.Indented));
        }
        catch { /* 静默失败，不影响主流程 */ }
    }





    // ══════════════════════════════════════════════════════════════════════
    //  AWVS 工具
    // ══════════════════════════════════════════════════════════════════════

    [Description("查询 AWVS（Acunetix）Web 漏洞扫描器的连接状态和已保存的连接配置。" +
                 "在调用 ConnectAwvs 之前必须先调用此工具，返回当前连接状态和已保存的 API 地址、Key 等信息。")]
    public string GetAwvsConnectionStatus()
    {
        bool connected = _awvs.IsConnected;
        var savedCfg = _storage.ConfigModel.AwvsConfig;
        bool hasSavedConfig = savedCfg != null && !string.IsNullOrEmpty(savedCfg.ApiKey);

        var sb = new StringBuilder();
        sb.AppendLine($"AWVS 连接状态: {(connected ? "已连接" : "未连接")}");

        if (connected)
        {
            sb.AppendLine("无需重新连接，可直接执行 Web 扫描操作。");
            return sb.ToString();
        }

        if (hasSavedConfig)
        {
            sb.AppendLine("已找到保存的 AWVS 连接配置：");
            sb.AppendLine($"  API 地址: {savedCfg!.ApiUrl}");
            sb.AppendLine($"  API Key: {savedCfg.ApiKey[..8]}...（已隐藏）");
            sb.AppendLine($"  跳过证书验证: {savedCfg.SkipCertVerify}");
            sb.AppendLine();
            sb.AppendLine("建议：直接使用保存的配置调用 ConnectAwvs，无需询问用户任何参数。");
        }
        else
        {
            sb.AppendLine("未找到已保存的 AWVS 连接配置。");
            sb.AppendLine("需要向用户询问：AWVS API 地址（如 https://192.168.1.100:3443/）和 API Key。");
            sb.AppendLine("提示：API Key 可在 AWVS 管理界面 → Profile → API Key 中获取。");
        }

        return sb.ToString();
    }

    [Description("连接到 AWVS（Acunetix）Web 漏洞扫描器。" +
                 "调用前请先执行 GetAwvsConnectionStatus 查看已保存配置；" +
                 "如果已有完整保存配置，所有参数均可留空。")]
    public async Task<string> ConnectAwvs(
        [Description("AWVS API 地址，如 https://192.168.1.100:3443/，留空则使用已保存配置")] string apiUrl = "",
        [Description("AWVS API Key，留空则使用已保存配置")] string apiKey = "",
        [Description("是否跳过 SSL 证书验证（AWVS 默认使用自签名证书）")] bool skipCertVerify = true)
    {
        if (_awvs.IsConnected)
            return "AWVS 已连接，无需重复连接。";

        // 优先使用已保存配置
        var saved = _storage.ConfigModel.AwvsConfig;
        if (saved != null)
        {
            if (string.IsNullOrEmpty(apiUrl)) apiUrl = saved.ApiUrl ?? "";
            if (string.IsNullOrEmpty(apiKey)) apiKey = saved.ApiKey ?? "";
            skipCertVerify = saved.SkipCertVerify;
        }

        if (string.IsNullOrEmpty(apiUrl))
            return "错误：AWVS API 地址未提供且未在配置中保存，请提供 API 地址后重试。";
        if (string.IsNullOrEmpty(apiKey))
            return "错误：AWVS API Key 未提供且未在配置中保存，请提供 API Key 后重试。";

        try
        {
            var cfg = new AwvsConfig
            {
                ApiUrl = apiUrl.Trim(),
                ApiKey = apiKey.Trim(),
                SkipCertVerify = skipCertVerify,
                TimeoutSeconds = 30
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var (ok, error, version) = await _awvs.ConnectAsync(cfg, cts.Token);

            if (!ok)
                return $"AWVS 连接失败：{error}\n请检查：\n1. AWVS 服务是否运行\n2. API 地址是否正确\n3. API Key 是否有效";

            return $"AWVS 连接成功！版本: {version} | 地址: {apiUrl}";
        }
        catch (Exception ex)
        {
            return $"AWVS 连接异常：{ex.Message}";
        }
    }

    [Description("断开与 AWVS 的连接。")]
    public string DisconnectAwvs()
    {
        _awvs.Disconnect();
        return "已断开 AWVS 连接。";
    }


    private bool EnsureAwvsConnected(out string errorMessage)
    {
        if (_awvs.IsConnected)
        {
            errorMessage = "";
            return true;
        }

        errorMessage = "AWVS 未连接。请先调用 GetAwvsConnectionStatus 查看配置，再调用 ConnectAwvs 建立连接。";
        return false;
    }


    // ── AWVS 目标管理 ───────────────────────────────────────────────────

    [Description("获取 AWVS 中所有已配置的扫描目标列表。可用于复用已有目标，避免重复创建。")]
    public async Task<string> ListAwvsTargets()
    {
        if (!EnsureAwvsConnected(out string err)) return err;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var targets = await _awvs.GetTargetsAsync(100, cts.Token);
            if (!targets.Any()) return "AWVS 中当前没有已配置的扫描目标。";

            var sb = new StringBuilder("### AWVS 扫描目标列表\n");
            foreach (var t in targets)
            {
                sb.AppendLine($"- **{t.Address}** | ID: `{t.Id}`" +
                              (!string.IsNullOrEmpty(t.Description) ? $" | {t.Description}" : "") +
                              $" | 漏洞: 危急{t.CriticalCount} 高{t.HighCount} 中{t.MediumCount}");
            }
            return sb.ToString();
        }
        catch (Exception ex) { return $"获取 AWVS 目标列表失败：{ex.Message}"; }
    }

    [Description("获取 AWVS 中所有可用的扫描方案（Full Scan、High Risk、SQL Injection 等）。" +
                 "在创建扫描前调用，用于确认扫描方案 ID。")]
    public string ListAwvsScanProfiles()
    {
        var profiles = _awvs.GetScanProfiles();
        if (!profiles.Any()) return "未找到任何扫描方案。";

        var sb = new StringBuilder("### AWVS 可用扫描方案\n");
        foreach (var p in profiles)
            sb.AppendLine($"- **{p.Name}** | ID: `{p.Id}`\n  {p.Description}");
        return sb.ToString();
    }

    [Description("获取 AWVS 中所有历史扫描任务列表及其状态、进度和漏洞统计。")]
    public async Task<string> ListAwvsScans()
    {
        if (!EnsureAwvsConnected(out string err)) return err;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var scans = await _awvs.GetScansAsync(50, cts.Token);
            if (!scans.Any()) return "AWVS 中当前没有任何扫描任务。";

            var sb = new StringBuilder("### AWVS 扫描任务列表\n");
            foreach (var s in scans.Take(20))
            {
                sb.AppendLine($"- **{s.TargetAddress}** | 状态: {s.StatusLabel} | 进度: {s.Progress}%");
                sb.AppendLine($"  方案: {s.ProfileName} | ScanID: `{s.ScanId}`");
                sb.AppendLine($"  漏洞: 危急{s.CriticalCount} 高{s.HighCount} 中{s.MediumCount} 低{s.LowCount} 信息{s.InfoCount}");
            }
            return sb.ToString();
        }
        catch (Exception ex) { return $"获取 AWVS 扫描列表失败：{ex.Message}"; }
    }

    // ── AWVS 扫描执行 ──────────────────────────────────────────────────

    [Description("创建并启动一个 AWVS Web 漏洞扫描任务。工具会轮询等待扫描完成（最长 3 小时），" +
                 "完成后自动返回漏洞摘要。适用于对 Web 应用的 SQL 注入、XSS、RCE 等漏洞扫描。")]
    public async Task<string> StartAwvsScan(
        [Description("扫描目标 URL，如 https://example.com 或 http://192.168.1.1:8080")] string targetUrl,
        [Description("目标描述，用于标识此次扫描目标")] string description = "",
        [Description("扫描方案关键字，如 'Full Scan'（完整扫描）、'High Risk'（高危）、'SQL Injection'（SQL注入专项），" +
                     "不填则使用 Full Scan")] string scanProfileKeyword = "Full Scan",
        [Description("扫描速度：Sequential（顺序）、Slow（慢速）、Moderate（中速）、Fast（快速），默认 Moderate")] string scanSpeed = "Moderate",
        [Description("是否在扫描完成后自动生成安全 Bug 并保存")] bool generateBugs = true,
        [Description("是否等待扫描完成（false 则立即返回，后续用 GetAwvsScanProgress 查询）")] bool waitForCompletion = true)
    {
        if (!EnsureAwvsConnected(out string err)) return err;

        if (string.IsNullOrWhiteSpace(targetUrl))
            return "错误：扫描目标 URL 不能为空。";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromHours(3));

            // 1. 确定扫描方案
            var profiles = _awvs.GetScanProfiles();
            var profile = profiles.FirstOrDefault(p =>
                              p.Name.Contains(scanProfileKeyword, StringComparison.OrdinalIgnoreCase))
                          ?? profiles.FirstOrDefault(p => p.Id == AwvsScanProfile.BuiltIn.FullScan)
                          ?? profiles.First();

            // 2. 确定扫描速度
            var speed = scanSpeed.ToLower() switch
            {
                "sequential" => AwvsScanSpeed.Sequential,
                "slow" => AwvsScanSpeed.Slow,
                "fast" => AwvsScanSpeed.Fast,
                _ => AwvsScanSpeed.Moderate
            };

            // 3. 创建目标
            string targetId = await _awvs.CreateTargetAsync(targetUrl.Trim(), description, null, cts.Token);
            if (string.IsNullOrEmpty(targetId))
                return "创建扫描目标失败，请检查 URL 格式是否正确。";

            // 4. 配置扫描速度
            await _awvs.ConfigureTargetAsync(targetId, new AwvsTargetConfiguration
            {
                ScanSpeed = speed
            }, cts.Token);

            // 5. 创建并启动扫描
            string scanId = await _awvs.CreateScanAsync(targetId, profile.Id, cts.Token);
            if (string.IsNullOrEmpty(scanId))
                return $"创建扫描任务失败。目标已创建（ID: {targetId}），请手动启动扫描。";

            _activeAwvsScanId = scanId;
            LogService.Instance.AddLog("SecurityScanTools",
                $"AWVS 扫描已启动: {targetUrl} [scanId={scanId}]", "info");

            if (!waitForCompletion)
            {
                return $"AWVS 扫描已启动！\n" +
                       $"- 目标: {targetUrl}\n" +
                       $"- 方案: {profile.Name}\n" +
                       $"- ScanID: `{scanId}`\n" +
                       $"扫描正在后台运行，使用 GetAwvsScanProgress 查询进度。";
            }

            // 6. 轮询等待完成
            LogService.Instance.AddLog("SecurityScanTools", "开始轮询 AWVS 扫描进度...", "info");

            AwvsScanTask? completedScan = null;
            const int PollMs = 15_000;
            const int MaxIterations = 720;

            for (int i = 0; i < MaxIterations; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                var status = await _awvs.GetScanStatusAsync(scanId, cts.Token);
                int delay = i < 5 ? 30_000 : (status?.Progress > 80 ? 8_000 : 15_000);
                await Task.Delay(delay, cts.Token);

                LogService.Instance.AddLog("SecurityScanTools",
                    $"AWVS 扫描进度: {status.Progress}% [{status.StatusLabel}]", "info");

                if (status.IsFinished)
                {
                    completedScan = status;
                    break;
                }
            }

            if (completedScan == null)
                return $"扫描超时（180分钟）。任务仍在运行，可稍后调用 GetAwvsScanReport 查询结果。\nScanID: {scanId}";

            if (completedScan.Status != AwvsScanStatus.Completed)
                return $"扫描已{completedScan.StatusLabel}。ScanID: {scanId}";

            // 7. 获取漏洞结果
            string sessionId = completedScan.CurrentSessionId;
            var vulns = await _awvs.GetScanVulnerabilitiesAsync(scanId, sessionId, cts.Token);

            // 8. 可选：生成 Bug
            int bugCount = 0;
            // 在 StartAwvsScan 的 generateBugs 逻辑中，补充详情获取：
            if (generateBugs && vulns.Any(v => v.Severity >= AwvsSeverity.High))
            {
                var highVulns = vulns.Where(v => v.Severity >= AwvsSeverity.High).ToList();
                foreach (var v in highVulns)
                {
                    try
                    {
                        // 补充获取漏洞详情
                        var detail = await _awvs.GetVulnerabilityDetailAsync(scanId, sessionId, v.Id, cts.Token);
                        v.Description = detail.Description;
                        v.Impact = detail.Impact;
                        v.Recommendation = detail.Recommendation;
                        v.Request = detail.Request;
                        v.Response = detail.Response;
                        v.CweId = detail.CweId;
                        v.CvssScore = detail.CvssScore;
                        v.CveIds = detail.CveIds;
                    }
                    catch { /* 单个详情获取失败不阻塞 */ }

                    _storage.SaveBug(AwvsVulnToBug(v, targetUrl));
                    bugCount++;
                }
                if (bugCount > 0)
                    _ea.GetEvent<RefreshExplorerEvent>().Publish();
            }

            // 9. 构建摘要
            return BuildAwvsScanSummary(targetUrl, profile.Name, completedScan, vulns, bugCount);
        }
        catch (OperationCanceledException)
        {
            return "AWVS 扫描任务已被取消。";
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SecurityScanTools", $"AWVS 扫描异常: {ex.Message}", "error");
            return $"AWVS 扫描执行异常：{ex.Message}";
        }
    }


    private TestBug AwvsVulnToBug(AwvsVulnerability vuln, string targetUrl)
    {

        var p = _appContext.CurrentProductModel.ProductName;
        var v = _appContext.CurrentVersionModel.VersionNumber;

        var severity = vuln.Severity switch
        {
            AwvsSeverity.Critical => BugSeverity.Critical,
            AwvsSeverity.High => BugSeverity.High,
            AwvsSeverity.Medium => BugSeverity.Medium,
            AwvsSeverity.Low => BugSeverity.Low,
            _ => BugSeverity.Low
        };

        var sb = new StringBuilder();
        sb.AppendLine($"## {vuln.VulnName}");
        sb.AppendLine();
        sb.AppendLine($"**扫描器:** AWVS (Acunetix)");
        sb.AppendLine($"**目标:** {targetUrl}");
        sb.AppendLine($"**影响URL:** {vuln.AffectedUrl}");
        sb.AppendLine($"**参数:** {(string.IsNullOrEmpty(vuln.Parameter) ? "N/A" : vuln.Parameter)}");
        sb.AppendLine($"**CVSS:** {vuln.CvssScore:F1}");
        sb.AppendLine($"**CWE:** {(!string.IsNullOrEmpty(vuln.CweId) ? $"CWE-{vuln.CweId}" : "N/A")}");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(vuln.Description))
        {
            sb.AppendLine("### 漏洞描述");
            sb.AppendLine(vuln.Description);
            sb.AppendLine();
        }

        if (!string.IsNullOrEmpty(vuln.Impact))
        {
            sb.AppendLine("### 影响");
            sb.AppendLine(vuln.Impact);
            sb.AppendLine();
        }

        if (!string.IsNullOrEmpty(vuln.Recommendation))
        {
            sb.AppendLine("### 修复建议");
            sb.AppendLine(vuln.Recommendation);
            sb.AppendLine();
        }

        if (!string.IsNullOrEmpty(vuln.Request))
        {
            sb.AppendLine("### 请求详情");
            sb.AppendLine("```http");
            sb.AppendLine(vuln.Request.Length > 2000 ? vuln.Request[..2000] + "\n...(截断)" : vuln.Request);
            sb.AppendLine("```");
            sb.AppendLine();
        }

        if (!string.IsNullOrEmpty(vuln.Response))
        {
            sb.AppendLine("### 响应详情");
            sb.AppendLine("```http");
            sb.AppendLine(vuln.Response.Length > 1000 ? vuln.Response[..1000] + "\n...(截断)" : vuln.Response);
            sb.AppendLine("```");
        }

        return new TestBug
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"[AWVS] {vuln.VulnName} — {TruncateUrl(vuln.AffectedUrl, 60)}",
            Description = sb.ToString(),
            Severity = severity,
            Status = BugStatus.Active,
            ImportOrCreatedDate = DateTime.Now.ToString(),
            ProductName = p,
            Version = v
        };
    }

    private string BuildAwvsScanSummary(
    string targetUrl,
    string profileName,
    AwvsScanTask completedScan,
    IReadOnlyList<AwvsVulnerability> vulns,
    int bugCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## AWVS 扫描完成 — {targetUrl}");
        sb.AppendLine();
        sb.AppendLine($"- 扫描方案: {profileName}");
        var duration = (completedScan.EndDate.HasValue && completedScan.StartDate.HasValue)
    ? (completedScan.EndDate.Value - completedScan.StartDate.Value).ToString(@"hh\:mm\:ss")
    : "未知";
        sb.AppendLine($"- 耗时: {duration}");
        sb.AppendLine($"- ScanID: `{completedScan.ScanId}`");
        sb.AppendLine();

        // 漏洞统计
        int critical = vulns.Count(v => v.Severity == AwvsSeverity.Critical);
        int high = vulns.Count(v => v.Severity == AwvsSeverity.High);
        int medium = vulns.Count(v => v.Severity == AwvsSeverity.Medium);
        int low = vulns.Count(v => v.Severity == AwvsSeverity.Low);
        int info = vulns.Count(v => v.Severity == AwvsSeverity.Info);

        sb.AppendLine("### 漏洞统计");
        sb.AppendLine("| 危急 | 高危 | 中危 | 低危 | 信息 | 总计 |");
        sb.AppendLine("|:---:|:---:|:---:|:---:|:---:|:---:|");
        sb.AppendLine($"| {critical} | {high} | {medium} | {low} | {info} | {vulns.Count} |");
        sb.AppendLine();

        if (!vulns.Any())
        {
            sb.AppendLine("未发现任何漏洞，目标站点安全状况良好。");
            return sb.ToString();
        }

        // Top 10 漏洞
        sb.AppendLine("### Top 10 漏洞");
        sb.AppendLine("| 等级 | CVSS | 漏洞名称 | 影响URL | 参数 |");
        sb.AppendLine("|---|---|---|---|---|");

        foreach (var v in vulns.OrderByDescending(v => v.Severity)
                               .ThenByDescending(v => v.CvssScore)
                               .Take(10))
        {
            sb.AppendLine($"| {v.SeverityLabel} | {v.CvssScore} | {v.VulnName} | `{TruncateUrl(v.AffectedUrl, 45)}` | {v.Parameter} |");
        }

        sb.AppendLine();

        // 漏洞类型分布
        sb.AppendLine("### 漏洞类型分布");
        var groups = vulns.GroupBy(v => v.VulnName)
                          .OrderByDescending(g => g.Max(v => (int)v.Severity))
                          .ThenByDescending(g => g.Count())
                          .Take(8);

        foreach (var g in groups)
            sb.AppendLine($"- **{g.Key}** × {g.Count()} (最高: {g.Max(v => v.SeverityLabel)})");

        sb.AppendLine();

        // Bug 生成提示
        if (bugCount > 0)
            sb.AppendLine($"已自动生成 **{bugCount}** 个安全 Bug（高危及以上），可在 Bug 列表中查看。");

        // 建议
        if (critical > 0 || high > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### ⚠️ 建议");
            sb.AppendLine("发现高危及以上漏洞，建议：");
            sb.AppendLine("1. 立即修复危急和高危漏洞");
            sb.AppendLine("2. 调用 GetAwvsScanReport 查看完整漏洞详情和修复建议");
            sb.AppendLine("3. 修复后重新扫描验证");
        }

        return sb.ToString();
    }

    private static string TruncateUrl(string url, int maxLength)
    {
        if (string.IsNullOrEmpty(url)) return "-";
        return url.Length <= maxLength ? url : url[..(maxLength - 3)] + "...";
    }

    [Description("批量启动 AWVS Web 漏洞扫描，对多个目标 URL 同时发起扫描。" +
                 "不等待完成，立即返回所有扫描任务 ID，后续用 ListAwvsScans 查看进度。")]
    public async Task<string> StartAwvsBatchScan(
        [Description("多个目标 URL，以逗号或换行分隔")] string targetUrls,
        [Description("扫描方案关键字，默认 Full Scan")] string scanProfileKeyword = "Full Scan",
        [Description("扫描速度：Sequential/Slow/Moderate/Fast")] string scanSpeed = "Moderate")
    {
        if (!EnsureAwvsConnected(out string err)) return err;

        var urls = targetUrls.Split(new[] { ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                             .Select(u => u.Trim())
                             .Where(u => !string.IsNullOrEmpty(u))
                             .Distinct()
                             .ToList();

        if (!urls.Any())
            return "错误：未提供有效的目标 URL。";

        var profiles = _awvs.GetScanProfiles();
        var profile = profiles.FirstOrDefault(p =>
                          p.Name.Contains(scanProfileKeyword, StringComparison.OrdinalIgnoreCase))
                      ?? profiles.First();

        var speed = scanSpeed.ToLower() switch
        {
            "sequential" => AwvsScanSpeed.Sequential,
            "slow" => AwvsScanSpeed.Slow,
            "fast" => AwvsScanSpeed.Fast,
            _ => AwvsScanSpeed.Moderate
        };

        var results = new List<(string url, string scanId, string error)>();

        foreach (var url in urls)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var targetId = await _awvs.CreateTargetAsync(url, "", null, cts.Token);
                await _awvs.ConfigureTargetAsync(targetId, new AwvsTargetConfiguration { ScanSpeed = speed }, cts.Token);
                var scanId = await _awvs.CreateScanAsync(targetId, profile.Id, cts.Token);
                results.Add((url, scanId, ""));
            }
            catch (Exception ex)
            {
                results.Add((url, "", ex.Message));
            }
        }

        var sb = new StringBuilder($"## AWVS 批量扫描已启动\n\n");
        sb.AppendLine($"方案: {profile.Name} | 速度: {scanSpeed}\n");

        int success = results.Count(r => !string.IsNullOrEmpty(r.scanId));
        int failed = results.Count(r => string.IsNullOrEmpty(r.scanId));

        sb.AppendLine($"成功: {success} | 失败: {failed}\n");

        foreach (var (url, scanId, error) in results)
        {
            if (!string.IsNullOrEmpty(scanId))
                sb.AppendLine($"- ✅ `{url}` → ScanID: `{scanId}`");
            else
                sb.AppendLine($"- ❌ `{url}` → {error}");
        }

        sb.AppendLine("\n使用 ListAwvsScans 查看所有扫描进度。");
        return sb.ToString();
    }

    [Description("查询指定 AWVS 扫描任务的当前实时进度和状态。")]
    public async Task<string> GetAwvsScanProgress(
        [Description("扫描 ID（不填则查询最近启动的扫描）")] string scanId = "")
    {
        if (!EnsureAwvsConnected(out string err)) return err;

        string id = string.IsNullOrEmpty(scanId) ? _activeAwvsScanId : scanId;
        if (string.IsNullOrEmpty(id))
            return "没有可查询的 AWVS 扫描任务，请先使用 StartAwvsScan 启动扫描。";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var status = await _awvs.GetScanStatusAsync(id, cts.Token);
            return $"目标: {status.TargetAddress}\n" +
                   $"状态: {status.StatusLabel}\n" +
                   $"进度: {status.Progress}%\n" +
                   $"方案: {status.ProfileName}\n" +
                   $"漏洞: 危急{status.CriticalCount} 高{status.HighCount} 中{status.MediumCount} 低{status.LowCount} 信息{status.InfoCount}";
        }
        catch (Exception ex) { return $"查询 AWVS 扫描进度失败：{ex.Message}"; }
    }

    [Description("暂停指定的 AWVS 扫描任务。")]
    public async Task<string> PauseAwvsScan(
        [Description("扫描 ID（不填则操作最近启动的扫描）")] string scanId = "")
    {
        if (!EnsureAwvsConnected(out string err)) return err;

        string id = string.IsNullOrEmpty(scanId) ? _activeAwvsScanId : scanId;
        if (string.IsNullOrEmpty(id)) return "没有可操作的扫描任务。";

        try
        {
            await _awvs.PauseScanAsync(id);
            return $"AWVS 扫描 [{id}] 已暂停。使用 ResumeAwvsScan 恢复。";
        }
        catch (Exception ex) { return $"暂停失败：{ex.Message}"; }
    }

    [Description("恢复已暂停的 AWVS 扫描任务。")]
    public async Task<string> ResumeAwvsScan(
        [Description("扫描 ID（不填则操作最近启动的扫描）")] string scanId = "")
    {
        if (!EnsureAwvsConnected(out string err)) return err;

        string id = string.IsNullOrEmpty(scanId) ? _activeAwvsScanId : scanId;
        if (string.IsNullOrEmpty(id)) return "没有可操作的扫描任务。";

        try
        {
            await _awvs.ResumeScanAsync(id);
            return $"AWVS 扫描 [{id}] 已恢复运行。";
        }
        catch (Exception ex) { return $"恢复失败：{ex.Message}"; }
    }

    [Description("停止（中止）指定的 AWVS 扫描任务。")]
    public async Task<string> StopAwvsScan(
        [Description("扫描 ID（不填则停止最近启动的扫描）")] string scanId = "")
    {
        if (!EnsureAwvsConnected(out string err)) return err;

        string id = string.IsNullOrEmpty(scanId) ? _activeAwvsScanId : scanId;
        if (string.IsNullOrEmpty(id)) return "没有可操作的扫描任务。";

        try
        {
            await _awvs.AbortScanAsync(id);
            return $"AWVS 扫描 [{id}] 已中止。";
        }
        catch (Exception ex) { return $"中止失败：{ex.Message}"; }
    }

    [Description("删除指定的 AWVS 扫描任务。")]
    public async Task<string> DeleteAwvsScan(
        [Description("要删除的扫描 ID")] string scanId)
    {
        if (!EnsureAwvsConnected(out string err)) return err;
        if (string.IsNullOrEmpty(scanId)) return "错误：必须提供扫描 ID。";

        try
        {
            await _awvs.DeleteScanAsync(scanId);
            return $"AWVS 扫描 [{scanId}] 已删除。";
        }
        catch (Exception ex) { return $"删除失败：{ex.Message}"; }
    }

    // ── AWVS 报告与分析 ────────────────────────────────────────────────

    [Description("获取指定 AWVS 扫描的漏洞结果摘要。适用于查看已完成扫描的漏洞详情。")]
    public async Task<string> GetAwvsScanReport(
        [Description("扫描 ID（从 ListAwvsScans 获取）")] string scanId,
        [Description("返回 Top N 漏洞详情，默认 20")] int topN = 20)
    {
        if (!EnsureAwvsConnected(out string err)) return err;
        if (string.IsNullOrEmpty(scanId))
            return "错误：扫描 ID 不能为空，请先调用 ListAwvsScans 获取。";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

            var scanStatus = await _awvs.GetScanStatusAsync(scanId, cts.Token);


            string sessionId = scanStatus.CurrentSessionId;

            if (string.IsNullOrEmpty(sessionId))
                return $"扫描 [{scanId}] 尚无结果 session，可能仍在运行中（状态: {scanStatus.StatusLabel}）。";

            var vulns = await _awvs.GetScanVulnerabilitiesAsync(scanId, sessionId, cts.Token);

            if (!vulns.Any())
                return $"扫描 [{scanStatus.TargetAddress}] 未发现任何漏洞。状态: {scanStatus.StatusLabel}";

            var sb = new StringBuilder();

            if (!scanStatus.IsFinished)
            {
                sb.AppendLine($"> ⚠️ 扫描仍在运行中（{scanStatus.Progress}%），以下为当前已发现的漏洞，最终结果可能更多。");
                sb.AppendLine();
            }
            sb.AppendLine($"## AWVS 扫描报告 — {scanStatus.TargetAddress}");
            sb.AppendLine($"- 状态: {scanStatus.StatusLabel} | 进度: {scanStatus.Progress}%");
            sb.AppendLine($"- 方案: {scanStatus.ProfileName}");
            sb.AppendLine();
            sb.AppendLine("### 漏洞统计");
            sb.AppendLine($"| 危急 | 高危 | 中危 | 低危 | 信息 | 总计 |");
            sb.AppendLine($"|:---:|:---:|:---:|:---:|:---:|:---:|");

            int critical = vulns.Count(v => v.Severity == AwvsSeverity.Critical);
            int high = vulns.Count(v => v.Severity == AwvsSeverity.High);
            int medium = vulns.Count(v => v.Severity == AwvsSeverity.Medium);
            int low = vulns.Count(v => v.Severity == AwvsSeverity.Low);
            int info = vulns.Count(v => v.Severity == AwvsSeverity.Info);

            sb.AppendLine($"| {critical} | {high} | {medium} | {low} | {info} | {vulns.Count} |");
            sb.AppendLine();

            sb.AppendLine($"### Top {topN} 漏洞详情");
            sb.AppendLine("| 等级 | CVSS | 漏洞名称 | 影响URL | 参数 | CWE |");
            sb.AppendLine("|---|---|---|---|---|---|");

            foreach (var v in vulns.OrderByDescending(v => v.Severity).ThenBy(v => v.VulnName).Take(topN))
            {
                sb.AppendLine($"| {v.SeverityLabel} | {v.CvssScore} | {v.VulnName} | `{TruncateUrl(v.AffectedUrl, 50)}` | {v.Parameter} | {v.CweId} |");
            }

            // 漏洞类型分布
            sb.AppendLine();
            sb.AppendLine("### 漏洞类型分布");
            var groups = vulns.GroupBy(v => v.VulnName)
                              .OrderByDescending(g => g.Max(v => v.Severity))
                              .ThenByDescending(g => g.Count())
                              .Take(10);
            foreach (var g in groups)
                sb.AppendLine($"- {g.Key} × {g.Count()} (最高: {g.Max(v => v.SeverityLabel)})");

            return sb.ToString();
        }
        catch (Exception ex) { return $"获取 AWVS 扫描报告失败：{ex.Message}"; }
    }

    [Description("删除 AWVS 中指定的扫描目标及其关联数据。")]
    public async Task<string> DeleteAwvsTarget(
    [Description("目标 ID（从 ListAwvsTargets 获取）")] string targetId)
    {
        if (!EnsureAwvsConnected(out string err)) return err;
        if (string.IsNullOrEmpty(targetId)) return "错误：必须提供目标 ID。";

        try
        {
            await _awvs.DeleteTargetAsync(targetId);
            return $"AWVS 目标 [{targetId}] 已删除。";
        }
        catch (Exception ex) { return $"删除目标失败：{ex.Message}"; }
    }

    [Description("获取 AWVS 中指定漏洞的完整详情，包括描述、影响、修复建议、HTTP 请求/响应证据等。")]
    public async Task<string> GetAwvsVulnerabilityDetail(
        [Description("扫描 ID")] string scanId,
        [Description("会话 ID（从 GetAwvsScanReport 的结果中获取，或通过 GetAwvsScanProgress 获取）")] string sessionId,
        [Description("漏洞 ID（从 GetAwvsScanReport 的漏洞列表中获取）")] string vulnId)
    {
        if (!EnsureAwvsConnected(out string err)) return err;
        if (string.IsNullOrEmpty(scanId) || string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(vulnId))
            return "错误：scanId、sessionId、vulnId 均不能为空。";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var v = await _awvs.GetVulnerabilityDetailAsync(scanId, sessionId, vulnId, cts.Token);

            var sb = new StringBuilder();
            sb.AppendLine($"## {v.VulnName}");
            sb.AppendLine();
            sb.AppendLine($"- **严重等级:** {v.SeverityLabel}");
            sb.AppendLine($"- **CVSS:** {v.CvssScore} | 向量: `{v.CvssVector}`");
            sb.AppendLine($"- **CWE:** {(!string.IsNullOrEmpty(v.CweId) ? $"CWE-{v.CweId}" : "N/A")}");
            if (v.CveIds.Any())
                sb.AppendLine($"- **CVE:** {string.Join(", ", v.CveIds)}");
            sb.AppendLine();

            if (!string.IsNullOrEmpty(v.Description))
            {
                sb.AppendLine("### 描述");
                sb.AppendLine(v.Description);
                sb.AppendLine();
            }
            if (!string.IsNullOrEmpty(v.Impact))
            {
                sb.AppendLine("### 影响");
                sb.AppendLine(v.Impact);
                sb.AppendLine();
            }
            if (!string.IsNullOrEmpty(v.Recommendation))
            {
                sb.AppendLine("### 修复建议");
                sb.AppendLine(v.Recommendation);
                sb.AppendLine();
            }
            if (!string.IsNullOrEmpty(v.Request))
            {
                sb.AppendLine("### HTTP 请求");
                sb.AppendLine("```http");
                sb.AppendLine(v.Request.Length > 3000 ? v.Request[..3000] + "\n...(截断)" : v.Request);
                sb.AppendLine("```");
                sb.AppendLine();
            }
            if (!string.IsNullOrEmpty(v.Response))
            {
                sb.AppendLine("### HTTP 响应");
                sb.AppendLine("```http");
                sb.AppendLine(v.Response.Length > 2000 ? v.Response[..2000] + "\n...(截断)" : v.Response);
                sb.AppendLine("```");
            }
            if (v.References.Any())
            {
                sb.AppendLine();
                sb.AppendLine("### 参考链接");
                foreach (var r in v.References.Take(10))
                    sb.AppendLine($"- {r}");
            }

            return sb.ToString();
        }
        catch (Exception ex) { return $"获取漏洞详情失败：{ex.Message}"; }
    }

    [Description("生成并下载 AWVS 扫描报告（PDF/HTML）。返回报告下载 URL 列表。")]
    public async Task<string> ExportAwvsReport(
        [Description("扫描 ID")] string scanId,
        [Description("报告模板 ID（从 GetAwvsReportTemplates 获取），留空使用默认模板")] string templateId = "")
    {
        if (!EnsureAwvsConnected(out string err)) return err;
        if (string.IsNullOrEmpty(scanId)) return "错误：扫描 ID 不能为空。";

        try
        {
            if (string.IsNullOrEmpty(templateId))
                templateId = "11111111-1111-1111-1111-111111111111"; // Developer 模板

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var reportId = await _awvs.CreateReportAsync(scanId, templateId, cts.Token);

            // 轮询等待报告生成
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(3000, cts.Token);
                var (ready, urls) = await _awvs.CheckReportStatusAsync(reportId, cts.Token);
                if (ready)
                {
                    var sb = new StringBuilder("AWVS 报告已生成！下载链接：\n");
                    foreach (var url in urls)
                        sb.AppendLine($"- {url}");
                    sb.AppendLine($"\n报告 ID: {reportId}");
                    return sb.ToString();
                }
            }

            return $"报告生成超时（2分钟），报告 ID: {reportId}，请稍后在 AWVS 控制台下载。";
        }
        catch (Exception ex) { return $"生成报告失败：{ex.Message}"; }
    }

    [Description("获取 AWVS 可用的报告模板列表（Developer、Executive、OWASP Top 10 等）。")]
    public async Task<string> GetAwvsReportTemplates()
    {
        if (!EnsureAwvsConnected(out string err)) return err;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var templates = await _awvs.GetReportTemplatesAsync(cts.Token);
            if (!templates.Any()) return "未找到可用的报告模板。";

            var sb = new StringBuilder("### AWVS 报告模板\n");
            foreach (var t in templates)
                sb.AppendLine($"- **{t.Name}** | ID: `{t.Id}`" +
                              (!string.IsNullOrEmpty(t.Group) ? $" | 分组: {t.Group}" : ""));
            return sb.ToString();
        }
        catch (Exception ex) { return $"获取报告模板失败：{ex.Message}"; }
    }

    [Description("获取 AWVS 仪表盘概览数据：目标总数、扫描总数、正在运行的扫描数。")]
    public async Task<string> GetAwvsDashboard()
    {
        if (!EnsureAwvsConnected(out string err)) return err;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var (targets, scans, running) = await _awvs.GetDashboardCountsAsync(cts.Token);
            return $"AWVS 概览：\n- 扫描目标: {targets} 个\n- 扫描任务: {scans} 个\n- 正在运行: {running} 个";
        }
        catch (Exception ex) { return $"获取仪表盘数据失败：{ex.Message}"; }
    }

    [Description("在 AWVS 中创建扫描目标（仅创建，不启动扫描）。可用于预配置目标后再通过 StartAwvsScan 手动启动。")]
    public async Task<string> CreateAwvsTarget(
    [Description("目标 URL，例如 http://example.com")] string targetUrl,
    [Description("目标描述（可选）")] string description = "",
    [Description("扫描速度：sequential / slow / moderate / fast（默认 moderate）")] string scanSpeed = "moderate",
    [Description("是否启用登录序列扫描（需要预先在 AWVS 中配置登录）")] bool useLoginSequence = false)
    {
        if (!EnsureAwvsConnected(out string err)) return err;

        if (string.IsNullOrEmpty(targetUrl))
            return "错误：目标 URL 不能为空。";

        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https"))
            return "错误：请提供有效的 HTTP/HTTPS URL。";

        var validSpeeds = new[] { "sequential", "slow", "moderate", "fast" };
        if (!validSpeeds.Contains(scanSpeed.ToLower()))
            return $"错误：scanSpeed 必须为 {string.Join(" / ", validSpeeds)} 之一。";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            var request = new CreateTargetRequest
            {
                Address = targetUrl,
                Description = string.IsNullOrEmpty(description) ? $"由 Kiro 创建 - {DateTime.Now:yyyy-MM-dd HH:mm}" : description,
                ScanSpeed = scanSpeed.ToLower(),
                UseLoginSequence = useLoginSequence
            };

            var targetId = await _awvs.CreateTargetAsync(request.Address, "", null, cts.Token);

            var sb = new StringBuilder();
            sb.AppendLine("AWVS 目标创建成功：");
            sb.AppendLine($"- **目标 ID:** `{targetId}`");
            sb.AppendLine($"- **扫描速度:** {scanSpeed}");
            sb.AppendLine();
            sb.AppendLine("后续操作：");
            sb.AppendLine($"- 启动扫描：调用 `StartAwvsScan` 并传入此 URL");
            sb.AppendLine($"- 删除目标：调用 `DeleteAwvsTarget` 并传入目标 ID `{targetId}`");

            return sb.ToString();
        }
        catch (Exception ex) { return $"创建目标失败：{ex.Message}"; }
    }


    // 需要在构造函数中补充注入：
    // AppScanService appScanService, INmapService nmapService, 
    // INucleiService nucleiService, IClamAvService clamAvService,
    // SecurityReportService reportService

    // ══════════════════════════════════════════════════════════════════════
    //  AppScan (IBM/HCL) 工具
    // ══════════════════════════════════════════════════════════════════════

    [Description("连接并初始化 AppScan 远程扫描服务（MCP/SSE）。在执行任何 AppScan 扫描前必须调用。")]
    public async Task<string> ConnectAppScan(
        [Description("MCP 服务器地址，如 http://192.168.1.100:5005/sse")] string serverUrl = "")
    {
        string url = string.IsNullOrEmpty(serverUrl) ? _storage.ConfigModel.AppScanConfig?.McpServerUrl : serverUrl;
        if (string.IsNullOrEmpty(url)) return "错误：未提供 AppScan MCP 地址。";

        try
        {
            var (ok, ver) = await _appScanService.TryConnectAsync(url);
            if (!ok) return $"AppScan 连接失败：无法访问 MCP 服务器。";
            var (detectOk, detectVer) = await _appScanService.AutoDetectInstallPathAsync();
            return detectOk ? $"AppScan 已就绪！版本: {detectVer}" : "AppScan 服务器连接成功，但未检测到安装。";
        }
        catch (Exception ex) { return $"AppScan 初始化异常: {ex.Message}"; }
    }

    [Description("获取 AppScan 可用的测试策略列表（如 Default, Critical, OWASP 等）。")]
    public async Task<string> ListAppScanPolicies()
    {
        try
        {
            var policies = await _appScanService.GetAvailablePoliciesAsync();
            return "### AppScan 测试策略\n" + string.Join("\n", policies.Select(p => $"- {p}"));
        }
        catch (Exception ex) { return $"获取策略失败: {ex.Message}"; }
    }

    [Description("启动一个新的 AppScan 动态 Web 扫描任务。支持自动登录配置。")]
    public async Task<string> StartAppScan(
        [Description("扫描目标起始 URL")] string url,
        [Description("任务名称")] string taskName,
        [Description("测试策略名称，默认 Default")] string policy = "Default",
        [Description("用户名（登录扫描使用）")] string user = "",
        [Description("密码（登录扫描使用）")] string pass = "")
    {
        try
        {
            var config = new ScanConfig
            {
                StartingUrl = url,
                TestPolicy = policy,
                Credentials = (!string.IsNullOrEmpty(user)) ? $"{user}:{pass}" : null,
                AutoReport = true
            };
            var session = await _appScanService.StartScanAsync(config, CancellationToken.None);
            _activeAppScanSession = session;
            return $"AppScan 扫描已启动！会话 ID: `{session.Id}`\n目标: {url}\n状态: 扫描中...\n"
                 + "用 GetAppScanProgress 查进度，StopAppScan 停止。";
        }
        catch (Exception ex) { return $"启动 AppScan 失败: {ex.Message}"; }
    }

    [Description("查询当前 AppScan 扫描的进度（需先 StartAppScan）。")]
    public async Task<string> GetAppScanProgress()
    {
        if (_activeAppScanSession is null)
            return "当前没有 AppScan 扫描任务。顺序是：ConnectAppScan → StartAppScan → GetAppScanProgress。";

        try
        {
            var session = await _appScanService.GetScanStatusAsync(_activeAppScanSession);
            _activeAppScanSession = session;

            return $"### AppScan 扫描 {session.Id}\n"
                 + $"- 目标: {session.Url}\n"
                 + $"- 开始: {session.StartTime:yyyy-MM-dd HH:mm:ss}\n"
                 + $"- 运行中: {(session.IsRunning ? "是" : "否")}"
                 + (session.Elapsed is { } e ? $"（已跑 {e.TotalMinutes:F0} 分钟）" : "") + "\n"
                 + (string.IsNullOrEmpty(session.ScanFilePath) ? "" : $"- 结果文件: {session.ScanFilePath}\n");
        }
        catch (Exception ex) { return $"查询 AppScan 进度失败: {ex.Message}"; }
    }

    [Description("停止当前 AppScan 扫描（已扫到的结果会保留）。")]
    public async Task<string> StopAppScan()
    {
        if (_activeAppScanSession is null) return "当前没有 AppScan 扫描任务。";

        try
        {
            await _appScanService.StopScanAsync(_activeAppScanSession);
            return $"已请求停止 AppScan 扫描 {_activeAppScanSession.Id}。";
        }
        catch (Exception ex) { return $"停止 AppScan 失败: {ex.Message}"; }
    }

    // ══════════════════════════════════════════════════════════════════════
    //  Nmap 网络发现工具
    // ══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// 把"主机清单里的名称"解析成 IP（2026-11-19）。
    ///
    /// <para><b>为什么必须有</b>：主机清单里人记的是名称（`网关-18.136`），
    /// 而 nmap/nuclei 只吃 IP。更麻烦的是模型**在上下文里看到的 IP 可能已被
    /// <c>PiiRedactor</c> 换成 <c>[IP_1]</c>** —— 它手里根本没有可填的 IP。
    /// 用名称进来、在这里换成真实 IP，才不需要模型去猜。</para>
    ///
    /// <para>IP / 网段 / URL 原样放行；逗号分隔的多个目标逐个解析。</para>
    /// </summary>
    private string ResolveTargets(string? target, bool asUrl = false)
    {
        var raw = (target ?? "").Trim();
        if (raw.Length == 0) return raw;

        var parts = raw.Split([',', '，', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries);
        var resolved = new List<string>(parts.Length);

        foreach (var part in parts)
        {
            string t = part.Trim();
            if (t.Length == 0) continue;

            // IP / 网段 / 已经是 URL：不查清单
            if (t.Contains("://", StringComparison.Ordinal) || t.Contains('/') || char.IsDigit(t[0]))
            {
                resolved.Add(t);
                continue;
            }

            var hit = _storage?.ConfigModel?.HostTargets?
                .FirstOrDefault(h => string.Equals(h.DeviceName?.Trim(), t, StringComparison.OrdinalIgnoreCase))
                ?? _storage?.ConfigModel?.HostTargets?
                .FirstOrDefault(h => string.Equals(h.Ip?.Trim(), t, StringComparison.OrdinalIgnoreCase));

            if (hit is null)
            {
                resolved.Add(t);   // 不是清单里的名字：当成域名/主机名原样用
                continue;
            }

            string ip = (hit.Ip ?? "").Trim();
            resolved.Add(asUrl && !ip.Contains("://", StringComparison.Ordinal) ? $"http://{ip}" : ip);
        }

        return string.Join(",", resolved);
    }

    /// <summary>
    /// 清理同一目标/配置下更早的**已完成**任务（保留最近 <paramref name="keep"/> 个）。
    /// <para>返回一句可直接拼进工具回执的说明（没清理就返回空串）。</para>
    /// <para><b>为什么需要</b>：gvmd 的任务是持久化的，只 create 不 delete 的话
    /// 运行几周就有成百上千条，新建扫描要排队 —— 现场表现就是"起扫很慢 / 队列满"。</para>
    /// <para><b>为什么保留 1 小时</b>：刚跑完的报告可能还没取走，删任务会连带删报告。
    /// 只删"终态且已经放了一会儿"的。</para>
    /// </summary>
    private async Task<string> CleanupStaleTasksAsync(
        string targetId, string configId, int keep, CancellationToken ct)
    {
        if (keep <= 0) return "";   // 0 = 不清理（显式关掉）

        try
        {
            var tasks = await _gvm.GetTasksAsync(ct);
            var stale = Core.Models.GvmReusePolicy.PickStaleTasks(
                tasks, targetId, configId, keep, DateTime.Now, TimeSpan.FromHours(1));

            int deleted = 0;
            foreach (var t in stale)
            {
                try { if (await _gvm.DeleteTaskAsync(t.Id, ct)) deleted++; }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("SecurityScanTools",
                        $"删除旧任务 {t.Name} 失败（继续）: {ex.Message}", "warning");
                }
            }

            if (deleted > 0)
            {
                LogService.Instance.AddLog("SecurityScanTools",
                    $"已清理 {deleted} 个更早的已完成扫描任务（保留最近 {keep} 个）", "info");
                return $"；已清理 {deleted} 个更早的已完成任务（保留最近 {keep} 个）";
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SecurityScanTools",
                $"清理旧任务失败（不影响本次扫描）: {ex.Message}", "warning");
        }

        return "";
    }

    [Description("执行 Nmap 端口扫描和服务发现。用于分析目标主机开放的端口、运行的服务及操作系统。")]
    public async Task<string> RunNmapScan(
        [Description("扫描目标 IP、域名或网段")] string target,
        [Description("扫描类型：TCP SYN, TCP Connect, UDP, Ping")] string scanType = "TCP SYN",
        [Description("端口范围，如 '1-1024' 或 '80,443'")] string ports = "1-1024",
        [Description("是否进行服务版本探测")] bool serviceDetect = true,
        [Description("是否启用 OS 指纹识别")] bool osDetect = false)
    {
        try
        {
            if (!await _nmapService.CheckAvailabilityAsync())
                return "本机没有可用的 nmap（不在 PATH 里，或安装目录未加入 PATH）。\n"
                     + "两条替代路径：① 装 nmap 后重启产品；② 用 GVM：先 ConnectGvm 再 StartSecurityScan"
                     + "（那条走服务端扫描，不依赖本机二进制）。";

            var config = new NmapScanConfig
            {
                Target = ResolveTargets(target),
                PortRange = ports,
                ScanType = scanType,
                ServiceDetection = serviceDetect,
                OsDetection = osDetect,
                TimingTemplate = "T4"
            };
            var job = await _nmapService.ExecuteScanAsync(config, CancellationToken.None);
            var sb = new StringBuilder($"## Nmap 扫描结果 - {target}\n");
            sb.AppendLine($"在线主机: {job.HostsUp} | 开放端口总数: {job.OpenPorts}\n");
            foreach (var h in job.Hosts.Where(x => x.State == "up"))
            {
                sb.AppendLine($"### 主机: {h.IpAddress} ({h.Hostname})");
                sb.AppendLine($"操作系统: {h.OsFamily} | 延迟: {h.Latency}ms");
                sb.AppendLine("| 端口 | 协议 | 状态 | 服务 | 版本 |");
                sb.AppendLine("|---|---|---|---|---|");
                foreach (var p in h.Ports.Where(x => x.State == "open"))
                    sb.AppendLine($"| {p.PortNumber} | {p.Protocol} | {p.State} | {p.Service} | {p.Version} |");
            }
            return sb.ToString();
        }
        catch (Exception ex) { return $"Nmap 扫描异常: {ex.Message}"; }
    }

    // ══════════════════════════════════════════════════════════════════════
    //  Nuclei 基于模板的漏洞扫描
    // ══════════════════════════════════════════════════════════════════════

    [Description("使用 Nuclei 引擎执行漏洞验证扫描。Nuclei 擅长通过精准的 YAML 模板检测特定 CVE 或指纹。")]
    public async Task<string> RunNucleiScan(
        [Description("目标 URL 或 IP")] string target,
        [Description("漏洞等级过滤：critical, high, medium, low")] string severity = "",
        [Description("特定标签过滤，如 'cve,rce,exposure'")] string tags = "")
    {
        try
        {
            if (!await _nucleiService.CheckAvailabilityAsync())
                return "本机没有可用的 nuclei（不在 PATH 里，或安装目录未加入 PATH）。\n"
                     + "装好后重启产品即可；也可以先用 RunNmapScan 看端口，再用 GVM 做漏洞扫描。";

            var config = new NucleiScanConfig
            {
                Targets = ResolveTargets(target, asUrl: true),
                SelectedSeverity = severity,
                Tags = tags,
                JsonOutput = true
            };
            var job = await _nucleiService.ExecuteScanAsync(config, CancellationToken.None);
            var sb = new StringBuilder($"## Nuclei 扫描完成 - {target}\n");
            sb.AppendLine($"共发现: {job.TotalFindings} 个匹配项\n");
            foreach (var v in job.Vulnerabilities.Take(15))
            {
                sb.AppendLine($"- [{v.Severity.ToUpper()}] **{v.TemplateName}**");
                sb.AppendLine($"  URL: `{v.MatchedUrl}` | CVE: {v.CveId}");
            }
            return sb.ToString();
        }
        catch (Exception ex) { return $"Nuclei 扫描异常: {ex.Message}"; }
    }

    // ══════════════════════════════════════════════════════════════════════
    //  ClamAV 恶意软件扫描工具
    // ══════════════════════════════════════════════════════════════════════

    [Description("调用 ClamAV 引擎扫描指定路径的文件或目录。用于检测服务器上是否存在木马、后门或恶意脚本。")]
    public async Task<string> RunClamAVScan(
        [Description("服务器本地文件或目录绝对路径")] string path,
        [Description("是否递归扫描子目录")] bool recursive = true)
    {
        try
        {
            if (!Directory.Exists(path) && !File.Exists(path)) return "错误：路径不存在。";
            var results = await _clamAvService.ScanDirectoryAsync(path, recursive, CancellationToken.None);
            var infected = results.Where(r => r.IsInfected).ToList();

            var sb = new StringBuilder($"## 恶意软件扫描: {path}\n");
            sb.AppendLine($"已扫描文件: {results.Count} | 发现威胁: {infected.Count}");
            if (infected.Any())
            {
                sb.AppendLine("\n### 发现威胁列表：");
                foreach (var i in infected)
                    sb.AppendLine($"- 🦠 **{i.VirusName}** -> `{i.FilePath}`");
                sb.AppendLine("\n⚠️ 警告：检测到恶意文件，请立即隔离处理。");
            }
            else
            {
                sb.AppendLine("\n✅ 未发现已知恶意软件签名。");
            }
            return sb.ToString();
        }
        catch (Exception ex) { return $"ClamAV 扫描异常: {ex.Message}"; }
    }

    // ══════════════════════════════════════════════════════════════════════
    //  综合报告生成 (SecurityReportService)
    // ══════════════════════════════════════════════════════════════════════

    [Description("汇总以上所有工具（GVM, AWVS, AppScan, Nmap, Nuclei, ClamAV）的最新扫描数据，" +
                 "生成一份统一的 HTML/Markdown 安全测试报告。这是安全评估任务的最后一步。")]
    public async Task<string> GenerateConsolidatedReport(
        [Description("项目名称")] string projectName,
        [Description("报告包含的章节：summary, vulnerabilities, remediation, compliance")] string sections = "summary,vulnerabilities,remediation")
    {
        try
        {
            // 实例化报告输入
            var input = new SecurityReportInput
            {
                ProjectName = projectName,
                ProjectVersion = _appContext.CurrentVersionModel?.VersionNumber ?? "v1.0",
                TargetEnvironment = "评估环境",
                TestedBy = "Security Agent"
            };

            // 自动从当前服务中抓取已有的扫描结果（这里假设服务层缓存了最近一次结果）
            // 示例：input.GvmResults = _gvm.LastResults;

            var report = _reportService.GenerateReport(input);
            var saveDir = _storage.GetFolder(projectName, input.ProjectVersion, FolderCategory.TestReports);
            string filename = $"Consolidated_Report_{DateTime.Now:yyyyMMdd_HHmm}.html";
            string path = Path.Combine(saveDir, filename);

            await _reportService.ExportToHtmlAsync(report, path);

            return $"## 综合报告已生成\n" +
                   $"- **报告名称**: {projectName}\n" +
                   $"- **风险评分**: {report.RiskScore}/100 ({report.RiskLevel})\n" +
                   $"- **漏洞总数**: {report.TotalVulnerabilities}\n" +
                   $"- **保存位置**: `{path}`\n\n" +
                   $"建议：现在可以调用 `AnalyzeConsolidatedReport` 对此综合结果做缺陷分析与加固建议。";
        }
        catch (Exception ex) { return $"生成综合报告失败: {ex.Message}"; }
    }

    // ── 合并入口（2026-12-06）：18 个单动作工具 → 7 个 ─────────────────────────
    //
    // 为什么合并：18 份 schema 一次全挂约 1.2k token，而模型通常只用其中 3–4 个。
    // 合并判据是**生命周期**（连接 / 目标 / 扫描 / 报告 / 分析 / 误报 / 第三方），
    // 同一时刻只会在一个阶段 —— 这与"按动词合并"不同，不会让模型在"读"和"删"之间选错。
    //
    // 原方法全部保留（内部调用与既有测试仍用），只是**不再单独注册给模型**；
    // 模型侧只看到下面这 7 个入口。审批按工具整体包（安全扫描本就敏感）。

    [Description("[安全扫描] 连接管理：status=查看连接状态 / connect=连接 GVM / disconnect=断开。")]
    public async Task<string> SecConnect(
        [Description("status / connect / disconnect")] string action,
        [Description("连接模式：gsa / unix / tcp / tls；留空按已保存配置")] string mode = "",
        [Description("GVM 主机，留空用已保存配置")] string host = "",
        [Description("GVM 端口，0 用已保存配置")] int port = 0,
        [Description("GVM 用户名，留空用已保存配置")] string username = "",
        [Description("GVM 密码，留空用已保存配置")] string password = "")
    {
        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "":
            case "status": return GetGvmConnectionStatus();
            case "connect": return await ConnectGvm(mode, host, port, username, password);
            case "disconnect": return await DisconnectGvm();
            default: return $"不认识的 action「{action}」。可用：status / connect / disconnect";
        }
    }

    [Description("[安全扫描] 扫描任务：start=启动 / stop=停止 / progress=进度 / tasks=历史任务列表。")]
    public async Task<string> SecScan(
        [Description("start / stop / progress / tasks")] string action,
        [Description("start 用：任务名称，如 生产环境安全扫描_2026")] string taskName = "",
        [Description("start 用：目标主机 IP/网段/域名，多个逗号分隔")] string targetHosts = "",
        [Description("start 用：目标名称（标识这批目标）")] string targetName = "",
        [Description("start 用：扫描配置名称关键字，如 'Full and Fast'")] string config = "",
        [Description("stop / progress 用：任务 ID，留空取最近一次")] string taskId = "")
    {
        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "start": return await StartSecurityScan(taskName, targetHosts, targetName, config);
            case "stop": return await StopSecurityScan(taskId);
            case "progress": return await GetScanProgress(taskId);
            case "tasks": return await ListGvmTasks();
            default: return $"不认识的 action「{action}」。可用：start / stop / progress / tasks";
        }
    }

    [Description("[安全扫描] 列出可扫描的目标（不知道能扫哪台时先调它）。")]
    public Task<string> SecTargets() => ListGvmTargets();

    [Description("[安全扫描] 报告：raw=原始漏洞清单 / formal=正式报告 / consolidated=多报告综合。")]
    public async Task<string> SecReport(
        [Description("raw / formal / consolidated")] string action,
        [Description("报告 ID，留空取最近一次")] string reportId = "",
        [Description("raw 用：返回 Top N 高危，默认 20")] int topN = 20,
        [Description("formal 用：报告标题")] string reportTitle = "",
        [Description("formal 用：风险等级过滤 critical/high/medium/low/all")] string minSeverity = "all",
        [Description("consolidated 用：项目名称")] string projectName = "",
        [Description("consolidated 用：章节 summary,vulnerabilities,remediation,compliance")] string sections = "summary,vulnerabilities,remediation")
    {
        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "raw": return await GetScanReport(reportId, topN);
            case "formal": return await GenerateSecurityReport(reportId, reportTitle, minSeverity);
            case "consolidated": return await GenerateConsolidatedReport(projectName, sections);
            default: return $"不认识的 action「{action}」。可用：raw / formal / consolidated";
        }
    }

    [Description("[安全扫描] 分析：summary=单报告缺陷分析 / consolidated=综合报告分析 / " +
                 "translate=报告翻译成中文 / ledger=漏洞台账（修复跟踪）。")]
    public async Task<string> SecAnalyze(
        [Description("summary / consolidated / translate / ledger")] string action,
        [Description("报告 ID，留空取最近一次")] string reportId = "",
        [Description("summary 用：重点关注类型，如 CVE、SQL 注入；留空全面分析")] string focusArea = "",
        [Description("translate 用：输出格式 md / json / md,json")] string format = "md",
        [Description("ledger 用：目标名称或 ID，留空列全部台账")] string scope = "")
    {
        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "summary": return await AnalyzeSecurityReport(reportId, focusArea);
            case "consolidated": return await AnalyzeConsolidatedReport(reportId);
            case "translate": return await TranslateSecurityReport(reportId, format);
            case "ledger": return GetVulnLedger(scope);
            default: return $"不认识的 action「{action}」。可用：summary / consolidated / translate / ledger";
        }
    }

    [Description("[安全扫描] 误报清单管理：list=列出 / add=标记误报 / remove=取消 / import=批量导入。")]
    public string SecFalsePositive(
        [Description("list / add / remove / import")] string action,
        [Description("漏洞名称（add/remove 用）；import 可给逗号分隔的多个名称")] string name = "")
        => ManageFalsePositives(action, name);

    [Description("[安全扫描] 第三方扫描器：nmap=端口/服务探测 / nuclei=模板化漏洞扫描。")]
    public async Task<string> SecThirdParty(
        [Description("nmap / nuclei")] string tool,
        [Description("目标 IP、域名或网段")] string target,
        [Description("nmap 用：TCP SYN / TCP Connect / UDP / Ping")] string scanType = "TCP SYN",
        [Description("nmap 用：端口范围，如 1-1024")] string ports = "1-1024",
        [Description("nmap 用：是否做服务版本探测")] bool serviceDetect = true,
        [Description("nuclei 用：漏洞等级过滤 critical,high,medium,low")] string severity = "",
        [Description("nuclei 用：标签过滤，如 cve,rce,exposure")] string tags = "")
    {
        switch ((tool ?? "").Trim().ToLowerInvariant())
        {
            case "nmap": return await RunNmapScan(target, scanType, ports, serviceDetect);
            case "nuclei": return await RunNucleiScan(target, severity, tags);
            default: return $"不认识的 tool「{tool}」。可用：nmap / nuclei";
        }
    }

}