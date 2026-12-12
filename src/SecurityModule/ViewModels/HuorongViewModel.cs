// ============================================================
// ViewModels/HuorongViewModel.cs
// ============================================================

using Core.Models;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Tools.Services;

namespace SecurityModule.ViewModels;

/// <summary>
/// 火绒安全集成视图模型
/// </summary>
public class HuorongViewModel : BindableBase
{
    private readonly IHuorongService _huorongService;
    private readonly Dispatcher _dispatcher;
    private CancellationTokenSource _scanCts;
    private DispatcherTimer _elapsedTimer;
    private DateTime _scanStartTime;

    #region Properties

    private bool _isInstalled;
    public bool IsInstalled
    {
        get => _isInstalled;
        set => SetProperty(ref _isInstalled, value);
    }

    private HuorongConfig _config;
    public HuorongConfig Config
    {
        get => _config;
        set => SetProperty(ref _config, value);
    }

    private HuorongProtectionStatus _protectionStatus;
    public HuorongProtectionStatus ProtectionStatus
    {
        get => _protectionStatus;
        set => SetProperty(ref _protectionStatus, value);
    }

    private bool _isScanning;
    public bool IsScanning
    {
        get => _isScanning;
        set
        {
            SetProperty(ref _isScanning, value);
            RaisePropertyChanged(nameof(CanStartScan));
            ((DelegateCommand)StartScanCommand).RaiseCanExecuteChanged();
            ((DelegateCommand)StopScanCommand).RaiseCanExecuteChanged();
        }
    }

    public bool CanStartScan => !IsScanning && IsInstalled;

    private string _selectedScanMode = "快速扫描";
    public string SelectedScanMode
    {
        get => _selectedScanMode;
        set => SetProperty(ref _selectedScanMode, value);
    }

    private double _scanProgress;
    public double ScanProgress
    {
        get => _scanProgress;
        set => SetProperty(ref _scanProgress, value);
    }

    private string _statusText = "就绪";
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    private string _currentScanFile;
    public string CurrentScanFile
    {
        get => _currentScanFile;
        set => SetProperty(ref _currentScanFile, value);
    }

    private long _scannedFileCount;
    public long ScannedFileCount
    {
        get => _scannedFileCount;
        set => SetProperty(ref _scannedFileCount, value);
    }

    private int _threatCount;
    public int ThreatCount
    {
        get => _threatCount;
        set => SetProperty(ref _threatCount, value);
    }

    private string _elapsedTime = "00:00:00";
    public string ElapsedTime
    {
        get => _elapsedTime;
        set => SetProperty(ref _elapsedTime, value);
    }

    private string _outputLog = "";
    public string OutputLog
    {
        get => _outputLog;
        set => SetProperty(ref _outputLog, value);
    }

    private HuorongThreat _selectedThreat;
    public HuorongThreat SelectedThreat
    {
        get => _selectedThreat;
        set => SetProperty(ref _selectedThreat, value);
    }

    private HuorongFirewallRule _selectedFirewallRule;
    public HuorongFirewallRule SelectedFirewallRule
    {
        get => _selectedFirewallRule;
        set => SetProperty(ref _selectedFirewallRule, value);
    }

    private HuorongQuarantineItem _selectedQuarantineItem;
    public HuorongQuarantineItem SelectedQuarantineItem
    {
        get => _selectedQuarantineItem;
        set => SetProperty(ref _selectedQuarantineItem, value);
    }

    // 过滤
    private string _threatFilter = "全部";
    public string ThreatFilter
    {
        get => _threatFilter;
        set
        {
            SetProperty(ref _threatFilter, value);
            ApplyThreatFilter();
        }
    }

    private string _riskLevelFilter = "全部";
    public string RiskLevelFilter
    {
        get => _riskLevelFilter;
        set
        {
            SetProperty(ref _riskLevelFilter, value);
            ApplyThreatFilter();
        }
    }

