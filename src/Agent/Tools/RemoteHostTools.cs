using System.ComponentModel;
using System.Text;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Prism.Events;
using Tools.Services;

namespace Agent.Tools;

/// <summary>
/// 远程主机操作（SSH）：列主机 / 一次性执行命令 / SFTP 传文件。
///
/// <para><b>与终端的区别</b>：<c>ConnectHost + SendTerminalCommand</c> 是交互式会话（人工终端里打字、
/// 刮回显），适合 <c>top</c>、安装向导这类必须 tty 的活；这三条是**一次性通道**，
/// 拿得到 exit code、stdout/stderr 分开、不依赖终端面板是否打开。
/// 只读排查优先用它 —— 一次请求一条命令，结论可核对。</para>
///
/// <para><b>安全</b>：执行与传输都包了审批（<c>ApprovalRequiredAIFunction</c>），
/// 用户看到的是完整命令/路径；凭据只活在服务端，任何返回值都不含密码。</para>
/// </summary>
public static class RemoteHostTools
{
    private static HostShellService? _shell;
    private static IEventAggregator? _ea;
    private static IStorageService? _storage;

    /// <summary>审批通道：全局串行 + fail-closed（无 UI / 异常 / 取消一律拒绝）。</summary>
    private static readonly Agent.Services.AgentApprovalChannel Approval = new();

    /// <summary>单测与离线 harness 的替身（返回 true = 用户同意）。</summary>
    internal static Func<Core.Models.ToolApprovalPrompt, bool>? ApprovalOverride { get; set; }

    /// <summary>单次回传上限：stdout 6000 / stderr 2000 字符（超长建议重定向到文件再 tail）。</summary>
    private const int MaxStdOut = 6000;
    private const int MaxStdErr = 2000;

    /// <summary>镜像到终端面板的上限：面板是给人看的，比回给模型的更短。</summary>
    private const int MaxMirrorChars = 4000;

    public static void Init(IStorageService storage, IEventAggregator? ea = null)
    {
        _shell = new HostShellService(storage);
        _ea = ea;
        _storage = storage;
    }

    /// <summary>
    /// ★★★ 2026-11-17：把"命令 + 结果"镜像进内置终端面板（只追加，不执行）。
    ///
    /// <para>这样做是为了同时满足两件本来冲突的事：<b>用户看得见每条远程命令</b>
    /// （原来那条规矩的初衷），以及<b>模型拿到 exit code / stdout / stderr</b>
    /// （终端刮回显给不了的东西）。镜像失败绝不影响执行结果。</para>
    /// </summary>
    private static void Mirror(string text)
    {
        if (_ea is null || string.IsNullOrWhiteSpace(text)) return;

        try
        {
            _ea.GetEvent<OpenLogPanelEvent>().Publish();
            _ea.GetEvent<SwitchLogTabEvent>().Publish(2);
            _ea.GetEvent<AppendTerminalTextEvent>().Publish(text);
        }
        catch
        {
            // 终端面板没建 / 已关闭：照样返回结果
        }
    }

    /// <summary>
    /// 给同程序集的其它远程执行入口复用（如终端会话里的 <c>SendTerminalCommand</c>）：
    /// 走同一条审批通道、同一个测试替身，**fail-closed**。
    /// </summary>
    public static bool RequestApproval(ToolApprovalPrompt prompt)
    {
        if (prompt is null) return false;
        if (ApprovalOverride is not null) return ApprovalOverride(prompt);
        return Approval.Request(prompt);
    }

    /// <summary>向用户要一次批准：主机、命令原文、风险说明都给全。拿不到答复 = 拒绝（fail-closed）。</summary>
    private static bool AskApproval(RemoteCommandClass kind, HostTarget target, int port, string content, string reason)
    {
        var prompt = new Core.Models.ToolApprovalPrompt
        {
            ToolName = "RemoteHostExec",
            Headline = kind == RemoteCommandClass.ReadOnly
                ? $"允许对 {target.Ip} 的只读命令（本会话后续只读不再询问）"
                : $"允许在 {target.Ip} 上执行命令",
            Content = $"# {target.User}@{target.Ip}:{port}\n{content}",
            IsCommand = true,
            Language = "bash",
            Warning = reason,
        };

        if (ApprovalOverride is not null) return ApprovalOverride(prompt);
        return Approval.Request(prompt);
    }

