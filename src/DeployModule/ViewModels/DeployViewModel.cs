using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Tools.Services;

namespace DeployModule.ViewModels;

public class DeployViewModel : BindableBase
{
    #region 字段

    // ★ 路径铁律：包缓存统一放 {BaseDirectory}/TestStudio/PackageCache
    private readonly string _localDownloadDir = Path.Combine(
        Core.Services.DataRoot.Resolve(), "PackageCache");

    private readonly IHostDeploy _deployService;

    private readonly IFtpService _ftpService;

    private readonly IDialogService _dialogService;

    private readonly IStorageService _storageService;

    private static readonly SemaphoreSlim _downloadLock = new(1, 1);

    /// <summary>每个主机独立的取消令牌，用于“重置”时真正停止对应 SSH 任务。</summary>
    private readonly object _hostCtsLock = new();
    private readonly Dictionary<HostTarget, CancellationTokenSource> _hostCts = new();

    /// <summary>当前批次的取消令牌（共享下载流程也挂在上面）。</summary>
    private CancellationTokenSource? _batchCts;

    /// <summary>批量勾选时抑制逐项回算，避免全选框闪烁。</summary>
    private bool _suppressPackageSelectionSync;

    /// <summary>列表加载版本号，丢弃过期的异步结果（快速切换数据源时）。</summary>
    private int _packageLoadVersion;

    /// <summary>当前包列表加载的取消令牌。</summary>
    private CancellationTokenSource? _packageLoadCts;

    /// <summary>当前列表对应的数据源；切换数据源时才清空旧列表。</summary>
    private PackageSourceType? _loadedSourceType;

    /// <summary>包列表加载失败原因；空字符串表示没有错误。</summary>
    private string _packageLoadError = string.Empty;
    public string PackageLoadError
    {
        get => _packageLoadError;
        set => SetProperty(ref _packageLoadError, value ?? string.Empty);
    }

    private static readonly Regex SafeSshTokenPattern =
        new(@"^[A-Za-z0-9_.\-:@]+$", RegexOptions.Compiled);

    #endregion

    #region 属性

    public ObservableCollection<PackageModel> Packages { get; } = new();

    /// <summary>包列表的过滤视图：只影响显示，部署仍读取 Packages 中真实的勾选结果。</summary>
    public ICollectionView PackagesView { get; }

    private string _packageSearchText = string.Empty;

    /// <summary>按包文件名搜索（不区分大小写）。</summary>
    public string PackageSearchText
    {
        get => _packageSearchText;
        set
        {
            if (!SetProperty(ref _packageSearchText, value ?? string.Empty)) return;
            ApplyPackageFilter();
        }
    }

    private int _visiblePackageCount;
    public int VisiblePackageCount
    {
        get => _visiblePackageCount;
        set
        {
            if (SetProperty(ref _visiblePackageCount, value))
                RaisePropertyChanged(nameof(PackageListSummary));
        }
    }

    /// <summary>筛选后的数量提示：显示 X / 共 Y。</summary>
    public string PackageListSummary => $"显示 {VisiblePackageCount} / 共 {Packages.Count}";

    public ObservableCollection<HostTarget> Hosts => _storageService.ConfigModel.HostTargets;

    private int _packageCount;
    public int PackageCount
    {
        get => _packageCount;
        set => SetProperty(ref _packageCount, value);
    }

    private bool _isPackageLoading;
    public bool IsPackageLoading
    {
        get => _isPackageLoading;
        set => SetProperty(ref _isPackageLoading, value);
    }

    public ICollectionView GroupedHosts { get; private set; }

    private string? _selectedGroupId;
    public string? SelectedGroupId
    {
        get => _selectedGroupId;
        set => SetProperty(ref _selectedGroupId, value);
    }

    private DeployConfig _config;
    public DeployConfig Config
    {
        get => _config;
        set => SetProperty(ref _config, value);
    }

    private bool _isAllPackagesSelected;
    public bool IsAllPackagesSelected
    {
        get => _isAllPackagesSelected;
        set
        {
            if (!SetProperty(ref _isAllPackagesSelected, value)) return;

            // 全选只作用于当前筛选后可见的包，避免把搜索过滤外、用户看不到的包也勾上
            _suppressPackageSelectionSync = true;
            try
            {
                foreach (var pkg in PackagesView.Cast<PackageModel>())
                    pkg.IsSelected = value;
            }
            finally
            {
                _suppressPackageSelectionSync = false;
            }

            UpdatePackageViewState();
        }
    }

    private bool _isAllSelected;
    public bool IsAllSelected
    {
        get => _isAllSelected;
        set
        {
            if (SetProperty(ref _isAllSelected, value))
            {
                foreach (var h in Hosts) h.IsSelected = value;
            }
        }
    }

    private PackageSourceType _currentSourceType = PackageSourceType.LocalFolder;
    public PackageSourceType CurrentSourceType
    {
        get => _currentSourceType;
        set
        {
            if (!SetProperty(ref _currentSourceType, value)) return;

            // 切换数据源时刷新列表（远程未连接时只重置，不做无意义的重连）
            _ = RefreshForSourceChangeAsync();
        }
    }

    private HostTarget _selectedHost;
    public HostTarget SelectedHost
    {
        get => _selectedHost;
        set
        {
            if (SetProperty(ref _selectedHost, value))
            {
                SelectedGroupId = value?.GroupId;
            }
        }
    }

    private string _logContent;
    public string LogContent { get => _logContent; set => SetProperty(ref _logContent, value); }

    private bool _isSFtpConnected;
    public bool IsSFtpConnected
    {
        get => _isSFtpConnected;
        set => SetProperty(ref _isSFtpConnected, value);
    }

    private string _statusText = "未连接";
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    private bool _isPasswordVisible = false;
    public bool IsPasswordVisible
    {
        get => _isPasswordVisible;
        set => SetProperty(ref _isPasswordVisible, value);
    }

    private bool _isUpgrading;
    public bool IsUpgrading
    {
        get => _isUpgrading;
        set => SetProperty(ref _isUpgrading, value);
    }

