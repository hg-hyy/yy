// ============================================================
// ViewModels/ClamAvViewModel.cs
// ============================================================

using Core.Interfaces;
using Core.Models;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Tools.Services;


namespace SecurityModule.ViewModels;

public class ClamAvViewModel : BindableBase
{
    #region Fields

    private readonly IClamAvService _clamAvService;
    private CancellationTokenSource _scanCts;
    private DispatcherTimer _elapsedTimer;
    private DateTime _scanStartTime;

    // 连接
    private ClamAvConnectionConfig _connectionConfig;
    private bool _isConnected;
    private string _connectionStatus = "未连接";
    private string _version;

    // 扫描配置
    private string _scanPath;
    private bool _recursiveScan = true;
    private string _selectedScanMode = "完整扫描";

    // 扫描状态
    private bool _isScanning;
    private string _scanStatusText = "就绪";
    private int _scanProgress;
    private int _totalFiles;
    private int _scannedFiles;
    private int _infectedFiles;
    private int _errorFiles;
    private int _cleanFiles;
    private string _elapsedTime = "00:00:00";
    private string _currentFile;

    // 选中项
    private ClamAvScanResult _selectedResult;
    private ClamAvScanJob _selectedJob;
    private ClamAvDatabaseInfo _selectedDatabase;

    // 筛选
    private string _resultFilter = "全部";
    private string _searchText;

    #endregion

    #region Constructor

    public ClamAvViewModel() : this(new ClamAvService())
    {
    }

    public ClamAvViewModel(IClamAvService clamAvService)
    {
        _clamAvService = clamAvService ?? throw new ArgumentNullException(nameof(clamAvService));

        // 初始化配置
        ConnectionConfig = new ClamAvConnectionConfig();

        // 初始化集合
        ScanResults = new ObservableCollection<ClamAvScanResult>();
        ScanJobs = new ObservableCollection<ClamAvScanJob>();
        Databases = new ObservableCollection<ClamAvDatabaseInfo>();
        ScanModes = new ObservableCollection<string> { "快速扫描", "完整扫描", "自定义" };
        ResultFilters = new ObservableCollection<string> { "全部", "已感染", "正常", "错误" };

        // 初始化命令
        ConnectCommand = new DelegateCommand(async () => await ExecuteConnectAsync(), CanExecuteConnect)
            .ObservesProperty(() => IsConnected)
            .ObservesProperty(() => ConnectionConfig.Host);
        DisconnectCommand = new DelegateCommand(ExecuteDisconnect, () => IsConnected)
            .ObservesProperty(() => IsConnected);
        TestConnectionCommand = new DelegateCommand(async () => await ExecuteTestConnectionAsync());
        RefreshDatabaseCommand = new DelegateCommand(async () => await ExecuteRefreshDatabaseAsync(), () => IsConnected)
            .ObservesProperty(() => IsConnected);
        ReloadDatabaseCommand = new DelegateCommand(async () => await ExecuteReloadDatabaseAsync(), () => IsConnected)
            .ObservesProperty(() => IsConnected);

        BrowsePathCommand = new DelegateCommand(ExecuteBrowsePath);
        BrowseFileCommand = new DelegateCommand(ExecuteBrowseFile);
        StartScanCommand = new DelegateCommand(async () => await ExecuteStartScanAsync(), CanExecuteStartScan)
            .ObservesProperty(() => IsConnected)
            .ObservesProperty(() => IsScanning)
            .ObservesProperty(() => ScanPath);
        StopScanCommand = new DelegateCommand(ExecuteStopScan, () => IsScanning)
            .ObservesProperty(() => IsScanning);
        ClearResultsCommand = new DelegateCommand(ExecuteClearResults, () => !IsScanning && ScanResults.Count > 0)
            .ObservesProperty(() => IsScanning);

        ExportResultsCommand = new DelegateCommand(ExecuteExportResults, () => ScanResults.Count > 0);
        DeleteSelectedJobCommand = new DelegateCommand(ExecuteDeleteSelectedJob, () => SelectedJob != null)
            .ObservesProperty(() => SelectedJob);
        QuarantineFileCommand = new DelegateCommand(ExecuteQuarantineFile, () => SelectedResult?.IsInfected == true)
            .ObservesProperty(() => SelectedResult);
        DeleteInfectedFileCommand = new DelegateCommand(ExecuteDeleteInfectedFile, () => SelectedResult?.IsInfected == true)
            .ObservesProperty(() => SelectedResult);

        // 订阅服务事件
        _clamAvService.ScanProgressChanged += OnScanProgressChanged;
        _clamAvService.FileScanCompleted += OnFileScanCompleted;

        // 初始化计时器
        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _elapsedTimer.Tick += (s, e) =>
        {
            ElapsedTime = (DateTime.Now - _scanStartTime).ToString(@"hh\:mm\:ss");
        };
    }