    /// <summary>镜像文本：一眼看出"在哪台机器上跑了什么、结果如何"。</summary>
    public static string BuildMirrorText(HostShellResult r, int maxChars = MaxMirrorChars)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[{r.User}@{r.Host}:{r.Port}] $ {r.Command}");

        if (r.StdOut.Length > 0)
            sb.AppendLine(r.StdOut.Length > maxChars ? r.StdOut[..maxChars] + "\n…（输出过长，已截断）" : r.StdOut);

        if (r.StdErr.Length > 0)
            sb.AppendLine("[stderr] " + (r.StdErr.Length > 1000 ? r.StdErr[..1000] + "…" : r.StdErr));

        sb.AppendLine($"— exit={r.ExitCode}  {r.ElapsedMs} ms");
        return sb.ToString();
    }

    [Description("列出可远程操作的主机：IP、登录用户、端口、系统、用途、主机密钥是否已记录。不含密码，也读不到密码。")]
    public static string RemoteHostList()
    {
        if (_shell is null) return NotReady();

        try
        {
            return FormatHostList(_shell.Hosts);
        }
        catch (Exception ex)
        {
            return $"错误: 读取主机列表失败：{ex.Message}";
        }
    }

    // ── 增：新增主机 / 加入监控（2026-11-19）──────────────────────────────
    //
    // ★ 为什么做成工具：过去只能人去「部署/监控」页手填。用户说"把这台机器加进来并纳入监控"，
    //   agent 只能回"请你在界面上加一下"—— 这是最典型的"能操作产品"缺口。
    // ★ 为什么必须审批：它写的是**凭据**（口令/私钥路径）。审批弹窗让人看清目标机与账号，
    //   返回值一律不回显口令。

    [Description("新增一台运维主机（写进主机清单；可选同时纳入 node_exporter 监控）。" +
                 "凭据只落本地配置，返回值不回显口令。已存在同 IP 或同名时不重复添加。")]
    public static string RemoteHostAdd(
        [Description("主机名称（后续 RemoteHostExec 用它最稳，如 网关-18.136）")] string name,
        [Description("IP 或主机名")] string host,
        [Description("SSH 用户，默认 root")] string user = "root",
        [Description("SSH 端口，默认 22")] int port = 22,
        [Description("登录口令（明文存本地配置；能用免密私钥就别填）")] string password = "",
        [Description("免密私钥路径或文件名（如 id_ed25519），留空自动在 ~/.ssh 里找")] string privateKeyPath = "",
        [Description("系统类型：Kylin / Euler / Win")] string osType = "Kylin",
        [Description("用途类型：Publish / Collect / Platform")] string type = "Publish",
        [Description("是否同时纳入监控")] bool monitor = false,
        [Description("监控指标端口（node_exporter 默认 9100）")] int monitorPort = 9100)
    {
        if (_storage is null) return "错误：主机工具未初始化（缺少存储服务）。";
        if (string.IsNullOrWhiteSpace(host)) return "错误：host 不能为空。";

        var cfg = _storage.ConfigModel;
        string ip = host.Trim();
        string device = string.IsNullOrWhiteSpace(name) ? ip : name.Trim();

        var existing = cfg.HostTargets.FirstOrDefault(h =>
            string.Equals(h.Ip?.Trim(), ip, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return $"未新增：主机 [{ip}] 已存在（名称：{existing.DeviceName ?? existing.Ip}，用户：{existing.User}，端口：{existing.Port}）。\n"
                 + "要改配置请先在「部署」页删掉旧的，或告诉我要改哪一项 —— 我不做静默覆盖（凭据被悄悄换掉最难排查）。";
        }

        // 枚举只有三个值（Kylin/Euler/Win、Publish/Collect/Platform），而模型很爱写
        // Linux/Ubuntu/CentOS —— 直接 TryParse 失败会静默落到默认值，用户看到的系统类型就错了。
        if (!Enum.TryParse<HostOs>(osType?.Trim(), ignoreCase: true, out var os))
        {
            string o = (osType ?? "").Trim();
            os = o.Contains("win", StringComparison.OrdinalIgnoreCase) ? HostOs.Win
                : o.Contains("euler", StringComparison.OrdinalIgnoreCase) ? HostOs.Euler
                : HostOs.Kylin;   // 麒麟/统信/CentOS/Ubuntu 等一律按麒麟档（同一套包管理习惯）
        }

        if (!Enum.TryParse<HostType>(type?.Trim(), ignoreCase: true, out var kind))
        {
            string t = (type ?? "").Trim();
            kind = t.Contains("collect", StringComparison.OrdinalIgnoreCase) ? HostType.Collect
                 : t.Contains("platform", StringComparison.OrdinalIgnoreCase) ? HostType.Platform
                 : HostType.Publish;
        }

        var target = new HostTarget
        {
            DeviceName = device,
            Ip = ip,
            User = string.IsNullOrWhiteSpace(user) ? "root" : user.Trim(),
            Port = port <= 0 ? 22 : port,
            Os = os,
            Type = kind,
            Password = password ?? "",
            PrivateKeyPath = privateKeyPath ?? "",
            MonitorEnabled = monitor,
            MonitorPort = monitorPort > 0 ? monitorPort : HostLinkService.DefaultMonitorPort,
        };

        cfg.HostTargets.Add(target);

        string monitorNote = "";
        if (monitor)
        {
            var entry = HostLinkService.EnsureMonitorEntry(target, cfg.HostConfig);
            if (!cfg.HostConfig.Contains(entry)) cfg.HostConfig.Add(entry);
            monitorNote = $"；已纳入监控（{entry.Host}:{entry.Port}，{entry.ModeLabel}）";
        }

        _storage.SaveAppConfig("新增运维主机");
        PublishConfigChanged();

        // ★ 返回值只说"加了什么"，不回显口令/私钥口令
        return $"已新增主机：{device}（{ip}:{target.Port}，用户 {target.User}，{target.Os}，{target.Type}）{monitorNote}。\n"
             + "下一步可以直接 RemoteHostExec(host=\"" + device + "\", command=\"uname -a\") 验证连通性。";
    }

    [Description("把一台机器加入监控（Node Exporter 直连 / Prometheus），只动监控清单，不建 SSH 档案。" +
                 "已在监控清单里则更新端口与模式。")]
    public static string MonitorAddTarget(
        [Description("IP 或主机名")] string host,
        [Description("显示名称，留空用 IP")] string name = "",
        [Description("指标端口，node_exporter 默认 9100")] int port = 9100,
        [Description("采集模式：node（直连 /metrics）或 prometheus")] string mode = "node",
        [Description("Prometheus 模式下的服务地址，如 http://192.168.1.10:9090")] string prometheusUrl = "",
        [Description("Prometheus 里的 instance 标签，如 192.168.1.10:9100")] string prometheusInstance = "",
        [Description("采集间隔（秒），默认 15")] int intervalSeconds = 15)
    {
        if (_storage is null) return "错误：监控工具未初始化（缺少存储服务）。";
        if (string.IsNullOrWhiteSpace(host)) return "错误：host 不能为空。";

        var cfg = _storage.ConfigModel;
        string ip = host.Trim();
        int p = port > 0 ? port : HostLinkService.DefaultMonitorPort;
        bool useProm = (mode ?? "").Trim().ToLowerInvariant() is "prometheus" or "prom";

        var existing = HostLinkServiceStableLookup(cfg.HostConfig, ip, p);
        var entry = existing ?? new HostConfig
        {
            Id = HostLinkService.StableId(ip, p),
            Host = ip,
            Port = p,
        };

        entry.Host = ip;
        entry.Port = p;
        if (!string.IsNullOrWhiteSpace(name)) entry.Name = name.Trim();
        entry.MonitorMode = useProm ? MonitorMode.Prometheus : MonitorMode.NodeExporter;
        if (!string.IsNullOrWhiteSpace(prometheusUrl)) entry.PrometheusUrl = prometheusUrl.Trim();
        if (!string.IsNullOrWhiteSpace(prometheusInstance)) entry.PrometheusInstance = prometheusInstance.Trim();
        if (intervalSeconds > 0) entry.ScrapeIntervalSeconds = intervalSeconds;
        entry.IsEnabled = true;

        if (existing is null) cfg.HostConfig.Add(entry);

        _storage.SaveAppConfig("加入监控");
        PublishConfigChanged();

        return $"{(existing is null ? "已加入监控" : "已更新监控配置")}：{entry.DisplayName} → {entry.ActiveEndpoint}"
             + $"（{entry.ModeLabel}，每 {entry.ScrapeIntervalSeconds}s）。"
             + (useProm ? "\n提示：Prometheus 模式下 instance 标签要写对，否则查不到该机器的历史数据。" : "");
    }

    /// <summary>按 ip+port 找监控条目（复用 HostLinkService 的归一化判据）。</summary>
    private static HostConfig? HostLinkServiceStableLookup(IEnumerable<HostConfig> monitors, string ip, int port)
    {
        string id = HostLinkService.StableId(ip, port);
        var list = monitors.ToList();
        return list.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault(m => string.Equals(m.Host?.Trim(), ip, StringComparison.OrdinalIgnoreCase)
                                           && m.Port == port);
    }

    /// <summary>写完主机/监控后让配置驱动的页面重新读一次（不广播就只好了"当前页"）。</summary>
    private static void PublishConfigChanged()
    {
        try { _ea?.GetEvent<Core.Events.UserConfigChangedEvent>().Publish(); } catch { }
    }

    [Description("在远程主机上**一次性**执行 shell 命令，返回 exit code / stdout / stderr / 耗时。"
        + "非交互（不能跑 top/vi 这类要终端的），每次调用都要用户审批。"
        + "只读排查优先：df -h / systemctl status x / tail -n 100 日志。"
        + "要交互式会话请用 ConnectHost + SendTerminalCommand。")]
    public static async Task<string> RemoteHostExec(
        [Description("主机 IP 或设备名（先看 RemoteHostList）")] string host,
        [Description("要执行的命令，例如 df -h")] string command,
        [Description("超时秒数，默认 60，范围 5~1800")] int timeoutSec = 60)
    {
        if (_shell is null) return NotReady();
        if (string.IsNullOrWhiteSpace(command)) return "错误: command 不能为空。";

        if (LooksLikeRedactedPlaceholder(host)) return PlaceholderHint(host);

        // ── 策略闸门（2026-11-17）：永不允许 / 只读免重复审批 / 有副作用每次问 ──
        var target = _shell.Find(host);
        if (target is null)
            return $"错误: 找不到主机 [{host}]。先用 RemoteHostList 看有哪些可用主机。";

        int port = target.Port > 0 ? target.Port : 22;
        var (kind, reason) = RemoteCommandPolicy.Classify(command);

        if (kind == RemoteCommandClass.Prohibited)
        {
            return $"⛔ 拒绝执行（策略禁止，审批也不放行）：{reason}\n"
                 + $"主机: {target.User}@{target.Ip}:{port}\n命令: {command}\n"
                 + "这类命令请由用户在主机上手动执行；需要我做的话，改成只读的排查方式"
                 + "（例如先 `systemctl status`、`journalctl -n 100`，或只读地检查磁盘 `df -h`）。";
        }

        string grantKey = RemoteHostGrantStore.Key(target.User, target.Ip, port);
        bool needPrompt = kind == RemoteCommandClass.Write || !RemoteHostGrantStore.IsGranted(grantKey);

        if (needPrompt)
        {
            if (!AskApproval(kind, target, port, command, reason))
            {
                return $"已取消：用户没有批准这次远程执行。\n"
                     + $"主机: {target.User}@{target.Ip}:{port}\n命令: {command}\n"
                     + "不要换个写法反复重试；如需继续，请先向用户说明要做什么、为什么需要它。";
            }

            // 只读批准一次 ⇒ 本会话该主机的只读命令不再询问
            if (kind == RemoteCommandClass.ReadOnly) RemoteHostGrantStore.Grant(grantKey);
        }

        try
        {
            var r = await _shell.ExecuteAsync(host, command, timeoutSec).ConfigureAwait(false);

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"[远程执行] {r.User}@{r.Host}:{r.Port}  exit={r.ExitCode}  {r.ElapsedMs} ms");
            sb.AppendLine($"$ {r.Command}");
            sb.AppendLine();

            if (r.StdOut.Length > 0)
            {
                sb.AppendLine("--- stdout ---");
                sb.AppendLine(Clip(r.StdOut, MaxStdOut, out bool cutOut));
                if (cutOut) sb.AppendLine($"[stdout 已截断：{r.StdOut.Length} 字符。要看完整内容就重定向到文件再 tail]");
            }

            if (r.StdErr.Length > 0)
            {
                sb.AppendLine("--- stderr ---");
                sb.AppendLine(Clip(r.StdErr, MaxStdErr, out bool cutErr));
                if (cutErr) sb.AppendLine($"[stderr 已截断：{r.StdErr.Length} 字符]");
            }

            if (r.StdOut.Length == 0 && r.StdErr.Length == 0)
                sb.AppendLine("（命令已执行，没有输出）");

            if (!r.Success)
                sb.AppendLine($"[注意] exit code = {r.ExitCode}：命令**失败**了，不要当成成功往下走。");

            // 命令与输出镜像进终端面板：用户看得见，模型拿到的是结构化结果
            Mirror(BuildMirrorText(r));

            return sb.ToString().TrimEnd();
        }
        catch (OperationCanceledException)
        {
            return "已取消（命令可能仍在远端运行，必要时用 RemoteHostExec 再查一次状态）。";
        }
        catch (Exception ex)
        {
            return $"错误: 远程执行失败 [{host}]：{ex.Message}\n"
                 + "常见原因：主机不可达 / 端口不是 22 / 免密公钥没加到远端 authorized_keys / "
                 + "用户名不对 / 命令要 tty。\n"
                 + "先用 RemoteHostList 核对主机与认证方式；免密登录请在主机配置里指定私钥，"
                 + "或把本机公钥追加到远端 ~/.ssh/authorized_keys。";
        }
    }

    [Description("在本地与远程主机之间传文件（SFTP）。direction=upload 传上去，download 拿下来；目标已存在会覆盖。每次调用都要审批。")]
    public static async Task<string> RemoteHostCopy(
        [Description("主机 IP 或设备名")] string host,
        [Description("upload 时是本地路径（绝对或工作区相对）；download 时是本地保存路径")] string localPath,
        [Description("upload 时是远程目标路径；download 时是远程源路径")] string remotePath,
        [Description("upload 或 download，默认 upload")] string direction = "upload")
    {
        if (_shell is null) return NotReady();

        if (LooksLikeRedactedPlaceholder(host)) return PlaceholderHint(host);

        // 传输必然写盘（目标可能被覆盖）：每次都问，fail-closed
        var target = _shell.Find(host);
        if (target is null)
            return $"错误: 找不到主机 [{host}]。先用 RemoteHostList 看有哪些可用主机。";

        if (!AskApproval(RemoteCommandClass.Write, target, target.Port > 0 ? target.Port : 22,
                $"# {direction}：{localPath}  ⇄  {remotePath}",
                "SFTP 传输会写入/覆盖目标文件"))
        {
            return "已取消：用户没有批准这次传输。";
        }

        try
        {
            bool upload = !string.Equals(direction, "download", StringComparison.OrdinalIgnoreCase);

            string msg = upload
                ? await _shell.UploadAsync(host, localPath, remotePath).ConfigureAwait(false)
                : await _shell.DownloadAsync(host, remotePath, localPath).ConfigureAwait(false);

            Mirror($"[sftp] {msg}");
            return msg;
        }
        catch (FileNotFoundException ex)
        {
            return $"错误: {ex.Message}";
        }
        catch (OperationCanceledException)
        {
            return "已取消。";
        }
        catch (Exception ex)
        {
            return $"错误: 传输失败 [{host}]：{ex.Message}\n"
                 + "常见原因：远端目录不存在或无写权限 / 主机不可达 / 路径含中文时远端编码不匹配。";
        }
    }

    /// <summary>
    /// 主机列表的人读格式。
    ///
    /// <para>★★★ 2026-11-17：**名称放第一位，IP 退到辅助位置**。
    /// 原因是外发脱敏（<c>PiiRedactor</c>）会把 IPv4 统一换成 <c>[IP_1]</c>，模型看到的
    /// 主机列表里 IP 是不可用的占位符 —— 它要是拿 <c>[IP_1]</c> 去调用，必然"找不到主机"。
    /// 主机名称（DeviceName）不在脱敏规则里，所以它是远程操作的**稳定标识**。</para>
    ///
    /// <para><b>不含密码</b>——这里是唯一可能"顺手把凭据打出来"的地方。</para>
    /// </summary>
    public static string FormatHostList(IEnumerable<HostTarget> hosts)
    {
        var list = hosts?.ToList() ?? [];
        if (list.Count == 0)
            return "还没有配置任何主机。请先在「主机管理」里添加（名称 / IP / 用户 / 私钥或密码 / 端口），之后这里就能远程执行。";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"可用主机 {list.Count} 台。**调用时请用「名称」**（IP 可能被脱敏成 [IP_1] 这类占位符，不能当参数用）：");
        sb.AppendLine();

        int unnamed = 0;

        foreach (var h in list)
        {
            int port = h.Port > 0 ? h.Port : 22;
            bool hasName = !string.IsNullOrWhiteSpace(h.DeviceName);
            if (!hasName) unnamed++;

            string name = hasName ? h.DeviceName.Trim() : $"（未命名，建议补一个名称）";
            string auth = SshAuthMethods.DescribeAuth(h);
            string trust = string.IsNullOrWhiteSpace(h.HostKeyFingerprint) ? "首次连接会记录并校验" : "已记录，会校验";

            sb.AppendLine($"- 名称：{name}");
            sb.AppendLine($"  连接：{h.User}@{h.Ip}:{port}   {h.Os}/{h.Type}   分组 {h.GroupId}");
            sb.AppendLine($"  认证：{auth}   主机密钥：{trust}");
        }

        sb.AppendLine();
        sb.AppendLine("调用示例：RemoteHostExec(host=\"<名称>\", command=\"df -h\")；传文件：RemoteHostCopy(host=\"<名称>\", ...)。");
        sb.AppendLine("交互式 / 需要 tty（top / 安装向导）才用 ConnectHost(\"<名称>\") + SendTerminalCommand。");

        if (unnamed > 0)
            sb.AppendLine($"⚠ 有 {unnamed} 台主机没有名称：IP 被脱敏后无法指认，请先在「主机管理」里补上名称。");

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 参数是不是外发脱敏后的占位符（<c>[IP_1]</c> / <c>[URL_1]</c> …）。
    ///
    /// <para>★★★ 2026-11-17：模型读到的工具结果经过 <c>PiiRedactor</c> 脱敏，IP 变占位符；
    /// 它照着占位符调工具时，如果只回"找不到主机"，它会以为名字写错，反复换写法——
    /// 必须直接点明"这是脱敏占位符，请用主机名称"。</para>
    /// </summary>
    public static bool LooksLikeRedactedPlaceholder(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        string t = host.Trim();
        return t.StartsWith('[') && t.Contains('_')
            || t.Contains("[IP_", StringComparison.OrdinalIgnoreCase)
            || t.Contains("[URL_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>占位符参数的标准拒绝话术（RemoteHostExec / RemoteHostCopy / ConnectHost 共用口径）。</summary>
    public static string PlaceholderHint(string host)
        => $"错误: [{host.Trim()}] 是脱敏后的占位符，不是真实地址（外发内容里的 IP 会被替换成 [IP_n]）。\n"
         + "请改用**主机名称**：先 RemoteHostList 看名称，再 RemoteHostExec(host=\"<名称>\", command=…)。\n"
         + "如果清单里名称是「未命名」，请让用户先在「主机管理」里补一个名称。";

    private static string NotReady()
        => "错误: 远程主机服务未初始化（宿主没提供主机配置）。请在「主机管理」里确认已添加主机。";

    private static string Clip(string text, int max, out bool cut)
    {
        cut = text.Length > max;
        return cut ? text[..max] + "\n…" : text;
    }
}
