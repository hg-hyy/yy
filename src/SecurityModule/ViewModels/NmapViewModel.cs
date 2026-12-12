using Core.Interfaces;
using Core.Models;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Tools.Services;

namespace SecurityModule.ViewModels;

public class NmapViewModel : BindableBase
{
    #region Fields

    private readonly INmapService _nmapService;
    private readonly DispatcherTimer _elapsedTimer;
    private CancellationTokenSource _scanCts;
    private DateTime _scanStartTime;

    // 状态
    private bool _isAvailable;
    private bool _isScanning;
    private string _nmapVersion;
    private string _statusText = "就绪";
    private int _scanProgress;
    private string _elapsedTime = "00:00:00";
    private string _commandPreview;
    private bool _useCustomCommand; // 是否使用用户编辑的命令

    // 统计
    private int _hostsUp;
    private int _hostsTotal;
    private int _openPorts;
    private int _closedPorts;
    private int _filteredPorts;

    // 选中项
    private NmapHost _selectedHost;
    private NmapPort _selectedPort;
    private NmapScanJob _selectedJob;
    private string _selectedScanType;
    private string _selectedTimingTemplate;

    // 配置
    private NmapScanConfig _scanConfig;

    // 输出日志
    private string _outputLog = string.Empty;

    #endregion

    #region Constructor

    public NmapViewModel()
    {
        _nmapService = new NmapService();

        // 初始化配置
        ScanConfig = new NmapScanConfig();

        // 初始化集合
        Hosts = new ObservableCollection<NmapHost>();
        ScanJobs = new ObservableCollection<NmapScanJob>();
        OutputLines = new ObservableCollection<string>();

        // 扫描类型列表
        ScanTypes = new ObservableCollection<string>
        {
            "TCP SYN", "TCP Connect", "UDP", "ACK", "FIN", "Xmas", "Null", "Ping"
        };

        // 时间模板列表
        TimingTemplates = new ObservableCollection<string>
        {
            "T0 (偏执)", "T1 (鬼祟)", "T2 (礼貌)", "T3 (正常)", "T4 (激进)", "T5 (疯狂)"
        };

        // 脚本分类
        ScriptCategories = new ObservableCollection<string>
        {
            "default", "safe", "vuln", "discovery", "auth", "broadcast", "brute", "exploit"
        };

        // 默认选中
        SelectedScanType = "TCP SYN";
        SelectedTimingTemplate = "T3 (正常)";

        // 初始化命令
        CheckNmapCommand = new DelegateCommand(async () => await ExecuteCheckNmapAsync());
        StartScanCommand = new DelegateCommand(async () => await ExecuteStartScanAsync())
            .ObservesCanExecute(() => CanStartScan);
        StopScanCommand = new DelegateCommand(ExecuteStopScan)
            .ObservesCanExecute(() => IsScanning);
        ClearResultsCommand = new DelegateCommand(ExecuteClearResults);
        ClearOutputCommand = new DelegateCommand(ExecuteClearOutput);
        ExportResultsCommand = new DelegateCommand(ExecuteExportResults);
        ImportXmlCommand = new DelegateCommand(async () => await ExecuteImportXmlAsync());
        PreviewCommandCommand = new DelegateCommand(ExecutePreviewCommand);
        DeleteSelectedJobCommand = new DelegateCommand(ExecuteDeleteSelectedJob);
        CopyCommandCommand = new DelegateCommand(ExecuteCopyCommand);

        // 计时器
        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _elapsedTimer.Tick += (s, e) =>
        {
            ElapsedTime = (DateTime.Now - _scanStartTime).ToString(@"hh\:mm\:ss");
        };

        // 事件订阅
        _nmapService.ScanProgressChanged += OnScanProgressChanged;
        _nmapService.HostDiscovered += OnHostDiscovered;
        _nmapService.OutputReceived += OnOutputReceived;

        // 监听 ScanConfig 属性变化
        ScanConfig.PropertyChanged += OnScanConfigPropertyChanged;

        // 初始检测
        Task.Run(async () => await ExecuteCheckNmapAsync());
    }

    #endregion

    #region Properties - 状态

    public bool IsAvailable
    {
        get => _isAvailable;
        set
        {
            if (SetProperty(ref _isAvailable, value))
                RaisePropertyChanged(nameof(CanStartScan));
        }
    }

    public bool IsScanning
    {
        get => _isScanning;
        set
        {
            if (SetProperty(ref _isScanning, value))
                RaisePropertyChanged(nameof(CanStartScan));
        }
    }

    public bool CanStartScan => IsAvailable && !IsScanning && !string.IsNullOrWhiteSpace(ScanConfig?.Target);