    #endregion

    #region Properties - 连接

    public ClamAvConnectionConfig ConnectionConfig
    {
        get => _connectionConfig;
        set => SetProperty(ref _connectionConfig, value);
    }

    public bool IsConnected
    {
        get => _isConnected;
        set => SetProperty(ref _isConnected, value);
    }

    public string ConnectionStatus
    {
        get => _connectionStatus;
        set => SetProperty(ref _connectionStatus, value);
    }

    public string Version
    {
        get => _version;
        set => SetProperty(ref _version, value);
    }

    #endregion

    #region Properties - 扫描配置

    public string ScanPath
    {
        get => _scanPath;
        set => SetProperty(ref _scanPath, value);
    }

    public bool RecursiveScan
    {
        get => _recursiveScan;
        set => SetProperty(ref _recursiveScan, value);
    }

    public string SelectedScanMode
    {
        get => _selectedScanMode;
        set => SetProperty(ref _selectedScanMode, value);
    }

    public ObservableCollection<string> ScanModes { get; }

    #endregion

    #region Properties - 扫描状态

    public bool IsScanning
    {
        get => _isScanning;
        set => SetProperty(ref _isScanning, value);
    }

    public string ScanStatusText
    {
        get => _scanStatusText;
        set => SetProperty(ref _scanStatusText, value);
    }

    public int ScanProgress
    {
        get => _scanProgress;
        set => SetProperty(ref _scanProgress, value);
    }

    public int TotalFiles
    {
        get => _totalFiles;
        set => SetProperty(ref _totalFiles, value);
    }

    public int ScannedFiles
    {
        get => _scannedFiles;
        set => SetProperty(ref _scannedFiles, value);
    }

    public int InfectedFiles
    {
        get => _infectedFiles;
        set => SetProperty(ref _infectedFiles, value);
    }

    public int ErrorFiles
    {
        get => _errorFiles;
        set => SetProperty(ref _errorFiles, value);
    }

    public int CleanFiles
    {
        get => _cleanFiles;
        set => SetProperty(ref _cleanFiles, value);
    }

    public string ElapsedTime
    {
        get => _elapsedTime;
        set => SetProperty(ref _elapsedTime, value);
    }

    public string CurrentFile
    {
        get => _currentFile;
        set => SetProperty(ref _currentFile, value);
    }

    #endregion

    #region Properties - 集合

    public ObservableCollection<ClamAvScanResult> ScanResults { get; }
    public ObservableCollection<ClamAvScanJob> ScanJobs { get; }
    public ObservableCollection<ClamAvDatabaseInfo> Databases { get; }
    public ObservableCollection<string> ResultFilters { get; }

    #endregion

    #region Properties - 选中项与筛选

    public ClamAvScanResult SelectedResult
    {
        get => _selectedResult;
        set => SetProperty(ref _selectedResult, value);
    }

    public ClamAvScanJob SelectedJob
    {
        get => _selectedJob;
        set => SetProperty(ref _selectedJob, value);
    }

    public ClamAvDatabaseInfo SelectedDatabase
    {
        get => _selectedDatabase;
        set => SetProperty(ref _selectedDatabase, value);
    }

    public string ResultFilter
    {
        get => _resultFilter;
        set
        {
            if (SetProperty(ref _resultFilter, value))
                ApplyResultFilter();
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
                ApplyResultFilter();
        }
    }

    #endregion

    #region Commands

    public DelegateCommand ConnectCommand { get; }
    public DelegateCommand DisconnectCommand { get; }
    public DelegateCommand TestConnectionCommand { get; }
    public DelegateCommand RefreshDatabaseCommand { get; }
    public DelegateCommand ReloadDatabaseCommand { get; }
    public DelegateCommand BrowsePathCommand { get; }
    public DelegateCommand BrowseFileCommand { get; }
    public DelegateCommand StartScanCommand { get; }
    public DelegateCommand StopScanCommand { get; }
    public DelegateCommand ClearResultsCommand { get; }
    public DelegateCommand ExportResultsCommand { get; }
    public DelegateCommand DeleteSelectedJobCommand { get; }
    public DelegateCommand QuarantineFileCommand { get; }
    public DelegateCommand DeleteInfectedFileCommand { get; }

    #endregion

    #region Command Implementations - 连接

    private bool CanExecuteConnect() => !IsConnected && !string.IsNullOrWhiteSpace(ConnectionConfig?.Host);

