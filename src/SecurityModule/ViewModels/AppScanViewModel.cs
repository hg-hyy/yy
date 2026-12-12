
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Microsoft.Win32;
using Shared.Extensions;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;


namespace SecurityModule.ViewModels;

public class AppScanViewModel : BindableBase
{
    #region 属性

    private readonly IAppScanService _svc;
    private CancellationTokenSource? _downloadCts;

    private System.Windows.Threading.DispatcherTimer? _progressTimer;
    private ScanSession? _activeSession;
    private CancellationTokenSource? _scanCts;

    // 保存全量 Issues，用于筛选
    private readonly ObservableCollection<ScanIssue> _allIssues = new();

    // 任务持久化文件路径
    private static readonly string ScansFilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
        "TestStudio", "appscan.json");


    // 定义服务器地址属性
    private string _mcpServerUrl = "";   // 2026-11-19：不内置别人的环境地址，留空由用户在「连接」里填
    public string McpServerUrl
    {
        get => _mcpServerUrl;
        set => SetProperty(ref _mcpServerUrl, value);
    }

    private int _selectedTabIndex;
    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            // SetProperty 返回 bool，表示值是否真的发生了改变
            if (SetProperty(ref _selectedTabIndex, value))
            {
                // 当 Tab 索引改变后，触发自动刷新逻辑
                OnTabChanged(value);
            }
        }
    }

    private void OnTabChanged(int index)
    {

        // 0: 配置, 1: 扫描, 2: 任务, 3: 报告, 4: 漏洞
        switch (index)
        {
            case 2: // 任务 Tab
                OnRefreshScans();
                break;

            case 3: // 报告 Tab
                _ = OnRefreshReportsAsync();
                break;
        }
    }

    //  配置 Tab
    private bool _isConnecting;
    public bool IsConnecting
    {
        get => _isConnecting;
        set => SetProperty(ref _isConnecting, value);
    }

    private string _installPath = "";
    public string InstallPath
    {
        get => _installPath;
        set => SetProperty(ref _installPath, value);
    }

    private bool _isConfigured;
    public bool IsConfigured
    {
        get => _isConfigured;
        private set
        {
            if (SetProperty(ref _isConfigured, value))
            {
                RaisePropertyChanged(nameof(ConfigStatusColor));
                RaisePropertyChanged(nameof(ConfigStatusText));
                RaisePropertyChanged(nameof(ConfigStatusIcon));
            }
        }
    }

    private string _productVersion = "";
    public string ProductVersion
    {
        get => _productVersion;
        private set
        {
            if (SetProperty(ref _productVersion, value))
            {
                // 关键：当版本号变化时，必须通知 UI 重新读取依赖它的 Text 属性
                RaisePropertyChanged(nameof(ConfigStatusText));
            }
        }
    }

    private string _configError = "";
    public string ConfigError
    {
        get => _configError;
        private set => SetProperty(ref _configError, value);
    }
    public string ConfigStatusText => IsConfigured ? $"已连接 (V{ProductVersion})" : "未连接";
    public string ConfigStatusColor => IsConfigured ? "#10B981" : "#EF4444";
    public string ConfigStatusIcon => IsConfigured ? "✅" : "❌";

    //  扫描 Tab
    private bool _createNewScan = true;
    public bool CreateNewScan
    {
        get => _createNewScan;
        set
        {
            if (SetProperty(ref _createNewScan, value))
                RaisePropertyChanged(nameof(SelectExistingJob));
        }
    }
    public bool SelectExistingJob
    {
        get => !_createNewScan;
        set { if (value) CreateNewScan = false; }
    }

    private string _Url = "";
    public string Url
    {
        get => _Url;
        set => SetProperty(ref _Url, value);
    }

    private string _taskName = "";
    public string TaskName
    {
        get => _taskName;
        set => SetProperty(ref _taskName, value);
    }

    private string _selectedScanTemplate = "Default";
    public string SelectedScanTemplate
    {
        get => _selectedScanTemplate;
        set => SetProperty(ref _selectedScanTemplate, value);
    }

    private string _savePath = "";
    public string SavePath
    {
        get => _savePath;
        set => SetProperty(ref _savePath, value);
    }

    private bool _autoExportXml = true;
    public bool AutoExportXml
    {
        get => _autoExportXml;
        set => SetProperty(ref _autoExportXml, value);
    }


    private bool _incrementalScan = false;
    public bool IncrementalScan
    {
        get => _incrementalScan;
        set => SetProperty(ref _incrementalScan, value);
    }

    private bool _autoReport = true;
    public bool AutoReport
    {
        get => _autoReport;
        set => SetProperty(ref _autoReport, value);
    }


    // 1. 定义登录模式枚举或简单的 bool
    private bool _useLoginFile = false;
    public bool UseLoginFile
    {
        get => _useLoginFile;
        set
        {
            if (SetProperty(ref _useLoginFile, value))
            {
                RaisePropertyChanged(nameof(UseCredentials));
                StartScanCommand.RaiseCanExecuteChanged(); // 切换模式时重新校验按钮
            }
        }
    }

    public bool UseCredentials => !_useLoginFile;

    private string _loginUsername = "";
    public string LoginUsername
    {
        get => _loginUsername;
        set => SetProperty(ref _loginUsername, value);
    }

    private string _loginPassword = "";
    public string LoginPassword
    {
        get => _loginPassword;
        set => SetProperty(ref _loginPassword, value);
    }

    private string _loginFilePath = "";
    public string LoginFilePath
    {
        get => _loginFilePath;
        set => SetProperty(ref _loginFilePath, value);
    }

    private bool _isScanRunning;
    public bool IsScanRunning
    {
        get => _isScanRunning;
        set => SetProperty(ref _isScanRunning, value);
    }

    private string _scanStatusText = "";
    public string ScanStatusText
    {
        get => _scanStatusText;
        set => SetProperty(ref _scanStatusText, value);
    }

    private string _elapsedTime = "00:00:00";
    public string ElapsedTime
    {
        get => _elapsedTime;
        set => SetProperty(ref _elapsedTime, value);
    }

    //  任务 Tab
    public ObservableCollection<ScanTask> ScanTasks { get; }
    public ObservableCollection<string> RecentScanFiles { get; }
    public ObservableCollection<string> ScanTemplates { get; }

    private ScanTask? _selectedExistingJob;
    public ScanTask? SelectedExistingJob
    {
        get => _selectedExistingJob;
        set
        {
            if (SetProperty(ref _selectedExistingJob, value) && value != null)
            {
                SelectedTask = value;

                if (value.Config != null)
                {
                    var cfg = value.Config;

                    // 1. 填充基础信息
                    this.Url = cfg.StartingUrl;
                    this.TaskName = value.Name;
                    this.SelectedPolicy = cfg.TestPolicy;
                    this.SelectedTemplate = cfg.TemplateFilePath;
                    this.AutoExportXml = cfg.AutoExportXml;
                    this.SavePath = value.ScanFilePath;

                    // 2. 还原登录配置
                    this.UseLoginFile = cfg.UseLoginFile;
                    this.LoginFilePath = cfg.LoginFilePath;

                    // 3. 还原账号密码 (拆分 "user:pass")
                    if (!string.IsNullOrEmpty(cfg.Credentials) && cfg.Credentials.Contains(":"))
                    {
                        var parts = cfg.Credentials.Split(':', 2);
                        this.LoginUsername = parts[0];
                        this.LoginPassword = parts[1];
                    }
                    else
                    {
                        this.LoginUsername = "";
                        this.LoginPassword = "";
                    }
                }


                StartScanCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private ScanTask? _selectedTask;
    public ScanTask? SelectedTask
    {
        get => _selectedTask;
        set => SetProperty(ref _selectedTask, value);
    }

    private bool _showXmlReports = false;
    public bool ShowXmlReports
    {
        get => _showXmlReports;
        set { if (SetProperty(ref _showXmlReports, value)) _ = OnRefreshReportsAsync(); }
    }

    private string _logContent = "";
    public string LogContent
    {
        get => _logContent;
        set => SetProperty(ref _logContent, value); // 确保你的基类支持 INotifyPropertyChanged
    }

    //  报告 Tab
    public ObservableCollection<ScanReport> ScanReports { get; }
    public ObservableCollection<string> ScanReportFormats { get; }
    public ObservableCollection<string> SeverityLevels { get; }
    public ObservableCollection<ReportTemplate> ReportTemplates { get; }

    private ReportTemplate? _selectedReportTemplate;
    public ReportTemplate? SelectedReportTemplate
    {
        get => _selectedReportTemplate;
        set => SetProperty(ref _selectedReportTemplate, value);
    }

    private ScanReport? _selectedReport;
    public ScanReport? SelectedReport
    {
        get => _selectedReport;
        set
        {
            if (SetProperty(ref _selectedReport, value))
            {
                DownloadPdfCommand.RaiseCanExecuteChanged();
                DownloadXmlCommand.RaiseCanExecuteChanged();
                RaisePropertyChanged(nameof(CurrentVulnerabilitySource));

                // 【关键修复】：如果选中了报告，自动异步加载其漏洞详情
                if (value != null)
                {
                    _ = LoadVulnFromXmlAsync(value);
                }
            }
        }
    }

    public string CurrentVulnerabilitySource => SelectedTask != null
    ? $"当前任务名称：{SelectedTask.Name} ({SelectedTask.Url})"
    : (SelectedReport != null ? $"当前查看报告：{SelectedReport.Name}" : "未选择数据源");

    private string _selectedReportFormat = "PDF";
    public string SelectedReportFormat
    {
        get => _selectedReportFormat;
        set => SetProperty(ref _selectedReportFormat, value);
    }

    private string _minReportSeverity = "中危";
    public string MinReportSeverity
    {
        get => _minReportSeverity;
        set => SetProperty(ref _minReportSeverity, value);
    }

    // 定义集合属性
    private ObservableCollection<string> _availablePolicies = new();
    public ObservableCollection<string> AvailablePolicies
    {
        get => _availablePolicies;
        set => SetProperty(ref _availablePolicies, value);
    }

    private string _selectedPolicy = "Default";
    public string SelectedPolicy
    {
        get => _selectedPolicy;
        set => SetProperty(ref _selectedPolicy, value);
    }

    private ObservableCollection<string> _availableTemplates = new();
    public ObservableCollection<string> AvailableTemplates
    {
        get => _availableTemplates;
        set => SetProperty(ref _availableTemplates, value);
    }

    private string _selectedTemplate = "";
    public string SelectedTemplate
    {
        get => _selectedTemplate;
        set => SetProperty(ref _selectedTemplate, value);
    }

    private int _criticalCount, _highCount, _mediumCount, _lowCount, _infoCount;
    public int CriticalCount { get => _criticalCount; set => SetProperty(ref _criticalCount, value); }
    public int HighCount { get => _highCount; set => SetProperty(ref _highCount, value); }
    public int MediumCount { get => _mediumCount; set => SetProperty(ref _mediumCount, value); }
    public int LowCount { get => _lowCount; set => SetProperty(ref _lowCount, value); }
    public int InfoCount { get => _infoCount; set => SetProperty(ref _infoCount, value); }

    //  漏洞 Tab
    public ObservableCollection<ScanIssue> ScanIssues { get; }
    public ObservableCollection<string> SeverityFilters { get; }
    public ObservableCollection<string> StatusFilters { get; }

    private ScanIssue? _selectedIssue;
    public ScanIssue? SelectedIssue
    {
        get => _selectedIssue;
        //set => SetProperty(ref _selectedIssue, value);
        set
        {
            // SetProperty 返回 bool，表示值是否真的发生了改变
            if (SetProperty(ref _selectedIssue, value))
            {
                // 当 Tab 索引改变后，触发自动刷新逻辑
                CopyIssueInfoCommand.RaiseCanExecuteChanged();
                SearchCveCommand.RaiseCanExecuteChanged();

            }
        }
    }

    private string _issueSearchText = "";
    public string IssueSearchText
    {
        get => _issueSearchText;
        set
        {
            if (SetProperty(ref _issueSearchText, value))
                ApplyIssueFilter();
        }
    }

    private string _selectedSeverityFilter = "全部";
    public string SelectedSeverityFilter
    {
        get => _selectedSeverityFilter;
        set
        {
            if (SetProperty(ref _selectedSeverityFilter, value))
                ApplyIssueFilter();
        }
    }

    private string _selectedStatusFilter = "全部";
    public string SelectedStatusFilter
    {
        get => _selectedStatusFilter;
        set
        {
            if (SetProperty(ref _selectedStatusFilter, value))
                ApplyIssueFilter();
        }
    }

    private bool _isDownloading = false;
    public bool IsDownloading
    {
        get => _isDownloading;
        set
        {
            // 使用 BindableBase 的 SetProperty，返回 bool 值代表属性是否真正发生改变
            if (SetProperty(ref _isDownloading, value))
            {
                // 状态变更时，强制通知 WPF 重新评估 Command 的 CanExecute 状态
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private double _downloadProgress;
    public double DownloadProgress
    {
        get => _downloadProgress;
        set => SetProperty(ref _downloadProgress, value);
    }

    private string _statusText = "";
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    private bool _isGeneratingBugs;
    public bool IsGeneratingBugs { get => _isGeneratingBugs; set => SetProperty(ref _isGeneratingBugs, value); }

    private bool _isAnalyzing;
    public bool IsAnalyzing { get => _isAnalyzing; set => SetProperty(ref _isAnalyzing, value); }

    private bool _isGeneratingReport;
    public bool IsGeneratingReport
    {
        get => _isGeneratingReport;
        set => SetProperty(ref _isGeneratingReport, value);
    }

    #endregion

    #region 命令
    public DelegateCommand<string> DAskAiCommand { get; }
    public DelegateCommand CopyIssueInfoCommand { get; }
    public DelegateCommand SearchCveCommand { get; }
    public DelegateCommand ExportCommand { get; }
    public DelegateCommand GenerateBugsCommand { get; }
    public DelegateCommand AskAiCommand { get; }
    public DelegateCommand DownloadHtmlCommand { get; }
    public DelegateCommand DownloadPdfCommand { get; }
    public DelegateCommand DownloadXmlCommand { get; }
    public DelegateCommand<ScanReport> DeleteReportCommand { get; }
    public DelegateCommand RefreshIssuesCommand { get; }
    public DelegateCommand MarkFixedCommand { get; }
    public DelegateCommand MarkFalsePositiveCommand { get; }
    public DelegateCommand<ScanTask> StopJobCommand { get; }
    public DelegateCommand<ScanTask> ResumeJobCommand { get; }
    public DelegateCommand UploadLoginFileCommand { get; }
    public DelegateCommand AutoDetectCommand { get; }
    public DelegateCommand ConfigureCommand { get; }
    public DelegateCommand ImportXmlCommand { get; }
    public DelegateCommand ImportScanFileCommand { get; }
    public DelegateCommand SetCreateNewJobCommand { get; }
    public DelegateCommand SetSelectExistingJobCommand { get; }
    public DelegateCommand<string> SetUseLoginFileCommand { get; }
    public DelegateCommand StartScanCommand { get; }
    public DelegateCommand RefreshJobsCommand { get; }
    public DelegateCommand<ScanTask> DeleteJobCommand { get; }
    public DelegateCommand<object> ViewJobIssuesCommand { get; }
    public DelegateCommand GenerateReportCommand { get; }
    public DelegateCommand ExportXmlReportCommand { get; }
    public DelegateCommand ExportFormattedReportCommand { get; }
    public DelegateCommand RefreshReportsCommand { get; }

    #endregion

    #region ctor

    private readonly IEventAggregator _ea;

    private IStorageService _storageService;

    private IStudioInterface _appContext;

    public AppScanViewModel(IAppScanService service, IEventAggregator ea, IStorageService storageService,IStudioInterface studioInterface)
    {
        _svc = service;

        _ea = ea;

        _storageService = storageService;

        _appContext = studioInterface;

        LoadConfig();

        // 基础集合
        ScanReportFormats = new ObservableCollection<string> { "PDF", "HTML", "XML" };
        SeverityLevels = new ObservableCollection<string> { "严重", "高危", "中危", "低危", "信息" };
        SeverityFilters = new ObservableCollection<string> { "全部", "严重", "高危", "中危", "低危", "信息" };
        StatusFilters = new ObservableCollection<string> { "全部", "新发现", "已确认", "已修复", "误报" };
        ScanTasks = new ObservableCollection<ScanTask>();
        ScanIssues = new ObservableCollection<ScanIssue>();
        ScanReports = new ObservableCollection<ScanReport>();
        RecentScanFiles = new ObservableCollection<string>();

        ReportTemplates = new ObservableCollection<ReportTemplate>
        {
            new() { Id = "Default",         Name = "Default"               },
            new() { Id = "executive",       Name = "Executive Summary"     },
            new() { Id = "detailed",        Name = "Detailed Findings"     },
            new() { Id = "compliance",      Name = "Compliance Report"     },
            new() { Id = "owasp",           Name = "OWASP Top 10"         },
            new() { Id = "pci",             Name = "PCI DSS"              },
        };
        SelectedReportTemplate = ReportTemplates.First();

        UploadLoginFileCommand = new DelegateCommand(async () => await ExecuteUploadLoginFileAsync());


        ConfigureCommand = new DelegateCommand(ExecuteConfigure, CanExecuteConfigure)
            .ObservesProperty(() => InstallPath)
            .ObservesProperty(() => IsConnecting)
            .ObservesProperty(() => IsConfigured);


        ImportXmlCommand = new DelegateCommand(ExecuteImportXml, CanImportFile)
                                    .ObservesProperty(() => IsConfigured);

        ImportScanFileCommand = new DelegateCommand(ExecuteImportScan, CanImportFile)
                                    .ObservesProperty(() => IsConfigured);

        SetCreateNewJobCommand = new DelegateCommand(() => CreateNewScan = true);

        SetSelectExistingJobCommand = new DelegateCommand(() => CreateNewScan = false);

        SetUseLoginFileCommand = new DelegateCommand<string>((p) => UseLoginFile = bool.Parse(p));

        StartScanCommand = new DelegateCommand(OnStartScan, CanStartScan)
            .ObservesProperty(() => IsConfigured)
            .ObservesProperty(() => Url)
            .ObservesProperty(() => UseLoginFile)
            .ObservesProperty(() => LoginUsername)
            .ObservesProperty(() => LoginPassword)
            .ObservesProperty(() => LoginFilePath);

        StopJobCommand = new DelegateCommand<ScanTask>(OnStopScan);

        ResumeJobCommand = new DelegateCommand<ScanTask>(OnResumeScan);

        RefreshJobsCommand = new DelegateCommand(OnRefreshScans);

        DeleteJobCommand = new DelegateCommand<ScanTask>(ExecuteDeleteScanJob, (job) => job != null);

        ViewJobIssuesCommand = new DelegateCommand<object>(OnViewScanIssues);


        GenerateReportCommand = new DelegateCommand(OnGenerateReport, CanGenerateReport)
                                    .ObservesProperty(() => SelectedTask)
                                    .ObservesProperty(() => IsGeneratingReport);

        ExportXmlReportCommand = new DelegateCommand(OnExportXmlReport, CanExportReport)
                                            .ObservesProperty(() => SelectedReport);

        ExportFormattedReportCommand = new DelegateCommand(OnExportFormattedReport, CanExportReport)
                                            .ObservesProperty(() => SelectedReport);

        RefreshReportsCommand = new DelegateCommand(async () => await OnRefreshReportsAsync());


        DownloadHtmlCommand = new DelegateCommand(() => StartDownloadFlowAsync(".html"), () => SelectedReport != null && !IsDownloading)
            .ObservesProperty(() => SelectedReport)
            .ObservesProperty(() => IsDownloading);

        DownloadPdfCommand = new DelegateCommand(() => StartDownloadFlowAsync(".pdf"), () => SelectedReport != null && !IsDownloading)
            .ObservesProperty(() => SelectedReport)
            .ObservesProperty(() => IsDownloading);

        DownloadXmlCommand = new DelegateCommand(() => StartDownloadFlowAsync(".xml"), () => SelectedReport != null && !IsDownloading)
            .ObservesProperty(() => SelectedReport)
            .ObservesProperty(() => IsDownloading);


        DeleteReportCommand = new DelegateCommand<ScanReport>(OnDeleteReport);

        RefreshIssuesCommand = new DelegateCommand(OnRefreshIssues);

        MarkFixedCommand = new DelegateCommand(ExecuteMarkFixed, () => SelectedIssue != null)
                                        .ObservesProperty(() => SelectedIssue);

        MarkFalsePositiveCommand = new DelegateCommand(ExecuteMarkFalsePositive, () => SelectedIssue != null)
                                        .ObservesProperty(() => SelectedIssue);

        ExportCommand = new DelegateCommand(
            async () => await ExportReportAsync(),
            () => SelectedReport != null && SelectedReport.ScanIssues.Any())
            .ObservesProperty(() => SelectedReport);

        GenerateBugsCommand = new DelegateCommand(async () => await GenerateBugs(), CanGenerateBugs)
            .ObservesProperty(() => SelectedReport);

        AskAiCommand = new DelegateCommand(async () => await AskAiAnalysis(), CanAskAi)
            .ObservesProperty(() => SelectedReport);


        // 构造函数中
        DAskAiCommand = new DelegateCommand<string>(ExecuteAskAi, _ => SelectedIssue != null);
        CopyIssueInfoCommand = new DelegateCommand(ExecuteCopyIssueInfo, () => SelectedIssue != null);
        SearchCveCommand = new DelegateCommand(ExecuteSearchCve, () => SelectedIssue != null);

    }

    #endregion

    #region 命令实现

    #region bug

    private bool CanGenerateBugs() => SelectedReport != null && !IsGeneratingBugs && IsConfigured;

    private async Task GenerateBugs()
    {
        // 1. 基础状态校验
        var report = SelectedReport;
        if (report == null)
        {
            LogService.Instance.AddLog("AppScan", "请先在报告列表中选择一份报告", "warning");
            return;
        }

        if (IsGeneratingBugs) return;

        // 2. 漏洞数据校验
        // 优先使用 report.ScanIssues，如果为空则尝试使用缓存的 _allIssues
        var targetIssues = report.ScanIssues?.Any() == true
            ? report.ScanIssues
            : _allIssues.ToList(); // 这里确保即使 SelectedReport 对象没刷出来，只要 UI 列表有数据也能生成

        if (targetIssues == null || !targetIssues.Any())
        {
            LogService.Instance.AddLog("AppScan", "当前选中报告无漏洞结果，无法生成 Bug", "warning");
            return;
        }

        try
        {
            IsGeneratingBugs = true;

            ScanStatusText = "正在生成 Bug...";

            // 3. 筛选漏洞 (只处理 高危 和 危急)
            var highSeverityIssues = targetIssues
                .Where(r => r.Severity >= ScanSeverity.High)
                .ToList();


            var groupedIssues = highSeverityIssues
           .GroupBy(i => i.Name ?? i.Name)
           .ToList();

            if (!groupedIssues.Any())
            {
                LogService.Instance.AddLog("AppScan", "报告中未发现高危以上级别的漏洞，跳过生成", "info");
                return;
            }

            // 4. 异步处理 I/O 操作，避免 UI 卡死
            int bugCount = 0;
            await Task.Run(() =>
            {
                foreach (var group in groupedIssues)
                {
                    // 将这一组漏洞（同一个名字，不同URL）合并为一个 Bug
                    var consolidatedBug = GroupToBug(group.Key, group.ToList(), report);
                    _storageService.SaveBug(consolidatedBug);
                    bugCount++;
                }
            });

            // 5. 结果通知
            if (bugCount > 0)
            {
                _ea.GetEvent<RefreshExplorerEvent>().Publish();

                LogService.Instance.AddLog("AppScan",
                    $"成功从任务 [{report.JobName}] 中同步 {bugCount} 个高风险漏洞至缺陷库", "success");
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("AppScan", $"生成 Bug 过程中发生错误: {ex.Message}", "error");
        }
        finally
        {
            IsGeneratingBugs = false;
            ScanStatusText = "就绪";
        }
    }

    private TestBug GroupToBug(string bugName, List<ScanIssue> instances, ScanReport r)
    {
        // 获取这组漏洞中严重程度最高的一个作为基准
        var baseIssue = instances.OrderByDescending(i => i.Severity).First();

        // 提取所有唯一的受影响 URL
        var affectedUrls = instances.Select(i => i.Url).Distinct().ToList();

        // 提取所有唯一的 CVE
        var cveList = instances.SelectMany(i => i.CveIds ?? new List<string>()).Distinct().ToList();
        string cveString = cveList.Any() ? string.Join(", ", cveList) : "N/A";

        // 构造受影响范围的文本
        string impactScope = string.Join("\n- ", affectedUrls);

        // 构造 ID
        string uniqueId = $"SEC-{DateTime.Now:yyyyMMdd}-{bugName.GetHashCode():X4}";


        var p = _appContext.CurrentProductModel.ProductName;
        var v = _appContext.CurrentVersionModel.VersionNumber;

        return new TestBug
        {
            Id = uniqueId,
            Name = $"[{baseIssue.SeverityLabel}] {bugName} (共影响 {affectedUrls.Count} 处)",

            ActualResult = $"""
            【漏洞描述】：{baseIssue.Description ?? "多个页面存在此安全缺陷。"}
            【受影响范围】：共 {affectedUrls.Count} 个位置：
            - {impactScope}
            
            【威胁分类】：{baseIssue.IssueType}
            【最高评分】：CVSS {baseIssue.CvssScore:F1} ({baseIssue.SeverityLabel})
            【CVE 编号】：{cveString}
            """,

            ExpectedResult = "目标服务器所有相关 URL 均应修复此漏洞。建议实施全局统一的输入过滤或安全配置，确保此类漏洞在整个应用范围内消除。",

            StepsToReproduce = $"""
            1. 该漏洞在多个位置被发现。
            2. 以其中一处为例进行验证：{baseIssue.Url}
            3. 测试报文示例：
            ---
            {baseIssue.HttpRequest ?? "请参考 AppScan 详细报告"}
            ---
            """,

            StackTrace = $"""
            ### 修复建议
            {baseIssue.Remediation}

            ### 典型响应证据 (来自 {baseIssue.Url})
            ```http
            {baseIssue.HttpResponse ?? "无"}
            ```
            """,

            Product = r.JobName,
            Module = $"安全扫描 / {baseIssue.IssueType}",
            Severity = baseIssue.Severity switch
            {
                ScanSeverity.Critical => BugSeverity.Critical,
                ScanSeverity.High => BugSeverity.High,
                _ => BugSeverity.High
            },
            Priority = 1,
            Status = BugStatus.Active,
            CreatedBy = "AppScan 自动化合并生成",
            AssignedTo = _storageService.ConfigModel?.ZenTaoConfig?.ZenDaoUser ?? new ZenDaoUser(),
            ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            LastModifiedDate = DateTime.Now,
            ProductName=p,
            Version=v
        };
    }

    #endregion

    #region AskAi

    private bool CanAskAi() => SelectedReport != null && !IsAnalyzing && IsConfigured;

    private async Task AskAiAnalysis()
    {
        var report = SelectedReport;
        if (report == null || !report.ScanIssues.Any())
        {
            LogService.Instance.AddLog("AppScan", "无有效漏洞数据可供 AI 分析", "warning");
            return;
        }

        if (IsAnalyzing) return;

        try
        {

            _ea.GetEvent<OpenAiChatPanelEvent>().Publish();

            // 提取前 5 个最严重的漏洞详情，给 AI 提供更多上下文
            var topIssues = report.ScanIssues
                .OrderByDescending(i => i.CvssScore)
                .Take(5)
                .Select(i => $"- **{i.Name}** (CVSS: {i.CvssScore:F1})\n  - URL: {i.Url}\n  - 建议: {i.Remediation.Replace("\n", " ")}")
                .ToList();

            string prompt = $"""
        # 你是一位资深网络安全专家 (CISP/CISSP)
        请对以下 **AppScan** 的扫描结果进行深度专业分析，并给出中肯的修复建议。

        ## 1. 扫描概览
        - **项目名称**: {report.JobName}
        - **目标地址**: {report.TargetUrl}
        - **扫描时段**: {report.ScanStart:MM-dd HH:mm} 至 {report.ScanEnd:MM-dd HH:mm}
        - **漏洞总数**: {report.TotalCount} (危急:{report.CriticalCount}, 高危:{report.HighCount}, 中危:{report.MediumCount}, 低危:{report.LowCount})
        - **最高风险评分**: {report.MaxScore:F1}

        ## 2. 核心漏洞详情 (Top 5)
        {string.Join("\n", topIssues)}

        ## 3. 请按以下结构输出分析报告：
        ### A. 整体安全风险评估
        (请根据漏洞分布情况，评估该系统的整体防御水平及可能面临的攻击场景)

        ### B. 重点漏洞修复路线图
        (请将上述漏洞按修复紧急程度排序，并简述理由，特别是是否存在可以被一并修复的关联漏洞)

        ### C. 专家级修复方案指导
        (针对 Top 3 漏洞，提供超越工具默认建议的深度防御方案，例如架构调整、WAF 规则建议等)

        ### D. 预防性改进建议
        (为了减少此类漏洞再次出现，在开发阶段和配置管理上应做哪些改进？)

        ---
        请使用专业、简洁的中文回复。
        """;

            _ea.GetEvent<AskAiEvent>().Publish(prompt);
        }
        catch (Exception)
        {

            throw;
        }
        finally
        {
            IsAnalyzing = false;
            AskAiCommand.RaiseCanExecuteChanged();
        }

    }

    private async void ExecuteAskAi(string? mode)
    {
        if (SelectedIssue == null) return;
        _ea.GetEvent<OpenAiChatPanelEvent>().Publish();


        var prompt = mode switch
        {
            "explain" => BuildExplainPrompt(SelectedIssue),
            "fix" => BuildFixPrompt(SelectedIssue),
            "impact" => BuildImpactPrompt(SelectedIssue),
            "poc" => BuildPocPrompt(SelectedIssue),
            _ => BuildExplainPrompt(SelectedIssue)
        };
        _ea.GetEvent<AskAiEvent>().Publish(prompt);

        // 调用 AI 服务（流式输出）

    }

    private string BuildExplainPrompt(ScanIssue issue)
    {
        return $"""
        你是一位 Web 应用安全专家。请用中文详细解释以下漏洞：

        漏洞名称: {issue.Name}
        严重等级: {issue.SeverityLabel}
        影响 URL: {issue.Url}
        漏洞类型: {issue.IssueType}
        CVSS 评分: {issue.CvssScore}
        描述: {issue.Description}

        请从以下角度分析：
        1. 这个漏洞的原理是什么？攻击者如何利用它？
        2. 在真实场景中可能造成什么危害？
        3. 与哪些 CWE/OWASP Top 10 分类相关？
        """;
    }

    private string BuildFixPrompt(ScanIssue issue)
    {
        return $"""
        你是一位 Web 应用安全专家。请针对以下漏洞提供详细的修复方案：

        漏洞名称: {issue.Name}
        影响 URL: {issue.Url}
        漏洞类型: {issue.IssueType}
        当前修复建议: {issue.Remediation}

        请提供：
        1. 根本原因分析
        2. 具体代码层面的修复方案（给出示例代码）
        3. 配置层面的加固建议
        4. 修复后的验证方法
        """;
    }

    private string BuildImpactPrompt(ScanIssue issue)
    {
        return $"""
        你是一位 Web 应用安全专家。请评估以下漏洞的影响范围：

        漏洞名称: {issue.Name}
        CVSS 评分: {issue.CvssScore}
        影响 URL: {issue.Url}
        描述: {issue.Description}

        请分析：
        1. 机密性影响（数据泄露的可能性和范围）
        2. 完整性影响（数据被篡改的可能性）
        3. 可用性影响（服务中断的可能性）
        4. 攻击复杂度和先决条件
        5. 结合业务场景的实际风险评级建议
        """;
    }

    private string BuildPocPrompt(ScanIssue issue)
    {
        return $"""
        你是一位 Web 应用安全测试专家。请为以下漏洞生成安全验证测试用例（仅用于授权测试）：

        漏洞名称: {issue.Name}
        影响 URL: {issue.Url}
        漏洞类型: {issue.IssueType}
        HTTP 请求: {issue.HttpRequest}

        请提供：
        1. 手动验证步骤
        2. 使用 curl 或 Python requests 的自动化验证脚本
        3. 预期的漏洞触发响应特征
        4. 安全测试注意事项
        """;
    }

    private void ExecuteCopyIssueInfo()
    {
        if (SelectedIssue == null) return;

        var info = $"""
        漏洞: {SelectedIssue.Name}
        等级: {SelectedIssue.SeverityLabel}
        URL: {SelectedIssue.Url}
        类型: {SelectedIssue.IssueType}
        CVSS: {SelectedIssue.CvssScore}
        描述: {SelectedIssue.Description}
        修复: {SelectedIssue.Remediation}
        """;

        Clipboard.SetText(info);
    }

    private void ExecuteSearchCve()
    {
        if (SelectedIssue == null) return;
        var query = Uri.EscapeDataString(SelectedIssue.Name);
        Process.Start(new ProcessStartInfo
        {
            FileName = $"https://cve.mitre.org/cgi-bin/cvekey.cgi?keyword={query}",
            UseShellExecute = true
        });
    }

    #endregion

    #region 手动探索

    //[McpServerTool]
    //[Description("[AppScan] 基于手工录制的流量文件(HAR/EXD)进行安全扫描。")]
    //public async Task<string> ScanWithManualTraffic(
    //[Description("手工探索文件的物理路径")] string trafficFilePath,
    //[Description("目标 .scan 文件保存路径")] string destScanPath)
    //{
    //    // 命令示例：exec /mef "C:\traffics\login_flow.har" /d "C:\scans\result.scan" /rt Xml /rf "..."
    //    var args = $"exec /mef \"{trafficFilePath}\" /d \"{destScanPath}\" /rt Xml /rf \"{Path.ChangeExtension(destScanPath, ".xml")}\"";

    //    // 执行并返回结果...
    //    return await ExecuteAppScan(args);
    //}

    #endregion
    private void ClearVulnerabilityData()
    {
        // 1. 清空列表
        ScanIssues.Clear();
        _allIssues.Clear();

        // 2. 重置计数器
        CriticalCount = 0;
        HighCount = 0;
        MediumCount = 0;
        LowCount = 0;
        InfoCount = 0;

        // 3. 重置选中项
        SelectedIssue = null;

        // 4. 通知上下文描述更新（显示“未选择数据源”）
        RaisePropertyChanged(nameof(CurrentVulnerabilitySource));
    }
    // 配置
    private bool CanImportFile() => IsConfigured;

    private async void ExecuteImportXml()
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 AppScan XML 报告",
            Filter = "AppScan XML 报告|*.xml",
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            ScanStatusText = "正在上传并解析报告…";

            // XML 是文本，直接读取内容传给服务端的 xmlContent 参数
            var xmlContent = await File.ReadAllTextAsync(dlg.FileName);
            var report = await _svc.ImportXmlReportFromContentAsync(xmlContent, dlg.FileName);

            LoadReport(report);
            ScanStatusText = $"已导入 {report.ScanIssues.Count} 个漏洞";
            SelectedTabIndex = 4;
        }
        catch (Exception ex)
        {
            ScanStatusText = "导入失败";
            MessageBoxEx.Show($"XML 解析失败：\n{ex.Message}", "导入错误", MessageBoxType.Error, false);
        }
    }

    private async void ExecuteImportScan()
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 AppScan .scan 文件",
            Filter = "AppScan 扫描文件|*.scan",
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            ScanStatusText = "正在上传 .scan 文件到服务端";

            var serverScanPath = await _svc.UploadFileAsync(dlg.FileName, "scans");

            ScanStatusText = "正在解析扫描结果";

            var scanTask = await _svc.ImportScanFileAsync(serverScanPath);

            ScanTasks.Add(scanTask);

            // 如果当前正在“已有任务”模式，立刻同步到界面
            if (SelectExistingJob)
            {
                Url = scanTask.Url;

                TaskName = scanTask.Name;

                StartScanCommand.RaiseCanExecuteChanged();
            }

            SaveScan();//导入scan

            if (scanTask.TotalIssues > 0)
                UpdateSeveritySummary(scanTask);

            ScanStatusText = $"已导入：{scanTask.Name}（{scanTask.TotalIssues} 个漏洞）";

            SelectedTabIndex = 2;

            LogService.Instance.AddLog("appscan",
                $"导入 .scan 文件成功：{dlg.FileName}，漏洞数：{scanTask.TotalIssues}", "info");
        }
        catch (Exception ex)
        {
            ScanStatusText = "导入失败";
            LogService.Instance.AddLog("appscan", $"导入 .scan 文件失败：{ex.Message}", "error");
        }
    }

    private async void ExecuteDeleteScanJob(ScanTask? job)
    {
        if (job is null) return;
        var r = MessageBox.Show(
            $"确定要删除任务 \"{job.Name}\" 吗？",
            "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r != MessageBoxResult.Yes) return;

        // 如果是当前活跃扫描，先停止
        if (_activeSession != null && _activeSession.Id == job.Id)
        {
            _scanCts?.Cancel();
            await _svc.StopScanAsync(_activeSession);
            StopScanTimer();
            IsScanRunning = false;
        }

        try
        {
            if (!string.IsNullOrEmpty(job.Id))
                await _svc.CleanupSessionAsync(job.Id, deleteFiles: false);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("appscan", $"服务端清理会话失败：{ex.Message}", "warn");
        }

        if (SelectedTask == job)
        {

            SelectedTask = null;
            ClearVulnerabilityData();
        }
        ScanTasks.Remove(job);
        SaveScan();//删除scan
        LogService.Instance.AddLog("appscan", $"已删除任务：{job.Name}", "info");
    }

    private async Task ExecuteUploadLoginFileAsync()
    {
        // 移除 if (job == null) 检查，因为我们现在直接操作 ViewModel 的属性

        var openFileDialog = new OpenFileDialog
        {
            Filter = "AppScan登录文件 (*.scanset;*.login)|*.scanset;*.login",
            Title = "选择登录文件"
        };

        if (openFileDialog.ShowDialog() == true)
        {
            try
            {
                ScanStatusText = "正在上传登录文件...";
                // 1. 调用服务上传文件
                string serverPath = await _svc.UploadFileAsync(openFileDialog.FileName, "logins");

                // 2. 更新 ViewModel 的属性（对应 XAML 中 TextBox 绑定的 LoginFilePath）
                this.LoginFilePath = serverPath;

                // 3. 如果当前是在“选择已有任务”模式下，同步更新选中的 Job 对象
                if (SelectExistingJob && SelectedExistingJob != null)
                {
                    LogService.Instance.AddLog("appscan", $"任务 {SelectedExistingJob.Name} 登录文件已更新", "info");
                }

                LogService.Instance.AddLog("appscan", $"登录文件上传成功: {Path.GetFileName(openFileDialog.FileName)}", "info");
                ScanStatusText = "登录文件已就绪";
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("appscan", $"上传失败: {ex.Message}", "error");
                ScanStatusText = "上传失败";
            }
        }
    }

    private bool CanExecuteConfigure()
    {
        // 正在连接时不可点
        if (IsConnecting) return false;

        // 如果已经连接，允许点（为了断开）
        if (IsConfigured) return true;

        // 未连接时，必须有 URL 才能点
        return !string.IsNullOrWhiteSpace(McpServerUrl);
    }

    private async void ExecuteConfigure()
    {
        // 逻辑切换：如果已连接，则执行断开
        if (IsConfigured)
        {
            try
            {
                await _svc.DisconnectAsync();
                IsConfigured = false;
                ProductVersion = "";
                ConfigError = "";
                ScanStatusText = "已断开与服务端的连接";
            }
            catch (Exception ex)
            {
                ConfigError = $"断开连接时出错: {ex.Message}";
            }
            finally
            {
                ConfigureCommand.RaiseCanExecuteChanged();
            }
            return;
        }
        if (string.IsNullOrWhiteSpace(McpServerUrl)) return;

        IsConnecting = true;
        ConfigError = "";

        // 清除旧的状态，避免 UI 误导
        IsConfigured = false;

        try
        {
            // 1. 尝试物理连接并初始化 MCP
            var (connected, connErr) = await _svc.TryConnectAsync(McpServerUrl);
            if (!connected)
            {
                ConfigError = $"无法连接到 MCP 服务端: {connErr}";
                return;
            }

            // 2. 只有连接成功了，才去执行 AppScan 路径配置逻辑
            // 如果这一步失败（例如服务端没装 AppScan），IsConfigured 会在 DoConfigureAsync 里被设为 false
            await DoConfigureAsync();

            if (IsConfigured)
            {
                SaveConfig(); // 只有配置成功才保存 URL
                LogService.Instance.AddLog("appscan", "MCP 服务连接成功并已就绪", "info");
                LoadScan();
                _ = OnRefreshReportsAsync();
            }
        }
        catch (Exception ex)
        {
            ConfigError = $"配置过程中发生异常: {ex.Message}";
        }
        finally
        {
            IsConnecting = false;
            // 强制刷新所有依赖属性
            ConfigureCommand.RaiseCanExecuteChanged();
            StartScanCommand.RaiseCanExecuteChanged();
        }
    }

    private void LoadConfig()
    {
        try
        {
            var cfg = _storageService.ConfigModel.AppScanConfig;
            if (cfg == null) return;

            McpServerUrl = cfg.McpServerUrl;
        }
        catch { }
    }

    private void SaveConfig()
    {
        try
        {
            _storageService.ConfigModel.AppScanConfig = new AppScanConfig
            {
                McpServerUrl = McpServerUrl
            };
            _storageService.SaveAppConfig("AppScan");
        }
        catch { }
    }

    private void SaveScan()
    {
        try
        {
            var dir = Path.GetDirectoryName(ScansFilePath)!;
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var data = ScanTasks.Select(j => new PersistedJobRecord
            {
                Id = j.Id,
                Name = j.Name,
                Status = j.Status,
                StartTime = j.StartTime,
                EndTime = j.EndTime,
                IssueCount = j.IssueCount,
                CriticalCount = j.CriticalCount,
                Url = j.Url,
                ScanFilePath = j.ScanFilePath,
                ScanType = j.ScanType,
                Config = j.Config // 将配置对象序列化
            }).ToList();

            var json = JsonSerializer.Serialize(data, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            File.WriteAllText(ScansFilePath, json);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("appscan", $"保存任务列表失败：{ex.Message}", "warn");
        }
    }

    private void LoadScan()
    {
        try
        {
            if (!File.Exists(ScansFilePath)) return;
            var json = File.ReadAllText(ScansFilePath);
            var records = JsonSerializer.Deserialize<List<PersistedJobRecord>>(json);
            if (records == null) return;

            foreach (var r in records)
            {
                if (ScanTasks.Any(j => j.Id == r.Id)) continue;

                var scanJob = new ScanTask
                {
                    Id = r.Id,
                    Name = r.Name,
                    Status = r.Status, // 保持保存时的状态
                    StartTime = r.StartTime,
                    EndTime = r.EndTime,
                    IssueCount = r.IssueCount,
                    CriticalCount = r.CriticalCount,
                    Url = r.Url,
                    ScanFilePath = r.ScanFilePath,
                    ScanType = r.ScanType,
                    Config = r.Config // 还原配置对象
                };

                ScanTasks.Add(scanJob);
            }

            _ = ReloadScanTaskAsync();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("appscan", $"加载任务列表失败：{ex.Message}", "warn");
        }
    }

    private async Task DoConfigureAsync()
    {

        try
        {
            ScanStatusText = "正在验证 AppScan 配置…";

            var (ok, ver) = await _svc.AutoDetectInstallPathAsync();
            ProductVersion = ver;
            IsConfigured = ok;
            ConfigError = ok ? "" : "error";

            if (!ok)
            {
                ScanStatusText = "配置失败";
                return;
            }

            // 从 MCP 读取策略和模板
            ScanStatusText = "正在加载策略和模板…";

            AvailablePolicies.Clear();
            var policies = await _svc.GetAvailablePoliciesAsync();
            foreach (var p in policies)
                AvailablePolicies.Add(p);

            AvailableTemplates.Clear();
            var templates = await _svc.GetAvailableTemplatesAsync();
            foreach (var t in templates)
                AvailableTemplates.Add(t);

            SelectedPolicy = AvailablePolicies
                .FirstOrDefault(p => p.Contains("Default", StringComparison.OrdinalIgnoreCase))
                ?? AvailablePolicies.FirstOrDefault()
                ?? "Default";

            SelectedTemplate = AvailableTemplates.FirstOrDefault() ?? "";

            ScanStatusText = $"AppScan 已就绪";
        }
        catch (Exception ex)
        {
            ConfigError = $"MCP 配置读取失败：{ex.Message}";
            ScanStatusText = "配置失败";
        }
    }

    private string FixTargetUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";

        url = url.Trim();

        // 如果用户明确输入了协议，不做干预
        if (url.Contains("://")) return url;

        // 自动检测逻辑
        // 技巧：如果是 443 端口，自动补 https
        if (url.Contains(":443"))
        {
            return "https://" + url;
        }

        // 默认使用 http 
        return "http://" + url;
    }

    //扫描/任务

    private int _isPolling = 0;

    private bool CanStartScan()
    {
        // 基本配置必须完成
        if (!IsConfigured || string.IsNullOrWhiteSpace(Url))
            return false;

        // 登录校验：二选一必填
        if (UseLoginFile)
        {
            return !string.IsNullOrWhiteSpace(LoginFilePath);
        }
        else
        {
            // 凭据模式：用户名和密码不能为空（根据需求可增加 LoginUrl 校验）
            return !string.IsNullOrWhiteSpace(LoginUsername) && !string.IsNullOrWhiteSpace(LoginPassword);
        }
    }

    private async void OnStartScan()
    {

        _scanCts = new CancellationTokenSource();

        var ct = _scanCts.Token;

        try
        {
            // 1. 预处理 URL
            string targetUrl = FixTargetUrl(Url);

            Url = targetUrl;

            if (string.IsNullOrEmpty(targetUrl))
            {
                ScanStatusText = "无效的扫描地址";
                return;
            }

            // 2. 预处理任务名称
            string userInputName = TaskName?.Trim() ?? "";

            // 3. 锁定目标任务对象
            ScanTask? scanTask = null;

            if (!CreateNewScan && SelectedExistingJob != null)
            {
                scanTask = SelectedExistingJob;
            }
            else
            {
                // 尝试在现有列表中通过 URL 认领一个未运行的任务
                scanTask = ScanTasks.FirstOrDefault(j => j.Url == targetUrl && j.Status != ScanStatus.Running);

                if (scanTask == null)
                {
                    scanTask = new ScanTask { Url = targetUrl, StartTime = DateTime.Now };
                    ScanTasks.Insert(0, scanTask);
                }
            }

            // 4. 应用名称和初始化状态
            if (!string.IsNullOrEmpty(userInputName))
            {
                scanTask.Name = userInputName;
            }
            else if (string.IsNullOrEmpty(scanTask.Name))
            {
                string host = targetUrl;
                try { host = new Uri(targetUrl).Host; } catch { }
                scanTask.Name = $"扫描 - {host}";
            }

            scanTask.Id = "123456789";
            scanTask.StartTime = DateTime.Now;
            scanTask.EndTime = DateTime.MinValue;
            scanTask.ExitCode = null;
            scanTask.Status = ScanStatus.Running;
            scanTask.CriticalCount = 0;
            scanTask.HighCount = 0;
            scanTask.MediumCount = 0;
            scanTask.LowCount = 0;
            scanTask.InfoCount = 0;
            scanTask.IssueCount = 0;

            SelectedTask = scanTask;
            IsScanRunning = true;
            ScanStatusText = "正在准备扫描环境…";

            // 5. 处理策略与文件同步
            string policyToSend = string.IsNullOrEmpty(SelectedPolicy) ? "Default" : SelectedPolicy;

            string? credentials = UseCredentials ? $"{LoginUsername.Trim()}:{LoginPassword.Trim()}" : null;

            // 6. 智能处理登录文件路径 (识别本地路径 vs 远程路径)
            string? serverLoginFile = null;

            if (UseLoginFile && !string.IsNullOrWhiteSpace(LoginFilePath))
            {
                // 如果文件路径包含服务器标识且本地不存在，则直接使用远程路径
                if (!File.Exists(LoginFilePath) && LoginFilePath.Contains("AppScanStorage"))
                {
                    serverLoginFile = LoginFilePath;
                }
                else if (File.Exists(LoginFilePath))
                {
                    ScanStatusText = "正在同步登录序列至服务器…";
                    serverLoginFile = await _svc.UploadFileAsync(LoginFilePath, "logins", ct);
                }
                else
                {
                    throw new FileNotFoundException($"找不到指定的登录序列文件，请重新选择: {LoginFilePath}");
                }
            }

            // 7. 智能处理扫描模板路径
            string? serverTemplate = null;
            if (!string.IsNullOrWhiteSpace(SelectedTemplate))
            {
                if (!File.Exists(SelectedTemplate) && SelectedTemplate.Contains("AppScanStorage"))
                {
                    serverTemplate = SelectedTemplate;
                }
                else if (File.Exists(SelectedTemplate))
                {
                    ScanStatusText = "正在同步扫描模板至服务器…";
                    serverTemplate = await _svc.UploadFileAsync(SelectedTemplate, "templates", ct);
                }
                // 否则视为服务器内置模板名，不传路径
            }

            var scanConfig = new ScanConfig
            {
                StartingUrl = targetUrl,
                TestPolicy = policyToSend,
                TemplateFilePath = serverTemplate,
                Credentials = credentials,
                LoginFilePath = serverLoginFile,
                AutoExportXml = AutoExportXml,
                ExistingScanFile = !CreateNewScan ? scanTask.ScanFilePath : null,
                SavePath = CreateNewScan ? SavePath : (scanTask.ScanFilePath ?? SavePath),
                UseLoginFile = UseLoginFile,
                Incremental = IncrementalScan
            };

            // 8. 执行异步启动
            ScanStatusText = "正在启动扫描";

            _activeSession = await _svc.StartScanAsync(scanConfig, ct);

            // 9. 绑定 Session
            if (_activeSession != null)
            {
                scanTask.Config = scanConfig;
                scanTask.Id = _activeSession.Id;
                scanTask.Status = ScanStatus.Running;
                scanTask.StartTime = _activeSession.StartTime;
                scanTask.ScanFilePath = _activeSession.ScanFilePath;
            }

            // 10. 保存
            SaveScan();

            ScanStatusText = "开始扫描";

            LogService.Instance.AddLog("appscan", $"扫描已启动，任务名称: {scanTask.Name}, ID: {scanTask.Id}", "notice");

            SelectedTabIndex = 2;

            // 11. 启动轮询
            StartScanTimer();
        }
        catch (OperationCanceledException)
        {
            IsScanRunning = false;
            ScanStatusText = "已取消";
        }
        catch (Exception ex)
        {
            IsScanRunning = false;
            ScanStatusText = "启动失败";
            LogService.Instance.AddLog("appscan", $"启动失败: {ex.Message}", "error");
            MessageBoxEx.Show($"启动失败：\n{ex.Message}", "错误", MessageBoxType.Error, false);
        }
    }

    private async void ScanTimerTick(object? sender, EventArgs e)
    {
        if (_activeSession == null) return;
        if (Interlocked.CompareExchange(ref _isPolling, 1, 0) != 0) return;

        try
        {
            var session = _activeSession; // 捕获局部引用，防止中途被置 null
            if (session == null) return;

            var prog = await _svc.GetScanStatusAsync(session);

            List<string> logLines = new();
            if (!prog.ExitCode.HasValue)
            {
                try { logLines = await _svc.GetScanLogAsync(session.Id, 50); }
                catch { /* 日志获取失败不影响主流程 */ }
            }

            if (logLines.Count > 0)
                LogContent = string.Join(Environment.NewLine, logLines);

            Application.Current.Dispatcher.Invoke(() =>
            {
                var job = ScanTasks.FirstOrDefault(j => j.Id == session.Id);
                if (job == null) return;

                if (prog.ExitCode.HasValue)
                {
                    StopScanTimer();
                    job.EndTime = DateTime.Now;
                    job.ExitCode = prog.ExitCode.Value;
                    job.Status = prog.ExitCode.Value == 0 ? ScanStatus.Completed : ScanStatus.Failed;

                    if (job.Status == ScanStatus.Completed)
                    {
                        _ = HandleScanCompletionAsync(job);
                    }
                    SaveScan();
                    LogService.Instance.AddLog("appscan", $"扫描任务 {job.Name} 结束，退出码：{prog.ExitCode.Value}", "notice");
                }
                else
                {
                    // 更新经过时间
                    if (prog.Elapsed.HasValue)
                        ElapsedTime = prog.Elapsed.Value.ToString(@"hh\:mm\:ss");
                }
            });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("appscan", $"轮询异常: {ex.Message}", "error");
        }
        finally
        {
            Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    private async Task HandleScanCompletionAsync(ScanTask scanTask)
    {
        try
        {
            ScanStatusText = "扫描完成，正在处理自动任务...";

            await Task.Delay(500); // 给服务端一点 IO 缓冲时间

            // --- 逻辑 A: 自动解析漏洞数据 (供漏洞页实时显示) ---
            // 扫描进程本身会产生一个基础 XML，我们先解析它
            var baseXmlPath = Path.ChangeExtension(scanTask.ScanFilePath, ".xml");
            var reportData = await _svc.ImportXmlReportAsync(baseXmlPath);

            Application.Current.Dispatcher.Invoke(() => LoadReport(reportData));

            if (AutoReport)
            {
                ScanStatusText = "正在生成报告...";

                // 1. 准备文件名 (遵守 SessionID_任务名_时间戳 规范)
                string cleanJobName = scanTask.Name;
                foreach (char c in Path.GetInvalidFileNameChars()) { cleanJobName = cleanJobName.Replace(c, '_'); }
                cleanJobName = cleanJobName.Replace(" ", "_");

                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmm");

                // 默认自动生成 PDF (你也可以根据 SelectedReportFormat)
                string ext = SelectedReportFormat.ToLower();
                string reportFileName = $"{scanTask.Id}_{cleanJobName}_{timestamp}.{ext}";
                string xmlSidecarName = $"{scanTask.Id}_{cleanJobName}_{timestamp}.xml";

                // 2. 调用服务端导出接口
                // 导出 XML (确保以后能查看详情)
                await _svc.ExportXmlReportAsync(scanTask.ScanFilePath, xmlSidecarName);

                // 导出 PDF/HTML
                if (ext != "xml")
                {
                    await _svc.ExportFormattedReportAsync(
                        scanTask.ScanFilePath,
                        reportFileName,
                        SelectedReportTemplate?.Id ?? "Default",
                        ext);
                }

                // 3. 刷新报告列表
                await OnRefreshReportsAsync();
                LogService.Instance.AddLog("appscan", $"任务 {scanTask.Name} 自动报告已生成: {reportFileName}", "info");
            }

            ScanStatusText = "自动任务处理完成";
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("appscan", $"扫描后自动处理失败: {ex.Message}", "warn");
            ScanStatusText = "自动报告生成失败";
        }
    }

    private async void OnStopScan(ScanTask? scanTask)
    {
        if (scanTask is null) return;

        bool isActiveJob = _activeSession != null && _activeSession.Id == scanTask.Id;

        try
        {
            ScanStatusText = $"正在停止：{scanTask.Name}…";

            var session = new ScanSession { Id = scanTask.Id };
            await _svc.StopScanAsync(session);

            // ★ 无论是否是当前活跃扫描，都要清理定时器
            if (isActiveJob)
            {
                _scanCts?.Cancel();
                StopScanTimer(); // 这里会设置 IsScanRunning = false
            }

            scanTask.Status = ScanStatus.Failed;
            scanTask.EndTime = DateTime.Now;
            SaveScan();//停止scan
            ScanStatusText = $"已停止：{scanTask.Name}";
            LogService.Instance.AddLog("appscan", $"已停止任务：{scanTask.Name}", "info");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("appscan", $"停止任务失败：{ex.Message}", "error");
            MessageBoxEx.Show($"停止任务失败：{ex.Message}", "错误", MessageBoxType.Error, false);
        }
    }

    private async void OnResumeScan(ScanTask? scanTask)
    {
        if (scanTask is null) return;

        try
        {
            _scanCts = new CancellationTokenSource();
            IsScanRunning = true;

            scanTask.Id = "正在恢复...";
            scanTask.StartTime = DateTime.Now;
            scanTask.EndTime = DateTime.MinValue;
            scanTask.ExitCode = null;
            scanTask.Status = ScanStatus.Running;

            bool needsFullRestart = string.IsNullOrEmpty(scanTask.ScanFilePath);

            if (!needsFullRestart)
            {
                ScanStatusText = "正在验证扫描文件...";
                // 用 job 本身的 ID 查询服务端状态（而非 _activeSession）
                var checkSession = new ScanSession { Id = scanTask.Id, ScanFilePath = scanTask.ScanFilePath };
                var statusResult = await _svc.GetScanStatusAsync(checkSession);

                // 文件不存在 → 需要全新启动
                if (statusResult == null || !statusResult.hasScanFile)
                {
                    needsFullRestart = true;
                }
            }

            if (needsFullRestart)
            {
                ScanStatusText = "未找到历史进度，正在重新启动全新扫描...";
                LogService.Instance.AddLog("appscan", $"任务 {scanTask.Name} 进度文件丢失，将重新开始。", "warn");

                var cfg = new ScanConfig
                {
                    StartingUrl = scanTask.Url,
                    TestPolicy = SelectedPolicy ?? "Default",
                    SavePath = scanTask.ScanFilePath
                };
                _activeSession = await _svc.StartScanAsync(cfg, _scanCts.Token);
            }
            else
            {
                ScanStatusText = $"正在恢复任务: {scanTask.Name}...";
                _activeSession = await _svc.ResumeScanAsync(scanTask.ScanFilePath, scanTask.Id, scanTask.Url, _scanCts.Token);
            }

            scanTask.Id = _activeSession.Id;
            scanTask.Status = ScanStatus.Running;
            SelectedTask = scanTask;
            SaveScan();
            StartScanTimer();
        }
        catch (Exception ex)
        {
            IsScanRunning = false;
            StopScanTimer();
            MessageBoxEx.Show($"恢复失败: {ex.Message}", "错误", MessageBoxType.Error);
        }
    }

    private void StartScanTimer()
    {
        if (_progressTimer == null)
        {
            _progressTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _progressTimer.Tick += ScanTimerTick;
        }
        if (!_progressTimer.IsEnabled) _progressTimer.Start();
    }

    private void StopScanTimer()
    {
        if (_progressTimer != null)
        {
            _progressTimer.Stop();
            // 彻底释放：注销事件防止内存泄漏和重复回调
            _progressTimer.Tick -= ScanTimerTick;
            _progressTimer = null;
        }

        // 关键：清空当前活跃会话，防止轮询逻辑被残留数据触发
        _activeSession = null;
        IsScanRunning = false;

        // 强制刷新按钮状态
        Application.Current?.Dispatcher.Invoke(() =>
        {
            StartScanCommand.RaiseCanExecuteChanged();
        });
    }

    private async void OnRefreshScans()
    {
        try
        {
            if (!IsConfigured) return;

            // 1. 获取当前正在跑的会话
            var activeSessions = await _svc.GetActiveSessionsAsync();

            ScanStatusText = "正在同步任务状态...";

            // 2. 遍历本地任务列表
            // 注意：为了在循环中使用 await，我们先在 UI 线程外处理逻辑，最后统一更新 UI
            foreach (var task in ScanTasks.ToList())
            {
                if (string.IsNullOrEmpty(task.Id) || task.Id == "123456789") continue;
                var serverSession = activeSessions.FirstOrDefault(s => s.Id == task.Id);

                if (serverSession != null && serverSession.Status == ScanStatus.Running)
                {
                    // 情况 A：服务端确实在跑
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        task.Status = ScanStatus.Running;
                        // 重建轮询句柄（防止重启程序后丢失轮询）
                        if (_activeSession == null || _activeSession.Id != task.Id)
                        {
                            _activeSession = new ScanSession { Id = task.Id, ScanFilePath = task.ScanFilePath };
                            StartScanTimer();
                        }
                    });
                }
                else if (task.Status == ScanStatus.Running)
                {
                    // 情况 B：本地认为在跑，但活跃列表没了 -> 说明刚刚结束了
                    // --- 【核心修复：去查一下到底是怎么结束的】 ---
                    var finalStatus = await _svc.GetScanStatusAsync(new ScanSession { Id = task.Id });

                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        if (finalStatus.ExitCode.HasValue)
                        {
                            int code = finalStatus.ExitCode.Value;
                            task.ExitCode = code;
                            // 根据退出码判断是完成还是失败
                            task.Status = (code == 0) ? ScanStatus.Completed : ScanStatus.Failed;
                            if (task.EndTime == DateTime.MinValue) task.EndTime = DateTime.Now;
                        }
                    });
                }
            }

            Application.Current.Dispatcher.Invoke(() =>
            {
                ScanStatusText = "同步任务完成";
            });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("appscan", $"同步任务失败: {ex.Message}", "warn");
        }
    }

    private async Task ReloadScanTaskAsync()
    {
        if (!IsConfigured) await DoConfigureAsync(); // 确保 MCP 已连接

        // 1. 获取服务端所有活跃会话
        var activeSessions = await _svc.GetActiveSessionsAsync();

        foreach (var task in ScanTasks)
        {
            var serverSession = activeSessions.FirstOrDefault(s => s.Id == task.Id);

            if (serverSession != null && serverSession.Status == ScanStatus.Running)
            {
                task.Status = ScanStatus.Running;
                // 2. 如果这是当前选中的任务，且没有 Timer 在跑，恢复它
                if (_activeSession == null)
                {
                    _activeSession = new ScanSession
                    {
                        Id = task.Id,
                        ScanFilePath = task.ScanFilePath
                    };
                    StartScanTimer();
                }
            }
            else if (task.Status == ScanStatus.Running)
            {
                // 服务端没在跑，但本地存的是 Running，说明程序关闭期间扫描结束了
                // 触发一次状态查询确认最终退出码
                var status = await _svc.GetScanStatusAsync(new ScanSession { Id = task.Id });
                task.ExitCode = status.ExitCode;
                task.Status = (status.ExitCode == 0) ? ScanStatus.Completed : ScanStatus.Failed;
                if (task.EndTime == DateTime.MinValue) task.EndTime = DateTime.Now;
            }
        }
    }

    //查看报告中漏洞
    private async void OnViewScanIssues(object? param)
    {
        if (param == null) return;

        // 情况 A：从任务列表点击 (传入 ScanJob)
        if (param is ScanTask job)
        {
            if (string.IsNullOrEmpty(job.ScanFilePath)) return;

            try
            {
                ScanStatusText = "正在分析报告…";
                // 扫描工程需要先调用服务端导出 XML
                var xmlServerPath = Path.ChangeExtension(job.ScanFilePath, ".xml");
                await _svc.ExportXmlReportAsync(job.ScanFilePath, xmlServerPath);

                var reportData = await _svc.ImportXmlReportFromServerPathAsync(xmlServerPath);
                LoadReport(reportData);
                ScanStatusText = "分析完成";

                //SelectedTabIndex = 4; // 跳转到漏洞 Tab
            }
            catch (Exception ex)
            {
                MessageBoxEx.Show($"解析任务失败：{ex.Message}", "错误", MessageBoxType.Error, false);
            }
        }
        // 情况 B：从报告列表点击 (传入 ScanReport)
        else if (param is ScanReport report)
        {
            try
            {
                // 防御：如果 FilePath 还是空的，说明 Service 映射依然有问题
                if (string.IsNullOrEmpty(report.FilePath))
                {
                    MessageBoxEx.Show("报告路径丢失，请点击“刷新”按钮重试。", "错误", MessageBoxType.Warning, false);
                    return;
                }

                // 【关键】：只取文件名，让服务端的 ResolveXmlPath 去查找
                string fileName = Path.GetFileName(report.FilePath);
                string xmlFileName = Path.ChangeExtension(fileName, ".xml");

                ScanStatusText = "正在加载报告详情…";

                // 确保我们尝试解析的是 XML
                string xmlPath = report.FilePath;
                if (!xmlPath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    xmlPath = Path.ChangeExtension(report.FilePath, ".xml");
                }

                var reportData = await _svc.ImportXmlReportFromServerPathAsync(xmlPath);
                LoadReport(reportData);
                SelectedTabIndex = 4; // 跳转到漏洞 Tab
            }
            catch (Exception ex)
            {
                MessageBoxEx.Show($"解析报告失败(可能缺少XML数据)：{ex.Message}", "错误", MessageBoxType.Error, false);
            }
        }
    }

    private bool CanGenerateReport() => SelectedTask != null && !IsGeneratingReport;

    private bool CanExportReport() => SelectedReport != null;

    private async void OnGenerateReport()
    {
        if (SelectedTask is null || IsGeneratingReport) return;

        // 1. 清理任务名中的非法字符（空格转下划线，删掉特殊符号）
        string cleanJobName = SelectedTask.Name;
        foreach (char c in Path.GetInvalidFileNameChars()) { cleanJobName = cleanJobName.Replace(c, '_'); }
        cleanJobName = cleanJobName.Replace(" ", "_");

        // 2. 构造符合解析规则的文件名
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
        var ext = SelectedReportFormat.ToLower();

        // 格式: ID_任务名_时间.扩展名
        string pureFileName = $"{SelectedTask.Id}_{cleanJobName}_{timestamp}.{ext}";
        string xmlSidecarName = $"{SelectedTask.Id}_{cleanJobName}_{timestamp}.xml";

        try
        {
            IsGeneratingReport = true;

            // 生成 XML (用于详情查看)
            await _svc.ExportXmlReportAsync(SelectedTask.ScanFilePath, xmlSidecarName);

            // 生成目标格式 (用于列表展示和下载)
            if (ext != "xml")
            {
                await _svc.ExportFormattedReportAsync(
                    SelectedTask.ScanFilePath,
                    pureFileName,
                    SelectedReportTemplate?.Id ?? "Default",
                    ext);
            }

            // 刷新列表
            await OnRefreshReportsAsync();
            SelectedTabIndex = 3;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("appscan", $"生成报告异常：{ex.Message}", "warning");
        }
        finally { IsGeneratingReport = false; }
    }

    private async Task LoadVulnFromXmlAsync(ScanReport report)
    {
        // 只有 XML 格式或者我们可以找到对应 XML 的报告才能解析详情
        // 如果是 PDF，我们尝试寻找同名的 .xml 文件
        string xmlPath = report.FilePath;
        if (!xmlPath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
        {
            xmlPath = Path.ChangeExtension(report.FilePath, ".xml");
        }

        try
        {
            ScanStatusText = $"正在解析报告漏洞: {report.Name}...";

            // 1. 调用服务端解析接口（使用已有的服务端路径解析方法）
            // 注意：FilePath 必须是服务端的绝对路径或相对 reports 目录的路径
            var appScanReport = await _svc.ImportXmlReportFromServerPathAsync(xmlPath);

            // 2. 调用已有的辅助方法填充 Issues 集合和摘要计数
            Application.Current.Dispatcher.Invoke(() =>
            {
                LoadReport(appScanReport);
            });

            ScanStatusText = $"报告解析完成，共 {appScanReport.TotalCount} 个漏洞";
        }
        catch (Exception ex)
        {
            // 如果找不到对应的 XML (比如用户只生成了 PDF)，则清空当前漏洞列表，避免误导
            Application.Current.Dispatcher.Invoke(() =>
            {
                ScanIssues.Clear();
                _allIssues.Clear();
                CriticalCount = HighCount = MediumCount = LowCount = InfoCount = 0;
            });
            LogService.Instance.AddLog("appscan", $"无法解析报告详情(可能缺少XML): {ex.Message}", "warn");
        }
    }

    private void OnExportXmlReport() => OpenOrSaveFile(SelectedReport?.FilePath);

    private void OnExportFormattedReport() => OpenOrSaveFile(SelectedReport?.FilePath);

    private async Task OnRefreshReportsAsync()
    {
        try
        {
            StatusText = "正在同步服务端报告...";
            var remoteReports = await _svc.GetRemoteReportsAsync();

            Application.Current.Dispatcher.Invoke(() =>
            {
                ScanReports.Clear();
                foreach (var r in remoteReports)
                {
                    // 核心改进：只显示 PDF 和 HTML，隐藏 XML
                    if (!ShowXmlReports && r.Format.Equals("XML", StringComparison.OrdinalIgnoreCase)) continue;
                    ScanReports.Add(r);
                }
            });
            StatusText = "报告下载完成";
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("appscan", $"同步报告失败: {ex.Message}", "warn");
        }
    }

    private async void OnDeleteReport(ScanReport? report)
    {
        if (report is null) return;

        // 1. 确认对话框
        if (MessageBox.Show($"确定删除 {report.Name}?", "确认", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;

        try
        {
            StatusText = $"正在删除文件: {report.Name}...";

            // 2. 调用远程删除
            // 如果 FilePath 是完整的，取文件名；如果是空的，取 Name
            string fileNameOnServer = !string.IsNullOrEmpty(report.FilePath)
                ? Path.GetFileName(report.FilePath)
                : report.Name;

            bool success = await _svc.DeleteReportAsync(fileNameOnServer);

            // 3. UI 联动：无论远程是否成功（可能文件已被手动删过），本地列表都要移除
            Application.Current.Dispatcher.Invoke(() =>
            {
                ScanReports.Remove(report);

                // 如果删除的是当前选中的报告，清空详情
                if (SelectedReport == report || ScanReports.Count == 0)
                {
                    SelectedReport = null;
                    ClearVulnerabilityData();
                }
            });

            StatusText = success ? "报告已删除" : "远程文件不存在，本地列表已清理";
        }
        catch (Exception ex)
        {
            MessageBoxEx.Show($"删除失败: {ex.Message}", "错误", MessageBoxType.Error, false);
        }
    }

    // 漏洞
    private void OnRefreshIssues()
    {
        if (SelectedTask != null) OnViewScanIssues(SelectedTask);
    }

    private void ExecuteMarkFixed()
    {
        if (SelectedIssue != null)
        {
            SelectedIssue.Status = "已修复";
            ApplyIssueFilter();   // 状态改变后刷新列表
        }
    }

    private void ExecuteMarkFalsePositive()
    {
        if (SelectedIssue != null)
        {
            SelectedIssue.Status = "误报";
            ApplyIssueFilter();
        }
    }

    private void ApplyIssueFilter()
    {
        var keyword = IssueSearchText?.Trim() ?? "";
        var severity = SelectedSeverityFilter;
        var status = SelectedStatusFilter;

        // 严重级别：中文标签 → 英文标签映射
        var severityMap = new Dictionary<string, string>
        {
            { "严重", "危急" }, { "高危", "高危" }, { "中危", "中危" },
            { "低危", "低危" }, { "信息", "信息" }
        };

        // 状态：界面选项 → IssueItem.Status 值映射
        var statusMap = new Dictionary<string, string>
        {
            { "新发现", "New"    }, { "已确认", "Open"    },
            { "已修复", "已修复"  }, { "误报",   "误报"    }
        };

        var filtered = _allIssues.AsEnumerable();

        // 关键字过滤（漏洞名称 + URL）
        if (!string.IsNullOrEmpty(keyword))
            filtered = filtered.Where(i =>
                (i.Name?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true) ||
                (i.Url?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true));

        // 严重级别过滤
        if (severity != "全部" && severityMap.TryGetValue(severity, out var sLabel))
            filtered = filtered.Where(i => i.SeverityLabel == sLabel);

        // 状态过滤
        if (status != "全部")
        {
            var sStatus = statusMap.TryGetValue(status, out var sv) ? sv : status;
            filtered = filtered.Where(i => i.Status == sStatus);
        }

        ScanIssues.Clear();
        foreach (var item in filtered)
            ScanIssues.Add(item);
    }

    private void LoadReport(ScanReport report)
    {
        CriticalCount = report.CriticalCount;
        HighCount = report.HighCount;
        MediumCount = report.MediumCount;
        LowCount = report.LowCount;
        InfoCount = report.InfoCount;

        // 2. 【关键修复】：如果当前是在“报告”Tab 选中的详情，同步回 SelectedReport
        if (SelectedReport != null)
        {
            // 将解析出的 Issues 存入 SelectedReport，否则 GenerateBugs() 里的 foreach 循环没有数据
            SelectedReport.ScanIssues = report.ScanIssues;

            // 触发 SelectedReport 属性变更通知，让 XAML 中绑定 SelectedReport.TotalCount 等属性的 UI 刷新
            RaisePropertyChanged(nameof(SelectedReport));
        }

        // 保存全量数据
        _allIssues.Clear();
        foreach (var scanIssue in report.ScanIssues.OrderByDescending(i => (int)i.Severity))
            _allIssues.Add(scanIssue);

        // 重置筛选条件并渲染
        _issueSearchText = "";
        _selectedSeverityFilter = "全部";
        _selectedStatusFilter = "全部";
        RaisePropertyChanged(nameof(IssueSearchText));
        RaisePropertyChanged(nameof(SelectedSeverityFilter));
        RaisePropertyChanged(nameof(SelectedStatusFilter));
        ApplyIssueFilter();

        // 4. 手动触发命令状态刷新
        GenerateBugsCommand.RaiseCanExecuteChanged();
        AskAiCommand.RaiseCanExecuteChanged();
        ExportCommand.RaiseCanExecuteChanged();

    }

    private void UpdateSeveritySummary(ScanTask scanTask)
    {
        CriticalCount += scanTask.CriticalCount;
        HighCount += scanTask.HighCount;
        MediumCount += scanTask.MediumCount;
        LowCount += scanTask.LowCount;
        InfoCount += scanTask.InfoCount;
    }

    private static void OpenOrSaveFile(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return;
        if (!File.Exists(filePath))
        {
            MessageBoxEx.Show($"文件不存在：{filePath}", "提示", MessageBoxType.Error, false);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBoxEx.Show($"无法打开文件：{ex.Message}", "APPScan", MessageBoxType.Error, false);
        }
    }

    private async Task StartDownloadFlowAsync(string fileExtension)
    {
        if (SelectedReport == null) return;

        // 1. 弹出保存对话框
        var saveFileDialog = new SaveFileDialog
        {
            Title = $"保存 AppScan 报告",
            // 增强：根据传入的扩展名动态设置过滤器
            Filter = fileExtension.ToLower() switch
            {
                ".pdf" => "PDF 报告 (*.pdf)|*.pdf",
                ".xml" => "XML 报告 (*.xml)|*.xml",
                ".html" => "HTML 报告 (*.html)|*.html",
                _ => "PDF 报告 (*.pdf)|*.pdf"
            },
            FileName = Path.ChangeExtension(SelectedReport.Name, fileExtension)
        };

        if (saveFileDialog.ShowDialog() != true) return;
        string localSavePath = saveFileDialog.FileName;

        // 2. 初始化 UI 状态
        IsDownloading = true;
        DownloadProgress = 0;
        StatusText = "正在准备下载...";
        _downloadCts = new CancellationTokenSource();

        try
        {
            // 3. 开启下载循环
            using (var localStream = new FileStream(localSavePath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
            {
                long currentOffset = 0;
                bool isEof = false;
                const int chunkSize = 1024 * 1024; // 1MB 每次

                while (!isEof)
                {
                    _downloadCts.Token.ThrowIfCancellationRequested();

                    // 调用服务端接口
                    // 注意：如果 ScanReport 没存 SessionId，尝试从 FilePath 或 Name 中提取
                    var payload = new
                    {
                        source = SelectedReport.Name, // 假设 Name 就是 SessionId
                        extension = fileExtension,
                        offset = currentOffset,
                        chunkSize
                    };

                    string jsonResponse = await _svc.DownloadFileChunkRawAsync("download_file_chunk", payload, _downloadCts.Token);

                    using (var doc = JsonDocument.Parse(jsonResponse))
                    {
                        var root = doc.RootElement;
                        if (root.GetProperty("success").GetBoolean() == false)
                            throw new Exception(root.GetProperty("error").GetString());

                        var data = root.GetProperty("data");
                        isEof = data.GetProperty("isEof").GetBoolean();
                        currentOffset = data.GetProperty("offset").GetInt64();
                        long totalSize = data.GetProperty("fileSize").GetInt64();
                        string base64Data = data.GetProperty("chunkBase64").GetString() ?? "";

                        if (!string.IsNullOrEmpty(base64Data))
                        {
                            byte[] chunkBytes = Convert.FromBase64String(base64Data);
                            await localStream.WriteAsync(chunkBytes, 0, chunkBytes.Length);
                        }

                        // 更新进度 (UI 自动响应)
                        DownloadProgress = totalSize > 0 ? (double)currentOffset / totalSize * 100 : 0;
                        StatusText = $"已下载: {DownloadProgress:F1}% ({FormatBytes(currentOffset)} / {FormatBytes(totalSize)})";
                    }
                }
            }
            MessageBox.Show("报告已成功同步至本地！", "下载完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            StatusText = "下载已取消";
            if (File.Exists(localSavePath)) File.Delete(localSavePath);
        }
        catch (Exception ex)
        {
            StatusText = "下载失败";
            MessageBox.Show($"下载出错: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsDownloading = false;
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] suffix = { "B", "KB", "MB", "GB" };
        int i = 0; double dblSBl = bytes;
        while (dblSBl >= 1024 && i < suffix.Length - 1) { i++; dblSBl /= 1024; }
        return $"{dblSBl:F2} {suffix[i]}";
    }

    // ── 导出报告
    private async Task ExportReportAsync()
    {
        var report = SelectedReport;
        if (report == null) return;

        try
        {
            var p = _appContext.CurrentProductModel;
            var v = _appContext.CurrentVersionModel;
            var dir = _storageService.GetFolder(p.ProductName, v.VersionNumber, FolderCategory.TestReports);

            string taskLabel = string.IsNullOrEmpty(report.JobName) ? "AppScan" : report.JobName;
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

    private static string BuildHtmlReport(ScanReport scanReport)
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
            <h1>🛡️ AppScan 安全扫描报告</h1>
            <div class="meta">
              任务: <strong>{scanReport.JobName}</strong> &nbsp;|&nbsp;
              {scanReport.ScanStart:yyyy-MM-dd HH:mm} → {scanReport.ScanEnd:yyyy-MM-dd HH:mm}
              ({(int)scanReport.Duration.TotalMinutes} 分钟) &nbsp;|&nbsp;
              url: {string.Join(", ", scanReport.TargetUrl)}
            </div>
            <div class="cards">
              <div class="card"><div class="val c">{scanReport.CriticalCount}</div><div class="lbl">危急</div></div>
              <div class="card"><div class="val h">{scanReport.HighCount}</div><div class="lbl">高危</div></div>
              <div class="card"><div class="val m">{scanReport.MediumCount}</div><div class="lbl">中危</div></div>
              <div class="card"><div class="val l">{scanReport.LowCount}</div><div class="lbl">低危</div></div>
              <div class="card"><div class="val g">{scanReport.InfoCount}</div><div class="lbl">日志</div></div>
              <div class="card" style="border-color:{scanReport.RiskColor}">
                <div class="val" style="color:{scanReport.RiskColor}">{scanReport.RiskLevel}</div>
                <div class="lbl">CVSS {scanReport.MaxScore:F1}</div>
              </div>
            </div>
            <table><thead><tr>
              <th>严重性</th><th>CVE</th><th>漏洞名称</th>
              <th>主机 : 端口</th><th>CVSS</th><th>修复类型</th>
            </tr></thead><tbody>
            """);

        foreach (var v in scanReport.ScanIssues.OrderByDescending(x => x.CvssScore))
        {
            string bc = v.Severity switch
            {
                ScanSeverity.Critical => "bc",
                ScanSeverity.High => "bh",
                ScanSeverity.Medium => "bm",
                ScanSeverity.Low => "bl",
                _ => "bg"
            };
            string name = System.Web.HttpUtility.HtmlEncode(v.Name);
            string fam = System.Web.HttpUtility.HtmlEncode(v.CweId);
            string cve = System.Web.HttpUtility.HtmlEncode(v.CveIds);
            string sol = System.Web.HttpUtility.HtmlEncode(v.FixRecommendation);

            sb.AppendLine($"""
                <tr>
                  <td><span class="badge {bc}">{v.SeverityLabel}</span></td>
                  <td class="cve">{cve}</td>
                  <td>{name}<div class="sub">{fam}</div></td>
                  <td><code>{v.Url}</code></td>
                  <td><strong>{v.CvssScore:F1}</strong></td>
                  <td class="sub">{sol}</td>
                </tr>
                """);
        }

        sb.AppendLine("</tbody></table></body></html>");
        return sb.ToString();
    }

    private static string BuildMarkdownReport(ScanReport scanReport)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 🛡️ AppScan 安全扫描报告");
        sb.AppendLine($"**任务:** {scanReport.JobName}  ");
        sb.AppendLine($"**时间:** {scanReport.ScanStart:yyyy-MM-dd HH:mm} → {scanReport.ScanEnd:yyyy-MM-dd HH:mm}  ");
        sb.AppendLine($"**url:** {string.Join(", ", scanReport.TargetUrl)}  ");
        sb.AppendLine($"**总体风险:** {scanReport.RiskLevel} (CVSS Max: {scanReport.MaxScore:F1})");
        sb.AppendLine();
        sb.AppendLine("## 摘要");
        sb.AppendLine("| 危急 | 高危 | 中危 | 低危 | 日志 |");
        sb.AppendLine("|:---:|:---:|:---:|:---:|:---:|");
        sb.AppendLine($"| {scanReport.CriticalCount} | {scanReport.HighCount} | {scanReport.MediumCount} | {scanReport.LowCount} | {scanReport.InfoCount} |");
        sb.AppendLine();
        sb.AppendLine("## 漏洞清单");
        sb.AppendLine("| 等级 | 漏洞名称 | Url | CVSS | CVE |");
        sb.AppendLine("|------|----------|-----|------|-----|");
        foreach (var v in scanReport.ScanIssues.OrderByDescending(x => x.CvssScore))
            sb.AppendLine(
                $"| **{v.SeverityLabel}** | {v.Name} | `{v.Url}` | {v.CvssScore:F1} | {v.CveIds} |");
        return sb.ToString();
    }

    #endregion
}

