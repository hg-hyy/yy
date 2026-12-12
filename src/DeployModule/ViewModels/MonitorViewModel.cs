
using Core.Interfaces;
using Prism.Navigation.Regions;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Measure;           // LegendPosition 枚举所在命名空间
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.Win32;
using SkiaSharp;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using Core.Models;
using Tools.Services;

namespace DeployModule.ViewModels;

public class MonitorViewModel : BindableBase, INavigationAware
{

    private const int MinScrapeIntervalSeconds = 5;
    private const int MaxHistoryChartPoints = 60;
    private const int MaxLogLines = 300;

    private readonly IHostMonitor _service;
    private readonly Dictionary<string, CancellationTokenSource> _hostCtsMap = new();
    private readonly Queue<string> _logLines = new();
    private readonly IStorageService _storageService;

    #region 曲线

    // 颜色常量 & 公共画笔
    private static readonly SKColor DarkTextColor = new(205, 214, 244);
    private static readonly SKColor DarkGridLineColor = new(49, 50, 68);
    private static readonly SKColor ChartBgColor = new(30, 30, 46);

    public SolidColorPaint TooltipBg { get; } = new(new SKColor(33, 33, 60, 220));
    public SolidColorPaint TooltipText { get; } = new(SKColors.White);
    public SolidColorPaint LabelsPaint { get; } = new(DarkTextColor);
    public SolidColorPaint SeparatorPaint { get; } = new(DarkGridLineColor) { StrokeThickness = 1 };

    public DrawMarginFrame ChartFrame { get; } = new()
    {
        Fill = new SolidColorPaint(ChartBgColor),
        Stroke = new SolidColorPaint(DarkGridLineColor, 1)
    };


    // 【修复 3】历史图图例画笔（白色文字，用于区分 CPU / MEM）
    public SolidColorPaint LegendTextPaint { get; } = new(DarkTextColor) { SKTypeface = SKTypeface.FromFamilyName("Microsoft YaHei") };
    public SolidColorPaint LegendBgPaint { get; } = new(new SKColor(30, 30, 46, 200));

    // 实时曲线（CPU / MEM）

    private readonly ObservableCollection<DateTimePoint> _cpuHistory = new();
    private readonly ObservableCollection<DateTimePoint> _memHistory = new();

    public ISeries[] CpuChartSeries { get; }
    public ISeries[] MemChartSeries { get; }
    public Axis[] CpuXAxes { get; }
    public Axis[] CpuYAxes { get; }
    public Axis[] MemXAxes { get; }
    public Axis[] MemYAxes { get; }


    // 历史图表数据集合（每个指标一个 ObservableCollection）
    private readonly ObservableCollection<DateTimePoint> _hCpu = new();
    private readonly ObservableCollection<DateTimePoint> _hMem = new();
    private readonly ObservableCollection<DateTimePoint> _hDiskR = new();
    private readonly ObservableCollection<DateTimePoint> _hDiskW = new();
    private readonly ObservableCollection<DateTimePoint> _hNetRx = new();
    private readonly ObservableCollection<DateTimePoint> _hNetTx = new();

    // CPU + 内存历史图（左图，百分比，共用 Y 轴 0-100）
    public ISeries[] HistCpuMemSeries { get; }
    public Axis[] HistCpuMemXAxes { get; }
    public Axis[] HistCpuMemYAxes { get; }

    // 【修复 3】历史图图例位置（绑定到 CartesianChart.LegendPosition）
    public LegendPosition HistLegendPosition { get; } = LegendPosition.Top;

    public object RealtimeChartSync { get; } = new object();

    // 磁盘 IO 历史图（中图，字节/秒）
    public ISeries[] HistDiskSeries { get; }
    public Axis[] HistDiskXAxes { get; }
    public Axis[] HistDiskYAxes { get; }

    // 网络 IO 历史图（右图，字节/秒）
    public ISeries[] HistNetSeries { get; }
    public Axis[] HistNetXAxes { get; }
    public Axis[] HistNetYAxes { get; }

    #endregion

    #region 主机列表

    private ObservableCollection<HostConfig> _discoveredHosts = new();
    public ObservableCollection<HostConfig> DiscoveredHosts { get => _discoveredHosts; set => SetProperty(ref _discoveredHosts, value); }

    private ObservableCollection<HostConfig> _hosts = new();
    public ObservableCollection<HostConfig> Hosts
    {
        get => _hosts;
        set => SetProperty(ref _hosts, value);
    }

    private HostConfig _selectedHost;
    public HostConfig SelectedHost
    {
        get => _selectedHost;
        set
        {
            if (SetProperty(ref _selectedHost, value))
            {
                RaisePropertyChanged(nameof(HasSelectedHost));
                RaisePropertyChanged(nameof(IsPrometheusMode));
                RaisePropertyChanged(nameof(IsNodeExporterMode));
                ApplySelectedHostData(value);
            }
        }
    }

    public bool HasSelectedHost => SelectedHost != null;
    public bool IsPrometheusMode => SelectedHost?.MonitorMode == MonitorMode.Prometheus;
    public bool IsNodeExporterMode => SelectedHost?.MonitorMode == MonitorMode.NodeExporter;

    #endregion

    #region 指标快照

    private HostMetricsSnapshot _currentMetrics;
    public HostMetricsSnapshot CurrentMetrics
    {
        get => _currentMetrics;
        set => SetProperty(ref _currentMetrics, value);
    }

    private ObservableCollection<DiskMetrics> _diskMetrics = new();
    public ObservableCollection<DiskMetrics> DiskMetrics
    {
        get => _diskMetrics;
        set => SetProperty(ref _diskMetrics, value);
    }

    private ObservableCollection<NetworkInterfaceMetrics> _networkMetrics = new();
    public ObservableCollection<NetworkInterfaceMetrics> NetworkMetrics
    {
        get => _networkMetrics;
        set => SetProperty(ref _networkMetrics, value);
    }

    #endregion

    #region 告警

    private ObservableCollection<AlertEvent> _alerts = new();
    public ObservableCollection<AlertEvent> Alerts
    {
        get => _alerts;
        set => SetProperty(ref _alerts, value);
    }

    private int _activeAlertCount;
    public int ActiveAlertCount
    {
        get => _activeAlertCount;
        set => SetProperty(ref _activeAlertCount, value);
    }

    private ObservableCollection<PrometheusAlert> _prometheusAlerts = new();
    public ObservableCollection<PrometheusAlert> PrometheusAlerts
    {
        get => _prometheusAlerts;
        set => SetProperty(ref _prometheusAlerts, value);
    }

    #endregion

    #region 报告

    private StabilityReport _currentReport;
    public StabilityReport CurrentReport
    {
        get => _currentReport;
        set => SetProperty(ref _currentReport, value);
    }

