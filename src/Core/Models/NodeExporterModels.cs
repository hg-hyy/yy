using Newtonsoft.Json;

namespace Core.Models;

/// <summary>
/// 主机连接配置
/// </summary>
public class HostConfig : BindableBase
{
    private string _id = Guid.NewGuid().ToString("N")[..8];
    public string Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }

    private string _name;
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    private string _host;
    public string Host
    {
        get => _host;
        set => SetProperty(ref _host, value);
    }

    private int _port = 9100;
    public int Port
    {
        get => _port;
        set => SetProperty(ref _port, value);
    }
    // Add to HostConfig class
    private bool _isMonitoring;
    [JsonIgnore]
    public bool IsMonitoring
    {
        get => _isMonitoring;
        set => SetProperty(ref _isMonitoring, value);
    }

    private string _osType = "Linux";
    public string OsType
    {
        get => _osType;
        set => SetProperty(ref _osType, value);
    }

    private string _description;
    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value);
    }

    private bool _isEnabled = true;
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    private int _scrapeIntervalSeconds = 15;
    public int ScrapeIntervalSeconds
    {
        get => _scrapeIntervalSeconds;
        set => SetProperty(ref _scrapeIntervalSeconds, value);
    }

    private HostConnectionStatus _connectionStatus = HostConnectionStatus.Unknown;
    [JsonIgnore]
    public HostConnectionStatus ConnectionStatus
    {
        get => _connectionStatus;
        set => SetProperty(ref _connectionStatus, value);
    }

    private DateTime? _lastScrapeTime;
    [JsonIgnore]

    public DateTime? LastScrapeTime
    {
        get => _lastScrapeTime;
        set => SetProperty(ref _lastScrapeTime, value);
    }

    public string Endpoint => $"http://{Host}:{Port}/metrics";
    public string DisplayName => string.IsNullOrEmpty(Name) ? Host : Name;

    // 监控模式（默认保持原有行为）
    private MonitorMode _monitorMode = MonitorMode.NodeExporter;
    public MonitorMode MonitorMode
    {
        get => _monitorMode;
        set => SetProperty(ref _monitorMode, value);
    }

    // Prometheus 服务地址（MonitorMode = Prometheus 时使用）
    private string _prometheusUrl = "http://localhost:9090";
    public string PrometheusUrl
    {
        get => _prometheusUrl;
        set => SetProperty(ref _prometheusUrl, value);
    }

    // Prometheus 中对应此主机的 instance 标签值，例如 "192.168.1.100:9100"
    private string _prometheusInstance = string.Empty;
    public string PrometheusInstance
    {
        get => _prometheusInstance;
        set => SetProperty(ref _prometheusInstance, value);
    }

    // 便利属性：根据模式返回显示用的连接信息
    public string ModeLabel => MonitorMode == MonitorMode.Prometheus ? "Prometheus" : "Node Exporter";
    public string ActiveEndpoint => MonitorMode == MonitorMode.Prometheus ? PrometheusUrl : Endpoint;
}

public enum HostConnectionStatus
{
    Unknown,
    Connected,
    Disconnected,
    Error,
    Scraping
}

/// <summary>
/// 主机指标快照
/// </summary>
public class HostMetricsSnapshot : BindableBase
{
    public string HostId { get; set; }
    public DateTime Timestamp { get; set; }

    // CPU
    private double _cpuUsagePercent;
    public double CpuUsagePercent
    {
        get => _cpuUsagePercent;
        set => SetProperty(ref _cpuUsagePercent, value);
    }

    private double _cpuUserPercent;
    public double CpuUserPercent
    {
        get => _cpuUserPercent;
        set => SetProperty(ref _cpuUserPercent, value);
    }

    private double _cpuSystemPercent;
    public double CpuSystemPercent
    {
        get => _cpuSystemPercent;
        set => SetProperty(ref _cpuSystemPercent, value);
    }

    private double _cpuIoWaitPercent;
    public double CpuIoWaitPercent
    {
        get => _cpuIoWaitPercent;
        set => SetProperty(ref _cpuIoWaitPercent, value);
    }

    private int _cpuCoreCount;
    public int CpuCoreCount
    {
        get => _cpuCoreCount;
        set => SetProperty(ref _cpuCoreCount, value);
    }

    private double _loadAverage1;
    public double LoadAverage1
    {
        get => _loadAverage1;
        set => SetProperty(ref _loadAverage1, value);
    }