    // 当前选中的Tab页
    private int _selectedTabIndex;
    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    #endregion

    #region Collections

    public ObservableCollection<HuorongThreat> Threats { get; }
    public ICollectionView FilteredThreats { get; }
    public ObservableCollection<HuorongScanTarget> ScanTargets { get; }
    public ObservableCollection<HuorongScanResult> ScanHistory { get; }
    public ObservableCollection<HuorongFirewallRule> FirewallRules { get; }
    public ObservableCollection<HuorongNetworkEvent> NetworkEvents { get; }
    public ObservableCollection<HuorongQuarantineItem> QuarantineItems { get; }

    public List<string> ScanModeOptions { get; } = new List<string>
        {
            "快速扫描", "全盘扫描", "自定义扫描"
        };

    public List<string> ThreatFilterOptions { get; } = new List<string>
        {
            "全部", "病毒", "木马", "蠕虫", "广告", "风险软件", "黑客工具", "勒索软件"
        };

    public List<string> RiskLevelFilterOptions { get; } = new List<string>
        {
            "全部", "严重", "高", "中", "低"
        };

    #endregion

    #region Commands

    public ICommand CheckInstallCommand { get; }
    public ICommand RefreshStatusCommand { get; }
    public ICommand StartScanCommand { get; }
    public ICommand StopScanCommand { get; }
    public ICommand AddScanTargetCommand { get; }
    public ICommand RemoveScanTargetCommand { get; }
    public ICommand QuarantineThreatCommand { get; }
    public ICommand DeleteThreatCommand { get; }
    public ICommand TrustThreatCommand { get; }
    public ICommand QuarantineAllCommand { get; }
    public ICommand LoadQuarantineCommand { get; }
    public ICommand RestoreQuarantineCommand { get; }
    public ICommand DeleteQuarantineCommand { get; }
    public ICommand LoadFirewallRulesCommand { get; }
    public ICommand AddFirewallRuleCommand { get; }
    public ICommand RemoveFirewallRuleCommand { get; }
    public ICommand LoadNetworkEventsCommand { get; }
    public ICommand UpdateVirusDbCommand { get; }
    public ICommand StartServiceCommand { get; }
    public ICommand StopServiceCommand { get; }
    public ICommand ClearOutputCommand { get; }
    public ICommand ClearThreatsCommand { get; }
    public ICommand ExportThreatsCommand { get; }
    public ICommand SelectAllThreatsCommand { get; }

    #endregion

    #region Constructor

