using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;


namespace SecurityModule.ViewModels;

#region DTO
public enum BugPriority { Info, Low, Medium, High, Critical }
public enum BugSyncStatus { Pending, Synced, Failed }

public class BugTicket
{
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public BugPriority Severity { get; set; }
    public List<string> Labels { get; set; } = new();
    public List<string> AffectedUrls { get; set; } = new();
    public string VulnerabilityName { get; set; } = "";
    public string CweId { get; set; } = "";
    public List<string> CveIds { get; set; } = new();
    public string Recommendation { get; set; } = "";
    public string ScanId { get; set; } = "";
    public string TargetAddress { get; set; } = "";
    public DateTime DetectedAt { get; set; }
    public int VulnCount { get; set; }
    public string ExternalId { get; set; } = "";
    public string ExternalUrl { get; set; } = "";
    public BugSyncStatus SyncStatus { get; set; }
    public string SyncMessage { get; set; } = "";
}

public class AiVulnAnalysisContext
{
    public string TargetAddress { get; set; } = "";
    public string ScanProfile { get; set; } = "";
    public DateTime ScanDate { get; set; }
    public int TotalVulnerabilities { get; set; }
    public int CriticalCount { get; set; }
    public int HighCount { get; set; }
    public int MediumCount { get; set; }
    public int LowCount { get; set; }
    public int InfoCount { get; set; }
    public List<VulnSummaryForAi> VulnerabilitySummaries { get; set; } = new();
    public List<VulnTypeCount> VulnTypeDistribution { get; set; } = new();
}

public class VulnSummaryForAi
{
    public string Name { get; set; } = "";
    public string Severity { get; set; } = "";
    public string CvssScore { get; set; } = "";
    public string AffectedUrl { get; set; } = "";
    public string Parameter { get; set; } = "";
    public string CweId { get; set; } = "";
    public string Description { get; set; } = "";
    public string Recommendation { get; set; } = "";
}

public class VulnTypeCount
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
    public AwvsSeverity MaxSeverity { get; set; }
}

#endregion

public class AwvsScanViewModel : BindableBase
{

    #region 属性

    private readonly IAwvsApiService _awvsApiService;
    private readonly IBugTrackerService _bugTracker;

    private CancellationTokenSource? _pollCts;

    private string _apiUrl = "https://192.168.126.127:3443/";
    private string _apiKey = "1986ad8c0a5b3df4d7028d5f3c06e936ca7179f6ecbf441da9cd1da3e271ff376";
    private bool _skipCertVerify = true;
    private bool _isConnected;
    private string _connStatus = "未连接";
    private string _connColor = "#EF4444";
    private string _awvsVersion = "";
    private int _targetCount;
    private int _scanCount;
    private int _runningCount;
    private int _selectedTabIndex;

    // 扫描配置
    private bool _createNewTarget = true;
    private string _targetAddress = "";
    private string _targetDescription = "";
    private string _bulkTargets = "";
    private bool _useCredentials;
    private string _credentialUsername = "";
    private string _credentialPassword = "";
    private AwvsTarget? _selectedTarget;
    private AwvsScanProfile? _selectedProfile;
    private AwvsReportTemplate? _selectedReportTemplate;
    private AwvsScanSpeed _selectedScanSpeed = AwvsScanSpeed.Moderate;
    private bool _continuousScan;
    private bool _scanCrawledOnly;

    // 扫描状态
    private string _scanStatus = "";
    private int _scanProgress;
    private string _currentScanPhase = "—";

    private bool _isScanning;
    public bool IsScanning
    {
        get => _isScanning;
        set
        {
            SetProperty(ref _isScanning, value);
            StartScanCommand.RaiseCanExecuteChanged();
            StopScanCommand.RaiseCanExecuteChanged();
            PauseScanCommand.RaiseCanExecuteChanged();
            ResumeScanCommand.RaiseCanExecuteChanged();
        }
    }

    private bool _isConnecting;
    public bool IsConnecting
    {
        get => _isConnecting;
        set
        {
            SetProperty(ref _isConnecting, value);
            RaisePropertyChanged(nameof(ConnColor));
            RaisePropertyChanged(nameof(ConnStatus));
            ConnectCommand.RaiseCanExecuteChanged();
            StartScanCommand.RaiseCanExecuteChanged(); // 必须添加
        }
    }

    private bool _isSavingBugs; // 增加状态锁，防止连击 = "";
    public bool IsSavingBugs
    {
        get => _isSavingBugs;
        set => SetProperty(ref _isSavingBugs, value);
    }

    // 漏洞
    private SeverityFilterItem? _filterSeverityItem;
    private StatusFilterItem? _filterStatusItem;
    private ConfidenceFilterItem? _filterConfidenceItem;

    // Bug 生成
    private bool _isGeneratingBugs;
    private int _bugGenerationProgress;
    private string _bugGenerationStatus = "";

    // AI 分析
    private bool _isAnalyzing;
    private string _aiAnalysisStatus = "";
    private string _aiAnalysisResult = "";

    private string _logText = "";
    private string? _currentScanId;
    private string _currentTargetId = "";


    //  Properties — 连接

    public string ApiUrl { get => _apiUrl; set => SetProperty(ref _apiUrl, value); }
    public string ApiKey { get => _apiKey; set => SetProperty(ref _apiKey, value); }

    /// <summary>
    /// 账号口令认证（2026-11-19）。很多 AWVS 部署不提供 API Key，只给登录账号 ——
    /// 没有这两项时那个环境完全用不了。
    /// <para>流程：`GET /app/login` 建会话 → `POST /graphql/` 的 `loginUser` 换 token，
    /// **密码先 sha256**，且必须带 `Origin`/`Referer`，否则 403。</para>
    /// <para>填写要求：**API Key 与账号口令二选一**。两个都填时优先用 API Key（长期有效）。</para>
    /// </summary>
    private string _awvsUser = "";
    public string AwvsUser { get => _awvsUser; set => SetProperty(ref _awvsUser, value); }

    private string _awvsPassword = "";
    public string AwvsPassword { get => _awvsPassword; set => SetProperty(ref _awvsPassword, value); }
    public bool SkipCertVerify { get => _skipCertVerify; set => SetProperty(ref _skipCertVerify, value); }
    public bool IsConnected { get => _isConnected; set => SetProperty(ref _isConnected, value); }
    public string ConnStatus { get => _connStatus; set => SetProperty(ref _connStatus, value); }
    public string ConnColor { get => _connColor; set => SetProperty(ref _connColor, value); }
    public string AwvsVersion { get => _awvsVersion; set => SetProperty(ref _awvsVersion, value); }
    public int TargetCount { get => _targetCount; set => SetProperty(ref _targetCount, value); }
    public int ScanCount { get => _scanCount; set => SetProperty(ref _scanCount, value); }
    public int RunningCount { get => _runningCount; set => SetProperty(ref _runningCount, value); }
    public int SelectedTabIndex { get => _selectedTabIndex; set => SetProperty(ref _selectedTabIndex, value); }


    //  Properties — 扫描配置

    public bool CreateNewTarget
    {
        get => _createNewTarget;
        set
        {
            SetProperty(ref _createNewTarget, value);
            RaisePropertyChanged(nameof(UseExistingTarget));
            StartScanCommand.RaiseCanExecuteChanged(); // 必须添加
        }
    }
    public bool UseExistingTarget => !_createNewTarget;
    public string TargetAddress
    {
        get => _targetAddress;
        set
        {
            SetProperty(ref _targetAddress, value);
            StartScanCommand.RaiseCanExecuteChanged(); // 必须添加，否则输入了地址按钮也不变亮
        }
    }