    private double _loadAverage5;
    public double LoadAverage5
    {
        get => _loadAverage5;
        set => SetProperty(ref _loadAverage5, value);
    }

    private double _loadAverage15;
    public double LoadAverage15
    {
        get => _loadAverage15;
        set => SetProperty(ref _loadAverage15, value);
    }

    // Memory
    private long _memoryTotalBytes;
    public long MemoryTotalBytes
    {
        get => _memoryTotalBytes;
        set => SetProperty(ref _memoryTotalBytes, value);
    }

    private long _memoryAvailableBytes;
    public long MemoryAvailableBytes
    {
        get => _memoryAvailableBytes;
        set => SetProperty(ref _memoryAvailableBytes, value);
    }

    private long _memoryUsedBytes;
    public long MemoryUsedBytes
    {
        get => _memoryUsedBytes;
        set => SetProperty(ref _memoryUsedBytes, value);
    }

    private double _memoryUsagePercent;
    public double MemoryUsagePercent
    {
        get => _memoryUsagePercent;
        set => SetProperty(ref _memoryUsagePercent, value);
    }

    private long _swapTotalBytes;
    public long SwapTotalBytes
    {
        get => _swapTotalBytes;
        set => SetProperty(ref _swapTotalBytes, value);
    }

    private long _swapUsedBytes;
    public long SwapUsedBytes
    {
        get => _swapUsedBytes;
        set => SetProperty(ref _swapUsedBytes, value);
    }

    private double _swapUsagePercent;
    public double SwapUsagePercent
    {
        get => _swapUsagePercent;
        set => SetProperty(ref _swapUsagePercent, value);
    }

    // Disk
    private List<DiskMetrics> _disks = new();
    public List<DiskMetrics> Disks
    {
        get => _disks;
        set => SetProperty(ref _disks, value);
    }

    private double _diskReadBytesPerSec;
    public double DiskReadBytesPerSec
    {
        get => _diskReadBytesPerSec;
        set => SetProperty(ref _diskReadBytesPerSec, value);
    }

    private double _diskWriteBytesPerSec;
    public double DiskWriteBytesPerSec
    {
        get => _diskWriteBytesPerSec;
        set => SetProperty(ref _diskWriteBytesPerSec, value);
    }

    // Network
    private List<NetworkInterfaceMetrics> _networkInterfaces = new();
    public List<NetworkInterfaceMetrics> NetworkInterfaces
    {
        get => _networkInterfaces;
        set => SetProperty(ref _networkInterfaces, value);
    }

    private double _networkReceiveBytesPerSec;
    public double NetworkReceiveBytesPerSec
    {
        get => _networkReceiveBytesPerSec;
        set => SetProperty(ref _networkReceiveBytesPerSec, value);
    }

    private double _networkTransmitBytesPerSec;
    public double NetworkTransmitBytesPerSec
    {
        get => _networkTransmitBytesPerSec;
        set => SetProperty(ref _networkTransmitBytesPerSec, value);
    }

    // System Info
    private double _uptimeSeconds;
    public double UptimeSeconds
    {
        get => _uptimeSeconds;
        set => SetProperty(ref _uptimeSeconds, value);
    }

    public string UptimeDisplay
    {
        get
        {
            var ts = TimeSpan.FromSeconds(UptimeSeconds);
            return $"{(int)ts.TotalDays}天 {ts.Hours}时 {ts.Minutes}分";
        }
    }

    // 格式化显示
    public string MemoryTotalDisplay => FormatBytes(MemoryTotalBytes);
    public string MemoryUsedDisplay => FormatBytes(MemoryUsedBytes);
    public string MemoryAvailableDisplay => FormatBytes(MemoryAvailableBytes);
    public string NetworkReceiveDisplay => FormatBytesPerSec(NetworkReceiveBytesPerSec);
    public string NetworkTransmitDisplay => FormatBytesPerSec(NetworkTransmitBytesPerSec);
    public string DiskReadDisplay => FormatBytesPerSec(DiskReadBytesPerSec);
    public string DiskWriteDisplay => FormatBytesPerSec(DiskWriteBytesPerSec);

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    private static string FormatBytesPerSec(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{bytesPerSec:F0} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024:F1} KB/s";
        if (bytesPerSec < 1024.0 * 1024 * 1024) return $"{bytesPerSec / (1024 * 1024):F1} MB/s";
        return $"{bytesPerSec / (1024.0 * 1024 * 1024):F2} GB/s";
    }
}

