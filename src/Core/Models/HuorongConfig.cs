// ============================================================
// Models/HuorongConfig.cs
// ============================================================

using Core.Enums;

namespace Core.Models;

/// <summary>
/// 火绒安全配置
/// </summary>
public class HuorongConfig : BindableBase
{
    private string _installPath;
    private string _virusDbVersion;
    private string _engineVersion;
    private string _productVersion;
    private bool _realTimeProtection = true;
    private bool _networkProtection = true;
    private bool _downloadProtection = true;
    private bool _usbProtection;
    private bool _webProtection = true;
    private bool _autoUpdate = true;
    private string _scanMode = "快速扫描";
    private string _quarantinePath;
    private string _logPath;

    /// <summary>
    /// 火绒安装路径
    /// </summary>
    public string InstallPath
    {
        get => _installPath;
        set => SetProperty(ref _installPath, value);
    }

    /// <summary>
    /// 病毒库版本
    /// </summary>
    public string VirusDbVersion
    {
        get => _virusDbVersion;
        set => SetProperty(ref _virusDbVersion, value);
    }

    /// <summary>
    /// 引擎版本
    /// </summary>
    public string EngineVersion
    {
        get => _engineVersion;
        set => SetProperty(ref _engineVersion, value);
    }

    /// <summary>
    /// 产品版本
    /// </summary>
    public string ProductVersion
    {
        get => _productVersion;
        set => SetProperty(ref _productVersion, value);
    }

    /// <summary>
    /// 实时防护
    /// </summary>
    public bool RealTimeProtection
    {
        get => _realTimeProtection;
        set => SetProperty(ref _realTimeProtection, value);
    }

    /// <summary>
    /// 网络防护
    /// </summary>
    public bool NetworkProtection
    {
        get => _networkProtection;
        set => SetProperty(ref _networkProtection, value);
    }

    /// <summary>
    /// 下载防护
    /// </summary>
    public bool DownloadProtection
    {
        get => _downloadProtection;
        set => SetProperty(ref _downloadProtection, value);
    }

    /// <summary>
    /// U盘防护
    /// </summary>
    public bool UsbProtection
    {
        get => _usbProtection;
        set => SetProperty(ref _usbProtection, value);
    }

    /// <summary>
    /// 网页防护
    /// </summary>
    public bool WebProtection
    {
        get => _webProtection;
        set => SetProperty(ref _webProtection, value);
    }

    /// <summary>
    /// 自动更新
    /// </summary>
    public bool AutoUpdate
    {
        get => _autoUpdate;
        set => SetProperty(ref _autoUpdate, value);
    }

    /// <summary>
    /// 扫描模式
    /// </summary>
    public string ScanMode
    {
        get => _scanMode;
        set => SetProperty(ref _scanMode, value);
    }

    /// <summary>
    /// 隔离区路径
    /// </summary>
    public string QuarantinePath
    {
        get => _quarantinePath;
        set => SetProperty(ref _quarantinePath, value);
    }

    /// <summary>
    /// 日志路径
    /// </summary>
    public string LogPath
    {
        get => _logPath;
        set => SetProperty(ref _logPath, value);
    }
}

// ============================================================
// Models/HuorongScanTarget.cs
// ============================================================


/// <summary>
/// 火绒扫描目标
/// </summary>
public class HuorongScanTarget : BindableBase
{
    private string _path;
    private string _type = "文件夹";
    private bool _isSelected = true;

    /// <summary>
    /// 目标路径
    /// </summary>
    public string Path
    {
        get => _path;
        set => SetProperty(ref _path, value);
    }

    /// <summary>
    /// 目标类型（文件/文件夹/驱动器）
    /// </summary>
    public string Type
    {
        get => _type;
        set => SetProperty(ref _type, value);
    }

