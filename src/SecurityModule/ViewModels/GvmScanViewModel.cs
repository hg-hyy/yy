using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using Tools.Services;

namespace SecurityModule.ViewModels;

public class TargetDisplayItem : BindableBase
{
    public GvmScanTarget RawTarget { get; set; } = new();
    public string PortListName { get; set; } = "未知";
    // 映射原始属性方便绑定
    public string Id => RawTarget.Id;
    public string Name => RawTarget.Name;
    public string Hosts => RawTarget.Hosts;
}


public class GvmLogEntry
{
    public DateTime Timestamp { get; set; }
    public string Message { get; set; }
    public string Color { get; set; } // 十六进制颜色代码
}

public class GvmScanViewModel : BindableBase
{

    // 1. 定义存储日志的集合
    public ObservableCollection<GvmLogEntry> LiveLogs { get; } = new();

    // 2. 实例化流读取器
    private readonly GvmLogStreamer _logStreamer = new();

    /// <summary>服务端日志流是否已订阅（重复订阅会让同一行出现两次）。</summary>
    private bool _logStreamerRunning;

    /// <summary>日志区标题（带行数）：折叠时也能看出"有没有在记"。</summary>
    public string LogHeaderText => $"扫描实时日志（{LiveLogs.Count}）";

    private bool _isLogExpanded;
    /// <summary>日志区是否展开。<b>出错误时自动展开</b> —— 折叠着报错等于没报。</summary>
    public bool IsLogExpanded
    {
        get => _isLogExpanded;
        set => SetProperty(ref _isLogExpanded, value);
    }


    #region 属性


    #region target

    // --- 2. 命令定义 ---

    public DelegateCommand CreateTargetCommand { get; }
    public DelegateCommand<GvmScanTarget> EditTargetInListCommand { get; }
    public DelegateCommand ShowCreateTargetPanelCommand { get; }
    public DelegateCommand SaveTargetCommand { get; }
    public DelegateCommand CancelTargetEditCommand { get; }
    public DelegateCommand<TargetDisplayItem> EditTargetCommand { get; }
    public DelegateCommand<TargetDisplayItem> DeleteTargetCommand { get; }


    // --- 1. 目标管理专用属性 ---

    // 控制“新增/编辑目标”面板的显示
    private bool _isTargetFormVisible;
    public bool IsTargetFormVisible
    {
        get => _isTargetFormVisible;
        set => SetProperty(ref _isTargetFormVisible, value);
    }

    // 正在编辑的目标（用于区分是新增还是修改）
    private string _editingTargetId = "";

    // 目标表单字段
    private string _editTargetName = "";
    public string EditTargetName { get => _editTargetName; set => SetProperty(ref _editTargetName, value); }

    private string _editTargetHosts = "";
    public string EditTargetHosts { get => _editTargetHosts; set => SetProperty(ref _editTargetHosts, value); }

    private GvmPortList? _editSelectedPortList;
    public GvmPortList? EditSelectedPortList { get => _editSelectedPortList; set => SetProperty(ref _editSelectedPortList, value); }

    // 用于搜索过滤
    private string _targetFilterText = "";
    public string TargetFilterText { get => _targetFilterText; set { SetProperty(ref _targetFilterText, value); ApplyTargetFilter(); } }

    // 带有“端口列表名称”的包装集合
    public ObservableCollection<TargetDisplayItem> FilteredTargets { get; } = new();


    #endregion



    private readonly IGvmService _gvm;
    private readonly IStorageService _storage;
    private readonly IEventAggregator _ea;
    private CancellationTokenSource _cts = new();

    // ── 报告列表 ──
    public ObservableCollection<GvmScanReport> TaskReports { get; } = new();

    private GvmScanReport? _selectedReportItem;
    public GvmScanReport? SelectedReportItem
    {
        get => _selectedReportItem;
        set
        {
            if (SetProperty(ref _selectedReportItem, value))
            {
                Report = value;
                RaisePropertyChanged(nameof(HasReport));
                ExportCommand.RaiseCanExecuteChanged();
                GenerateBugsCommand.RaiseCanExecuteChanged();
                AskAiCommand.RaiseCanExecuteChanged();
            }
        }
    }

    // ── 当前选中的任务（跨 tab 共享）
    private GvmScanTask? _selectedTask;
    public GvmScanTask? SelectedTask
    {
        get => _selectedTask;
        set
        {
            if (SetProperty(ref _selectedTask, value))
            {
                // 切换任务时自动加载该任务的报告列表
                _ = OnSelectedTaskChangedAsync();
            }
        }
    }

    // ── 连接模式 ──
    public enum GvmConnectMode { UnixSocket, PlainTcp, Tls }

    private GvmConnectMode _connectMode = GvmConnectMode.PlainTcp;
    public GvmConnectMode ConnectMode
    {
        get => _connectMode;
        set
        {
            SetProperty(ref _connectMode, value);
            RaisePropertyChanged(nameof(IsUnixSocketMode));
            RaisePropertyChanged(nameof(IsPlainTcpMode));
            RaisePropertyChanged(nameof(IsTlsMode));
            RaisePropertyChanged(nameof(ConnectModeLabel));
            RaisePropertyChanged(nameof(ConnectModeDesc));
        }
    }

    public bool IsUnixSocketMode
    {
        get => ConnectMode == GvmConnectMode.UnixSocket;
        set { if (value) ConnectMode = GvmConnectMode.UnixSocket; }
    }
    public bool IsPlainTcpMode
    {
        get => ConnectMode == GvmConnectMode.PlainTcp;
        set { if (value) ConnectMode = GvmConnectMode.PlainTcp; }
    }
    public bool IsTlsMode
    {
        get => ConnectMode == GvmConnectMode.Tls;
        set { if (value) ConnectMode = GvmConnectMode.Tls; }
    }

    public string ConnectModeLabel => ConnectMode switch
    {
        GvmConnectMode.UnixSocket => "Unix Socket",
        GvmConnectMode.PlainTcp => "明文 TCP",
        GvmConnectMode.Tls => "TLS / 加密",
        _ => ""
    };

    public string ConnectModeDesc => ConnectMode switch
    {
        GvmConnectMode.UnixSocket =>
            "通过本地 Unix Domain Socket 直连 gvmd（Linux/macOS 本地部署推荐）",
        GvmConnectMode.PlainTcp =>
            "通过明文 TCP 连接，适用于 socat 代理场景。凭据明文传输，仅限内网使用。",
        GvmConnectMode.Tls =>
            "通过 TLS 加密 TCP 连接（最低 TLS 1.2），支持系统 CA / 自定义 CA / 跳过验证。",
        _ => ""
    };

    // ── Unix Socket 参数 
    private string _socketPath = "/run/gvmd/gvmd.sock";
    public string SocketPath
    {
        get => _socketPath;
        set => SetProperty(ref _socketPath, value);
    }

    // ── TCP / TLS 公共参数 
    private string _host = "localhost";
    public string Host { get => _host; set => SetProperty(ref _host, value); }

    private int _port = 9390;
    public int Port { get => _port; set => SetProperty(ref _port, value); }

    /// <summary>
    /// 接入方式（2026-11-19）：0=GSA 网关(9392) / 1=GMP 直连(9390) / 2=自动(先 GSA 再 GMP)。
    /// <para>为什么默认 GSA：企业部署里 9390 常常只监听扫描服务器本机（要 socat 转发），
    /// 而 gsad 的 9392 本来就对浏览器开着、账号口令直接复用。</para>
    /// <para>用 int 而不是枚举做绑定：XAML 里 ComboBox.SelectedIndex 直接绑 int 最稳，
    /// 枚举绑 SelectedIndex 需要转换器，写错就是"选了没反应"。</para>
    /// </summary>
    private int _accessModeIndex = 0;
    public int AccessModeIndex
    {
        get => _accessModeIndex;
        set
        {
            SetProperty(ref _accessModeIndex, value);
            RaisePropertyChanged(nameof(IsGsaAccess));
            RaisePropertyChanged(nameof(IsGMPAccess));
        }
    }

    /// <summary>选的是不是 GSA（决定"GSA 端口"这一行显不显示）。</summary>
    public bool IsGsaAccess => AccessModeIndex is 0 or 2;
    public bool IsGMPAccess => AccessModeIndex is 1;


    /// <summary>gsad 的 HTTPS 端口，默认 9392 —— 与 GMP 的 9390 不是一个口。</summary>
    private int _gsaPort = 9392;
    public int GsaPort { get => _gsaPort; set => SetProperty(ref _gsaPort, value); }

    /// <summary>int → 配置枚举。0/2 之外的都按自动（避免旧配置里出现越界值）。</summary>
    private GvmAccessMode AccessMode => AccessModeIndex switch
    {
        0 => GvmAccessMode.Gsa,
        1 => GvmAccessMode.Gmp,
        _ => GvmAccessMode.Auto,
    };

    private string _user = "admin";
    public string GvmUser { get => _user; set => SetProperty(ref _user, value); }

    private string _pass = string.Empty;
    public string GvmPass
    {
        get => _pass;
        set
        {
            if (SetProperty(ref _pass, value))
            {
                //LogService.Instance.AddLog("GVM", $"密码已更新为: {value}", "notice");
            }
        }
    }