    #endregion

    #region 日志

    private string _outputLog = string.Empty;
    public string OutputLog
    {
        get => _outputLog;
        set => SetProperty(ref _outputLog, value);
    }

    #endregion

    #region 添加主机

    private string _newHostName = string.Empty;
    public string NewHostName { get => _newHostName; set => SetProperty(ref _newHostName, value); }

    private string _newHostAddress = "192.168.1.100";
    public string NewHostAddress { get => _newHostAddress; set => SetProperty(ref _newHostAddress, value); }

    private int _newHostPort = 9100;
    public int NewHostPort { get => _newHostPort; set => SetProperty(ref _newHostPort, value); }

    private string _newHostOsType = "Linux";
    public string NewHostOsType { get => _newHostOsType; set => SetProperty(ref _newHostOsType, value); }

    private int _newHostInterval = 15;
    public int NewHostInterval { get => _newHostInterval; set => SetProperty(ref _newHostInterval, value); }

    // v2 新增：添加主机时的模式选择
    private MonitorMode _newHostMode = MonitorMode.NodeExporter;
    public MonitorMode NewHostMode
    {
        get => _newHostMode;
        set
        {
            if (SetProperty(ref _newHostMode, value))
            {
                RaisePropertyChanged(nameof(IsAddingPrometheus));
                // Prometheus 默认端口改为 9090
                if (value == MonitorMode.Prometheus && NewHostPort == 9100)
                    NewHostPort = 9090;
                else if (value == MonitorMode.NodeExporter && NewHostPort == 9090)
                    NewHostPort = 9100;
            }
        }
    }
    public bool IsAddingPrometheus => NewHostMode == MonitorMode.Prometheus;

    // Prometheus 专用配置
    private string _newPrometheusUrl = "http://192.168.126.127:9090";
    public string NewPrometheusUrl { get => _newPrometheusUrl; set => SetProperty(ref _newPrometheusUrl, value); }

    private string _newPrometheusInstance = string.Empty;
    public string NewPrometheusInstance { get => _newPrometheusInstance; set => SetProperty(ref _newPrometheusInstance, value); }

    public ObservableCollection<MonitorMode> MonitorModeOptions { get; } = new()
        { MonitorMode.NodeExporter, MonitorMode.Prometheus };

    #endregion

    #region 历史查询

    private DateTime _histStartTime = DateTime.Now.AddHours(-1);
    public DateTime HistStartTime
    {
        get => _histStartTime;
        set => SetProperty(ref _histStartTime, value);
    }

    private DateTime _histEndTime = DateTime.Now;
    public DateTime HistEndTime
    {
        get => _histEndTime;
        set => SetProperty(ref _histEndTime, value);
    }

    private string _histSelectedRange = "最近1小时";
    public string HistSelectedRange
    {
        get => _histSelectedRange;
        set { if (SetProperty(ref _histSelectedRange, value)) ApplyHistRange(); }
    }

    public ObservableCollection<string> HistRangeOptions { get; } = new()
    {
        "最近15分钟", "最近30分钟", "最近1小时", "最近3小时",
        "最近6小时", "最近12小时", "最近24小时", "最近7天", "自定义"
    };

    private int _histStepSeconds = 60;
    public int HistStepSeconds
    {
        get => _histStepSeconds;
        set => SetProperty(ref _histStepSeconds, value);
    }

    private bool _isQueryingHistory;
    public bool IsQueryingHistory
    {
        get => _isQueryingHistory;
        set
        {
            SetProperty(ref _isQueryingHistory, value);
            RaisePropertyChanged(nameof(IsNotQueryingHistory));
        }
    }
    public bool IsNotQueryingHistory => !_isQueryingHistory;

    private string _histQueryStatus = string.Empty;
    public string HistQueryStatus
    {
        get => _histQueryStatus;
        set => SetProperty(ref _histQueryStatus, value);
    }

    #endregion

    #region 监控状态

    public bool IsAnyMonitoring => _hostCtsMap.Count > 0;
    public string MonitoringStatusText => IsAnyMonitoring
        ? $"监控中({_hostCtsMap.Count}台)" : "已停止";

    // 报告相关（保持原有）

    private DateTime _reportStartTime = DateTime.Now.AddHours(-1);
    public DateTime ReportStartTime { get => _reportStartTime; set => SetProperty(ref _reportStartTime, value); }

    private DateTime _reportEndTime = DateTime.Now;
    public DateTime ReportEndTime { get => _reportEndTime; set => SetProperty(ref _reportEndTime, value); }

    private string _selectedTimeRange = "最近1小时";
    public string SelectedTimeRange
    {
        get => _selectedTimeRange;
        set { if (SetProperty(ref _selectedTimeRange, value)) ApplyTimeRange(); }
    }

    public ObservableCollection<string> TimeRangeOptions { get; } = new()
    {
        "最近15分钟", "最近30分钟", "最近1小时", "最近3小时",
        "最近6小时", "最近12小时", "最近24小时"
    };
    public ObservableCollection<string> OsTypeOptions { get; } = new() { "Linux", "Windows" };

    #endregion

    #region 命令

    public DelegateCommand AddHostCommand { get; }
    public DelegateCommand<HostConfig> RemoveHostCommand { get; }
    public DelegateCommand<HostConfig> TestConnectionCommand { get; }
    public DelegateCommand<HostConfig> StartHostMonitoringCommand { get; }
    public DelegateCommand<HostConfig> StopHostMonitoringCommand { get; }
    public DelegateCommand StartAllMonitoringCommand { get; }
    public DelegateCommand StopAllMonitoringCommand { get; }
    public DelegateCommand GenerateReportCommand { get; }
    public DelegateCommand ExportReportHtmlCommand { get; }
    public DelegateCommand ExportReportTxtCommand { get; }
    public DelegateCommand ExportReportCsvCommand { get; }
    public DelegateCommand ClearAlertsCommand { get; }
    public DelegateCommand ClearLogCommand { get; }
    public DelegateCommand QueryHistoryCommand { get; }
    public DelegateCommand RefreshPrometheusAlertsCommand { get; }
    public DelegateCommand TestPrometheusCommand { get; }

    public DelegateCommand LoadFromPrometheusCommand { get; }
    public DelegateCommand ImportDiscoveredCommand { get; }

    #endregion

    #region ctor

