using System.ComponentModel.DataAnnotations;

namespace Core.Models;

// 筛选器项（用于 UI 绑定）
public record SeverityFilterItem(string Label, int? Value);
public record StatusFilterItem(string Label, string? Key);
public record ConfidenceFilterItem(string Label, string? Key);

/// <summary>
/// AWVS 连接配置
/// </summary>
public class AwvsConfig
{
    public string ApiUrl { get; set; } = "https://localhost:3443";

    public string ApiKey { get; set; } = "";

    /// <summary>
    /// 账号口令认证（2026-11-19 补）。很多 AWVS 部署不给 API Key，只给登录账号 ——
    /// 没有这两项时该环境完全用不了。
    /// <para>流程：`GET /app/login` 建会话 → `POST /graphql/` 的 `loginUser` 换 token，
    /// **密码先 sha256**，且必须带 `Origin`/`Referer`，否则 403。</para>
    /// <para>只存配置里（与 API Key 同级），不是 DPAPI；能用 API Key 就别填这个。</para>
    /// </summary>
    public string User { get; set; } = "";

    public string Password { get; set; } = "";

    public bool SkipCertVerify { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 30;
}

// ── 扫描速度
public enum AwvsScanSpeed
{
    Sequential,   // 顺序扫描（最慢，最不影响目标）
    Slow,         // 慢速
    Moderate,     // 中速（默认）
    Fast          // 快速（可能影响目标性能）
}

// ── 扫描状态 
public enum AwvsScanStatus
{
    Unknown=0,      // 初始值或未知状态

    [Display(Name = "排队中")]
    Scheduled,    // scheduled

    [Display(Name = "等待中")]
    Queued,       // queued

    [Display(Name = "启动中")]
    Starting,     // starting

    [Display(Name = "扫描中")]
    Processing,   // processing

    [Display(Name = "正在中止")]
    Aborting,     // aborting (文档中有，建议加上)

    [Display(Name = "已中止")]
    Aborted,      // aborted

    [Display(Name = "正在暂停")]
    Pausing,      // pausing (文档中有，建议加上)

    [Display(Name = "已暂停")]
    Paused,       // paused

    [Display(Name = "正在恢复")]
    Resuming,     // resuming (文档中有，建议加上)

    [Display(Name = "已完成")]
    Completed,    // completed

    [Display(Name = "失败")]
    Failed        // failed
}

// ── 漏洞严重程度 
public enum AwvsSeverity
{
    Info = 0, Low = 1, Medium = 2, High = 3, Critical = 4
}

// ── 扫描类型（Profile）
public class AwvsScanProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>
    /// AWVS 内置扫描配置 ID（固定值，所有 AWVS 实例通用）
    /// </summary>
    public static class BuiltIn
    {
        public const string FullScan = "11111111-1111-1111-1111-111111111111";
        public const string HighRiskVulns = "11111111-1111-1111-1111-111111111112";
        public const string XssVulns = "11111111-1111-1111-1111-111111111116";
        public const string SqlInjection = "11111111-1111-1111-1111-111111111113";
        public const string WeakPasswords = "11111111-1111-1111-1111-111111111115";
        public const string CrawlOnly = "11111111-1111-1111-1111-111111111117";
        public const string MalwareDetection = "11111111-1111-1111-1111-111111111120";
        public const string NetworkScan = "11111111-1111-1111-1111-111111111114";
    }

    public override string ToString() => Name;
}

// ── 扫描目标 ──────────────────────────────────────────────────────────
public class AwvsTarget
{
    public string Id { get; set; } = "";
    public string Address { get; set; } = "";
    public string Description { get; set; } = "";
    public int CriticalCount { get; set; }
    public int HighCount { get; set; }
    public int MediumCount { get; set; }
    public int LowCount { get; set; }
    public int InfoCount { get; set; }
    public DateTime? LastScanDate { get; set; }
    public string LastScanId { get; set; } = "";

    // ── 认证配置（可选） ──────────────────────────────────────────
    public AwvsTargetAuth? Auth { get; set; }

    public string DisplayName => string.IsNullOrEmpty(Description)
        ? Address : $"{Description} ({Address})";
}