/// <summary>
/// 磁盘指标
/// </summary>
public class DiskMetrics : BindableBase
{
    private string _device;
    public string Device
    {
        get => _device;
        set => SetProperty(ref _device, value);
    }

    private string _mountPoint;
    public string MountPoint
    {
        get => _mountPoint;
        set => SetProperty(ref _mountPoint, value);
    }

    private string _fsType;
    public string FsType
    {
        get => _fsType;
        set => SetProperty(ref _fsType, value);
    }

    private long _totalBytes;
    public long TotalBytes
    {
        get => _totalBytes;
        set => SetProperty(ref _totalBytes, value);
    }

    private long _usedBytes;
    public long UsedBytes
    {
        get => _usedBytes;
        set => SetProperty(ref _usedBytes, value);
    }

    private long _availableBytes;
    public long AvailableBytes
    {
        get => _availableBytes;
        set => SetProperty(ref _availableBytes, value);
    }

    private double _usagePercent;
    public double UsagePercent
    {
        get => _usagePercent;
        set => SetProperty(ref _usagePercent, value);
    }

    public string TotalDisplay => FormatBytes(TotalBytes);
    public string UsedDisplay => FormatBytes(UsedBytes);
    public string AvailableDisplay => FormatBytes(AvailableBytes);

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F0} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
    }
}

/// <summary>
/// 网络接口指标
/// </summary>
public class NetworkInterfaceMetrics : BindableBase
{
    private string _name;
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    private double _receiveBytesPerSec;
    public double ReceiveBytesPerSec
    {
        get => _receiveBytesPerSec;
        set => SetProperty(ref _receiveBytesPerSec, value);
    }

    private double _transmitBytesPerSec;
    public double TransmitBytesPerSec
    {
        get => _transmitBytesPerSec;
        set => SetProperty(ref _transmitBytesPerSec, value);
    }

    private long _receiveBytesTotal;
    public long ReceiveBytesTotal
    {
        get => _receiveBytesTotal;
        set => SetProperty(ref _receiveBytesTotal, value);
    }

    private long _transmitBytesTotal;
    public long TransmitBytesTotal
    {
        get => _transmitBytesTotal;
        set => SetProperty(ref _transmitBytesTotal, value);
    }

    private long _receivePacketsTotal;
    public long ReceivePacketsTotal
    {
        get => _receivePacketsTotal;
        set => SetProperty(ref _receivePacketsTotal, value);
    }

    private long _transmitPacketsTotal;
    public long TransmitPacketsTotal
    {
        get => _transmitPacketsTotal;
        set => SetProperty(ref _transmitPacketsTotal, value);
    }

    private long _receiveErrorsTotal;
    public long ReceiveErrorsTotal
    {
        get => _receiveErrorsTotal;
        set => SetProperty(ref _receiveErrorsTotal, value);
    }

    private long _transmitErrorsTotal;
    public long TransmitErrorsTotal
    {
        get => _transmitErrorsTotal;
        set => SetProperty(ref _transmitErrorsTotal, value);
    }

    public string ReceiveRateDisplay => FormatBytesPerSec(ReceiveBytesPerSec);
    public string TransmitRateDisplay => FormatBytesPerSec(TransmitBytesPerSec);
    public string ReceiveTotalDisplay => FormatBytes(ReceiveBytesTotal);
    public string TransmitTotalDisplay => FormatBytes(TransmitBytesTotal);

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    private static string FormatBytesPerSec(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{bytesPerSec:F0} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024:F1} KB/s";
        if (bytesPerSec < 1024.0 * 1024 * 1024) return $"{bytesPerSec / (1024 * 1024):F1} MB/s";
        return $"{bytesPerSec / (1024.0 * 1024 * 1024):F2} GB/s";
    }
}

/// <summary>
/// 指标时间序列数据点
/// </summary>
public class MetricDataPoint
{
    public DateTime Timestamp { get; set; }
    public double Value { get; set; }
}

/// <summary>
/// 主机历史指标数据
/// </summary>
public class HostMetricsHistory
{
    public string HostId { get; set; }
    public List<MetricDataPoint> CpuUsage { get; set; } = new();
    public List<MetricDataPoint> MemoryUsage { get; set; } = new();
    public List<MetricDataPoint> DiskUsage { get; set; } = new();
    public List<MetricDataPoint> NetworkReceive { get; set; } = new();
    public List<MetricDataPoint> NetworkTransmit { get; set; } = new();
    public List<MetricDataPoint> LoadAverage { get; set; } = new();
    public List<MetricDataPoint> DiskRead { get; set; } = new();
    public List<MetricDataPoint> DiskWrite { get; set; } = new();