    public string NmapVersion
    {
        get => _nmapVersion;
        set => SetProperty(ref _nmapVersion, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public int ScanProgress
    {
        get => _scanProgress;
        set => SetProperty(ref _scanProgress, value);
    }

    public string ElapsedTime
    {
        get => _elapsedTime;
        set => SetProperty(ref _elapsedTime, value);
    }


    private bool _isUpdatingFromConfig = false;
    /// <summary>
    /// 命令预览 - 用户可编辑，编辑后标记为自定义命令
    /// </summary>
    // 修改 CommandPreview 属性
    public string CommandPreview
    {
        get => _commandPreview;
        set
        {
            if (SetProperty(ref _commandPreview, value))
            {
                // 如果是用户手动修改（非程序自动生成）
                if (!_isUpdatingFromConfig)
                {
                    _useCustomCommand = true;
                    ParseTargetFromCommand(value);
                }
            }
        }
    }

    public string OutputLog
    {
        get => _outputLog;
        set => SetProperty(ref _outputLog, value);
    }

    #endregion

    #region Properties - 统计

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

    public int ClosedPorts
    {
        get => _closedPorts;
        set => SetProperty(ref _closedPorts, value);
    }

    public int FilteredPorts
    {
        get => _filteredPorts;
        set => SetProperty(ref _filteredPorts, value);
    }

    #endregion

    #region Properties - 配置

    public NmapScanConfig ScanConfig
    {
        get => _scanConfig;
        set
        {
            if (_scanConfig != null)
                _scanConfig.PropertyChanged -= OnScanConfigPropertyChanged;

            if (SetProperty(ref _scanConfig, value) && value != null)
                value.PropertyChanged += OnScanConfigPropertyChanged;
        }
    }

    public string SelectedScanType
    {
        get => _selectedScanType;
        set
        {
            if (SetProperty(ref _selectedScanType, value))
            {
                ScanConfig.ScanType = value;
                UpdateCommandPreview();
            }
        }
    }

    public string SelectedTimingTemplate
    {
        get => _selectedTimingTemplate;
        set
        {
            if (SetProperty(ref _selectedTimingTemplate, value) && value != null)
            {
                ScanConfig.TimingTemplate = value.Split(' ')[0];
                UpdateCommandPreview();
            }
        }
    }

    #endregion

    #region Properties - 集合

    public ObservableCollection<NmapHost> Hosts { get; }
    public ObservableCollection<NmapScanJob> ScanJobs { get; }
    public ObservableCollection<string> OutputLines { get; }
    public ObservableCollection<string> ScanTypes { get; }
    public ObservableCollection<string> TimingTemplates { get; }
    public ObservableCollection<string> ScriptCategories { get; }

    #endregion

    #region Properties - 选中项

    public NmapHost SelectedHost
    {
        get => _selectedHost;
        set
        {
            if (SetProperty(ref _selectedHost, value))
            {
                RaisePropertyChanged(nameof(SelectedHostPorts));
                RaisePropertyChanged(nameof(SelectedHostDisplayName));
                RaisePropertyChanged(nameof(SelectedHostOsFamily));
                RaisePropertyChanged(nameof(SelectedHostLatency));
                RaisePropertyChanged(nameof(SelectedHostMacAddress));
            }
        }
    }

    /// <summary>
    /// 选中主机的端口列表 - 直接绑定用，解决嵌套属性不刷新问题
    /// </summary>
    public ObservableCollection<NmapPort> SelectedHostPorts => _selectedHost?.Ports;
    public string SelectedHostDisplayName => _selectedHost?.DisplayName ?? "未选择";
    public string SelectedHostOsFamily => _selectedHost?.OsFamily ?? "-";
    public double SelectedHostLatency => _selectedHost?.Latency ?? 0;
    public string SelectedHostMacAddress => _selectedHost?.MacAddress ?? "-";

    public NmapPort SelectedPort
    {
        get => _selectedPort;
        set => SetProperty(ref _selectedPort, value);
    }

    public NmapScanJob SelectedJob
    {
        get => _selectedJob;
        set => SetProperty(ref _selectedJob, value);
    }

    #endregion

    #region Commands

    public DelegateCommand CheckNmapCommand { get; }
    public DelegateCommand StartScanCommand { get; }
    public DelegateCommand StopScanCommand { get; }
    public DelegateCommand ClearResultsCommand { get; }
    public DelegateCommand ClearOutputCommand { get; }
    public DelegateCommand ExportResultsCommand { get; }
    public DelegateCommand ImportXmlCommand { get; }
    public DelegateCommand PreviewCommandCommand { get; }
    public DelegateCommand DeleteSelectedJobCommand { get; }
    public DelegateCommand CopyCommandCommand { get; }

    #endregion

    #region Command Implementations



    // 核心方法：从命令行字符串中提取目标地址
    private void ParseTargetFromCommand111(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return;

        // 排除 nmap 关键字和以 - 开头的参数
        var parts = cmd.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

        // 通常 nmap 的目标在最后，或者是不以 '-' 开头的单词
        // 我们从后往前找第一个不以 '-' 开头且不是 'nmap' 的单词
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            string p = parts[i];
            if (p.Equals("nmap", StringComparison.OrdinalIgnoreCase)) continue;

            // 排除掉参数（如 -sS, -p, --script 等）
            // 排除掉参数的值（如果前一个词是以 -p, -g, -D 等开头，当前词可能是参数值，这里简化处理）
            if (!p.StartsWith("-"))
            {
                // 找到了疑似目标的字符串
                // 解绑事件防止回传触发 UpdateCommandPreview
                ScanConfig.PropertyChanged -= OnScanConfigPropertyChanged;
                ScanConfig.Target = p;
                ScanConfig.PropertyChanged += OnScanConfigPropertyChanged;

                RaisePropertyChanged(nameof(CanStartScan));
                break;
            }
        }
    }


    private void ParseTargetFromCommand(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return;

        var parts = cmd.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            string p = parts[i];
            if (p.Equals("nmap", StringComparison.OrdinalIgnoreCase)) continue;

            if (!p.StartsWith("-"))
            {
                // 找到了目标 IP/域名
                // 关键点：在修改 Target 之前，确保 _useCustomCommand 已经是 true
                // 这样 OnScanConfigPropertyChanged 就会因为上面的判断而跳过命令重置
                _useCustomCommand = true;

                if (ScanConfig.Target != p)
                {
                    ScanConfig.Target = p;
                }
                break;
            }
        }
    }