    public MonitorViewModel(IStorageService storageService, IHostMonitor monitor)
    {
        // ★★★ 2026-11-17：用 DI 单例，不再 new。
        //   原来自己 new 一个 HostMonitorService ⇒ 与容器里注册的 IHostMonitor 是两个实例，
        //   各自持有 _histories（进程内历史）与事件订阅：谁再注入单例就拿到**空的第二份历史**。
        _service = monitor;
        _storageService = storageService;

        _service.MetricsScraped += OnMetricsScraped;
        _service.AlertFired += OnAlertFired;
        _service.AlertResolved += OnAlertResolved;
        _service.LogOutput += OnLogOutput;


        LoadFromPrometheusCommand = new DelegateCommand(async () =>
        {
            AppendLog($"[~] 正在连接 Prometheus: {NewPrometheusUrl}...");
            var targets = await _service.FetchPrometheusTargetsAsync(NewPrometheusUrl);

            DiscoveredHosts.Clear();
            foreach (var t in targets) DiscoveredHosts.Add(t);

            // activeTargets 含 health=down 的目标，必须把在线/离线分开报，否则会误以为全部可用
            var online = targets.Count(t => t.ConnectionStatus == HostConnectionStatus.Connected);
            AppendLog($"[✓] 发现 {targets.Count} 个目标（在线 {online} / 离线 {targets.Count - online}），已默认勾选在线项");
        });

        ImportDiscoveredCommand = new DelegateCommand(() =>
        {
            var toImport = DiscoveredHosts.Where(h => h.IsEnabled).ToList();
            if (toImport.Count == 0) return;

            var imported = 0;
            foreach (var h in toImport)
            {
                // 1. 防止重复：检查 Instance 标签或 Host 地址
                if (Hosts.Any(x => x.PrometheusInstance == h.PrometheusInstance && x.Host == h.Host))
                    continue;

                // 给导入的主机分配一个新的 ID
                h.Id = HostLinkService.StableId(h.Host, h.Port);
                NormalizeHost(h);
                Hosts.Add(h);
                imported++;
            }

            // 2. 核心：同步到存储服务
            PersistHosts();

            DiscoveredHosts.Clear();
            AppendLog($"[✓] 已导入 {imported} 台主机（跳过重复 {toImport.Count - imported} 台）");
        });

        CpuChartSeries = new ISeries[]
        {
            new LineSeries<DateTimePoint>
            {
                Name           = "CPU %",
                Values         = _cpuHistory,
                Stroke         = new SolidColorPaint(SKColors.DeepSkyBlue, 2),
                Fill           = new SolidColorPaint(SKColors.DeepSkyBlue.WithAlpha(30)),
                GeometrySize   = 0,
                LineSmoothness = 1
            }
        };
        MemChartSeries = new ISeries[]
        {
            new LineSeries<DateTimePoint>
            {
                Name           = "MEM %",
                Values         = _memHistory,
                Stroke         = new SolidColorPaint(SKColors.LightGreen, 2),
                Fill           = new SolidColorPaint(SKColors.LightGreen.WithAlpha(30)),
                GeometrySize   = 0,
                LineSmoothness = 1
            }
        };
        CpuXAxes = new[] { MakeTimeXAxis() };
        CpuYAxes = new[] { MakePercentYAxis() };
        MemXAxes = new[] { MakeTimeXAxis() };
        MemYAxes = new[] { MakePercentYAxis() };

        // ── 历史图表初始化 
        HistCpuMemSeries = new ISeries[]
        {
            new LineSeries<DateTimePoint>
            {
                Name           = "CPU %",
                Values         = _hCpu,
                Stroke         = new SolidColorPaint(SKColors.DeepSkyBlue, 2),
                Fill           = new SolidColorPaint(SKColors.DeepSkyBlue.WithAlpha(20)),
                GeometrySize   = 0,
                LineSmoothness = 1
            },
            new LineSeries<DateTimePoint>
            {
                Name           = "MEM %",
                Values         = _hMem,
                Stroke         = new SolidColorPaint(SKColors.LightGreen, 2),
                Fill           = new SolidColorPaint(SKColors.LightGreen.WithAlpha(20)),
                GeometrySize   = 0,
                LineSmoothness = 1
            }
        };
        HistCpuMemXAxes = new[] { MakeHistXAxis() };   // 含垂直标尺
        HistCpuMemYAxes = new[] { MakePercentYAxis() };

        HistDiskSeries = new ISeries[]
        {
            new LineSeries<DateTimePoint>
            {
                Name           = "读取 (Read)",
                Values         = _hDiskR,
                // 使用 蓝色 (Sapphire/Blue)
                Stroke         = new SolidColorPaint(new SKColor(0x89, 0xB4, 0xFA), 2),
                Fill           = new SolidColorPaint(new SKColor(0x89, 0xB4, 0xFA, 30)), // 30为透明度
                GeometrySize   = 0,
                LineSmoothness = 1
            },
            new LineSeries<DateTimePoint>
            {
                Name           = "写入 (Write)",
                Values         = _hDiskW,
                // 使用 红色/粉色 (Red/Maroon) 产生强烈对比
                Stroke         = new SolidColorPaint(new SKColor(0xF3, 0x8B, 0xA8), 2),
                Fill           = new SolidColorPaint(new SKColor(0xF3, 0x8B, 0xA8, 30)),
                GeometrySize   = 0,
                LineSmoothness = 1
            }
        };
        HistDiskXAxes = new[] { MakeHistXAxis() };
        HistDiskYAxes = new[] { MakeBytesYAxis() };

        HistNetSeries = new ISeries[]
        {
            new LineSeries<DateTimePoint>
            {
                Name           = "↓ 接收",
                Values         = _hNetRx,
                Stroke         = new SolidColorPaint(new SKColor(0xA6, 0xE3, 0xA1), 2),
                Fill           = new SolidColorPaint(new SKColor(0xA6, 0xE3, 0xA1, 20)),
                GeometrySize   = 0,
                LineSmoothness = 1
            },
            new LineSeries<DateTimePoint>
            {
                Name           = "↑ 发送",
                Values         = _hNetTx,
                Stroke         = new SolidColorPaint(new SKColor(0x89, 0xB4, 0xFA), 2),
                Fill           = new SolidColorPaint(new SKColor(0x89, 0xB4, 0xFA, 20)),
                GeometrySize   = 0,
                LineSmoothness = 1
            }
        };
        HistNetXAxes = new[] { MakeHistXAxis() };
        HistNetYAxes = new[] { MakeBytesYAxis() };

        // ── Commands
        AddHostCommand = new DelegateCommand(ExecuteAddHost, CanExecuteAddHost)
            .ObservesProperty(() => NewHostAddress);
        RemoveHostCommand = new DelegateCommand<HostConfig>(ExecuteRemoveHost);
        TestConnectionCommand = new DelegateCommand<HostConfig>(ExecuteTestConnection);
        StartHostMonitoringCommand = new DelegateCommand<HostConfig>(ExecuteStartHostMonitoring);
        StopHostMonitoringCommand = new DelegateCommand<HostConfig>(ExecuteStopHostMonitoring);
        StartAllMonitoringCommand = new DelegateCommand(ExecuteStartAllMonitoring);
        StopAllMonitoringCommand = new DelegateCommand(ExecuteStopAllMonitoring);
        GenerateReportCommand = new DelegateCommand(ExecuteGenerateReport, () => SelectedHost != null)
            .ObservesProperty(() => SelectedHost);
        ExportReportHtmlCommand = new DelegateCommand(
            async () => await ExecuteExportReport("html"), () => CurrentReport != null)
            .ObservesProperty(() => CurrentReport);
        ExportReportTxtCommand = new DelegateCommand(
            async () => await ExecuteExportReport("txt"), () => CurrentReport != null)
            .ObservesProperty(() => CurrentReport);
        ExportReportCsvCommand = new DelegateCommand(
            async () => await ExecuteExportReport("csv"), () => CurrentReport != null)
            .ObservesProperty(() => CurrentReport);
        ClearAlertsCommand = new DelegateCommand(ExecuteClearAlerts);
        ClearLogCommand = new DelegateCommand(ClearLog);

        // v2
        QueryHistoryCommand = new DelegateCommand(
            async () => await ExecuteQueryHistory(),
            () => SelectedHost != null && IsNotQueryingHistory)
            .ObservesProperty(() => SelectedHost)
            .ObservesProperty(() => IsNotQueryingHistory);

        RefreshPrometheusAlertsCommand = new DelegateCommand(
            async () => await ExecuteRefreshPrometheusAlerts(),
            () => SelectedHost?.MonitorMode == MonitorMode.Prometheus)
            .ObservesProperty(() => SelectedHost)
            .ObservesProperty(() => IsPrometheusMode);

        TestPrometheusCommand = new DelegateCommand(
            async () => await ExecuteTestPrometheus(),
            () => !string.IsNullOrWhiteSpace(NewPrometheusUrl))
            .ObservesProperty(() => NewPrometheusUrl);

        LoadConfig();
        AppendLog("[*] Node Exporter 监控模块已初始化 (v2 双模式)");
    }

