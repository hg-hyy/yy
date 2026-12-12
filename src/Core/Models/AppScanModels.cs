
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Core.Models;

// ── 扫描状态
public enum ScanStatus
{
    [Display(Name = "扫描中")]
    Running = 0,

    [Display(Name = "已完成")]
    Completed = 1,

    [Display(Name = "失败")]
    Failed = 2,

}

// ── 漏洞严重程度（ASE 使用数字 0-4，与 AWVS 一致）
public enum ScanSeverity
{
    Info = 0, Low = 1, Medium = 2, High = 3, Critical = 4
}

public class ScanTask : BindableBase
{
    private string _id;
    public string Id
    {
        get => _id;
        set => SetProperty(ref _id, value); // 必须确保使用 SetProperty
    }
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string ScanType { get; set; } = "Dynamic"; // Dynamic / Static
    public string ScanFilePath { get; set; }

    private ScanConfig _config;
    public ScanConfig Config
    {
        get => _config;
        set => SetProperty(ref _config, value);
    }


    private ScanStatus _status;
    public ScanStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                RaisePropertyChanged(nameof(StatusLabel));
                RaisePropertyChanged(nameof(StatusColor));
                RaisePropertyChanged(nameof(EndTimeText)); // 状态变了，时间显示也要变
            }
        }
    }

    private int _criticalCount;
    public int CriticalCount
    {
        get => _criticalCount;
        set
        {
            if (SetProperty(ref _criticalCount, value))
            {
                RaisePropertyChanged(nameof(TotalIssues));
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
                RaisePropertyChanged(nameof(TotalIssues));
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
                RaisePropertyChanged(nameof(TotalIssues));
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
                RaisePropertyChanged(nameof(TotalIssues));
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
                RaisePropertyChanged(nameof(TotalIssues));
                RaisePropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    private DateTime _startTime;
    public DateTime StartTime
    {
        get => _startTime;
        set => SetProperty(ref _startTime, value);
    }
    private DateTime _endTime;
    public DateTime EndTime
    {
        get => _endTime;
        set
        {
            if (SetProperty(ref _endTime, value))
                RaisePropertyChanged(nameof(EndTimeText));
        }
    }

    private bool _isResultProcessed;
    [JsonIgnore] // 不要持久化到Json，每次打开App重新同步是安全的，但运行中不能重复同步
    public bool IsResultProcessed
    {
        get => _isResultProcessed;
        set => SetProperty(ref _isResultProcessed, value);
    }
    public string EndTimeText => (EndTime == DateTime.MinValue || Status == ScanStatus.Running) ? "-" : EndTime.ToString("yyyy-MM-dd HH:mm");

    public DateTime LastRun { get; set; }

    public int TotalIssues => CriticalCount + HighCount + MediumCount + LowCount + InfoCount;

    public bool IsRunning => Status is ScanStatus.Running;

    public bool IsFinished => Status is ScanStatus.Completed or ScanStatus.Failed;

    public string StatusLabel => Status switch
    {
        ScanStatus.Running => "扫描中",
        ScanStatus.Completed => "已完成",
        ScanStatus.Failed => "失败",
        _ => "未知状态"
    };

    public string StatusColor => Status switch
    {
        ScanStatus.Running => "#6366F1",
        ScanStatus.Completed => "#10B981",
        ScanStatus.Failed => "#EF4444",
        _ => "#94A3B8"
    };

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

    public string DisplayLabel =>
        $"{Name}  {LastRun:MM-dd HH:mm}（{TotalIssues} 个问题）";

    public int IssueCount { get; set; }

    public int? ExitCode { get; set; }

    public string EndTimeDisplay => (EndTime == DateTime.MinValue || Status == ScanStatus.Running)
    ? "-"
    : EndTime.ToString("yyyy-MM-dd HH:mm");
}

// ── 漏洞（ScanIssue）
public class ScanIssue : BindableBase
{
    private string? _name;
    public string? Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    private DateTime _discoveredTime;
    public DateTime DiscoveredTime
    {
        get => _discoveredTime;
        set => SetProperty(ref _discoveredTime, value);
    }


    private string? _httpRequest;
    public string? HttpRequest
    {
        get => _httpRequest;
        set => SetProperty(ref _httpRequest, value);
    }

    private string? _httpResponse;
    public string? HttpResponse
    {
        get => _httpResponse;
        set => SetProperty(ref _httpResponse, value);
    }

    public string ThreatClass { get; set; } = "";

    public string TrafficSnippet { get; set; }
    public string FixRecommendation { get; set; }

    public string IssueType { get; set; } = "";
    public ScanSeverity Severity { get; set; }
    public string Url { get; set; } = "";
    public string Method { get; set; } = "";
    public string Description { get; set; } = "";
    public string Remediation { get; set; } = "";
    public string Request { get; set; } = "";
    public string Response { get; set; } = "";
    public string CweId { get; set; } = "";
    public string CveId { get; set; } = "";
    public double CvssScore { get; set; } = 0;
    public List<string> CveIds { get; set; } = new();
    public List<string> References { get; set; } = new();

    public string Status { get; set; } = "New"; // New / Open / InProgress / Fixed / Noise
    public string Classification { get; set; } = ""; // Definite / Suspect / ScanCoverage
    public DateTime? DateCreated { get; set; }

    public string SeverityLabel => Severity switch
    {
        ScanSeverity.Critical => "危急",
        ScanSeverity.High => "高危",
        ScanSeverity.Medium => "中危",
        ScanSeverity.Low => "低危",
        ScanSeverity.Info => "信息",
        _ => "无"
    };

    public string SeverityFg => Severity switch
    {
        ScanSeverity.Critical => "#A78BFA",
        ScanSeverity.High => "#FCA5A5",
        ScanSeverity.Medium => "#FDBA74",
        ScanSeverity.Low => "#FDE047",
        ScanSeverity.Info => "#94A3B8",
        _ => "#475569"
    };

    public string SeverityBg => Severity switch
    {
        ScanSeverity.Critical => "#2E1065",
        ScanSeverity.High => "#450A0A",
        ScanSeverity.Medium => "#431407",
        ScanSeverity.Low => "#422006",
        ScanSeverity.Info => "#1E293B",
        _ => "#0F172A"
    };

    public string SeverityBorder => Severity switch
    {
        ScanSeverity.Critical => "#7C3AED",
        ScanSeverity.High => "#EF4444",
        ScanSeverity.Medium => "#F97316",
        ScanSeverity.Low => "#EAB308",
        ScanSeverity.Info => "#475569",
        _ => "#334155"
    };

}

// ── 扫描报告
public class ScanReport : BindableBase
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string ScanFilePath { get; set; } = "";
    public string XmlFilePath { get; set; } = "";
    public string TestPolicy { get; set; } = "";
    public string JobName { get; set; } = "";
    public string TargetUrl { get; set; } = "";
    public DateTime ScanStart { get; set; }
    public DateTime ScanEnd { get; set; }
    public List<ScanIssue> ScanIssues { get; set; } = new();

    public TimeSpan Duration => ScanEnd > ScanStart ? ScanEnd - ScanStart : TimeSpan.Zero;

    public int CriticalCount => ScanIssues.Count(i => i.Severity == ScanSeverity.Critical);
    public int HighCount => ScanIssues.Count(i => i.Severity == ScanSeverity.High);
    public int MediumCount => ScanIssues.Count(i => i.Severity == ScanSeverity.Medium);
    public int LowCount => ScanIssues.Count(i => i.Severity == ScanSeverity.Low);
    public int InfoCount => ScanIssues.Count(i => i.Severity == ScanSeverity.Info);
    public int TotalCount => ScanIssues.Count;

    private string _format = "";
    public string Format { get => _format; set => SetProperty(ref _format, value); }

    private DateTime _createdTime;
    public DateTime CreatedTime { get => _createdTime; set => SetProperty(ref _createdTime, value); }

    private string _status = "";
    public string Status { get => _status; set => SetProperty(ref _status, value); }

    private string _filePath = "";
    public string FilePath { get => _filePath; set => SetProperty(ref _filePath, value); }

    public double MaxScore => ScanIssues.Any() ? ScanIssues.Max(i => i.CvssScore) : 0d;

    public string RiskLevel => ScanIssues.Any()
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
        $"{TargetUrl} - {ScanStart:MM-dd HH:mm} ({TotalCount} 个问题)";
}

// ── 扫描会话（跟踪正在运行的 AppScanCMD.exe 进程）
public class ScanSession
{
    public string Id { get; set; }
    public string Url { get; set; } = "";
    public System.Diagnostics.Process? Process { get; set; }
    public DateTime StartTime { get; set; } = DateTime.Now;
    public bool IsRunning => Process is { HasExited: false };

    public TimeSpan? Elapsed { get; set; }

    public int? ExitCode { get; set; } // <--- 必须有这个
    public bool hasScanFile { get; set; }
    public string ScanFilePath { get; set; }
}

// ── AppScanCMD 扫描配置
public class ScanConfig
{
    public string SessionId { get; set; }
    /// <summary>目标 URL（新建扫描时必填）</summary>
    public string StartingUrl { get; set; } = "";

    /// <summary>保存路径（.scan 文件）</summary>
    public string SavePath { get; set; } = "";

    /// <summary>测试策略名称，默认 Default</summary>
    public string TestPolicy { get; set; } = "Default";

    /// <summary>已有 .scan 文件路径（续扫时使用）</summary>
    public string? ExistingScanFile { get; set; }

    /// <summary>登录文件（.login），可选</summary>
    public string? LoginFilePath { get; set; }
    public string? Credentials { get; set; }

    /// <summary>扫描模板（.scant），可选</summary>
    public string? TemplateFilePath { get; set; }

    /// <summary>扫描完成后自动导出 XML</summary>
    public bool AutoExportXml { get; set; } = true;

    /// <summary>仅探索</summary>
    public bool ExploreOnly { get; set; }

    /// <summary>仅测试（需要已有 .scan）</summary>
    public bool TestOnly { get; set; }
    public bool UseLoginFile { get; set; }

    public bool Incremental { get; set; } // 添加此属性
    public bool AutoReport { get; set; } // 添加此属性

}

public class AppScanConfig
{
    public string McpServerUrl { get; set; } = "";

}

public class ReportTemplate
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public override string ToString() => Name;
}