    public string TargetDescription { get => _targetDescription; set => SetProperty(ref _targetDescription, value); }
    public string BulkTargets { get => _bulkTargets; set => SetProperty(ref _bulkTargets, value); }
    public bool UseCredentials { get => _useCredentials; set => SetProperty(ref _useCredentials, value); }
    public string CredentialUsername { get => _credentialUsername; set => SetProperty(ref _credentialUsername, value); }
    public string CredentialPassword { get => _credentialPassword; set => SetProperty(ref _credentialPassword, value); }

    private CancellationTokenSource? _loadTargetScansCts;

    public AwvsTarget? SelectedTarget
    {
        get => _selectedTarget;
        set
        {
            if (SetProperty(ref _selectedTarget, value))
            {
                StartScanCommand.RaiseCanExecuteChanged();
                RaisePropertyChanged(nameof(HasSelectedScan));

                // 取消上一次加载
                _loadTargetScansCts?.Cancel();
                _loadTargetScansCts = new CancellationTokenSource();
                _ = LoadTargetScansAsync(_loadTargetScansCts.Token);
            }
        }
    }

    private async Task LoadTargetScansAsync(CancellationToken ct = default)
    {
        if (!_awvsApiService.IsConnected || _selectedTarget == null) return;
        try
        {
            var list = await _awvsApiService.GetScansAsync(50, ct);
            var filtered = list.Where(s => s.TargetId == _selectedTarget.Id).ToList();

            if (ct.IsCancellationRequested) return;

            Application.Current.Dispatcher.Invoke(() =>
            {
                TargetScans.Clear();
                foreach (var s in filtered) TargetScans.Add(s);

                // 自动选中第一个扫描
                if (TargetScans.Any())
                    SelectedScan = TargetScans.First();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppendLog($"加载目标扫描失败: {ex.Message}");
        }
    }


    public AwvsScanProfile? SelectedProfile { get => _selectedProfile; set => SetProperty(ref _selectedProfile, value); }
    public AwvsReportTemplate? SelectedReportTemplate { get => _selectedReportTemplate; set => SetProperty(ref _selectedReportTemplate, value); }
    public AwvsScanSpeed SelectedScanSpeed { get => _selectedScanSpeed; set => SetProperty(ref _selectedScanSpeed, value); }
    public bool ContinuousScan { get => _continuousScan; set => SetProperty(ref _continuousScan, value); }
    public bool ScanCrawledOnly { get => _scanCrawledOnly; set => SetProperty(ref _scanCrawledOnly, value); }


    //  Properties — 扫描状态
    public string ScanStatus { get => _scanStatus; set => SetProperty(ref _scanStatus, value); }
    public int ScanProgress { get => _scanProgress; set => SetProperty(ref _scanProgress, value); }
    public string CurrentScanPhase { get => _currentScanPhase; set => SetProperty(ref _currentScanPhase, value); }


    //  Properties — 任务 & 漏洞

    // 任务列表
    private AwvsScanTask? _selectedScan;
    public AwvsScanTask? SelectedScan
    {
        get => _selectedScan;
        set
        {
            if (SetProperty(ref _selectedScan, value))
            {
                RaisePropertyChanged(nameof(HasSelectedScan));
                RaisePropertyChanged(nameof(ScanStatusColor));
                RaisePropertyChanged(nameof(ScanStatusText));

                // ★ 刷新扫描控制按钮状态
                StopScanCommand.RaiseCanExecuteChanged();
                PauseScanCommand.RaiseCanExecuteChanged();
                ResumeScanCommand.RaiseCanExecuteChanged();
                GenerateBugsCommand.RaiseCanExecuteChanged();
                AskAiCommand.RaiseCanExecuteChanged();

                if (value != null)
                    _ = LoadScanVulnerabilitiesAsync(value);
            }
        }
    }

    /// <summary>根据选中的扫描任务加载漏洞列表</summary>
    private async Task LoadScanVulnerabilitiesAsync(AwvsScanTask scan)
    {
        if (!_awvsApiService.IsConnected || scan == null) return;

        try
        {
            string sessionId = scan.CurrentSessionId;

            // 如果没有 sessionId，尝试重新获取
            if (string.IsNullOrEmpty(sessionId))
            {
                var fresh = await _awvsApiService.GetScanStatusAsync(scan.ScanId);
                sessionId = fresh.CurrentSessionId;
                scan.CurrentSessionId = sessionId;
            }

            if (string.IsNullOrEmpty(sessionId))
            {
                AppendLog($"扫描 {scan.TargetAddress} 尚无结果 session");
                return;
            }

            await LoadVulnerabilitiesAsync(scan.ScanId, sessionId);
        }
        catch (Exception ex)
        {
            AppendLog($"加载扫描漏洞失败: {ex.Message}");
        }
    }

    public bool HasSelectedScan => _selectedScan != null;


    private AwvsVulnerability? _selectedVulnerability;

    public AwvsVulnerability? SelectedVulnerability
    {
        get => _selectedVulnerability;
        set
        {
            SetProperty(ref _selectedVulnerability, value);
            RaisePropertyChanged(nameof(HasCve));
            RaisePropertyChanged(nameof(HasImpact));
            RaisePropertyChanged(nameof(HasRequest));
            RaisePropertyChanged(nameof(HasResponse));
            CopyIssueInfoCommand.RaiseCanExecuteChanged();
            SearchCveCommand.RaiseCanExecuteChanged();
            DAskAiCommand.RaiseCanExecuteChanged();
            if (value != null)
                _ = LoadVulnerabilityDetailAsync(value);
        }
    }

    public bool HasCve => !string.IsNullOrEmpty(_selectedVulnerability?.CweId);
    public bool HasImpact => !string.IsNullOrEmpty(_selectedVulnerability?.Impact);
    public bool HasRequest => !string.IsNullOrEmpty(_selectedVulnerability?.Request);
    public bool HasResponse => !string.IsNullOrEmpty(_selectedVulnerability?.Response);

    public string ScanStatusColor => _selectedScan?.StatusColor ?? "#94A3B8";
    public string ScanStatusText => _selectedScan?.StatusLabel ?? "—";


    //  Properties — 筛选
    private string _filterText = "";

    public string FilterText
    {
        get => _filterText;
        set { SetProperty(ref _filterText, value); ApplyVulnerabilityFilter(); }
    }
    public SeverityFilterItem? FilterSeverityItem
    {
        get => _filterSeverityItem;
        set { SetProperty(ref _filterSeverityItem, value); ApplyVulnerabilityFilter(); }
    }
    public StatusFilterItem? FilterStatusItem
    {
        get => _filterStatusItem;
        set { SetProperty(ref _filterStatusItem, value); ApplyVulnerabilityFilter(); }
    }
    public ConfidenceFilterItem? FilterConfidenceItem
    {
        get => _filterConfidenceItem;
        set { SetProperty(ref _filterConfidenceItem, value); ApplyVulnerabilityFilter(); }
    }


    //  Properties — Bug 生成 & AI

    public bool IsGeneratingBugs { get => _isGeneratingBugs; set => SetProperty(ref _isGeneratingBugs, value); }
    public bool IsAnalyzing { get => _isAnalyzing; set => SetProperty(ref _isAnalyzing, value); }
    public int BugGenerationProgress { get => _bugGenerationProgress; set => SetProperty(ref _bugGenerationProgress, value); }
    public string BugGenerationStatus { get => _bugGenerationStatus; set => SetProperty(ref _bugGenerationStatus, value); }
    public ObservableCollection<BugTicket> GeneratedBugs { get; } = new();

    public string AiAnalysisStatus { get => _aiAnalysisStatus; set => SetProperty(ref _aiAnalysisStatus, value); }
    public string AiAnalysisResult { get => _aiAnalysisResult; set => SetProperty(ref _aiAnalysisResult, value); }

    public string LogText { get => _logText; set => SetProperty(ref _logText, value); }
    public bool IsBusy { get; private set; }

    //  Collections
    public ObservableCollection<AwvsTarget> Targets { get; } = new();
    public ObservableCollection<AwvsScanTask> Scans { get; } = new();
    public ObservableCollection<AwvsScanTask> TargetScans { get; } = new();
    public ObservableCollection<AwvsScanProfile> ScanProfiles { get; } = new();
    public ObservableCollection<AwvsReportTemplate> ReportTemplates { get; } = new();
    public ObservableCollection<AwvsScanSpeed> ScanSpeeds { get; } = new(Enum.GetValues<AwvsScanSpeed>());
    public ObservableCollection<AwvsVulnerability> Vulnerabilities { get; } = new();
    public ObservableCollection<AwvsVulnerability> FilteredVulnerabilities { get; set; } = new();

    private bool _isAllSelected;
    public bool IsAllSelected
    {
        get => _isAllSelected;
        set
        {
            if (SetProperty(ref _isAllSelected, value))
            {
                // 当全选框状态改变时，同步所有列表项
                foreach (var scan in Scans)
                {
                    scan.IsSelected = value;
                }
            }
        }
    }

    private bool _isPasswordVisible = false;
    public bool IsPasswordVisible
    {
        get => _isPasswordVisible;
        set => SetProperty(ref _isPasswordVisible, value);
    }
    // 筛选选项
    public ObservableCollection<SeverityFilterItem> SeverityFilters { get; } = new()
    {
        new("全部", null),
        new("危急", 4),
        new("高危", 3),
        new("中危", 2),
        new("低危", 1),
        new("信息", 0),
    };
    public ObservableCollection<StatusFilterItem> StatusFilters { get; } = new()
    {
        new("全部", null),
        new("未修复", "open"),
        new("已修复", "fixed"),
        new("已忽略", "ignored"),
        new("误报", "false_positive"),
    };
    public ObservableCollection<ConfidenceFilterItem> ConfidenceFilters { get; } = new()
    {
        new("全部", null),
        new("确定", "certain"),
        new("较高", "firm"),
        new("疑似", "tentative"),
    };

    #endregion

    #region 命令

    public DelegateCommand TogglePasswordCommand { get; }

    public DelegateCommand<string> DAskAiCommand { get; }
    public DelegateCommand CopyIssueInfoCommand { get; }
    public DelegateCommand SearchCveCommand { get; }
    public DelegateCommand DeleteSelectedScansCommand { get; }
    public DelegateCommand ConnectCommand { get; }
    public DelegateCommand DisconnectCommand { get; }
    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand SetCreateNewTargetCommand { get; }
    public DelegateCommand SetUseExistingTargetCommand { get; }
    public DelegateCommand StartScanCommand { get; }
    public DelegateCommand StopScanCommand { get; }
    public DelegateCommand PauseScanCommand { get; }
    public DelegateCommand ResumeScanCommand { get; }
    public DelegateCommand RefreshScansCommand { get; }
    public DelegateCommand<AwvsScanTask> PauseTaskCommand { get; }
    public DelegateCommand<AwvsScanTask> ResumeTaskCommand { get; }
    public DelegateCommand<AwvsScanTask> AbortTaskCommand { get; }
    public DelegateCommand<AwvsScanTask> ViewScanReportCommand { get; }
    public DelegateCommand<AwvsScanTask> DeleteScanCommand { get; }
    public DelegateCommand ExportReportCommand { get; }
    public DelegateCommand GenerateBugsCommand { get; }
    public DelegateCommand AskAiCommand { get; }
    public DelegateCommand ClearFilterCommand { get; }

    #endregion

    #region ctor

    private readonly IEventAggregator _ea;

    private readonly IStorageService _storage;
    private IStudioInterface _appContext;

    public AwvsScanViewModel(IAwvsApiService awvsApiService, IBugTrackerService bugTrackerService, IEventAggregator ea, IStorageService storage,IStudioInterface studioInterface)
    {
        _awvsApiService = awvsApiService;

        _bugTracker = bugTrackerService;

        _ea = ea;

        _storage = storage;
        _appContext = studioInterface;

        ConnectCommand = new DelegateCommand(async () => await ConnectAsync(), () => !IsConnecting);
        DisconnectCommand = new DelegateCommand(Disconnect);
        RefreshCommand = new DelegateCommand(async () => await RefreshAllAsync());

        SetCreateNewTargetCommand = new DelegateCommand(() => CreateNewTarget = true);
        SetUseExistingTargetCommand = new DelegateCommand(() => CreateNewTarget = false);

        StartScanCommand = new DelegateCommand(async () => await StartScanAsync(), CanStartScan)
                .ObservesProperty(() => IsConnected)
                .ObservesProperty(() => IsScanning)
                .ObservesProperty(() => TargetAddress)
                .ObservesProperty(() => CreateNewTarget)
                .ObservesProperty(() => SelectedTarget);

        StopScanCommand = new DelegateCommand(
            async () => await StopSelectedScanAsync(),
            () => IsConnected && SelectedScan != null && SelectedScan.IsRunning);

        PauseScanCommand = new DelegateCommand(
            async () => await PauseSelectedScanAsync(),
            () => IsConnected && SelectedScan != null && SelectedScan.IsRunning);

        ResumeScanCommand = new DelegateCommand(
            async () => await ResumeSelectedScanAsync(),
            () => IsConnected && SelectedScan != null && SelectedScan.IsPaused);

        RefreshScansCommand = new DelegateCommand(async () => await LoadScansAsync());

        PauseTaskCommand = new DelegateCommand<AwvsScanTask>(async t => await ChangeScanStateAsync(t, "pause"));
        ResumeTaskCommand = new DelegateCommand<AwvsScanTask>(async t => await ChangeScanStateAsync(t, "resume"));
        AbortTaskCommand = new DelegateCommand<AwvsScanTask>(async t => await ChangeScanStateAsync(t, "abort"));

        ViewScanReportCommand = new DelegateCommand<AwvsScanTask>(async t => await ViewReportAsync(t));
        DeleteScanCommand = new DelegateCommand<AwvsScanTask>(async t => await DeleteScanAsync(t));
        ExportReportCommand = new DelegateCommand(async () => await ExportReportAsync());


        // 修改后：只要连接成功，且列表里有选中的项，就允许点击
        DeleteSelectedScansCommand = new DelegateCommand(
            async () => await OnDeleteSelectedScansAsync(),
            () => IsConnected && Scans.Any(s => s.IsSelected)
        )
        .ObservesProperty(() => IsConnected)
        .ObservesProperty(() => IsAllSelected); // 观察全选属性

        GenerateBugsCommand = new DelegateCommand(async () => await OnGenerateBugsAsync(), CanGenerateBugs);
        AskAiCommand = new DelegateCommand(async () => await OnAskAiAsync(), CanAskAi);
        ClearFilterCommand = new DelegateCommand(ClearFilters);


        TogglePasswordCommand = new DelegateCommand(() =>
        {
            IsPasswordVisible = !IsPasswordVisible;
        });

        // 构造函数中
        DAskAiCommand = new DelegateCommand<string>(ExecuteAskAi, _ => SelectedVulnerability != null);
        CopyIssueInfoCommand = new DelegateCommand(ExecuteCopyIssueInfo, () => SelectedVulnerability != null);
        SearchCveCommand = new DelegateCommand(ExecuteSearchCve, () => SelectedVulnerability != null);

        // 订阅服务进度事件
        _awvsApiService.OnScanProgressUpdated += OnScanProgressUpdated;

        // 初始化默认筛选
        _filterSeverityItem = SeverityFilters[0];
        _filterStatusItem = StatusFilters[0];
        _filterConfidenceItem = ConfidenceFilters[0];

        LoadConfig();

        InitScanProfiles();
    }

    #endregion

    #region 命令实现
    private void SaveConfig()
    {
        try
        {
            _storage.ConfigModel.AwvsConfig = new AwvsConfig
            {
                ApiUrl = ApiUrl,
                ApiKey = ApiKey,
                User = AwvsUser,
                Password = AwvsPassword,
                SkipCertVerify = SkipCertVerify
            };
            _storage.SaveAppConfig("appscan");
            LogService.Instance.AddLog("appscan", $"保存配置成功", "warn");

        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("appscan", $"保存配置失败：{ex.Message}", "warn");
        }
    }

    private void LoadConfig()
    {
        try
        {
            var config = _storage.ConfigModel.AwvsConfig;
            if (config == null) return;

            ApiUrl = config.ApiUrl;
            ApiKey = config.ApiKey;
            AwvsUser = config.User ?? "";
            AwvsPassword = config.Password ?? "";
            SkipCertVerify = config.SkipCertVerify;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("appscan", $"加载配置失败：{ex.Message}", "warn");
        }
    }


    #region askAi

    private async void ExecuteAskAi(string? mode)
    {
        if (SelectedVulnerability == null) return;
        _ea.GetEvent<OpenAiChatPanelEvent>().Publish();


        var prompt = mode switch
        {
            "explain" => BuildExplainPrompt(SelectedVulnerability),
            "fix" => BuildFixPrompt(SelectedVulnerability),
            "impact" => BuildImpactPrompt(SelectedVulnerability),
            "poc" => BuildPocPrompt(SelectedVulnerability),
            _ => BuildExplainPrompt(SelectedVulnerability)
        };
        _ea.GetEvent<AskAiEvent>().Publish(prompt);

        // 调用 AI 服务（流式输出）

    }

    private string BuildExplainPrompt(AwvsVulnerability v)
    {
        return $"""
    你是一位 Web 安全专家。请分析以下漏洞：
    【基本信息】
    - 漏洞名称: {v.VulnName} (CWE-{v.CweId})
    - 严重等级: {v.SeverityLabel} (分数: {v.CvssScore})
    - 攻击向量: {v.CvssVector}
    
    【技术上下文】
    - 影响 URL: [{v.Method}] {v.AffectedUrl}
    - 受影响参数: {v.Parameter}
    - 漏洞描述: {v.Description}

    请从原理、利用链、相关合规性（如 OWASP）角度详细解释。
    """;
    }

    private string BuildFixPrompt(AwvsVulnerability v)
    {
        return $"""
    请为以下漏洞提供深度修复方案：
    - 漏洞类型: {v.VulnName}
    - 注入位置: {v.Method} 请求中的 {v.Parameter} 参数
    - 现有建议: {v.Recommendation}
    
    请按以下结构输出：
    1. 为什么传统的过滤（黑名单）在这里可能失效？
    2. 提供一份针对该漏洞的【防御性代码示例】（请提供 Java/PHP/Python/Go 的通用建议或根据 URL 后缀推断语言）。
    3. 建议配置哪些安全响应头（如 CSP, HSTS 等）。
    """;
    }

    private string BuildImpactPrompt(AwvsVulnerability vulnerability)
    {
        return $"""
        你是一位 Web 应用安全专家。请评估以下漏洞的影响范围：

        漏洞名称: {vulnerability.VulnName}
        CVSS 评分: {vulnerability.CvssScore}
        影响 URL: {vulnerability.AffectedUrl}
        描述: {vulnerability.Description}

        请分析：
        1. 机密性影响（数据泄露的可能性和范围）
        2. 完整性影响（数据被篡改的可能性）
        3. 可用性影响（服务中断的可能性）
        4. 攻击复杂度和先决条件
        5. 结合业务场景的实际风险评级建议
        """;
    }

    private string BuildPocPrompt(AwvsVulnerability v)
    {
        return $"""
    请为以下漏洞生成安全验证 PoC 脚本：
    - 漏洞名称: {v.VulnName}
    - 原始请求头/数据: 
    {v.Request}

    要求：
    1. 使用 Python 的 requests 库编写。
    2. 脚本应能通过响应中的特征（如：{v.Details}）判断漏洞是否利用成功。
    3. 提醒测试人员如何避免在测试时对目标数据库或业务造成二次伤害。
    """;
    }

    private void ExecuteCopyIssueInfo()
    {
        if (SelectedVulnerability == null) return;

        var info = $"""
        漏洞: {SelectedVulnerability.VulnName}
        等级: {SelectedVulnerability.SeverityLabel}
        URL: {SelectedVulnerability.AffectedUrl}
        CVSS: {SelectedVulnerability.CvssScore}
        描述: {SelectedVulnerability.Description}
        修复: {SelectedVulnerability.Recommendation}
        """;

        Clipboard.SetText(info);
    }

    private void ExecuteSearchCve()
    {
        if (SelectedVulnerability == null) return;
        var query = Uri.EscapeDataString(SelectedVulnerability.AffectedUrl);
        Process.Start(new ProcessStartInfo
        {
            FileName = $"https://cve.mitre.org/cgi-bin/cvekey.cgi?keyword={query}",
            UseShellExecute = true
        });
    }

    #endregion

    // 批量删除
    private async Task OnDeleteSelectedScansAsync()
    {
        // 1. 获取选中的任务
        var selected = Scans.Where(s => s.IsSelected).ToList();

        if (!selected.Any())
        {
            MessageBox.Show("请先勾选要删除的扫描任务。", "提示");
            return;
        }

        if (MessageBox.Show($"确定删除选中的 {selected.Count} 个扫描任务吗？", "确认删除",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        try
        {
            foreach (var scan in selected)
            {
                await _awvsApiService.DeleteScanAsync(scan.ScanId);

                // 从 UI 列表移除
                Application.Current.Dispatcher.Invoke(() =>
                {
                    Scans.Remove(scan);
                    // 如果 TargetScans 也有这个引用，顺便也移除
                    if (TargetScans.Contains(scan)) TargetScans.Remove(scan);
                });
            }
            IsAllSelected = false; // 重置全选状态
            AppendLog($"✅ 成功删除 {selected.Count} 个任务");
            await RefreshDashboardCountsAsync(); // 刷新仪表盘数字
        }
        catch (Exception ex)
        {
            AppendLog($"❌ 批量删除失败: {ex.Message}");
        }
    }

    //  日志
    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        Application.Current.Dispatcher.Invoke(() =>
        {
            LogText = string.IsNullOrEmpty(LogText)
                ? line
                : LogText + Environment.NewLine + line;
        });
        LogService.Instance.AddLog("AwvsScanView", $"{message}", "step");
        System.Diagnostics.Debug.WriteLine($"{message}");
    }

    //  初始化扫描配置列表
    private void InitScanProfiles()
    {
        var profiles = _awvsApiService.GetScanProfiles();
        foreach (var p in profiles)
            ScanProfiles.Add(p);
        SelectedProfile = ScanProfiles.FirstOrDefault();
    }

    //  连接 / 断开
    private async Task ConnectAsync()
    {
        if (string.IsNullOrWhiteSpace(ApiUrl))
            return;

        // ★ 2026-11-19：**API Key 与账号口令二选一**。旧实现只认 ApiKey，
        //   只给账号的现场连按钮都点不动（点了什么都不发生，比报错更难查）。
        bool hasKey = !string.IsNullOrWhiteSpace(ApiKey);
        bool hasAccount = !string.IsNullOrWhiteSpace(AwvsUser) && !string.IsNullOrWhiteSpace(AwvsPassword);

        if (!hasKey && !hasAccount)
        {
            MessageBox.Show(
                "请至少填写一种认证：\n• API Key（AWVS → Configuration → API），或\n• 账号 + 口令（AWVS 登录账号）",
                "AWVS 认证信息缺失",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        IsConnecting = true;
        ConnStatus = "连接中...";
        ConnColor = "#F59E0B";

        try
        {
            var cfg = new AwvsConfig
            {
                ApiUrl = ApiUrl,
                ApiKey = ApiKey,
                User = AwvsUser,
                Password = AwvsPassword,
                SkipCertVerify = SkipCertVerify,
                TimeoutSeconds = 30
            };

            var (ok, error, version) = await _awvsApiService.ConnectAsync(cfg);

            if (!ok)
            {
                IsConnected = false;
                ConnStatus = "连接失败";
                ConnColor = "#EF4444";
                MessageBox.Show(
                    $"连接失败：{error}\n\n请检查：\n1. AWVS 服务是否运行\n2. API 地址是否正确（含 /app/login 时去掉它，只填到端口）\n3. API Key 是否有效，或账号口令是否正确",
                    "AWVS 连接错误",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            AwvsVersion = version;
            IsConnected = true;
            ConnStatus = $"已连接 v{version}";
            ConnColor = "#22C55E";
            SaveConfig();
            AppendLog($"连接成功: {ApiUrl}  版本: {version}");

            await RefreshAllAsync();
        }
        catch (TaskCanceledException)
        {
            IsConnected = false;
            ConnStatus = "连接超时";
            ConnColor = "#EF4444";
            MessageBox.Show("连接超时，请检查网络或 AWVS 服务状态。", "连接超时",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            IsConnected = false;
            ConnStatus = "连接失败";
            ConnColor = "#EF4444";
            MessageBox.Show($"未知错误：{ex.Message}", "错误",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsConnecting = false;
        }
    }

    private void Disconnect()
    {
        StopPolling();
        _awvsApiService.Disconnect();

        IsConnected = false;
        ConnStatus = "未连接";
        ConnColor = "#94A3B8";
        AwvsVersion = "";
        TargetCount = 0;
        ScanCount = 0;
        RunningCount = 0;

        Targets.Clear();
        Scans.Clear();
        TargetScans.Clear();
        Vulnerabilities.Clear();
        FilteredVulnerabilities.Clear();
        ReportTemplates.Clear();

        AppendLog("🔌 已断开连接");
    }

    //  数据刷新
    private async Task RefreshAllAsync()
    {
        if (!_awvsApiService.IsConnected) return;

        await Task.WhenAll(
            LoadTargetsAsync(),
            LoadScansAsync(),
            LoadReportTemplatesAsync(),
            RefreshDashboardCountsAsync()
        );
    }

    private async Task RefreshDashboardCountsAsync()
    {
        try
        {
            var (targets, scans, running) = await _awvsApiService.GetDashboardCountsAsync();
            Application.Current.Dispatcher.Invoke(() =>
            {
                TargetCount = targets;
                ScanCount = scans;
                RunningCount = running;
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AWVS] 刷新统计失败: {ex.Message}");
        }
    }

    private async Task LoadTargetsAsync()
    {
        if (!_awvsApiService.IsConnected) return;
        try
        {
            var list = await _awvsApiService.GetTargetsAsync(100);
            Application.Current.Dispatcher.Invoke(() =>
            {
                Targets.Clear();
                foreach (var t in list) Targets.Add(t);
                TargetCount = list.Count;
            });
        }
        catch (Exception ex)
        {
            AppendLog($"加载目标失败: {ex.Message}");
        }
    }

    private async Task LoadScansAsync()
    {
        if (!_awvsApiService.IsConnected) return;
        try
        {
            var list = await _awvsApiService.GetScansAsync(100);
            Application.Current.Dispatcher.Invoke(() =>
            {
                Scans.Clear();
                foreach (var s in list) Scans.Add(s);
                ScanCount = list.Count;
                RunningCount = list.Count(s => s.IsRunning);
            });
        }
        catch (Exception ex)
        {
            AppendLog($"加载扫描列表失败: {ex.Message}");
        }
    }

    private async Task LoadReportTemplatesAsync()
    {
        if (!_awvsApiService.IsConnected) return;
        try
        {
            var list = await _awvsApiService.GetReportTemplatesAsync();
            Application.Current.Dispatcher.Invoke(() =>
            {
                ReportTemplates.Clear();
                foreach (var t in list) ReportTemplates.Add(t);
                if (ReportTemplates.Any())
                    SelectedReportTemplate = ReportTemplates.First();
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AWVS] 加载报告模板失败: {ex.Message}");
        }
    }

    //  扫描任务管理
    private bool CanStartScan()
    {
        if (!IsConnected || IsScanning) return false;
        if (CreateNewTarget) return !string.IsNullOrWhiteSpace(TargetAddress);
        if (UseExistingTarget) return SelectedTarget != null;
        return false;
    }

    private async Task StartScanAsync()
    {
        if (!_awvsApiService.IsConnected) return;

        try
        {
            ScanStatus = "准备中...";
            ScanProgress = 0;
            CurrentScanPhase = "初始化";
            IsScanning = true;

            string primaryTargetId;

            if (CreateNewTarget)
            {
                var urls = GetTargetUrls();
                if (!urls.Any())
                {
                    ScanStatus = "错误：无有效目标";
                    IsScanning = false;
                    return;
                }

                // 构建认证信息
                AwvsTargetAuth? auth = UseCredentials && !string.IsNullOrWhiteSpace(CredentialUsername)
                    ? new AwvsTargetAuth { Kind = "automatic", Username = CredentialUsername, Password = CredentialPassword }
                    : null;

                // 创建主目标
                primaryTargetId = await _awvsApiService.CreateTargetAsync(urls.First(), TargetDescription, auth);
                if (string.IsNullOrEmpty(primaryTargetId))
                {
                    ScanStatus = "创建目标失败";
                    IsScanning = false;
                    return;
                }

                // 配置扫描速度
                await _awvsApiService.ConfigureTargetAsync(primaryTargetId, new AwvsTargetConfiguration
                {
                    ScanSpeed = SelectedScanSpeed
                });

                // 批量创建其余目标并逐一启动扫描
                foreach (var url in urls.Skip(1))
                {
                    try
                    {
                        var extraId = await _awvsApiService.CreateTargetAsync(url, "", auth);
                        if (string.IsNullOrEmpty(extraId)) continue;

                        await _awvsApiService.ConfigureTargetAsync(extraId, new AwvsTargetConfiguration
                        {
                            ScanSpeed = SelectedScanSpeed
                        });

                        var extraScanId = await _awvsApiService.CreateScanAsync(
                            extraId, SelectedProfile?.Id ?? AwvsScanProfile.BuiltIn.FullScan);

                        AppendLog($"额外目标扫描已启动: {url}  scanId={extraScanId}");
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"创建额外目标失败 [{url}]: {ex.Message}");
                    }
                }
            }
            else
            {

                primaryTargetId = SelectedTarget?.Id ?? "";
                if (string.IsNullOrEmpty(primaryTargetId))
                {
                    ScanStatus = "错误：未选择目标";
                    IsScanning = false;
                    return;
                }

                await _awvsApiService.ConfigureTargetAsync(primaryTargetId, new AwvsTargetConfiguration
                {
                    ScanSpeed = SelectedScanSpeed
                });
            }

            _currentTargetId = primaryTargetId;

            // 创建主扫描任务
            var scanId = await _awvsApiService.CreateScanAsync(
                primaryTargetId, SelectedProfile?.Id ?? AwvsScanProfile.BuiltIn.FullScan);

            if (string.IsNullOrEmpty(scanId))
            {
                ScanStatus = "创建扫描失败";
                IsScanning = false;
                return;
            }

            _currentScanId = scanId;
            ScanStatus = "扫描已启动";
            CurrentScanPhase = "排队中";

            AppendLog($"扫描已启动: {primaryTargetId}  scanId={scanId}");

            // 刷新扫描列表 & 统计
            await LoadScansAsync();
            await RefreshDashboardCountsAsync();

            // 启动进度轮询
            StartPolling();
            SelectedTabIndex = 2;
            LoadScansAsync();
        }
        catch (Exception ex)
        {
            ScanStatus = $"错误：{ex.Message}";
            IsScanning = false;
            AppendLog($"启动扫描失败: {ex.Message}");
        }
    }

    private async Task PauseSelectedScanAsync()
    {
        if (SelectedScan == null) return;
        try
        {
            await _awvsApiService.PauseScanAsync(SelectedScan.ScanId);
            await Task.Delay(500);
            var updated = await _awvsApiService.GetScanStatusAsync(SelectedScan.ScanId);

            Application.Current.Dispatcher.Invoke(() =>
            {
                SelectedScan.Status = updated.Status;
                SelectedScan.Progress = updated.Progress;
                ScanStatus = updated.Status == AwvsScanStatus.Paused ? "已暂停" : updated.StatusLabel;
                CurrentScanPhase = updated.Status == AwvsScanStatus.Paused ? "暂停" : "—";
                StopPolling();

                PauseScanCommand.RaiseCanExecuteChanged();
                ResumeScanCommand.RaiseCanExecuteChanged();
                StopScanCommand.RaiseCanExecuteChanged();
            });

            AppendLog($"扫描已暂停: {SelectedScan.TargetAddress}");
        }
        catch (Exception ex)
        {
            AppendLog($"暂停扫描失败: {ex.Message}");
        }
    }

    private async Task ResumeSelectedScanAsync()
    {
        if (SelectedScan == null) return;
        try
        {
            await _awvsApiService.ResumeScanAsync(SelectedScan.ScanId);
            await Task.Delay(500);
            var updated = await _awvsApiService.GetScanStatusAsync(SelectedScan.ScanId);

            Application.Current.Dispatcher.Invoke(() =>
            {
                SelectedScan.Status = updated.Status;
                SelectedScan.Progress = updated.Progress;
                ScanStatus = "扫描已恢复";
                CurrentScanPhase = "扫描中";
                StartPolling();

                PauseScanCommand.RaiseCanExecuteChanged();
                ResumeScanCommand.RaiseCanExecuteChanged();
                StopScanCommand.RaiseCanExecuteChanged();
            });

            AppendLog($"扫描已恢复: {SelectedScan.TargetAddress}");
        }
        catch (Exception ex)
        {
            AppendLog($"恢复扫描失败: {ex.Message}");
        }
    }

    private async Task StopSelectedScanAsync()
    {
        if (SelectedScan == null) return;
        try
        {
            await _awvsApiService.AbortScanAsync(SelectedScan.ScanId);
            await Task.Delay(500);
            var updated = await _awvsApiService.GetScanStatusAsync(SelectedScan.ScanId);

            Application.Current.Dispatcher.Invoke(() =>
            {
                SelectedScan.Status = updated.Status;
                SelectedScan.Progress = updated.Progress;
                ScanStatus = "已中止";
                CurrentScanPhase = "—";
                IsScanning = false;
                StopPolling();

                PauseScanCommand.RaiseCanExecuteChanged();
                ResumeScanCommand.RaiseCanExecuteChanged();
                StopScanCommand.RaiseCanExecuteChanged();
            });

            AppendLog($"扫描已中止: {SelectedScan.TargetAddress}");
        }
        catch (Exception ex)
        {
            AppendLog($"中止扫描失败: {ex.Message}");
        }
    }

    private async Task ChangeScanStateAsync(AwvsScanTask task, string action)
    {
        if (task == null) return;
        try
        {
            switch (action)
            {
                case "pause":
                    await _awvsApiService.PauseScanAsync(task.ScanId);
                    task.Status = AwvsScanStatus.Paused;  // ★ 修复：之前错误地设为 Queued
                    AppendLog($"任务已暂停: {task.TargetAddress}");
                    break;
                case "resume":
                    await _awvsApiService.ResumeScanAsync(task.ScanId);
                    task.Status = AwvsScanStatus.Processing;
                    AppendLog($"任务已恢复: {task.TargetAddress}");
                    break;
                case "abort":
                    await _awvsApiService.AbortScanAsync(task.ScanId);
                    task.Status = AwvsScanStatus.Aborted;
                    AppendLog($"任务已中止: {task.TargetAddress}");
                    break;
            }

            // ★ 操作后从 API 获取真实状态，而不是乐观设置
            await Task.Delay(500); // 给 AWVS 一点时间切换状态
            var updated = await _awvsApiService.GetScanStatusAsync(task.ScanId);
            Application.Current.Dispatcher.Invoke(() =>
            {
                task.Status = updated.Status;
                task.Progress = updated.Progress;
            });


            await LoadScansAsync();

            // ★ 如果操作的是当前选中的扫描，同步刷新控制按钮
            if (SelectedScan?.ScanId == task.ScanId)
            {
                StopScanCommand.RaiseCanExecuteChanged();
                PauseScanCommand.RaiseCanExecuteChanged();
                ResumeScanCommand.RaiseCanExecuteChanged();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"{action} 操作失败: {ex.Message}");
        }
    }

    private async Task DeleteScanAsync(AwvsScanTask task)
    {
        if (task == null) return;
        try
        {
            await _awvsApiService.DeleteScanAsync(task.ScanId);
            Application.Current.Dispatcher.Invoke(() => Scans.Remove(task));
            AppendLog($"扫描已删除: {task.TargetAddress}");
        }
        catch (Exception ex)
        {
            AppendLog($"删除失败: {ex.Message}");
        }
    }

    //  扫描进度轮询
    private void StartPolling()
    {
        StopPolling();
        _pollCts = new CancellationTokenSource();
        _ = PollProgressAsync(_pollCts.Token);
    }

    private void StopPolling()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;
    }

    private async Task PollProgressAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_awvsApiService.IsConnected) break;

                var hasRunning = false;

                foreach (var scan in Scans.Where(s => s.IsRunning).ToList())
                {
                    try
                    {
                        var updated = await _awvsApiService.GetScanStatusAsync(scan.ScanId, ct);

                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            scan.Status = updated.Status;
                            scan.Progress = updated.Progress;
                            scan.CriticalCount = updated.CriticalCount;
                            scan.HighCount = updated.HighCount;
                            scan.MediumCount = updated.MediumCount;
                            scan.LowCount = updated.LowCount;
                            scan.InfoCount = updated.InfoCount;
                        });

                        if (scan.IsRunning) hasRunning = true;

                        if (SelectedScan?.ScanId == scan.ScanId)
                        {
                            ScanProgress = scan.Progress;
                            CurrentScanPhase = scan.Status == AwvsScanStatus.Processing ? "扫描中" : scan.StatusLabel;
                            ScanStatus = $"扫描中 - {scan.TargetAddress}";
                        }
                    }
                    catch { }
                }

                Application.Current.Dispatcher.Invoke(() =>
                    RunningCount = Scans.Count(s => s.IsRunning));

                if (!hasRunning && Scans.Any())
                {
                    var allFinished = Scans.All(s => s.IsFinished);
                    if (allFinished)
                    {
                        ScanStatus = "所有扫描已完成";
                        CurrentScanPhase = "—";
                        IsScanning = false;
                        break;  // ★ 全部完成后退出轮询
                    }
                }

                // ★ delay 放末尾，首次立即执行
                await Task.Delay(5000, ct);
            }
            catch (TaskCanceledException) { break; }
            catch (Exception ex)
            {
                AppendLog($"轮询异常: {ex.Message}");
                await Task.Delay(5000, ct);
            }
        }
    }

    /// <summary>处理服务层推送的进度更新事件</summary>
    private void OnScanProgressUpdated(AwvsScanTask updated)
    {
        // 同步到 Scans 集合
        var existing = Scans.FirstOrDefault(s => s.ScanId == updated.ScanId);
        if (existing == null) return;

        Application.Current.Dispatcher.Invoke(() =>
        {
            existing.Status = updated.Status;
            existing.Progress = updated.Progress;
            existing.CriticalCount = updated.CriticalCount;
            existing.HighCount = updated.HighCount;
            existing.MediumCount = updated.MediumCount;
            existing.LowCount = updated.LowCount;
            existing.InfoCount = updated.InfoCount;
        });
    }

    //  报告
    private async Task ViewReportAsync(AwvsScanTask task)
    {

        if (task == null) return;
        try
        {
            // ★ 先设置选中，再切换 Tab
            SelectedScan = task;

            SelectedTarget = Targets.FirstOrDefault(t => t.Id == task.TargetId);


            string sessionId = task.CurrentSessionId;
            if (string.IsNullOrEmpty(sessionId))
            {
                var fresh = await _awvsApiService.GetScanStatusAsync(task.ScanId);
                sessionId = fresh.CurrentSessionId;
                task.CurrentSessionId = sessionId;
            }

            if (!string.IsNullOrEmpty(sessionId))
            {
                await LoadVulnerabilitiesAsync(task.ScanId, sessionId);
            }

            // ★ 加载完数据后再切换 Tab，避免 Tab 切换时数据还没准备好
            SelectedTabIndex = 3;

            LoadScansAsync();

            // ★ 通知 UI 刷新选中状态
            //OnPropertyChanged(nameof(SelectedScan));

            AppendLog($"已加载报告: {task.TargetAddress}");
        }
        catch (Exception ex)
        {
            AppendLog($"查看报告失败: {ex.Message}");
        }
    }

    private async Task ExportReportAsync()
    {
        if (SelectedScan == null)
        {
            AppendLog("❌ 请先选择一个扫描任务");
            return;
        }

        try
        {
            IsBusy = true;
            AppendLog("📥 正在生成报告...");

            var templateId = SelectedReportTemplate?.Id
                ?? "11111111-1111-1111-1111-111111111111"; // 默认 Developer 模板

            var reportId = await _awvsApiService.CreateReportAsync(SelectedScan.ScanId, templateId);

            // 等待报告生成
            string downloadUrl = "";
            bool reportReady = false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));

            for (int i = 0; i < 30 && !cts.Token.IsCancellationRequested; i++)
            {
                await Task.Delay(3000, cts.Token);
                var (ready, url) = await _awvsApiService.CheckReportStatusAsync(reportId, cts.Token);
                if (ready)
                {
                    downloadUrl = url.FirstOrDefault(u => u.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
                    reportReady = true;
                    break;
                }
            }

            if (!reportReady)
            {
                AppendLog("⚠ 报告生成超时，请稍后在 AWVS 控制台下载");
                return;
            }

            // 下载报告
            var saveDialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"AWVS_Report_{DateTime.Now:yyyyMMdd_HHmmss}",
                Filter = "PDF 文件|*.pdf|HTML 文件|*.html|所有文件|*.*",
                DefaultExt = ".pdf"
            };

            if (saveDialog.ShowDialog() == true)
            {
                var bytes = await _awvsApiService.DownloadReportAsync(downloadUrl);
                await File.WriteAllBytesAsync(saveDialog.FileName, bytes);
                AppendLog($"报告已保存: {saveDialog.FileName}");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"导出报告失败: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    //  漏洞加载与筛选
    private async Task LoadVulnerabilitiesAsync(string scanId, string sessionId)
    {
        try
        {
            var list = await _awvsApiService.GetScanVulnerabilitiesAsync(scanId, sessionId);

            Application.Current.Dispatcher.Invoke(() =>
            {
                Vulnerabilities.Clear();
                foreach (var v in list) Vulnerabilities.Add(v);
            });

            ApplyVulnerabilityFilter();
            AppendLog($"已加载 {list.Count} 个漏洞");
        }
        catch (Exception ex)
        {
            AppendLog($"加载漏洞失败: {ex.Message}");
        }
    }

    private async Task LoadVulnerabilityDetailAsync(AwvsVulnerability vuln)
    {
        if (vuln == null || string.IsNullOrEmpty(vuln.Id)) return;
        var sessionId = SelectedScan?.CurrentSessionId;
        if (string.IsNullOrEmpty(sessionId)) return;

        try
        {
            var detail = await _awvsApiService.GetVulnerabilityDetailAsync(
                vuln.ScanId, sessionId, vuln.Id);

            vuln.Description = detail.Description;
            vuln.Impact = detail.Impact;
            vuln.Recommendation = detail.Recommendation;
            vuln.Request = detail.Request;
            vuln.Response = detail.Response;
            vuln.CweId = detail.CweId;
            vuln.CvssScore = detail.CvssScore;
            vuln.CvssVector = detail.CvssVector;
            vuln.CveIds = detail.CveIds;
            vuln.References = detail.References;

            // 刷新相关属性
            //RaisePropertyChanged(nameof(HasCve));
            //RaisePropertyChanged(nameof(HasImpact));
            //RaisePropertyChanged(nameof(HasRequest));
            //RaisePropertyChanged(nameof(HasResponse));
        }
        catch (Exception ex)
        {
            AppendLog($"加载漏洞详情失败: {ex.Message}");
        }
    }

    private void ApplyVulnerabilityFilter()
    {
        var filtered = Vulnerabilities.AsEnumerable();

        // 文本搜索
        if (!string.IsNullOrWhiteSpace(FilterText))
        {
            var keyword = FilterText.ToLower();
            filtered = filtered.Where(v =>
                v.VulnName.ToLower().Contains(keyword) ||
                v.AffectedUrl.ToLower().Contains(keyword) ||
                v.Parameter.ToLower().Contains(keyword) ||
                v.CveIds.Any(c => c.ToLower().Contains(keyword)) ||
                v.Description.ToLower().Contains(keyword));
        }

        // 严重等级筛选
        if (FilterSeverityItem?.Value != null)
            filtered = filtered.Where(v => (int)v.Severity == FilterSeverityItem.Value);

        // 状态筛选
        if (!string.IsNullOrEmpty(FilterStatusItem?.Key))
        {
            filtered = filtered.Where(v => FilterStatusItem.Key switch
            {
                "open" => !v.IsFalsePositive,
                "false_positive" => v.IsFalsePositive,
                _ => true
            });
        }

        // 置信度筛选
        if (!string.IsNullOrEmpty(FilterConfidenceItem?.Key))
            filtered = filtered.Where(v => v.Tags == FilterConfidenceItem.Key);

        Application.Current.Dispatcher.Invoke(() =>
        {
            FilteredVulnerabilities = new ObservableCollection<AwvsVulnerability>(
                filtered.OrderByDescending(v => v.Severity).ThenBy(v => v.VulnName));
            RaisePropertyChanged(nameof(FilteredVulnerabilities));
        });
    }

    private void ClearFilters()
    {
        FilterText = "";
        FilterSeverityItem = SeverityFilters?.FirstOrDefault();
        FilterStatusItem = StatusFilters?.FirstOrDefault();
        FilterConfidenceItem = ConfidenceFilters?.FirstOrDefault();
        ApplyVulnerabilityFilter();
    }

    //  生成 Bug（同步到缺陷追踪系统）
    private bool CanGenerateBugs() => SelectedScan != null && !IsGeneratingBugs && IsConnected;

    private async Task OnGenerateBugsAsync()
    {
        
        if (SelectedScan == null)
        {
            AppendLog("请先选择一个扫描任务");
            return;
        }

        IsGeneratingBugs = true;

        BugGenerationStatus = "正在获取漏洞数据...";

        try
        {

            var productName = _appContext.CurrentProductModel.ProductName;
            var version = _appContext.CurrentVersionModel.VersionNumber;

            var vulnerabilities = await _awvsApiService.GetScanVulnerabilitiesAsync(
                SelectedScan.ScanId, SelectedScan.CurrentSessionId);

            if (!vulnerabilities.Any())
            {
                BugGenerationStatus = "当前扫描无漏洞结果，未生成 Bug";
                AppendLog("当前扫描无漏洞结果，未生成 Bug");
                return;
            }

            var actionableVulns = vulnerabilities
                .Where(v => v.Severity >= AwvsSeverity.High)
                .OrderByDescending(v => v.Severity)
                .ToList();

            if (!actionableVulns.Any())
            {
                BugGenerationStatus = "当前扫描无高危及以上漏洞，未生成 Bug";
                AppendLog("当前扫描无高危及以上漏洞，未生成 Bug");
                return;
            }

            int count = 0;
            foreach (var v in actionableVulns)
            {
                _storage.SaveBug(VulnToBug(v, SelectedScan,productName,version));
                count++;
            }

            if (count > 0)
            {
                _ea.GetEvent<RefreshExplorerEvent>().Publish();
                BugGenerationStatus = $"已生成 {count} 个安全 Bug";
                AppendLog($"已从扫描 [{SelectedScan.TargetAddress}] 生成 {count} 个安全 Bug");
            }
        }
        catch (Exception ex)
        {
            BugGenerationStatus = $"生成 Bug 失败: {ex.Message}";
            AppendLog($"生成 Bug 失败: {ex.Message}");
        }
        finally
        {

            IsGeneratingBugs = false;
            GenerateBugsCommand.RaiseCanExecuteChanged();
        }
    }

    private TestBug VulnToBug(AwvsVulnerability v, AwvsScanTask scan,string productName,string version) => new()
    {
        Id = $"SEC-{DateTime.Now:yyMMdd_HHmmss}-{Guid.NewGuid().ToString()[..4]}",
        Name = $"[安全漏洞] {v.VulnName} @ {scan.TargetAddress}",
        ActualResult =
            $"发现安全漏洞: {v.VulnName}\n目标: {scan.TargetAddress}\n" +
            $"影响URL: {v.AffectedUrl}\n参数: {v.Parameter}\n" +
            $"CVSS: {v.CvssScore} ({v.SeverityLabel}) | CWE: {v.CweId}" +
            (v.CveIds.Any() ? $" | CVE: {string.Join(", ", v.CveIds)}" : ""),
        ExpectedResult = "目标不存在此漏洞",
        StepsToReproduce =
            $"1. 使用 AWVS 扫描 {scan.TargetAddress}\n" +
            $"2. 漏洞类型: {v.VulnName}\n" +
            $"3. 影响 URL: {v.AffectedUrl}\n" +
            $"4. 参数: {v.Parameter}\n\n{v.Description}",
        StackTrace =
            $"漏洞详情:\n{v.Description}\n\n" +
            $"影响说明:\n{v.Impact}\n\n" +
            $"修复建议:\n{v.Recommendation}\n\n" +
            (!string.IsNullOrEmpty(v.Request) ? $"HTTP 请求:\n{v.Request}\n\n" : "") +
            (!string.IsNullOrEmpty(v.Response) ? $"HTTP 响应:\n{v.Response}" : ""),
        Product = scan.TargetAddress,
        Module = $"安全扫描 - AWVS",
        Severity = v.Severity >= AwvsSeverity.Critical ? BugSeverity.Critical : BugSeverity.High,
        Priority = v.Severity >= AwvsSeverity.Critical ? 1 : 2,
        Status = BugStatus.Active,
        CreatedBy = "AWVS 自动化扫描",
        AssignedTo = _storage.ConfigModel.ZenTaoConfig.ZenDaoUser,
        ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        LastModifiedDate = DateTime.Now,
        ProductName=productName,
        Version=version,
    };

    //  AI 分析
    private bool CanAskAi() => SelectedScan != null && !IsAnalyzing && IsConnected;

    private async Task OnAskAiAsync()
    {
        if (SelectedScan == null) return;

        IsAnalyzing = true;
        AiAnalysisStatus = "正在获取扫描数据...";

        try
        {
            var vulnerabilities = await _awvsApiService.GetScanVulnerabilitiesAsync(
                SelectedScan.ScanId, SelectedScan.CurrentSessionId);

            if (!vulnerabilities.Any())
            {
                AiAnalysisResult = "该扫描未发现漏洞，无需分析。";
                AiAnalysisStatus = "完成";
                return;
            }

            // 打开 AI 面板
            _ea.GetEvent<OpenAiChatPanelEvent>().Publish();

            // 构建分析 prompt
            int criticalCount = vulnerabilities.Count(v => v.Severity == AwvsSeverity.Critical);
            int highCount = vulnerabilities.Count(v => v.Severity == AwvsSeverity.High);
            int mediumCount = vulnerabilities.Count(v => v.Severity == AwvsSeverity.Medium);
            int lowCount = vulnerabilities.Count(v => v.Severity == AwvsSeverity.Low);

            string prompt =
                $"## AWVS 安全扫描报告分析\n\n" +
                $"**目标:** {SelectedScan.TargetAddress}\n" +
                $"**扫描方案:** {SelectedScan.ProfileName}\n" +
                $"**扫描时间:** {SelectedScan.StartDate:yyyy-MM-dd HH:mm}\n\n" +
                $"**漏洞统计:** 危急:{criticalCount} 高危:{highCount} " +
                $"中危:{mediumCount} 低危:{lowCount} 总计:{vulnerabilities.Count}\n\n" +
                $"**前 10 高危漏洞:**\n" +
                string.Join("\n", vulnerabilities
                    .OrderByDescending(v => v.Severity)
                    .ThenBy(v => v.VulnName)
                    .Take(10)
                    .Select(v =>
                        $"- [{v.SeverityLabel} CVSS:{v.CvssScore}] {v.VulnName} " +
                        $"@ {v.AffectedUrl}" +
                        (!string.IsNullOrEmpty(v.Parameter) ? $" (参数: {v.Parameter})" : "") +
                        (!string.IsNullOrEmpty(v.CweId) ? $" | CWE-{v.CweId}" : ""))) +
                "\n\n**漏洞类型分布:**\n" +
                string.Join("\n", vulnerabilities
                    .GroupBy(v => v.VulnName)
                    .OrderByDescending(g => g.Max(v => v.Severity))
                    .ThenByDescending(g => g.Count())
                    .Take(10)
                    .Select(g => $"- {g.Key} × {g.Count()} (最高: {g.Max(v => v.SeverityLabel)})")) +
                "\n\n请分析此次 Web 应用扫描结果，列出最紧迫的修复项并给出优先级建议，" +
                "包括漏洞利用风险评估和具体修复方案。";

            _ea.GetEvent<AskAiEvent>().Publish(prompt);

            AiAnalysisStatus = "已发送至 AI 分析";
            AiAnalysisResult = "分析请求已发送，请查看 AI 对话面板。";
            AppendLog("🤖 已发送 AI 分析请求");
        }
        catch (Exception ex)
        {
            AiAnalysisStatus = $"AI 分析失败: {ex.Message}";
            AppendLog($"AI 分析失败: {ex.Message}");
        }
        finally
        {
            IsAnalyzing = false;
            AskAiCommand.RaiseCanExecuteChanged();
        }
    }

    //  工具方法
    private List<string> GetTargetUrls()
    {
        var urls = new List<string>();

        if (!string.IsNullOrWhiteSpace(TargetAddress))
            urls.Add(TargetAddress.Trim());

        if (!string.IsNullOrWhiteSpace(BulkTargets))
        {
            var lines = BulkTargets.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (!string.IsNullOrEmpty(trimmed) && !urls.Contains(trimmed))
                    urls.Add(trimmed);
            }
        }

        return urls;
    }

    #endregion
}