    public HuorongViewModel(IHuorongService huorongService)
    {
        _huorongService = huorongService;
        _dispatcher = Application.Current.Dispatcher;

        // 初始化集合
        Threats = new ObservableCollection<HuorongThreat>();
        ScanTargets = new ObservableCollection<HuorongScanTarget>();
        ScanHistory = new ObservableCollection<HuorongScanResult>();
        FirewallRules = new ObservableCollection<HuorongFirewallRule>();
        NetworkEvents = new ObservableCollection<HuorongNetworkEvent>();
        QuarantineItems = new ObservableCollection<HuorongQuarantineItem>();

        // 过滤视图
        FilteredThreats = CollectionViewSource.GetDefaultView(Threats);
        FilteredThreats.Filter = ThreatFilterPredicate;

        // 注册事件
        _huorongService.ScanProgressChanged += OnScanProgressChanged;
        _huorongService.ThreatDetected += OnThreatDetected;
        _huorongService.LogOutput += OnLogOutput;

        // 计时器
        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _elapsedTimer.Tick += (s, e) =>
        {
            ElapsedTime = (DateTime.Now - _scanStartTime).ToString(@"hh\:mm\:ss");
        };

        // 注册命令
        CheckInstallCommand = new DelegateCommand(async () => await CheckInstallAsync());
        RefreshStatusCommand = new DelegateCommand(async () => await RefreshStatusAsync());
        StartScanCommand = new DelegateCommand(async () => await StartScanAsync(), () => CanStartScan);
        StopScanCommand = new DelegateCommand(StopScan, () => IsScanning);
        AddScanTargetCommand = new DelegateCommand(AddScanTarget);
        RemoveScanTargetCommand = new DelegateCommand<HuorongScanTarget>(RemoveScanTarget);
        QuarantineThreatCommand = new DelegateCommand<HuorongThreat>(async t => await QuarantineThreatAsync(t));
        DeleteThreatCommand = new DelegateCommand<HuorongThreat>(async t => await DeleteThreatAsync(t));
        TrustThreatCommand = new DelegateCommand<HuorongThreat>(async t => await TrustThreatAsync(t));
        QuarantineAllCommand = new DelegateCommand(async () => await QuarantineAllAsync());
        LoadQuarantineCommand = new DelegateCommand(async () => await LoadQuarantineAsync());
        RestoreQuarantineCommand = new DelegateCommand<HuorongQuarantineItem>(async i => await RestoreQuarantineAsync(i));
        DeleteQuarantineCommand = new DelegateCommand<HuorongQuarantineItem>(async i => await DeleteQuarantineAsync(i));
        LoadFirewallRulesCommand = new DelegateCommand(async () => await LoadFirewallRulesAsync());
        AddFirewallRuleCommand = new DelegateCommand(async () => await AddFirewallRuleAsync());
        RemoveFirewallRuleCommand = new DelegateCommand<HuorongFirewallRule>(async r => await RemoveFirewallRuleAsync(r));
        LoadNetworkEventsCommand = new DelegateCommand(async () => await LoadNetworkEventsAsync());
        UpdateVirusDbCommand = new DelegateCommand(async () => await UpdateVirusDbAsync());
        StartServiceCommand = new DelegateCommand(async () => await SetServiceAsync(true));
        StopServiceCommand = new DelegateCommand(async () => await SetServiceAsync(false));
        ClearOutputCommand = new DelegateCommand(() => OutputLog = "");
        ClearThreatsCommand = new DelegateCommand(ClearThreats);
        ExportThreatsCommand = new DelegateCommand(async () => await ExportThreatsAsync());
        SelectAllThreatsCommand = new DelegateCommand(SelectAllThreats);

        // 启动检测
        _ = InitializeAsync();
    }

    #endregion

    #region Initialization

    private async Task InitializeAsync()
    {
        await CheckInstallAsync();
        if (IsInstalled)
        {
            await RefreshStatusAsync();
        }
    }

    private async Task CheckInstallAsync()
    {
        StatusText = "正在检测火绒...";
        IsInstalled = await _huorongService.CheckInstalledAsync();

        if (IsInstalled)
        {
            Config = await _huorongService.GetConfigAsync();
            StatusText = $"火绒 {Config.ProductVersion ?? "已安装"} - 就绪";
            AppendOutput($"[+] 火绒安全 {Config.ProductVersion} 已检测到");
            AppendOutput($"    安装路径: {Config.InstallPath}");
            AppendOutput($"    病毒库: {Config.VirusDbVersion}");
        }
        else
        {
            StatusText = "未检测到火绒安全软件";
            AppendOutput("[-] 未检测到火绒安全软件");
            AppendOutput("[*] 请确认火绒已正确安装");
        }

        ((DelegateCommand)StartScanCommand).RaiseCanExecuteChanged();
    }

    private async Task RefreshStatusAsync()
    {
        ProtectionStatus = await _huorongService.GetProtectionStatusAsync();
        RaisePropertyChanged(nameof(ProtectionStatus));
    }

    #endregion

    #region Scan