/// <summary>目标认证信息（登录扫描）</summary>
public class AwvsTargetAuth
{
    public string Kind { get; set; } = "automatic";  // automatic / custom
    public string LoginUrl { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}


public class AwvsSeverityCounts
{
    public int Critical { get; set; }
    public int High { get; set; }
    public int Medium { get; set; }
    public int Low { get; set; }
    public int Info { get; set; }

    public int Total => Critical + High + Medium + Low + Info;
}


// ── 扫描任务
public class AwvsScanTask : BindableBase
{
    public string ScanId { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string TargetAddress { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public string ScheduleId { get; set; } = "";
    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public string CurrentSessionId { get; set; } = "";


    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
    public AwvsSeverityCounts SeverityCounts { get; set; } = new();

    private string _scanSpeed = "moderate";
    public string ScanSpeed
    {
        get => _scanSpeed;
        set => SetProperty(ref _scanSpeed, value);
    }

    private AwvsScanStatus _status;
    public AwvsScanStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                RaisePropertyChanged(nameof(StatusLabel));
                RaisePropertyChanged(nameof(StatusColor));
                RaisePropertyChanged(nameof(IsRunning));
                RaisePropertyChanged(nameof(IsFinished));
            }
        }
    }



    public bool IsPaused => Status == AwvsScanStatus.Paused;  // 确认枚举中有 Paused
    public bool IsCompleted => Status == AwvsScanStatus.Completed;
    public bool IsAborted => Status == AwvsScanStatus.Aborted;

