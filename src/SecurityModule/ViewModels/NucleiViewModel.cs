// ============================================================
// ViewModels/NucleiViewModel.cs
// ============================================================

using Core.Services;
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Microsoft.Win32;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Tools.Services;

namespace SecurityModule.ViewModels
{
    /// <summary>
    /// Nuclei 视图模型
    /// 输出日志完全通过 NucleiLogEvent 发布给 TerminalViewModel.WriteLog()，
    /// 不再持有任何 TextBox 绑定属性，彻底规避 WPF TextBox 高频重绘卡死。
    /// </summary>
    public class NucleiViewModel : BindableBase
    {
        #region Fields

        private readonly INucleiService _nucleiService;
        private readonly IEventAggregator _ea;
        private CancellationTokenSource _scanCts;
        private readonly DispatcherTimer _elapsedTimer;
        private DateTime _scanStartTime;

        // 漏洞队列：后台线程入队，UI 线程定时批量消费（不涉及日志渲染）
        private readonly ConcurrentQueue<NucleiVulnerability> _vulnQueue = new();
        private readonly DispatcherTimer _vulnFlushTimer;

        private bool _isAvailable;
        private string _nucleiVersion = "未检测";
        private string _statusText = "就绪";
        private bool _isScanning;
        private double _scanProgress;
        private string _elapsedTime = "00:00:00";
        private string _commandPreview;

        private NucleiScanConfig _scanConfig;
        private NucleiVulnerability _selectedVulnerability;
        private NucleiScanJob _selectedJob;
        private NucleiScanSummary _scanSummary;

        private string _selectedSeverityFilter = "全部";
        private string _selectedTypeFilter = "全部";
        private string _searchKeyword;

        #endregion

        #region Constructor

        // 2026-11-05：转缺陷单需要存储与当前产品/版本上下文（Prism 自动注入）
        private readonly IStorageService _storage;
        private readonly IStudioInterface _appContext;

        public NucleiViewModel(IEventAggregator ea, IStorageService storage, IStudioInterface appContext)
        {
            _ea = ea;
            _storage = storage;
            _appContext = appContext;
            _nucleiService = new NucleiService();
            _nucleiService.ScanProgressChanged += OnScanProgressChanged;
            _nucleiService.VulnerabilityFound += OnVulnerabilityFound;
            _nucleiService.OutputReceived += OnOutputReceived;

            ScanConfig = new NucleiScanConfig();
            ScanSummary = new NucleiScanSummary();
            Vulnerabilities = new ObservableCollection<NucleiVulnerability>();
            FilteredVulnerabilities = new ObservableCollection<NucleiVulnerability>();
            ScanJobs = new ObservableCollection<NucleiScanJob>();

            SeverityOptions = new ObservableCollection<string> { "全部", "critical", "high", "medium", "low", "info" };
            ProtocolOptions = new ObservableCollection<string> { "全部", "http", "dns", "tcp", "ssl", "file", "network", "headless", "websocket" };
            SeverityFilterOptions = new ObservableCollection<string> { "全部", "critical", "high", "medium", "low", "info" };
            TypeFilterOptions = new ObservableCollection<string> { "全部", "http", "dns", "tcp", "ssl", "file", "network" };

            // 扫描计时器
            _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _elapsedTimer.Tick += (_, _) =>
                ElapsedTime = (DateTime.Now - _scanStartTime).ToString(@"hh\:mm\:ss");

            // 漏洞批量刷新计时器（每 200ms 消费一次，不涉及日志）
            _vulnFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _vulnFlushTimer.Tick += FlushVulnQueue;
            _vulnFlushTimer.Start();

            InitializeCommands();
            _ = CheckNucleiAsync();
        }

        #endregion

        #region Properties

        public bool IsAvailable
        {
            get => _isAvailable;
            set => SetProperty(ref _isAvailable, value);
        }

        public string NucleiVersion
        {
            get => _nucleiVersion;
            set => SetProperty(ref _nucleiVersion, value);
        }

        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        public bool IsScanning
        {
            get => _isScanning;
            set
            {
                if (SetProperty(ref _isScanning, value))
                {
                    StartScanCommand.RaiseCanExecuteChanged();
                    StopScanCommand.RaiseCanExecuteChanged();
                }
            }
        }

        public double ScanProgress
        {
            get => _scanProgress;
            set => SetProperty(ref _scanProgress, value);
        }