// MCP data 层 DTO（对应服务端 Ok(data) 中 data 的结构）
public class McpConfigureData
{
    public bool Found { get; set; }
    public string? Path { get; set; }
    public string? Version { get; set; }
}

public class McpPoliciesData
{
    public string[]? Policies { get; set; }
}

public class McpTemplatesData
{
    public string[]? Templates { get; set; }
}

public class McpStartScanData
{
    public string SessionId { get; set; } = "";
    public string? TargetUrl { get; set; }
    public string? Status { get; set; }
    public string? ScanFilePath { get; set; }
    public string? XmlFilePath { get; set; }
    public string? LogFilePath { get; set; }
}

public class McpScanStatusData
{
    public string SessionId { get; set; }
    public string Status { get; set; }
    public string LastError { get; set; }
    public bool hasScanFile { get; set; }
    public long ElapsedSeconds { get; set; }
    public bool IsRunning { get; set; }
    public int? ExitCode { get; set; }
}

public class McpExportReportData
{
    public string? FilePath { get; set; }
    public double FileSizeKB { get; set; }
    public string? Format { get; set; }
    public string? Template { get; set; }
}

public class McpVulnSummaryData
{
    public string? Source { get; set; }
    public int TotalIssues { get; set; }
    public McpSeverityCountsData? SeverityCounts { get; set; }
    public List<McpTopRiskItem>? TopRisks { get; set; }
    public List<McpTopUrlItem>? TopAffectedUrls { get; set; }
}