    private async Task StartScanAsync()
    {
        if (IsScanning) return;

        // 自定义扫描需要目标
        if (SelectedScanMode == "自定义扫描" && !ScanTargets.Any(t => t.IsSelected))
        {
            AppendOutput("[-] 请添加扫描目标");
            StatusText = "请添加扫描目标";
            return;
        }

        IsScanning = true;
        _scanCts = new CancellationTokenSource();
        _scanStartTime = DateTime.Now;
        _elapsedTimer.Start();
        ScanProgress = 0;
        ThreatCount = 0;
        ScannedFileCount = 0;

        AppendOutput($"\n{'═',60}");
        AppendOutput($"  {SelectedScanMode} 开始 [{DateTime.Now:yyyy-MM-dd HH:mm:ss}]");
        AppendOutput($"{'═',60}");

        try
        {
            var targets = SelectedScanMode == "自定义扫描"
                ? ScanTargets.Where(t => t.IsSelected).Select(t => t.Path).ToList()
                : null;

            var result = await _huorongService.ExecuteScanAsync(SelectedScanMode, targets, _scanCts.Token);

            _dispatcher.Invoke(() =>
            {
                ScanHistory.Insert(0, result);
            });

            StatusText = $"扫描完成 - {result.Summary}";
            ScanProgress = 100;
            AppendOutput($"[+] {result.Summary}");
        }
        catch (Exception ex)
        {
            AppendOutput($"[-] 扫描异常: {ex.Message}");
            StatusText = $"扫描失败: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
            _elapsedTimer.Stop();
            _scanCts?.Dispose();
            _scanCts = null;
        }
    }

    private void StopScan()
    {
        if (!IsScanning) return;
        _scanCts?.Cancel();
        _huorongService.CancelScan();
        AppendOutput("[!] 正在停止扫描...");
        StatusText = "正在停止...";
    }

    #endregion

    #region Scan Targets