    // ── TLS 专属参数 
    private bool _tlsNoVerify = false;
    public bool TlsNoVerify
    {
        get => _tlsNoVerify;
        set
        {
            SetProperty(ref _tlsNoVerify, value);
            RaisePropertyChanged(nameof(TlsVerifyEnabled));
        }
    }
    public bool TlsVerifyEnabled => !_tlsNoVerify;

    private string _tlsCaFile = "";
    public string TlsCaFile
    {
        get => _tlsCaFile;
        set
        {
            SetProperty(ref _tlsCaFile, value);
            RaisePropertyChanged(nameof(TlsCaFileEmpty));
            RaisePropertyChanged(nameof(TlsCaFileAreaVisible));
        }
    }

    // ── TLS 辅助属性 
    public bool UseTls => ConnectMode == GvmConnectMode.Tls;
    public bool TlsCaFileEmpty => string.IsNullOrWhiteSpace(TlsCaFile);
    public bool TlsCaFileAreaVisible => !TlsNoVerify && !TlsCaFileEmpty;

    private int _selectedTabIndex = 0;
    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    private bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            SetProperty(ref _isConnected, value);
            StartScanCommand.RaiseCanExecuteChanged();
            RefreshCommand.RaiseCanExecuteChanged();
        }
    }

    private string _connStatus = "未连接";
    public string ConnStatus { get => _connStatus; set => SetProperty(ref _connStatus, value); }

    private string _connColor = "#EF4444";
    public string ConnColor { get => _connColor; set => SetProperty(ref _connColor, value); }

    private string _gvmVersion = "";
    public string GvmVersion { get => _gvmVersion; set => SetProperty(ref _gvmVersion, value); }

    // ── 扫描参数 ──
    private string _taskName = $"安全扫描_{DateTime.Now:yyMMdd}";
    public string TaskName { get => _taskName; set => SetProperty(ref _taskName, value); }

    private string _targetHosts = "";
    public string TargetHosts { get => _targetHosts; set => SetProperty(ref _targetHosts, value); }

    private string _targetName = "新建目标";
    public string TargetName { get => _targetName; set => SetProperty(ref _targetName, value); }

    private bool _createNewTarget = true;
    public bool CreateNewTarget
    {
        get => _createNewTarget;
        set
        {
            if (SetProperty(ref _createNewTarget, value))
            {
                // ✅ 关键：两个属性都要通知，XAML Visibility 才能正确切换
                RaisePropertyChanged(nameof(UseExistingTarget));
            }
        }
    }
    public bool UseExistingTarget
    {
        get => !_createNewTarget;
        set { if (value) CreateNewTarget = false; }
    }

    private GvmScanConfig? _selectedConfig;
    public GvmScanConfig? SelectedConfig
    { get => _selectedConfig; set => SetProperty(ref _selectedConfig, value); }

    private GvmScanTarget? _selectedTarget;
    public GvmScanTarget? SelectedTarget
    { get => _selectedTarget; set => SetProperty(ref _selectedTarget, value); }

    private GvmScanner? _selectedScanner;
    public GvmScanner? SelectedScanner
    { get => _selectedScanner; set => SetProperty(ref _selectedScanner, value); }

    private GvmPortList? _selectedPortList;
    public GvmPortList? SelectedPortList
    { get => _selectedPortList; set => SetProperty(ref _selectedPortList, value); }

    // ── 扫描状态 ──
    private bool _isScanning;
    public bool IsScanning
    {
        get => _isScanning;
        set
        {
            SetProperty(ref _isScanning, value);
            RaisePropertyChanged(nameof(IsIdle));
            StartScanCommand.RaiseCanExecuteChanged();
            StopScanCommand.RaiseCanExecuteChanged();
        }
    }
    public bool IsIdle => !_isScanning;

    private int _scanProgress;
    public int ScanProgress { get => _scanProgress; set => SetProperty(ref _scanProgress, value); }

    private string _scanStatus = "";
    public string ScanStatus { get => _scanStatus; set => SetProperty(ref _scanStatus, value); }

    private string _activeScanTaskId = "";

    // ── 报告 / 过滤 
    private GvmScanReport? _report;
    public GvmScanReport? Report
    {
        get => _report;
        set
        {
            SetProperty(ref _report, value);
            RaisePropertyChanged(nameof(HasReport));
            ExportCommand.RaiseCanExecuteChanged();
            GenerateBugsCommand.RaiseCanExecuteChanged();
            AskAiCommand.RaiseCanExecuteChanged();
            ApplyFilter();
        }
    }
    public bool HasReport => SelectedReportItem != null;

    private GvmNvtResult? _selectedResult;
    public GvmNvtResult? SelectedResult
    {
        get => _selectedResult;
        set
        {

            if (SetProperty(ref _selectedResult, value))
            {
                DAskAiCommand.RaiseCanExecuteChanged();
                SearchCveCommand.RaiseCanExecuteChanged();
                CopyIssueInfoCommand.RaiseCanExecuteChanged();
            }

        }
    }

    private string _filterText = "";
    public string FilterText
    { get => _filterText; set { SetProperty(ref _filterText, value); ApplyFilter(); } }

    private GvmSeverity? _filterSeverity;
    public GvmSeverity? FilterSeverity
    { get => _filterSeverity; set { SetProperty(ref _filterSeverity, value); ApplyFilter(); } }

    private string _filterHost = "";
    public string FilterHost
    { get => _filterHost; set { SetProperty(ref _filterHost, value); ApplyFilter(); } }


    private bool _isPasswordVisible = false;

    public bool IsPasswordVisible
    {
        get => _isPasswordVisible;
        set => SetProperty(ref _isPasswordVisible, value);
    }

    // ── 集合 ──────
    public ObservableCollection<GvmScanConfig> ScanConfigs { get; } = new();
    public ObservableCollection<GvmScanner> Scanners { get; } = new();
    public ObservableCollection<GvmPortList> PortLists { get; } = new();
    public ObservableCollection<GvmScanTarget> Targets { get; } = new();
    public ObservableCollection<GvmScanTask> Tasks { get; } = new();
    public ObservableCollection<GvmNvtResult> FilteredResults { get; } = new();

    public class SeverityFilterItem
    {
        public string Label { get; set; } = "";
        public GvmSeverity? Value { get; set; }
    }

    public List<SeverityFilterItem> SeverityFilters { get; } = new()
{
    new() { Label = "全部",   Value = null },
    new() { Label = "危急",   Value = GvmSeverity.Critical },
    new() { Label = "高危",   Value = GvmSeverity.High },
    new() { Label = "中危",   Value = GvmSeverity.Medium },
    new() { Label = "低危",   Value = GvmSeverity.Low },
    new() { Label = "日志",   Value = GvmSeverity.Log },
};

    private SeverityFilterItem? _filterSeverityItem;
    public SeverityFilterItem? FilterSeverityItem
    {
        get => _filterSeverityItem;
        set
        {
            SetProperty(ref _filterSeverityItem, value);
            _filterSeverity = value?.Value;
            ApplyFilter();
        }
    }
    public List<string> HostFilterItems { get; private set; } = new() { "全部主机" };

    #endregion

    #region 命令

    // ── 任务Tab新增命令：按任务ID启动 / 停止 
    public DelegateCommand<GvmScanTask> StartTaskCommand { get; }
    public DelegateCommand<GvmScanTask> StopTaskCommand2 { get; }  // 区分全局StopScanCommand
    public DelegateCommand<GvmScanTask> ViewTaskReportsCommand { get; }
    public DelegateCommand<string> DAskAiCommand { get; }
    public DelegateCommand CopyIssueInfoCommand { get; }
    public DelegateCommand SearchCveCommand { get; }
    public DelegateCommand<GvmScanTask> EditTaskCommand { get; }
    public DelegateCommand<GvmScanTask> ExportTaskCommand { get; }
    public DelegateCommand ImportTaskCommand { get; }
    public DelegateCommand SetCreateNewTargetCommand { get; }
    public DelegateCommand SetUseExistingTargetCommand { get; }
    public DelegateCommand ConnectCommand { get; }
    public DelegateCommand DisconnectCommand { get; }
    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand StartScanCommand { get; }
    public DelegateCommand StopScanCommand { get; }
    public DelegateCommand ExportCommand { get; }
    public DelegateCommand GenerateBugsCommand { get; }
    public DelegateCommand AskAiCommand { get; }
    public DelegateCommand ClearFilterCommand { get; }
    public DelegateCommand<GvmScanTask> ViewReportCommand { get; }
    public DelegateCommand<GvmScanTask> DeleteTaskCommand { get; }
    public DelegateCommand SetModeUnixCommand { get; }
    public DelegateCommand SetModeTcpCommand { get; }
    public DelegateCommand SetModeTlsCommand { get; }
    public DelegateCommand ResetSocketPathCommand { get; }
    public DelegateCommand<string> SetSocketPathCommand { get; }
    public DelegateCommand TlsUseSysCaCommand { get; }
    public DelegateCommand TlsUseCaFileCommand { get; }
    public DelegateCommand TlsNoVerifyCommand { get; }
    public DelegateCommand BrowseCaFileCommand { get; }
    public DelegateCommand TogglePasswordCommand { get; }


    #endregion

    #region ctor

    private IStudioInterface _appContext;
    public GvmScanViewModel(IGvmService gvmService,IStorageService storageService,IEventAggregator ea,IStudioInterface studioInterface)
    {
        _gvm = gvmService;
        _storage = storageService;
        _ea = ea;
        _appContext=studioInterface;

        ConnectCommand = new DelegateCommand(async () => await ConnectAsync());
        DisconnectCommand = new DelegateCommand(async () => await DisconnectAsync());
        RefreshCommand = new DelegateCommand(async () => await RefreshAsync(),
                                                () => IsConnected);
        StartScanCommand = new DelegateCommand(async () => await StartScanAsync(),
                                                () => IsConnected && IsIdle);
        StopScanCommand = new DelegateCommand(async () => await StopAsync(),
                                                () => IsScanning);
        ExportCommand = new DelegateCommand(
            async () => await ExportReportAsync(),
            () => SelectedReportItem != null);

        GenerateBugsCommand = new DelegateCommand(
            GenerateBugs,
            () => SelectedReportItem != null);

        AskAiCommand = new DelegateCommand(
            AskAiAnalysis,
            () => SelectedReportItem != null);


        TogglePasswordCommand = new DelegateCommand(() =>
        {
            IsPasswordVisible = !IsPasswordVisible;
        });

        // 构造函数中
        DAskAiCommand = new DelegateCommand<string>(ExecuteAskAi, _ => SelectedResult != null);
        CopyIssueInfoCommand = new DelegateCommand(ExecuteCopyIssueInfo, () => SelectedResult != null);
        SearchCveCommand = new DelegateCommand(ExecuteSearchCve, () => SelectedResult != null);


        ClearFilterCommand = new DelegateCommand(() =>
        {
            FilterText = ""; FilterSeverity = null; FilterHost = "";
        });
        ViewReportCommand = new DelegateCommand<GvmScanTask>(
            async t => await ViewReportAsync(t));
        DeleteTaskCommand = new DelegateCommand<GvmScanTask>(
            async t => await DeleteTaskAsync(t));

        SetModeUnixCommand = new DelegateCommand(() => ConnectMode = GvmConnectMode.UnixSocket);

        SetModeTcpCommand = new DelegateCommand(
            () => ConnectMode = GvmConnectMode.PlainTcp);

        SetModeTlsCommand = new DelegateCommand(
            () => ConnectMode = GvmConnectMode.Tls);

        ResetSocketPathCommand = new DelegateCommand(
            () => SocketPath = "/run/gvmd/gvmd.sock");

        SetSocketPathCommand = new DelegateCommand<string>(
            p => SocketPath = p ?? "/run/gvmd/gvmd.sock");

        TlsUseSysCaCommand = new DelegateCommand(() =>
        {
            TlsNoVerify = false;
            TlsCaFile = "";
            RaisePropertyChanged(nameof(TlsCaFileEmpty));
            RaisePropertyChanged(nameof(TlsCaFileAreaVisible));
        });

        TlsUseCaFileCommand = new DelegateCommand(() =>
        {
            TlsNoVerify = false;
            if (string.IsNullOrWhiteSpace(TlsCaFile))
                TlsCaFile = "/etc/ssl/certs/gvm-ca.pem";
            RaisePropertyChanged(nameof(TlsCaFileEmpty));
            RaisePropertyChanged(nameof(TlsCaFileAreaVisible));
        });

        TlsNoVerifyCommand = new DelegateCommand(() =>
        {
            TlsNoVerify = true;
            RaisePropertyChanged(nameof(TlsCaFileAreaVisible));
        });

        BrowseCaFileCommand = new DelegateCommand(() =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择 GVM CA 证书文件",
                Filter = "证书文件 (*.pem;*.crt;*.cer)|*.pem;*.crt;*.cer|所有文件|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                TlsCaFile = dlg.FileName;
                RaisePropertyChanged(nameof(TlsCaFileEmpty));
                RaisePropertyChanged(nameof(TlsCaFileAreaVisible));
            }
        });

        _gvm.OnTaskProgressUpdated += t =>
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                var ex = Tasks.FirstOrDefault(x => x.Id == t.Id);
                if (ex != null) { ex.Status = t.Status; ex.Progress = t.Progress; }
            });

        _ea.GetEvent<GvmQuickScanRequestEvent>().Subscribe(host =>
        {
            TargetHosts = host;
            TargetName = $"快速扫描_{host}";
            TaskName = $"快速扫描_{host}_{DateTime.Now:HHmm}";
            CreateNewTarget = true;
        }, ThreadOption.UIThread);


        // 在构造函数中注册：
        StartTaskCommand = new DelegateCommand<GvmScanTask>(
            async t => await StartExistingTaskAsync(t));

        StopTaskCommand2 = new DelegateCommand<GvmScanTask>(
            async t => await StopExistingTaskAsync(t));

        //  （追加到现有命令注册列表末尾）
        EditTaskCommand = new DelegateCommand<GvmScanTask>(
            t => EditTask(t),
            t => t?.Status == GvmTaskStatus.Done);   // 仅已完成

        ExportTaskCommand = new DelegateCommand<GvmScanTask>(
            async t => await ExportTaskAsync(t));

        ImportTaskCommand = new DelegateCommand(
            async () => await ImportTaskAsync());

        SetCreateNewTargetCommand = new DelegateCommand(() => CreateNewTarget = true);

        SetUseExistingTargetCommand = new DelegateCommand(() => CreateNewTarget = false);


        ViewTaskReportsCommand = new DelegateCommand<GvmScanTask>(
            async t => await LoadTaskReportsAsync(t));


        ShowCreateTargetPanelCommand = new DelegateCommand(() =>
        {
            _editingTargetId = "";
            EditTargetName = ""; EditTargetHosts = "";
            EditSelectedPortList = PortLists.FirstOrDefault(p => p.Id == GvmPortList.BuiltIn.AllIanaTcp);
            IsTargetFormVisible = true;
        });

        SaveTargetCommand = new DelegateCommand(async () => await SaveGvmTargetAsync());
        CancelTargetEditCommand = new DelegateCommand(() => IsTargetFormVisible = false);
        EditTargetCommand = new DelegateCommand<TargetDisplayItem>(t => PrepareEditTarget(t));
        DeleteTargetCommand = new DelegateCommand<TargetDisplayItem>(async t => await DeleteTargetAsync(t));

        LoadConfig();
    }

    #endregion

    #region 命令实现

    // --- 4. 方法实现 ---


    private async Task DeleteTargetAsync(TargetDisplayItem target)
    {
        if (target == null) return;
        var result = MessageBox.Show($"确定要删除目标 [{target.Name}] 吗？\n如果该目标已被任务关联，删除可能会失败。",
            "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            try
            {
                await _gvm.DeleteTargetAsync(target.Id, CancellationToken.None);
                LogService.Instance.AddLog("GVM", $"已删除目标: {target.Name}", "success");
                await RefreshAsync(); // 刷新列表
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("GVM", $"删除目标失败: {ex.Message}", "error");
            }
        }

    }


    private void ApplyTargetFilter()
    {
        FilteredTargets.Clear();
        var query = Targets.Select(t => new TargetDisplayItem
        {
            RawTarget = t,
            PortListName = PortLists.FirstOrDefault(p => p.Id == t.PortListId)?.Name ?? "默认端口"
        });

        if (!string.IsNullOrWhiteSpace(TargetFilterText))
        {
            query = query.Where(x => x.Name.Contains(TargetFilterText, StringComparison.OrdinalIgnoreCase)
                                  || x.Hosts.Contains(TargetFilterText, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var item in query) FilteredTargets.Add(item);
    }

    private void PrepareEditTarget(TargetDisplayItem item)
    {
        _editingTargetId = item.Id;
        EditTargetName = item.Name;
        EditTargetHosts = item.Hosts;
        EditSelectedPortList = PortLists.FirstOrDefault(p => p.Id == item.RawTarget.PortListId);
        IsTargetFormVisible = true;
    }

    private async Task SaveGvmTargetAsync()
    {
        if (string.IsNullOrWhiteSpace(EditTargetName) || string.IsNullOrWhiteSpace(EditTargetHosts)) return;

        try
        {
            var target = new GvmScanTarget
            {
                Id = _editingTargetId,
                Name = EditTargetName,
                Hosts = EditTargetHosts,
                PortListId = EditSelectedPortList?.Id ?? GvmPortList.BuiltIn.AllIanaTcp
            };

            if (string.IsNullOrEmpty(_editingTargetId))
            {
                await _gvm.CreateTargetAsync(target, CancellationToken.None);
                LogService.Instance.AddLog("GVM", "成功创建扫描目标", "success");
            }
            else
            {
                // 注意：GVM 的 GMP 协议修改目标通常需要重建或特定 modify_target 命令
                // 这里假设 Service 层有处理，或者先删后建
                LogService.Instance.AddLog("GVM", "修改目标功能取决于 GMP 权限", "info");
            }

            IsTargetFormVisible = false;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GVM", $"保存目标失败: {ex.Message}", "error");
        }
    }

    #region log


    /// <summary>页面日志上限（单一上限：原来 1000 与 500 两处打架，实际按 500 生效，1000 那段永远跑不到）。</summary>
    private const int MaxLogLines = 500;

    /// <summary>
    /// **写一行页面日志**（2026-11-20）。
    ///
    /// <para><b>为什么要统一入口</b>：这个日志区以前只接 SSH tail 的服务端日志，
    /// 而"连上了/建了目标/起了任务/进度 40%"这些**本次操作**的过程只写进全局 LogService ——
    /// 用户在"扫描实时日志"里一条都看不到。SSH 那儿还硬编码了 root/root，几乎必然连不上，
    /// 于是这个区域基本永远是空的，且失败**没有任何提示**。</para>
    ///
    /// <para>线程：调用方可能来自后台轮询或 SSH 读取线程，这里统一切 UI 线程。</para>
    /// </summary>
    public void AppendUiLog(string message, string? level = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        string color = ColorFor(level);

        void Add()
        {
            LiveLogs.Add(new GvmLogEntry { Timestamp = DateTime.Now, Message = message, Color = color });
            while (LiveLogs.Count > MaxLogLines) LiveLogs.RemoveAt(0);

            // 折叠状态下用户看不到日志，但标题里的行数要动 —— 否则"日志区没反应"。
            RaisePropertyChanged(nameof(LogHeaderText));
            if (level == "error") IsLogExpanded = true;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Add();
        else dispatcher.BeginInvoke(new Action(Add));
    }

    /// <summary>级别 → 颜色。抽成纯函数是为了可测：这段错了日志会整片同色，没人能一眼看出。</summary>
    internal static string ColorFor(string? level) => level switch
    {
        "error" => "#EF4444",
        "warning" => "#F59E0B",
        "success" => "#10B981",
        "debug" => "#6B7280",
        _ => "#DCDCDC",
    };

    /// <summary>按关键字猜级别（服务端日志没有级别字段，只能看文本）。</summary>
    private static string GuessLevel(string line)
    {
        string u = line.ToUpperInvariant();
        if (u.Contains("ERROR") || u.Contains("FAILED") || u.Contains("CRITICAL")) return "error";
        if (u.Contains("WARNING") || u.Contains("TIMEOUT")) return "warning";
        if (u.Contains("INFO") || u.Contains("SUCCESS")) return "success";
        if (u.Contains("DEBUG") || u.Contains("NVT")) return "debug";
        return "info";
    }

    /// <summary>
    /// 启动服务端日志流（**可选能力**，2026-11-20 重写）。
    ///
    /// <para>三条改动：</para>
    /// <list type="number">
    /// <item>**不再硬编码 root/root** —— 原来是 `StartStreamingAsync(Host, "root", "root")`，
    /// 只有恰好 root 口令也是 root 的机器才连得上，其余全部静默失败。
    /// 现在从配置读 `SshUser/SshPassword/SshLogPath`，没配就**明确写一行"未启用"**。</item>
    /// <item>失败要**看得见**：连不上时往页面日志写一行错误（原来只进全局日志）。</item>
    /// <item>去掉双重调度：回调里只调 AppendUiLog（它内部统一切线程），
    /// 原来外层 BeginInvoke + AddLogToUi 内层又 BeginInvoke，日志顺序会乱。</item>
    /// </list>
    /// </summary>
    private async Task StartLiveLogsAsync()
    {
        if (_logStreamerRunning) return;

        var cfg = _storage.ConfigModel?.GvmConfig;
        string sshUser = cfg?.SshUser ?? "";
        string sshPass = cfg?.SshPassword ?? "";
        string logPath = string.IsNullOrWhiteSpace(cfg?.SshLogPath)
            ? "/var/log/gvm/ospd-openvas.log"
            : cfg!.SshLogPath;

        if (string.IsNullOrWhiteSpace(sshUser) || string.IsNullOrWhiteSpace(sshPass))
        {
            AppendUiLog("服务端日志流未启用（未配置 SSH 账号）：下面是本次操作日志。", "warning");
            AppendUiLog("要看 ospd-openvas.log，请在 GVM 配置里填 SSH 账号/口令与日志路径。", "debug");
            return;
        }

        _logStreamer.OnLogReceived += line => AppendUiLog(line, GuessLevel(line));
        _logStreamerRunning = true;

        try
        {
            AppendUiLog($"正在连接服务端日志流 {sshUser}@{Host}:{logPath} …", "debug");
            await _logStreamer.StartStreamingAsync(Host, sshUser, sshPass, logPath);
            AppendUiLog("服务端日志流已连接。", "success");
        }
        catch (Exception ex)
        {
            _logStreamerRunning = false;
            AppendUiLog($"服务端日志流不可用：{ex.Message}", "error");
            AppendUiLog("不影响扫描本身；下面就只看本次操作日志。", "warning");
        }
    }

    /// <summary>停止日志流（停止扫描、断开连接、页面销毁时都要调，否则 SSH 会一直挂着）。</summary>
    public void StopLiveLogs()
    {
        try { _logStreamer.Stop(); } catch { }
        _logStreamerRunning = false;
    }


    #endregion

    private async Task OnSelectedTaskChangedAsync()
    {
        TaskReports.Clear();
        SelectedReportItem = null;

        if (_selectedTask == null || !IsConnected) return;

        try
        {
            ScanStatus = "正在加载报告列表...";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

            var reportIds = await _gvm.GetTaskReportIdsAsync(_selectedTask.Id, cts.Token);

            if (!reportIds.Any() && !string.IsNullOrEmpty(_selectedTask.ReportId))
                reportIds = new List<string> { _selectedTask.ReportId };

            foreach (var reportId in reportIds)
            {
                try
                {
                    var report = await _gvm.GetReportAsync(reportId, cts.Token);
                    TaskReports.Add(report);
                }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("GvmScanView",
                        $"加载报告 {reportId} 失败: {ex.Message}", "warning");
                }
            }

            if (TaskReports.Any())
            {
                SelectedReportItem = TaskReports.First();
                ScanStatus = $"已加载 {TaskReports.Count} 份报告";
            }
            else
            {
                ScanStatus = "该任务暂无报告";
            }
        }
        catch (Exception ex)
        {
            ScanStatus = $"加载报告失败: {ex.Message}";
        }
    }

    private async Task LoadTaskReportsAsync(GvmScanTask task)
    {
        if (task == null || task.ReportCount == 0) return;

        SelectedTabIndex = 3;
        TaskReports.Clear();
        ScanStatus = "正在加载报告列表...";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

            // 先获取该任务的所有报告 ID
            var reportIds = await _gvm.GetTaskReportIdsAsync(task.Id, cts.Token);

            foreach (var reportId in reportIds)
            {
                try
                {
                    var report = await _gvm.GetReportAsync(reportId, cts.Token);
                    TaskReports.Add(report);
                }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("GvmScanView",
                        $"加载报告 {reportId} 失败: {ex.Message}", "warning");
                }
            }

            if (TaskReports.Any())
            {
                SelectedReportItem = TaskReports.First();
                ScanStatus = $"已加载 {TaskReports.Count} 份报告";
            }
            else
            {
                ScanStatus = "该任务暂无报告";
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GvmScanView",
                $"加载报告列表失败: {ex.Message}", "error");
        }
    }

    private void EditTask(GvmScanTask task)
    {
        if (task == null || task.Status != GvmTaskStatus.Done) return;

        // 填充任务名（追加 _重跑 避免同名冲突）
        TaskName = $"{task.Name}_重跑_{DateTime.Now:MMdd_HHmm}";

        // 优先"使用已有目标"，因为目标已在 GVM 中存在
        CreateNewTarget = false;

        // 从 Targets 列表中找到对应目标并选中
        var target = Targets.FirstOrDefault(t => t.Id == task.TargetId);
        if (target != null)
            SelectedTarget = target;

        // 还原扫描配置
        var config = ScanConfigs.FirstOrDefault(c => c.Id == task.ScanConfigId);
        if (config != null) SelectedConfig = config;

        // 还原扫描器
        var scanner = Scanners.FirstOrDefault(s => s.Id == task.ScannerId);
        if (scanner != null) SelectedScanner = scanner;

        // 切换到扫描Tab（index=1）
        SelectedTabIndex = 1;

        LogService.Instance.AddLog("GvmScanView",
            $"已加载任务 [{task.Name}] 到扫描Tab，可直接启动重跑", "info");
    }


    //  ExportTaskAsync：将任务配置序列化为 .gvmtask JSON
    private async Task ExportTaskAsync(GvmScanTask task)
    {
        if (task == null) return;

        try
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出 GVM 扫描任务",
                Filter = "GVM 任务文件 (*.gvmtask)|*.gvmtask|JSON 文件 (*.json)|*.json",
                FileName = $"gvmtask_{task.Name}_{DateTime.Now:yyMMdd}"
                               .Replace(' ', '_')
            };
            if (dlg.ShowDialog() != true) return;

            // 尝试获取目标详情（Hosts 字段）
            string hosts = "";
            string portListId = GvmPortList.BuiltIn.AllIanaTcp;
            string portListName = "";
            var existingTarget = Targets.FirstOrDefault(t => t.Id == task.TargetId);
            if (existingTarget != null)
            {
                hosts = existingTarget.Hosts;
                portListId = existingTarget.PortListId;
                portListName = PortLists.FirstOrDefault(p => p.Id == portListId)?.Name ?? "";
            }

            var export = new GvmTaskExport
            {
                TaskId = task.Id,
                TaskName = task.Name,
                TaskComment = task.Comment,
                TargetId = task.TargetId,
                TargetName = task.TargetName,
                TargetHosts = hosts,
                PortListId = portListId,
                PortListName = portListName,
                ScanConfigId = task.ScanConfigId,
                ScanConfigName = task.ScanConfigName,
                ScannerId = task.ScannerId,
                ScannerName = task.ScannerName,
                LastReportId = task.ReportId,
                LastStatus = task.Status,
            };

            string json = Newtonsoft.Json.JsonConvert.SerializeObject(
                export, Newtonsoft.Json.Formatting.Indented);
            await File.WriteAllTextAsync(dlg.FileName, json, Encoding.UTF8);

            LogService.Instance.AddLog("GvmScanView",
                $"任务已导出: {dlg.FileName}", "success");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GvmScanView",
                $"导出任务失败: {ex.Message}", "error");
        }
    }


    //  ImportTaskAsync：从 .gvmtask 文件还原配置到扫描Tab
    private async Task ImportTaskAsync()
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "导入 GVM 扫描任务",
                Filter = "GVM 任务文件 (*.gvmtask)|*.gvmtask|JSON 文件 (*.json)|*.json"
            };
            if (dlg.ShowDialog() != true) return;

            string json = await File.ReadAllTextAsync(dlg.FileName, Encoding.UTF8);
            var export = Newtonsoft.Json.JsonConvert.DeserializeObject<GvmTaskExport>(json);
            if (export == null)
            {
                LogService.Instance.AddLog("GvmScanView", "任务文件格式无效", "error");
                return;
            }

            // ── 还原任务名 ────────────────────────────────────────
            TaskName = $"{export.TaskName}_导入_{DateTime.Now:MMdd_HHmm}";

            // ── 还原扫描配置 ──────────────────────────────────────
            var config = ScanConfigs.FirstOrDefault(c => c.Id == export.ScanConfigId)
                      ?? ScanConfigs.FirstOrDefault(c => c.Name == export.ScanConfigName)
                      ?? ScanConfigs.FirstOrDefault();
            if (config != null) SelectedConfig = config;

            // ── 还原扫描器 ────────────────────────────────────────
            var scanner = Scanners.FirstOrDefault(s => s.Id == export.ScannerId)
                       ?? Scanners.FirstOrDefault(s => s.Name == export.ScannerName)
                       ?? Scanners.FirstOrDefault();
            if (scanner != null) SelectedScanner = scanner;

            // ── 还原目标 ──────────────────────────────────────────
            //  优先找已有目标（按 ID 精确匹配，再按名称模糊匹配）
            var existingTarget = Targets.FirstOrDefault(t => t.Id == export.TargetId)
                              ?? Targets.FirstOrDefault(t => t.Name == export.TargetName);

            if (existingTarget != null)
            {
                // 已有目标 → 直接复用
                CreateNewTarget = false;
                SelectedTarget = existingTarget;
                LogService.Instance.AddLog("GvmScanView",
                    $"已找到同名目标 [{existingTarget.Name}]，已切换为使用已有目标", "info");
            }
            else
            {
                // 没有已有目标 → 创建新目标，回填 Hosts
                CreateNewTarget = true;
                TargetName = export.TargetName;
                TargetHosts = export.TargetHosts;

                var portList = PortLists.FirstOrDefault(p => p.Id == export.PortListId)
                            ?? PortLists.FirstOrDefault(p => p.Name == export.PortListName)
                            ?? PortLists.FirstOrDefault();
                if (portList != null) SelectedPortList = portList;
            }

            // ── 切换到扫描Tab ─────────────────────────────────────
            SelectedTabIndex = 1;

            LogService.Instance.AddLog("GvmScanView",
                $"任务导入成功: {export.TaskName}（来自 {export.ExportedAt:yyyy-MM-dd HH:mm}）",
                "success");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GvmScanView",
                $"导入任务失败: {ex.Message}", "error");
        }
    }

    private async Task StartExistingTaskAsync(GvmScanTask task)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            string reportId = await _gvm.StartTaskAsync(task.Id, cts.Token);
            if (!string.IsNullOrEmpty(reportId))
            {
                _activeScanTaskId = task.Id;
                LogService.Instance.AddLog("GvmScanView",
                    $"任务已启动: {task.Name}", "success");
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GvmScanView",
                $"启动任务失败: {ex.Message}", "error");
        }
    }

    private async Task StopExistingTaskAsync(GvmScanTask task)
    {
        try
        {
            await _gvm.StopTaskAsync(task.Id, CancellationToken.None);
            LogService.Instance.AddLog("GvmScanView",
                $"任务已停止: {task.Name}", "warning");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GvmScanView",
                $"停止任务失败: {ex.Message}", "error");
        }
    }

    // ── 连接 ──────
    private async Task ConnectAsync()
    {
        ConnStatus = "● 连接中...";
        ConnColor = "#F97316";

        var cfg = new GvmConfig
        {
            // 根据模式决定 Host 是否为空（空 → Unix Socket 分支）
            Host = ConnectMode == GvmConnectMode.UnixSocket
                ? ""
                : Host.Trim(),

            Port = Port,
            Username = GvmUser,
            Password = GvmPass,
            UseTls = ConnectMode == GvmConnectMode.Tls,
            TlsNoVerify = TlsNoVerify,
            TlsCaFile = TlsCaFile.Trim(),
            SocketPath = SocketPath.Trim(),

            // ★ 2026-11-19：接入方式随界面走。GSA 用 GsaPort（9392），不从 Port 取 ——
            //   混用会"连得上但命令全失败"（连的是 gsad 的 9392 却以为是 gvmd 的 9390）。
            AccessMode = AccessMode,
            GsaPort = GsaPort > 0 ? GsaPort : 9392,
        };

        AppendUiLog($"连接 {cfg.Host}:{(cfg.AccessMode == GvmAccessMode.Gsa ? cfg.GsaPort : cfg.Port)}"
                    + $"（{cfg.AccessMode}，用户 {cfg.Username}）…", "debug");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var (ok, err) = await _gvm.ConnectAndAuthAsync(cfg, cts.Token);

        if (ok)
        {
            IsConnected = true;
            ConnStatus = "已连接";
            ConnColor = "#10B981";
            GvmVersion = await _gvm.GetVersionAsync(cts.Token);
            AppendUiLog($"连接成功：{_gvm.ActiveMode} 接入，协议 {GvmVersion}", "success");
            await RefreshAsync();
            SaveConfig();
        }
        else
        {
            IsConnected = false;
            ConnStatus = "连接失败";
            ConnColor = "#EF4444";
            LogService.Instance.AddLog("GvmScanView", $"连接失败: {err}", "error");

            // 页面上要看得见：原来失败只写全局日志，用户只看到"连接失败"三个字，
            // 不知道是端口不通、口令错还是 gsad 不认这个接入方式。
            AppendUiLog($"连接失败：{err}", "error");
        }
    }

    private async Task DisconnectAsync()
    {
        // 先停日志流：不断开的话 SSH 会一直挂着（tail -f 进程留在服务端）
        StopLiveLogs();

        await _gvm.DisconnectAsync();
        IsConnected = false;
        ConnStatus = "未连接";
        ConnColor = "#EF4444";
        ScanConfigs.Clear(); Scanners.Clear(); PortLists.Clear();
        Targets.Clear(); Tasks.Clear();

        AppendUiLog("已断开 GVM 连接。", "warning");
    }

    // ── 刷新元数据 
    private async Task RefreshAsync()
    {
        if (!IsConnected) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

            // 扫描配置
            var configs = await _gvm.GetScanConfigsAsync(cts.Token);
            ScanConfigs.Clear();
            configs.ForEach(c => ScanConfigs.Add(c));
            SelectedConfig =
                ScanConfigs.FirstOrDefault(c => c.Id == GvmScanConfig.BuiltIn.FullAndFast)
                ?? ScanConfigs.FirstOrDefault();

            // 扫描器
            var scanners = await _gvm.GetScannersAsync(cts.Token);
            Scanners.Clear();
            scanners.ForEach(s => Scanners.Add(s));
            SelectedScanner =
                Scanners.FirstOrDefault(s => s.Id == GvmScanner.BuiltIn.OpenVas)
                ?? Scanners.FirstOrDefault();

            // 端口列表
            var portLists = await _gvm.GetPortListsAsync(cts.Token);
            PortLists.Clear();
            portLists.ForEach(p => PortLists.Add(p));
            SelectedPortList =
                PortLists.FirstOrDefault(p => p.Id == GvmPortList.BuiltIn.AllIanaTcp)
                ?? PortLists.FirstOrDefault();

            // 目标
            var targets = await _gvm.GetTargetsAsync(cts.Token);
            Targets.Clear();
            targets.ForEach(t => Targets.Add(t));
            ApplyTargetFilter();
            // 任务列表
            var tasks = await _gvm.GetTasksAsync(cts.Token);
            Tasks.Clear();
            tasks.OrderByDescending(t => t.CreatedAt)
                 .ToList()
                 .ForEach(t => Tasks.Add(t));

            LogService.Instance.AddLog("GvmScanView",
                $"已刷新: {configs.Count} 配置 / {scanners.Count} 扫描器 / " +
                $"{portLists.Count} 端口列表 / {targets.Count} 目标 / {tasks.Count} 任务",
                "info");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GvmScanView", $"刷新失败: {ex.Message}", "error");
        }
    }

    // ── 启动扫描 ──
    private async Task StartScanAsync()
    {
        if (!IsConnected) return;

        IsScanning = true;
        ScanProgress = 0;
        ScanStatus = "准备扫描任务...";
        _cts = new CancellationTokenSource();

        try
        {
            string targetId;
            if (CreateNewTarget)
            {
                if (string.IsNullOrWhiteSpace(TargetHosts))
                { ScanStatus = "❌ 请输入目标 IP / CIDR"; return; }

                // ✅ 修复：先查找是否已存在同名目标，存在则直接复用
                ScanStatus = "检查扫描目标...";
                using var cts0 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var existing = await _gvm.GetTargetsAsync(cts0.Token);
                var found = existing.FirstOrDefault(t =>
                    t.Name.Equals(TargetName.Trim(), StringComparison.OrdinalIgnoreCase));

                if (found != null)
                {
                    targetId = found.Id;
                    LogService.Instance.AddLog("GvmScanView",
                        $"复用已有目标: {found.Name} [{targetId}]", "info");
                }
                else
                {
                    ScanStatus = "创建扫描目标...";
                    targetId = await _gvm.CreateTargetAsync(new GvmScanTarget
                    {
                        Name = TargetName.Trim(),
                        Hosts = TargetHosts.Trim(),
                        PortListId = SelectedPortList?.Id ?? GvmPortList.BuiltIn.AllIanaTcp,
                        Comment = $"TestStudio 创建 {DateTime.Now:yyyy-MM-dd HH:mm}"
                    }, _cts.Token);
                }
            }
            else
            {
                if (SelectedTarget == null)
                { ScanStatus = "❌ 请选择扫描目标"; return; }
                targetId = SelectedTarget.Id;
            }

            string configId = SelectedConfig?.Id ?? GvmScanConfig.BuiltIn.FullAndFast;
            string scannerId = SelectedScanner?.Id ?? GvmScanner.BuiltIn.OpenVas;

            ScanStatus = "创建扫描任务...";
            string taskId = await _gvm.CreateTaskAsync(
                TaskName.Trim(), targetId, configId,
                $"TestStudio 自动创建 - {DateTime.Now:yyyy-MM-dd HH:mm}",
                scannerId, _cts.Token);

            _activeScanTaskId = taskId;
            AppendUiLog($"任务已就绪：{TaskName}（taskId={taskId}，目标={targetId}）", "info");

            ScanStatus = "启动扫描...";
            string firstReportId = await _gvm.StartTaskAsync(taskId, _cts.Token);

            // ★ 2026-11-20：gsad 27 的 start_task 常常只回 action_result（不带 report_id），
            //   旧代码据此判"启动失败"直接 return —— 而任务其实已经在跑。
            //   现在 report_id 为空不算失败，交给轮询去确认状态。
            if (string.IsNullOrEmpty(firstReportId))
                AppendUiLog("已提交启动（服务端未返回新报告 ID，交给轮询确认状态）。", "debug");
            else
                AppendUiLog($"扫描已启动，本次报告 {firstReportId}", "success");

            ScanStatus = "扫描进行中...";
            LogService.Instance.AddLog("GvmScanView",
                $"GVM 扫描已启动: {TaskName} [taskId={taskId}]", "success");

            await StartLiveLogsAsync();

            await PollProgressAsync(taskId, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            ScanStatus = "⏹ 扫描已手动停止";
            LogService.Instance.AddLog("GvmScanView", "扫描已取消", "warning");
            AppendUiLog("扫描已取消（已跑完的部分仍然有效，报告里会写「中途停止」）。", "warning");
        }
        catch (Exception ex)
        {
            ScanStatus = $"❌ 扫描异常: {ex.Message}";
            LogService.Instance.AddLog("GvmScanView", $"扫描异常: {ex.Message}", "error");
            AppendUiLog($"扫描异常：{ex.Message}", "error");
        }
        finally
        {
            // 扫描结束（无论成功/失败/取消）都要收起日志流
            StopLiveLogs();

            IsScanning = false;
            await RefreshAsync();
        }
    }
    
    private async Task PollProgressAsync(string taskId, CancellationToken token)
    {
        const int PollMs = 8_000;
        const int MaxMin = 180;

        for (int elapsed = 0; elapsed < MaxMin * 60_000; elapsed += PollMs)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(PollMs, token);

            var task = await _gvm.GetTaskStatusAsync(taskId, token);
            ScanProgress = task.Progress;
            ScanStatus = $"扫描中... {task.Progress}%  [{task.StatusLabel}]";

            LogService.Instance.AddLog("GvmScanView",
                $"进度: {task.Progress}% — {task.StatusLabel}", "info");

            // 页面日志：这是用户最想看的一行（原来只有全局日志里有）
            AppendUiLog(task.ReportIsFromPreviousRun
                    ? $"任务进行中（读到的是上一次的报告 {task.ReportId}，不代表本次已完成）"
                    : $"进度 {task.Progress}% — {task.StatusLabel}",
                task.Status is GvmTaskStatus.Failed or GvmTaskStatus.Interrupted ? "error" : "info");

            if (task.Status is GvmTaskStatus.Done
                            or GvmTaskStatus.Stopped
                            or GvmTaskStatus.Failed
                            or GvmTaskStatus.Interrupted)
            {
                // PollProgressAsync 中扫描完成后
                if (task.Status == GvmTaskStatus.Done && !string.IsNullOrEmpty(task.ReportId))
                {
                    ScanStatus = "正在加载报告...";
                    ScanProgress = 100;

                    var report = await _gvm.GetReportAsync(task.ReportId, token);

                    // 设置选中任务（不触发重复加载，手动填充）
                    _selectedTask = Tasks.FirstOrDefault(t => t.Id == taskId);
                    RaisePropertyChanged(nameof(SelectedTask));

                    TaskReports.Clear();
                    TaskReports.Add(report);
                    SelectedReportItem = report;

                    ScanStatus = $"✅ 扫描完成 — 发现 {report.TotalCount} 个安全问题";

                    LogService.Instance.AddLog("GvmScanView",
                        $"扫描完成 | 危急:{report.CriticalCount} 高:{report.HighCount} " +
                        $"中:{report.MediumCount} 低:{report.LowCount}", "success");

                    SaveReportJson(report);
                    _ea.GetEvent<GvmScanCompletedEvent>().Publish(report);
                }
                else
                {
                    ScanStatus = $"扫描{task.StatusLabel}";
                }
                break;
            }
        }
    }

    private async Task StopAsync()
    {
        AppendUiLog("正在停止扫描…", "warning");

        try
        {
            if (!string.IsNullOrEmpty(_activeScanTaskId))
            {
                bool ok = await _gvm.StopTaskAsync(_activeScanTaskId, CancellationToken.None);
                AppendUiLog(ok ? "服务端已接受停止请求。" : "服务端未接受停止请求（任务可能已结束）。",
                            ok ? "info" : "warning");
            }
        }
        catch (Exception ex)
        {
            AppendUiLog($"停止请求失败：{ex.Message}", "error");
        }

        // 日志流要一起停：不停的话 tail -f 会一直挂在服务端
        StopLiveLogs();
        _cts.Cancel();
    }

    // ── 查看历史报告 
    private async Task ViewReportAsync(GvmScanTask task)
    {
        if (task == null) return;
        SelectedTask = task;  // 触发自动加载
        SelectedTabIndex = 3; // 切到报告 tab
    }

    private async Task DeleteTaskAsync(GvmScanTask task)
    {
        await _gvm.DeleteTaskAsync(task.Id, CancellationToken.None);
        Application.Current.Dispatcher.Invoke(() => Tasks.Remove(task));
    }

    // ── 过滤漏洞
    private void ApplyFilter()
    {
        FilteredResults.Clear();
        if (Report == null) return;

        // ✅ 修复：每次 Report 变化时重建主机过滤列表
        var newHosts = new[] { "全部主机" }
            .Concat(Report.Results
                .Select(r => r.Host)
                .Where(h => !string.IsNullOrEmpty(h))
                .Distinct()
                .OrderBy(h => h))
            .ToList();

        if (!newHosts.SequenceEqual(HostFilterItems))
        {
            HostFilterItems = newHosts;
            RaisePropertyChanged(nameof(HostFilterItems));
            // 重置主机过滤器到"全部主机"
            if (!HostFilterItems.Contains(_filterHost))
                _filterHost = "全部主机";
        }

        var q = Report.Results.AsEnumerable();

        if (FilterSeverity.HasValue)
            q = q.Where(r => r.Severity == FilterSeverity.Value);

        if (!string.IsNullOrWhiteSpace(_filterHost) && _filterHost != "全部主机")
            q = q.Where(r => r.Host.Contains(_filterHost, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(FilterText))
            q = q.Where(r =>
                r.NvtName.Contains(FilterText, StringComparison.OrdinalIgnoreCase) ||
                r.CveIds.Contains(FilterText, StringComparison.OrdinalIgnoreCase) ||
                r.Description.Contains(FilterText, StringComparison.OrdinalIgnoreCase));

        foreach (var r in q.OrderByDescending(x => x.SeverityScore))
            FilteredResults.Add(r);
    }

    // ── 导出报告
    private async Task ExportReportAsync()
    {
        var report = SelectedReportItem ?? Report;
        if (report == null) return;

        try
        {
            var p = _appContext.CurrentProductModel;
            var v = _appContext.CurrentVersionModel;
            var dir = _storage.GetFolder(p.ProductName, v.VersionNumber, FolderCategory.TestReports);

            string taskLabel = string.IsNullOrEmpty(report.TaskName) ? "GVM" : report.TaskName;
            string name = $"{p.ProductName}_{v.VersionNumber}_{taskLabel}_{report.ScanStart:yyMMdd_HHmm}"
                              .Replace(' ', '_');
            string htmlPath = Path.Combine(dir, $"{name}.html");
            string mdPath = Path.Combine(dir, $"{name}.md");

            await File.WriteAllTextAsync(htmlPath, BuildHtmlReport(report), Encoding.UTF8);
            await File.WriteAllTextAsync(mdPath, BuildMarkdownReport(report), Encoding.UTF8);

            LogService.Instance.AddLog("GvmScanView",
                $"报告已导出: {htmlPath}（{report.TotalCount} 个漏洞）", "success");
            Process.Start(new ProcessStartInfo(htmlPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GvmScanView", $"导出失败: {ex.Message}", "error");
        }
    }

    // ── 生成 Bug
    private void GenerateBugs()
    {

        var productName = _appContext.CurrentProductModel.ProductName;
        var version = _appContext.CurrentVersionModel.VersionNumber;

        var report = SelectedReportItem;
        if (report == null)
        {
            LogService.Instance.AddLog("GvmScanView", "请先在报告列表中选择一份报告", "warning");
            return;
        }

        if (!report.Results.Any())
        {
            LogService.Instance.AddLog("GvmScanView",
                "当前选中报告无漏洞结果，请确认报告已正确加载", "warning");
            return;
        }

        int count = 0;
        foreach (var v in report.Results.Where(r => r.Severity >= GvmSeverity.High))
        {
            _storage.SaveBug(VulnToBug(v, report,productName,version));
            count++;
        }

        if (count > 0)
        {
            _ea.GetEvent<RefreshExplorerEvent>().Publish();
            LogService.Instance.AddLog("GvmScanView",
                $"已从报告 [{report.TaskName} {report.ScanStart:MM-dd HH:mm}] 生成 {count} 个安全 Bug",
                "success");
        }
        else
        {
            LogService.Instance.AddLog("GvmScanView",
                "当前选中报告无高危及以上漏洞，未生成 Bug", "info");
        }
    }

    private TestBug VulnToBug(GvmNvtResult v, GvmScanReport r,string productName, string version) => new()
    {
        Id = $"SEC-{DateTime.Now:yyMMdd_HHmmss}",
        Name = $"[安全漏洞] {v.NvtName} @ {v.Host}:{v.Port}",
        ActualResult =
        $"发现安全漏洞: {v.NvtName}\n主机: {v.Host} | 端口: {v.Port}\n" +
        $"CVSS: {v.SeverityScore:F1} ({v.SeverityLabel}) | CVE: {v.CveIds}",
        ExpectedResult = "目标主机不存在此漏洞",
        StepsToReproduce =
        $"1. 使用 GVM/OpenVAS 扫描 {v.Host}\n" +
        $"2. NVT OID: {v.NvtOid}\n" +
        $"3. 漏洞家族: {v.NvtFamily}\n\n{v.Description}",
        StackTrace =
        $"漏洞详情:\n{v.Description}\n\n修复建议:\n{v.Solution}\n\n证据:\n{v.Evidence}",
        Product = r.TaskName,
        Module = $"安全扫描 - {v.NvtFamily}",
        Severity = v.Severity >= GvmSeverity.Critical ? BugSeverity.Critical : BugSeverity.High,
        Priority = v.Severity >= GvmSeverity.High ? 1 : 2,
        Status = BugStatus.Active,
        CreatedBy = "GVM 自动化扫描",
        AssignedTo = _storage.ConfigModel.ZenTaoConfig.ZenDaoUser,
        ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        LastModifiedDate = DateTime.Now,
        ProductName = productName,
        Version = version,
    };

    #region AskAi
    private void AskAiAnalysis()
    {
        var report = SelectedReportItem ?? Report;
        if (report == null) return;

        _ea.GetEvent<OpenAiChatPanelEvent>().Publish();

        string prompt =
            $"## GVM 安全扫描报告分析\n\n" +
            $"**任务:** {report.TaskName}\n" +
            $"**扫描时间:** {report.ScanStart:yyyy-MM-dd HH:mm} → {report.ScanEnd:yyyy-MM-dd HH:mm}\n" +
            $"**主机:** {string.Join(", ", report.ScannedHosts)}\n" +
            $"**总体风险:** {report.RiskLevel} (CVSS Max: {report.MaxScore:F1})\n\n" +
            $"**漏洞统计:** 危急:{report.CriticalCount} 高危:{report.HighCount} " +
            $"中危:{report.MediumCount} 低危:{report.LowCount}\n\n" +
            $"**前 5 高危漏洞:**\n" +
            string.Join("\n", report.Results
                .OrderByDescending(r => r.SeverityScore).Take(5)
                .Select(r =>
                    $"- [{r.SeverityLabel} CVSS:{r.SeverityScore:F1}] {r.NvtName} " +
                    $"@ {r.Host}:{r.Port} | {r.CveIds}")) +
            "\n\n请分析此次扫描结果，列出最紧迫的修复项并给出优先级建议。";

        _ea.GetEvent<AskAiEvent>().Publish(prompt);
    }

    private async void ExecuteAskAi(string? mode)
    {
        if (SelectedResult == null) return;
        _ea.GetEvent<OpenAiChatPanelEvent>().Publish();


        var prompt = mode switch
        {
            "explain" => BuildExplainPrompt(SelectedResult),
            "fix" => BuildFixPrompt(SelectedResult),
            "impact" => BuildImpactPrompt(SelectedResult),
            "poc" => BuildPocPrompt(SelectedResult),
            _ => BuildExplainPrompt(SelectedResult)
        };
        _ea.GetEvent<AskAiEvent>().Publish(prompt);

        // 调用 AI 服务（流式输出）

    }

    private string BuildExplainPrompt(GvmNvtResult issue)
    {
        return $"""
        你是一位 Web 应用安全专家。请用中文详细解释以下漏洞：

        漏洞名称: {issue.NvtName}
        严重等级: {issue.Severity}
        漏洞端口: {issue.Port}
        漏洞类型: {issue.NvtFamily}
        CVSS 评分: {issue.CvssVector}
        描述: {issue.Description}

        请从以下角度分析：
        1. 这个漏洞的原理是什么？攻击者如何利用它？
        2. 在真实场景中可能造成什么危害？
        3. 与哪些 CWE/OWASP Top 10 分类相关？
        """;
    }

    private string BuildFixPrompt(GvmNvtResult issue)
    {
        return $"""
        你是一位 Web 应用安全专家。请针对以下漏洞提供详细的修复方案：

        漏洞名称: {issue.NvtName}
        漏洞端口: {issue.Port}
        漏洞类型: {issue.NvtFamily}
        当前修复建议: {issue.Solution}

        请提供：
        1. 根本原因分析
        2. 具体代码层面的修复方案（给出示例代码）
        3. 配置层面的加固建议
        4. 修复后的验证方法
        """;
    }

    private string BuildImpactPrompt(GvmNvtResult issue)
    {
        return $"""
        你是一位 Web 应用安全专家。请评估以下漏洞的影响范围：

        漏洞名称: {issue.NvtName}
        CVSS 评分: {issue.CvssVector}
        漏洞端口: {issue.Port}
        描述: {issue.Description}

        请分析：
        1. 机密性影响（数据泄露的可能性和范围）
        2. 完整性影响（数据被篡改的可能性）
        3. 可用性影响（服务中断的可能性）
        4. 攻击复杂度和先决条件
        5. 结合业务场景的实际风险评级建议
        """;
    }

    private string BuildPocPrompt(GvmNvtResult issue)
    {
        return $"""
        你是一位 Web 应用安全测试专家。请为以下漏洞生成安全验证测试用例（仅用于授权测试）：

        漏洞名称: {issue.NvtName}
        漏洞端口: {issue.Port}
        漏洞类型: {issue.NvtFamily}

        请提供：
        1. 手动验证步骤
        2. 使用 curl 或 Python requests 的自动化验证脚本
        3. 预期的漏洞触发响应特征
        4. 安全测试注意事项
        """;
    }

    private void ExecuteCopyIssueInfo()
    {
        if (SelectedResult == null) return;

        var info = $"""
        漏洞: {SelectedResult.NvtName}
        等级: {SelectedResult.Severity}
        端口: {SelectedResult.Port}
        类型: {SelectedResult.NvtFamily}
        CVSS: {SelectedResult.CvssVector}
        描述: {SelectedResult.Description}
        修复: {SelectedResult.Solution}
        """;

        Clipboard.SetText(info);
    }

    private void ExecuteSearchCve()
    {
        if (SelectedResult == null) return;
        var query = Uri.EscapeDataString(SelectedResult.CveIds);
        Process.Start(new ProcessStartInfo
        {
            FileName = $"https://cve.mitre.org/cgi-bin/cvekey.cgi?keyword={query}",
            UseShellExecute = true
        });
    }

    #endregion

    // ── 工具方法
    private void SaveReportJson(GvmScanReport report)
    {
        try
        {
            var p = _appContext.CurrentProductModel;
            var v = _appContext.CurrentVersionModel;
            var dir = _storage.GetFolder(p.ProductName, v.VersionNumber, FolderCategory.TestReports);
            File.WriteAllText(
                Path.Combine(dir, $"gvm_{DateTime.Now:yyMMdd_HHmm}.json"),
                Newtonsoft.Json.JsonConvert.SerializeObject(
                    report, Newtonsoft.Json.Formatting.Indented));
        }
        catch { /* 静默失败，不影响扫描流程 */ }
    }

    private void LoadConfig()
    {
        try
        {
            var cfg = _storage.ConfigModel.GvmConfig;
            if (cfg == null) return;

            Host = cfg.Host;
            Port = cfg.Port;
            GvmUser = cfg.Username;
            GvmPass = cfg.Password;
            SocketPath = string.IsNullOrEmpty(cfg.SocketPath)
                ? "/run/gvmd/gvmd.sock"
                : cfg.SocketPath;
            TlsNoVerify = cfg.TlsNoVerify;
            TlsCaFile = cfg.TlsCaFile ?? "";

            // 接入方式（旧配置没有这两个字段 → 默认 GSA/9392）
            AccessModeIndex = cfg.AccessMode switch
            {
                Core.Models.GvmAccessMode.Gmp => 1,
                Core.Models.GvmAccessMode.Auto => 2,
                _ => 0,
            };
            GsaPort = cfg.GsaPort > 0 ? cfg.GsaPort : 9392;

            // 根据配置还原模式
            //ConnectMode = string.IsNullOrWhiteSpace(cfg.Host)
            //    ? GvmConnectMode.UnixSocket
            //    : cfg.UseTls
            //        ? GvmConnectMode.Tls
            //        : GvmConnectMode.PlainTcp;

            //ConnectAsync();
        }
        catch { }
    }

    private void SaveConfig()
    {
        try
        {
            _storage.ConfigModel.GvmConfig = new GvmConfig
            {
                Host = Host,
                Port = Port,
                Username = GvmUser,
                Password = GvmPass,
                UseTls = ConnectMode == GvmConnectMode.Tls,
                TlsNoVerify = TlsNoVerify,
                TlsCaFile = TlsCaFile,
                SocketPath = SocketPath,
                AccessMode = AccessMode,
                GsaPort = GsaPort,
            };
            _storage.SaveAppConfig();
        }
        catch { }
    }

    // ── 报告 ─
    private static string BuildHtmlReport(GvmScanReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""
            <!DOCTYPE html><html lang="zh-CN"><head><meta charset="UTF-8">
            <title>GVM 安全扫描报告</title><style>
            *{box-sizing:border-box;margin:0;padding:0}
            body{font-family:'Segoe UI',system-ui,sans-serif;background:#0f172a;color:#e2e8f0;padding:24px}
            h1{font-size:1.6rem;color:#a5b4fc;margin-bottom:4px}
            .meta{color:#64748b;font-size:.85rem;margin-bottom:20px}
            .cards{display:flex;gap:12px;flex-wrap:wrap;margin-bottom:24px}
            .card{background:#1e293b;border:1px solid #334155;border-radius:10px;padding:16px 24px;
                  flex:1;min-width:110px;text-align:center}
            .card .val{font-size:2rem;font-weight:700}
            .card .lbl{font-size:.75rem;color:#94a3b8;margin-top:4px}
            .c{color:#a78bfa}.h{color:#ef4444}.m{color:#f97316}.l{color:#eab308}.g{color:#10b981}
            table{width:100%;border-collapse:collapse;background:#1e293b;
                  border-radius:8px;overflow:hidden;font-size:.85rem}
            th{background:#0f172a;padding:10px 12px;text-align:left;
               color:#94a3b8;font-weight:600}
            td{padding:10px 12px;border-bottom:1px solid #0f172a;vertical-align:top}
            tr:hover td{background:#273347}
            .badge{display:inline-block;padding:2px 10px;border-radius:100px;
                   font-size:.75rem;font-weight:700;border:1px solid}
            .bc{background:#2e1065;color:#c4b5fd;border-color:#7c3aed}
            .bh{background:#450a0a;color:#fca5a5;border-color:#ef4444}
            .bm{background:#431407;color:#fdba74;border-color:#f97316}
            .bl{background:#422006;color:#fde047;border-color:#eab308}
            .bg{background:#1e293b;color:#94a3b8;border-color:#475569}
            .cve{font-family:monospace;font-size:.78rem;color:#a78bfa}
            .sub{font-size:.8rem;color:#94a3b8;margin-top:4px}
            </style></head><body>
            """);

        sb.AppendLine($"""
            <h1>🛡️ GVM 安全扫描报告</h1>
            <div class="meta">
              任务: <strong>{r.TaskName}</strong> &nbsp;|&nbsp;
              {r.ScanStart:yyyy-MM-dd HH:mm} → {r.ScanEnd:yyyy-MM-dd HH:mm}
              ({(int)r.Duration.TotalMinutes} 分钟) &nbsp;|&nbsp;
              主机: {string.Join(", ", r.ScannedHosts)}
            </div>
            <div class="cards">
              <div class="card"><div class="val c">{r.CriticalCount}</div><div class="lbl">危急</div></div>
              <div class="card"><div class="val h">{r.HighCount}</div><div class="lbl">高危</div></div>
              <div class="card"><div class="val m">{r.MediumCount}</div><div class="lbl">中危</div></div>
              <div class="card"><div class="val l">{r.LowCount}</div><div class="lbl">低危</div></div>
              <div class="card"><div class="val g">{r.LogCount}</div><div class="lbl">日志</div></div>
              <div class="card" style="border-color:{r.RiskColor}">
                <div class="val" style="color:{r.RiskColor}">{r.RiskLevel}</div>
                <div class="lbl">CVSS {r.MaxScore:F1}</div>
              </div>
            </div>
            <table><thead><tr>
              <th>严重性</th><th>CVE</th><th>漏洞名称</th>
              <th>主机 : 端口</th><th>CVSS</th><th>修复类型</th>
            </tr></thead><tbody>
            """);

        foreach (var v in r.Results.OrderByDescending(x => x.SeverityScore))
        {
            string bc = v.Severity switch
            {
                GvmSeverity.Critical => "bc",
                GvmSeverity.High => "bh",
                GvmSeverity.Medium => "bm",
                GvmSeverity.Low => "bl",
                _ => "bg"
            };
            string name = System.Web.HttpUtility.HtmlEncode(v.NvtName);
            string fam = System.Web.HttpUtility.HtmlEncode(v.NvtFamily);
            string cve = System.Web.HttpUtility.HtmlEncode(v.CveIds);
            string sol = System.Web.HttpUtility.HtmlEncode(v.SolutionType);

            sb.AppendLine($"""
                <tr>
                  <td><span class="badge {bc}">{v.SeverityLabel}</span></td>
                  <td class="cve">{cve}</td>
                  <td>{name}<div class="sub">{fam}</div></td>
                  <td><code>{v.Host}:{v.Port}</code></td>
                  <td><strong>{v.SeverityScore:F1}</strong></td>
                  <td class="sub">{sol}</td>
                </tr>
                """);
        }

        sb.AppendLine("</tbody></table></body></html>");
        return sb.ToString();
    }

    private static string BuildMarkdownReport(GvmScanReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 🛡️ GVM 安全扫描报告");
        sb.AppendLine($"**任务:** {r.TaskName}  ");
        sb.AppendLine($"**时间:** {r.ScanStart:yyyy-MM-dd HH:mm} → {r.ScanEnd:yyyy-MM-dd HH:mm}  ");
        sb.AppendLine($"**主机:** {string.Join(", ", r.ScannedHosts)}  ");
        sb.AppendLine($"**总体风险:** {r.RiskLevel} (CVSS Max: {r.MaxScore:F1})");
        sb.AppendLine();
        sb.AppendLine("## 摘要");
        sb.AppendLine("| 危急 | 高危 | 中危 | 低危 | 日志 |");
        sb.AppendLine("|:---:|:---:|:---:|:---:|:---:|");
        sb.AppendLine($"| {r.CriticalCount} | {r.HighCount} | {r.MediumCount} | {r.LowCount} | {r.LogCount} |");
        sb.AppendLine();
        sb.AppendLine("## 漏洞清单");
        sb.AppendLine("| 等级 | 漏洞名称 | 主机 | 端口 | CVSS | CVE |");
        sb.AppendLine("|------|----------|------|------|------|-----|");
        foreach (var v in r.Results.OrderByDescending(x => x.SeverityScore))
            sb.AppendLine(
                $"| **{v.SeverityLabel}** | {v.NvtName} | `{v.Host}` | {v.Port} | {v.SeverityScore:F1} | {v.CveIds} |");
        return sb.ToString();
    }
    
    #endregion
}