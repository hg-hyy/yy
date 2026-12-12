using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Core.Models;

/// <summary>
/// GVM 连接配置
/// </summary>
public class GvmConfig
{
    // ── Unix Socket（Host 为空时自动选用，Linux/macOS 本地部署）──────────
    /// <summary>
    /// Unix 域套接字路径，对应 GVM_SOCKET_PATH（默认 /run/gvmd/gvmd.sock）。
    /// Host 为空时使用此路径。
    /// </summary>
    public string SocketPath { get; set; } = "/run/gvmd/gvmd.sock";

    // ── TCP 连接（Host 非空时使用）────────────────────────────────────────
    /// <summary>GVM 主机名/IP，对应 GVM_HOST。为空则尝试 Unix Socket。</summary>
    public string Host { get; set; } = "";

    /// <summary>GVM TCP 端口，对应 GVM_PORT，默认 9390。</summary>
    public int Port { get; set; } = 9390;

    // ── TLS 选项（UseTls=true 时生效）────────────────────────────────────
    /// <summary>是否启用 TLS，对应 GVM_TLS。</summary>
    public bool UseTls { get; set; }

    /// <summary>
    /// GVM 自签名证书的 CA 文件路径（PEM 或 DER），对应 GVM_TLS_CAFILE。
    /// 为空时使用系统 CA bundle（默认，最安全）。
    /// </summary>
    public string TlsCaFile { get; set; } = "";

    /// <summary>
    /// 跳过 TLS 证书验证，对应 GVM_TLS_NO_VERIFY。
    /// 危险：可能受中间人攻击，需显式启用；建议改用 TlsCaFile。
    /// </summary>
    public bool TlsNoVerify { get; set; }

    // ── 认证 ────
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";

    // ── 接入方式（2026-11-19）─────────────────────────────────────────────
    /// <summary>
    /// 接入方式。默认 <see cref="GvmAccessMode.Auto"/> = **GSA(9392) 为主、GMP(9390) 备**。
    /// <para>为什么 GSA 优先：企业部署里 9390 往往只监听本机（要 socat 转发），
    /// 而 gsad 的 9392 本来就对浏览器开着、账号口令直接复用。</para>
    /// </summary>
    public GvmAccessMode AccessMode { get; set; } = GvmAccessMode.Auto;

    /// <summary>GSA(gsad) 的 HTTPS 端口，默认 9392（与 GMP 的 9390 不是同一个口）。</summary>
    public int GsaPort { get; set; } = 9392;

    // ── 服务端日志流（可选，2026-11-20）───────────────────────────────────
    /// <summary>
    /// 读 `ospd-openvas.log` 用的 SSH 账号。**留空 = 不启用服务端日志流**
    /// （页面只显示本次操作日志）。
    /// <para>为什么必须可选：以前硬编码 `root/root`，只有恰好口令也是 root 的机器才连得上，
    /// 其余静默失败 —— 日志区永远是空的，用户以为"没有日志"。</para>
    /// </summary>
    public string SshUser { get; set; } = "";

    /// <summary>SSH 口令（明文存本地配置，与 GVM 口令同级；能用免密私钥的环境建议不填）。</summary>
    public string SshPassword { get; set; } = "";

    /// <summary>服务端扫描日志路径，默认 ospd-openvas 的标准位置。</summary>
    public string SshLogPath { get; set; } = "/var/log/gvm/ospd-openvas.log";
}

/// <summary>GVM 接入方式（2026-11-19）。</summary>
public enum GvmAccessMode
{
    /// <summary>先试 GSA(9392)，失败再试 GMP 直连 —— 默认。</summary>
    Auto = 0,

    /// <summary>只用 GSA(gsad HTTP 网关)。</summary>
    Gsa = 1,

    /// <summary>只用 GMP 直连（9390 TCP/TLS 或 Unix socket）。</summary>
    Gmp = 2,
}

// ── 严重程度 
public enum GvmSeverity { None = 0, Log = 1, Low = 2, Medium = 3, High = 4, Critical = 5 }

// ── 任务状态 
public enum GvmTaskStatus
{
    New, Queued, Running, Done, Stopped, Failed, Interrupted, Unknown
}

// ── 扫描配置 
public class GvmScanConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Comment { get; set; } = "";

    public static class BuiltIn
    {
        public const string FullAndFast = "daba56c8-73ec-11df-a475-002264764cea";
        public const string FullAndFastUltimate = "698f691e-7489-11df-9d8c-002264764cea";
        public const string FullAndDeepUltimate = "708f25c4-7489-11df-8094-002264764cea";
        public const string HostDiscovery = "2d3f051c-55ba-11e3-bf43-406186ea4fc5";
        public const string SystemDiscovery = "bbca7412-a950-11e3-9109-406186ea4fc5";
    }
}

