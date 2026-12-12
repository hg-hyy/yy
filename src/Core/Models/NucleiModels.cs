using System.Collections.ObjectModel;

namespace Core.Models;

public class NucleiScanConfig : BindableBase
{
    private string _targets;
    private string _targetFile;
    private string _templatesPath;
    private string _templateId;
    private string _selectedSeverity = "全部";
    private string _selectedProtocol = "全部";
    private string _tags;
    private string _excludeTags;
    private string _author;

    private int _rateLimit = 150;
    private int _bulkSize = 25;
    private int _concurrency = 25;
    private int _timeout = 10;
    private int _retries = 1;

    private bool _headless;
    private bool _newTemplates;
    private bool _automaticScan;
    private bool _followRedirects = true;
    private bool _systemDnsResolver;
    private bool _verbose;
    private bool _silent;
    private bool _noColor = true;
    private bool _jsonOutput = true;

    private string _proxy;
    private string _headers;
    private string _interactshUrl;
    private string _customFlags;

    // 目标
    public string Targets
    {
        get => _targets;
        set => SetProperty(ref _targets, value);
    }

    public string TargetFile
    {
        get => _targetFile;
        set => SetProperty(ref _targetFile, value);
    }

    // 模板
    public string TemplatesPath
    {
        get => _templatesPath;
        set => SetProperty(ref _templatesPath, value);
    }

    public string TemplateId
    {
        get => _templateId;
        set => SetProperty(ref _templateId, value);
    }

    // 过滤
    public string SelectedSeverity
    {
        get => _selectedSeverity;
        set => SetProperty(ref _selectedSeverity, value);
    }

    public string SelectedProtocol
    {
        get => _selectedProtocol;
        set => SetProperty(ref _selectedProtocol, value);
    }

    public string Tags
    {
        get => _tags;
        set => SetProperty(ref _tags, value);
    }

    public string ExcludeTags
    {
        get => _excludeTags;
        set => SetProperty(ref _excludeTags, value);
    }

    public string Author
    {
        get => _author;
        set => SetProperty(ref _author, value);
    }

    // 性能
    public int RateLimit
    {
        get => _rateLimit;
        set => SetProperty(ref _rateLimit, value);
    }

    public int BulkSize
    {
        get => _bulkSize;
        set => SetProperty(ref _bulkSize, value);
    }

    public int Concurrency
    {
        get => _concurrency;
        set => SetProperty(ref _concurrency, value);
    }

    public int Timeout
    {
        get => _timeout;
        set => SetProperty(ref _timeout, value);
    }

    public int Retries
    {
        get => _retries;
        set => SetProperty(ref _retries, value);
    }

    // 选项
    public bool Headless
    {
        get => _headless;
        set => SetProperty(ref _headless, value);
    }

    public bool NewTemplates
    {
        get => _newTemplates;
        set => SetProperty(ref _newTemplates, value);
    }

    public bool AutomaticScan
    {
        get => _automaticScan;
        set => SetProperty(ref _automaticScan, value);
    }

    public bool FollowRedirects
    {
        get => _followRedirects;
        set => SetProperty(ref _followRedirects, value);
    }

    public bool SystemDnsResolver
    {
        get => _systemDnsResolver;
        set => SetProperty(ref _systemDnsResolver, value);
    }

    public bool Verbose
    {
        get => _verbose;
        set => SetProperty(ref _verbose, value);
    }

    public bool Silent
    {
        get => _silent;
        set => SetProperty(ref _silent, value);
    }

    public bool NoColor
    {
        get => _noColor;
        set => SetProperty(ref _noColor, value);
    }

    public bool JsonOutput
    {
        get => _jsonOutput;
        set => SetProperty(ref _jsonOutput, value);
    }

    // 网络
    public string Proxy
    {
        get => _proxy;
        set => SetProperty(ref _proxy, value);
    }

    public string Headers
    {
        get => _headers;
        set => SetProperty(ref _headers, value);
    }

    public string InteractshUrl
    {
        get => _interactshUrl;
        set => SetProperty(ref _interactshUrl, value);
    }