    private void AddScanTarget()
    {
        var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择扫描目标目录",
            ShowNewFolderButton = false
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            if (!ScanTargets.Any(t => t.Path == dialog.SelectedPath))
            {
                ScanTargets.Add(new HuorongScanTarget
                {
                    Path = dialog.SelectedPath,
                    Type = "文件夹",
                    IsSelected = true
                });
                AppendOutput($"[+] 已添加扫描目标: {dialog.SelectedPath}");
            }
        }
    }

    private void RemoveScanTarget(HuorongScanTarget target)
    {
        if (target != null)
        {
            ScanTargets.Remove(target);
        }
    }

    #endregion

    #region Threat Handling

    private async Task QuarantineThreatAsync(HuorongThreat threat)
    {
        if (threat == null) return;

        var success = await _huorongService.QuarantineThreatAsync(threat);
        if (success)
        {
            AppendOutput($"[+] 已隔离: {threat.FileName}");
            await LoadQuarantineAsync();
        }
    }

    private async Task DeleteThreatAsync(HuorongThreat threat)
    {
        if (threat == null) return;

        var result = MessageBox.Show(
            $"确定要删除文件 \"{threat.FileName}\" 吗？\n路径: {threat.FilePath}\n\n此操作不可恢复！",
            "确认删除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            var success = await _huorongService.DeleteThreatAsync(threat);
            if (success)
            {
                AppendOutput($"[+] 已删除: {threat.FileName}");
            }
        }
    }

    private async Task TrustThreatAsync(HuorongThreat threat)
    {
        if (threat == null) return;

        var result = MessageBox.Show(
            $"确定要信任文件 \"{threat.FileName}\" 吗？\n威胁名称: {threat.ThreatName}\n\n信任后将不再报警此文件。",
            "确认信任",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            var success = await _huorongService.TrustThreatAsync(threat);
            if (success)
            {
                AppendOutput($"[+] 已信任: {threat.FileName}");
            }
        }
    }

    private async Task QuarantineAllAsync()
    {
        var selectedThreats = Threats.Where(t => t.IsSelected && t.Status == "已检测").ToList();
        if (!selectedThreats.Any())
        {
            selectedThreats = Threats.Where(t => t.Status == "已检测").ToList();
        }

        if (!selectedThreats.Any())
        {
            AppendOutput("[*] 没有需要处理的威胁");
            return;
        }

        var result = MessageBox.Show(
            $"确定要隔离 {selectedThreats.Count} 个威胁文件吗？",
            "批量隔离",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes) return;

        int successCount = 0;
        foreach (var threat in selectedThreats)
        {
            var success = await _huorongService.QuarantineThreatAsync(threat);
            if (success) successCount++;
        }

        AppendOutput($"[+] 批量隔离完成: {successCount}/{selectedThreats.Count} 成功");
        await LoadQuarantineAsync();
    }

    private void ClearThreats()
    {
        Threats.Clear();
        ThreatCount = 0;
    }

    private void SelectAllThreats()
    {
        var allSelected = Threats.All(t => t.IsSelected);
        foreach (var threat in Threats)
        {
            threat.IsSelected = !allSelected;
        }
    }

    private async Task ExportThreatsAsync()
    {
        if (!Threats.Any())
        {
            AppendOutput("[*] 没有威胁记录可导出");
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = "CSV文件|*.csv|文本文件|*.txt|JSON文件|*.json",
            FileName = $"火绒扫描报告_{DateTime.Now:yyyyMMdd_HHmmss}",
            DefaultExt = ".csv"
        };

        if (dialog.ShowDialog() == true)
        {
            try
            {
                var ext = Path.GetExtension(dialog.FileName).ToLower();

                if (ext == ".json")
                {
                    var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
                    var json = System.Text.Json.JsonSerializer.Serialize(Threats.ToList(), options);
                    await File.WriteAllTextAsync(dialog.FileName, json, System.Text.Encoding.UTF8);
                }
                else if (ext == ".csv")
                {
                    var lines = new List<string>
                        {
                            "威胁名称,类型,风险等级,文件名,文件路径,文件大小,MD5,检测时间,状态"
                        };

                    foreach (var t in Threats)
                    {
                        lines.Add($"\"{t.ThreatName}\",\"{t.ThreatType}\",\"{t.RiskLevel}\",\"{t.FileName}\",\"{t.FilePath}\",{t.FileSize},\"{t.FileMd5}\",\"{t.DetectedTime:O}\",\"{t.Status}\"");
                    }

                    await File.WriteAllLinesAsync(dialog.FileName, lines, System.Text.Encoding.UTF8);
                }
                else
                {
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine("═══════════════════════════════════════════════════════════");
                    sb.AppendLine("  火绒安全扫描报告");
                    sb.AppendLine($"  生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                    sb.AppendLine($"  威胁总数: {Threats.Count}");
                    sb.AppendLine("═══════════════════════════════════════════════════════════");
                    sb.AppendLine();

                    foreach (var t in Threats)
                    {
                        sb.AppendLine($"  [{t.RiskLevel}] {t.ThreatName}");
                        sb.AppendLine($"    类型: {t.ThreatType}");
                        sb.AppendLine($"    文件: {t.FilePath}");
                        sb.AppendLine($"    大小: {t.FileSizeDisplay}");
                        sb.AppendLine($"    MD5:  {t.FileMd5}");
                        sb.AppendLine($"    时间: {t.DetectedTime:yyyy-MM-dd HH:mm:ss}");
                        sb.AppendLine($"    状态: {t.Status}");
                        sb.AppendLine();
                    }

                    await File.WriteAllTextAsync(dialog.FileName, sb.ToString(), System.Text.Encoding.UTF8);
                }

                AppendOutput($"[+] 报告已导出: {dialog.FileName}");
            }
            catch (Exception ex)
            {
                AppendOutput($"[-] 导出失败: {ex.Message}");
            }
        }
    }

    #endregion

    #region Threat Filter

    private bool ThreatFilterPredicate(object obj)
    {
        if (obj is not HuorongThreat threat) return false;

        if (ThreatFilter != "全部" && threat.ThreatType != ThreatFilter)
            return false;

        if (RiskLevelFilter != "全部" && threat.RiskLevel != RiskLevelFilter)
            return false;

        return true;
    }

    private void ApplyThreatFilter()
    {
        FilteredThreats?.Refresh();
    }

    #endregion

    #region Quarantine

    private async Task LoadQuarantineAsync()
    {
        var items = await _huorongService.GetQuarantineListAsync();

        _dispatcher.Invoke(() =>
        {
            QuarantineItems.Clear();
            foreach (var item in items)
            {
                QuarantineItems.Add(item);
            }
        });

        AppendOutput($"[*] 隔离区: {items.Count} 个文件");
    }

    private async Task RestoreQuarantineAsync(HuorongQuarantineItem item)
    {
        if (item == null) return;

        var result = MessageBox.Show(
            $"确定要恢复文件 \"{item.OriginalFileName}\" 吗？\n\n恢复后文件将回到原始位置，可能存在安全风险。",
            "确认恢复",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            var success = await _huorongService.RestoreQuarantineItemAsync(item);
            if (success)
            {
                _dispatcher.Invoke(() => QuarantineItems.Remove(item));
                AppendOutput($"[+] 已恢复: {item.OriginalFileName}");
            }
        }
    }

    private async Task DeleteQuarantineAsync(HuorongQuarantineItem item)
    {
        if (item == null) return;

        var result = MessageBox.Show(
            $"确定要永久删除 \"{item.OriginalFileName}\" 吗？\n\n此操作不可恢复！",
            "确认删除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            var success = await _huorongService.DeleteQuarantineItemAsync(item);
            if (success)
            {
                _dispatcher.Invoke(() => QuarantineItems.Remove(item));
                AppendOutput($"[+] 已永久删除: {item.OriginalFileName}");
            }
        }
    }

    #endregion

    #region Firewall

    private async Task LoadFirewallRulesAsync()
    {
        var rules = await _huorongService.GetFirewallRulesAsync();

        _dispatcher.Invoke(() =>
        {
            FirewallRules.Clear();
            foreach (var rule in rules)
            {
                FirewallRules.Add(rule);
            }
        });

        AppendOutput($"[*] 防火墙规则: {rules.Count} 条");
    }

    private async Task AddFirewallRuleAsync()
    {
        // 创建一个默认规则（实际应用中应弹出对话框让用户配置）
        var rule = new HuorongFirewallRule
        {
            Name = $"自定义规则_{DateTime.Now:HHmmss}",
            Direction = "出站",
            Action = "阻止",
            Protocol = "TCP",
            Description = "用户自定义规则"
        };

        // 选择程序
        var dialog = new OpenFileDialog
        {
            Filter = "可执行文件|*.exe|所有文件|*.*",
            Title = "选择要限制的程序"
        };

        if (dialog.ShowDialog() == true)
        {
            rule.ProgramPath = dialog.FileName;
            rule.Name = $"阻止 {Path.GetFileNameWithoutExtension(dialog.FileName)}";

            var success = await _huorongService.AddFirewallRuleAsync(rule);
            if (success)
            {
                _dispatcher.Invoke(() => FirewallRules.Add(rule));
                AppendOutput($"[+] 已添加防火墙规则: {rule.Name}");
            }
        }
    }

    private async Task RemoveFirewallRuleAsync(HuorongFirewallRule rule)
    {
        if (rule == null) return;

        var result = MessageBox.Show(
            $"确定要删除规则 \"{rule.Name}\" 吗？",
            "确认删除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            var success = await _huorongService.RemoveFirewallRuleAsync(rule);
            if (success)
            {
                _dispatcher.Invoke(() => FirewallRules.Remove(rule));
            }
        }
    }

    #endregion

    #region Network Events

    private async Task LoadNetworkEventsAsync()
    {
        var events = await _huorongService.GetNetworkEventsAsync(200);

        _dispatcher.Invoke(() =>
        {
            NetworkEvents.Clear();
            foreach (var evt in events)
            {
                NetworkEvents.Add(evt);
            }
        });

        AppendOutput($"[*] 网络事件: {events.Count} 条");
    }

    #endregion

    #region Service Control

    private async Task UpdateVirusDbAsync()
    {
        StatusText = "正在更新病毒库...";
        AppendOutput("[*] 正在更新病毒库...");

        var success = await _huorongService.UpdateVirusDbAsync();

        if (success)
        {
            StatusText = "病毒库更新成功";
            // 刷新配置
            Config = await _huorongService.GetConfigAsync();
        }
        else
        {
            StatusText = "病毒库更新失败";
        }
    }

    private async Task SetServiceAsync(bool start)
    {
        var action = start ? "启动" : "停止";
        StatusText = $"正在{action}火绒服务...";

        var success = await _huorongService.SetServiceStatusAsync(start);

        if (success)
        {
            StatusText = $"火绒服务已{action}";
            await RefreshStatusAsync();
        }
        else
        {
            StatusText = $"{action}服务失败（可能需要管理员权限）";
        }
    }

    #endregion

    #region Event Handlers

    private void OnScanProgressChanged(object sender, HuorongScanProgressEventArgs e)
    {
        _dispatcher.Invoke(() =>
        {
            ScanProgress = e.Progress;
            ScannedFileCount = e.ScannedFiles;
            ThreatCount = e.ThreatsFound;
            CurrentScanFile = e.CurrentFile;
            StatusText = e.StatusText;
        });
    }

    private void OnThreatDetected(object sender, HuorongThreat threat)
    {
        _dispatcher.Invoke(() =>
        {
            Threats.Add(threat);
            ThreatCount = Threats.Count;
        });
    }

    private void OnLogOutput(object sender, string message)
    {
        _dispatcher.Invoke(() => AppendOutput(message));
    }

    #endregion

    #region Helpers

    private void AppendOutput(string message)
    {
        var timestamp = DateTime.Now.ToString("HH:mm:ss");
        OutputLog += $"[{timestamp}] {message}\n";
        RaisePropertyChanged(nameof(OutputLog));
    }

    #endregion
}


