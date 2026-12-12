using Core.Interfaces;
using Core.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Core.Models;
using Tools.Services;
using Core.Enums;

namespace SecurityModule.ViewModels;


public class SelectableReportItem
{
    public string Id { get; set; }           // 任务或报告ID
    public string Title { get; set; }        // 标题
    public DateTime Timestamp { get; set; }  // 时间
    public int VulnCount { get; set; }       // 漏洞数
    public object RawData { get; set; }      // 原始对象
    public string ToolName { get; set; }     // 工具名

    public string DisplayLabel => $"[{Timestamp:MM-dd HH:mm}] {Title} ({VulnCount} 漏洞)";
}
public class UnifiedReportViewModel : BindableBase
{
    private readonly SecurityReportService _reportService;
    private readonly IStorageService _storage;

    // 注入所有底层服务
    private readonly IGvmService _gvmService;
    private readonly IAwvsApiService _awvsService;
    private readonly IAppScanService _appScanService;
    private readonly INmapService _nmapService;
    private readonly INucleiService _nucleiService;
    private readonly IClamAvService _clamAvService;

    // 注入各工具的 ViewModel (用于获取本地内存中的 ScanJobs)
    private readonly NmapViewModel _nmapVm;
    private readonly NucleiViewModel _nucleiVm;
    private readonly ClamAvViewModel _clamAvVm;

    /// <summary>转缺陷单要用当前产品/版本定位存储目录（2026-11-05）。</summary>
    private readonly IStudioInterface _appContext;

    public UnifiedReportViewModel(
        SecurityReportService reportService, IStorageService storage,
        IGvmService gvm, IAwvsApiService awvs, IAppScanService appscan,
        INmapService nmap, INucleiService nuclei, IClamAvService clamav,
        NmapViewModel nmapVm, NucleiViewModel nucleiVm, ClamAvViewModel clamAvVm,
        IStudioInterface appContext)
    {
        _appContext = appContext;
        _reportService = reportService; _storage = storage;
        _gvmService = gvm; _awvsService = awvs; _appScanService = appscan;
        _nmapService = nmap; _nucleiService = nuclei; _clamAvService = clamav;
        _nmapVm = nmapVm; _nucleiVm = nucleiVm; _clamAvVm = clamAvVm;

        GenerateUnifiedReportCommand = new DelegateCommand(async () => await ExecuteGenerateReport(), () => !IsGenerating);

        // 历史报告：重启后仍能看到之前生成的报告（JSON 落在 SecurityReports 目录）
        OpenSavedReportCommand = new DelegateCommand(OpenSavedReport, () => SelectedSavedReport != null);
        DeleteSavedReportCommand = new DelegateCommand(DeleteSavedReport, () => SelectedSavedReport != null);
        PromoteToBugsCommand = new DelegateCommand(PromoteToBugs, () => SelectedSavedReport != null);

        RefreshSavedReports();
    }

    #region 1. UI 基础属性
    private string _projectName = "安全综合评估报告";
    public string ProjectName { get => _projectName; set => SetProperty(ref _projectName, value); }
    private string _projectVersion = "v1.0";
    public string ProjectVersion { get => _projectVersion; set => SetProperty(ref _projectVersion, value); }
    private string _targetEnv = "生产环境";
    public string TargetEnv { get => _targetEnv; set => SetProperty(ref _targetEnv, value); }
    private string _testedBy = "安全测试组";
    public string TestedBy { get => _testedBy; set => SetProperty(ref _testedBy, value); }

    private bool _isGenerating;
    public bool IsGenerating { get => _isGenerating; set { SetProperty(ref _isGenerating, value); GenerateUnifiedReportCommand.RaiseCanExecuteChanged(); } }
    private int _generationProgress;
    public int GenerationProgress { get => _generationProgress; set => SetProperty(ref _generationProgress, value); }
    private string _generationStatus = "就绪";
    public string GenerationStatus { get => _generationStatus; set => SetProperty(ref _generationStatus, value); }
    #endregion

    #region 2. 各工具数据源定义与自动加载

    // GVM
    public ObservableCollection<SelectableReportItem> AvailableGvmReports { get; } = new();
    private SelectableReportItem _selectedGvmReport;
    public SelectableReportItem SelectedGvmReport { get => _selectedGvmReport; set => SetProperty(ref _selectedGvmReport, value); }
    private bool _includeGvm;
    public bool IncludeGvm { get => _includeGvm; set { if (SetProperty(ref _includeGvm, value) && value) _ = LoadGvmHistoryAsync(); } }