    public int MaxDataPoints { get; set; } = 720; // 默认保留3小时(15秒间隔)

    // 采集线程写、UI/报告线程读，必须串行化
    private readonly object _gate = new();

    public void AddSnapshot(HostMetricsSnapshot snapshot)
    {
        var now = snapshot.Timestamp;

        lock (_gate)
        {
            CpuUsage.Add(new MetricDataPoint { Timestamp = now, Value = snapshot.CpuUsagePercent });
            MemoryUsage.Add(new MetricDataPoint { Timestamp = now, Value = snapshot.MemoryUsagePercent });
            NetworkReceive.Add(new MetricDataPoint { Timestamp = now, Value = snapshot.NetworkReceiveBytesPerSec });
            NetworkTransmit.Add(new MetricDataPoint { Timestamp = now, Value = snapshot.NetworkTransmitBytesPerSec });
            LoadAverage.Add(new MetricDataPoint { Timestamp = now, Value = snapshot.LoadAverage1 });
            DiskRead.Add(new MetricDataPoint { Timestamp = now, Value = snapshot.DiskReadBytesPerSec });
            DiskWrite.Add(new MetricDataPoint { Timestamp = now, Value = snapshot.DiskWriteBytesPerSec });

            if (snapshot.Disks.Count > 0)
                DiskUsage.Add(new MetricDataPoint { Timestamp = now, Value = snapshot.Disks.Max(d => d.UsagePercent) });

            TrimData();
        }
    }

    /// <summary>返回各指标列表的副本，供 UI/报告线程安全读取。</summary>
    public HostMetricsHistory Snapshot()
    {
        lock (_gate)
        {
            return new HostMetricsHistory
            {
                HostId = HostId,
                MaxDataPoints = MaxDataPoints,
                CpuUsage = CpuUsage.ToList(),
                MemoryUsage = MemoryUsage.ToList(),
                DiskUsage = DiskUsage.ToList(),
                NetworkReceive = NetworkReceive.ToList(),
                NetworkTransmit = NetworkTransmit.ToList(),
                LoadAverage = LoadAverage.ToList(),
                DiskRead = DiskRead.ToList(),
                DiskWrite = DiskWrite.ToList()
            };
        }
    }

    private void TrimData()
    {
        TrimList(CpuUsage);
        TrimList(MemoryUsage);
        TrimList(DiskUsage);
        TrimList(NetworkReceive);
        TrimList(NetworkTransmit);
        TrimList(LoadAverage);
        TrimList(DiskRead);
        TrimList(DiskWrite);
    }

    private void TrimList(List<MetricDataPoint> list)
    {
        while (list.Count > MaxDataPoints)
            list.RemoveAt(0);
    }
}

/// <summary>
/// 稳定性报告
/// </summary>
public class StabilityReport : BindableBase
{
    public string HostId { get; set; }
    public string HostName { get; set; }
    public string OsType { get; set; }
    public DateTime ReportStartTime { get; set; }
    public DateTime ReportEndTime { get; set; }
    public TimeSpan ReportDuration => ReportEndTime - ReportStartTime;

    // CPU 统计
    public double CpuAvgPercent { get; set; }
    public double CpuMaxPercent { get; set; }
    public double CpuMinPercent { get; set; }
    public double CpuP95Percent { get; set; }
    public double CpuP99Percent { get; set; }
    public int CpuHighUsageCount { get; set; } // >80%次数
    public TimeSpan CpuHighUsageDuration { get; set; }

    // Memory 统计
    public double MemoryAvgPercent { get; set; }
    public double MemoryMaxPercent { get; set; }
    public double MemoryMinPercent { get; set; }
    public double MemoryP95Percent { get; set; }
    public int MemoryHighUsageCount { get; set; } // >85%次数

    // Disk 统计
    public double DiskMaxUsagePercent { get; set; }
    public double DiskAvgReadBytesPerSec { get; set; }
    public double DiskAvgWriteBytesPerSec { get; set; }
    public double DiskMaxReadBytesPerSec { get; set; }
    public double DiskMaxWriteBytesPerSec { get; set; }
    public List<DiskSpaceReport> DiskSpaceReports { get; set; } = new();