    /// <summary>
    /// 是否选中
    /// </summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}



// ============================================================
// Models/HuorongScanResult.cs
// ============================================================


/// <summary>
/// 火绒扫描结果
/// </summary>
public class HuorongScanResult : BindableBase
{
    private string _status = "等待中";

    /// <summary>
    /// 扫描ID
    /// </summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 8);

    /// <summary>
    /// 扫描模式
    /// </summary>
    public string ScanMode { get; set; }

    /// <summary>
    /// 扫描目标
    /// </summary>
    public string Target { get; set; }

    /// <summary>
    /// 开始时间
    /// </summary>
    public DateTime StartTime { get; set; }

    /// <summary>
    /// 结束时间
    /// </summary>
    public DateTime? EndTime { get; set; }

    /// <summary>
    /// 扫描状态
    /// </summary>
    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    /// <summary>
    /// 已扫描文件数
    /// </summary>
    public long ScannedFiles { get; set; }

    /// <summary>
    /// 威胁数量
    /// </summary>
    public int ThreatCount { get; set; }

    /// <summary>
    /// 已处理数量
    /// </summary>
    public int ProcessedCount { get; set; }

    /// <summary>
    /// 威胁列表
    /// </summary>
    public List<HuorongThreat> Threats { get; set; } = new List<HuorongThreat>();

    /// <summary>
    /// 持续时间
    /// </summary>
    public TimeSpan Duration => EndTime.HasValue ? EndTime.Value - StartTime : DateTime.Now - StartTime;

    /// <summary>
    /// 持续时间显示
    /// </summary>
    public string DurationDisplay => Duration.ToString(@"hh\:mm\:ss");

    /// <summary>
    /// 摘要
    /// </summary>
    public string Summary => $"扫描 {ScannedFiles} 个文件，发现 {ThreatCount} 个威胁";
}



// ============================================================
// Models/HuorongThreat.cs
// ============================================================


/// <summary>
/// 火绒威胁检测结果
/// </summary>
public class HuorongThreat : BindableBase
{

    public string DetectionMethod { get; set; }
    public string FileHash { get; set; }
    public DateTime DetectedAt { get; set; }
    public ThreatSeverity Severity { get; set; }

    private string _status = "已检测";
    private bool _isSelected;

    /// <summary>
    /// 威胁名称
    /// </summary>
    public string ThreatName { get; set; }

    /// <summary>
    /// 威胁类型（病毒/木马/蠕虫/广告/风险软件/黑客工具）
    /// </summary>
    public string ThreatType { get; set; }

    /// <summary>
    /// 风险等级（严重/高/中/低）
    /// </summary>
    public string RiskLevel { get; set; }

    /// <summary>
    /// 文件路径
    /// </summary>
    public string FilePath { get; set; }

    /// <summary>
    /// 文件名
    /// </summary>
    public string FileName { get; set; }

    /// <summary>
    /// 文件大小（字节）
    /// </summary>
    public long FileSize { get; set; }

    /// <summary>
    /// 文件 MD5
    /// </summary>
    public string FileMd5 { get; set; }

    /// <summary>
    /// 文件 SHA256
    /// </summary>
    public string FileSha256 { get; set; }

    /// <summary>
    /// 检测时间
    /// </summary>
    public DateTime DetectedTime { get; set; } = DateTime.Now;

    /// <summary>
    /// 处理状态（已检测/已隔离/已删除/已忽略/处理失败）
    /// </summary>
    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    /// <summary>
    /// 是否选中（用于批量操作）
    /// </summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>
    /// 进程名（如果是内存扫描发现）
    /// </summary>
    public string ProcessName { get; set; }

    /// <summary>
    /// 进程 PID
    /// </summary>
    public int ProcessId { get; set; }

    /// <summary>
    /// 签名信息
    /// </summary>
    public string SignatureInfo { get; set; }