    // AWVS
    public ObservableCollection<SelectableReportItem> AvailableAwvsReports { get; } = new();
    private SelectableReportItem _selectedAwvsReport;
    public SelectableReportItem SelectedAwvsReport { get => _selectedAwvsReport; set => SetProperty(ref _selectedAwvsReport, value); }
    private bool _includeAwvs;
    public bool IncludeAwvs { get => _includeAwvs; set { if (SetProperty(ref _includeAwvs, value) && value) _ = LoadAwvsHistoryAsync(); } }

    // AppScan
    public ObservableCollection<SelectableReportItem> AvailableAppScanReports { get; } = new();
    private SelectableReportItem _selectedAppScanReport;
    public SelectableReportItem SelectedAppScanReport { get => _selectedAppScanReport; set => SetProperty(ref _selectedAppScanReport, value); }
    private bool _includeAppScan;
    public bool IncludeAppScan { get => _includeAppScan; set { if (SetProperty(ref _includeAppScan, value) && value) _ = LoadAppScanHistoryAsync(); } }

    // Nmap
    public ObservableCollection<SelectableReportItem> AvailableNmapReports { get; } = new();
    private SelectableReportItem _selectedNmapReport;
    public SelectableReportItem SelectedNmapReport { get => _selectedNmapReport; set => SetProperty(ref _selectedNmapReport, value); }
    private bool _includeNmap;
    public bool IncludeNmap { get => _includeNmap; set { if (SetProperty(ref _includeNmap, value) && value) LoadNmapHistory(); } }

    // Nuclei
    public ObservableCollection<SelectableReportItem> AvailableNucleiReports { get; } = new();
    private SelectableReportItem _selectedNucleiReport;
    public SelectableReportItem SelectedNucleiReport { get => _selectedNucleiReport; set => SetProperty(ref _selectedNucleiReport, value); }
    private bool _includeNuclei;
    public bool IncludeNuclei { get => _includeNuclei; set { if (SetProperty(ref _includeNuclei, value) && value) LoadNucleiHistory(); } }

    // ClamAV
    public ObservableCollection<SelectableReportItem> AvailableClamAvReports { get; } = new();
    private SelectableReportItem _selectedClamAvReport;
    public SelectableReportItem SelectedClamAvReport { get => _selectedClamAvReport; set => SetProperty(ref _selectedClamAvReport, value); }
    private bool _includeClamAv;
    public bool IncludeClamAv { get => _includeClamAv; set { if (SetProperty(ref _includeClamAv, value) && value) LoadClamAvHistory(); } }

    #endregion

    #region 修正后的异步加载方法 (关键：加入 Dispatcher 和数据检查)

    private async Task LoadGvmHistoryAsync()
    {
        try
        {
            // 1. 检查连接
            if (!_gvmService.IsConnected)
            {
                GenerationStatus = "错误：GVM 未连接";
                return;
            }

            var tasks = await _gvmService.GetTasksAsync(CancellationToken.None);

            // 2. 切回 UI 线程更新集合
            Application.Current.Dispatcher.Invoke(() =>
            {
                AvailableGvmReports.Clear();
                foreach (var t in tasks.Where(x => !string.IsNullOrEmpty(x.ReportId)))
                {
                    AvailableGvmReports.Add(new SelectableReportItem
                    {
                        Id = t.ReportId,
                        Title = t.Name,
                        Timestamp = t.CreatedAt,
                        VulnCount = 0
                    });
                }
                SelectedGvmReport = AvailableGvmReports.FirstOrDefault();
            });
        }
        catch (Exception ex) { Debug.WriteLine($"GVM Load Error: {ex.Message}"); }
    }

    private async Task LoadAwvsHistoryAsync()
    {
        try
        {
            if (!_awvsService.IsConnected) return;

            var scans = await _awvsService.GetScansAsync(50, CancellationToken.None);

            Application.Current.Dispatcher.Invoke(() =>
            {
                AvailableAwvsReports.Clear();
                foreach (var s in scans.Where(x => x.IsFinished))
                {
                    AvailableAwvsReports.Add(new SelectableReportItem
                    {
                        Id = s.ScanId,
                        Title = s.TargetAddress,
                        Timestamp = s.StartDate ?? DateTime.Now,
                        VulnCount = s.TotalVulns,
                        RawData = s.CurrentSessionId
                    });
                }
                SelectedAwvsReport = AvailableAwvsReports.FirstOrDefault();
            });
        }
        catch (Exception ex) { Debug.WriteLine($"AWVS Load Error: {ex.Message}"); }
    }

