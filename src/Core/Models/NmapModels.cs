using System.Collections.ObjectModel;

namespace Core.Models;

/// <summary>
/// Nmap 扫描配置
/// </summary>
public class NmapScanConfig : BindableBase
{
    private string _target = string.Empty;
    private string _portRange = "1-1024";
    private string _scanType = "TCP SYN";
    private bool _serviceDetection = true;
    private bool _osDetection;
    private bool _scriptScan;
    private string _scriptCategory = "default";
    private string _timingTemplate = "T3";
    private int _maxRetries = 2;
    private int _hostTimeout = 300;
    private int _maxParallelism = 100;
    private bool _pingDiscovery = true;
    private bool _dnsResolution = true;
    private string _extraArguments = string.Empty;
    private string _nmapPath = "nmap";

    public string Target
    {
        get => _target;
        set => SetProperty(ref _target, value);
    }

    /// <summary>
    /// 端口范围，如 "1-1024", "80,443,8080", "-" 表示全部
    /// </summary>
    public string PortRange
    {
        get => _portRange;
        set => SetProperty(ref _portRange, value);
    }

    /// <summary>
    /// TCP SYN / TCP Connect / UDP / ACK / FIN / Xmas / Null
    /// </summary>
    public string ScanType
    {
        get => _scanType;
        set => SetProperty(ref _scanType, value);
    }

    public bool ServiceDetection
    {
        get => _serviceDetection;
        set => SetProperty(ref _serviceDetection, value);
    }

    public bool OsDetection
    {
        get => _osDetection;
        set => SetProperty(ref _osDetection, value);
    }

    public bool ScriptScan
    {
        get => _scriptScan;
        set => SetProperty(ref _scriptScan, value);
    }

    public string ScriptCategory
    {
        get => _scriptCategory;
        set => SetProperty(ref _scriptCategory, value);
    }

    /// <summary>
    /// T0-T5 时间模板
    /// </summary>
    public string TimingTemplate
    {
        get => _timingTemplate;
        set => SetProperty(ref _timingTemplate, value);
    }

    public int MaxRetries
    {
        get => _maxRetries;
        set => SetProperty(ref _maxRetries, value);
    }

    /// <summary>
    /// 主机超时（秒）
    /// </summary>
    public int HostTimeout
    {
        get => _hostTimeout;
        set => SetProperty(ref _hostTimeout, value);
    }

    public int MaxParallelism
    {
        get => _maxParallelism;
        set => SetProperty(ref _maxParallelism, value);
    }

    public bool PingDiscovery
    {
        get => _pingDiscovery;
        set => SetProperty(ref _pingDiscovery, value);
    }

    public bool DnsResolution
    {
        get => _dnsResolution;
        set => SetProperty(ref _dnsResolution, value);
    }

    public string ExtraArguments
    {
        get => _extraArguments;
        set => SetProperty(ref _extraArguments, value);
    }

    public string NmapPath
    {
        get => _nmapPath;
        set => SetProperty(ref _nmapPath, value);
    }
}

/// <summary>
/// 扫描发现的主机
/// </summary>
public class NmapHost : BindableBase
{
    private string _ipAddress;
    private string _hostname;
    private string _state;
    private string _osFamily;
    private string _osGeneration;
    private int _accuracy;
    private string _macAddress;
    private string _vendor;
    private double _latency;
    private int _openPortCount;
    private int _closedPortCount;
    private int _filteredPortCount;
    private ObservableCollection<NmapPort> _ports;

    public string IpAddress
    {
        get => _ipAddress;
        set => SetProperty(ref _ipAddress, value);
    }

    public string Hostname
    {
        get => _hostname;
        set => SetProperty(ref _hostname, value);
    }

    /// <summary>
    /// up / down
    /// </summary>
    public string State
    {
        get => _state;
        set => SetProperty(ref _state, value);
    }

    public string OsFamily
    {
        get => _osFamily;
        set => SetProperty(ref _osFamily, value);
    }

    public string OsGeneration
    {
        get => _osGeneration;
        set => SetProperty(ref _osGeneration, value);
    }

    public int Accuracy
    {
        get => _accuracy;
        set => SetProperty(ref _accuracy, value);
    }

    public string MacAddress
    {
        get => _macAddress;
        set => SetProperty(ref _macAddress, value);
    }

    public string Vendor
    {
        get => _vendor;
        set => SetProperty(ref _vendor, value);
    }

    /// <summary>
    /// 延迟（毫秒）
    /// </summary>
    public double Latency
    {
        get => _latency;
        set => SetProperty(ref _latency, value);
    }

    public int OpenPortCount
    {
        get => _openPortCount;
        set => SetProperty(ref _openPortCount, value);
    }

    public int ClosedPortCount
    {
        get => _closedPortCount;
        set => SetProperty(ref _closedPortCount, value);
    }

    public int FilteredPortCount
    {
        get => _filteredPortCount;
        set => SetProperty(ref _filteredPortCount, value);
    }