// ── 扫描器 ──
public class GvmScanner
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";   // "2" = OpenVAS, "1" = OSP
    public string Host { get; set; } = "";
    public int Port { get; set; }

    /// <summary>GVM 内置扫描器 ID（需运行时通过 get_scanners 确认）</summary>
    public static class BuiltIn
    {
        /// OpenVAS Default Scanner
        public const string OpenVas = "08b69003-5fc2-4037-a479-93b440211c73";
        /// CVE Scanner（离线）
        public const string CveScanner = "6acd0832-df90-11e4-b9d5-28d24461215b";
    }
}

// ── 端口列表 
public class GvmPortList
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int PortCount { get; set; }

    /// <summary>GVM 内置端口列表 ID</summary>
    public static class BuiltIn
    {
        /// All IANA assigned TCP (推荐默认)
        public const string AllIanaTcp = "33d0cd82-57c6-11e1-8ed1-406186ea4fc5";
        /// All IANA assigned TCP and UDP
        public const string AllIanaTcpUdp = "4a4717fe-57d2-11e1-9a26-406186ea4fc5";
        /// All TCP and Nmap top 100 UDP
        public const string AllTcpNmapUdp = "730ef368-57e2-11e1-a90f-406186ea4fc5";
    }
}

// ── 扫描目标 
public class GvmScanTarget
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Hosts { get; set; } = "";
    public string ExcludedHosts { get; set; } = "";
    /// <summary>关联的端口列表 ID，空时使用 AllIanaTcp 默认值</summary>
    public string PortListId { get; set; } = GvmPortList.BuiltIn.AllIanaTcp;
    public string Comment { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

// ── NVT 单条漏洞结果 
public class GvmNvtResult : INotifyPropertyChanged
{

    public string Id { get; set; } = "";
    public string Host { get; set; } = "";
    public string Hostname { get; set; } = "";
    public string Port { get; set; } = "";
    public string NvtOid { get; set; } = "";
    public string NvtName { get; set; } = "";
    public string NvtFamily { get; set; } = "";
    public GvmSeverity Severity { get; set; }
    public float SeverityScore { get; set; }
    public string CveIds { get; set; } = "";
    public string CvssVector { get; set; } = "";
    public string Description { get; set; } = "";
    public string Solution { get; set; } = "";
    public string SolutionType { get; set; } = "";
    public string Evidence { get; set; } = "";
    public int Qod { get; set; }
    public DateTime DetectedAt { get; set; } = DateTime.Now;
    public List<string> References { get; set; } = new();

    /// <summary>
    /// 扫描器（OpenVAS）在服务端把这条结果标成了"误报"（threat = Log + 人工标记）。
    /// <para>它仍然要显示在明细里，但**不能计入风险数量** —— 否则"修完误报后数字没变"，
    /// 人会以为没修好。</para>
    /// </summary>
    public bool IsFalsePositive { get; set; }


    private bool _isExpanded;

    public bool IsExpanded
    {
        get => _isExpanded;
        set { _isExpanded = value; OnPropertyChanged(); }
    }

    // ── 显示属性 ──────────────────────────────────────────────────────
    public string SeverityLabel => Severity switch
    {
        GvmSeverity.Critical => "危急",
        GvmSeverity.High => "高危",
        GvmSeverity.Medium => "中危",
        GvmSeverity.Low => "低危",
        GvmSeverity.Log => "日志",
        _ => "无"
    };

    public string SeverityFg => Severity switch
    {
        GvmSeverity.Critical => "#A78BFA",
        GvmSeverity.High => "#FCA5A5",
        GvmSeverity.Medium => "#FDBA74",
        GvmSeverity.Low => "#FDE047",
        GvmSeverity.Log => "#94A3B8",
        _ => "#475569"
    };

    public string SeverityBg => Severity switch
    {
        GvmSeverity.Critical => "#2E1065",
        GvmSeverity.High => "#450A0A",
        GvmSeverity.Medium => "#431407",
        GvmSeverity.Low => "#422006",
        GvmSeverity.Log => "#1E293B",
        _ => "#0F172A"
    };

    public string SeverityBorder => Severity switch
    {
        GvmSeverity.Critical => "#7C3AED",
        GvmSeverity.High => "#EF4444",
        GvmSeverity.Medium => "#F97316",
        GvmSeverity.Low => "#EAB308",
        GvmSeverity.Log => "#475569",
        _ => "#334155"
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? p = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}

// ── 扫描任务 
public class GvmScanTask : INotifyPropertyChanged
{
    private GvmTaskStatus _status;

    private int _progress;

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string TargetName { get; set; } = "";
    public string ScanConfigId { get; set; } = GvmScanConfig.BuiltIn.FullAndFast;
    public string ScanConfigName { get; set; } = "";
    public string ScannerId { get; set; } = GvmScanner.BuiltIn.OpenVas;
    public string ScannerName { get; set; } = "";
    public string ReportId { get; set; } = "";
    public string Comment { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    private List<string> _reportIds = new();
    public List<string> ReportIds
    {
        get => _reportIds;
        set
        {
            _reportIds = value ?? new();
            OnPropertyChanged();
            OnPropertyChanged(nameof(ReportCount));
        }
    }

    public int ReportCount { get; set; }

    /// <summary>
    /// 这个任务的**当前报告来自上一次运行**（2026-11-19）。
    /// <para>为什么需要：`start_task` 之后立刻 `get_tasks`，`last_report` 还挂着**上一轮**的
    /// 完成报告、`status` 也可能仍显示 done。于是"刚起扫"被读成"已完成 100%，报告是 X"，
    /// 人会拿着上个月的结果当这次结论。</para>
    /// </summary>
    public bool ReportIsFromPreviousRun { get; set; }

    private int _totalVulns = 0;
    public int TotalVulns
    {
        get => _totalVulns;
        set { _totalVulns = value; OnPropertyChanged(); }
    }

    // ✅ 补充这两个属性
    public bool IsActive => Status is GvmTaskStatus.Running
                                   or GvmTaskStatus.Queued;

    public bool IsFinished => Status is GvmTaskStatus.Done
                                     or GvmTaskStatus.Stopped
                                     or GvmTaskStatus.Failed
                                     or GvmTaskStatus.Interrupted;

    public GvmTaskStatus Status
    {
        get => _status;
        set
        {
            _status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusLabel));
            OnPropertyChanged(nameof(StatusColor));
            OnPropertyChanged(nameof(IsRunning));
        }
    }

    public int Progress
    {
        get => _progress;
        set { _progress = value; OnPropertyChanged(); }
    }

    public bool IsRunning => Status is GvmTaskStatus.Running or GvmTaskStatus.Queued;
    public bool HasReport => !string.IsNullOrEmpty(ReportId) && Status == GvmTaskStatus.Done;

    public string StatusLabel => Status switch
    {
        GvmTaskStatus.New => "新建",
        GvmTaskStatus.Queued => "排队中",
        GvmTaskStatus.Running => "扫描中",
        GvmTaskStatus.Done => "已完成",
        GvmTaskStatus.Stopped => "已停止",
        GvmTaskStatus.Failed => "失败",
        GvmTaskStatus.Interrupted => "已中断",
        _ => "未知"
    };

    public string StatusColor => Status switch
    {
        GvmTaskStatus.Running => "#6366F1",
        GvmTaskStatus.Done => "#10B981",
        GvmTaskStatus.Failed => "#EF4444",
        GvmTaskStatus.Stopped => "#F97316",
        _ => "#94A3B8"
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? p = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}

// ── 扫描报告 
public class GvmScanReport
{
    public string Id { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string TaskName { get; set; } = "";

    /// <summary>
    /// 扫描目标 ID。**漏洞台账的比对范围就是它** —— 按目标划，才不会出现
    /// "只扫了 A 机，把 B 机的漏洞标成已修复"。
    /// </summary>
    public string TargetId { get; set; } = "";
    public DateTime ScanStart { get; set; }
    public DateTime ScanEnd { get; set; }
    public List<GvmNvtResult> Results { get; set; } = new();
    public List<string> ScannedHosts { get; set; } = new();

    /// <summary>
    /// 服务端声明的结果总数（`&lt;result_count&gt;&lt;full&gt;`）。
    /// <para><b>为什么要它</b>：分页参数一旦不对，`get_reports` 只回前 10 条却**不报错** ——
    /// 报告会显示"1 个中危"，而实际有几百条。有了这个数就能自证：
    /// `Results.Count &lt; ExpectedResultCount` ⇒ 明确告警"结果不完整"。</para>
    /// </summary>
    public int ExpectedResultCount { get; set; }

    /// <summary>结果是否可能不完整（服务端说有 N 条，实际只解析到 M 条）。</summary>
    public bool ResultsMayBeIncomplete => ExpectedResultCount > 0 && Results.Count < ExpectedResultCount;

    /// <summary>
    /// 这次扫描用的 OpenVAS **漏洞库（NVT feed）日期**，如 `2026-07-21`。
    /// <para>为什么要留痕：报告里"其中 OpenVAS 漏洞库更新为 X"指的是**这次扫描当时**的库；
    /// 导出时再去现查一次，会把今天的库版本写到上个月的报告上。</para>
    /// </summary>
    public string FeedDate { get; set; } = "";

    /// <summary>
    /// 报告是否已经写完（有 `scan_end`）。
    /// <para><b>必须区分"未完成"与"0 个漏洞"</b>：扫描还在跑时 `get_reports` 会给出
    /// 一份没有 `scan_end`、results 为空的报告。若直接按 0 条处理，等于宣布"这台机器很干净" ——
    /// 那是比报错更危险的结论。</para>
    /// </summary>
    public bool IsCompleted => ScanEnd != default;

    public TimeSpan Duration => ScanEnd > ScanStart ? ScanEnd - ScanStart : TimeSpan.Zero;

    /// <summary>
    /// 本次报告里被**排除出风险统计**的条目（本地误报清单命中 + 扫描器自带标记）。
    /// <para>不删掉：报告要能回答"这条为什么没算"。删掉与保留的成本完全不同 ——
    /// 保留只是多一行，删掉会让下一个人重新查一遍同一个漏洞。</para>
    /// </summary>
    public List<GvmNvtResult> SuppressedResults { get; set; } = new();

    /// <summary>被排除的条目数（误报）。</summary>
    public int SuppressedCount => SuppressedResults.Count;

    /// <summary>被扫描器自己标记为"误报"的条目数（GMP filter 里的 f 级）。</summary>
    public int FalsePositiveCount => Results.Count(r => r.IsFalsePositive);

    public int CriticalCount => Results.Count(r => r.Severity == GvmSeverity.Critical);
    public int HighCount => Results.Count(r => r.Severity == GvmSeverity.High);
    public int MediumCount => Results.Count(r => r.Severity == GvmSeverity.Medium);
    public int LowCount => Results.Count(r => r.Severity == GvmSeverity.Low);
    public int LogCount => Results.Count(r => r.Severity == GvmSeverity.Log);
    public int TotalCount => Results.Count;
    public float MaxScore => Results.Any() ? Results.Max(r => r.SeverityScore) : 0f;

    public string RiskLevel => MaxScore switch
    {
        >= 9f => "危急",
        >= 7f => "高危",
        >= 4f => "中危",
        >= 0.1f => "低危",
        _ => "安全"
    };

    public string RiskColor => MaxScore switch
    {
        >= 9f => "#7C3AED",
        >= 7f => "#EF4444",
        >= 4f => "#F97316",
        >= 0.1f => "#EAB308",
        _ => "#10B981"
    };

    public string DisplayLabel =>
    $"{TaskName} - {ScanStart:MM-dd HH:mm} ({TotalCount} 个漏洞)";
}

/// <summary>
/// GVM 扫描任务导出格式
/// </summary>
public class GvmTaskExport
{
    public string Version { get; set; } = "1.0";
    public DateTime ExportedAt { get; set; } = DateTime.Now;
    public string ExportedBy { get; set; } = "TestStudio GVM";

    // ── 任务基本信息 ──────────────────────────────────────────
    public string TaskId { get; set; } = "";
    public string TaskName { get; set; } = "";
    public string TaskComment { get; set; } = "";

    // ── 目标配置 ──────────────────────────────────────────────
    public string TargetId { get; set; } = "";
    public string TargetName { get; set; } = "";
    public string TargetHosts { get; set; } = "";
    public string PortListId { get; set; } = GvmPortList.BuiltIn.AllIanaTcp;
    public string PortListName { get; set; } = "";

    // ── 扫描配置 ──────────────────────────────────────────────
    public string ScanConfigId { get; set; } = GvmScanConfig.BuiltIn.FullAndFast;
    public string ScanConfigName { get; set; } = "";

    // ── 扫描器 ────────────────────────────────────────────────
    public string ScannerId { get; set; } = GvmScanner.BuiltIn.OpenVas;
    public string ScannerName { get; set; } = "";

    // ── 最近报告（可选，仅作参考） ───────────────────────────
    public string LastReportId { get; set; } = "";
    public GvmTaskStatus LastStatus { get; set; } = GvmTaskStatus.New;
}