        public string ElapsedTime
        {
            get => _elapsedTime;
            set => SetProperty(ref _elapsedTime, value);
        }

        public string CommandPreview
        {
            get => _commandPreview;
            set => SetProperty(ref _commandPreview, value);
        }

        public NucleiScanConfig ScanConfig
        {
            get => _scanConfig;
            set => SetProperty(ref _scanConfig, value);
        }

        public NucleiScanSummary ScanSummary
        {
            get => _scanSummary;
            set => SetProperty(ref _scanSummary, value);
        }

        public NucleiVulnerability SelectedVulnerability
        {
            get => _selectedVulnerability;
            set => SetProperty(ref _selectedVulnerability, value);
        }

        public NucleiScanJob SelectedJob
        {
            get => _selectedJob;
            set
            {
                if (SetProperty(ref _selectedJob, value))
                {
                    DeleteSelectedJobCommand.RaiseCanExecuteChanged();
                    LoadJobResultsCommand.RaiseCanExecuteChanged();
                }
            }
        }

        public ObservableCollection<NucleiVulnerability> Vulnerabilities { get; }
        public ObservableCollection<NucleiVulnerability> FilteredVulnerabilities { get; private set; }
        public ObservableCollection<NucleiScanJob> ScanJobs { get; }

        public ObservableCollection<string> SeverityOptions { get; }
        public ObservableCollection<string> ProtocolOptions { get; }
        public ObservableCollection<string> SeverityFilterOptions { get; }
        public ObservableCollection<string> TypeFilterOptions { get; }

        public string SelectedSeverityFilter
        {
            get => _selectedSeverityFilter;
            set { if (SetProperty(ref _selectedSeverityFilter, value)) ApplyFilter(); }
        }

        public string SelectedTypeFilter
        {
            get => _selectedTypeFilter;
            set { if (SetProperty(ref _selectedTypeFilter, value)) ApplyFilter(); }
        }

        public string SearchKeyword
        {
            get => _searchKeyword;
            set { if (SetProperty(ref _searchKeyword, value)) ApplyFilter(); }
        }

        #endregion

        #region Commands

        public DelegateCommand CheckNucleiCommand { get; private set; }
        public DelegateCommand StartScanCommand { get; private set; }
        public DelegateCommand StopScanCommand { get; private set; }
        public DelegateCommand PreviewCommandCommand { get; private set; }
        public DelegateCommand CopyCommandCommand { get; private set; }
        public DelegateCommand UpdateTemplatesCommand { get; private set; }
        public DelegateCommand ClearResultsCommand { get; private set; }
        public DelegateCommand ClearOutputCommand { get; private set; }
        public DelegateCommand ExportResultsCommand { get; private set; }
        public DelegateCommand ImportResultsCommand { get; private set; }

        /// <summary>把高危/严重漏洞转成缺陷单（2026-11-05）。</summary>
        public DelegateCommand GenerateBugsCommand { get; private set; }
        public DelegateCommand BrowseTargetFileCommand { get; private set; }
        public DelegateCommand BrowseTemplatesPathCommand { get; private set; }
        public DelegateCommand DeleteSelectedJobCommand { get; private set; }
        public DelegateCommand LoadJobResultsCommand { get; private set; }

        private void InitializeCommands()
        {
            CheckNucleiCommand = new DelegateCommand(async () => await CheckNucleiAsync());
            StartScanCommand = new DelegateCommand(async () => await StartScanAsync(), () => !IsScanning && IsAvailable);
            StopScanCommand = new DelegateCommand(StopScan, () => IsScanning);
            PreviewCommandCommand = new DelegateCommand(PreviewCommand);
            CopyCommandCommand = new DelegateCommand(CopyCommand);
            UpdateTemplatesCommand = new DelegateCommand(async () => await UpdateTemplatesAsync());
            ClearResultsCommand = new DelegateCommand(ClearResults);
            // "清空日志"：向 xterm 发送清屏 ANSI 序列
            ClearOutputCommand = new DelegateCommand(ClearOutput);
            ExportResultsCommand = new DelegateCommand(ExportResults);
            ImportResultsCommand = new DelegateCommand(async () => await ImportResultsAsync());
            GenerateBugsCommand = new DelegateCommand(GenerateBugs, () => HasHighRiskResults);
            BrowseTargetFileCommand = new DelegateCommand(BrowseTargetFile);
            BrowseTemplatesPathCommand = new DelegateCommand(BrowseTemplatesPath);
            DeleteSelectedJobCommand = new DelegateCommand(DeleteSelectedJob, () => SelectedJob != null);
            LoadJobResultsCommand = new DelegateCommand(LoadJobResults, () => SelectedJob != null);
        }