    public ObservableCollection<NmapPort> Ports
    {
        get => _ports ?? (_ports = new ObservableCollection<NmapPort>());
        set => SetProperty(ref _ports, value);
    }

    public string DisplayName => string.IsNullOrEmpty(Hostname) ? IpAddress : $"{Hostname} ({IpAddress})";
}



/// <summary>
/// 端口扫描结果
/// </summary>
public class NmapPort : BindableBase
{
    public string ServiceName { get; set; }
    public string ServiceVersion { get; set; }
    private int _portNumber;
    private string _protocol;
    private string _state;
    private string _service;
    private string _version;
    private string _product;
    private string _extraInfo;
    private string _cpe;
    private ObservableCollection<NmapScriptResult> _scriptResults;

    public int PortNumber
    {
        get => _portNumber;
        set => SetProperty(ref _portNumber, value);
    }

    /// <summary>
    /// tcp / udp
    /// </summary>
    public string Protocol
    {
        get => _protocol;
        set => SetProperty(ref _protocol, value);
    }

    /// <summary>
    /// open / closed / filtered / open|filtered
    /// </summary>
    public string State
    {
        get => _state;
        set => SetProperty(ref _state, value);
    }

    public string Service
    {
        get => _service;
        set => SetProperty(ref _service, value);
    }

    public string Version
    {
        get => _version;
        set => SetProperty(ref _version, value);
    }

    public string Product
    {
        get => _product;
        set => SetProperty(ref _product, value);
    }

    public string ExtraInfo
    {
        get => _extraInfo;
        set => SetProperty(ref _extraInfo, value);
    }

    public string Cpe
    {
        get => _cpe;
        set => SetProperty(ref _cpe, value);
    }

    public ObservableCollection<NmapScriptResult> ScriptResults
    {
        get => _scriptResults ?? (_scriptResults = new ObservableCollection<NmapScriptResult>());
        set => SetProperty(ref _scriptResults, value);
    }

    public bool IsOpen => State == "open";
    public bool IsFiltered => State == "filtered" || State == "open|filtered";

    public string PortDisplay => $"{PortNumber}/{Protocol}";
    public string ServiceDisplay => string.IsNullOrEmpty(Version) ? Service : $"{Service} {Version}";
}

/// <summary>
/// NSE 脚本执行结果
/// </summary>


/// <summary>
/// Nmap 扫描任务
/// </summary>
public class NmapScanJob : BindableBase
{
    private string _id;
    private string _name;
    private string _target;
    private string _status;
    private int _progress;
    private DateTime _startTime;
    private DateTime? _endTime;
    private string _scanType;
    private int _hostsUp;
    private int _hostsTotal;
    private int _openPorts;
    private string _commandLine;
    private ObservableCollection<NmapHost> _hosts;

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

    /// <summary>
    /// 就绪 / 进行中 / 已完成 / 已取消 / 错误
    /// </summary>
    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    public int Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    public DateTime StartTime
    {
        get => _startTime;
        set => SetProperty(ref _startTime, value);
    }

    public DateTime? EndTime
    {
        get => _endTime;
        set => SetProperty(ref _endTime, value);
    }

    public string ScanType
    {
        get => _scanType;
        set => SetProperty(ref _scanType, value);
    }

    public int HostsUp
    {
        get => _hostsUp;
        set => SetProperty(ref _hostsUp, value);
    }

    public int HostsTotal
    {
        get => _hostsTotal;
        set => SetProperty(ref _hostsTotal, value);
    }

    public int OpenPorts
    {
        get => _openPorts;
        set => SetProperty(ref _openPorts, value);
    }

    public string CommandLine
    {
        get => _commandLine;
        set => SetProperty(ref _commandLine, value);
    }

    public ObservableCollection<NmapHost> Hosts
    {
        get => _hosts ?? (_hosts = new ObservableCollection<NmapHost>());
        set => SetProperty(ref _hosts, value);
    }

    public string Duration
    {
        get
        {
            if (EndTime.HasValue)
                return (EndTime.Value - StartTime).ToString(@"hh\:mm\:ss");
            if (Status == "进行中")
                return (DateTime.Now - StartTime).ToString(@"hh\:mm\:ss");
            return "--:--:--";
        }
    }
}



public class NmapScriptResult
{
    public string ScriptId { get; set; }
    public string Output { get; set; }
    public bool IsVulnerable { get; set; }
    public string VulnName { get; set; }
    public string CveId { get; set; }
    public double CvssScore { get; set; }
    public string RiskLevel { get; set; }
    public int? Port { get; set; }
    public string Remediation { get; set; }
    public string Severity { get; set; }
}


/// <summary>
/// Nmap 扫描进度事件参数
/// </summary>
public class NmapProgressEventArgs : EventArgs
{
    public int Progress { get; set; }
    public string StatusText { get; set; }
    public string CurrentTarget { get; set; }
    public int HostsScanned { get; set; }
    public int HostsTotal { get; set; }
}

/// <summary>
/// Nmap 输出行事件参数
/// </summary>
public class NmapOutputEventArgs : EventArgs
{
    public string Line { get; set; }
    public bool IsError { get; set; }
}