    private async Task ExecuteCheckNmapAsync()
    {
        try
        {
            var available = await _nmapService.CheckAvailabilityAsync();
            Application.Current.Dispatcher.Invoke(() =>
            {
                IsAvailable = available;
                if (available)
                {
                    Task.Run(async () =>
                    {
                        var version = await _nmapService.GetVersionAsync();
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            NmapVersion = version;
                            StatusText = "Nmap 就绪";
                        });
                    });
                }
                else
                {
                    NmapVersion = null;
                    StatusText = "Nmap 未安装或不在 PATH 中";
                }
            });
        }
        catch (Exception ex)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                IsAvailable = false;
                StatusText = $"检测 Nmap 失败: {ex.Message}";
            });
        }
    }

    private async Task ExecuteStartScanAsync()
    {
        // 修改判断逻辑：自定义命令下只要预览框有内容即可
        bool hasTarget = !string.IsNullOrWhiteSpace(ScanConfig.Target);
        bool hasCustomCmd = _useCustomCommand && !string.IsNullOrWhiteSpace(CommandPreview);

        if (!hasTarget && !hasCustomCmd)
        {
            MessageBox.Show("请输入扫描目标或完整的 Nmap 命令。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 重置状态
        IsScanning = true;
        StatusText = "正在扫描...";
        ScanProgress = 0;
        HostsUp = 0;
        HostsTotal = 0;
        OpenPorts = 0;
        ClosedPorts = 0;
        FilteredPorts = 0;
        Hosts.Clear();
        OutputLines.Clear();
        OutputLog = string.Empty;

        _scanCts = new CancellationTokenSource();
        _scanStartTime = DateTime.Now;
        _elapsedTimer.Start();

        try
        {
            NmapScanJob job;

            if (_useCustomCommand && !string.IsNullOrWhiteSpace(CommandPreview))
            {
                // 使用用户编辑后的自定义命令
                job = await _nmapService.ExecuteCustomCommandAsync(CommandPreview, _scanCts.Token);
            }
            else
            {
                // 使用配置生成的命令
                job = await _nmapService.ExecuteScanAsync(ScanConfig, _scanCts.Token);
            }

            // 更新结果
            Application.Current.Dispatcher.Invoke(() =>
            {
                foreach (var host in job.Hosts)
                {
                    if (!Hosts.Any(h => h.IpAddress == host.IpAddress))
                        Hosts.Add(host);
                }

                HostsUp = job.HostsUp;
                HostsTotal = job.HostsTotal;
                OpenPorts = job.OpenPorts;
                ClosedPorts = Hosts.Sum(h => h.ClosedPortCount);
                FilteredPorts = Hosts.Sum(h => h.FilteredPortCount);
                ScanProgress = 100;

                ScanJobs.Insert(0, job);

                StatusText = job.Status == "已完成"
                    ? $"扫描完成 - {HostsUp} 台主机在线, {OpenPorts} 个开放端口"
                    : $"扫描{job.Status}";
            });
        }
        catch (Exception ex)
        {
            StatusText = $"扫描错误: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
            _elapsedTimer.Stop();
            _scanCts?.Dispose();
            _scanCts = null;
        }
    }

    private void ExecuteStopScan()
    {
        _nmapService.CancelScan();
        _scanCts?.Cancel();
        StatusText = "正在停止扫描...";
    }

    private void ExecuteClearResults()
    {
        Hosts.Clear();
        HostsUp = 0;
        HostsTotal = 0;
        OpenPorts = 0;
        ClosedPorts = 0;
        FilteredPorts = 0;
        ScanProgress = 0;
        ElapsedTime = "00:00:00";
        StatusText = "就绪";
        SelectedHost = null;
        SelectedPort = null;
    }

    private void ExecuteClearOutput()
    {
        OutputLines.Clear();
        OutputLog = string.Empty;
    }

    private void ExecuteExportResults()
    {
        if (!Hosts.Any())
        {
            MessageBox.Show("没有可导出的扫描结果。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出扫描结果",
            Filter = "HTML 报告 (*.html)|*.html|PDF 报告 (*.pdf)|*.pdf|CSV 文件 (*.csv)|*.csv|文本报告 (*.txt)|*.txt|JSON (*.json)|*.json",
            DefaultExt = ".html",
            FileName = $"Nmap_扫描报告_{DateTime.Now:yyyyMMdd_HHmmss}"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            var ext = Path.GetExtension(dialog.FileName).ToLower();
            var currentJob = ScanJobs.FirstOrDefault();

            switch (ext)
            {
                case ".html":
                    ExportToHtml(dialog.FileName, Hosts, currentJob);
                    break;
                case ".pdf":
                    ExportToPdf(dialog.FileName, Hosts, currentJob);
                    break;
                case ".csv":
                    ExportToCsv(dialog.FileName);
                    break;
                case ".txt":
                    ExportToText(dialog.FileName);
                    break;
                case ".json":
                    ExportToJson(dialog.FileName);
                    break;
            }

            StatusText = $"已导出到: {Path.GetFileName(dialog.FileName)}";
            MessageBox.Show($"结果已导出到:\n{dialog.FileName}", "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }



    private async Task ExecuteImportXmlAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入 Nmap XML 结果",
            Filter = "XML 文件 (*.xml)|*.xml",
            Multiselect = false
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            StatusText = "正在解析 XML...";
            var job = await _nmapService.ParseXmlResultAsync(dialog.FileName);

            if (job != null)
            {
                Hosts.Clear();
                foreach (var host in job.Hosts)
                    Hosts.Add(host);

                HostsUp = job.HostsUp;
                HostsTotal = job.HostsTotal;
                OpenPorts = job.OpenPorts;
                ClosedPorts = Hosts.Sum(h => h.ClosedPortCount);
                FilteredPorts = Hosts.Sum(h => h.FilteredPortCount);

                job.Name = $"导入_{Path.GetFileNameWithoutExtension(dialog.FileName)}";
                job.Status = "已导入";
                job.StartTime = DateTime.Now;
                ScanJobs.Insert(0, job);

                StatusText = $"导入完成 - {HostsUp} 台主机, {OpenPorts} 个开放端口";
            }
            else
            {
                MessageBox.Show("无法解析 XML 文件，请确认是有效的 Nmap XML 输出。", "解析失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                StatusText = "就绪";
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导入失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText = "就绪";
        }
    }

    private void ExecutePreviewCommand()
    {
        UpdateCommandPreview();
    }

    private void ExecuteDeleteSelectedJob()
    {
        if (SelectedJob == null) return;

        var result = MessageBox.Show(
            $"确定要删除扫描记录 \"{SelectedJob.Name}\" 吗？",
            "确认删除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            ScanJobs.Remove(SelectedJob);
            SelectedJob = null;
        }
    }

    private void ExecuteCopyCommand()
    {
        if (!string.IsNullOrEmpty(CommandPreview))
        {
            Clipboard.SetText(CommandPreview);
            StatusText = "命令已复制到剪贴板";
        }
    }

    #endregion

    #region Event Handlers

    private void OnScanConfigPropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NmapScanConfig.Target))
        {
            RaisePropertyChanged(nameof(CanStartScan));
            // 只有在非自定义模式下，修改 Target 才自动更新预览
            if (!_useCustomCommand) UpdateCommandPreview();
        }
        else
        {
            // 关键逻辑：如果修改的是 Target 以外的配置（如勾选了 -sV）
            // 自动重置为默认生成模式，以便 UI 配置生效
            _useCustomCommand = false;
            UpdateCommandPreview();
        }
    }

    private void OnScanProgressChanged(object sender, NmapProgressEventArgs e)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            if (e.Progress > 0)
                ScanProgress = e.Progress;
            if (!string.IsNullOrEmpty(e.StatusText))
                StatusText = e.StatusText;
        });
    }

    private void OnHostDiscovered(object sender, NmapHost host)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            if (!Hosts.Any(h => h.IpAddress == host.IpAddress))
            {
                Hosts.Add(host);
                HostsUp = Hosts.Count(h => h.State == "up");
            }
        });
    }

    private void OnOutputReceived(object sender, NmapOutputEventArgs e)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            OutputLines.Add(e.Line);
            OutputLog += e.Line + Environment.NewLine;

            while (OutputLines.Count > 1000)
                OutputLines.RemoveAt(0);
        });
    }

    #endregion

    #region Private Methods

    /// <summary>
    /// 更新命令预览（从配置生成，重置自定义标记）
    /// </summary>
    /// <summary>
    /// 更新命令预览（从 UI 配置生成）
    /// </summary>
    private void UpdateCommandPreview()
    {
        // 如果已经在自定义模式，除非用户点击了某些配置勾选框，否则不应随便重置
        // 这里我们强制将标志设为 false，因为这个方法通常是由 UI 勾选项触发的
        _useCustomCommand = false;

        var newCommand = _nmapService.BuildCommandLine(ScanConfig);

        // 使用字段赋值，避免触发 CommandPreview 属性的 setter 再次解析目标
        if (_commandPreview != newCommand)
        {
            _commandPreview = newCommand;
            RaisePropertyChanged(nameof(CommandPreview));
        }
    }

    #endregion

    #region Private Methods - 导出

    private void ExportToCsv(string filePath)
    {
        using (var writer = new StreamWriter(filePath, false, Encoding.UTF8))
        {
            writer.WriteLine("主机IP,主机名,状态,端口,协议,端口状态,服务,产品,版本,操作系统");

            foreach (var host in Hosts)
            {
                if (host.Ports.Any())
                {
                    foreach (var port in host.Ports)
                    {
                        writer.WriteLine(
                            $"\"{host.IpAddress}\",\"{host.Hostname ?? ""}\",\"{host.State}\"," +
                            $"{port.PortNumber},\"{port.Protocol}\",\"{port.State}\"," +
                            $"\"{port.Service ?? ""}\",\"{port.Product ?? ""}\",\"{port.Version ?? ""}\"," +
                            $"\"{host.OsFamily ?? ""}\"");
                    }
                }
                else
                {
                    writer.WriteLine(
                        $"\"{host.IpAddress}\",\"{host.Hostname ?? ""}\",\"{host.State}\"," +
                        $",,,,,,\"{host.OsFamily ?? ""}\"");
                }
            }
        }
    }

    private void ExportToText(string filePath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("═══════════════════════════════════════════════════════════");
        sb.AppendLine("                    Nmap 扫描报告");
        sb.AppendLine($"                 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("═══════════════════════════════════════════════════════════");
        sb.AppendLine();
        sb.AppendLine($"主机总数: {HostsTotal}  |  在线: {HostsUp}  |  开放端口: {OpenPorts}");
        sb.AppendLine();

        foreach (var host in Hosts)
        {
            sb.AppendLine("───────────────────────────────────────────────────────────");
            sb.AppendLine($"主机: {host.DisplayName}");
            sb.AppendLine($"状态: {host.State}  |  延迟: {host.Latency:F1}ms");

            if (!string.IsNullOrEmpty(host.OsFamily))
                sb.AppendLine($"操作系统: {host.OsFamily} (准确度: {host.Accuracy}%)");

            if (!string.IsNullOrEmpty(host.MacAddress))
                sb.AppendLine($"MAC: {host.MacAddress} ({host.Vendor})");

            sb.AppendLine();

            if (host.Ports.Any())
            {
                sb.AppendLine($"  {"端口",-12}{"状态",-12}{"服务",-16}{"版本",-30}");
                sb.AppendLine($"  {"────",-12}{"────",-12}{"────",-16}{"────",-30}");

                foreach (var port in host.Ports.OrderBy(p => p.PortNumber))
                {
                    sb.AppendLine($"  {port.PortDisplay,-12}{port.State,-12}{port.Service ?? "",-16}{port.ServiceDisplay ?? "",-30}");
                }
            }

            sb.AppendLine();
        }

        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
    }

    private void ExportToJson(string filePath)
    {
        // 简单 JSON 序列化（不依赖第三方库）
        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine($"  \"scanTime\": \"{DateTime.Now:yyyy-MM-ddTHH:mm:ss}\",");
        sb.AppendLine($"  \"hostsTotal\": {HostsTotal},");
        sb.AppendLine($"  \"hostsUp\": {HostsUp},");
        sb.AppendLine($"  \"openPorts\": {OpenPorts},");
        sb.AppendLine("  \"hosts\": [");

        for (int i = 0; i < Hosts.Count; i++)
        {
            var host = Hosts[i];
            sb.AppendLine("    {");
            sb.AppendLine($"      \"ip\": \"{EscapeJson(host.IpAddress)}\",");
            sb.AppendLine($"      \"hostname\": \"{EscapeJson(host.Hostname ?? "")}\",");
            sb.AppendLine($"      \"state\": \"{EscapeJson(host.State)}\",");
            sb.AppendLine($"      \"os\": \"{EscapeJson(host.OsFamily ?? "")}\",");
            sb.AppendLine($"      \"latency\": {host.Latency:F2},");
            sb.AppendLine("      \"ports\": [");

            for (int j = 0; j < host.Ports.Count; j++)
            {
                var port = host.Ports[j];
                sb.AppendLine("        {");
                sb.AppendLine($"          \"port\": {port.PortNumber},");
                sb.AppendLine($"          \"protocol\": \"{EscapeJson(port.Protocol)}\",");
                sb.AppendLine($"          \"state\": \"{EscapeJson(port.State)}\",");
                sb.AppendLine($"          \"service\": \"{EscapeJson(port.Service ?? "")}\",");
                sb.AppendLine($"          \"product\": \"{EscapeJson(port.Product ?? "")}\",");
                sb.AppendLine($"          \"version\": \"{EscapeJson(port.Version ?? "")}\"");
                sb.Append("        }");
                sb.AppendLine(j < host.Ports.Count - 1 ? "," : "");
            }

            sb.AppendLine("      ]");
            sb.Append("    }");
            sb.AppendLine(i < Hosts.Count - 1 ? "," : "");
        }

        sb.AppendLine("  ]");
        sb.AppendLine("}");

        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
    }

    private string EscapeJson(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
    }

    #endregion

    #region HTML 导出

    public void ExportToHtml(string filePath, IEnumerable<NmapHost> hosts, NmapScanJob job = null)
    {
        var sb = new StringBuilder();

        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"zh-CN\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"UTF-8\">");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\">");
        sb.AppendLine("  <title>Nmap 扫描报告</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine(GetHtmlStyles());
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");

        // 报告头部
        sb.AppendLine("  <div class=\"report-header\">");
        sb.AppendLine("    <h1>Nmap 扫描报告</h1>");
        sb.AppendLine($"    <p class=\"report-time\">生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}</p>");
        if (job != null)
        {
            sb.AppendLine($"    <p>目标: <code>{EscapeHtml(job.Target)}</code></p>");
            sb.AppendLine($"    <p>扫描类型: {EscapeHtml(job.ScanType)}</p>");
            if (!string.IsNullOrEmpty(job.CommandLine))
                sb.AppendLine($"    <p>命令: <code>{EscapeHtml(job.CommandLine)}</code></p>");
            sb.AppendLine($"    <p>开始时间: {job.StartTime:yyyy-MM-dd HH:mm:ss}</p>");
            if (job.EndTime.HasValue)
                sb.AppendLine($"    <p>结束时间: {job.EndTime:yyyy-MM-dd HH:mm:ss}</p>");
        }
        sb.AppendLine("  </div>");

        // 统计摘要
        var hostList = hosts.ToList();
        var totalOpen = hostList.Sum(h => h.OpenPortCount);
        var totalClosed = hostList.Sum(h => h.ClosedPortCount);
        var totalFiltered = hostList.Sum(h => h.FilteredPortCount);
        var hostsUp = hostList.Count(h => h.State == "up");

        sb.AppendLine("  <div class=\"summary\">");
        sb.AppendLine("    <h2>扫描摘要</h2>");
        sb.AppendLine("    <div class=\"summary-grid\">");
        sb.AppendLine($"      <div class=\"summary-card\"><span class=\"number\">{hostsUp}</span><span class=\"label\">在线主机</span></div>");
        sb.AppendLine($"      <div class=\"summary-card\"><span class=\"number\">{hostList.Count}</span><span class=\"label\">总主机数</span></div>");
        sb.AppendLine($"      <div class=\"summary-card open\"><span class=\"number\">{totalOpen}</span><span class=\"label\">开放端口</span></div>");
        sb.AppendLine($"      <div class=\"summary-card closed\"><span class=\"number\">{totalClosed}</span><span class=\"label\">关闭端口</span></div>");
        sb.AppendLine($"      <div class=\"summary-card filtered\"><span class=\"number\">{totalFiltered}</span><span class=\"label\">过滤端口</span></div>");
        sb.AppendLine("    </div>");
        sb.AppendLine("  </div>");

        // 主机详情
        sb.AppendLine("  <div class=\"hosts\">");
        sb.AppendLine("    <h2>主机详情</h2>");

        foreach (var host in hostList)
        {
            sb.AppendLine("    <div class=\"host-card\">");
            sb.AppendLine("      <div class=\"host-header\">");
            sb.AppendLine($"        <h3>{EscapeHtml(host.IpAddress)}</h3>");
            sb.AppendLine($"        <span class=\"state state-{host.State}\">{host.State}</span>");
            sb.AppendLine("      </div>");

            // 主机信息
            sb.AppendLine("      <div class=\"host-info\">");
            if (!string.IsNullOrEmpty(host.Hostname))
                sb.AppendLine($"        <p><strong>主机名:</strong> {EscapeHtml(host.Hostname)}</p>");
            if (!string.IsNullOrEmpty(host.OsFamily))
                sb.AppendLine($"        <p><strong>操作系统:</strong> {EscapeHtml(host.OsFamily)} (准确度: {host.Accuracy}%)</p>");
            if (!string.IsNullOrEmpty(host.MacAddress))
                sb.AppendLine($"        <p><strong>MAC 地址:</strong> {EscapeHtml(host.MacAddress)} {(string.IsNullOrEmpty(host.Vendor) ? "" : $"({EscapeHtml(host.Vendor)})")}</p>");
            if (host.Latency > 0)
                sb.AppendLine($"        <p><strong>延迟:</strong> {host.Latency:F2} ms</p>");
            sb.AppendLine("      </div>");

            // 端口表格
            if (host.Ports != null && host.Ports.Any())
            {
                sb.AppendLine("      <table class=\"port-table\">");
                sb.AppendLine("        <thead>");
                sb.AppendLine("          <tr>");
                sb.AppendLine("            <th>端口</th>");
                sb.AppendLine("            <th>协议</th>");
                sb.AppendLine("            <th>状态</th>");
                sb.AppendLine("            <th>服务</th>");
                sb.AppendLine("            <th>产品</th>");
                sb.AppendLine("            <th>版本</th>");
                sb.AppendLine("          </tr>");
                sb.AppendLine("        </thead>");
                sb.AppendLine("        <tbody>");

                foreach (var port in host.Ports)
                {
                    var stateClass = port.State switch
                    {
                        "open" => "port-open",
                        "closed" => "port-closed",
                        "filtered" => "port-filtered",
                        _ => ""
                    };

                    sb.AppendLine("          <tr>");
                    sb.AppendLine($"            <td>{port.PortNumber}</td>");
                    sb.AppendLine($"            <td>{EscapeHtml(port.Protocol)}</td>");
                    sb.AppendLine($"            <td class=\"{stateClass}\">{EscapeHtml(port.State)}</td>");
                    sb.AppendLine($"            <td>{EscapeHtml(port.Service ?? "-")}</td>");
                    sb.AppendLine($"            <td>{EscapeHtml(port.Product ?? "-")}</td>");
                    sb.AppendLine($"            <td>{EscapeHtml(port.Version ?? "-")}</td>");
                    sb.AppendLine("          </tr>");

                    // 脚本结果
                    if (port.ScriptResults != null && port.ScriptResults.Any())
                    {
                        foreach (var script in port.ScriptResults)
                        {
                            sb.AppendLine("          <tr class=\"script-row\">");
                            sb.AppendLine($"            <td colspan=\"6\"><span class=\"script-id\">{EscapeHtml(script.ScriptId)}</span>: <pre>{EscapeHtml(script.Output)}</pre></td>");
                            sb.AppendLine("          </tr>");
                        }
                    }
                }

                sb.AppendLine("        </tbody>");
                sb.AppendLine("      </table>");
            }
            else
            {
                sb.AppendLine("      <p class=\"no-ports\">未发现端口信息</p>");
            }

            sb.AppendLine("    </div>");
        }

        sb.AppendLine("  </div>");

        // 页脚
        sb.AppendLine("  <div class=\"footer\">");
        sb.AppendLine("    <p>由 TestStudio Nmap 模块生成</p>");
        sb.AppendLine("  </div>");

        sb.AppendLine("</body>");
        sb.AppendLine("</html>");

        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
    }

    private string GetHtmlStyles()
    {
        return @"
    * { margin: 0; padding: 0; box-sizing: border-box; }
    body {
      font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif;
      background: #0a0e1a;
      color: #e2e8f0;
      padding: 40px;
      line-height: 1.6;
    }
    .report-header {
      border-bottom: 2px solid #1e3a5f;
      padding-bottom: 20px;
      margin-bottom: 30px;
    }
    .report-header h1 {
      font-size: 28px;
      color: #60a5fa;
      margin-bottom: 10px;
    }
    .report-header p { margin: 4px 0; color: #94a3b8; }
    .report-header code {
      background: #1e293b;
      padding: 2px 8px;
      border-radius: 4px;
      font-family: 'Consolas', monospace;
      font-size: 13px;
      color: #7dd3fc;
    }
    .report-time { color: #64748b; font-size: 14px; }
    .summary { margin-bottom: 30px; }
    .summary h2 { font-size: 20px; color: #e2e8f0; margin-bottom: 16px; }
    .summary-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(140px, 1fr));
      gap: 16px;
    }
    .summary-card {
      background: #1e293b;
      border: 1px solid #334155;
      border-radius: 8px;
      padding: 20px;
      text-align: center;
    }
    .summary-card .number { display: block; font-size: 32px; font-weight: bold; color: #60a5fa; }
    .summary-card .label { display: block; font-size: 12px; color: #94a3b8; margin-top: 4px; }
    .summary-card.open .number { color: #34d399; }
    .summary-card.closed .number { color: #f87171; }
    .summary-card.filtered .number { color: #fbbf24; }
    .hosts h2 { font-size: 20px; color: #e2e8f0; margin-bottom: 16px; }
    .host-card {
      background: #1e293b;
      border: 1px solid #334155;
      border-radius: 8px;
      padding: 20px;
      margin-bottom: 20px;
    }
    .host-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      margin-bottom: 12px;
    }
    .host-header h3 { font-size: 18px; color: #f1f5f9; }
    .state {
      padding: 4px 12px;
      border-radius: 12px;
      font-size: 12px;
      font-weight: 600;
      text-transform: uppercase;
    }
    .state-up { background: #064e3b; color: #34d399; }
    .state-down { background: #450a0a; color: #f87171; }
    .host-info { margin-bottom: 16px; }
    .host-info p { margin: 4px 0; font-size: 14px; color: #cbd5e1; }
    .host-info strong { color: #94a3b8; }
    .port-table {
      width: 100%;
      border-collapse: collapse;
      font-size: 13px;
    }
    .port-table th {
      background: #0f172a;
      padding: 10px 12px;
      text-align: left;
      color: #94a3b8;
      font-weight: 600;
      border-bottom: 1px solid #334155;
    }
    .port-table td {
      padding: 8px 12px;
      border-bottom: 1px solid #1e3a5f;
      color: #e2e8f0;
    }
    .port-table tr:hover td { background: #0f172a; }
    .port-open { color: #34d399; font-weight: 600; }
    .port-closed { color: #f87171; }
    .port-filtered { color: #fbbf24; }
    .script-row td {
      background: #0f172a;
      font-size: 12px;
      color: #94a3b8;
    }
    .script-id { color: #a78bfa; font-weight: 600; }
    .script-row pre {
      white-space: pre-wrap;
      word-break: break-all;
      margin-top: 4px;
      font-family: 'Consolas', monospace;
      font-size: 11px;
    }
    .no-ports { color: #64748b; font-style: italic; font-size: 14px; }
    .footer {
      margin-top: 40px;
      padding-top: 20px;
      border-top: 1px solid #334155;
      text-align: center;
      color: #64748b;
      font-size: 12px;
    }
    @media print {
      body { background: #fff; color: #1e293b; padding: 20px; }
      .report-header h1 { color: #1e40af; }
      .summary-card { border: 1px solid #e2e8f0; }
      .summary-card .number { color: #1e40af; }
      .summary-card.open .number { color: #059669; }
      .summary-card.closed .number { color: #dc2626; }
      .summary-card.filtered .number { color: #d97706; }
      .host-card { border: 1px solid #e2e8f0; background: #f8fafc; }
      .port-table th { background: #f1f5f9; }
      .port-open { color: #059669; }
      .port-closed { color: #dc2626; }
      .port-filtered { color: #d97706; }
    }";
    }

    #endregion

    #region PDF 导出

    /// <summary>
    /// 导出为 PDF（通过 HTML 中间格式，使用系统浏览器打印或内嵌简易 PDF 生成）
    /// </summary>
    public void ExportToPdf(string filePath, IEnumerable<NmapHost> hosts, NmapScanJob job = null)
    {
        // 生成 PDF 内容
        var hostList = hosts.ToList();
        var pdfBytes = GeneratePdfBytes(hostList, job);
        File.WriteAllBytes(filePath, pdfBytes);
    }

    /// <summary>
    /// 生成简易 PDF 字节（纯文本 PDF，无需第三方库）
    /// </summary>
    private byte[] GeneratePdfBytes(List<NmapHost> hosts, NmapScanJob job)
    {
        var content = new StringBuilder();

        // 标题
        content.AppendLine("NMAP SCAN REPORT");
        content.AppendLine(new string('=', 60));
        content.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        content.AppendLine();

        if (job != null)
        {
            content.AppendLine($"Target:     {job.Target}");
            content.AppendLine($"Scan Type:  {job.ScanType}");
            if (!string.IsNullOrEmpty(job.CommandLine))
                content.AppendLine($"Command:    {job.CommandLine}");
            content.AppendLine($"Start Time: {job.StartTime:yyyy-MM-dd HH:mm:ss}");
            if (job.EndTime.HasValue)
                content.AppendLine($"End Time:   {job.EndTime:yyyy-MM-dd HH:mm:ss}");
            content.AppendLine();
        }

        // 摘要
        var totalOpen = hosts.Sum(h => h.OpenPortCount);
        var totalClosed = hosts.Sum(h => h.ClosedPortCount);
        var totalFiltered = hosts.Sum(h => h.FilteredPortCount);
        var hostsUp = hosts.Count(h => h.State == "up");

        content.AppendLine("SUMMARY");
        content.AppendLine(new string('-', 40));
        content.AppendLine($"Hosts Up:       {hostsUp}");
        content.AppendLine($"Total Hosts:    {hosts.Count}");
        content.AppendLine($"Open Ports:     {totalOpen}");
        content.AppendLine($"Closed Ports:   {totalClosed}");
        content.AppendLine($"Filtered Ports: {totalFiltered}");
        content.AppendLine();

        // 主机详情
        content.AppendLine("HOST DETAILS");
        content.AppendLine(new string('=', 60));

        foreach (var host in hosts)
        {
            content.AppendLine();
            content.AppendLine($"Host: {host.IpAddress} ({host.State})");
            if (!string.IsNullOrEmpty(host.Hostname))
                content.AppendLine($"  Hostname: {host.Hostname}");
            if (!string.IsNullOrEmpty(host.OsFamily))
                content.AppendLine($"  OS:       {host.OsFamily} (Accuracy: {host.Accuracy}%)");
            if (!string.IsNullOrEmpty(host.MacAddress))
                content.AppendLine($"  MAC:      {host.MacAddress} {(string.IsNullOrEmpty(host.Vendor) ? "" : $"({host.Vendor})")}");
            if (host.Latency > 0)
                content.AppendLine($"  Latency:  {host.Latency:F2} ms");

            content.AppendLine();

            if (host.Ports != null && host.Ports.Any())
            {
                content.AppendLine($"  {"PORT",-8} {"PROTO",-6} {"STATE",-12} {"SERVICE",-15} {"PRODUCT",-20} {"VERSION"}");
                content.AppendLine($"  {new string('-', 8)} {new string('-', 6)} {new string('-', 12)} {new string('-', 15)} {new string('-', 20)} {new string('-', 20)}");

                foreach (var port in host.Ports)
                {
                    content.AppendLine($"  {port.PortNumber,-8} {port.Protocol,-6} {port.State,-12} {(port.Service ?? "-"),-15} {(port.Product ?? "-"),-20} {port.Version ?? "-"}");

                    if (port.ScriptResults != null)
                    {
                        foreach (var script in port.ScriptResults)
                        {
                            content.AppendLine($"    [Script: {script.ScriptId}]");
                            if (!string.IsNullOrEmpty(script.Output))
                            {
                                foreach (var line in script.Output.Split('\n'))
                                    content.AppendLine($"      {line.TrimEnd()}");
                            }
                        }
                    }
                }
            }
            else
            {
                content.AppendLine("  No port information available.");
            }

            content.AppendLine(new string('-', 60));
        }

        content.AppendLine();
        content.AppendLine("--- End of Report ---");
        content.AppendLine("Generated by TestStudio Nmap Module");

        // 生成 PDF 文件
        return BuildPdf(content.ToString());
    }

    /// <summary>
    /// 构建最小化 PDF 文件（符合 PDF 1.4 规范，纯文本内容）
    /// </summary>
    private byte[] BuildPdf(string textContent)
    {
        var lines = textContent.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);

        // PDF 使用 Courier 字体，每行 14pt 行高
        const float fontSize = 9f;
        const float lineHeight = 12f;
        const float marginLeft = 50f;
        const float marginTop = 50f;
        const float pageWidth = 612f;  // Letter
        const float pageHeight = 792f;
        const float usableHeight = pageHeight - marginTop * 2;
        var linesPerPage = (int)(usableHeight / lineHeight);

        // 分页
        var pages = new List<List<string>>();
        var currentPage = new List<string>();

        foreach (var line in lines)
        {
            currentPage.Add(line);
            if (currentPage.Count >= linesPerPage)
            {
                pages.Add(currentPage);
                currentPage = new List<string>();
            }
        }
        if (currentPage.Any())
            pages.Add(currentPage);

        using var ms = new MemoryStream();
        using var writer = new StreamWriter(ms, new UTF8Encoding(false));

        var offsets = new List<long>();

        // Header
        writer.Write("%PDF-1.4\n");
        writer.Write("%\xe2\xe3\xcf\xd3\n");
        writer.Flush();

        // Object 1: Catalog
        offsets.Add(ms.Position);
        writer.Write("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        writer.Flush();

        // Object 2: Pages
        offsets.Add(ms.Position);
        var pageRefs = string.Join(" ", Enumerable.Range(0, pages.Count).Select(i => $"{i + 4} 0 R"));
        writer.Write($"2 0 obj\n<< /Type /Pages /Kids [{pageRefs}] /Count {pages.Count} >>\nendobj\n");
        writer.Flush();

        // Object 3: Font
        offsets.Add(ms.Position);
        writer.Write("3 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Courier >>\nendobj\n");
        writer.Flush();

        // Page objects and content streams
        var nextObjNum = 4;
        var pageObjNums = new List<int>();
        var contentObjNums = new List<int>();

        foreach (var page in pages)
        {
            var pageObjNum = nextObjNum++;
            var contentObjNum = nextObjNum++;
            pageObjNums.Add(pageObjNum);
            contentObjNums.Add(contentObjNum);
        }

        for (int i = 0; i < pages.Count; i++)
        {
            // Page object
            offsets.Add(ms.Position);
            writer.Write($"{pageObjNums[i]} 0 obj\n");
            writer.Write($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {pageWidth} {pageHeight}] ");
            writer.Write($"/Contents {contentObjNums[i]} 0 R ");
            writer.Write($"/Resources << /Font << /F1 3 0 R >> >> >>\n");
            writer.Write("endobj\n");
            writer.Flush();

            // Content stream
            var streamContent = new StringBuilder();
            streamContent.Append("BT\n");
            streamContent.Append($"/F1 {fontSize} Tf\n");
            streamContent.Append($"{lineHeight} TL\n");
            streamContent.Append($"{marginLeft} {pageHeight - marginTop} Td\n");

            foreach (var line in pages[i])
            {
                var escaped = EscapePdfString(line);
                streamContent.Append($"({escaped}) Tj T*\n");
            }

            streamContent.Append("ET\n");

            var streamBytes = Encoding.ASCII.GetBytes(streamContent.ToString());

            offsets.Add(ms.Position);
            writer.Write($"{contentObjNums[i]} 0 obj\n");
            writer.Write($"<< /Length {streamBytes.Length} >>\n");
            writer.Write("stream\n");
            writer.Flush();
            ms.Write(streamBytes, 0, streamBytes.Length);
            writer.Write("\nendstream\nendobj\n");
            writer.Flush();
        }

        // Cross-reference table
        var xrefOffset = ms.Position;
        var totalObjects = offsets.Count + 1; // +1 for object 0
        writer.Write("xref\n");
        writer.Write($"0 {totalObjects}\n");
        writer.Write("0000000000 65535 f \n");

        foreach (var offset in offsets)
        {
            writer.Write($"{offset:D10} 00000 n \n");
        }

        // Trailer
        writer.Write("trailer\n");
        writer.Write($"<< /Size {totalObjects} /Root 1 0 R >>\n");
        writer.Write("startxref\n");
        writer.Write($"{xrefOffset}\n");
        writer.Write("%%EOF\n");
        writer.Flush();

        return ms.ToArray();
    }

    private string EscapePdfString(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";

        // PDF 字符串中需要转义的字符
        return input
            .Replace("\\", "\\\\")
            .Replace("(", "\\(")
            .Replace(")", "\\)")
            .Replace("\r", "")
            .Replace("\t", "    ");
    }

    #endregion

    #region Utility

    private string EscapeHtml(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        return input
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&#39;");
    }

    #endregion

}