    private async Task LoadAppScanHistoryAsync()
    {
        try
        {
            var reports = await _appScanService.GetRemoteReportsAsync();
            Application.Current.Dispatcher.Invoke(() =>
            {
                AvailableAppScanReports.Clear();
                foreach (var r in reports)
                {
                    AvailableAppScanReports.Add(new SelectableReportItem
                    {
                        Id = r.FilePath,
                        Title = r.Name,
                        Timestamp = r.CreatedTime,
                        VulnCount = r.TotalCount
                    });
                }
                SelectedAppScanReport = AvailableAppScanReports.FirstOrDefault();
            });
        }
        catch (Exception ex) { Debug.WriteLine($"AppScan Load Error: {ex.Message}"); }
    }

    private void LoadNmapHistory()
    {
        // 注意：如果 Nmap 页面还没跑过扫描，_nmapVm.ScanJobs 就是空的
        Application.Current.Dispatcher.Invoke(() =>
        {
            AvailableNmapReports.Clear();
            if (_nmapVm.ScanJobs == null || !_nmapVm.ScanJobs.Any()) return;

            foreach (var job in _nmapVm.ScanJobs)
            {
                AvailableNmapReports.Add(new SelectableReportItem
                {
                    Id = job.Id,
                    Title = job.Target,
                    Timestamp = job.StartTime,
                    VulnCount = job.OpenPorts,
                    RawData = job
                });
            }
            SelectedNmapReport = AvailableNmapReports.FirstOrDefault();
        });
    }

    private void LoadNucleiHistory()
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            AvailableNucleiReports.Clear();
            if (_nucleiVm.ScanJobs == null || !_nucleiVm.ScanJobs.Any()) return;