    #endregion

    #region 命令实现

    // 坐标轴工厂方法
    private Axis MakeTimeXAxis() => new()
    {
        TextSize = 10,
        LabelsPaint = LabelsPaint,
        SeparatorsPaint = SeparatorPaint,
        Labeler = v => v <= 0 || v > DateTime.MaxValue.Ticks
                        ? string.Empty
                        : new DateTime((long)v).ToString("HH:mm:ss"),
        LabelsRotation = 0,
        CrosshairPaint = new SolidColorPaint(SKColors.Gray.WithAlpha(100), 1),
        CrosshairSnapEnabled = true,
        UnitWidth = TimeSpan.FromSeconds(1).Ticks
    };

    private Axis MakeHistXAxis() => new()
    {
        TextSize = 10,
        LabelsPaint = LabelsPaint,
        SeparatorsPaint = SeparatorPaint,
        Labeler = v => v <= 0 || v > DateTime.MaxValue.Ticks
                        ? string.Empty
                        : new DateTime((long)v).ToString("MM/dd HH:mm"),
        LabelsRotation = 0,
        // 【修复 2】垂直标尺：半透明灰色竖线 + 底部时间标签高亮背景
        CrosshairPaint = new SolidColorPaint(new SKColor(150, 150, 200, 180), 1),
        CrosshairSnapEnabled = true,
        CrosshairLabelsPaint = new SolidColorPaint(SKColors.White),
        CrosshairLabelsBackground = new LiveChartsCore.Drawing.LvcColor(70, 70, 110, 230),
        UnitWidth = TimeSpan.FromSeconds(1).Ticks
    };

    /// <summary>百分比 Y 轴（0 - 100%）</summary>
    private Axis MakePercentYAxis() => new()
    {
        TextSize = 10,
        LabelsPaint = LabelsPaint,
        SeparatorsPaint = SeparatorPaint,
        MinLimit = 0,
        MaxLimit = 100,
        ForceStepToMin = true,
        MinStep = 10,
        Labeler = v => $"{v:F0}%"
    };

    /// <summary>字节/秒 Y 轴（自动单位换算）</summary>
    private Axis MakeBytesYAxis() => new()
    {
        LabelsPaint = LabelsPaint,
        SeparatorsPaint = SeparatorPaint,
        MinLimit = 0,
        Labeler = v => v < 1024 ? $"{v:F0}B/s"
                             : v < 1024 * 1024 ? $"{v / 1024:F1}K/s"
                             : $"{v / (1024 * 1024):F1}M/s"
    };

    #region 主机管理
    private bool CanExecuteAddHost() => !string.IsNullOrWhiteSpace(NewHostAddress);

    /// <summary>
    /// ★★★ 2026-11-17：每次切到监控页都从配置**增量**同步主机列表。
    ///
    /// <para>缺陷现场：部署页点「加入监控」只往 <c>ConfigModel.HostConfig</c> 里加了一条，
    /// 而监控页只在构造时 <see cref="LoadConfig"/> 一次 ⇒ 切过去是空列表，用户以为没生效。</para>
    ///
    /// <para>为什么不用 LoadConfig：它会 <c>Hosts.Clear()</c> 并把 <c>IsMonitoring</c> 重置为 false，
    /// 正在采集的循环（<c>_hostCtsMap</c>）还在跑，界面却显示"已停止"，两边脱节。
    /// 这里按 Id 合并：新增的补进来，删掉的停采集后移出，已存在的**保持原实例**。</para>
    /// </summary>
    private void SyncHostsFromConfig()
    {
        var configs = _storageService?.ConfigModel?.HostConfig;
        if (configs == null) return;

        var configIds = new HashSet<string>(
            configs.Where(c => c != null).Select(c => c.Id ?? ""), StringComparer.Ordinal);

        // 1) 配置里已删除的：停采集 + 移出列表
        foreach (var stale in Hosts.Where(h => !configIds.Contains(h.Id ?? "")).ToList())
        {
            if (_hostCtsMap.TryGetValue(stale.Id, out var cts))
            {
                try { cts.Cancel(); } catch { }
                _hostCtsMap.Remove(stale.Id);
            }
            stale.IsMonitoring = false;
            stale.ConnectionStatus = HostConnectionStatus.Unknown;
            Hosts.Remove(stale);
        }

        // 2) 配置里新增的：补进列表（已存在的实例不动，保留采集状态）
        var seen = new HashSet<string>(Hosts.Select(h => h.Id ?? ""), StringComparer.Ordinal);
        foreach (var c in configs)
        {
            if (c == null) continue;

            NormalizeHost(c);
            if (string.IsNullOrWhiteSpace(c.Id)) c.Id = HostLinkService.StableId(c.Host, c.Port);
            if (!seen.Add(c.Id)) continue;

            c.ConnectionStatus = HostConnectionStatus.Unknown;
            c.IsMonitoring = false;
            Hosts.Add(c);
        }

        if (SelectedHost == null || !Hosts.Contains(SelectedHost))
            SelectedHost = Hosts.FirstOrDefault();
    }