    private int _progress;
    public int Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    private int _criticalCount;
    public int CriticalCount
    {
        get => _criticalCount;
        set
        {
            if (SetProperty(ref _criticalCount, value))
            {
                RaisePropertyChanged(nameof(TotalVulns));
                RaisePropertyChanged(nameof(TotalVulnCount));
                RaisePropertyChanged(nameof(ThreatLevel));
                RaisePropertyChanged(nameof(SeverityLabel));
                RaisePropertyChanged(nameof(SeverityColor));
                RaisePropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    private int _highCount;
    public int HighCount
    {
        get => _highCount;
        set
        {
            if (SetProperty(ref _highCount, value))
            {
                RaisePropertyChanged(nameof(TotalVulns));
                RaisePropertyChanged(nameof(TotalVulnCount));
                RaisePropertyChanged(nameof(ThreatLevel));
                RaisePropertyChanged(nameof(SeverityLabel));
                RaisePropertyChanged(nameof(SeverityColor));
                RaisePropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    private int _mediumCount;
    public int MediumCount
    {
        get => _mediumCount;
        set
        {
            if (SetProperty(ref _mediumCount, value))
            {
                RaisePropertyChanged(nameof(TotalVulns));
                RaisePropertyChanged(nameof(TotalVulnCount));
                RaisePropertyChanged(nameof(ThreatLevel));
                RaisePropertyChanged(nameof(SeverityLabel));
                RaisePropertyChanged(nameof(SeverityColor));
                RaisePropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    private int _lowCount;
    public int LowCount
    {
        get => _lowCount;
        set
        {
            if (SetProperty(ref _lowCount, value))
            {
                RaisePropertyChanged(nameof(TotalVulns));
                RaisePropertyChanged(nameof(TotalVulnCount));
                RaisePropertyChanged(nameof(ThreatLevel));
                RaisePropertyChanged(nameof(SeverityLabel));
                RaisePropertyChanged(nameof(SeverityColor));
                RaisePropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    private int _infoCount;
    public int InfoCount
    {
        get => _infoCount;
        set
        {
            if (SetProperty(ref _infoCount, value))
            {
                RaisePropertyChanged(nameof(TotalVulns));
                RaisePropertyChanged(nameof(TotalVulnCount));
                RaisePropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    public int TotalVulns =>
        CriticalCount + HighCount + MediumCount + LowCount + InfoCount;

    /// <summary>
    /// 正在活跃执行（需要轮询进度）
    /// </summary>
    public bool IsRunning => Status is
        AwvsScanStatus.Scheduled or    // ★ 加上这个
        AwvsScanStatus.Queued or
        AwvsScanStatus.Starting or
        AwvsScanStatus.Processing or
        AwvsScanStatus.Paused or
        AwvsScanStatus.Pausing or
        AwvsScanStatus.Resuming or     // ★ 这个也加上
        AwvsScanStatus.Aborting;

    /// <summary>
    /// 终态（不会再变化）
    /// </summary>
    public bool IsFinished => Status is
        AwvsScanStatus.Completed or
        AwvsScanStatus.Aborted or
        AwvsScanStatus.Failed;

    // 2. 状态文字描述（区分动作中和动作完成）
    public string StatusLabel => Status switch
    {
        AwvsScanStatus.Scheduled => "已计划",
        AwvsScanStatus.Queued => "排队中",
        AwvsScanStatus.Starting => "启动中",
        AwvsScanStatus.Processing => "扫描中",
        AwvsScanStatus.Pausing => "暂停中...",
        AwvsScanStatus.Paused => "已暂停",
        AwvsScanStatus.Resuming => "恢复中...",
        AwvsScanStatus.Aborting => "中止中...", // 关键：此时引擎还在忙
        AwvsScanStatus.Aborted => "已中止",
        AwvsScanStatus.Completed => "已完成",
        AwvsScanStatus.Failed => "失败",
        _ => "未知状态"
    };


    // 3. 状态颜色（色彩语义化）
    public string StatusColor => Status switch
    {
        // 活跃状态：蓝色/靛蓝色
        AwvsScanStatus.Processing or AwvsScanStatus.Starting or AwvsScanStatus.Resuming
            => "#6366F1",

        // 完成状态：绿色
        AwvsScanStatus.Completed
            => "#10B981",

        // 错误状态：红色
        AwvsScanStatus.Failed
            => "#EF4444",

        // 中断/警告状态：橙色/黄色
        AwvsScanStatus.Paused or AwvsScanStatus.Pausing
            => "#F59E0B", // 琥珀色
        AwvsScanStatus.Aborted or AwvsScanStatus.Aborting
            => "#F97316", // 橙色

        // 等待状态：灰色
        _ => "#94A3B8"
    };



    public string TargetDescription => TargetAddress;
    public int TotalVulnCount => TotalVulns;

    public string DisplayLabel =>
        $"{TargetAddress}  {StartDate:MM-dd HH:mm}（{TotalVulns} 个漏洞）";

    public int ThreatLevel =>
        CriticalCount > 0 ? 4 :
        HighCount > 0 ? 3 :
        MediumCount > 0 ? 2 :
        LowCount > 0 ? 1 : 0;

    public string SeverityLabel => ThreatLevel switch
    {
        4 => "危急",
        3 => "高危",
        2 => "中危",
        1 => "低危",
        _ => "安全"
    };

    public string SeverityColor => ThreatLevel switch
    {
        4 => "#A78BFA",
        3 => "#F87171",
        2 => "#FB923C",
        1 => "#FACC15",
        _ => "#10B981"
    };
}


public class AwvsVulnerability:BindableBase
{

    public string CveId { get; set; }

    private bool _isExpanded;

    public string Id { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string ScanId { get; set; } = "";
    public string VulnName { get; set; } = "";

    public AwvsSeverity Severity { get; set; }

    public string AffectedUrl { get; set; } = "";
    public string Parameter { get; set; } = "";
    public string Method { get; set; } = "";
    public string Description { get; set; } = "";
    public string Impact { get; set; } = "";
    public string Recommendation { get; set; } = "";
    public string Request { get; set; } = "";
    public string Response { get; set; } = "";
    public string CweId { get; set; } = "";
    public double CvssScore { get; set; }
    public string CvssVector { get; set; } = "";
    public string Cvss4Score { get; set; } = "";
    public string Cvss4Vector { get; set; } = "";
    public string Cvss3Score { get; set; } = "";
    public string Cvss2Score { get; set; } = "";
    public string Details { get; set; } = "";
    public string Module { get; set; }= ""; // 存储报告该漏洞的脚本名称

    /// <summary>
    /// 漏洞最后一次被观测到的时间（2026-11-19 补）。
    /// <para>为什么必须存：`/vulnerabilities?q=target_id:` 返回的是**该目标的历史累积**，
    /// 不按时间截断就会把几个月前的旧结果算进本次报告 —— 指标会"凭空变多"。</para>
    /// </summary>
    public DateTime? LastSeen { get; set; }

    public List<string> CveIds { get; set; } = new();
    public List<string> References { get; set; } = new();

    public string Tags { get; set; } = "";
    public bool IsFalsePositive { get; set; }

    public DateTime DetectedAt { get; set; } = DateTime.Now;

    public string Status { get; set; } = "";
    public int Confidence { get; set; }
    public int CriticalityScore { get; set; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }


    public string ConfidenceLabel =>
        Tags switch
        {
            "certain" => "确定",
            "firm" => "较高",
            _ => "疑似"
        };

    public string StatusLabel =>
        IsFalsePositive
            ? "误报"
            : string.IsNullOrEmpty(Status)
                ? "未修复"
                : Status;

    public string CveDisplay =>
        CveIds.Any()
            ? string.Join(", ", CveIds)
            : "—";

    public string SeverityLabel => Severity switch
    {
        AwvsSeverity.Critical => "危急",
        AwvsSeverity.High => "高危",
        AwvsSeverity.Medium => "中危",
        AwvsSeverity.Low => "低危",
        AwvsSeverity.Info => "信息",
        _ => "无"
    };

    public string SeverityFg => Severity switch
    {
        AwvsSeverity.Critical => "#A78BFA",
        AwvsSeverity.High => "#FCA5A5",
        AwvsSeverity.Medium => "#FDBA74",
        AwvsSeverity.Low => "#FDE047",
        AwvsSeverity.Info => "#94A3B8",
        _ => "#475569"
    };

    public string SeverityBg => Severity switch
    {
        AwvsSeverity.Critical => "#2E1065",
        AwvsSeverity.High => "#450A0A",
        AwvsSeverity.Medium => "#431407",
        AwvsSeverity.Low => "#422006",
        AwvsSeverity.Info => "#1E293B",
        _ => "#0F172A"
    };

    public string SeverityBorder => Severity switch
    {
        AwvsSeverity.Critical => "#7C3AED",
        AwvsSeverity.High => "#EF4444",
        AwvsSeverity.Medium => "#F97316",
        AwvsSeverity.Low => "#EAB308",
        AwvsSeverity.Info => "#475569",
        _ => "#334155"
    };
}

// ── 扫描报告
public class AwvsScanReport
{
    public string ScanId { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string TargetAddress { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public DateTime ScanStart { get; set; }
    public DateTime ScanEnd { get; set; }
    public List<AwvsVulnerability> Vulnerabilities { get; set; } = new();

    public TimeSpan Duration => ScanEnd > ScanStart ? ScanEnd - ScanStart : TimeSpan.Zero;

    public int CriticalCount => Vulnerabilities.Count(v => v.Severity == AwvsSeverity.Critical);
    public int HighCount => Vulnerabilities.Count(v => v.Severity == AwvsSeverity.High);
    public int MediumCount => Vulnerabilities.Count(v => v.Severity == AwvsSeverity.Medium);
    public int LowCount => Vulnerabilities.Count(v => v.Severity == AwvsSeverity.Low);
    public int InfoCount => Vulnerabilities.Count(v => v.Severity == AwvsSeverity.Info);
    public int TotalCount => Vulnerabilities.Count;

    public string RiskLevel => Vulnerabilities.Any()
        ? (CriticalCount > 0 ? "危急"
            : HighCount > 0 ? "高危"
            : MediumCount > 0 ? "中危"
            : LowCount > 0 ? "低危"
            : "安全")
        : "安全";

    public string RiskColor => RiskLevel switch
    {
        "危急" => "#7C3AED",
        "高危" => "#EF4444",
        "中危" => "#F97316",
        "低危" => "#EAB308",
        _ => "#10B981"
    };

    public string DisplayLabel =>
        $"{TargetAddress} - {ScanStart:MM-dd HH:mm} ({TotalCount} 个漏洞)";
}

public class AwvsReportTemplate
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
}

public class AwvsTaskExport
{
    public string Version { get; set; } = "1.0";
    public DateTime ExportedAt { get; set; } = DateTime.Now;
    public string ExportedBy { get; set; } = "TestStudio AWVS";

    public string ScanId { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string TargetAddress { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public AwvsScanSpeed ScanSpeed { get; set; } = AwvsScanSpeed.Moderate;
    public AwvsTargetAuth? Auth { get; set; }
}


/// <summary>目标配置（扫描速度、凭据等）</summary>
public class AwvsTargetConfiguration
{
    public AwvsScanSpeed? ScanSpeed { get; set; }
    public string? LoginKind { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
}