// ============================================================
// ViewModels/HuorongFirewallRuleEditorViewModel.cs
// ============================================================




/// <summary>
/// 防火墙规则编辑器视图模型
/// </summary>
public class HuorongFirewallRuleEditorViewModel : BindableBase
{
    private HuorongFirewallRule _rule;
    public HuorongFirewallRule Rule
    {
        get => _rule;
        set => SetProperty(ref _rule, value);
    }

    private bool _isConfirmed;
    public bool IsConfirmed
    {
        get => _isConfirmed;
        set => SetProperty(ref _isConfirmed, value);
    }

    public List<string> DirectionOptions { get; } = new List<string> { "入站", "出站", "双向" };
    public List<string> ActionOptions { get; } = new List<string> { "允许", "阻止", "询问" };
    public List<string> ProtocolOptions { get; } = new List<string> { "全部", "TCP", "UDP", "ICMP" };

    public ICommand BrowseProgramCommand { get; }
    public ICommand ConfirmCommand { get; }
    public ICommand CancelCommand { get; }

    public HuorongFirewallRuleEditorViewModel()
    {
        Rule = new HuorongFirewallRule();

        BrowseProgramCommand = new DelegateCommand(BrowseProgram);
        ConfirmCommand = new DelegateCommand(() => IsConfirmed = true);
        CancelCommand = new DelegateCommand(() => IsConfirmed = false);
    }

    private void BrowseProgram()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "可执行文件|*.exe|所有文件|*.*",
            Title = "选择程序"
        };

        if (dialog.ShowDialog() == true)
        {
            Rule.ProgramPath = dialog.FileName;
            if (string.IsNullOrEmpty(Rule.Name))
            {
                Rule.Name = $"规则 - {System.IO.Path.GetFileNameWithoutExtension(dialog.FileName)}";
            }
        }
    }
}