    // 自定义
    public string CustomFlags
    {
        get => _customFlags;
        set => SetProperty(ref _customFlags, value);
    }
}

public class NucleiVulnerability : BindableBase
{
    public string TemplateId { get; set; }
    public string TemplateName { get; set; }
    public string Severity { get; set; }
    public string Type { get; set; }
    public string Host { get; set; }
    public string MatchedUrl { get; set; }
    public string Ip { get; set; }
    public int Port { get; set; }
    public string Scheme { get; set; }
    public string MatcherName { get; set; }
    public string CurlCommand { get; set; }
    public string ExtractedResults { get; set; }
    public string Author { get; set; }
    public string Description { get; set; }
    public string Reference { get; set; }
    public string CveId { get; set; }
    public string CweId { get; set; }
    public double CvssScore { get; set; }
    public string CvssMetrics { get; set; }
    public DateTime Timestamp { get; set; }
    public ObservableCollection<string> Tags { get; set; }

    /// <summary>
    /// 显示名称
    /// </summary>
    public string DisplayName => !string.IsNullOrEmpty(TemplateName) ? TemplateName : TemplateId;

    /// <summary>
    /// 标签显示文本
    /// </summary>
    public string TagsDisplay => Tags != null ? string.Join(", ", Tags) : "";

    /// <summary>
    /// 严重性权重（用于排序）
    /// </summary>
    public int SeverityWeight
    {
        get
        {
            switch (Severity?.ToLower())
            {
                case "critical": return 5;
                case "high": return 4;
                case "medium": return 3;
                case "low": return 2;
                case "info": return 1;
                default: return 0;
            }
        }
    }

    /// <summary>
    /// 严重性颜色
    /// </summary>
    public string SeverityColor
    {
        get
        {
            switch (Severity?.ToLower())
            {
                case "critical": return "#F85149";
                case "high": return "#F0883E";
                case "medium": return "#D29922";
                case "low": return "#58A6FF";
                case "info": return "#8B949E";
                default: return "#C9D1D9";
            }
        }
    }
}




/// <summary>
/// Nuclei 扫描任务
/// </summary>
public class NucleiScanJob : BindableBase
{
    private string _id;
    private string _name;
    private string _target;
    private string _status;
    private string _commandLine;
    private DateTime _startTime;
    private DateTime? _endTime;
    private int _totalFindings;
    private int _criticalCount;
    private int _highCount;
    private int _mediumCount;
    private int _lowCount;
    private int _infoCount;
    private int _templatesLoaded;
    private int _templatesExecuted;
    private int _hostsScanned;
    private List<NucleiVulnerability> _vulnerabilities;

    public string Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string Target
    {
        get => _target;
        set => SetProperty(ref _target, value);
    }

    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    public string CommandLine
    {
        get => _commandLine;
        set => SetProperty(ref _commandLine, value);
    }

    public DateTime StartTime
    {
        get => _startTime;
        set => SetProperty(ref _startTime, value);
    }

    public DateTime? EndTime
    {
        get => _endTime;
        set
        {
            if (SetProperty(ref _endTime, value))
                RaisePropertyChanged(nameof(Duration));
        }
    }

    public int TotalFindings
    {
        get => _totalFindings;
        set => SetProperty(ref _totalFindings, value);
    }

    public int CriticalCount
    {
        get => _criticalCount;
        set => SetProperty(ref _criticalCount, value);
    }

    public int HighCount
    {
        get => _highCount;
        set => SetProperty(ref _highCount, value);
    }

    public int MediumCount
    {
        get => _mediumCount;
        set => SetProperty(ref _mediumCount, value);
    }

    public int LowCount
    {
        get => _lowCount;
        set => SetProperty(ref _lowCount, value);
    }

    public int InfoCount
    {
        get => _infoCount;
        set => SetProperty(ref _infoCount, value);
    }

    public int TemplatesLoaded
    {
        get => _templatesLoaded;
        set => SetProperty(ref _templatesLoaded, value);
    }