    // Network 统计
    public double NetworkAvgReceiveBytesPerSec { get; set; }
    public double NetworkAvgTransmitBytesPerSec { get; set; }
    public double NetworkMaxReceiveBytesPerSec { get; set; }
    public double NetworkMaxTransmitBytesPerSec { get; set; }
    public long NetworkTotalReceiveBytes { get; set; }
    public long NetworkTotalTransmitBytes { get; set; }
    public long NetworkMaxReceiveBytes
    {
        get;
        set;
    }

    // 稳定性评分
    public double StabilityScore { get; set; } // 0-100
    public string StabilityLevel { get; set; } // 优秀/良好/一般/较差/危险
    public List<StabilityIssue> Issues { get; set; } = new();
    public List<string> Recommendations { get; set; } = new();

    // 可用性
    public int TotalScrapeCount { get; set; }
    public int SuccessfulScrapeCount { get; set; }
    public double AvailabilityPercent => TotalScrapeCount > 0
        ? (double)SuccessfulScrapeCount / TotalScrapeCount * 100
        : 0;
}

/// <summary>
/// 磁盘空间报告
/// </summary>
public class DiskSpaceReport
{
    public string Device { get; set; }
    public string MountPoint { get; set; }
    public long TotalBytes { get; set; }
    public long UsedBytes { get; set; }
    public double UsagePercent { get; set; }
    public string RiskLevel { get; set; } // 正常/警告/危险
}

/// <summary>
/// 稳定性问题
/// </summary>
public class StabilityIssue
{
    public string Category { get; set; } // CPU/Memory/Disk/Network
    public string Severity { get; set; } // 严重/警告/提示
    public string Description { get; set; }
    public DateTime? OccurredAt { get; set; }
    public int OccurrenceCount { get; set; }
}

/// <summary>
/// 告警规则
/// </summary>
public class AlertRule : BindableBase
{
    private string _name;
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    private string _metric; // cpu_usage, memory_usage, disk_usage, network_receive
    public string Metric
    {
        get => _metric;
        set => SetProperty(ref _metric, value);
    }

    private string _condition = ">";
    public string Condition
    {
        get => _condition;
        set => SetProperty(ref _condition, value);
    }

    private double _threshold;
    public double Threshold
    {
        get => _threshold;
        set => SetProperty(ref _threshold, value);
    }

    private int _durationSeconds = 60;
    public int DurationSeconds
    {
        get => _durationSeconds;
        set => SetProperty(ref _durationSeconds, value);
    }

    private bool _isEnabled = true;
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    private string _severity = "警告";
    public string Severity
    {
        get => _severity;
        set => SetProperty(ref _severity, value);
    }
}

/// <summary>
/// 告警事件
/// </summary>
public class AlertEvent : BindableBase
{
    public string HostId { get; set; }
    public string HostName { get; set; }
    public string RuleName { get; set; }
    public string Metric { get; set; }
    public double CurrentValue { get; set; }
    public double Threshold { get; set; }
    public string Severity { get; set; }
    public DateTime FiredAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public bool IsResolved => ResolvedAt.HasValue;
    public string Status => IsResolved ? "已恢复" : "告警中";
}



// ── 新增：监控模式枚举 ────────────────────────────────────────────────────
public enum MonitorMode
{
    /// <summary>直连 node_exporter / windows_exporter 的 /metrics 端点</summary>
    NodeExporter,

    /// <summary>通过 Prometheus HTTP API 查询（支持历史 range query）</summary>
    Prometheus
}


// ── 新增：Prometheus 历史查询结果数据点 ──────────────────────────────────
public class PrometheusRangeResult
{
    public string MetricName { get; set; }
    public string LegendLabel { get; set; }
    public List<DateTimePoint2> Points { get; set; } = new();
}

// 避免与 LiveChartsCore.Defaults.DateTimePoint 命名冲突
public class DateTimePoint2
{
    public DateTime DateTime { get; set; }
    public double Value { get; set; }
}

// ── 新增：Prometheus 实时告警（来自 /api/v1/alerts）────────────────────
public class PrometheusAlert
{
    public string Name { get; set; }
    public string State { get; set; }   // firing / pending
    public string Severity { get; set; }
    public string Summary { get; set; }
    public string Instance { get; set; }
    public DateTime ActiveAt { get; set; }
}