    private async Task ExecuteConnectAsync()
    {
        try
        {
            ConnectionStatus = "正在连接...";
            var success = await _clamAvService.ConnectAsync(ConnectionConfig);

            if (success)
            {
                IsConnected = true;
                ConnectionStatus = "已连接";
                Version = await _clamAvService.GetVersionAsync();
                await ExecuteRefreshDatabaseAsync();
            }
            else
            {
                IsConnected = false;
                ConnectionStatus = "连接失败";
                MessageBox.Show(
                    $"无法连接到 ClamAV 守护进程 ({ConnectionConfig.Host}:{ConnectionConfig.Port})。\n请确认 clamd 服务已启动。",
                    "连接失败",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            IsConnected = false;
            ConnectionStatus = $"连接错误: {ex.Message}";
        }
    }

    private void ExecuteDisconnect()
    {
        _clamAvService.Disconnect();
        IsConnected = false;
        ConnectionStatus = "未连接";
        Version = null;
        Databases.Clear();
    }

    private async Task ExecuteTestConnectionAsync()
    {
        try
        {
            var tempService = new ClamAvService();
            var success = await tempService.ConnectAsync(ConnectionConfig);

            if (success)
            {
                var version = await tempService.GetVersionAsync();
                MessageBox.Show(
                    $"连接测试成功！\n\n版本: {version}",
                    "测试连接",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(
                    "连接测试失败，请检查地址和端口配置。",
                    "测试连接",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            tempService.Dispose();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"连接测试异常: {ex.Message}",
                "测试连接",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    #endregion

    #region Command Implementations - 数据库

    private async Task ExecuteRefreshDatabaseAsync()
    {
        try
        {
            var databases = await _clamAvService.GetDatabaseInfoAsync();
            Databases.Clear();
            foreach (var db in databases)
                Databases.Add(db);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"获取数据库信息失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ExecuteReloadDatabaseAsync()
    {
        try
        {
            var success = await _clamAvService.ReloadDatabaseAsync();
            if (success)
            {
                MessageBox.Show("病毒库重新加载成功。", "重载数据库", MessageBoxButton.OK, MessageBoxImage.Information);
                await ExecuteRefreshDatabaseAsync();
            }
            else
            {
                MessageBox.Show("病毒库重新加载失败。", "重载数据库", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"重载数据库异常: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    #endregion

    #region Command Implementations - 扫描

    private void ExecuteBrowsePath()
    {
        var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择要扫描的目录",
            ShowNewFolderButton = false
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            ScanPath = dialog.SelectedPath;
        }
    }

    private void ExecuteBrowseFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要扫描的文件",
            Filter = "所有文件 (*.*)|*.*",
            Multiselect = false
        };

        if (dialog.ShowDialog() == true)
        {
            ScanPath = dialog.FileName;
        }
    }

    private bool CanExecuteStartScan() => IsConnected && !IsScanning && !string.IsNullOrWhiteSpace(ScanPath);

    private async Task ExecuteStartScanAsync()
    {
        if (!File.Exists(ScanPath) && !Directory.Exists(ScanPath))
        {
            MessageBox.Show("指定的路径不存在，请重新选择。", "路径无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 重置状态
        IsScanning = true;
        ScanStatusText = "正在扫描...";
        ScanProgress = 0;
        TotalFiles = 0;
        ScannedFiles = 0;
        InfectedFiles = 0;
        ErrorFiles = 0;
        CleanFiles = 0;
        CurrentFile = string.Empty;
        ScanResults.Clear();

        _scanCts = new CancellationTokenSource();
        _scanStartTime = DateTime.Now;
        _elapsedTimer.Start();

        // 创建扫描任务记录
        var job = new ClamAvScanJob
        {
            Id = Guid.NewGuid().ToString("N").Substring(0, 8),
            Name = $"扫描_{DateTime.Now:yyyyMMdd_HHmmss}",
            TargetPath = ScanPath,
            Status = "进行中",
            StartTime = DateTime.Now,
            ScanMode = SelectedScanMode
        };
        ScanJobs.Insert(0, job);

        try
        {
            if (File.Exists(ScanPath))
            {
                // 单文件扫描
                TotalFiles = 1;
                var result = await _clamAvService.ScanFileAsync(ScanPath, _scanCts.Token);
                Application.Current.Dispatcher.Invoke(() => ScanResults.Add(result));
                ScannedFiles = 1;
                ScanProgress = 100;

                if (result.IsInfected) InfectedFiles = 1;
                else if (result.IsError) ErrorFiles = 1;
                else CleanFiles = 1;
            }
            else if (Directory.Exists(ScanPath))
            {
                // 目录扫描
                var searchOption = RecursiveScan ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                TotalFiles = Directory.GetFiles(ScanPath, "*.*", searchOption).Length;

                await _clamAvService.ScanDirectoryAsync(ScanPath, RecursiveScan, _scanCts.Token);
            }

            // 扫描完成
            job.Status = "已完成";
            job.EndTime = DateTime.Now;
            job.TotalFiles = TotalFiles;
            job.ScannedFiles = ScannedFiles;
            job.InfectedFiles = InfectedFiles;
            job.ErrorFiles = ErrorFiles;
            job.Progress = 100;

            ScanStatusText = InfectedFiles > 0 ? $"扫描完成 - 发现 {InfectedFiles} 个威胁" : "扫描完成 - 未发现威胁";
        }
        catch (OperationCanceledException)
        {
            job.Status = "已取消";
            job.EndTime = DateTime.Now;
            job.TotalFiles = TotalFiles;
            job.ScannedFiles = ScannedFiles;
            job.InfectedFiles = InfectedFiles;
            ScanStatusText = "扫描已取消";
        }
        catch (Exception ex)
        {
            job.Status = "错误";
            job.EndTime = DateTime.Now;
            ScanStatusText = $"扫描错误: {ex.Message}";
            MessageBox.Show($"扫描过程中发生错误:\n{ex.Message}", "扫描错误", MessageBoxButton.OK, MessageBoxImage.Error);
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
        _scanCts?.Cancel();
    }

    private void ExecuteClearResults()
    {
        ScanResults.Clear();
        ScanProgress = 0;
        TotalFiles = 0;
        ScannedFiles = 0;
        InfectedFiles = 0;
        ErrorFiles = 0;
        CleanFiles = 0;
        ElapsedTime = "00:00:00";
        CurrentFile = string.Empty;
        ScanStatusText = "就绪";
    }

    #endregion

    #region Command Implementations - 结果操作

    private void ExecuteExportResults()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出扫描结果",
            Filter = "CSV 文件 (*.csv)|*.csv|文本文件 (*.txt)|*.txt",
            DefaultExt = ".csv",
            FileName = $"ClamAV_扫描结果_{DateTime.Now:yyyyMMdd_HHmmss}"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            using (var writer = new StreamWriter(dialog.FileName, false, System.Text.Encoding.UTF8))
            {
                writer.WriteLine("文件名,文件路径,状态,病毒名称,文件大小(字节),扫描时间");

                foreach (var result in ScanResults)
                {
                    writer.WriteLine($"\"{result.FileName}\",\"{result.FilePath}\",\"{result.Status}\",\"{result.VirusName ?? ""}\",{result.FileSize},\"{result.ScanTime:yyyy-MM-dd HH:mm:ss}\"");
                }
            }

            MessageBox.Show($"扫描结果已导出到:\n{dialog.FileName}", "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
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

    private void ExecuteQuarantineFile()
    {
        if (SelectedResult == null || !SelectedResult.IsInfected) return;

        var quarantinePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AppScanClient", "Quarantine");

        try
        {
            Directory.CreateDirectory(quarantinePath);

            var sourceFile = SelectedResult.FilePath;
            if (!File.Exists(sourceFile))
            {
                MessageBox.Show("文件不存在或已被移除。", "隔离失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var destFile = Path.Combine(quarantinePath, $"{Guid.NewGuid():N}_{SelectedResult.FileName}.quarantine");
            File.Move(sourceFile, destFile);

            MessageBox.Show(
                $"文件已隔离到:\n{quarantinePath}",
                "隔离成功",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            SelectedResult.Status = "QUARANTINED";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"隔离文件失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExecuteDeleteInfectedFile()
    {
        if (SelectedResult == null || !SelectedResult.IsInfected) return;

        var result = MessageBox.Show(
            $"确定要永久删除感染文件吗？\n\n文件: {SelectedResult.FilePath}\n病毒: {SelectedResult.VirusName}\n\n此操作不可撤销！",
            "确认删除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        try
        {
            if (File.Exists(SelectedResult.FilePath))
            {
                File.Delete(SelectedResult.FilePath);
                MessageBox.Show("感染文件已删除。", "删除成功", MessageBoxButton.OK, MessageBoxImage.Information);
                SelectedResult.Status = "DELETED";
            }
            else
            {
                MessageBox.Show("文件不存在或已被移除。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除文件失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    #endregion

    #region Event Handlers

    private void OnScanProgressChanged(object sender, ClamAvProgressEventArgs e)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            ScannedFiles = e.ScannedFiles;
            TotalFiles = e.TotalFiles;
            InfectedFiles = e.InfectedFiles;
            ScanProgress = e.Progress;
            CurrentFile = e.CurrentFile;
            CleanFiles = ScannedFiles - InfectedFiles - ErrorFiles;
        });
    }

    private void OnFileScanCompleted(object sender, ClamAvScanResult result)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            ScanResults.Add(result);

            if (result.IsInfected) InfectedFiles++;
            else if (result.IsError) ErrorFiles++;
            else CleanFiles++;

            ScannedFiles = ScanResults.Count;
        });
    }

    #endregion

    #region Private Methods

    private void ApplyResultFilter()
    {
        // 筛选逻辑 - 实际项目中建议使用 CollectionViewSource
        // 这里仅作为示例标记
        RaisePropertyChanged(nameof(ScanResults));
    }

    #endregion
}