    /// <summary>
    /// 文件大小显示
    /// </summary>
    public string FileSizeDisplay
    {
        get
        {
            if (FileSize < 1024) return $"{FileSize} B";
            if (FileSize < 1024 * 1024) return $"{FileSize / 1024.0:F1} KB";
            if (FileSize < 1024 * 1024 * 1024) return $"{FileSize / (1024.0 * 1024):F1} MB";
            return $"{FileSize / (1024.0 * 1024 * 1024):F2} GB";
        }
    }

    /// <summary>
    /// 风险等级颜色
    /// </summary>
    public string RiskLevelColor
    {
        get
        {
            switch (RiskLevel)
            {
                case "严重": return "#F85149";
                case "高": return "#F0883E";
                case "中": return "#D29922";
                case "低": return "#58A6FF";
                default: return "#8B949E";
            }
        }
    }

    /// <summary>
    /// 威胁类型图标
    /// </summary>
    public string ThreatTypeIcon
    {
        get
        {
            switch (ThreatType)
            {
                case "病毒": return "🦠";
                case "木马": return "🐴";
                case "蠕虫": return "🐛";
                case "广告": return "📢";
                case "风险软件": return "⚠️";
                case "黑客工具": return "🔓";
                case "勒索软件": return "🔒";
                default: return "❓";
            }
        }
    }
}


/// <summary>
/// 火绒隔离区项目
/// </summary>
public class HuorongQuarantineItem : BindableBase
{
    private bool _isSelected;

    /// <summary>
    /// 原始文件名
    /// </summary>
    public string OriginalFileName { get; set; }

    /// <summary>
    /// 原始路径
    /// </summary>
    public string OriginalPath { get; set; }

    /// <summary>
    /// 威胁名称
    /// </summary>
    public string ThreatName { get; set; }

    /// <summary>
    /// 隔离时间
    /// </summary>
    public DateTime QuarantineTime { get; set; }

    /// <summary>
    /// 文件大小
    /// </summary>
    public long FileSize { get; set; }

    /// <summary>
    /// 文件 MD5
    /// </summary>
    public string FileMd5 { get; set; }

    /// <summary>
    /// 是否选中
    /// </summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>
    /// 文件大小显示
    /// </summary>
    public string FileSizeDisplay
    {
        get
        {
            if (FileSize < 1024) return $"{FileSize} B";
            if (FileSize < 1024 * 1024) return $"{FileSize / 1024.0:F1} KB";
            return $"{FileSize / (1024.0 * 1024):F1} MB";
        }
    }
}


// ============================================================
// Models/HuorongFirewallRule.cs
// ============================================================


/// <summary>
/// 火绒防火墙规则
/// </summary>
public class HuorongFirewallRule : BindableBase
{
    private bool _isEnabled = true;

    /// <summary>
    /// 规则名称
    /// </summary>
    public string Name { get; set; }

    /// <summary>
    /// 程序路径
    /// </summary>
    public string ProgramPath { get; set; }

    /// <summary>
    /// 方向（入站/出站/双向）
    /// </summary>
    public string Direction { get; set; } = "双向";

    /// <summary>
    /// 动作（允许/阻止/询问）
    /// </summary>
    public string Action { get; set; } = "阻止";

    /// <summary>
    /// 协议（TCP/UDP/ICMP/全部）
    /// </summary>
    public string Protocol { get; set; } = "全部";

    /// <summary>
    /// 本地端口
    /// </summary>
    public string LocalPort { get; set; }

    /// <summary>
    /// 远程端口
    /// </summary>
    public string RemotePort { get; set; }

    /// <summary>
    /// 远程地址
    /// </summary>
    public string RemoteAddress { get; set; }

    /// <summary>
    /// 是否启用
    /// </summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    /// <summary>
    /// 描述
    /// </summary>
    public string Description { get; set; }