// ── 新增：历史查询请求参数 ────────────────────────────────────────────────
public class HistoryQueryRequest
{
    public string HostId { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public int StepSeconds { get; set; } = 60;

    // 要查询的指标集合（key = 显示名, value = PromQL 模板，{instance} 会被替换）
    public Dictionary<string, string> Queries { get; set; } = DefaultQueries;

    public static readonly Dictionary<string, string> DefaultQueries111 = new()
    {
        ["CPU 使用率"] = "100 - (avg by(instance)(irate(node_cpu_seconds_total{{instance='{instance}',mode='idle'}}[5m])) * 100)",
        ["内存使用率"] = "100 - (node_memory_MemAvailable_bytes{{instance='{instance}'}} / node_memory_MemTotal_bytes{{instance='{instance}'}} * 100)",
        ["磁盘读速率"] = "irate(node_disk_read_bytes_total{{instance='{instance}'}}[5m])",
        ["磁盘写速率"] = "irate(node_disk_written_bytes_total{{instance='{instance}'}}[5m])",
        ["网络接收速率"] = "sum(irate(node_network_receive_bytes_total{instance='{instance}',device!='lo'}[5m]))",
        ["网络发送速率"] = "sum(irate(node_network_transmit_bytes_total{instance='{instance}',device!='lo'}[5m]))",
    };


    public static readonly Dictionary<string, string> DefaultQueries = new()
    {
        // 1. CPU：增加聚合，修复大括号。确保返回的是 0-100 的单条曲线
        ["CPU 使用率"] = "100 - (avg(irate(node_cpu_seconds_total{instance='{instance}',mode='idle'}[5m])) * 100)",

        // 2. 内存：修正大括号，确保单条曲线
        ["内存使用率"] = "100 - (node_memory_MemAvailable_bytes{instance='{instance}'} / node_memory_MemTotal_bytes{instance='{instance}'} * 100)",

        // 3. 磁盘：必须增加 sum 聚合，因为 node_exporter 会按设备(device)拆分
        ["磁盘读速率"] = "sum(irate(node_disk_read_bytes_total{instance='{instance}'}[5m]))",
        ["磁盘写速率"] = "sum(irate(node_disk_written_bytes_total{instance='{instance}'}[5m]))",

        // 4. 网络：保持 sum 聚合
        ["网络接收速率"] = "sum(irate(node_network_receive_bytes_total{instance='{instance}',device!='lo'}[5m]))",
        ["网络发送速率"] = "sum(irate(node_network_transmit_bytes_total{instance='{instance}',device!='lo'}[5m]))",

        // 5. 磁盘使用率：报告评分需要，取所有分区中的最大值
        ["磁盘使用率"] = "max by(instance)(100 - (node_filesystem_avail_bytes{instance='{instance}',fstype!~'tmpfs|devtmpfs|squashfs',mountpoint!~'/snap.*|/sys.*|/proc.*|/run.*'} / node_filesystem_size_bytes{instance='{instance}',fstype!~'tmpfs|devtmpfs|squashfs',mountpoint!~'/snap.*|/sys.*|/proc.*|/run.*'} * 100))",
    };


    public static readonly Dictionary<string, string> WindowsQueries = new()
    {
        ["CPU 使用率"] = "100 - (avg by(instance)(irate(windows_cpu_time_total{instance='{instance}',mode='idle'}[5m])) * 100)",
        ["内存使用率"] = "100 - (windows_memory_available_bytes{instance='{instance}'} / windows_memory_physical_total_bytes{instance='{instance}'} * 100)",
        ["磁盘读速率"] = "sum by(instance)(irate(windows_logical_disk_read_bytes_total{instance='{instance}'}[5m]))",
        ["磁盘写速率"] = "sum by(instance)(irate(windows_logical_disk_write_bytes_total{instance='{instance}'}[5m]))",
        ["网络接收速率"] = "sum(irate(windows_net_bytes_received_total{instance='{instance}'}[5m]))",
        ["网络发送速率"] = "sum(irate(windows_net_bytes_sent_total{instance='{instance}'}[5m]))",

        // 磁盘使用率：取所有卷中的最大值
        ["磁盘使用率"] = "max by(instance)(100 - (windows_logical_disk_free_bytes{instance='{instance}'} / windows_logical_disk_size_bytes{instance='{instance}'} * 100))",
    };
}

// ── 新增：历史查询结果集 ──────────────────────────────────────────────────
public class HistoryQueryResult
{
    public string HostId { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public bool IsSuccess { get; set; }
    public string ErrorMessage { get; set; }

    // key = 指标显示名（与 HistoryQueryRequest.Queries 的 key 对应）
    public Dictionary<string, List<DateTimePoint2>> Series { get; set; } = new();
}