    private double _ftpDownloadProgress;
    public double FtpDownloadProgress { get => _ftpDownloadProgress; set => SetProperty(ref _ftpDownloadProgress, value); }

    #endregion

    #region 命令

    public DelegateCommand<string> SelectGroupCommand { get; }
    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand CleanupCommand { get; }

    /// <summary>回滚到最近一次安装前快照（2026-11-20）。</summary>
    public DelegateCommand RollbackCommand { get; }
    public DelegateCommand SelectAllPackagesCommand { get; }
    public DelegateCommand UnselectAllPackagesCommand { get; }
    public DelegateCommand ClearPackageSearchCommand { get; }
    public DelegateCommand SelectRemotePathCommand { get; }
    public DelegateCommand<HostTarget> OpenTerminalCommand { get; }
    public DelegateCommand SelectLocalPathCommand { get; }
    public DelegateCommand TogglePasswordCommand { get; }
    public DelegateCommand TestConnCommand { get; }
    public DelegateCommand SaveHostCommand { get; }
    public DelegateCommand CleanCommand { get; }
    public DelegateCommand UploadToSelectedHostsCommand { get; }
    public DelegateCommand UploadToAllVisibleHostsCommand { get; }
    public DelegateCommand UploadTestCommand { get; }
    public DelegateCommand UploadStabilityCommand { get; }
    public DelegateCommand UploadPublishCommand { get; }
    public DelegateCommand UploadCollectCommand { get; }
    public DelegateCommand UploadPlatformCommand { get; }
    public DelegateCommand ForceResetCommand { get; }
    public DelegateCommand RefreshFtpCommand { get; }
    public DelegateCommand AddHostCommand { get; }
    public DelegateCommand<HostTarget> DeleteHostCommand { get; }

    /// <summary>★ 2026-11-17：行内「编辑」——复用添加主机的配置弹窗（用户名/密码/私钥等都能改）。</summary>
    public DelegateCommand<HostTarget> EditHostCommand { get; }

    /// <summary>★ 2026-11-17：行内「加入监控 / 已在监控」一键开关（等价于弹窗里那个勾选框）。</summary>
    public DelegateCommand<HostTarget> ToggleMonitorCommand { get; }
    public DelegateCommand StartUpgradeCommand { get; }
    public DelegateCommand<HostTarget> ShowLogCommand { get; }

    #endregion

    #region ctor