    /// <summary>
    /// 动作颜色
    /// </summary>
    public string ActionColor
    {
        get
        {
            switch (Action)
            {
                case "允许": return "#3FB950";
                case "阻止": return "#F85149";
                case "询问": return "#D29922";
                default: return "#8B949E";
            }
        }
    }
}



// ============================================================
// Models/HuorongNetworkEvent.cs
// ============================================================


/// <summary>
/// 火绒网络事件
/// </summary>
public class HuorongNetworkEvent : BindableBase
{
    /// <summary>
    /// 事件时间
    /// </summary>
    public DateTime Time { get; set; } = DateTime.Now;

    /// <summary>
    /// 程序名称
    /// </summary>
    public string ProcessName { get; set; }

    /// <summary>
    /// 程序路径
    /// </summary>
    public string ProcessPath { get; set; }

    /// <summary>
    /// PID
    /// </summary>
    public int ProcessId { get; set; }

    /// <summary>
    /// 方向
    /// </summary>
    public string Direction { get; set; }

    /// <summary>
    /// 协议
    /// </summary>
    public string Protocol { get; set; }

    /// <summary>
    /// 本地地址
    /// </summary>
    public string LocalAddress { get; set; }

    /// <summary>
    /// 本地端口
    /// </summary>
    public int LocalPort { get; set; }

    /// <summary>
    /// 远程地址
    /// </summary>
    public string RemoteAddress { get; set; }

    /// <summary>
    /// 远程端口
    /// </summary>
    public int RemotePort { get; set; }

    /// <summary>
    /// 动作结果
    /// </summary>
    public string Action { get; set; }

    /// <summary>
    /// 匹配规则
    /// </summary>
    public string MatchedRule { get; set; }

    /// <summary>
    /// 数据大小
    /// </summary>
    public long DataSize { get; set; }

    /// <summary>
    /// 连接显示
    /// </summary>
    public string ConnectionDisplay => $"{LocalAddress}:{LocalPort} → {RemoteAddress}:{RemotePort}";
}


// ============================================================
// Models/HuorongProtectionStatus.cs
// ============================================================

/// <summary>
/// 火绒防护状态
/// </summary>
public class HuorongProtectionStatus : BindableBase
{
    private bool _isRunning;
    private bool _realTimeProtectionActive;
    private bool _networkProtectionActive;
    private bool _webProtectionActive;
    private DateTime _lastUpdateTime;
    private string _overallStatus = "未知";

    /// <summary>
    /// 服务是否运行
    /// </summary>
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            SetProperty(ref _isRunning, value);
            RaisePropertyChanged(nameof(StatusColor));
            RaisePropertyChanged(nameof(StatusIcon));
        }
    }

    /// <summary>
    /// 实时防护是否激活
    /// </summary>
    public bool RealTimeProtectionActive
    {
        get => _realTimeProtectionActive;
        set => SetProperty(ref _realTimeProtectionActive, value);
    }

    /// <summary>
    /// 网络防护是否激活
    /// </summary>
    public bool NetworkProtectionActive
    {
        get => _networkProtectionActive;
        set => SetProperty(ref _networkProtectionActive, value);
    }

    /// <summary>
    /// 网页防护是否激活
    /// </summary>
    public bool WebProtectionActive
    {
        get => _webProtectionActive;
        set => SetProperty(ref _webProtectionActive, value);
    }

    /// <summary>
    /// 上次更新时间
    /// </summary>
    public DateTime LastUpdateTime
    {
        get => _lastUpdateTime;
        set => SetProperty(ref _lastUpdateTime, value);
    }

    /// <summary>
    /// 总体状态
    /// </summary>
    public string OverallStatus
    {
        get => _overallStatus;
        set => SetProperty(ref _overallStatus, value);
    }

    /// <summary>
    /// 状态颜色
    /// </summary>
    public string StatusColor => IsRunning ? "#3FB950" : "#F85149";

    /// <summary>
    /// 状态图标
    /// </summary>
    public string StatusIcon => IsRunning ? "🛡️" : "⚠️";
}