    public void OnNavigatedTo(NavigationContext navigationContext) => SyncHostsFromConfig();

    public bool IsNavigationTarget(NavigationContext navigationContext) => true;

    public void OnNavigatedFrom(NavigationContext navigationContext) { }

    private void LoadConfig()
    {
        Hosts.Clear();
        var configs = _storageService.ConfigModel?.HostConfig;
        if (configs == null) return;

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in configs)
        {
            if (h == null) continue;

            NormalizeHost(h);

            // Id 是采集循环和缓存的唯一键：空 Id / 重复 Id 会导致"点开始没反应"
            if (string.IsNullOrWhiteSpace(h.Id) || !seenIds.Add(h.Id))
            {
                h.Id = HostLinkService.StableId(h.Host, h.Port);
                seenIds.Add(h.Id);
            }

            // 确保恢复时状态是初始的
            h.ConnectionStatus = HostConnectionStatus.Unknown;
            h.IsMonitoring = false;
            Hosts.Add(h);
        }

        if (Hosts.Count > 0) SelectedHost = Hosts[0];
    }

    private static void NormalizeHost(HostConfig host)
    {
        host.Host = (host.Host ?? string.Empty).Trim();

        // 兼容 http://ip:9100/ 这类直接粘进来的地址
        var schemeIndex = host.Host.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0) host.Host = host.Host[(schemeIndex + 3)..];
        host.Host = host.Host.Trim().TrimEnd('/');

        var colon = host.Host.LastIndexOf(':');
        if (colon > 0 && host.Host.IndexOf(':') == colon
            && int.TryParse(host.Host[(colon + 1)..], out var embeddedPort)
            && embeddedPort is > 0 and <= 65535)
        {
            host.Host = host.Host[..colon];
            host.Port = embeddedPort;
        }

        if (host.Port is <= 0 or > 65535)
            host.Port = host.MonitorMode == MonitorMode.Prometheus ? 9090 : 9100;

        if (string.IsNullOrWhiteSpace(host.OsType)) host.OsType = "Linux";
        if (string.IsNullOrWhiteSpace(host.Name)) host.Name = host.Host;

        host.ScrapeIntervalSeconds = Math.Clamp(host.ScrapeIntervalSeconds, MinScrapeIntervalSeconds, 3600);

        if (host.MonitorMode == MonitorMode.Prometheus)
        {
            host.PrometheusUrl = string.IsNullOrWhiteSpace(host.PrometheusUrl)
                ? "http://localhost:9090"
                : host.PrometheusUrl.Trim().TrimEnd('/');

            if (string.IsNullOrWhiteSpace(host.PrometheusInstance))
                host.PrometheusInstance = $"{host.Host}:{host.Port}";
        }
    }

    private bool HostAlreadyExists(HostConfig candidate)
        => Hosts.Any(h => !ReferenceEquals(h, candidate)
            && h.MonitorMode == candidate.MonitorMode
            && string.Equals(h.Host, candidate.Host, StringComparison.OrdinalIgnoreCase)
            && (candidate.MonitorMode == MonitorMode.Prometheus
                ? string.Equals(h.PrometheusInstance, candidate.PrometheusInstance, StringComparison.OrdinalIgnoreCase)
                : h.Port == candidate.Port));

    private void PersistHosts()
    {
        if (_storageService?.ConfigModel == null) return;
        _storageService.ConfigModel.HostConfig = Hosts.ToList();
        _storageService.SaveAppConfig();
    }

    // 添加主机
    private void ExecuteAddHost()
    {
        var host = new HostConfig
        {
            Name = NewHostName?.Trim(),
            Host = NewHostAddress?.Trim(),
            Port = NewHostPort,
            OsType = NewHostOsType,
            MonitorMode = NewHostMode,
            ScrapeIntervalSeconds = NewHostInterval,
            IsEnabled = true,
            PrometheusUrl = NewPrometheusUrl,
            PrometheusInstance = NewPrometheusInstance
        };

        NormalizeHost(host);

        // ★ 2026-11-17：Id 用 ip:port 推导的稳定值 —— 删掉重加不会换 id。
        //   随机 Id 的代价：重加一次历史就断（落盘目录以 hostId 命名），报表也接不上。
        host.Id = HostLinkService.StableId(host.Host, host.Port);

        // 若部署页已有同一台机器，沿用它的名称/系统，并提示能远程操作
        var linked = _storageService?.ConfigModel?.HostTargets is { } targets
            ? HostLinkService.FindTarget(host, targets)
            : null;
        if (linked is not null)
        {
            if (string.IsNullOrWhiteSpace(host.Name)) host.Name = linked.DeviceName;
            host.OsType = HostLinkService.MonitorOsText(linked.Os);
            AppendLog($"[↔] 已关联部署档案: {linked.DeviceName} ({linked.Ip})，可用 SSH 远程操作");
        }

        if (HostAlreadyExists(host))
        {
            AppendLog($"[!] 主机已存在，未重复添加: {host.DisplayName} ({host.Host}:{host.Port})");
            return;
        }

        Hosts.Add(host);
        SelectedHost = host;
        PersistHosts();

        AppendLog($"[+] 手动添加成功: {host.DisplayName} ({host.OsType})");
        ResetAddForm();
    }

    private void ResetAddForm()
    {
        NewHostName = string.Empty;
        NewHostAddress = "192.168.1.100";
        NewHostPort = NewHostMode == MonitorMode.Prometheus ? 9090 : 9100;
        NewHostInterval = 15;
    }

    private void ExecuteRemoveHost(HostConfig host)
    {
        if (host == null) return;

        ExecuteStopHostMonitoring(host);
        Hosts.Remove(host);
        PersistHosts();

        // ListBox 在删除选中项时会把 SelectedItem 置空，这里必须补选下一台，否则右侧整块空白
        if (SelectedHost == null || ReferenceEquals(SelectedHost, host))
            SelectedHost = Hosts.FirstOrDefault();

        UpdateMonitoringStatus();
        AppendLog($"[-] 已移除主机: {host.DisplayName}");
    }

    private async void ExecuteTestConnection(HostConfig host)
    {
        if (host == null) return;
        AppendLog($"[~] 测试连接: {host.DisplayName}...");
        host.ConnectionStatus = HostConnectionStatus.Scraping;
        var ok = await _service.TestConnectionAsync(host);
        host.ConnectionStatus = ok ? HostConnectionStatus.Connected : HostConnectionStatus.Disconnected;
        AppendLog(ok ? $"[✓] 连接成功: {host.DisplayName}" : $"[✗] 连接失败: {host.DisplayName}");
    }

    // 采集循环
    private async void ExecuteStartHostMonitoring(HostConfig host)
    {
        if (host == null || string.IsNullOrWhiteSpace(host.Id)) return;
        if (_hostCtsMap.ContainsKey(host.Id)) return;

        NormalizeHost(host);

        var cts = new CancellationTokenSource();
        _hostCtsMap[host.Id] = cts;
        host.IsMonitoring = true;
        UpdateMonitoringStatus();

        AppendLog($"[▶] 开始监控: {host.DisplayName} 模式: {host.MonitorMode} 间隔: {host.ScrapeIntervalSeconds}s");

        try
        {
            // 采集循环
            while (!cts.Token.IsCancellationRequested)
            {
                try
                {
                    // 采集放到后台线程：/metrics 解析与 PromQL 组装不应占用 UI 线程
                    if (host.MonitorMode == MonitorMode.Prometheus)
                        await Task.Run(() => _service.ScrapeViaPrometheusAsync(host, cts.Token), cts.Token);
                    else
                        await Task.Run(() => _service.ScrapeMetricsAsync(host, cts.Token), cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    host.ConnectionStatus = HostConnectionStatus.Error;
                    AppendLog($"[!] {host.DisplayName} 采集异常: {ex.Message}");
                }

                await Task.Delay(TimeSpan.FromSeconds(host.ScrapeIntervalSeconds), cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppendLog($"[!] {host.DisplayName} 监控循环异常终止: {ex.Message}");
        }
        finally
        {
            // 只有当前循环仍持有该 CTS 时才清理，避免"停止后立刻重开"误删新循环的 CTS
            if (_hostCtsMap.TryGetValue(host.Id, out var current) && ReferenceEquals(current, cts))
            {
                _hostCtsMap.Remove(host.Id);
                host.IsMonitoring = false;
            }

            cts.Dispose();
            UpdateMonitoringStatus();
        }
    }

    // 历史查询
    private async Task ExecuteQueryHistory()
    {
        var host = SelectedHost;
        if (host == null) return;

        IsQueryingHistory = true;
        HistQueryStatus = "正在查询历史数据...";

        try
        {
            // 自动计算时间范围
            ApplyHistRange();

            var request = new HistoryQueryRequest
            {
                HostId = host.Id,
                StartTime = HistStartTime,
                EndTime = HistEndTime,
                StepSeconds = CalculateStep()
            };

            var result = await _service.QueryHistoryAsync(host, request);

            // 查询期间用户可能切换了主机，此时丢弃结果，避免张冠李戴
            if (!ReferenceEquals(SelectedHost, host)) return;

            if (result.IsSuccess)
            {
                UpdateHistoryCharts(result.Series);
                var points = result.Series.Values.Sum(v => v.Count);
                HistQueryStatus = $"查询成功: 共 {points} 个数据点";
            }
            else
            {
                UpdateHistoryCharts(result.Series);
                HistQueryStatus = $"查询失败: {result.ErrorMessage}";
                AppendLog($"[!] 历史查询失败: {result.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            HistQueryStatus = $"查询异常: {ex.Message}";
            AppendLog($"[!] 历史查询异常: {ex.Message}");
        }
        finally { IsQueryingHistory = false; }
    }


    /// <summary>
    /// 根据选择的时间范围自动计算合适的采样步长(秒)
    /// 目标：将返回的数据点控制在 200~500 个之间，平衡性能和精度
    /// </summary>
    private int CalculateStep()
    {
        var duration = HistEndTime - HistStartTime;
        double totalSeconds = duration.TotalSeconds;

        // 默认步长策略
        if (totalSeconds <= 3600)          // 1小时内
            return 15;                     // 15s 步长
        else if (totalSeconds <= 21600)    // 6小时内
            return 60;                     // 1分钟步长
        else if (totalSeconds <= 86400)    // 24小时内
            return 300;                    // 5分钟步长
        else if (totalSeconds <= 604800)   // 7天内
            return 1800;                   // 30分钟步长
        else
            return 3600;                   // 超过7天，1小时步长
    }

    /// <summary>将查询结果分发到三个历史图表（调用方在 UI 线程）</summary>
    private void UpdateHistoryCharts(Dictionary<string, List<DateTimePoint2>> seriesData)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => UpdateHistoryCharts(seriesData)));
            return;
        }

        _hCpu.Clear(); _hMem.Clear();
        _hDiskR.Clear(); _hDiskW.Clear();
        _hNetRx.Clear(); _hNetTx.Clear();

        // CPU & 内存
        FillSeries(seriesData, "CPU 使用率", _hCpu);
        FillSeries(seriesData, "内存使用率", _hMem);

        // 磁盘 IO
        FillSeries(seriesData, "磁盘读速率", _hDiskR);
        FillSeries(seriesData, "磁盘写速率", _hDiskW);

        // 网络 IO — key 必须与 HistoryQueryRequest 中完全一致
        FillSeries(seriesData, "网络接收速率", _hNetRx);
        FillSeries(seriesData, "网络发送速率", _hNetTx);

        // 更新 X 轴显示范围（让图表紧凑展示查询时段）
        long startTick = HistStartTime.Ticks;
        long endTick = HistEndTime.Ticks;

        HistCpuMemXAxes[0].MinLimit = startTick;
        HistCpuMemXAxes[0].MaxLimit = endTick;
        HistDiskXAxes[0].MinLimit = startTick;
        HistDiskXAxes[0].MaxLimit = endTick;
        HistNetXAxes[0].MinLimit = startTick;
        HistNetXAxes[0].MaxLimit = endTick;
    }

    private void ExecuteStopHostMonitoring(HostConfig host)
    {
        if (host == null) return;

        var wasMonitoring = _hostCtsMap.TryGetValue(host.Id, out var cts);
        if (wasMonitoring)
        {
            // 先摘除再 Cancel：采集循环的 finally 通过 CTS 归属判断，不会误删后续重启的循环
            _hostCtsMap.Remove(host.Id);
            cts.Cancel();
        }

        host.IsMonitoring = false;
        host.ConnectionStatus = HostConnectionStatus.Unknown;
        UpdateMonitoringStatus();

        if (wasMonitoring)
            AppendLog($"[■] 已停止监控: {host.DisplayName}");
    }

    private void ExecuteStartAllMonitoring()
    {
        var targets = Hosts.Where(h => h.IsEnabled && !_hostCtsMap.ContainsKey(h.Id)).ToList();
        if (targets.Count == 0) { AppendLog("[!] 没有可启动的主机"); return; }
        foreach (var h in targets) ExecuteStartHostMonitoring(h);
    }

    private void ExecuteStopAllMonitoring()
    {
        foreach (var id in _hostCtsMap.Keys.ToList())
        {
            var h = Hosts.FirstOrDefault(x => x.Id == id);
            if (h != null)
            {
                ExecuteStopHostMonitoring(h);
            }
            else if (_hostCtsMap.TryGetValue(id, out var cts))
            {
                _hostCtsMap.Remove(id);
                cts.Cancel();
            }
        }

        UpdateMonitoringStatus();
        AppendLog("[*] 所有监控已停止");
    }

    #endregion

    #region 历史查询

    private async Task ExecuteRefreshPrometheusAlerts()
    {
        var host = SelectedHost;
        if (host?.MonitorMode != MonitorMode.Prometheus) return;

        AppendLog($"[~] 刷新 Prometheus 远程告警: {host.PrometheusUrl}");
        var remoteAlerts = await _service.GetPrometheusAlertsAsync(host.PrometheusUrl);
        if (!ReferenceEquals(SelectedHost, host)) return;

        foreach (var pa in remoteAlerts)
        {
            // 检查是否已经存在（防止重复显示）
            if (Alerts.Any(a => a.RuleName == pa.Name && a.FiredAt == pa.ActiveAt)) continue;

            Alerts.Insert(0, new AlertEvent
            {
                HostName = pa.Instance,
                RuleName = pa.Name,
                Severity = pa.Severity == "critical" ? "严重" : "警告",
                Metric = "Prometheus 远程规则",
                CurrentValue = 0, // 远程告警通常不直接传当前值
                FiredAt = pa.ActiveAt,
                ResolvedAt = pa.State == "firing" ? null : DateTime.Now
            });
        }

        ActiveAlertCount = Alerts.Count(a => !a.IsResolved);
        while (Alerts.Count > 100) Alerts.RemoveAt(Alerts.Count - 1);
        AppendLog($"[✓] 已同步 {remoteAlerts.Count} 条远程告警记录");
    }

    private async Task ExecuteTestPrometheus()
    {
        AppendLog($"[~] 测试 Prometheus: {NewPrometheusUrl}");
        var (ok, ver) = await _service.TestPrometheusConnectionAsync(NewPrometheusUrl);
        AppendLog(ok ? $"[✓] Prometheus 连接成功，版本: {ver}" : $"[✗] 连接失败: {ver}");
    }

    private void ApplyHistRange()
    {
        HistEndTime = DateTime.Now;
        HistStartTime = HistSelectedRange switch
        {
            "最近15分钟" => DateTime.Now.AddMinutes(-15),
            "最近30分钟" => DateTime.Now.AddMinutes(-30),
            "最近1小时" => DateTime.Now.AddHours(-1),
            "最近3小时" => DateTime.Now.AddHours(-3),
            "最近6小时" => DateTime.Now.AddHours(-6),
            "最近12小时" => DateTime.Now.AddHours(-12),
            "最近24小时" => DateTime.Now.AddHours(-24),
            "最近7天" => DateTime.Now.AddDays(-7),
            _ => HistStartTime  // 自定义：不改时间
        };

        //// 根据时间跨度自动计算合适的 step
        //var span = (HistEndTime - HistStartTime).TotalSeconds;
        //HistStepSeconds = span switch
        //{
        //    <= 900 => 15,    // 15 分钟内：15s step
        //    <= 3600 => 60,    // 1 小时内：60s step
        //    <= 21600 => 300,   // 6 小时内：5 分钟 step
        //    <= 86400 => 600,   // 24 小时内：10 分钟 step
        //    _ => 3600   // 7 天：1 小时 step
        //};
    }

    #endregion

    #region 报告
    private async void ExecuteGenerateReport()
    {
        var host = SelectedHost;
        if (host == null) return;

        // 1. 设置时间范围
        ApplyTimeRange();

        // 2. 如果是 Prometheus 模式，必须先触发一次历史查询同步数据
        if (host.MonitorMode == MonitorMode.Prometheus)
        {
            AppendLog($"[~] 正在从 Prometheus 同步 {SelectedTimeRange} 的数据...");

            var request = new HistoryQueryRequest
            {
                HostId = host.Id,
                StartTime = ReportStartTime,
                EndTime = ReportEndTime,
                StepSeconds = 60 // 1分钟一个点
            };

            // 此调用会填充 Service 中的 _histories 字典
            var result = await _service.QueryHistoryAsync(host, request);

            if (!result.IsSuccess)
            {
                AppendLog($"[!] 同步失败: {result.ErrorMessage}");
                return;
            }
        }

        // 3. 此时调用生成报告，_histories 已经有数据了，不会返回 null
        var report = _service.GenerateStabilityReport(host, ReportStartTime, ReportEndTime);

        if (report == null)
        {
            AppendLog("[!] 报告生成失败：缓存中未找到数据，请先启动监控或缩短时间范围。");
            return;
        }

        CurrentReport = report;
        AppendLog($"[✓] 稳定性报告已生成，评分: {report.StabilityScore:F0}");
    }




    private async Task ExecuteExportReport(string format)
    {
        if (CurrentReport == null) return;
        var dialog = new SaveFileDialog
        {
            Title = "导出稳定性报告",
            Filter = format switch { "html" => "HTML文件|*.html", "csv" => "CSV文件|*.csv", _ => "文本文件|*.txt" },
            FileName = $"stability_report_{SanitizeFileName(CurrentReport.HostName)}_{DateTime.Now:yyyyMMdd_HHmmss}.{format}"
        };
        if (dialog.ShowDialog() == true)
        {
            try
            {
                var filePath = await _service.ExportReportAsync(
                    CurrentReport, format, System.IO.Path.GetDirectoryName(dialog.FileName));
                AppendLog($"[✓] 报告已导出: {filePath}");
            }
            catch (Exception ex) { AppendLog($"[!] 导出失败: {ex.Message}"); }
        }
    }

    private void ExecuteClearAlerts()
    {
        Alerts.Clear();
        ActiveAlertCount = 0;
        AppendLog("[*] 告警已清除");
    }

    private void ApplyTimeRange()
    {
        ReportEndTime = DateTime.Now;
        ReportStartTime = SelectedTimeRange switch
        {
            "最近15分钟" => DateTime.Now.AddMinutes(-15),
            "最近30分钟" => DateTime.Now.AddMinutes(-30),
            "最近1小时" => DateTime.Now.AddHours(-1),
            "最近3小时" => DateTime.Now.AddHours(-3),
            "最近6小时" => DateTime.Now.AddHours(-6),
            "最近12小时" => DateTime.Now.AddHours(-12),
            "最近24小时" => DateTime.Now.AddHours(-24),
            _ => DateTime.Now.AddHours(-1)
        };
    }

    #endregion

    private static void FillSeries(
    Dictionary<string, List<DateTimePoint2>> src,
    string key,
    ObservableCollection<DateTimePoint> target)
    {
        if (!src.TryGetValue(key, out var pts)) return;
        foreach (var p in pts)
            target.Add(new DateTimePoint(p.DateTime, p.Value));
    }

    /// <summary>采集事件在后台线程触发，统一投递到 UI 线程（不阻塞采集线程）。</summary>
    private static void RunOnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        if (dispatcher.CheckAccess()) action();
        else if (!dispatcher.HasShutdownStarted) dispatcher.BeginInvoke(DispatcherPriority.Background, action);
    }

    private void OnMetricsScraped(object sender, HostMetricsSnapshot snapshot)
        => RunOnUiThread(() => ApplySnapshotToUi(snapshot));

    private void ApplySnapshotToUi(HostMetricsSnapshot snapshot)
    {
        var host = Hosts.FirstOrDefault(h => h.Id == snapshot.HostId);
        if (host != null && host.ConnectionStatus != HostConnectionStatus.Connected)
            host.ConnectionStatus = HostConnectionStatus.Connected;

        if (SelectedHost == null || snapshot.HostId != SelectedHost.Id) return;

        CurrentMetrics = snapshot;
        DiskMetrics = new ObservableCollection<DiskMetrics>(snapshot.Disks ?? new List<DiskMetrics>());
        NetworkMetrics = new ObservableCollection<NetworkInterfaceMetrics>(snapshot.NetworkInterfaces ?? new List<NetworkInterfaceMetrics>());

        var timestamp = snapshot.Timestamp == default ? DateTime.Now : snapshot.Timestamp;

        // 切换主机时已用历史回填，这里只追加更新的点，避免曲线重复
        if (_cpuHistory.Count == 0 || _cpuHistory[^1].DateTime < timestamp)
            _cpuHistory.Add(new DateTimePoint(timestamp, snapshot.CpuUsagePercent));
        if (_memHistory.Count == 0 || _memHistory[^1].DateTime < timestamp)
            _memHistory.Add(new DateTimePoint(timestamp, snapshot.MemoryUsagePercent));

        TrimHistory(_cpuHistory);
        TrimHistory(_memHistory);

        UpdateRealtimeAxes();
    }

    private static void TrimHistory(ObservableCollection<DateTimePoint> points)
    {
        while (points.Count > MaxHistoryChartPoints) points.RemoveAt(0);
    }

    private void UpdateRealtimeAxes()
    {
        var latest = _cpuHistory.Count > 0 ? _cpuHistory[^1].DateTime : DateTime.Now;
        var minTick = latest.AddSeconds(-60).Ticks;
        var maxTick = latest.Ticks;

        CpuXAxes[0].MinLimit = minTick;
        CpuXAxes[0].MaxLimit = maxTick;
        MemXAxes[0].MinLimit = minTick;
        MemXAxes[0].MaxLimit = maxTick;
    }

    private void OnAlertFired(object sender, AlertEvent alert)
        => RunOnUiThread(() =>
        {
            if (Alerts.Any(a => a.HostId == alert.HostId && a.RuleName == alert.RuleName && !a.IsResolved))
                return;

            Alerts.Insert(0, alert);
            ActiveAlertCount = Alerts.Count(a => !a.IsResolved);
            while (Alerts.Count > 100) Alerts.RemoveAt(Alerts.Count - 1);
        });

    private void OnAlertResolved(object sender, AlertEvent alert)
        => RunOnUiThread(() =>
        {
            var existing = Alerts.FirstOrDefault(a =>
                a.HostId == alert.HostId && a.RuleName == alert.RuleName && !a.IsResolved);
            if (existing != null) Alerts[Alerts.IndexOf(existing)] = alert;
            ActiveAlertCount = Alerts.Count(a => !a.IsResolved);
        });

    private void OnLogOutput(object sender, string msg)
        => RunOnUiThread(() => AppendLog(msg));

    private void ClearChartHistory()
    {
        _cpuHistory.Clear();
        _memHistory.Clear();
    }

    /// <summary>
    /// 切换主机时立即用缓存回填，避免"选中后整块空白、且仍显示上一台主机数据"。
    /// </summary>
    private void ApplySelectedHostData(HostConfig host)
    {
        ClearChartHistory();
        CurrentMetrics = null;
        DiskMetrics = new ObservableCollection<DiskMetrics>();
        NetworkMetrics = new ObservableCollection<NetworkInterfaceMetrics>();

        if (host == null) return;

        var latest = _service.GetLatestSnapshot(host.Id);
        if (latest != null)
        {
            CurrentMetrics = latest;
            DiskMetrics = new ObservableCollection<DiskMetrics>(latest.Disks ?? new List<DiskMetrics>());
            NetworkMetrics = new ObservableCollection<NetworkInterfaceMetrics>(latest.NetworkInterfaces ?? new List<NetworkInterfaceMetrics>());
        }

        var history = _service.GetHistory(host.Id);
        if (history != null)
        {
            foreach (var p in history.CpuUsage.OrderBy(p => p.Timestamp).TakeLast(MaxHistoryChartPoints))
                _cpuHistory.Add(new DateTimePoint(p.Timestamp, p.Value));
            foreach (var p in history.MemoryUsage.OrderBy(p => p.Timestamp).TakeLast(MaxHistoryChartPoints))
                _memHistory.Add(new DateTimePoint(p.Timestamp, p.Value));
        }

        UpdateRealtimeAxes();
    }

    private void UpdateMonitoringStatus()
    {
        RaisePropertyChanged(nameof(IsAnyMonitoring));
        RaisePropertyChanged(nameof(MonitoringStatusText));
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        return string.Concat((name ?? string.Empty).Select(c => invalid.Contains(c) ? '_' : c));
    }

    private void AppendLog(string message)
    {
        var line = message.StartsWith("[") ? message : $"[{DateTime.Now:HH:mm:ss}] {message}";
        _logLines.Enqueue(line);
        while (_logLines.Count > MaxLogLines) _logLines.Dequeue();
        OutputLog = string.Join(Environment.NewLine, _logLines) + Environment.NewLine;
    }

    private void ClearLog()
    {
        _logLines.Clear();
        OutputLog = string.Empty;
    }

    #endregion

}