            foreach (var job in _nucleiVm.ScanJobs)
            {
                AvailableNucleiReports.Add(new SelectableReportItem
                {
                    Id = job.Id,
                    Title = job.Target,
                    Timestamp = job.StartTime,
                    VulnCount = job.TotalFindings,
                    RawData = job
                });
            }
            SelectedNucleiReport = AvailableNucleiReports.FirstOrDefault();
        });
    }

    private void LoadClamAvHistory()
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            AvailableClamAvReports.Clear();
            if (_clamAvVm.ScanJobs == null || !_clamAvVm.ScanJobs.Any()) return;

            foreach (var job in _clamAvVm.ScanJobs)
            {
                AvailableClamAvReports.Add(new SelectableReportItem
                {
                    Id = job.Id,
                    Title = job.TargetPath,
                    Timestamp = job.StartTime,
                    VulnCount = job.InfectedFiles,
                    RawData = job
                });
            }
            SelectedClamAvReport = AvailableClamAvReports.FirstOrDefault();
        });
    }

    #endregion
    #region 4. 汇总生成逻辑

    public DelegateCommand GenerateUnifiedReportCommand { get; }

    private async Task ExecuteGenerateReport()
    {
        IsGenerating = true;
        GenerationProgress = 5;
        GenerationStatus = "正在准备汇总模型...";

        try
        {
            var input = new SecurityReportInput
            {
                ProjectName = this.ProjectName,
                ProjectVersion = this.ProjectVersion,
                TargetEnvironment = this.TargetEnv,
                TestedBy = this.TestedBy,
                TestStartTime = DateTime.Now.AddDays(-1),
                TestEndTime = DateTime.Now,
                TestScope = "全栈安全审计"
            };

            // 1. GVM
            if (IncludeGvm && SelectedGvmReport != null)
            {
                GenerationStatus = "正在抓取 GVM 主机扫描数据...";
                var gReport = await _gvmService.GetReportAsync(SelectedGvmReport.Id, CancellationToken.None);
                input.GvmTarget = string.Join(", ", gReport.ScannedHosts);
                // 2026-11-05：原来只带 5 个字段，Severity/Port/Evidence/家族全丢，
                //   导致综合报告里 GVM 漏洞既没有准确等级、也没法按端口与 Nuclei 对齐。
                input.GvmResults = gReport.Results.Select(r => new GvmVulnerability
                {
                    Name = r.NvtName,
                    Description = r.Description,
                    Severity = r.Severity,
                    CvssScore = r.SeverityScore,
                    CveId = r.CveIds,
                    Solution = r.Solution,
                    Evidence = r.Evidence,
                    AffectedComponent = r.NvtFamily,
                    Port = int.TryParse(r.Port, out var port) ? port : null,
                }).ToList();
            }
            GenerationProgress = 20;

            // 2. AWVS
            if (IncludeAwvs && SelectedAwvsReport != null)
            {
                GenerationStatus = "正在拉取 AWVS Web 扫描详情...";
                var vulns = await _awvsService.GetScanVulnerabilitiesAsync(SelectedAwvsReport.Id, SelectedAwvsReport.RawData as string);
                input.AwvsTarget = SelectedAwvsReport.Title;
                input.AwvsResults = vulns.ToList();
            }
            GenerationProgress = 40;

            // 3. AppScan
            if (IncludeAppScan && SelectedAppScanReport != null)
            {
                GenerationStatus = "正在解析 AppScan 历史结果...";
                var appReport = await _appScanService.ImportXmlReportFromServerPathAsync(SelectedAppScanReport.Id);
                input.AppScanTarget = appReport.TargetUrl;
                input.AppScanResults = appReport.ScanIssues.ToList();
            }
            GenerationProgress = 60;

            // 4. Nmap
            if (IncludeNmap && SelectedNmapReport != null)
            {
                var job = SelectedNmapReport.RawData as NmapScanJob;
                input.NmapTarget = job.Target;
                input.NmapResults = job.Hosts.Select(h => new NmapHostResult
                {
                    IpAddress = h.IpAddress,
                    Hostname = h.Hostname,
                    OpenPorts = h.Ports.ToList()
                }).ToList();
            }

            // 5. Nuclei
            if (IncludeNuclei && SelectedNucleiReport != null)
            {
                var job = SelectedNucleiReport.RawData as NucleiScanJob;
                input.NucleiTarget = job.Target;
                input.NucleiResults = job.Vulnerabilities.Select(v => new NucleiResult
                {
                    TemplateId = v.TemplateId,
                    TemplateName = v.TemplateName,
                    Severity = v.Severity,
                    MatchedUrl = v.MatchedUrl,
                    CveId = v.CveId,
                    CvssScore = v.CvssScore
                }).ToList();
            }

            // 6. ClamAV
            if (IncludeClamAv && SelectedClamAvReport != null)
            {
                // 此时我们需要去内存或文件抓取感染文件列表
                input.ClamAvTarget = SelectedClamAvReport.Title;
                // 这里逻辑：如果ViewModel里还在，直接抓，不在则需要从历史导出读取
                input.ClamAvResults = _clamAvVm.ScanResults.Where(r => r.IsInfected).Select(r => new ClamAvThreat
                {
                    FilePath = r.FilePath,
                    MalwareName = r.VirusName
                }).ToList();
            }

            GenerationProgress = 90;
            GenerationStatus = "执行多工具交叉去重与风险评分...";

            var finalReport = _reportService.GenerateReport(input);

            GenerationStatus = "正在生成最终 HTML 报告...";
            var htmlPath = await ExportReportFiles(finalReport);

            // 落盘：JSON + 索引，重启后还能在"历史报告"里打开
            _reportService.SaveReport(finalReport, htmlPath);
            RefreshSavedReports();

            GenerationProgress = 100;
            GenerationStatus = "报告生成完毕";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"生成报告异常: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsGenerating = false; }
    }

    private async Task<string> ExportReportFiles(SecurityTestReport report)
    {
        var saveDir = _storage.GetFolder(ProjectName, ProjectVersion, FolderCategory.TestReports);
        string baseName = $"Consolidated_Security_Report_{DateTime.Now:yyyyMMdd_HHmm}";
        string htmlPath = Path.Combine(saveDir, baseName + ".html");

        await _reportService.ExportToHtmlAsync(report, htmlPath);
        Process.Start(new ProcessStartInfo(htmlPath) { UseShellExecute = true });
        return htmlPath;
    }

    #region 历史报告（2026-11-05）

    public ObservableCollection<SecurityReportIndexItem> SavedReports { get; } = new();

    private SecurityReportIndexItem _selectedSavedReport;
    public SecurityReportIndexItem SelectedSavedReport
    {
        get => _selectedSavedReport;
        set
        {
            SetProperty(ref _selectedSavedReport, value);
            OpenSavedReportCommand?.RaiseCanExecuteChanged();
            DeleteSavedReportCommand?.RaiseCanExecuteChanged();
        }
    }

    public DelegateCommand OpenSavedReportCommand { get; }
    public DelegateCommand DeleteSavedReportCommand { get; }

    /// <summary>把选中报告里的严重/高危漏洞批量转成缺陷单（2026-11-05）。</summary>
    public DelegateCommand PromoteToBugsCommand { get; }

    private void RefreshSavedReports()
    {
        SavedReports.Clear();
        foreach (var item in _reportService.LoadReportIndex())
            SavedReports.Add(item);
    }

    /// <summary>打开历史报告：优先用当时导出的 HTML；没有就从 JSON 重新导出一份。</summary>
    private void OpenSavedReport()
    {
        var item = SelectedSavedReport;
        if (item == null) return;

        try
        {
            var html = item.HtmlPath;

            if (string.IsNullOrWhiteSpace(html) || !File.Exists(html))
            {
                var report = _reportService.LoadReport(item.ReportId);
                if (report == null)
                {
                    MessageBox.Show("报告文件已丢失（JSON 不存在或已损坏）。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                html = Path.Combine(_reportService.ReportsDirectory, item.ReportId + ".html");
                _reportService.ExportToHtmlAsync(report, html).GetAwaiter().GetResult();
            }

            Process.Start(new ProcessStartInfo(html) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打开报告失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DeleteSavedReport()
    {
        var item = SelectedSavedReport;
        if (item == null) return;

        if (MessageBox.Show($"删除报告「{item.ProjectName} {item.ProjectVersion}」（{item.GeneratedAt:yyyy-MM-dd HH:mm}）？\n只删库里的记录与 JSON，已导出的 HTML 不动。",
                "确认删除", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        _reportService.DeleteReport(item.ReportId);
        RefreshSavedReports();
        SelectedSavedReport = null;
    }

    /// <summary>
    /// 把报告里的严重/高危漏洞转成缺陷单（2026-11-05）。
    /// 低危/信息类不转：缺陷池一旦被噪声淹没，就没人看了。
    /// </summary>
    private void PromoteToBugs()
    {
        var item = SelectedSavedReport;
        if (item == null) return;

        var report = _reportService.LoadReport(item.ReportId);
        if (report == null)
        {
            MessageBox.Show("报告文件缺失或已损坏，无法转缺陷单。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var targets = (report.Vulnerabilities ?? new()).Where(v =>
            v.Severity == VulnSeverity.Critical || v.Severity == VulnSeverity.High).ToList();

        if (targets.Count == 0)
        {
            MessageBox.Show($"这份报告共 {report.TotalVulnerabilities} 条漏洞，但没有严重/高危项，无需转缺陷单。",
                "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show($"将 {targets.Count} 条严重/高危漏洞登记为缺陷单？（{report.ProjectName} {report.ProjectVersion}）",
                "确认", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        var product = _appContext?.CurrentProductModel?.ProductName ?? report.ProjectName;
        var version = _appContext?.CurrentVersionModel?.VersionNumber ?? report.ProjectVersion;

        var ok = 0;
        foreach (var v in targets)
        {
            try
            {
                _storage.SaveBug(VulnToBug(v, report, product, version));
                ok++;
            }
            catch (Exception ex)
            {
                global::Core.Services.LogService.Instance.AddLog("Security",
                    $"转缺陷单失败（{v.Title}）：{ex.Message}", "error");
            }
        }

        MessageBox.Show($"已登记 {ok}/{targets.Count} 个缺陷单，可在「缺陷」页跟踪。",
            "完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static TestBug VulnToBug(UnifiedVulnerability v, SecurityTestReport report, string productName, string version) => new()
    {
        Id = $"SEC-{DateTime.Now:yyMMdd_HHmmss}-{Guid.NewGuid().ToString("N")[..4]}",
        Name = $"[安全漏洞] {v.Title} @ {v.AffectedTarget}",
        Description = $"来源工具：{v.SourceTool}\n类别：{v.SourceCategory}\n报告：{report.ProjectName} {report.ProjectVersion}",
        ActualResult =
            $"受影响目标：{v.AffectedTarget}:{v.Port}\n" +
            $"严重度：{v.Severity}（CVSS {v.CvssScore:F1}）\n" +
            (string.IsNullOrWhiteSpace(v.CveId) ? "" : $"CVE：{v.CveId}\n") +
            (string.IsNullOrWhiteSpace(v.Evidence) ? "" : $"证据：{v.Evidence}"),
        ExpectedResult = "目标不应存在该漏洞",
        StepsToReproduce = string.IsNullOrWhiteSpace(v.Description) ? "见报告中的扫描证据" : v.Description,
        StackTrace = v.Evidence ?? "",
        Severity = v.Severity == VulnSeverity.Critical ? BugSeverity.Critical : BugSeverity.High,
        Priority = v.Severity == VulnSeverity.Critical ? 1 : 2,
        Status = BugStatus.Active,
        Type = TestType.Safety,
        CreatedBy = "安全综合报告",
        ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        LastModifiedDate = DateTime.Now,
        Product = productName,
        Module = $"安全扫描 - {v.SourceTool}",
        ProductName = productName,
        Version = version,
        TestReportId = report.ReportId,
    };

    #endregion

    #endregion
}