public class McpSeverityCountsData
{
    public int Critical { get; set; }
    public int High { get; set; }
    public int Medium { get; set; }
    public int Low { get; set; }
    public int Info { get; set; }
}

public class McpTopRiskItem
{
    public string? Severity { get; set; }
    public string? TypeName { get; set; }
    public string? Method { get; set; }
    public string? Url { get; set; }
    public string? Cwe { get; set; }
}

public class McpTopUrlItem
{
    public string? Url { get; set; }
    public int Count { get; set; }
}

public class McpVulnDetailsData
{
    public string? Source { get; set; }
    public int TotalFiltered { get; set; }
    public int Offset { get; set; }
    public int Limit { get; set; }
    public int Returned { get; set; }
    public List<McpVulnIssueItem>? Issues { get; set; }
}

public class McpVulnIssueItem
{
    public string? Severity { get; set; }
    public string? TypeName { get; set; }

    public string? ThreatClass { get; set; }  // ← 新增
    public string? Url { get; set; }
    public string? Method { get; set; }
    public string? Cwe { get; set; }
    public string? Request { get; set; }
    public string? Response { get; set; }
    public string? Remediation { get; set; }
}

public class McpRemediationData
{
    public string? Source { get; set; }
    public int TotalTypes { get; set; }
    public List<McpRemediationItem>? Advice { get; set; }
}

public class McpRemediationItem
{
    public string? TypeName { get; set; }
    public string? MaxSeverity { get; set; }
    public int Occurrences { get; set; }
    public string? Remediation { get; set; }
}

public class PersistedJobRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public ScanStatus Status { get; set; }
    public int Progress { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public int IssueCount { get; set; }
    public int CriticalCount { get; set; }
    public string Url { get; set; } = "";
    public string ScanFilePath { get; set; } = "";
    public string ScanType { get; set; } = "";

    public ScanConfig Config { get; set; }
}

public class AppScanSessionInfo
{
    [JsonPropertyName("sessionId")]
    public string Id { get; set; } = "";

    [JsonPropertyName("targetUrl")]
    public string? TargetUrl { get; set; }

    [JsonPropertyName("status")]
    public ScanStatus Status { get; set; }

    [JsonPropertyName("startTime")]
    public DateTime StartTime { get; set; }

    [JsonPropertyName("elapsedSeconds")]
    public int ElapsedSeconds { get; set; }

    // 派生属性，不参与反序列化
    [JsonIgnore]
    public bool IsComplete => Status == ScanStatus.Completed || Status == ScanStatus.Failed;

    [JsonIgnore]
    public int Progress => IsComplete ? 100 : -1; // MCP 未返回进度，-1 表示未知

    // MCP 未返回以下字段，留空
    [JsonIgnore]
    public string? Name => null;

    [JsonIgnore]
    public string? ScanFilePath => null;
}

public class UploadFileResult
{
    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = "";

    [JsonPropertyName("serverPath")]
    public string ServerPath { get; set; } = "";

    [JsonPropertyName("sizeKB")]
    public double SizeKB { get; set; }

    [JsonPropertyName("directory")]
    public string Directory { get; set; } = "";
}

public class UploadFileResponse
{
    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = "";

    [JsonPropertyName("serverPath")]
    public string ServerPath { get; set; } = "";

    [JsonPropertyName("sizeKB")]
    public double SizeKB { get; set; }
}