    public DeployViewModel(IHostDeploy deployService, IFtpService ftpService,
        IStorageService storageService, IDialogService dialogService)
    {
        _deployService = deployService;

        _ftpService = ftpService;

        _storageService = storageService;

        _dialogService = dialogService;

        // 包列表默认视图 + 文件名过滤（搜索框只影响显示，不影响真实勾选）
        PackagesView = CollectionViewSource.GetDefaultView(Packages);
        PackagesView.Filter = FilterPackage;

        Hosts.CollectionChanged += (s, e) => _storageService.SaveAppConfig("主机");

        SelectRemotePathCommand = new DelegateCommand(OnSelectRemotePath, CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        TestConnCommand = new DelegateCommand(OnTestConnection, CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        RefreshFtpCommand = new DelegateCommand(() => _ = ReloadPackageListAsync(), CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        SelectLocalPathCommand = new DelegateCommand(OnSelectLocalPath, CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        AddHostCommand = new DelegateCommand(OnAddHost);

        DeleteHostCommand = new DelegateCommand<HostTarget>(OnDeleteHost);
        EditHostCommand = new DelegateCommand<HostTarget>(OnEditHost);
        ToggleMonitorCommand = new DelegateCommand<HostTarget>(OnToggleMonitor);

        SaveHostCommand = new DelegateCommand(OnSaveHost);

        SelectGroupCommand = new DelegateCommand<string>(id =>
        {
            SelectedGroupId = id; // 这会触发 MultiBinding 重新计算，从而高亮边框
        });

        RefreshCommand = new DelegateCommand(() => _ = RefreshAllAsync(), CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        CleanupCommand = new DelegateCommand(() => _ = CleanupInstallPackagesAsync(), CanRunAction)
            .ObservesProperty(() => IsUpgrading);
        RollbackCommand = new DelegateCommand(() => _ = RollbackAsync(), CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        CleanCommand = new DelegateCommand(CleanCache, CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        TogglePasswordCommand = new DelegateCommand(() =>
        {
            IsPasswordVisible = !IsPasswordVisible;
        });

        SelectAllPackagesCommand = new DelegateCommand(() => IsAllPackagesSelected = true);

        UnselectAllPackagesCommand = new DelegateCommand(() => IsAllPackagesSelected = false);

        ClearPackageSearchCommand = new DelegateCommand(() => PackageSearchText = string.Empty);

        UploadToSelectedHostsCommand = new DelegateCommand(
                () => _ = StartDeployAsync(
                    Hosts.Where(h => h.IsSelected).ToList(),
                    Packages.Where(p => p.IsSelected).ToList(),
                    "选中主机"),
                CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        UploadToAllVisibleHostsCommand = new DelegateCommand(
                () => _ = StartDeployAsync(
                    Hosts.ToList(),
                    Packages.Where(p => p.IsSelected).ToList(),
                    "所有主机"),
                CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        UploadPublishCommand = new DelegateCommand(
                () => _ = ExecuteByTypeUploadAsync(HostType.Publish), CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        UploadCollectCommand = new DelegateCommand(
                () => _ = ExecuteByTypeUploadAsync(HostType.Collect), CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        UploadPlatformCommand = new DelegateCommand(
                () => _ = ExecuteByTypeUploadAsync(HostType.Platform), CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        UploadTestCommand = new DelegateCommand(
                () => _ = ExecuteByTagUploadAsync(HostTag.Test), CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        UploadStabilityCommand = new DelegateCommand(
                () => _ = ExecuteByTagUploadAsync(HostTag.Stability), CanRunAction)
            .ObservesProperty(() => IsUpgrading);

        StartUpgradeCommand = new DelegateCommand(OnStartUpgrade, CanStartUpgrade)
            .ObservesProperty(() => Hosts.Count)
            .ObservesProperty(() => IsUpgrading);

        ShowLogCommand = new DelegateCommand<HostTarget>(OnShowLog);

        OpenTerminalCommand = new DelegateCommand<HostTarget>(OnOpenTerminal);

        ForceResetCommand = new DelegateCommand(StopRunningTask);

        OnLoadConfig();
    }

    private bool CanRunAction() => !IsUpgrading;

    #endregion

    #region 命令实现

    private async Task RefreshAllAsync()
    {
        OnLoadConfig();
        await ReloadPackageListAsync();
    }

    private async Task RefreshForSourceChangeAsync()
    {
        if (CurrentSourceType == PackageSourceType.RemoteSftp && !IsSFtpConnected)
        {
            ResetPackageSelectionState();
            _loadedSourceType = null;
            LogService.Instance.AddLog("System", "已切换到 FTP 数据源，请先点击“连接”。", "warning");
            return;
        }

        await ReloadPackageListAsync();
    }

    // 按钮点击事件处理函数
    private async Task CleanupInstallPackagesAsync()
    {
        if (IsUpgrading)
        {
            LogService.Instance.AddLog("System", "部署进行中，暂不能执行清理。", "warning");
            return;
        }

        // 1. 获取选中的主机列表
        var selectedHosts = Hosts.Where(x => x.IsSelected).ToList();

        if (!selectedHosts.Any())
        {
            MessageBox.Show("请先选择要清理的主机");
            return;
        }

        // 2. 确认弹窗
        var result = MessageBox.Show(
            "确定要清理选中主机的安装包吗？",
            "清理确认",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.No) return;

        IsUpgrading = true;
        var batchCts = new CancellationTokenSource();
        _batchCts = batchCts;
        var createdTokens = RegisterHostTokens(selectedHosts);

        try
        {
            // 3. 并行执行清理（每台主机可独立取消）
            var tasks = new List<Task>(selectedHosts.Count);
            foreach (var host in selectedHosts)
            {
                CancellationTokenSource? hostCts;
                lock (_hostCtsLock) { _hostCts.TryGetValue(host, out hostCts); }

                var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    batchCts.Token, hostCts?.Token ?? CancellationToken.None);
                tasks.Add(CleanupOneAsync(host, linked));
            }

            await Task.WhenAll(tasks);
            MessageBox.Show("清理操作已全部下发并完成");
        }
        catch (OperationCanceledException)
        {
            LogService.Instance.AddLog("System", "清理任务已取消。", "warning");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("System", $"清理任务异常: {ex.Message}", "error");
        }
        finally
        {
            UnregisterHostTokens(selectedHosts, createdTokens);
            _batchCts = null;
            batchCts.Dispose();
            IsUpgrading = false;
        }
    }

    private async Task CleanupOneAsync(HostTarget host, CancellationTokenSource linked)
    {
        using (linked)
        {
            try
            {
                await _deployService.ManualCleanupTaskAsync(host, linked.Token);
            }
            catch (OperationCanceledException)
            {
                host.Status = "已取消";
                host.DetailedLog += "\n[系统] 清理任务已取消。\n";
            }
            catch (Exception ex)
            {
                host.DetailedLog += $"[异常] {ex.Message}\n";
                host.Status = "清理异常";
            }
        }
    }

    /// <summary>
    /// 回滚到最近一次安装前快照（2026-11-20）。
    /// <para>流程由服务侧保证：停服务 → 回滚前再快照 → 解压覆盖 → 起服务 → 健康检查。</para>
    /// </summary>
    private async Task RollbackAsync()
    {
        if (IsUpgrading)
        {
            LogService.Instance.AddLog("System", "部署进行中，暂不能回滚。", "warning");
            return;
        }

        var selectedHosts = Hosts.Where(x => x.IsSelected).ToList();
        if (!selectedHosts.Any())
        {
            MessageBox.Show("请先选择要回滚的主机");
            return;
        }

        var confirm = MessageBox.Show(
            "将把选中主机回滚到【最近一次快照 ts-backup-*.tar.gz】，并重启已配置的服务。\n\n"
            + "回滚前会自动给当前目录再打一份快照，回滚错了还能回到回滚前。是否继续？",
            "回滚确认",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        IsUpgrading = true;
        var batchCts = new CancellationTokenSource();
        _batchCts = batchCts;
        var createdTokens = RegisterHostTokens(selectedHosts);

        try
        {
            var tasks = new List<Task>(selectedHosts.Count);
            foreach (var host in selectedHosts)
            {
                CancellationTokenSource? hostCts;
                lock (_hostCtsLock) { _hostCts.TryGetValue(host, out hostCts); }

                var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    batchCts.Token, hostCts?.Token ?? CancellationToken.None);
                tasks.Add(RollbackOneAsync(host, linked));
            }

            await Task.WhenAll(tasks);
            MessageBox.Show("回滚操作已全部下发（详情见各主机日志）");
        }
        catch (OperationCanceledException)
        {
            LogService.Instance.AddLog("System", "回滚任务已取消。", "warning");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("System", $"回滚任务异常: {ex.Message}", "error");
        }
        finally
        {
            UnregisterHostTokens(selectedHosts, createdTokens);
            _batchCts = null;
            batchCts.Dispose();
            IsUpgrading = false;
        }
    }

    private async Task RollbackOneAsync(HostTarget host, CancellationTokenSource linked)
    {
        using (linked)
        {
            try
            {
                await _deployService.RollbackAsync(host, null, linked.Token);
            }
            catch (OperationCanceledException)
            {
                host.Status = "已取消";
                host.DetailedLog += "\n[系统] 回滚任务已取消。\n";
            }
            catch (Exception ex)
            {
                host.DetailedLog += $"[异常] {ex.Message}\n";
                host.Status = "回滚异常";
            }
        }
    }

    private void StopRunningTask()
    {
        // 1. 筛选出：用户选中的 且 正在处理中 的主机
        var selectedRunningHosts = Hosts.Where(h => h.IsSelected && h.IsProcessing).ToList();

        if (!selectedRunningHosts.Any())
        {
            LogService.Instance.AddLog("System", "未发现选中的运行中主机", "info");
            return;
        }

        foreach (var h in selectedRunningHosts)
        {
            // 2. 先改 UI 状态，提示正在退出（真正停止由取消令牌触发 SSH 断开）
            h.Status = "正在取消...";

            CancellationTokenSource? cts;
            lock (_hostCtsLock) { _hostCts.TryGetValue(h, out cts); }

            if (cts != null)
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { /* 任务刚好结束，忽略 */ }
            }
        }

        // 3. 如果当前批次的所有主机都被要求停止，共享的下载流程也一并取消
        CancellationTokenSource? batchCts;
        lock (_hostCtsLock)
        {
            bool allSelected = _hostCts.Count > 0 && _hostCts.Keys.All(h => h.IsSelected);
            batchCts = allSelected ? _batchCts : null;
        }

        if (batchCts != null)
        {
            try { batchCts.Cancel(); }
            catch (ObjectDisposedException) { /* 批次刚好结束，忽略 */ }
        }

        // 4. IsUpgrading 由批次 finally 统一复位，避免 UI 先恢复可点击而 SSH 仍在收尾
        LogService.Instance.AddLog("System", $"已请求停止 {selectedRunningHosts.Count} 台选中的主机", "warning");
    }

    private void OnOpenTerminal(HostTarget host)
    {
        if (host == null) return;

        // 终端参数会直接进入命令行，IP/用户名必须限制字符集，避免参数注入
        if (!SafeSshTokenPattern.IsMatch(host.Ip ?? string.Empty)
            || !SafeSshTokenPattern.IsMatch(host.User ?? string.Empty))
        {
            LogService.Instance.AddLog("Terminal", "主机 IP 或用户名包含非法字符，已拒绝打开终端。", "error");
            return;
        }

        try
        {
            string installPath = RemotePathHelper.Normalize(_storageService.ConfigModel.DeployConfig.InstallPath);
            string quotedPath = RemotePathHelper.ShellQuote(installPath);

            Process.Start(new ProcessStartInfo
            {
                FileName = "wt.exe",
                Arguments = $"ssh -t {host.User}@{host.Ip} \"cd {quotedPath} && ls -al && bash\"",
                UseShellExecute = true
            });

            LogService.Instance.AddLog("Terminal", $"正在打开 SSH 终端: {host.Ip}", "info");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Terminal", $"打开终端失败: {ex.Message}", "error");
        }
    }

    private void OnShowLog(HostTarget host)
    {
        if (host == null) return;

        // 1. 创建 TextBox 实例
        var logTextBox = new TextBox
        {
            Text = host.DetailedLog,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.Transparent,
            Foreground = Brushes.LightGray,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10),
            FontFamily = new FontFamily("Consolas")
        };

        // 2. 订阅文本改变事件，实现自动滚动
        logTextBox.TextChanged += (s, e) =>
        {
            if (s is TextBox tb)
            {
                tb.ScrollToEnd();
            }
        };

        // 3. 创建窗口
        var logWindow = new Window
        {
            Title = $"日志详情 - {host.Ip} ({host.DeviceName})",
            Width = 800,
            Height = 500,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E1E1E")),
            Content = logTextBox
        };

        // 4. 绑定日志内容
        BindingOperations.SetBinding(logTextBox, TextBox.TextProperty, new Binding("DetailedLog")
        {
            Source = host,
            Mode = BindingMode.OneWay
        });

        logWindow.Show();
    }

    private bool CanStartUpgrade()
    {
        // 只有主机列表不为空，且当前不在升级中，才允许点击
        return Hosts.Any() && !IsUpgrading;
    }

    private void OnSelectRemotePath()
    {
        // 1. 先连接，如果配置不对没法选
        if (!IsSFtpConnected)
        {
            LogService.Instance.AddLog("System", "请先配置并连接仓库服务器", "warning");
            return;
        }

        // 2. 把当前仓库路径传给弹窗：打开即定位到当前目录，也支持直接粘贴路径跳转
        var parameters = new DialogParameters
        {
            { "InitialPath", Config.RemotePath }
        };

        _dialogService.ShowDialog("FtpPathView", parameters, r =>
        {
            if (r.Result != ButtonResult.OK) return;

            string? selected = r.Parameters.GetValue<string>("SelectedPath");

            try
            {
                Config.RemotePath = RemotePathHelper.Normalize(selected);
                _storageService.ConfigModel.DeployConfig = Config;
                _storageService.SaveAppConfig();

                LogService.Instance.AddLog("System", $"仓库目录已更新: {Config.RemotePath}", "success");
                _ = ReloadPackageListAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"仓库路径无效：{ex.Message}", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                LogService.Instance.AddLog("System", $"仓库路径无效: {ex.Message}", "error");
            }
        });
    }

    private void OnSelectLocalPath()
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择升级包目录"
            };

            string currentPath = Config.LocalPath;

            if (!string.IsNullOrWhiteSpace(currentPath) && Directory.Exists(currentPath))
            {
                dialog.InitialDirectory = currentPath;
            }
            else
            {
                dialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            }

            if (dialog.ShowDialog() == true)
            {
                Config.LocalPath = dialog.FolderName;
                _storageService.SaveAppConfig();
                _ = ReloadPackageListAsync();
                LogService.Instance.AddLog("System", $"已切换本地目录: {Config.LocalPath}", "success");
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Error", $"打开文件夹对话框失败: {ex.Message}", "error");
        }
    }

    public void UpdateGroupName(string oldId, string newId)
    {
        var itemsInGroup = Hosts.Where(h => h.GroupId == oldId).ToList();
        foreach (var item in itemsInGroup)
        {
            item.GroupId = newId;
        }

        GroupedHosts.Refresh();
    }

    private void OnSaveHost()
    {
        _storageService.SaveAppConfig();
    }

    private void CleanCache()
    {
        if (IsUpgrading)
        {
            LogService.Instance.AddLog("System", "部署进行中，暂不清理下载缓存。", "warning");
            return;
        }

        try
        {
            // 逐个删除而不是整目录删除：被占用的文件跳过，避免一个文件失败导致整个清理失败
            if (Directory.Exists(_localDownloadDir))
            {
                foreach (string file in Directory.GetFiles(_localDownloadDir))
                {
                    try { File.Delete(file); }
                    catch (IOException) { /* 被占用，跳过 */ }
                    catch (UnauthorizedAccessException) { /* 无权限，跳过 */ }
                }
            }

            Directory.CreateDirectory(_localDownloadDir);
            LogService.Instance.AddLog("System", "下载缓存已清理。", "success");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("System", $"清理下载缓存失败: {ex.Message}", "error");
        }
    }

    private void OnLoadConfig()
    {
        if (!Directory.Exists(_localDownloadDir))
            Directory.CreateDirectory(_localDownloadDir);

        Config = _storageService.ConfigModel.DeployConfig;

        // 2. 初始化视图
        GroupedHosts = CollectionViewSource.GetDefaultView(Hosts);

        // 3. 清除旧的分组并添加新的
        GroupedHosts.GroupDescriptions.Clear();
        GroupedHosts.GroupDescriptions.Add(new PropertyGroupDescription("GroupId"));
    }

    private bool _isTestingConnection;

    private async void OnTestConnection()
    {
        if (_isTestingConnection) return;

        _isTestingConnection = true;
        StatusText = "正在连接...";

        try
        {
            _storageService.ConfigModel.DeployConfig = Config;

            _storageService.SaveAppConfig();

            IsSFtpConnected = await _ftpService.TestConnectionAsync();

            if (IsSFtpConnected)
            {
                StatusText = "在线";
                await ReloadPackageListAsync();
            }
            else
            {
                StatusText = "离线";
                ResetPackageSelectionState();
                _loadedSourceType = null;
            }
        }
        finally
        {
            _isTestingConnection = false;
        }
    }

    #region 部署流程

    /// <summary>按标签上传（测试 / 稳定性）。</summary>
    private async Task ExecuteByTagUploadAsync(HostTag hostTag)
    {
        var targetHosts = Hosts.Where(h => h.Tag == hostTag).ToList();
        if (!targetHosts.Any())
        {
            LogService.Instance.AddLog("Deploy", $"未发现标签为 {hostTag} 的目标主机", "warning");
            return;
        }

        await StartDeployAsync(
            targetHosts,
            Packages.Where(p => p.IsSelected).ToList(),
            $"标签 {hostTag}");
    }

    /// <summary>按主机类型上传（发布 / 采集 / 平台）。</summary>
    private async Task ExecuteByTypeUploadAsync(HostType targetType)
    {
        var targetHosts = Hosts.Where(h => h.Type == targetType).ToList();
        if (!targetHosts.Any())
        {
            LogService.Instance.AddLog("Deploy", $"未发现类型为 {targetType} 的目标主机", "warning");
            return;
        }

        await StartDeployAsync(
            targetHosts,
            Packages.Where(p => p.IsSelected).ToList(),
            $"类型 {targetType}");
    }

    /// <summary>
    /// 统一的批量部署入口：只在这里准备文件、创建取消令牌和复位状态。
    /// 之前三套重复实现（StartProcess / ExecuteByTagUpload / ExecuteByTypeUpload）行为不一致，
    /// 其中一个在“仅执行”模式下仍会去下载文件。
    /// </summary>
    private async Task StartDeployAsync(
        IReadOnlyList<HostTarget> targetHosts,
        IReadOnlyList<PackageModel> selectedPackages,
        string reason)
    {
        if (IsUpgrading)
        {
            LogService.Instance.AddLog("Deploy", "已有任务正在执行，请等待完成或点击“重置”。", "warning");
            return;
        }

        if (targetHosts.Count == 0)
        {
            LogService.Instance.AddLog("Deploy", "没有可部署的目标主机。", "warning");
            return;
        }

        if (selectedPackages.Count == 0)
        {
            LogService.Instance.AddLog("Deploy", "未勾选任何安装包。", "warning");
            return;
        }

        // 递归展示后，不同版本目录下可能存在同名包。上传到同一个安装目录时会互相覆盖，
        // 这里先拦截，避免“看起来选了 A 版本，实际装上了 B 版本”。
        var duplicateNames = selectedPackages
            .GroupBy(p => p.FileName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        if (duplicateNames.Count > 0)
        {
            string message =
                "选中的安装包存在同名文件：\n" +
                string.Join("\n", duplicateNames.Select(n => $"  · {n}")) +
                "\n\n不同版本目录下的同名包上传后会互相覆盖，请只勾选同一个版本的包。";

            MessageBox.Show(message, "存在同名安装包", MessageBoxButton.OK, MessageBoxImage.Warning);
            LogService.Instance.AddLog("Deploy", "已阻止部署：选中的安装包存在同名文件。", "warning");
            return;
        }

        var cfg = _storageService.ConfigModel.DeployConfig;

        IsUpgrading = true;
        FtpDownloadProgress = 0;

        var batchCts = new CancellationTokenSource();
        _batchCts = batchCts;
        var createdTokens = RegisterHostTokens(targetHosts);

        try
        {
            List<string> readyPaths;

            if (cfg.ExecuteMode == DeployMode.ExecuteOnly)
            {
                // 仅执行模式：根本不碰本地文件，只把脚本名交给 Service 做远端判断
                readyPaths = selectedPackages
                    .Select(p => string.IsNullOrWhiteSpace(p.FullPath) ? p.FileName : p.FullPath)
                    .ToList();

                LogService.Instance.AddLog("Deploy", "仅执行模式：跳过上传，直接执行远端脚本。", "info");
            }
            else
            {
                LogService.Instance.AddLog("Deploy", $"正在准备安装包（{selectedPackages.Count} 个）...", "info");

                readyPaths = new List<string>(selectedPackages.Count);
                foreach (var pkg in selectedPackages)
                {
                    batchCts.Token.ThrowIfCancellationRequested();
                    readyPaths.Add(await EnsureFileDownloadedAsync(pkg, batchCts.Token));
                }
            }

            LogService.Instance.AddLog(
                "Deploy",
                $"[{reason}] 模式: {cfg.ExecuteMode}, 目标: {targetHosts.Count} 台主机, 文件: {readyPaths.Count} 个",
                "info");

            await RunDeployForHostsAsync(targetHosts, readyPaths, batchCts.Token);
        }
        catch (OperationCanceledException)
        {
            LogService.Instance.AddLog("Deploy", "任务已被取消。", "warning");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Deploy", $"批量部署失败: {ex.Message}", "error");
        }
        finally
        {
            UnregisterHostTokens(targetHosts, createdTokens);
            _batchCts = null;
            batchCts.Dispose();
            IsUpgrading = false;
            FtpDownloadProgress = 0;
        }
    }

    private async Task RunDeployForHostsAsync(
        IReadOnlyList<HostTarget> targetHosts,
        IReadOnlyList<string> files,
        CancellationToken batchToken)
    {
        var tasks = new List<Task>(targetHosts.Count);

        foreach (var host in targetHosts)
        {
            CancellationTokenSource? hostCts;
            lock (_hostCtsLock) { _hostCts.TryGetValue(host, out hostCts); }

            var linked = CancellationTokenSource.CreateLinkedTokenSource(
                batchToken, hostCts?.Token ?? CancellationToken.None);

            tasks.Add(DeployOneAsync(host, files, linked));
        }

        await Task.WhenAll(tasks);
    }

    private async Task DeployOneAsync(
        HostTarget host,
        IReadOnlyList<string> files,
        CancellationTokenSource linked)
    {
        using (linked)
        {
            try
            {
                await _deployService.ExecuteDeployAsync(host, files, linked.Token);
            }
            catch (OperationCanceledException)
            {
                host.Status = "已取消";
                host.DetailedLog += "\n[系统] 部署任务已取消。\n";
            }
            catch (Exception ex)
            {
                // Service 内部已记录，这里兜底防止单个主机异常影响 Task.WhenAll
                host.Status = "部署异常";
                host.DetailedLog += $"\n[异常] {ex.Message}\n";
                LogService.Instance.AddLog("Deploy", $"{host.Ip} 部署异常: {ex.Message}", "error");
            }
        }
    }

    /// <summary>确保安装包在本地可用：本地模式直接返回；远程模式走缓存 + 完整性校验。</summary>
    private async Task<string> EnsureFileDownloadedAsync(PackageModel pkg, CancellationToken cancellationToken)
    {
        // --- 本地模式：直接返回 ---
        if (CurrentSourceType == PackageSourceType.LocalFolder)
        {
            if (File.Exists(pkg.FullPath))
                return pkg.FullPath;

            throw new FileNotFoundException($"本地文件丢失: {pkg.FileName}");
        }

        // --- 远程 SFTP 模式：下载到本地缓存 ---
        if (string.IsNullOrWhiteSpace(pkg.FullPath))
            throw new InvalidOperationException($"远程安装包路径为空: {pkg.FileName}");

        Directory.CreateDirectory(_localDownloadDir);

        // 缓存名带远程路径哈希：不同版本目录下的同名包不会互相覆盖
        string localCachePath = Path.Combine(
            _localDownloadDir, RemotePathHelper.GetCacheFileName(pkg.FullPath));

        if (IsCacheValid(localCachePath, pkg.Size))
            return localCachePath;

        LogService.Instance.AddLog("SFTP", $"正在从仓库拉取: {pkg.DisplayName}", "info");

        // 信号量锁防止并发下载同一个文件
        await _downloadLock.WaitAsync(cancellationToken);
        try
        {
            // 拿到锁后再次确认，避免重复下载
            if (IsCacheValid(localCachePath, pkg.Size))
                return localCachePath;

            try
            {
                // Progress 在 UI 线程创建，回调会自动回到 UI 线程更新进度
                var progress = new Progress<double>(p => FtpDownloadProgress = p);

                await _ftpService.DownloadFileAsync(pkg.FullPath, localCachePath, progress, cancellationToken);

                if (!File.Exists(localCachePath))
                    throw new FileNotFoundException($"下载后本地文件不存在: {localCachePath}");

                long actualSize = new FileInfo(localCachePath).Length;
                if (pkg.Size > 0 && actualSize != pkg.Size)
                    throw new IOException(
                        $"下载校验失败: {pkg.DisplayName} 期望 {pkg.Size} 字节，实际 {actualSize} 字节");

                LogService.Instance.AddLog("SFTP", $"已缓存: {pkg.DisplayName} ({pkg.SizeDisplay})", "success");
            }
            catch
            {
                // 失败时删除半成品，避免下次被误认为有效缓存
                try { if (File.Exists(localCachePath)) File.Delete(localCachePath); }
                catch { /* ignore */ }
                throw;
            }
        }
        finally
        {
            _downloadLock.Release();
        }

        return localCachePath;
    }

    private static bool IsCacheValid(string path, long expectedSize)
        => File.Exists(path) && (expectedSize <= 0 || new FileInfo(path).Length == expectedSize);

    #endregion

    #region 主机操作

    private void OnDeleteHost(HostTarget target)
    {
        if (target == null) return;

        if (target.IsProcessing)
        {
            LogService.Instance.AddLog("Deploy", "该主机正在部署，无法删除。", "warning");
            return;
        }

        Hosts.Remove(target);
    }

    private void OnAddHost()
    {
        // 调用 Prism 对话框
        _dialogService.ShowDialog("HostView", null, r =>
        {
            if (r.Result == ButtonResult.OK)
            {
                var newHost = r.Parameters.GetValue<HostTarget>("NewHost");
                if (newHost == null) return;

                Hosts.Add(newHost);

                LogService.Instance.AddLog("Deploy", $"新增主机: {newHost.DeviceName} ({newHost.Ip})", "info");

                // ★ 2026-11-17：勾了"同时监控"就顺手把监控条目派生出来。
                //   同一台机器在两个页面各配一遍，是目前最容易漏的一步
                //   （配了部署没配监控、或配了监控 agent 却看不到 SSH 档案）。
                SyncMonitorEntry(newHost);
            }
        });
    }

    /// <summary>
    /// ★ 2026-11-17：行内编辑。**复用同一个 HostView 弹窗**（用户名 / 密码 / 私钥 / 监控开关都在里面），
    /// 改的是原对象（in-place）：进度、状态、绑定都不会丢。
    /// </summary>
    private void OnEditHost(HostTarget? target)
    {
        if (target == null) return;

        var parameters = new DialogParameters { { "EditHost", target } };
        _dialogService.ShowDialog("HostView", parameters, r =>
        {
            if (r.Result != ButtonResult.OK) return;

            var edited = r.Parameters.GetValue<HostTarget>("NewHost");
            if (edited == null) return;

            // 编辑时返回的就是原实例（HostViewModel 已就地改好）；这里只负责收尾：
            // ① 监控条目跟着改（端口/名称/启用位可能变了）② 落盘 ③ 日志
            SyncMonitorEntry(edited);

            // 就地修改不会触发 CollectionChanged，必须显式保存
            _storageService.SaveAppConfig("主机");

            LogService.Instance.AddLog("Deploy",
                $"已编辑主机: {edited.DeviceName} ({edited.Ip}) 用户={edited.User} 端口={edited.Port}", "success");
        });
    }

    /// <summary>行内开关：勾上/取消「加入监控」，与弹窗里的勾选框等价。</summary>
    private void OnToggleMonitor(HostTarget? target)
    {
        if (target == null) return;

        target.MonitorEnabled = !target.MonitorEnabled;
        SyncMonitorEntry(target);
        _storageService.SaveAppConfig("主机");

        LogService.Instance.AddLog("Deploy",
            target.MonitorEnabled
                ? $"已加入监控: {target.DeviceName} ({target.Ip}:{target.MonitorPort})"
                : $"已移出监控: {target.DeviceName} ({target.Ip})",
            "info");
    }

    /// <summary>勾了「同时监控」就把监控条目派生/更新出来；取消勾选就把已有条目停用。失败不拦主机保存。</summary>
    private void SyncMonitorEntry(HostTarget host)
    {
        var monitors = _storageService.ConfigModel.HostConfig;

        if (!host.MonitorEnabled)
        {
            // ★ 编辑时取消勾选：已有条目要真的停掉，否则"取消了还在采"
            var disabled = HostLinkService.FindMonitorEntry(host, monitors);
            if (disabled is not null && disabled.IsEnabled)
            {
                disabled.IsEnabled = false;
                _storageService.SaveAppConfig("主机监控");
                LogService.Instance.AddLog("Deploy", $"已停止监控: {disabled.DisplayName}", "info");
            }
            return;
        }

        try
        {
            var entry = HostLinkService.EnsureMonitorEntry(host, _storageService.ConfigModel.HostConfig);
            entry.IsEnabled = true;
            _storageService.SaveAppConfig("主机监控");

            LogService.Instance.AddLog("Deploy",
                $"已同步监控条目: {entry.DisplayName} → {entry.Endpoint}", "success");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Deploy", $"同步监控条目失败: {ex.Message}", "warning");
        }
    }

    #endregion

    #region 包列表

    private async Task ReloadPackageListAsync()
    {
        if (CurrentSourceType == PackageSourceType.RemoteSftp && !IsSFtpConnected)
        {
            LogService.Instance.AddLog("System", "尚未连接仓库服务器，请先点击“连接”。", "warning");
            return;
        }

        // 取消上一次仍在进行的加载，避免快速切换时多个 SFTP 扫描并发
        try { _packageLoadCts?.Cancel(); }
        catch (ObjectDisposedException) { /* ignore */ }

        var cts = new CancellationTokenSource();
        _packageLoadCts = cts;

        int version = ++_packageLoadVersion;
        IsPackageLoading = true;
        PackageLoadError = string.Empty;

        // 只有切换数据源时才立刻清空；同一数据源刷新时保留旧列表，
        // 这样扫描被取消/耗时较长时用户仍能看到上一次的包，而不是“一片空白”。
        bool sourceChanged = _loadedSourceType != CurrentSourceType;

        try
        {
            if (sourceChanged)
                ResetPackageSelectionState();

            if (CurrentSourceType == PackageSourceType.RemoteSftp)
            {
                var files = await _ftpService.GetPackageListAsync(cts.Token);

                // 快速切换数据源时，丢弃旧请求的结果
                if (version != _packageLoadVersion) return;

                ResetPackageSelectionState();
                foreach (var file in files)
                    AddPackage(file);

                _loadedSourceType = CurrentSourceType;

                ApplyPackageFilter();

                LogService.Instance.AddLog(
                    "SFTP",
                    $"已加载 {files.Count} 个安装包（仓库: {Config.RemotePath}）",
                    files.Count > 0 ? "success" : "warning");
            }
            else
            {
                string localPath = _storageService.ConfigModel.DeployConfig.LocalPath;

                if (string.IsNullOrWhiteSpace(localPath) || !Directory.Exists(localPath))
                {
                    LogService.Instance.AddLog("System", "本地目录不存在或未配置", "warning");
                    return;
                }

                var localPackages = new List<PackageModel>();

                foreach (var file in new DirectoryInfo(localPath)
                             .GetFiles()
                             .Where(f => !f.Attributes.HasFlag(FileAttributes.Hidden))
                             .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    cts.Token.ThrowIfCancellationRequested();

                    localPackages.Add(new PackageModel
                    {
                        FileName = file.Name,
                        FullPath = file.FullName,
                        Size = file.Length,
                        Modified = file.LastWriteTimeUtc,
                        IsLocal = true
                    });
                }

                ResetPackageSelectionState();
                foreach (var pkg in localPackages)
                    AddPackage(pkg);

                _loadedSourceType = CurrentSourceType;
                ApplyPackageFilter();

                LogService.Instance.AddLog("System", $"已加载本地安装包 {localPackages.Count} 个（{localPath}）", "success");
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消（重复刷新 / 切换数据源 / 关闭页面），保留已有列表
            if (version == _packageLoadVersion)
            {
                LogService.Instance.AddLog(
                    "Deploy",
                    Packages.Count > 0
                        ? "目录扫描已取消，保留原有安装包列表。"
                        : "目录扫描已取消，尚未加载到安装包，请重试或检查仓库路径。",
                    "warning");
            }
        }
        catch (Exception ex)
        {
            PackageLoadError = ex.Message;
            LogService.Instance.AddLog("Deploy", $"加载安装包列表失败: {ex.Message}", "error");
        }
        finally
        {
            if (_packageLoadCts == cts)
            {
                _packageLoadCts = null;
                IsPackageLoading = false;
            }

            cts.Dispose();
        }
    }

    private void ResetPackageSelectionState()
    {
        _suppressPackageSelectionSync = true;
        try
        {
            foreach (var pkg in Packages)
                pkg.PropertyChanged -= OnPackagePropertyChanged;

            Packages.Clear();
        }
        finally
        {
            _suppressPackageSelectionSync = false;
        }

        UpdatePackageViewState();
    }

    private void AddPackage(PackageModel pkg)
    {
        pkg.PropertyChanged += OnPackagePropertyChanged;
        Packages.Add(pkg);
    }

    private void OnPackagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PackageModel.IsSelected)) return;
        if (_suppressPackageSelectionSync) return;

        // 计数直接重算：之前用 ++/-- 在刷新列表后会把数字累加错
        UpdatePackageViewState();
    }

    private void ApplyPackageFilter()
    {
        PackagesView.Refresh();
        UpdatePackageViewState();
    }

    /// <summary>搜索框只匹配包文件名（不区分大小写）。</summary>
    private bool FilterPackage(object item)
    {
        if (item is not PackageModel pkg) return false;

        string keyword = PackageSearchText.Trim();
        return keyword.Length == 0
            || pkg.FileName.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 重算“当前选中数量 / 显示数量 / 全选状态”。
    /// 选中数量统计全部包（部署时读取的也是全部勾选项），全选状态只针对当前可见项。
    /// </summary>
    private void UpdatePackageViewState()
    {
        int visible = 0;
        int selectedVisible = 0;

        foreach (object item in PackagesView)
        {
            if (item is not PackageModel pkg) continue;
            visible++;
            if (pkg.IsSelected) selectedVisible++;
        }

        VisiblePackageCount = visible;
        PackageCount = Packages.Count(p => p.IsSelected);

        bool actualAll = visible > 0 && selectedVisible == visible;
        if (_isAllPackagesSelected != actualAll)
        {
            _isAllPackagesSelected = actualAll;
            RaisePropertyChanged(nameof(IsAllPackagesSelected));
        }

        RaisePropertyChanged(nameof(PackageListSummary));
    }

    #endregion

    #region 取消令牌

    private List<CancellationTokenSource> RegisterHostTokens(IReadOnlyList<HostTarget> hosts)
    {
        var created = new List<CancellationTokenSource>(hosts.Count);

        lock (_hostCtsLock)
        {
            foreach (var host in hosts)
            {
                var cts = new CancellationTokenSource();
                _hostCts[host] = cts;
                created.Add(cts);
            }
        }

        return created;
    }

    private void UnregisterHostTokens(IReadOnlyList<HostTarget> hosts, List<CancellationTokenSource> created)
    {
        lock (_hostCtsLock)
        {
            foreach (var host in hosts)
            {
                if (_hostCts.TryGetValue(host, out var current) && created.Contains(current))
                    _hostCts.Remove(host);
            }
        }

        foreach (var cts in created)
        {
            try { cts.Dispose(); }
            catch { /* 任务可能仍在收尾，忽略 */ }
        }
    }

    #endregion

    private async void OnStartUpgrade()
    {
        if (IsUpgrading) return;

        // 获取当前模式
        var mode = _storageService.ConfigModel.DeployConfig.ExecuteMode;

        // 1. 获取选中的包
        var selectedPackages = Packages.Where(p => p.IsSelected).ToList();

        // 情况 A：自动模式或仅上传模式 -> 必须选择安装包
        if (mode != DeployMode.ExecuteOnly)
        {
            if (!selectedPackages.Any())
            {
                MessageBox.Show("当前模式需要上传文件，请先在左侧列表中勾选安装包。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        // 情况 B：仅运行模式 -> 如果没选包，询问是否执行远程默认脚本
        else if (!selectedPackages.Any())
        {
            var result = MessageBox.Show(
                "提示：将在目标主机上执行脚本 (install.sh or 业务脚本)",
                "执行模式确认",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.No) return;

            // 手动创建默认脚本名的“虚拟列表”，供 Service 的 FilterFilesByHostType 使用
            selectedPackages.Add(new PackageModel { FileName = "install.sh", FullPath = "install.sh" });
            selectedPackages.Add(new PackageModel { FileName = "richisland_up.sh", FullPath = "richisland_up.sh" });
            selectedPackages.Add(new PackageModel { FileName = "richisland_dn.sh", FullPath = "richisland_dn.sh" });
        }

        // 2. 确定目标主机
        var targetHosts = Hosts.Where(h => h.IsSelected).ToList();
        if (!targetHosts.Any())
        {
            var result = MessageBox.Show("未勾选主机，是否对列表中【所有】主机进行操作？",
                                  "确认", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result == MessageBoxResult.No) return;
            targetHosts = Hosts.ToList();
        }

        if (!targetHosts.Any())
        {
            LogService.Instance.AddLog("Deploy", "主机列表为空，无法部署。", "warning");
            return;
        }

        LogService.Instance.AddLog("Deploy", $"开始执行任务 [模式: {mode}]", "info");

        await StartDeployAsync(targetHosts, selectedPackages, "开始部署");

        LogService.Instance.AddLog("Deploy", "任务处理流程结束", "success");
    }

    #endregion
}