    public int TemplatesExecuted
    {
        get => _templatesExecuted;
        set => SetProperty(ref _templatesExecuted, value);
    }

    public int HostsScanned
    {
        get => _hostsScanned;
        set => SetProperty(ref _hostsScanned, value);
    }

    public List<NucleiVulnerability> Vulnerabilities
    {
        get => _vulnerabilities;
        set => SetProperty(ref _vulnerabilities, value);
    }

    /// <summary>
    /// 扫描耗时
    /// </summary>
    public string Duration
    {
        get
        {
            if (EndTime.HasValue)
                return (EndTime.Value - StartTime).ToString(@"hh\:mm\:ss");
            return "-";
        }
    }


    public string Summary => $"{TotalFindings} 发现 (C:{CriticalCount} H:{HighCount} M:{MediumCount} L:{LowCount})";

}

/// <summary>
/// Nuclei 模板信息
/// </summary>
public class NucleiTemplate : BindableBase
{
    private string _id;
    private string _name;
    private string _author;
    private string _severity;
    private string _description;
    private string _reference;
    private string _filePath;
    private ObservableCollection<string> _tags;

    public string Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string Author
    {
        get => _author;
        set => SetProperty(ref _author, value);
    }

    public string Severity
    {
        get => _severity;
        set => SetProperty(ref _severity, value);
    }

    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value);
    }

    public string Reference
    {
        get => _reference;
        set => SetProperty(ref _reference, value);
    }

    public string FilePath
    {
        get => _filePath;
        set => SetProperty(ref _filePath, value);
    }

    public ObservableCollection<string> Tags
    {
        get => _tags;
        set => SetProperty(ref _tags, value);
    }

    public string TagsDisplay => Tags != null ? string.Join(", ", Tags) : "";
}

/// <summary>
/// Nuclei 统计摘要
/// </summary>
public class NucleiScanSummary : BindableBase
{
    private int _totalTargets;
    private int _totalTemplates;
    private int _totalRequests;
    private int _totalFindings;
    private int _criticalCount;
    private int _highCount;
    private int _mediumCount;
    private int _lowCount;
    private int _infoCount;
    private double _requestsPerSecond;

    public int TotalTargets
    {
        get => _totalTargets;
        set => SetProperty(ref _totalTargets, value);
    }

    public int TotalTemplates
    {
        get => _totalTemplates;
        set => SetProperty(ref _totalTemplates, value);
    }

    public int TotalRequests
    {
        get => _totalRequests;
        set => SetProperty(ref _totalRequests, value);
    }

    public int TotalFindings
    {
        get => _totalFindings;
        set => SetProperty(ref _totalFindings, value);
    }

    public int CriticalCount
    {
        get => _criticalCount;
        set => SetProperty(ref _criticalCount, value);
    }

    public int HighCount
    {
        get => _highCount;
        set => SetProperty(ref _highCount, value);
    }

    public int MediumCount
    {
        get => _mediumCount;
        set => SetProperty(ref _mediumCount, value);
    }

    public int LowCount
    {
        get => _lowCount;
        set => SetProperty(ref _lowCount, value);
    }

    public int InfoCount
    {
        get => _infoCount;
        set => SetProperty(ref _infoCount, value);
    }

    public double RequestsPerSecond
    {
        get => _requestsPerSecond;
        set => SetProperty(ref _requestsPerSecond, value);
    }
}

/// <summary>
/// Nuclei 进度事件参数
/// </summary>
public class NucleiProgressEventArgs : EventArgs
{
    public int Progress { get; set; }
    public int TemplatesExecuted { get; set; }
    public int TotalTemplates { get; set; }
    public int HostsScanned { get; set; }
    public int TotalHosts { get; set; }
    public string StatusText { get; set; }
    public int RequestsPerSecond { get; set; }
}

/// <summary>
/// Nuclei 输出事件参数
/// </summary>
public class NucleiOutputEventArgs : EventArgs
{
    public string Line { get; set; }
    public bool IsError { get; set; }
    public bool IsJson { get; set; }
}