        #endregion

        #region Command Implementations

        private async Task CheckNucleiAsync()
        {
            StatusText = "正在检测 Nuclei...";
            IsAvailable = await _nucleiService.CheckAvailabilityAsync();

            if (IsAvailable)
            {
                NucleiVersion = await _nucleiService.GetVersionAsync();
                StatusText = "Nuclei 就绪";
                WriteToTerminal($"\x1b[32m[+]\x1b[0m Nuclei {NucleiVersion} 就绪\r\n");
            }
            else
            {
                NucleiVersion = "未安装";
                StatusText = "Nuclei 不可用，请确认已安装并添加到 PATH";
                WriteToTerminal("\x1b[31m[-]\x1b[0m Nuclei 不可用，请确认已安装并添加到 PATH\r\n");
            }

            StartScanCommand.RaiseCanExecuteChanged();
        }

        private async Task StartScanAsync()
        {
            if (string.IsNullOrWhiteSpace(ScanConfig.Targets) && string.IsNullOrWhiteSpace(ScanConfig.TargetFile))
            {
                StatusText = "请输入扫描目标";
                WriteToTerminal("\x1b[33m[!]\x1b[0m 请输入扫描目标\r\n");
                return;
            }

            IsScanning = true;
            ScanProgress = 0;
            _scanStartTime = DateTime.Now;
            _elapsedTimer.Start();
            StatusText = "扫描中...";

            // 切换到 Terminal Tab，让用户能看到实时输出
            _ea.GetEvent<OpenLogPanelEvent>().Publish();
            _ea.GetEvent<SwitchLogTabEvent>().Publish(2);

            _scanCts = new CancellationTokenSource();

            try
            {
                // ── 关键：用 Task.Run 将整个扫描推到线程池 ──────────
                // DelegateCommand 的 async 回调在 UI SynchronizationContext
                // 上执行，直接 await 一个"看起来异步"但内部有同步操作的方法
                // 仍会卡住 UI 线程。Task.Run 显式切换到线程池，UI 立即释放。
                var config = ScanConfig;   // 捕获当前引用，避免跨线程访问 VM 属性
                var token = _scanCts.Token;

                var job = await Task.Run(
                    () => _nucleiService.ExecuteScanAsync(config, token),
                    token
                ).ConfigureAwait(false);

                // 结果回 UI 线程
                Application.Current.Dispatcher.Invoke(() =>
                {
                    ScanJobs.Insert(0, job);
                    if (job.Vulnerabilities != null)
                    {
                        foreach (var vuln in job.Vulnerabilities)
                            Vulnerabilities.Add(vuln);
                    }
                    UpdateSummary();
                    ApplyFilter();
                    StatusText = $"扫描完成 - 发现 {job.TotalFindings} 个问题";
                    ScanProgress = 100;
                });

                WriteToTerminal($"\r\n\x1b[32m[✓]\x1b[0m 扫描完成，耗时 {job.Duration}，共发现 \x1b[33m{job.TotalFindings}\x1b[0m 个问题\r\n");
            }
            catch (OperationCanceledException)
            {
                Application.Current.Dispatcher.Invoke(() => StatusText = "扫描已取消");
                WriteToTerminal("\x1b[33m[!]\x1b[0m 扫描已取消\r\n");
            }
            catch (Exception ex)
            {
                Application.Current.Dispatcher.Invoke(() => StatusText = $"扫描错误: {ex.Message}");
                WriteToTerminal($"\x1b[31m[-]\x1b[0m 扫描错误: {ex.Message}\r\n");
            }
            finally
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    IsScanning = false;
                    _elapsedTimer.Stop();
                });
                _scanCts?.Dispose();
                _scanCts = null;
            }
        }

        private void StopScan()
        {
            _scanCts?.Cancel();
            _nucleiService.CancelScan();
            StatusText = "正在停止扫描...";
            WriteToTerminal("\x1b[33m[!]\x1b[0m 正在停止扫描...\r\n");
        }

        private void PreviewCommand()
        {
            CommandPreview = $"nuclei {_nucleiService.BuildCommandLine(ScanConfig)}";
        }

        private void CopyCommand()
        {
            PreviewCommand();
            if (!string.IsNullOrEmpty(CommandPreview))
            {
                try { Clipboard.SetText(CommandPreview); StatusText = "命令已复制到剪贴板"; }
                catch { }
            }
        }

        private async Task UpdateTemplatesAsync()
        {
            StatusText = "正在更新模板...";
            WriteToTerminal("\x1b[36m[*]\x1b[0m 正在更新 Nuclei 模板...\r\n");
            var success = await _nucleiService.UpdateTemplatesAsync();
            StatusText = success ? "模板更新完成" : "模板更新失败";
        }

        private void ClearResults()
        {
            Vulnerabilities.Clear();
            FilteredVulnerabilities = new ObservableCollection<NucleiVulnerability>();
            RaisePropertyChanged(nameof(FilteredVulnerabilities));
            ScanSummary = new NucleiScanSummary();
            SelectedVulnerability = null;
            ScanProgress = 0;
            ElapsedTime = "00:00:00";
            StatusText = "结果已清空";
        }

        /// <summary>
        /// 向 xterm 发送 ANSI 清屏序列，不走 WPF 控件。
        /// </summary>
        private void ClearOutput()
        {
            // \x1b[2J = 清屏  \x1b[H = 光标回到左上角
            WriteToTerminal("\x1b[2J\x1b[H");
        }

        /// <summary>高危/严重漏洞才值得开单（低危/信息类进缺陷池只会淹没真正要修的）。</summary>
        private bool HasHighRiskResults =>
            Vulnerabilities.Any(v => IsHighOrCritical(v.Severity));

        private static bool IsHighOrCritical(string severity) =>
            string.Equals(severity, "critical", StringComparison.OrdinalIgnoreCase)
            || string.Equals(severity, "high", StringComparison.OrdinalIgnoreCase);

        private void GenerateBugs()
        {
            var targets = Vulnerabilities.Where(v => IsHighOrCritical(v.Severity)).ToList();
            if (targets.Count == 0)
            {
                global::Core.Services.LogService.Instance.AddLog("Nuclei", "没有高危/严重漏洞，无需转缺陷单", "info");
                return;
            }

            var product = _appContext?.CurrentProductModel?.ProductName ?? "未指定产品";
            var version = _appContext?.CurrentVersionModel?.VersionNumber ?? "";

            var count = 0;
            foreach (var v in targets)
            {
                try
                {
                    _storage.SaveBug(VulnToBug(v, product, version));
                    count++;
                }
                catch (Exception ex)
                {
                    global::Core.Services.LogService.Instance.AddLog("Nuclei", $"转缺陷单失败（{v.TemplateId}）：{ex.Message}", "error");
                }
            }

            if (count > 0)
            {
                _ea.GetEvent<RefreshExplorerEvent>().Publish();
                global::Core.Services.LogService.Instance.AddLog("Nuclei", $"已生成 {count} 个安全缺陷单（{product} {version}）", "success");
            }
        }

        private TestBug VulnToBug(NucleiVulnerability v, string productName, string version) => new()
        {
            Id = $"SEC-{DateTime.Now:yyMMdd_HHmmss}-{Guid.NewGuid().ToString("N")[..4]}",
            Name = $"[安全漏洞] {v.TemplateName} @ {v.MatchedUrl}",
            Description = $"Nuclei 模板扫描命中：{v.TemplateName}\n模板：{v.TemplateId}\n类型：{v.Type}\n作者：{v.Author}",
            ActualResult =
                $"命中位置：{v.MatchedUrl}\n主机：{v.Host}:{v.Port}（{v.Ip}）\n" +
                $"严重度：{v.Severity}\nMatcher：{v.MatcherName}\n" +
                (string.IsNullOrWhiteSpace(v.ExtractedResults) ? "" : $"提取结果：{v.ExtractedResults}"),
            ExpectedResult = "目标不应命中该漏洞模板",
            StepsToReproduce =
                $"1. 对 {v.Host} 执行 Nuclei 模板：{v.TemplateId}\n" +
                $"2. Matcher：{v.MatcherName}\n" +
                (string.IsNullOrWhiteSpace(v.CurlCommand) ? "" : $"3. 复现命令：{v.CurlCommand}\n"),
            StackTrace = string.IsNullOrWhiteSpace(v.CurlCommand) ? "" : $"curl 复现：\n{v.CurlCommand}",
            Severity = MapSeverity(v.Severity),
            Priority = IsHighOrCritical(v.Severity) ? 1 : 2,
            Status = BugStatus.Active,
            Type = TestType.Safety,
            CreatedBy = "Nuclei 自动化扫描",
            AssignedTo = _storage?.ConfigModel?.ZenTaoConfig?.ZenDaoUser,
            ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            LastModifiedDate = DateTime.Now,
            Product = productName,
            Module = "安全扫描 - Nuclei",
            ProductName = productName,
            Version = version,
        };

        private static BugSeverity MapSeverity(string severity) => (severity ?? "").ToLowerInvariant() switch
        {
            "critical" => BugSeverity.Critical,
            "high" => BugSeverity.High,
            "medium" => BugSeverity.Medium,
            "low" => BugSeverity.Low,
            _ => BugSeverity.Low,
        };

        private void ExportResults()
        {
            if (!Vulnerabilities.Any()) { StatusText = "没有可导出的结果"; return; }

            var dialog = new SaveFileDialog
            {
                Title = "导出扫描结果",
                Filter = "JSON 文件|*.json|CSV 文件|*.csv|文本文件|*.txt|HTML 报告|*.html",
                DefaultExt = ".json",
                FileName = $"nuclei_results_{DateTime.Now:yyyyMMdd_HHmmss}"
            };

            if (dialog.ShowDialog() == true)
            {
                try
                {
                    switch (Path.GetExtension(dialog.FileName).ToLower())
                    {
                        case ".json": ExportAsJson(dialog.FileName); break;
                        case ".csv": ExportAsCsv(dialog.FileName); break;
                        case ".txt": ExportAsText(dialog.FileName); break;
                        case ".html": ExportAsHtml(dialog.FileName); break;
                    }
                    StatusText = $"结果已导出: {dialog.FileName}";
                }
                catch (Exception ex) { StatusText = $"导出失败: {ex.Message}"; }
            }
        }

        private async Task ImportResultsAsync()
        {
            var dialog = new OpenFileDialog
            {
                Title = "导入 Nuclei 结果",
                Filter = "JSONL 文件|*.jsonl|JSON 文件|*.json|所有文件|*.*",
                Multiselect = false
            };

            if (dialog.ShowDialog() == true)
            {
                try
                {
                    StatusText = "正在导入结果...";
                    var vulnerabilities = await _nucleiService.ParseJsonOutputAsync(dialog.FileName);
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        foreach (var vuln in vulnerabilities)
                            Vulnerabilities.Add(vuln);
                        UpdateSummary();
                        ApplyFilter();
                    });
                    StatusText = $"已导入 {vulnerabilities.Count} 条结果";
                }
                catch (Exception ex) { StatusText = $"导入失败: {ex.Message}"; }
            }
        }

        private void BrowseTargetFile()
        {
            var dialog = new OpenFileDialog { Title = "选择目标文件", Filter = "文本文件|*.txt|所有文件|*.*" };
            if (dialog.ShowDialog() == true) ScanConfig.TargetFile = dialog.FileName;
        }

        private void BrowseTemplatesPath()
        {
            var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "选择模板目录",
                ShowNewFolderButton = false
            };
            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                ScanConfig.TemplatesPath = dialog.SelectedPath;
        }

        private void DeleteSelectedJob()
        {
            if (SelectedJob == null) return;
            ScanJobs.Remove(SelectedJob);
            SelectedJob = null;
            StatusText = "已删除选中的扫描记录";
        }

        private void LoadJobResults()
        {
            if (SelectedJob?.Vulnerabilities == null) return;
            Vulnerabilities.Clear();
            foreach (var vuln in SelectedJob.Vulnerabilities)
                Vulnerabilities.Add(vuln);
            UpdateSummary();
            ApplyFilter();
            StatusText = $"已加载 {SelectedJob.Name} 的扫描结果";
        }

        #endregion

        #region Event Handlers

        private void OnScanProgressChanged(object sender, NucleiProgressEventArgs e)
        {
            Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (e.Progress > 0) ScanProgress = e.Progress;
                if (!string.IsNullOrEmpty(e.StatusText)) StatusText = e.StatusText;
            });
        }

        /// <summary>
        /// 漏洞只入队，由 _vulnFlushTimer 批量消费，不触碰 UI 线程。
        /// </summary>
        private void OnVulnerabilityFound(object sender, NucleiVulnerability vuln)
        {
            _vulnQueue.Enqueue(vuln);
        }

        /// <summary>
        /// 输出行直接通过 NucleiLogEvent 发布给 TerminalViewModel.WriteLog()。
        /// WriteLog 内部调用 xterm.js term.write()，canvas 渲染，不阻塞 WPF UI 线程。
        /// nuclei 的行输出已是纯文本，加 \r\n 保证 xterm 换行正常。
        /// </summary>
        private void OnOutputReceived(object sender, NucleiOutputEventArgs e)
        {
            // 此回调由 NucleiService 在后台线程触发，WriteToTerminal 内部自动切回 UI 线程
            WriteToTerminal(e.Line + "\r\n");
        }

        /// <summary>
        /// 每 200ms 批量把漏洞队列刷入 ObservableCollection，与日志渲染解耦。
        /// </summary>
        private void FlushVulnQueue(object sender, EventArgs e)
        {
            if (_vulnQueue.IsEmpty) return;

            var hasNew = false;
            while (_vulnQueue.TryDequeue(out var vuln))
            {
                Vulnerabilities.Add(vuln);
                hasNew = true;
            }

            if (hasNew)
            {
                UpdateSummary();
                ApplyFilter();
            }
        }

        #endregion

        #region Private Helpers

        /// <summary>
        /// 向内置终端写入带颜色的文本，统一入口。
        /// Prism PubSubEvent 默认在发布线程执行订阅者回调，
        /// 而 TerminalViewModel.WriteLog 内部要访问 WPF 依赖属性（CoreWebView2），
        /// 必须在 UI 线程上发布，否则跨线程异常。
        /// </summary>
        private void WriteToTerminal(string text)
        {
            if (Application.Current.Dispatcher.CheckAccess())
                _ea.GetEvent<NucleiLogEvent>().Publish(text);
            else
                Application.Current.Dispatcher.InvokeAsync(
                    () => _ea.GetEvent<NucleiLogEvent>().Publish(text));
        }

        private void UpdateSummary()
        {
            int crit = 0, high = 0, med = 0, low = 0, info = 0;
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var v in Vulnerabilities)
            {
                switch (v.Severity?.ToLower())
                {
                    case "critical": crit++; break;
                    case "high": high++; break;
                    case "medium": med++; break;
                    case "low": low++; break;
                    case "info": info++; break;
                }
                if (!string.IsNullOrEmpty(v.Host)) hosts.Add(v.Host);
            }

            ScanSummary.TotalFindings = Vulnerabilities.Count;
            ScanSummary.CriticalCount = crit;
            ScanSummary.HighCount = high;
            ScanSummary.MediumCount = med;
            ScanSummary.LowCount = low;
            ScanSummary.InfoCount = info;
            ScanSummary.TotalTargets = hosts.Count;
        }

        private void ApplyFilter()
        {
            var filtered = Vulnerabilities.AsEnumerable();

            if (!string.IsNullOrEmpty(SelectedSeverityFilter) && SelectedSeverityFilter != "全部")
                filtered = filtered.Where(v => string.Equals(v.Severity, SelectedSeverityFilter, StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrEmpty(SelectedTypeFilter) && SelectedTypeFilter != "全部")
                filtered = filtered.Where(v => string.Equals(v.Type, SelectedTypeFilter, StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrEmpty(SearchKeyword))
            {
                var kw = SearchKeyword.ToLower();
                filtered = filtered.Where(v =>
                    (v.TemplateId?.ToLower().Contains(kw) ?? false) ||
                    (v.TemplateName?.ToLower().Contains(kw) ?? false) ||
                    (v.Host?.ToLower().Contains(kw) ?? false) ||
                    (v.MatchedUrl?.ToLower().Contains(kw) ?? false) ||
                    (v.CveId?.ToLower().Contains(kw) ?? false) ||
                    (v.Description?.ToLower().Contains(kw) ?? false));
            }

            var result = filtered
                .OrderByDescending(v => v.SeverityWeight)
                .ThenBy(v => v.Host)
                .ToList();

            FilteredVulnerabilities = new ObservableCollection<NucleiVulnerability>(result);
            RaisePropertyChanged(nameof(FilteredVulnerabilities));
        }

        private void ExportAsJson(string filePath)
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(filePath, JsonSerializer.Serialize(Vulnerabilities.ToList(), options), Encoding.UTF8);
        }

        private void ExportAsCsv(string filePath)
        {
            var sb = new StringBuilder();
            sb.AppendLine("模板ID,模板名称,严重性,类型,主机,匹配URL,IP,端口,CVE,CVSS,标签,时间戳");
            foreach (var v in Vulnerabilities)
            {
                sb.AppendLine(
                    $"\"{Ce(v.TemplateId)}\",\"{Ce(v.TemplateName)}\"," +
                    $"\"{Ce(v.Severity)}\",\"{Ce(v.Type)}\"," +
                    $"\"{Ce(v.Host)}\",\"{Ce(v.MatchedUrl)}\"," +
                    $"\"{Ce(v.Ip)}\",{v.Port}," +
                    $"\"{Ce(v.CveId)}\",{v.CvssScore}," +
                    $"\"{Ce(v.TagsDisplay)}\",\"{v.Timestamp:yyyy-MM-dd HH:mm:ss}\"");
            }
            File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
        }

        private void ExportAsText(string filePath)
        {
            var sb = new StringBuilder();
            sb.AppendLine("═══════════════════════════════════════════════════");
            sb.AppendLine("             Nuclei 扫描报告");
            sb.AppendLine($"             {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine("═══════════════════════════════════════════════════");
            sb.AppendLine($"Critical:{ScanSummary.CriticalCount}  High:{ScanSummary.HighCount}  Medium:{ScanSummary.MediumCount}  Low:{ScanSummary.LowCount}  Info:{ScanSummary.InfoCount}");
            sb.AppendLine();
            foreach (var v in Vulnerabilities.OrderByDescending(x => x.SeverityWeight))
            {
                sb.AppendLine($"[{v.Severity?.ToUpper()}] {v.DisplayName}");
                sb.AppendLine($"  Host:    {v.Host}");
                sb.AppendLine($"  URL:     {v.MatchedUrl}");
                if (!string.IsNullOrEmpty(v.CveId)) sb.AppendLine($"  CVE:     {v.CveId}");
                if (v.CvssScore > 0) sb.AppendLine($"  CVSS:    {v.CvssScore}");
                if (!string.IsNullOrEmpty(v.Description)) sb.AppendLine($"  Desc:    {v.Description}");
                sb.AppendLine("───────────────────────────────────────────────────");
            }
            File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
        }

        private void ExportAsHtml(string filePath)
        {
            var sb = new StringBuilder();
            sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"UTF-8\"><title>Nuclei Report</title><style>");
            sb.Append("body{font-family:-apple-system,sans-serif;background:#0d1117;color:#c9d1d9;padding:24px}");
            sb.Append("h1{color:#58a6ff}table{width:100%;border-collapse:collapse;margin-top:16px}");
            sb.Append("th{background:#161b22;color:#8b949e;padding:8px;text-align:left;border-bottom:1px solid #21262d}");
            sb.Append("td{padding:8px;border-bottom:1px solid #21262d}tr:hover{background:#161b22}");
            sb.Append(".c{color:#f85149}.h{color:#f0883e}.m{color:#d29922}.l{color:#58a6ff}.i{color:#8b949e}");
            sb.Append("</style></head><body>");
            sb.Append($"<h1>Nuclei 扫描报告</h1><p>{DateTime.Now:yyyy-MM-dd HH:mm:ss} &nbsp;|&nbsp; 总发现: {ScanSummary.TotalFindings}</p>");
            sb.Append("<table><thead><tr><th>严重性</th><th>模板</th><th>主机</th><th>匹配URL</th><th>CVE</th><th>时间</th></tr></thead><tbody>");
            foreach (var v in Vulnerabilities.OrderByDescending(x => x.SeverityWeight))
            {
                var cls = v.Severity?.ToLower() switch { "critical" => "c", "high" => "h", "medium" => "m", "low" => "l", _ => "i" };
                sb.Append($"<tr><td class=\"{cls}\">{He(v.Severity?.ToUpper())}</td><td>{He(v.DisplayName)}</td><td>{He(v.Host)}</td><td>{He(v.MatchedUrl)}</td><td>{He(v.CveId)}</td><td>{v.Timestamp:HH:mm:ss}</td></tr>");
            }
            sb.Append("</tbody></table></body></html>");
            File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
        }

        private static string Ce(string v) => string.IsNullOrEmpty(v) ? "" : v.Replace("\"", "\"\"");
        private static string He(string v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            return v.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        #endregion
    }
}