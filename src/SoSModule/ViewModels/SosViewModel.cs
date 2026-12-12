using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using Shared.Services;
using SoSModule.Services;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Xml.Linq;
using Tools.Services;
using MessageBox = System.Windows.MessageBox;

namespace SoSModule.ViewModels;

public class SosViewModel : BindableBase
{
    // 控制同时打开的 SOS 连接数（每命令一条连接；建议 5-8，太多服务器会拒绝连接）
    private readonly SemaphoreSlim _semaphore = new SemaphoreSlim(6);

    private string workDir = "D:\\SosWorkDir";

    /// <summary>工作区回退过时留一句话，第一次加载项目树后提示用户一次</summary>
    private string? _workDirFallbackNote;

    private List<string> _currentIgnoreList = new();

    private CancellationTokenSource? _searchCts;

    private string _lastUsedId = ""; // 记录上一次使用的标识

    private int _scannedFolderCount;

    private DateTime? _lastSyncTime;

    public string LastSyncDisplay => _lastSyncTime.HasValue
    ? $"上次同步: {_lastSyncTime.Value:yyyy/MM/dd HH:mm}"
    : "尚未同步";

    private bool _isScanningCache;

    private ICollectionView _fileListView;

    public ObservableCollection<SosProjectNode> ProjectTree { get; } = new();

    public ObservableCollection<SosFileItem> FileList { get; } = new();

    // 1. 增加可选的扩展名列表和当前选中项
    public ObservableCollection<string> ExtensionFilters { get; } = new()
    {
        "所有类型", ".docx","doc ",".xlsx",".xls",".pptx",".ppt", ".vsd",".jpg",".png",".pdf", ".txt", ".md", ".zip",".7z", ".py", ".json"
    };

    #region 属性绑定

    // 自动计算文件数量的属性
    public string FileCountStatus
    {
        get
        {
            if (IsSearchResultsMode)
                return $"找到 {FileList.Count} 个文件";

            return $"共 {FileList.Count} 个文件";
        }
    }

    public bool IsScanningCache
    {
        get => _isScanningCache;
        set { if (SetProperty(ref _isScanningCache, value)) RaisePropertyChanged(nameof(IsSearchingProgressVisible)); }
    }

    public string DisplayPath
    {
        get
        {
            if (SelectedFile != null)
            {
                // 优先获取文件对象存储的路径，如果没有则使用当前项目路径
                string folder = !string.IsNullOrEmpty(SelectedFile.ParentPath)
                                ? SelectedFile.ParentPath
                                : CurrentProject;

                // 规范化处理：去掉结尾的斜杠，统一加一个斜杠
                string baseDir = folder.TrimEnd('/');
                return $"{baseDir}/{SelectedFile.FileName}";
            }

            // 没有选中文件时，只显示当前目录
            return CurrentProject;
        }
    }

    private string _selectedExtension = "所有类型";
    public string SelectedExtension
    {
        get => _selectedExtension;
        set
        {
            if (SetProperty(ref _selectedExtension, value))
            {
                _fileListView?.Refresh(); // 触发过滤刷新
            }
        }
    }

    private SosProjectNode? _selectedProject;
    //public SosProjectNode? SelectedProject
    //{
    //    get => _selectedProject;
    //    set
    //    {
    //        // 只有当值真的改变且不为空时才触发加载
    //        if (SetProperty(ref _selectedProject, value) && value != null)
    //        {
    //            IsSearchResultsMode = false;
    //            if (value.Name != "加载中...")
    //            {
    //                CurrentProject = value.FullPath;
    //                // 注意：这里建议直接调用方法，或者确保 Command 可以执行
    //                _ = LoadFileListAsync();
    //            }
    //        }
    //    }
    //}

    public SosProjectNode? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (SetProperty(ref _selectedProject, value) && value != null)
            {
                IsSearchResultsMode = false;

                // 不处理最外层的虚拟容器
                if (value.Name != "加载中..." && !value.IsDbRoot)
                {
                    // 【核心：点击时动态切换数据库环境】
                    SwitchDatabaseContext(value.DbIdentifier);

                    CurrentProject = value.FullPath;
                    _ = LoadFileListAsync();
                }
            }
        }
    }

    private SosFileItem? _selectedFile;
    public SosFileItem? SelectedFile
    {
        get => _selectedFile;
        set
        {
            if (SetProperty(ref _selectedFile, value))
            {

                CheckOutCommand.RaiseCanExecuteChanged();
                CheckInCommand.RaiseCanExecuteChanged();
                UndoCheckOutCommand.RaiseCanExecuteChanged();
                // 无论选中还是取消选中，都要通知路径栏更新
                RaisePropertyChanged(nameof(DisplayPath));

                if (value != null)
                {
                    // 确保文件对象内部存有路径，防止从搜索切换回普通模式时路径丢失
                    if (string.IsNullOrEmpty(value.ParentPath))
                    {
                        value.ParentPath = CurrentProject;
                    }

                    _eventAggregator.GetEvent<FileSelectedEvent>().Publish(value);
                }
            }
        }
    }

    public bool _isExpand;
    public bool IsExpand
    {
        get => _isExpand;
        set
        {
            if (SetProperty(ref _isExpand, value))
            {
                //RaisePropertyChanged(nameof(IsFullLoadingVisible));
                //RaisePropertyChanged(nameof(IsSearchingProgressVisible));
            }
        }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaisePropertyChanged(nameof(IsFullLoadingVisible));
                RaisePropertyChanged(nameof(IsSearchingProgressVisible));
            }
        }
    }

    private string _currentProject = "$/";
    public string CurrentProject
    {
        get => _currentProject;
        set
        {
            if (SetProperty(ref _currentProject, value))
            {
                RaisePropertyChanged(nameof(DisplayPath)); // 触发路径栏更新
            }
        }
    }

    private string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                // 当搜索文字改变时，刷新过滤器
                _fileListView?.Refresh();

            }
        }
    }
    private bool _isSearchResultsMode;
    public bool IsSearchResultsMode
    {
        get => _isSearchResultsMode;
        set
        {
            if (SetProperty(ref _isSearchResultsMode, value))
            {
                RaisePropertyChanged(nameof(IsFullLoadingVisible));
                RaisePropertyChanged(nameof(IsSearchingProgressVisible));
                RaisePropertyChanged(nameof(FileCountStatus));
            }
        }
    }

    // 是否显示全屏遮罩 (仅在切换文件夹导航且忙碌时显示)
    public bool IsFullLoadingVisible => IsBusy && !IsSearchResultsMode && !IsScanningCache;

    // 是否显示搜索进度条 (仅在搜索模式且忙碌时显示)
    public bool IsSearchingProgressVisible => IsBusy && IsSearchResultsMode;

    #endregion

    #region 命令

    public DelegateCommand RefreshFolderIndexCommand { get; }
    /// <summary>正文索引：把 Office/PDF/文本的正文抽进本地 FTS5，之后才能按内容搜</summary>
    public DelegateCommand BuildTextIndexCommand { get; }
    public DelegateCommand<string[]> FileDroppedCommand { get; }
    public DelegateCommand OpenSosGuiCommand { get; }
    // 全部折叠命令
    public DelegateCommand CollapseAllCommand { get; }
    // 全部展开命令 (处理懒加载)
    public DelegateCommand ExpandAllCommand { get; }

    // 停止同步命令
    public DelegateCommand StopSyncCommand { get; }
    public DelegateCommand RefreshCacheCommand { get; }
    public DelegateCommand CopyPathCommand { get; }
    public DelegateCommand ClearSearchCommand { get; }
    public DelegateCommand<SosProjectNode> OpenShareDialogCommand { get; }
    public DelegateCommand<SosProjectNode> OpenUploadDialogCommand { get; }
    public DelegateCommand<object> FileDoubleClickedCommand { get; }
    public DelegateCommand<SosProjectNode> CreateFolderCommand { get; }
    public DelegateCommand<object> DeleteCommand { get; }
    public DelegateCommand<SosFileItem> ShowInfoCommand { get; }
    public DelegateCommand<SosFileItem> ShowHistoryCommand { get; }
    public DelegateCommand<SosFileItem> ShowDiffCommand { get; }
    public DelegateCommand<object> AddLabelCommand { get; }
    public DelegateCommand<SosFileItem> ViewFileCommand { get; }
    public DelegateCommand<SosFileItem> EditFileCommand { get; }
    public DelegateCommand<SosFileItem> CheckOutCommand { get; }
    public DelegateCommand<SosFileItem> CheckInCommand { get; }
    public DelegateCommand<object> GetFileCommand { get; }

    public DelegateCommand<SosFileItem> UndoCheckOutCommand { get; }
    public DelegateCommand<object> RenameCommand { get; }
    public DelegateCommand LoadProjectTreeCommand { get; }
    public DelegateCommand LoadFileListCommand { get; }
    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand<SosProjectNode> ExpandNodeCommand { get; }
    public DelegateCommand GlobalSearchCommand { get; }
    public DelegateCommand StopSearchCommand { get; }

    // ---- 项目树（文件夹）级别的动作 ----
    // 命令层 SosCommandService 早就有 CheckOutProject / CheckInProject / UndoProjectCheckout /
    // GetProject / Delete / Rename / AddLabel / ShareProject，缺的一直是 UI 入口。
    public DelegateCommand<SosProjectNode> ShowDeletedFilesCommand { get; }
    public DelegateCommand<SosProjectNode> ShowProjectHistoryCommand { get; }
    public DelegateCommand<SosProjectNode> ShowProjectInfoCommand { get; }
    public DelegateCommand<SosProjectNode> ShowProjectDiffCommand { get; }
    public DelegateCommand<SosProjectNode> SetWorkDirCommand { get; }
    public DelegateCommand<SosProjectNode> BrowseWorkDirCommand { get; }
    public DelegateCommand<SosProjectNode> GetProjectLatestCommand { get; }
    public DelegateCommand<SosProjectNode> CheckOutProjectCommand { get; }
    public DelegateCommand<SosProjectNode> CheckInProjectCommand { get; }
    public DelegateCommand<SosProjectNode> UndoProjectCheckOutCommand { get; }
    public DelegateCommand<SosProjectNode> ToggleCloakCommand { get; }

    #endregion

    #region 连接状态

    private bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (SetProperty(ref _isConnected, value))
            {
                RaisePropertyChanged(nameof(ConnectionStatusText));
                RaisePropertyChanged(nameof(ConnectionStatusColor));
                RaisePropertyChanged(nameof(ConnectionStatusIcon));
            }
        }
    }

    #region 连接状态显示 (支持 在线 / 离线 / 同步中 三态)

    // 1. 状态文字
    public string ConnectionStatusText => _currentSosStatus switch
    {
        SosStatus.Syncing => "正在同步...",
        SosStatus.Connected => "在线 (已连接)",
        SosStatus.Disconnected => "离线 (未连接)",
        _ => "未知状态"
    };

    // 2. 状态颜色 (同步中为橙黄色，在线为绿色，离线为红色)
    public string ConnectionStatusColor => _currentSosStatus switch
    {
        SosStatus.Syncing => "#D97706",     // 橙黄色 (与主Shell保持一致)
        SosStatus.Connected => "#38BD58",   // 绿色
        SosStatus.Disconnected => "#EF5350",// 红色
        _ => "#6B7280"
    };

    // 3. 状态图标 (同步中为旋转刷新符号，在线为云朵，离线为断开)
    public string ConnectionStatusIcon => _currentSosStatus switch
    {
        SosStatus.Syncing => "\uea77",      // Codicon 的刷新/同步图标 (sync)
        SosStatus.Connected => "\ueb01",    // Codicon 的云朵在线图标 (cloud)
        SosStatus.Disconnected => "\ueb02", // Codicon 的离线断开图标 (cloud-offline)
        _ => "\uea87"
    };

    #endregion

    // 手动点击重新连接命令
    public DelegateCommand ReconnectCommand { get; }

    #endregion

    #region 统一状态推送与心跳

    private SosStatus _currentSosStatus = SosStatus.Disconnected;

    /// <summary>
    /// 统一状态推送方法：保证自身与主 Shell 强同步
    /// </summary>
    private void PublishSosStatus(SosStatus newStatus)
    {
        _currentSosStatus = newStatus;
        IsConnected = (newStatus == SosStatus.Connected);

        // 确保通知主 Shell 更新左下角（强制切回 UI 线程分发）
        Application.Current?.Dispatcher?.Invoke(() =>
        {
            _eventAggregator.GetEvent<SosStatusChangedEvent>().Publish(newStatus);
        });
    }

    private CancellationTokenSource? _heartbeatCts;

    /// <summary>
    /// 30 秒心跳机制
    /// </summary>
    private void StartHeartbeat()
    {
        _heartbeatCts?.Cancel();
        _heartbeatCts = new CancellationTokenSource();
        var token = _heartbeatCts.Token;

        _ = Task.Run(async () =>
        {
            // 刚启动等 3 秒做第一次心跳校准，之后每 30 秒一次
            await Task.Delay(TimeSpan.FromSeconds(3), token);

            while (!token.IsCancellationRequested)
            {
                try
                {
                    // 1. 如果正在同步缓存，不覆盖“同步中”状态，跳过本次检测
                    if (IsScanningCache)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), token);
                        continue;
                    }

                    // 2. 检查配置
                    if (!string.IsNullOrWhiteSpace(_sosService.Config?.Server))
                    {
                        // 轻量探测
                        var result = await _sosService.GetDatabasesAsync();
                        bool isAlive = result.Success;

                        var targetStatus = isAlive ? SosStatus.Connected : SosStatus.Disconnected;

                        // 【核心修复】：与主 Shell 当前记录的状态比对，只要不一致就强行同步
                        if (_currentSosStatus != targetStatus)
                        {
                            PublishSosStatus(targetStatus);

                            if (isAlive)
                                LogService.Instance.AddLog("SosView", "SOS 心跳检测成功：服务在线", "success");
                            else
                                LogService.Instance.AddLog("SosView", $"SOS 心跳断开: {result.Error}", "warning");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_currentSosStatus != SosStatus.Disconnected)
                    {
                        PublishSosStatus(SosStatus.Disconnected);
                        LogService.Instance.AddLog("SosView", $"心跳异常断开: {ex.Message}", "error");
                    }
                }

                // 等待 30 秒进行下一次轮询
                await Task.Delay(TimeSpan.FromSeconds(30), token);
            }
        }, token);
    }

    #endregion

    #region ctor

    private readonly ISosCommandService _sosService;

    private readonly ISosDbService _dbService;
    private readonly SosTextIndexService _textIndexService;

    private readonly IEventAggregator _eventAggregator;

    private readonly IDialogService _dialogService;

    private readonly IStorageService _storageService;

    public SosViewModel(
        ISosCommandService sosService,
        ISosDbService dbService,
        SosTextIndexService textIndexService,
        IEventAggregator eventAggregator,
        IDialogService dialogService,
        IStorageService storageService)
    {
        _sosService = sosService;

        _dbService = dbService;

        _textIndexService = textIndexService;

        _dialogService = dialogService;

        _eventAggregator = eventAggregator;

        _storageService = storageService;

        // 工作区是持久化的绝对路径（默认 D:\SosWorkDir）。换机器 / 拔盘 / 改盘符之后
        // 这条路径会指向一个不存在的盘，于是「查看 / 编辑 / 签出 / 获取最新版」全部在
        // 建目录或写文件时抛异常，被各路 catch 吞进日志 —— 界面看起来就是「点了没反应」。
        // 这里就地回退到可用目录，并把新路径写回配置。
        //
        // ★ 2026-11-01：必须先接上**持久化配置**再解析。SosCommandService.Config 出厂值是
        //   一个 new SosConfig()（SosWorkDir = D:\SosWorkDir），真正接上 storage 配置要到
        //   LoadDataAsync 才发生，而构造函数比它早执行 —— 于是每次启动都拿默认值判出
        //   「D 盘不存在」，既弹「工作区已自动调整」，回退值也只写进这个临时对象
        //   （SaveAppConfig 保存的是 ConfigModel，等于什么都没改）。用户改完工作区、
        //   重启依旧提示，根因就在这里。
        var sosConfig = _storageService.ConfigModel.SosConfig;
        if (sosConfig == null)
        {
            sosConfig = new SosConfig();
            _storageService.ConfigModel.SosConfig = sosConfig;
        }
        _sosService.Config = sosConfig;

        workDir = SosWorkDirResolver.Resolve(sosConfig.SosWorkDir, out var workDirNote);
        if (workDirNote != null)
        {
            sosConfig.SosWorkDir = workDir;
            _workDirFallbackNote = workDirNote;
            LogService.Instance.AddLog("SosView", workDirNote, "error");
            try { _storageService.SaveAppConfig(); } catch { /* 落盘失败不影响本次会话 */ }
        }

        // 初始化视图过滤器
        _fileListView = CollectionViewSource.GetDefaultView(FileList);

        _fileListView.Filter = FileFilter;

        // 1. 订阅连接状态变化事件
        _eventAggregator.GetEvent<ConnectionStatusChangedEvent>().Subscribe(status =>
        {
            IsConnected = status;
        }, ThreadOption.UIThread);




        // 2. 初始化手动重连命令
        ReconnectCommand = new DelegateCommand(async () => await CheckConnectionAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);



        // 启动 30 秒心跳检测
        StartHeartbeat();

        _eventAggregator.GetEvent<SosConfigChangedEvent>().Subscribe(async () => await OnConfigChangeAsync()
        , ThreadOption.UIThread);

        _eventAggregator.GetEvent<ConnectionStatusChangedEvent>().Subscribe(async status =>
        {
            if (status)
            {
                await LoadProjectTreeAsync();
            }
        }, ThreadOption.UIThread);

        _ = LoadDataAsync();



        #region 左侧文件树命令

        CollapseAllCommand = new DelegateCommand(() =>
        {
            IsExpand = false;
            // 折叠很简单，不需要等待
            foreach (var root in ProjectTree)
                CollapseNodeRecursive(root);
        });

        ExpandAllCommand = new DelegateCommand(async () =>
        {

            IsExpand = true;
            IsBusy = true;
            foreach (var root in ProjectTree)
                await ExpandRecursiveAsync(root);
            IsBusy = false;

        });

        //加载文件树
        LoadProjectTreeCommand = new DelegateCommand(async () => await LoadProjectTreeAsync(), () => !IsBusy)
        .ObservesProperty(() => IsBusy);

        CreateFolderCommand = new DelegateCommand<SosProjectNode>(async (node) => await OnCreateFolderAsync(node));

        OpenShareDialogCommand = new DelegateCommand<SosProjectNode>(async (node) => await OnShareFile(node));

        OpenUploadDialogCommand = new DelegateCommand<SosProjectNode>(node => ExecuteOpenUploadDialog(node));

        #endregion

        #region 顶部工具栏命令

        //复制文件路径
        CopyPathCommand = new DelegateCommand(() =>
        {
            if (!string.IsNullOrEmpty(DisplayPath))
            {
                System.Windows.Clipboard.SetText(DisplayPath);
                // 可以加个提示日志
                LogService.Instance.AddLog("SosView", "路径已复制到剪贴板", "info");
            }
        });

        //刷新文件列表
        RefreshCommand = new DelegateCommand(async () => await LoadFileListAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);

        //加载文件列表
        LoadFileListCommand = new DelegateCommand(async () => await LoadFileListAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);

        //同步缓存
        RefreshCacheCommand = new DelegateCommand(async () => await OnSyncCacheAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);


        StopSyncCommand = new DelegateCommand(() => _searchCts?.Cancel(), () => IsScanningCache)
           .ObservesProperty(() => IsScanningCache);

        //打开sos客户端
        OpenSosGuiCommand = new DelegateCommand(ExecuteOpenSosGui);

        //全局搜索
        GlobalSearchCommand = new DelegateCommand(async () => await ExecuteGlobalSearchByDb(),
            () => !string.IsNullOrWhiteSpace(SearchText) && !IsBusy) // 增加 !IsBusy 防止重复点击
            .ObservesProperty(() => SearchText) // 关键：观察搜索文字
            .ObservesProperty(() => IsBusy);     // 观察忙碌状态

        ClearSearchCommand = new DelegateCommand(() =>
        {
            IsSearchResultsMode = false;
            SearchText = "";
            _ = LoadFileListAsync(); // 回到当前选中目录的文件列表
        });

        StopSearchCommand = new DelegateCommand(() => _searchCts?.Cancel(), () => IsBusy);

        ExpandNodeCommand = new DelegateCommand<SosProjectNode>(async node => await ExpandNodeAsync(node));

        #endregion

        #region 右侧文件列表命令

        // 查看 (View)
        ViewFileCommand = new DelegateCommand<SosFileItem>(async f => await OpenFileAsync(f, "View"));

        // 编辑 (Edit)
        EditFileCommand = new DelegateCommand<SosFileItem>(async f => await OpenFileAsync(f, "Edit"),
            (file) => file != null && file.Status != SosFileStatus.CheckByOther);

        // 签出命令：只有当状态为 Normal (未签出) 时才允许执行
        CheckOutCommand = new DelegateCommand<SosFileItem>(
            async (file) => await CheckOut(file),
            (file) => file != null && file.Status == SosFileStatus.Normal
        );

        // 签入命令：只有当状态为 CheckedOut (由我签出) 时才允许执行
        CheckInCommand = new DelegateCommand<SosFileItem>(
            async (file) => await CheckIn(file),
            (file) => file != null && (file.Status == SosFileStatus.CheckedOut || file.Status == SosFileStatus.Edited)
        );


        // 修改为接收 object 类型的参数
        GetFileCommand = new DelegateCommand<object>(async (param) =>
        {
            List<SosFileItem> selectedFiles = new();

            // 逻辑：通过 PlacementTarget (DataGridRow) 找到 DataGrid 及其选中的所有项
            if (param is DataGridRow row)
            {
                // 这里的逻辑是：如果右键点击的行不在选中范围内，则只处理这一行；
                // 如果在选中范围内，则处理所有选中的行。
                var dataGrid = Shared.Helpers.UIHelper.FindVisualParent<DataGrid>(row);
                if (dataGrid != null)
                {
                    selectedFiles = dataGrid.SelectedItems.Cast<SosFileItem>().ToList();
                }
            }
            // 兜底：如果没拿到 DataGrid，尝试直接转为单个 Item
            else if (param is SosFileItem singleItem)
            {
                selectedFiles.Add(singleItem);
            }

            if (selectedFiles.Any())
            {
                await GetLatestFilesBatch(selectedFiles);
            }
        });

        // 撤销签出命令：同签入逻辑
        UndoCheckOutCommand = new DelegateCommand<SosFileItem>(
            async (file) => await UndoCheckOut(file),
            (file) => file != null && file.Status == SosFileStatus.CheckedOut
        );

        // 重命名命令：同删除限制
        RenameCommand = new DelegateCommand<object>(
            async (item) => await ExecuteRenameAsync(item),
            (item) =>
            {
                if (item is SosFileItem file)
                    return file.Status != SosFileStatus.Edited &&
                           file.Status != SosFileStatus.CheckedOut &&
                           file.Status != SosFileStatus.CheckByOther;
                return true;
            }
        );

        // 删除命令：Edited、CheckedOut、CheckByOther 均不允许删除
        DeleteCommand = new DelegateCommand<object>(
            async (item) => await OnDeleteAsync(item),
            (item) =>
            {
                if (item is SosFileItem file)
                    return file.Status != SosFileStatus.Edited &&
                           file.Status != SosFileStatus.CheckedOut &&
                           file.Status != SosFileStatus.CheckByOther;
                return true; // 文件夹暂不限制
            }
        );

        // 添加 Label
        AddLabelCommand = new DelegateCommand<object>(item =>
        {
            string path = (item is SosProjectNode n) ? n.FullPath : CurrentProject;
            _dialogService.Show("InputDialog", null, async r =>
            {
                if (r.Result == ButtonResult.OK)
                {
                    var lbl = r.Parameters.GetValue<string>("Label");
                    var cmt = r.Parameters.GetValue<string>("Comment");
                    await _sosService.AddLabelAsync(path, lbl, cmt);
                }
            });
        });

        // 查看历史
        ShowHistoryCommand = new DelegateCommand<SosFileItem>(async file =>
        {
            var res = await _sosService.GetFileHistoryAsync(CurrentProject, file.FileName);
            if (res.Success)
            {
                var history = ParseHistory(res);

                var p = new DialogParameters {
                    { "History", history },
                    { "FileName", file.FileName },
                    { "ParentFile", file } // 【核心】：把 file 对象传过去，供 Diff 使用
                };

                _dialogService.Show("FileHistoryDialog", p, async r =>
                {
                    if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("Action"))
                    {
                        string action = r.Parameters.GetValue<string>("Action");
                        string version = r.Parameters.GetValue<string>("Version");

                        if (action == "Get")
                        {
                            await ExecuteGetSpecificVersionAsync(file, version);
                        }
                    }
                });
            }
        });

        // 查看属性
        ShowInfoCommand = new DelegateCommand<SosFileItem>(async file => await OnShowInfoAsync(file));

        // 显示差异：工作区那份 vs 服务器最新版，行级红绿对比
        ShowDiffCommand = new DelegateCommand<SosFileItem>(async file => await ShowFileDiffAsync(file));

        // 「同步索引 (Rsync)」菜单项绑的就是这个命令，但它以前只声明过、从没初始化 ——
        // 绑到 null 命令的菜单项点下去毫无反应。现在指向既有的全量同步。
        RefreshFolderIndexCommand = new DelegateCommand(
            async () => await OnSyncCacheAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);

        // 正文索引：慢（每个文件都要下载再解析），所以只做增量，并且同一时间只允许一轮
        BuildTextIndexCommand = new DelegateCommand(
            async () => await OnBuildTextIndexAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);

        // ---- 项目树（文件夹）级别的动作 ----
        ShowDeletedFilesCommand = new DelegateCommand<SosProjectNode>(node => ShowDeletedFiles(node));
        ShowProjectHistoryCommand = new DelegateCommand<SosProjectNode>(
            async node => await ShowProjectHistoryAsync(node));
        ShowProjectInfoCommand = new DelegateCommand<SosProjectNode>(
            async node => await ShowProjectInfoAsync(node));
        ShowProjectDiffCommand = new DelegateCommand<SosProjectNode>(
            async node => await ShowProjectDiffAsync(node));
        SetWorkDirCommand = new DelegateCommand<SosProjectNode>(node => OnSetWorkDir(node));
        BrowseWorkDirCommand = new DelegateCommand<SosProjectNode>(node => OnBrowseWorkDir(node));
        GetProjectLatestCommand = new DelegateCommand<SosProjectNode>(
            async node => await OnGetProjectLatestAsync(node));
        CheckOutProjectCommand = new DelegateCommand<SosProjectNode>(
            async node => await OnProjectCheckOutAsync(node));
        CheckInProjectCommand = new DelegateCommand<SosProjectNode>(
            async node => await OnProjectCheckInAsync(node));
        UndoProjectCheckOutCommand = new DelegateCommand<SosProjectNode>(
            async node => await OnProjectUndoCheckOutAsync(node));
        ToggleCloakCommand = new DelegateCommand<SosProjectNode>(node => OnToggleCloak(node));


        FileDoubleClickedCommand = new DelegateCommand<object>(async (param) =>
        {

            if (IsSearchResultsMode)
            {

                // 使用 is 模式匹配：确保参数是 SosFileItem 类型且 ParentPath 不为空
                if (param is SosFileItem file && !string.IsNullOrEmpty(file.ParentPath))
                {
                    await NavigateToProjectAsync(file.ParentPath);
                }
            }
            else
            {

                if (param is SosFileItem file)
                    await OpenFileAsync(file, "Ask"); // 双击走询问逻辑
            }
            // 如果双击的是空白处，param 会是 null 或 MouseButtonEventArgs，这里会自动跳过，不会崩溃
        });

        FileDroppedCommand = new DelegateCommand<string[]>(async (files) => await ExecuteUploadFilesAsync(files));

        #endregion
    }

    #endregion

    #region 命令实现


    // 1. 发送连接状态 (在 CheckConnectionAsync 或连接变化的地方)
    private void UpdateConnectionStatus(bool isConnected)
    {
        IsConnected = isConnected;
        var status = isConnected ? SosStatus.Connected : SosStatus.Disconnected;
        _eventAggregator.GetEvent<SosStatusChangedEvent>().Publish(status);
    }

    /// <summary>
    /// 核心检测逻辑：通过探测端口与服务器，判定是否连通
    /// </summary>
    private async Task<bool> CheckConnectionAsync()
    {
        IsBusy = true;
        try
        {
            LogService.Instance.AddLog("SosView", "正在检测 SOS 服务器连接状态...", "info");
            var result = await _sosService.GetDatabasesAsync();

            IsConnected = result.Success;
            _eventAggregator.GetEvent<ConnectionStatusChangedEvent>().Publish(result.Success);

            UpdateConnectionStatus(IsConnected);

            if (result.Success)
            {
                LogService.Instance.AddLog("SosView", "服务器连接正常", "success");
            }
            else
            {
                LogService.Instance.AddLog("SosView", $"无法连接到服务器: {result.Error}", "warning");
            }

            return result.Success;
        }
        catch (Exception ex)
        {
            IsConnected = false;
            LogService.Instance.AddLog("SosView", $"网络检测异常: {ex.Message}", "error");
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadDataAsync111()
    {
        IsBusy = true;
        try
        {
            // 1. 注入配置引用
            var config = _storageService.ConfigModel.SosConfig;
            if (config == null)
            {
                LogService.Instance.AddLog("SosView", "未找到有效的配置信息", "error");
                return;
            }
            _sosService.Config = config;

            // 2. 【核心记录】：初始化标识并建立数据库连接
            string currentId = config.SafeIdentifier;

            _lastUsedId = currentId; // 关键：启动时立即标记

            _dbService.Init(currentId);

            // 3. 恢复上次同步时间
            _lastSyncTime = _dbService.GetLastSyncTime();

            RaisePropertyChanged(nameof(LastSyncDisplay));

            // 4. 加载本地缓存（实现“秒开”体验）
            LogService.Instance.AddLog("SosView", $"正在加载【{currentId}】的本地缓存...", "save");
            bool loadedFromDb = await LoadTreeFromDatabaseAsync();

            if (loadedFromDb)
            {
                // 如果本地有数据，用户可以立即浏览
                IsBusy = false;

                // 异步后台验证服务器连接，不阻塞 UI
                _ = Task.Run(async () =>
                {
                    var res = await _sosService.GetDatabasesAsync();
                    if (res.Success)
                    {
                        PublishSosStatus(SosStatus.Connected);
                        _eventAggregator.GetEvent<ConnectionStatusChangedEvent>().Publish(true);
                        // 只有连通了服务器，才去判定是否需要自动同步
                        CheckAutoSync();
                    }
                    else
                    {
                        PublishSosStatus(SosStatus.Disconnected);
                        LogService.Instance.AddLog("SosView", "注意：当前处于离线模式 (无法连接服务器)", "warning");
                    }
                });
            }
            else
            {
                // 如果本地完全没有缓存数据
                LogService.Instance.AddLog("SosView", "本地无缓存，正在尝试连接服务器...", "notice");

                var connectionResult = await _sosService.GetDatabasesAsync();
                if (connectionResult.Success)
                {
                    _eventAggregator.GetEvent<ConnectionStatusChangedEvent>().Publish(true);
                    // 强制抓取在线根目录
                    await LoadProjectTreeAsync();
                    LogService.Instance.AddLog("SosView", "已加载在线目录，建议点击刷新按钮同步完整缓存。", "info");
                }
                else
                {
                    LogService.Instance.AddLog("SosView", $"连接服务器失败: {connectionResult.Error}", "error");
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"初始化失败: {ex.Message}", "error");
        }
        finally { IsBusy = false; }
    }


    private async Task LoadDataAsync()
    {
        IsBusy = true;
        try
        {
            // 1. 注入配置
            var config = _storageService.ConfigModel.SosConfig;
            if (config == null)
            {
                LogService.Instance.AddLog("SosView", "未找到有效的配置信息", "error");
                return;
            }
            _sosService.Config = config;

            // 2. 获取所有配置的库
            var targetDatabases = config.GetMultiActiveDatabases();
            if (targetDatabases.Count == 0)
            {
                string defaultDb = config.UsePath ? config.Database : config.Alias;
                if (!string.IsNullOrEmpty(defaultDb)) targetDatabases.Add(defaultDb);
            }

            if (targetDatabases.Count == 0)
            {
                LogService.Instance.AddLog("SosView", "未配置任何可用的数据库路径或别名", "warning");
                return;
            }

            // 默认激活第一个库
            string firstDb = targetDatabases[0];
            SwitchDatabaseContext(firstDb);

            // 3. 【核心修改】：从各个 SQLite 数据库中一次性把所有产品树加载出来（实现秒开）
            LogService.Instance.AddLog("SosView", $"正在加载所有产品的本地缓存...", "save");
            bool hasAnyCache = await LoadAllDatabasesTreeAsync(targetDatabases);

            // 4. 无论是否有缓存，树结构都已挂好。立即释放 UI，后台验证网络
            IsBusy = false;

            _ = Task.Run(async () =>
            {
                var res = await _sosService.GetDatabasesAsync();
                if (res.Success)
                {
                    PublishSosStatus(SosStatus.Connected);
                    _eventAggregator.GetEvent<ConnectionStatusChangedEvent>().Publish(true);
                    // 只有连通了服务器，才去判定定时同步
                    CheckAutoSync();
                }
                else
                {
                    PublishSosStatus(SosStatus.Disconnected);
                    LogService.Instance.AddLog("SosView", "注意：当前处于离线模式 (无法连接服务器)", "warning");
                }
            });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"初始化失败: {ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
        }
    }



    /// <summary>
    /// 循环所有配置的库，构建完整的多库产品树
    /// </summary>
    private async Task<bool> LoadAllDatabasesTreeAsync(List<string> targetDatabases)
    {
        string[] colorPool = { "#FAD000", "#00BFFF", "#32CD32", "#FF69B4", "#FF8C00", "#9370DB" };
        int colorIndex = 0;

        var allRoots = new List<SosProjectNode>();

        foreach (var dbId in targetDatabases)
        {
            string color = colorPool[colorIndex % colorPool.Length];
            colorIndex++;

            // 为每个产品加载它的树（优先读各自的 SQLite）
            var dbRoot = await LoadSingleDbTreeAsync(dbId, color);
            allRoots.Add(dbRoot);
        }

        // 切回 UI 线程一次性把所有产品挂载到树上
        Application.Current.Dispatcher.Invoke(() =>
        {
            ProjectTree.Clear();
            foreach (var root in allRoots)
            {
                ProjectTree.Add(root);
                root.IsExpanded = true; // 展开外层虚拟节点
            }
        });

        // 恢复激活第一个库的上下文
        if (targetDatabases.Count > 0)
        {
            SwitchDatabaseContext(targetDatabases[0]);
        }

        return true;
    }

    /// <summary>
    /// 读取单个产品的 SQLite 缓存并构建根节点
    /// </summary>
    private async Task<SosProjectNode> LoadSingleDbTreeAsync(string dbId, string nodeColor)
    {
        // 1. 创建虚拟数据库根节点
        var dbRoot = new SosProjectNode
        {
            Name = dbId,
            FullPath = "DB_ROOT",
            Level = -1,
            DbIdentifier = dbId,
            IsDbRoot = true,
            NodeColor = nodeColor
        };

        // 2. 连接该库专属的 SQLite
        _dbService.Init(dbId);
        var flatFolders = await _dbService.GetAllFoldersAsync();

        // 3. 情况 A：如果该库本地有缓存，从本地数据库秒开构建内部树
        if (flatFolders != null && flatFolders.Count > 0)
        {
            await Task.Run(() =>
            {
                var nodeDict = new Dictionary<string, (SosProjectNode Node, List<SosProjectNode> Children)>(StringComparer.OrdinalIgnoreCase);
                var roots = new List<SosProjectNode>();

                foreach (var f in flatFolders)
                {
                    var node = new SosProjectNode
                    {
                        Name = f.Name,
                        FullPath = f.FullPath,
                        Level = f.Level,
                        DbIdentifier = dbId // 必须带上所属产品
                    };
                    node.OnExpanded = async (n) => await ExpandNodeAsync(n);
                    nodeDict[node.FullPath] = (node, new List<SosProjectNode>());
                }

                foreach (var item in nodeDict.Values)
                {
                    var node = item.Node;
                    if (node.FullPath == "$/")
                    {
                        roots.Add(node);
                        continue;
                    }

                    string parentPath = _dbService.GetParentPath(node.FullPath);
                    if (nodeDict.TryGetValue(parentPath, out var parentInfo))
                    {
                        parentInfo.Children.Add(node);
                    }
                    else
                    {
                        roots.Add(node);
                    }
                }

                foreach (var item in nodeDict.Values)
                {
                    if (item.Children.Count > 0)
                    {
                        foreach (var child in item.Children.OrderBy(x => x.Name))
                        {
                            item.Node.Children.Add(child);
                        }
                        item.Node.MarkChildrenLoaded();
                    }
                }

                // 把解析好的 $/ 根节点挂入该虚拟产品下
                foreach (var root in roots)
                {
                    dbRoot.Children.Add(root);
                }
            });
        }
        // 4. 情况 B：如果该产品本地完全无缓存，挂一个包含“加载中...”占位符的 $/ 节点
        else
        {
            var realRootNode = new SosProjectNode
            {
                Name = "$/",
                FullPath = "$/",
                Level = 0,
                DbIdentifier = dbId
            };
            realRootNode.OnExpanded = async (n) => await ExpandNodeAsync(n);
            realRootNode.Children.Add(new SosProjectNode { Name = "加载中..." });

            dbRoot.Children.Add(realRootNode);
        }

        return dbRoot;
    }


    // 仅保留这一个变量：防止情况 A 在 2 分钟窗口期内重复触发多次静默同步
    private DateTime _lastDailyAutoSyncDate = DateTime.MinValue;

    private void CheckAutoSync()
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    // 1. 获取配置的周期天数和目标时间
                    int intervalDays = _sosService.Config.AutoSyncIntervalDays > 0 ? _sosService.Config.AutoSyncIntervalDays : 1;
                    string timeStr = string.IsNullOrWhiteSpace(_sosService.Config.AutoSyncTime) ? "08:00" : _sosService.Config.AutoSyncTime;

                    if (TimeSpan.TryParse(timeStr, out TimeSpan targetTime))
                    {
                        DateTime now = DateTime.Now;

                        // 2. 判断是否达到了同步周期（从未同步过 或 距上次同步 >= intervalDays）
                        bool needsSyncByDays = !_lastSyncTime.HasValue || (now.Date - _lastSyncTime.Value.Date).TotalDays >= intervalDays;

                        if (needsSyncByDays)
                        {
                            // 窗口期：设定时间 ~ 设定时间 + 2分钟
                            TimeSpan windowEnd = targetTime.Add(TimeSpan.FromMinutes(2));

                            // ----------------------------------------------------
                            // 情况 A：软件一直开着，刚巧到了设定的时间 -> 自动静默同步
                            // ----------------------------------------------------
                            if (now.TimeOfDay >= targetTime && now.TimeOfDay < windowEnd)
                            {
                                // 防止 2 分钟内轮询 2 次导致重复同步
                                if (_lastDailyAutoSyncDate.Date < now.Date)
                                {
                                    _lastDailyAutoSyncDate = now.Date;
                                    LogService.Instance.AddLog("SosView", $"到达设定时间 {timeStr}，启动后台自动同步...", "info");
                                    await OnSyncCacheAsync();
                                }
                            }
                            // ----------------------------------------------------
                            // 情况 B：当前时间已经超过了设定时间 (比如过了 8 点，9 点才开软件)
                            // ----------------------------------------------------
                            else if (now.TimeOfDay >= windowEnd)
                            {
                                // 从数据库读取最后一次弹窗提醒的日期
                                var lastPrompt = _dbService.GetLastPromptDate();

                                // 核心判定：今天尚未弹窗提醒过（就算中途重启应用，数据库也能拦截住）
                                if (!lastPrompt.HasValue || lastPrompt.Value.Date < now.Date)
                                {
                                    // 立即写入数据库，标记“今天已提醒”（不论用户点是或否，今天都不会再弹）
                                    _dbService.SetLastPromptDate(now.Date);

                                    // 切回主线程弹窗询问
                                    Application.Current.Dispatcher.Invoke(() =>
                                    {
                                        var result = System.Windows.MessageBox.Show(
                                            $"当前距离上次同步已达 {intervalDays} 天，且已错过设定的同步时间 ({timeStr})。\n\n是否现在进行手动同步？",
                                            "同步提醒",
                                            System.Windows.MessageBoxButton.YesNo,
                                            System.Windows.MessageBoxImage.Question);

                                        if (result == System.Windows.MessageBoxResult.Yes)
                                        {
                                            LogService.Instance.AddLog("SosView", "用户确认了错过的同步请求，开始同步...", "info");
                                            _ = OnSyncCacheAsync();
                                        }
                                        else
                                        {
                                            LogService.Instance.AddLog("SosView", "用户取消了同步请求，今日不再提醒。", "notice");
                                        }
                                    });
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"自动同步检查异常: {ex.Message}");
                }

                // 每 1 分钟轮询一次
                await Task.Delay(TimeSpan.FromMinutes(1));
            }
        });
    }
    private void CheckAutoSync111()
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    int intervalDays = _sosService.Config.AutoSyncIntervalDays > 0 ? _sosService.Config.AutoSyncIntervalDays : 1;
                    string timeStr = string.IsNullOrWhiteSpace(_sosService.Config.AutoSyncTime) ? "08:00" : _sosService.Config.AutoSyncTime;

                    if (TimeSpan.TryParse(timeStr, out TimeSpan targetTime))
                    {
                        DateTime now = DateTime.Now;

                        // 条件 1: 如果从未同步，或距离上次同步的天数 >= 配置的天数
                        if (!_lastSyncTime.HasValue || (now.Date - _lastSyncTime.Value.Date).TotalDays >= intervalDays)
                        {
                            // 条件 2: 且当前时间已经到达或超过了配置的具体时间（当天只触发一次）
                            if (now.TimeOfDay >= targetTime)
                            {
                                LogService.Instance.AddLog("SosView", $"满足周期 {intervalDays} 天且到达设定时间 {timeStr}，启动后台自动同步...", "info");

                                await OnSyncCacheAsync();
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"自动同步检查异常: {ex.Message}");
                }

                // 每 1 分钟轮询一次
                await Task.Delay(TimeSpan.FromMinutes(1));
            }
        });
    }

    private async Task OnConfigChangeAsync111()
    {
        IsBusy = true;
        try
        {
            LogService.Instance.AddLog("SosView", "配置变化，正在切换配置...", "notice");

            _sosService.Config = _storageService.ConfigModel.SosConfig;

            // 1. 获取当前最新的标识
            string currentId = _sosService.Config.SafeIdentifier;

            // 2. 判定是否需要重新初始化数据库文件
            // 只有当数据库路径或别名发生变化时才执行 Init
            if (currentId != _lastUsedId)
            {
                _dbService.Init(currentId);

                _lastUsedId = currentId;
                //LogService.Instance.AddLog("SosView", $"已切换至数据库环境: {currentId}", "info");
            }

            // 1. 清空当前内存数据
            Application.Current.Dispatcher.Invoke(() =>
            {
                ProjectTree.Clear();
                FileList.Clear();
            });

            //// 2. 根据新配置重新初始化数据库连接
            //string newId = _sosService.Config.SafeIdentifier;

            //_dbService.Init(newId);

            // 3. 刷新同步时间显示
            _lastSyncTime = _dbService.GetLastSyncTime();

            RaisePropertyChanged(nameof(LastSyncDisplay));

            // 4. 尝试从新数据库加载树结构
            bool hasCache = await LoadTreeFromDatabaseAsync();

            if (!hasCache)
            {
                // 如果新数据库是空的，自动尝试连接服务器获取根目录
                await LoadProjectTreeAsync();

                //同步数据库
                _ = OnSyncCacheAsync();

                LogService.Instance.AddLog("SosView", "无缓存，已加载在线目录，后台开始同步数据库", "notice");
            }
            else
            {
                // 如果有缓存，我们最好也去验证一下服务器连接（账号密码是否正确）
                _ = Task.Run(async () =>
                {
                    var res = await _sosService.GetDatabasesAsync();
                    if (!res.Success)
                    {
                        LogService.Instance.AddLog("SosView", $"警告: 虽有缓存但连接验证失败，请检查账号密码: {res.Error}", "warning");
                    }
                    LogService.Instance.AddLog("SosView", $"已成功切换至: 【{currentId}】", "success");
                });
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"切换失败: {ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
        }
    }


    private async Task OnConfigChangeAsync()
    {
        IsBusy = true;
        try
        {
            LogService.Instance.AddLog("SosView", "检测到配置变更，正在重新加载多库环境...", "notice");

            // 1. 刷新配置引用
            var config = _storageService.ConfigModel.SosConfig;
            if (config == null) return;
            _sosService.Config = config;

            // 工作区可能刚在配置页里改过：按同一套判据重新解析，别让本地字段停在旧路径
            workDir = EnsureWorkDir();

            // 2. 获取最新配置的多数据库列表
            var targetDatabases = config.GetMultiActiveDatabases();
            if (targetDatabases.Count == 0)
            {
                string defaultDb = config.UsePath ? config.Database : config.Alias;
                if (!string.IsNullOrEmpty(defaultDb)) targetDatabases.Add(defaultDb);
            }

            // 3. 清空当前内存与 UI 显示
            Application.Current.Dispatcher.Invoke(() =>
            {
                ProjectTree.Clear();
                FileList.Clear();
            });

            // 4. 【核心重载】：重新构建多产品树（自动优先读本地缓存，无缓存挂占位符）
            if (targetDatabases.Count > 0)
            {
                // 默认激活第一个库
                SwitchDatabaseContext(targetDatabases[0]);
                await LoadAllDatabasesTreeAsync(targetDatabases);
            }
            else
            {
                LogService.Instance.AddLog("SosView", "未配置任何有效的产品数据库", "warning");
            }

            // 5. 刷新当前激活库的同步时间显示
            _lastSyncTime = _dbService.GetLastSyncTime();
            RaisePropertyChanged(nameof(LastSyncDisplay));

            // 6. 异步验证新配置下的服务器连通性，并联动主 Shell 状态栏
            _ = Task.Run(async () =>
            {
                var res = await _sosService.GetDatabasesAsync();
                if (res.Success)
                {
                    // 通知主 Shell 状态栏变绿
                    PublishSosStatus(SosStatus.Connected);
                    _eventAggregator.GetEvent<ConnectionStatusChangedEvent>().Publish(true);
                    LogService.Instance.AddLog("SosView", "新配置连接验证成功", "success");

                    // 连通后重新启动自动同步判定
                    CheckAutoSync();
                }
                else
                {
                    // 通知主 Shell 状态栏变红
                    PublishSosStatus(SosStatus.Disconnected);
                    LogService.Instance.AddLog("SosView", $"新配置连接验证失败，请检查账号密码或服务器地址: {res.Error}", "warning");
                }
            });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"配置重载失败: {ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
        }
    }


    private async Task<bool> LoadTreeFromDatabaseAsync()
    {
        var flatFolders = await _dbService.GetAllFoldersAsync();
        if (flatFolders == null || flatFolders.Count == 0) return false;

        try
        {
            // 1. 完全在后台构建纯 List 结构的树，不涉及任何 ObservableCollection 的 UI 通知
            var rootNodes = await Task.Run(() =>
            {
                // 使用路径作为 Key，存储 节点 和 一个临时的子节点 List
                var nodeDict = new Dictionary<string, (SosProjectNode Node, List<SosProjectNode> Children)>(StringComparer.OrdinalIgnoreCase);
                var roots = new List<SosProjectNode>();

                // 第一遍：创建所有节点，但不关联父子
                foreach (var f in flatFolders)
                {
                    var node = new SosProjectNode
                    {
                        Name = f.Name,
                        FullPath = f.FullPath,
                        Level = f.Level
                    };
                    // 恢复回调
                    node.OnExpanded = async (n) => await ExpandNodeAsync(n);
                    nodeDict[node.FullPath] = (node, new List<SosProjectNode>());
                }

                // 第二遍：建立逻辑关系
                foreach (var item in nodeDict.Values)
                {
                    var node = item.Node;
                    if (node.FullPath == "$/")
                    {
                        roots.Add(node);
                        continue;
                    }

                    string parentPath = _dbService.GetParentPath(node.FullPath);
                    if (nodeDict.TryGetValue(parentPath, out var parentInfo))
                    {
                        parentInfo.Children.Add(node);
                    }
                    else
                    {
                        roots.Add(node);
                    }
                }

                // 第三遍：批量将临时 List 转给 ObservableCollection (这一步还是后台)
                foreach (var item in nodeDict.Values)
                {
                    if (item.Children.Count > 0)
                    {
                        foreach (var child in item.Children.OrderBy(x => x.Name))
                        {
                            item.Node.Children.Add(child);
                        }
                        item.Node.MarkChildrenLoaded(); // 标记已加载，防止 UI 自动展开时再去连网
                    }
                    else
                    {
                        // 叶子节点：添加“加载中”占位符，除非你确定同步时已经抓全了
                        // 如果同步时已经抓全了，这里就不加占位符了
                    }
                }
                return roots;
            });

            // 2. 只有在最后一步，才切回主线程赋值给 ProjectTree
            Application.Current.Dispatcher.Invoke(() =>
            {
                ProjectTree.Clear();
                foreach (var root in rootNodes)
                {
                    ProjectTree.Add(root);
                }
            });
            return true;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"本地树重建失败: {ex.Message}", "error");
            return false;
        }
    }

    private async Task ExecuteUploadFilesAsync(string[] localFilePaths)
    {
        if (localFilePaths == null || localFilePaths.Length == 0) return;
        if (CurrentProject == "$/")
        {
            MessageBox.Show("禁止在根目录上传文件，请选择一个子项目。");
            return;
        }

        // 1. 弹出注释对话框 (复用之前的 InputDialog)
        _dialogService.Show("InputDialog", new DialogParameters { { "Title", "上传文件 - 签入注释" } }, async r =>
        {
            if (r.Result == ButtonResult.OK)
            {
                string comment = r.Parameters.GetValue<string>("Comment");
                IsBusy = true;
                int successCount = 0;

                foreach (var localPath in localFilePaths)
                {
                    // 2. 调用 SOS 命令：AddFile
                    // 注意：AddFile 需要本地路径和目标项目
                    var res = await _sosService.AddFileAsync(CurrentProject, localPath, log: comment);

                    if (res.Success)
                    {
                        successCount++;
                        LogService.Instance.AddLog("SosView", $"上传成功: {Path.GetFileName(localPath)}", "success");
                    }
                    else
                    {
                        LogService.Instance.AddLog("SosView", $"上传失败 [{Path.GetFileName(localPath)}]: {res.Error}", "error");
                    }
                }

                // 3. 上传完成后刷新
                if (successCount > 0)
                {
                    await RefreshLocalDbFolderAsync(CurrentProject); // 同步本地数据库
                    await LoadFileListAsync(); // 刷新 UI 列表
                }
                IsBusy = false;
            }
        });
    }

    private void ExecuteOpenSosGui()
    {
        try
        {
            // 1. 官方 GUI 目录来自配置的 SOS Home
            string? home = _sosService.Config.SosHome;
            if (string.IsNullOrWhiteSpace(home))
            {
                MessageBox.Show("未配置 SOS Home 目录。请在配置页填写 SOS 官方客户端安装目录后再试。");
                return;
            }

            // 2. 寻找官方客户端的可执行文件 (通常是 sos.exe)
            string guiPath = Path.Combine(home, "sos.exe");

            if (File.Exists(guiPath))
            {
                // 3. 启动进程，并尝试传入当前配置实现“自动登录”（如果 SOS 支持）
                Process.Start(new ProcessStartInfo(guiPath) { UseShellExecute = true });
                LogService.Instance.AddLog("SosView", "正在启动 SOS 官方客户端...", "info");
            }
            else
            {
                MessageBox.Show($"未在路径 [{guiPath}] 找到官方客户端。请检查安装。");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"启动失败: {ex.Message}");
        }
    }

    // 递归折叠：只针对已经加载过的节点
    private void CollapseNodeRecursive(SosProjectNode node)
    {
        node.IsExpanded = false;
        foreach (var child in node.Children)
            CollapseNodeRecursive(child);
    }

    // 递归展开：如果是懒加载节点，必须等待它加载完子项才能继续往深处展开
    private async Task ExpandRecursiveAsync(SosProjectNode node)
    {
        if (node == null || node.Name == "加载中...") return;

        // 1. 如果节点还没加载过，手动触发加载逻辑
        if (!node.IsExpanded)
        {
            node.IsExpanded = true;
            // 如果是懒加载节点且未加载，等待下载完成
            if (node.Children.Count == 1 && node.Children[0].Name == "加载中...")
            {
                await ExpandNodeAsync(node);
            }
        }

        // 2. 递归展开子项
        // 注意：这里要转成 List 避免在递归中集合被修改导致报错
        var children = node.Children.ToList();
        foreach (var child in children)
        {
            await ExpandRecursiveAsync(child);
        }
    }

    // 恢复 UI 节点的事件关联
    private void RestoreCallbacks(SosProjectNode node)
    {
        if (node == null) return;

        node.OnExpanded = async (n) => await ExpandNodeAsync(n);

        // 关键修复：因为是全量同步得到的树，我们明确知道哪些文件夹有子项，哪些没有。
        // 如果 node.Children 里面没有子节点（且不是占位符），就标记它加载完成。
        if (node.Children.Count == 0 || (node.Children.Count > 0 && node.Children.All(x => x.Name != "加载中...")))
        {
            node.MarkChildrenLoaded();
        }

        foreach (var child in node.Children)
        {
            RestoreCallbacks(child);
        }
    }

    // 2. 核心并行扫描逻辑
    /// <summary>
    /// 建/更新正文索引。慢是本质：SOS 协议没有服务器端搜索，每个文件都要 105 下载再本地解析，
    /// 所以只做增量——版本/签入日期没变的文件直接跳过，不必重新拉。
    /// </summary>
    private async Task OnBuildTextIndexAsync()
    {
        if (_textIndexService.IsRunning)
        {
            LogService.Instance.AddLog("SosView", "正文索引已经在跑了，等这一轮结束。", "notice");
            return;
        }

        if (!_dbService.TextIndexAvailable)
        {
            LogService.Instance.AddLog("SosView",
                "本地 SQLite 没有编译 FTS5，正文索引不可用（仍可按文件名搜）。", "error");
            return;
        }

        var progress = new Progress<string>(msg => LogService.Instance.AddLog("SosView", msg, "notice"));

        IsBusy = true;
        LogService.Instance.AddLog("SosView",
            "开始建正文索引：逐个下载并解析 Office/PDF/文本文件。首次较慢，之后只补变化的文件。", "notice");

        try
        {
            var report = await _textIndexService.BuildAsync(
                limit: 1000, force: false, budgetSeconds: 3600, log: progress);

            if (!report.Ok)
                LogService.Instance.AddLog("SosView", $"正文索引未完成：{report.Error}", "error");
            else
                LogService.Instance.AddLog("SosView",
                    $"正文索引结束：入库 {report.Indexed} 个（{report.Chars} 字），跳过（已最新）{report.Skipped} 个，"
                    + $"失败 {report.Failed} 个，清理失效 {report.Pruned} 个，耗时 {report.Seconds:F0} 秒。", "notice");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"正文索引异常：{ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task OnSyncCacheAsync111()
    {
        // 1. 防止重复进入
        if (IsScanningCache) return;

        // 2. 初始化状态与取消令牌
        IsScanningCache = true;
        _scannedFolderCount = 0;
        _searchCts = new CancellationTokenSource();
        _currentIgnoreList = _sosService.Config.GetIgnoreList();

        var allFilesBag = new ConcurrentBag<CachedFile>();
        // 创建一个完全脱离 UI 的后台根节点快照
        var rootSnapshot = new SosProjectNode { Name = "$/", FullPath = "$/", Level = 0 };

        LogService.Instance.AddLog("SosView", "开始同步服务器数据...", "notice");

        var stopwatch = Stopwatch.StartNew();

        try
        {
            // 核心：在 Task.Run 中执行全量扫描，不阻塞 UI 线程
            await Task.Run(async () =>
            {
                await BuildFullTreeInternalAsync(rootSnapshot, allFilesBag, _searchCts.Token);
            }, _searchCts.Token);

            // 3. 检查是否被用户中途取消
            if (_searchCts.Token.IsCancellationRequested)
            {
                LogService.Instance.AddLog("SosView", "同步已被用户取消", "warning");
                return;
            }

            // 4. 数据扁平化处理（准备写入数据库）
            var allFoldersList = new List<SosProjectNode>();
            FlattenTree(rootSnapshot, allFoldersList); // 将嵌套树拍平

            LogService.Instance.AddLog("SosView", $"扫描完成，共 {allFoldersList.Count} 个目录，{allFilesBag.Count} 个文件。正在保存至本地缓存...", "alert");

            // 5. 数据库异步持久化（使用批量事务）
            await _dbService.SaveFullIndexToDbAsync(allFoldersList, allFilesBag);

            // 6. 更新最后同步时间
            _lastSyncTime = DateTime.Now;
            _dbService.SetLastSyncTime(_lastSyncTime.Value);

            // 7. 【关键优化】：瞬间交换 UI 树
            // 此时才切回 UI 线程，一次性替换整个 ProjectTree，避免过程中的频繁重绘
            Application.Current.Dispatcher.Invoke(() =>
            {
                ProjectTree.Clear();
                // 递归恢复节点的回调委托（如展开事件）
                RestoreCallbacks(rootSnapshot);
                ProjectTree.Add(rootSnapshot);

                // 如果当前没有选中项，默认选中根节点
                if (SelectedProject == null)
                    rootSnapshot.IsSelected = true;
            });

            stopwatch.Stop();
            RaisePropertyChanged(nameof(LastSyncDisplay));
            LogService.Instance.AddLog("SosView", $"同步成功,耗时: {stopwatch.Elapsed.TotalSeconds:F1}s", "success");
        }
        catch (OperationCanceledException)
        {
            LogService.Instance.AddLog("SosView", "操作已取消", "warning");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"同步发生严重异常: {ex.Message}", "error");
            // 可以在这里提示用户检查网络或配置
        }
        finally
        {
            IsScanningCache = false;
            _searchCts?.Dispose();
            _searchCts = null;
        }
    }

    private async Task OnSyncCacheAsync()
    {
        // 1. 防止重复进入
        if (IsScanningCache) return;

        // 【开始同步】：通知主 Shell 变黄 (Syncing)
        PublishSosStatus(SosStatus.Syncing);


        // 2. 初始化状态与取消令牌
        IsScanningCache = true;
        _scannedFolderCount = 0;
        _searchCts = new CancellationTokenSource();
        _currentIgnoreList = _sosService.Config.GetIgnoreList();

        var stopwatch = Stopwatch.StartNew();
        LogService.Instance.AddLog("SosView", "开始全量同步所有配置的数据库...", "notice");

        try
        {
            // 3. 获取所有需要同步的数据库
            var targetDatabases = _sosService.Config.GetMultiActiveDatabases();
            if (targetDatabases.Count == 0)
            {
                string defaultDb = _sosService.Config.UsePath ? _sosService.Config.Database : _sosService.Config.Alias;
                if (!string.IsNullOrEmpty(defaultDb)) targetDatabases.Add(defaultDb);
            }

            // 4. 循环同步每一个数据库
            foreach (var dbId in targetDatabases)
            {
                if (_searchCts.Token.IsCancellationRequested) break;

                LogService.Instance.AddLog("SosView", $"正在同步数据库: {dbId}", "info");

                // 【关键】：切换到目标数据库的上下文
                Application.Current.Dispatcher.Invoke(() => SwitchDatabaseContext(dbId));

                var allFilesBag = new ConcurrentBag<CachedFile>();
                var rootSnapshot = new SosProjectNode { Name = "$/", FullPath = "$/", Level = 0, DbIdentifier = dbId };

                // ★★★ 2026-12-04：目录树**只拉一次**。
                //   实测（E1.数采网关 库，3399 节点）：GetProjectTree("$/") 一次返回的就是完整全树，
                //   与逐层拉取的总和逐个比对 missing=0 / extra=0。旧实现对每个目录各拉一次自己的子树，
                //   数据量是平方级的 —— $/02工作区 一个目录就有 2331 个后代，它的每个子目录又各传一遍。
                //   兜底：树里查不到的目录，递归时仍会单独拉一次（见 BuildFullTreeInternalAsync）。
                var treeIndex = await BuildTreeIndexAsync(_searchCts.Token);

                // 后台执行扫描，不阻塞 UI 线程
                await Task.Run(async () =>
                {
                    await BuildFullTreeInternalAsync(rootSnapshot, allFilesBag, _searchCts.Token, treeIndex);
                }, _searchCts.Token);

                if (_searchCts.Token.IsCancellationRequested) break;

                // 数据扁平化处理并写入当前激活的 SQLite 数据库
                var allFoldersList = new List<SosProjectNode>();
                FlattenTree(rootSnapshot, allFoldersList);

                LogService.Instance.AddLog("SosView", $"[{dbId}] 扫描完成：{allFoldersList.Count} 目录, {allFilesBag.Count} 文件。正在保存至缓存...", "alert");

                await _dbService.SaveFullIndexToDbAsync(allFoldersList, allFilesBag);

                // 更新该数据库的最后同步时间
                _dbService.SetLastSyncTime(DateTime.Now);
            }

            if (_searchCts.Token.IsCancellationRequested)
            {
                LogService.Instance.AddLog("SosView", "同步已被用户取消", "warning");
                return;
            }

            stopwatch.Stop();

            // 5. 同步全部完成后，重新加载左侧的多库项目树
            await LoadProjectTreeAsync();

            LogService.Instance.AddLog("SosView", $"全库同步完成, 耗时: {stopwatch.Elapsed.TotalSeconds:F1}s", "success");

            // 刷新最后同步时间的UI显示
            _lastSyncTime = DateTime.Now;
            RaisePropertyChanged(nameof(LastSyncDisplay));
        }
        catch (OperationCanceledException)
        {
            LogService.Instance.AddLog("SosView", "操作已取消", "warning");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"同步发生严重异常: {ex.Message}", "error");
        }
        finally
        {
            IsScanningCache = false;
            _searchCts?.Dispose();
            _searchCts = null;

            PublishSosStatus(IsConnected ? SosStatus.Connected : SosStatus.Disconnected);
        }
    }

    private SosProjectNode? FindNodeByPath(IEnumerable<SosProjectNode> nodes, string path)
    {
        foreach (var node in nodes)
        {
            if (node.FullPath == path) return node;
            var found = FindNodeByPath(node.Children, path);
            if (found != null) return found;
        }
        return null;
    }

    // 获取当前所有已展开节点的路径列表
    private HashSet<string> GetExpandedPaths(IEnumerable<SosProjectNode> nodes)
    {
        var expandedPaths = new HashSet<string>();
        foreach (var node in nodes)
        {
            if (node.IsExpanded)
            {
                expandedPaths.Add(node.FullPath);
                // 递归检查子节点
                var subPaths = GetExpandedPaths(node.Children);
                foreach (var p in subPaths) expandedPaths.Add(p);
            }
        }
        return expandedPaths;
    }

    // 递归恢复状态
    private void RestoreTreeState(IEnumerable<SosProjectNode> nodes, string selectedPath, HashSet<string> expandedPaths)
    {
        foreach (var node in nodes)
        {
            // 1. 恢复展开状态
            if (expandedPaths.Contains(node.FullPath))
            {
                node.IsExpanded = true;
            }

            // 2. 恢复选中状态
            if (node.FullPath == selectedPath)
            {
                node.IsSelected = true;
                // 重新挂载到 ViewModel 的 SelectedProject，防止引用丢失
                SelectedProject = node;
            }

            // 继续递归子节点
            if (node.Children.Any())
            {
                RestoreTreeState(node.Children, selectedPath, expandedPaths);
            }
        }
    }



    /// <summary>
    /// 判定当前路径是否在排除名单内
    /// </summary>
    private bool IsPathIgnored(string currentPath)
    {
        if (_currentIgnoreList == null || _currentIgnoreList.Count == 0) return false;

        // 规范化当前路径
        string normalized = currentPath.Replace('\\', '/').TrimEnd('/');

        foreach (var ignore in _currentIgnoreList)
        {
            // 模式 A：如果是以 $/ 开头的绝对路径 (如 $/Project/Temp)
            if (ignore.StartsWith("$/", StringComparison.OrdinalIgnoreCase))
            {
                // 完全匹配当前目录，或者当前目录是其子目录 (以 ignore + "/" 开头)
                if (normalized.Equals(ignore, StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith(ignore + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            // 模式 B：纯文件夹名称（如 bin / Temp / *工作区）
            else
            {
                // 只要当前路径的某一级目录名匹配，直接排除。
                // ★ 2026-12-04：支持 * 通配 —— 真实仓库里工作区叫 02工作区 / 09工作区（各库编号不同），
                //   精确写法要逐个列，漏一个就白扫几千个目录。写 *工作区 一条覆盖全部。
                var parts = normalized.Split('/');
                if (parts.Any(p => Core.Helpers.GlobMatch.IsMatch(ignore, p)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // 内部递归不再操作 UI
    /// <summary>
    /// 一次拉回整棵目录树，按「父路径 → 直接子项」分组（2026-12-04）。
    ///
    /// <para><b>为什么可以只拉一次</b>：实测 <c>GetProjectTree("$/")</c> 返回的就是完整全树
    /// （3399 节点，与逐层拉取的总和逐个比对 missing=0 / extra=0）。旧实现让每个目录各拉一次
    /// 自己的子树，而每次都只取直接子项 —— 传输量是平方级的。</para>
    ///
    /// <para>失败时返回空表，递归会自动退回"逐目录拉树"的老路径，不会漏目录。</para>
    /// </summary>
    private async Task<Dictionary<string, List<SosTreeNode>>> BuildTreeIndexAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, List<SosTreeNode>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var res = await _sosService.GetProjectTreeAsync("$/");
            if (res?.Success != true)
            {
                LogService.Instance.AddLog("SosView",
                    $"整棵目录树拉取失败（{res?.Error}），退回逐目录拉取", "warning");
                return map;
            }

            var nodes = res.DataAs<List<SosTreeNode>>() ?? new List<SosTreeNode>();
            foreach (var n in nodes)
            {
                if (string.IsNullOrEmpty(n.Parent)) continue;
                if (!map.TryGetValue(n.Parent, out var list))
                    map[n.Parent] = list = new List<SosTreeNode>();
                list.Add(n);
            }

            LogService.Instance.AddLog("SosView",
                $"目录树一次拉回 {nodes.Count} 个节点（{map.Count} 个父目录）", "info");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"整棵目录树拉取异常，退回逐目录拉取：{ex.Message}", "warning");
        }
        return map;
    }

    private async Task BuildFullTreeInternalAsync(
        SosProjectNode currentNode,
        ConcurrentBag<CachedFile> bag,
        CancellationToken ct,
        IReadOnlyDictionary<string, List<SosTreeNode>>? treeIndex = null)
    {
        // 1. 立即检查取消请求
        if (ct.IsCancellationRequested) return;

        // 2. 忽略名单快速判定
        //if (_currentIgnoreList != null && _currentIgnoreList.Any(ignore =>
        //    currentNode.FullPath.Equals(ignore, StringComparison.OrdinalIgnoreCase) ||
        //    currentNode.FullPath.StartsWith(ignore + "/", StringComparison.OrdinalIgnoreCase)))
        //{
        //    return;
        //}


        // 直接调用严谨的判定方法
        if (IsPathIgnored(currentNode.FullPath))
        {
            return;
        }

        SosCommandResult fileResult;
        SosCommandResult? treeResult = null;

        // 树里有没有这个目录：有 ⇒ 只拉文件清单（省掉一次请求 + 一整棵子树的传输）；
        // 没有 ⇒ 退回原来的"树 + 文件"双请求（服务端截断 / 权限差异时的兜底）
        bool treeInIndex = treeIndex != null && treeIndex.ContainsKey(currentNode.FullPath);

        // 3. 并发节流执行：信号量限制同时打开的 SOS 连接数
        await _semaphore.WaitAsync(ct);
        try
        {
            var fileTask = _sosService.GetFileListAsync(currentNode.FullPath);

            if (treeInIndex)
            {
                await fileTask;
                fileResult = fileTask.Result;
            }
            else
            {
                var treeTask = _sosService.GetProjectTreeAsync(currentNode.FullPath);
                await Task.WhenAll(fileTask, treeTask);
                fileResult = fileTask.Result;
                treeResult = treeTask.Result;
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"读取目录 [{currentNode.FullPath}] 失败: {ex.Message}", "error");
            return;
        }
        finally
        {
            _semaphore.Release();
        }

        // 4. 高速解析文件列表
        if (fileResult?.Success == true)
        {
            var files = ParseFileList(fileResult);
            foreach (var f in files)
            {
                bag.Add(new CachedFile
                {
                    FileName = f.FileName,
                    ParentPath = currentNode.FullPath,
                    Version = f.Version,
                    Date = f.CheckInDate
                });
            }
        }

        // 5. 递归处理子目录：使用并行任务加速
        var subFolders = treeInIndex
            ? treeIndex![currentNode.FullPath]
                .Select(n => new SosProjectNode
                {
                    Name = n.Name,
                    FullPath = currentNode.FullPath.TrimEnd('/') + "/" + n.Name,
                    Level = currentNode.Level + 1,
                    DbIdentifier = currentNode.DbIdentifier,
                })
                .ToList()
            : (treeResult?.Success == true
                ? ParseProjectTree(treeResult, currentNode.FullPath, currentNode.Level, currentNode.DbIdentifier)
                : new List<SosProjectNode>());

        {
            // 创建子任务列表
            var tasks = new List<Task>();
            foreach (var child in subFolders)
            {
                // 在后台树中建立关联
                currentNode.Children.Add(child);
                // 递归“下钻”
                tasks.Add(BuildFullTreeInternalAsync(child, bag, ct));
            }

            // 等待所有分支完成
            if (tasks.Count > 0)
            {
                await Task.WhenAll(tasks);
            }
        }

        // 6. 更新扫描计数（用于界面进度显示）
        Interlocked.Increment(ref _scannedFolderCount);
        if (_scannedFolderCount % 10 == 0)
        {
            LogService.Instance.AddLog("SosView", $"已同步 {_scannedFolderCount} 个目录...", "info");
        }
    }

    private void FlattenTree(SosProjectNode node, List<SosProjectNode> flatList)
    {
        if (node == null) return;

        // 检查是否已经添加过此路径，防止重复
        if (!flatList.Any(x => x.FullPath == node.FullPath))
        {
            flatList.Add(node);
        }

        foreach (var child in node.Children)
        {
            FlattenTree(child, flatList);
        }
    }

    private async Task ExecuteGlobalSearchByDb()
    {
        if (string.IsNullOrWhiteSpace(SearchText)) return;

        IsSearchResultsMode = true;
        FileList.Clear();
        IsBusy = true;

        try
        {
            // 直接从数据库查，5万行数据也只需 10ms
            var results = await _dbService.SearchFilesAsync(SearchText);

            foreach (var file in results)
            {
                FileList.Add(file);
            }
            RaisePropertyChanged(nameof(FileCountStatus));
        }
        finally { IsBusy = false; }
    }

    private async Task SearchFolderRecursiveAsync(string projectPath, string term, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;

        // 【优化 2】强制让行，给 UI 线程喘息的机会处理其他消息
        await Task.Yield();

        // 1. 获取当前文件夹下的所有文件
        var fileResult = await _sosService.GetFileListAsync(projectPath);
        if (fileResult.Success)
        {
            var allFiles = ParseFileList(fileResult);
            var matches = allFiles.Where(f => f.FileName.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();

            if (matches.Any())
            {
                // 【优化 3】使用 Background 优先级进行 BeginInvoke
                // 这确保了 UI 渲染（Render）和输入（Input）的优先级高于“添加文件”
                await System.Windows.Application.Current.Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() =>
                    {
                        foreach (var file in matches)
                        {
                            file.ParentPath = projectPath;
                            FileList.Add(file);
                        }
                    }));
            }
        }

        // 2. 获取子目录并递归
        var treeResult = await _sosService.GetProjectTreeAsync(projectPath);
        if (treeResult.Success)
        {
            var subFolders = ParseProjectTree(treeResult, projectPath, 0, _lastUsedId);
            foreach (var folder in subFolders)
            {
                if (token.IsCancellationRequested) break;
                // 递归调用
                await SearchFolderRecursiveAsync(folder.FullPath, term, token);
            }
        }
    }

    // 深度遍历方法：同时收集文件和构建树
    private async Task BuildFullTreeAndIndexAsync(SosProjectNode currentNode, ConcurrentBag<CachedFile> bag)
    {
        // 1. 忽略名单检查
        if (_currentIgnoreList != null && _currentIgnoreList.Any(ignore =>
            currentNode.FullPath.Equals(ignore, StringComparison.OrdinalIgnoreCase) ||
            currentNode.FullPath.StartsWith(ignore + "/", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        SosCommandResult fileResult;
        SosCommandResult treeResult;

        // --- 【核心修复】：信号量只锁定 IO 请求部分，执行完立刻释放 ---
        await _semaphore.WaitAsync();
        try
        {
            // 这里是真正的外部进程调用，需要限流
            fileResult = await _sosService.GetFileListAsync(currentNode.FullPath);
            treeResult = await _sosService.GetProjectTreeAsync(currentNode.FullPath);
        }
        finally
        {
            _semaphore.Release(); // ！！！执行完进程调用后立刻释放，不要等递归 ！！！
        }

        // 2. 解析文件
        if (fileResult.Success)
        {
            var files = ParseFileList(fileResult);
            foreach (var f in files)
            {
                bag.Add(new CachedFile
                {
                    FileName = f.FileName,
                    ParentPath = currentNode.FullPath,
                    Version = f.Version,
                    Date = f.CheckInDate
                });
            }
        }

        // 3. 处理子目录递归（此时不占用信号量名额）
        if (treeResult.Success)
        {
            var subFolders = ParseProjectTree(treeResult, currentNode.FullPath, currentNode.Level, currentNode.DbIdentifier);
            var tasks = new List<Task>();

            foreach (var child in subFolders.OrderBy(x => x.Name))
            {
                // UI 操作需要切回主线程，或者使用普通的 List 存储
                // 建议：在构建阶段先不直接 Add 到 ObservableCollection，
                // 或者使用 Dispatcher 异步添加
                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    currentNode.Children.Add(child);
                });

                tasks.Add(BuildFullTreeAndIndexAsync(child, bag));
            }

            if (tasks.Count > 0)
            {
                await Task.WhenAll(tasks); // 这里的等待是安全的，因为当前任务没占坑位
            }
        }

        Interlocked.Increment(ref _scannedFolderCount);
        // 没扫描 50 个文件夹在日志跳一下，让用户知道还没死机
        if (_scannedFolderCount % 10 == 0)
            LogService.Instance.AddLog("SosView", $"已扫描 {_scannedFolderCount} 个目录...", "info");
    }

    private async Task ScanFolderParallelAsync(string folderPath, ConcurrentBag<CachedFile> bag)
    {

        // 2. 核心判断：如果当前目录在忽略名单内，直接返回
        if (_currentIgnoreList != null && _currentIgnoreList.Any(ignore =>
            folderPath.Equals(ignore, StringComparison.OrdinalIgnoreCase) ||
            folderPath.StartsWith(ignore + "/", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }


        // 1. 获取当前文件夹文件
        await _semaphore.WaitAsync(); // 等待空闲槽位
        try
        {
            var fileResult = await _sosService.GetFileListAsync(folderPath);
            if (fileResult.Success)
            {
                var files = ParseFileList(fileResult);
                foreach (var f in files)
                {
                    bag.Add(new CachedFile
                    {
                        FileName = f.FileName,
                        ParentPath = folderPath,
                        Version = f.Version,
                        Date = f.CheckInDate
                    });
                }
            }
        }
        finally { _semaphore.Release(); }

        // 2. 获取子目录并“分身”扫描
        var treeResult = await _sosService.GetProjectTreeAsync(folderPath);
        if (treeResult.Success)
        {
            var subFolders = ParseProjectTree(treeResult, folderPath, 0, _lastUsedId);

            // 【关键】：并行启动子目录扫描任务
            var tasks = subFolders.Select(sub => ScanFolderParallelAsync(sub.FullPath, bag));
            await Task.WhenAll(tasks);
        }

        Interlocked.Increment(ref _scannedFolderCount);
        // 没扫描 50 个文件夹在日志跳一下，让用户知道还没死机
        if (_scannedFolderCount % 50 == 0)
            LogService.Instance.AddLog("SosView", $"已扫描 {_scannedFolderCount} 个目录...", "info");
    }

    // 递归遍历全库寻找同名文件
    private async Task TraverseTreeForLinksAsync(string currentPath, string targetFileName, ObservableCollection<string> linksList)
    {
        // A. 检查当前目录下是否有同名文件
        var fileResult = await _sosService.GetFileListAsync(currentPath);
        if (fileResult.Success)
        {
            // 结构化清单里直接找这个名字，不做文本包含判断
            var files = ParseFileList(fileResult);
            if (files.Any(f => f.FileName.Equals(targetFileName, StringComparison.OrdinalIgnoreCase)))
            {
                    // 找到了一个 Link，立即更新到 UI
                    System.Windows.Application.Current.Dispatcher.Invoke(() =>
                    {
                        if (!linksList.Contains(currentPath))
                            linksList.Add(currentPath);
                    });
            }
        }

        // B. 递归进入子目录
        var treeResult = await _sosService.GetProjectTreeAsync(currentPath);
        if (treeResult.Success)
        {
            var subFolders = ParseProjectTree(treeResult, currentPath, 0, _lastUsedId);
            foreach (var folder in subFolders)
            {
                await TraverseTreeForLinksAsync(folder.FullPath, targetFileName, linksList);
            }
        }
    }

    private async Task FindLinksFromDbAsync(string fileName, SosFileInfo info)
    {
        // 1. 直接从数据库查，不需要加载任何 JSON 文件
        var paths = await _dbService.GetFileLinksAsync(fileName);

        if (paths == null || paths.Count == 0)
        {
            // 如果数据库没搜到，可能是还没同步
            LogService.Instance.AddLog("SosView", "未在本地索引中找到该文件的其他链接，请确保已执行同步。", "notice");
            return;
        }

        // 2. 切回 UI 线程更新集合
        Application.Current.Dispatcher.Invoke(() =>
        {
            info.SharedPaths.Clear();

            foreach (var p in paths)
            {
                info.SharedPaths.Add(p);
            }
        });
    }

    private async Task SearchDirectoryRecursiveAsync(string projectPath, string term, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;

        // --- 关键修改 1：让出执行权，给 UI 线程重绘的机会 ---
        await Task.Yield();

        // 1. 获取文件 (在后台线程执行耗时操作)
        var fileResult = await Task.Run(() => _sosService.GetFileListAsync(projectPath), token);
        if (fileResult.Success)
        {
            var allFiles = ParseFileList(fileResult);
            var matches = allFiles.Where(f => f.FileName.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();

            if (matches.Any())
            {
                // --- 关键修改 2：使用 Background 优先级，不与用户交互抢占资源 ---
                await System.Windows.Application.Current.Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() =>
                    {
                        foreach (var file in matches)
                        {
                            file.ParentPath = projectPath;
                            FileList.Add(file);
                        }
                    }));
            }
        }

        // 2. 递归子目录
        var treeResult = await Task.Run(() => _sosService.GetProjectTreeAsync(projectPath), token);
        if (treeResult.Success)
        {
            var children = ParseProjectTree(treeResult, projectPath, 0, _lastUsedId);
            foreach (var folder in children)
            {
                if (token.IsCancellationRequested) break;
                await SearchDirectoryRecursiveAsync(folder.FullPath, term, token);
            }
        }
    }

    private async Task ExecuteGetSpecificVersionAsync(SosFileItem file, string version)
    {
        IsBusy = true;

        var res = await _sosService.GetFileAsync(file.ParentPath, file.FileName, _sosService.Config.SosWorkDir, version);

        if (res.Success)
        {
            // 【核心逻辑】：更新本地版本
            file.LocalVersion = version;

            // 比较：如果本地版本 < 远程版本，显示 Old
            if (int.Parse(file.LocalVersion) < int.Parse(file.Version))
                file.Status = SosFileStatus.Old;
            else
                file.Status = SosFileStatus.Normal;

            await _dbService.UpdateLocalVersionAsync(file.ParentPath, file.FileName, version);
            await LoadFileListAsync();

            LogService.Instance.AddLog("SosView", $"已获取 {file.FileName} 的版本: {version}", "success");
        }
        IsBusy = false;
    }

    /// <summary>
    /// 解析 108 的文件历史。
    ///
    /// 服务器响应体（2026-10-31 抓包实测）是**空行分块**，普通块 4 行：
    ///     版本号 / 用户 / 日期 / 签入备注
    /// 打了标签的块，第一行是标签名，后面才是版本号：
    ///     标签名 / 版本号 / 用户 / 日期 [ / 备注 ]
    ///
    /// 【这个方法是修过的】旧实现把普通块的第 4 行当成「动作」，
    /// 但协议里**根本没有动作字段** —— 那行就是签入备注。
    /// 症状是「操作」列显示 "add hello" 这种备注原文，而「注释」列永远空白。
    /// 现在备注归注释，动作只按「版本 1 = 新增 / 其余 = 签入 / 有标签名 = 打标签」
    /// 推断出来给图标用，不再假装它是服务器给的字段。
    ///
    /// 另外旧实现用 RemoveEmptyEntries 把空行删了再靠「下一行是不是数字」猜分段，
    /// 备注本身是纯数字时（"123"）就会断开 —— 现在保留空行、按空行切块，不再猜。
    /// </summary>
    /// <summary>
    /// 版本历史：直接取协议层解析好的行；标签块由协议层标出，不再靠「首行非数字」猜。
    /// </summary>
    private List<SosHistoryItem> ParseHistory(SosCommandResult res)
    {
        var list = new List<SosHistoryItem>();
        var rows = res?.DataAs<List<SosHistoryRow>>();
        if (rows == null) return list;

        foreach (var row in rows)
        {
            if (!int.TryParse(row.Version, out int verNum)) continue;
            bool isLabel = row.Label.Length > 0;

            list.Add(new SosHistoryItem
            {
                Version = row.Version,
                User = row.User,
                Date = FormatHistoryDate(row.Date),
                Comment = row.Note,
                IsLabel = isLabel,
                Action = isLabel
                    ? $"Labeled \"{row.Label}\""
                    : (verNum == 1 ? "Added" : "Checked in")
            });
        }
        return list;
    }

    // 辅助方法：统一日期格式 MM/DD/YYYY -> YYYY/MM/DD
    private string FormatHistoryDate(string rawDate)
    {
        if (DateTime.TryParse(rawDate, out DateTime dt))
            return dt.ToString("yyyy/MM/dd HH:mm");
        return rawDate;
    }

    private async Task ViewFileAsync(SosFileItem file)
    {
        if (file == null) return;

        string localPath = Path.Combine(workDir, file.FileName);

        // 调用 Windows 关联程序打开
        try
        {
            if (File.Exists(localPath))
            {
                Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
            }
            else
            {
                MessageBox.Show("本地文件不存在，请尝试重新获取。");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开文件: {ex.Message}");
        }
    }

    private async Task EditFileAsync(SosFileItem file)
    {
        if (file == null) return;
        EnsureWorkDir();

        string localPath = Path.Combine(workDir, file.FileName);

        // 编辑模式下的签出逻辑
        if (file.Status != SosFileStatus.CheckedOut)
        {
            if (MessageBox.Show($"签出文件 [{file.FileName}] 在工作区 {workDir} 中打开编辑",
                "编辑提示", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                IsBusy = true;
                var result = await _sosService.CheckOutFileAsync(CurrentProject, file.FileName, workDir);

                if (result.Success)
                {
                    // 【核心修复 1】：手动更新当前对象的状态，让 UI 立即产生视觉反馈（变黄/加勾）
                    file.Status = SosFileStatus.CheckedOut;
                    file.LockedBy = _sosService.Config.Name;

                    // 【核心修复 2】：调用 ViewModel 已有的刷新方法，重新加载整个列表以确保数据同步
                    await LoadFileListAsync();

                    LogService.Instance.AddLog("SosView", $"{file.FileName} 签出成功准备打开编辑", "success");
                }
                else
                {
                    MessageBox.Show($"签出失败: {result.Error}");
                    IsBusy = false;
                    return; // 签出失败则中断操作
                }
                IsBusy = false;
            }
        }

        // 3. 调用 Windows 关联程序打开
        try
        {
            if (File.Exists(localPath))
            {
                Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
            }
            else
            {
                MessageBox.Show("本地文件不存在，请尝试重新获取。");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开文件: {ex.Message}");
        }
    }

    // 统一的入口方法
    private async Task OpenFileAsync(SosFileItem file, string intent = "Ask")
    {
        if (file == null) return;

        // 1. 获取按键状态和配置状态
        bool isShiftDown = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        bool configAlwaysShow = _sosService.Config.AlwaysShowOpenDialog;

        // 2. 判定是否需要弹出对话框
        // 逻辑：(意图是询问 且 (配置为总是弹出 或 按下了Shift))
        if (intent == "Ask" && (configAlwaysShow || isShiftDown))
        {
            var p = new DialogParameters { { "FileName", file.FileName } };

            _dialogService.Show("ViewOrEditFileDialog", p, async r =>
            {
                if (r.Result == ButtonResult.OK)
                {
                    // 获取对话框结果
                    string mode = r.Parameters.GetValue<string>("Mode");
                    string editor = r.Parameters.GetValue<string>("EditorPath");
                    bool onlyShift = r.Parameters.GetValue<bool>("OnlyShowOnShift");

                    // 【关键】更新持久化配置：如果勾选了“仅Shift”，则 AlwaysShow 设为 false
                    _sosService.Config.AlwaysShowOpenDialog = !onlyShift;
                    // 保存配置到文件（假设你有 SaveConfig 方法）
                    _storageService.SaveAppConfig();

                    if (mode == "Edit") await ExecuteEditFlow(file, editor);
                    else await ExecuteViewFlow(file, editor);
                }
            });
        }
        else
        {
            // 3. 直接执行逻辑 (不弹窗的情况)
            // 如果是从右键菜单直接点的“编辑 (Edit)”，intent 会是 "Edit"
            // 如果配置关闭了弹窗且没按 Shift，默认 intent 为 "Ask"，此时我们执行默认的 "View"
            if (intent == "Edit")
                await ExecuteEditFlow(file, "");
            else
                await ExecuteViewFlow(file, "");
        }
    }

    private async Task ExecuteEditFlow(SosFileItem file, string customEditor)
    {
        // SOP: 如果没签出，先签出
        if (file.Status != SosFileStatus.CheckedOut)
        {
            await CheckOut(file);
        }

        // 签出没成（被别人锁着 / 服务器拒绝）就别再往下走 —— 否则会打开一份旧的本地副本，
        // 用户以为自己在编辑最新版，改完签入才发现内容对不上。
        if (file.Status != SosFileStatus.CheckedOut && file.Status != SosFileStatus.Edited)
        {
            LogService.Instance.AddLog("SosView",
                $"{file.FileName} 未签出成功，已取消编辑（当前状态：{file.Status}）", "error");
            return;
        }

        // 打开文件逻辑
        if (LaunchFile(file.FileName, customEditor))
            file.Status = SosFileStatus.Edited;
    }

    private async Task ExecuteViewFlow(SosFileItem file, string customEditor)
    {
        var wd = EnsureWorkDir();
        string localPath = Path.Combine(wd, file.FileName);

        if (!File.Exists(localPath))
        {
            var res = await _sosService.GetFileAsync(file.ParentPath, file.FileName, wd);
            if (!res.Success || !File.Exists(localPath))
            {
                ReportFileOpFailure($"获取 {file.FileName} 到工作区失败", res.Error, wd);
                return;
            }
        }

        LaunchFile(file.FileName, customEditor);
    }

    /// <summary>打开失败要说出来 —— 只写日志的话，用户看到的就是「点了没反应」</summary>
    private bool LaunchFile(string fileName, string customEditor)
    {
        string fullPath = Path.Combine(workDir, fileName);
        try
        {
            if (!File.Exists(fullPath))
            {
                MessageBox.Show($"工作区里没有 {fileName}：\n{fullPath}\n\n请先「获取最新版本」。",
                    "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            if (!string.IsNullOrEmpty(customEditor) && File.Exists(customEditor))
                Process.Start(customEditor, $"\"{fullPath}\"");
            else
                Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });

            return true;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"启动编辑器失败: {ex.Message}", "error");
            MessageBox.Show($"无法打开 {fileName}：\n{ex.Message}", "打开失败",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>
    /// 文件类操作失败的统一出口：日志 + 提示。工作区不可写时把原因和当前工作区一起说清楚，
    /// 否则用户只会看到一句「失败」，无从知道是盘符没了。
    /// </summary>
    private void ReportFileOpFailure(string action, string? detail, string? wd)
    {
        var workDirHint = SosWorkDirResolver.IsUsable(wd)
            ? ""
            : $"\n\n工作区当前不可写：{wd}\n（右键项目树 →「设置工作区」换一个本地目录）";

        var msg = $"{action}{(string.IsNullOrWhiteSpace(detail) ? "" : "：" + detail)}{workDirHint}";
        LogService.Instance.AddLog("SosView", msg.Replace("\n", " "), "error");
        MessageBox.Show(msg, "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private string FormatSize(long bytes) => $"{bytes:N0} bytes";

    // 3. 核心执行逻辑
    private async Task OnShowInfoAsync(SosFileItem file)
    {
        if (file == null) return;

        IsBusy = true;
        // 线协议 112：版本/日期/锁定人都在响应头里
        var result = await _sosService.GetFileInfoAsync(file.ParentPath, file.FileName);
        IsBusy = false;

        if (result.Success)
        {
            // A. 解析服务器返回的远程信息
            var info = ParseFileInfoOutput(result);
            info.Name = file.FileName;
            info.Project = file.ParentPath; // 强制设置项目路径


            // 2. 异步启动“全库搜 Links”任务
            // 我们不等待它结束，让它在后台慢慢搜，搜到一个就在弹窗里出一个

            //_ = FindAllLinksInBackgroudAsync(file.FileName, info.SharedPaths);

            _ = FindLinksFromDbAsync(file.FileName, info); // 直接从缓存中获取 Links，速度快且不会阻塞 UI



            // B. 获取本地副本真实信息 (解决 Size 0 bytes 问题)
            string localPath = Path.Combine(workDir, file.FileName);

            if (File.Exists(localPath))
            {
                var localInfo = new FileInfo(localPath);
                info.LocalSize = FormatSize(localInfo.Length);
                info.LocalDate = localInfo.LastWriteTime.ToString("yyyy/MM/dd HH:mm:ss");
                info.LocalVersion = file.Version; // 通常本地与服务器版本一致

                // 2. 智能推断远程大小 (核心逻辑)
                if (info.Version == info.LocalVersion)
                {
                    // 如果版本一致，服务器端的大小必定等于本地大小
                    info.Size = info.LocalSize;
                }
                else
                {
                    // 如果版本不一致，说明服务器有更新，大小未知
                    info.Size = "(Get latest to see size)";
                }
            }
            else
            {
                info.LocalDate = "--";
                info.LocalVersion = "--";
                info.Size = "Unknown";
            }

            // C. 额外信息补充 (如果已签出)
            if (file.Status != SosFileStatus.Normal)
            {
                info.CheckedOutBy = file.LockedBy;
                info.Comment = "Check out for modification."; // 或从详细历史中提取
            }

            if (file.Status == SosFileStatus.Normal && string.IsNullOrEmpty(info.CheckedOutBy))
            {
                info.CheckedOutBy = ""; // 这会触发 IsCheckedOut 为 False
            }
            var p = new DialogParameters { { "Info", info } };
            // D. 弹出对话框
            _dialogService.Show("FileInfoDialog",p,null);
        }
    }

    // 4. 解析器：处理 SOS 这种每行一个字段的输出
    /// <summary>文件信息：205 的版本/日期/锁定人都在响应头里，协议层已取好</summary>
    private SosFileInfo ParseFileInfoOutput(SosCommandResult res)
    {
        var info = new SosFileInfo { Type = "Binary", Size = "Unknown" };
        var row = res?.DataAs<SosFileInfoRow>();
        if (row == null) return info;

        info.Version = row.Version;
        info.Date = DateTime.TryParse(row.Date, out DateTime dt)
            ? dt.ToString("yyyy/MM/dd HH:mm:ss")
            : row.Date;
        info.CheckedOutBy = row.LockedBy;
        return info;
    }

    // --- 新建文件夹逻辑 ---
    private async Task OnCreateFolderAsync(SosProjectNode parentNode)
    {
        if (parentNode == null) return;

        string folderName = Microsoft.VisualBasic.Interaction.InputBox(
            $"在 [{parentNode.Name}] 下新建文件夹:", "新建文件夹", "");

        if (string.IsNullOrWhiteSpace(folderName)) return;

        IsBusy = true;
        // 拼接路径：处理根目录 $/ 的特殊情况
        string separator = parentNode.FullPath.EndsWith("/") ? "" : "/";
        string newFolderPath = $"{parentNode.FullPath}{separator}{folderName}";

        var result = await _sosService.CreateProjectAsync(newFolderPath);

        if (result.Success)
        {
            LogService.Instance.AddLog("SosView", $"文件夹创建成功: {folderName}", "info");
            // 关键：为了看到新文件夹，需要重新加载该节点的子项
            parentNode.Children.Clear();
            parentNode.MarkChildrenLoaded(); // 强制重置加载标记
            await ExpandNodeAsync(parentNode); // 重新触发加载
        }
        else
        {
            MessageBox.Show($"创建失败: {result.Error}");
        }
        IsBusy = false;
    }

    // ================= 项目树（文件夹）级别的动作 =================
    //
    // 命令层（SosCommandService）这些能力一直都有，缺的只是 UI 入口。
    // 每个方法都自带结果反馈：成功写日志，失败写 StatusMessage / 日志，
    // 不用 MessageBox 顶在前面（那是主界面，弹窗会挡住 WebView2 的消息泵）。

    /// <summary>已删除文件（回收站）。弹独立窗口，因为回收站是项目级的，不是某个文件的属性。</summary>
    private void ShowDeletedFiles(SosProjectNode node)
    {
        if (node == null) return;

        var p = new DialogParameters { { "Project", node.FullPath } };
        _dialogService.Show("DeletedFilesDialog", p, r => { });
    }

    /// <summary>项目级历史（117）。体是「项目 / 用户 / 日期」三行一块，没有版本号和备注。</summary>
    private async Task ShowProjectHistoryAsync(SosProjectNode node)
    {
        if (node == null) return;

        IsBusy = true;
        var res = await _sosService.GetProjectHistoryAsync(node.FullPath);
        IsBusy = false;

        if (!res.Success)
        {
            LogService.Instance.AddLog("SosView", $"读取项目历史失败：{res.Error}", "error");
            return;
        }

        var rows = res.DataAs<List<SosProjectHistoryRow>>() ?? new List<SosProjectHistoryRow>();
        if (rows.Count == 0)
        {
            LogService.Instance.AddLog("SosView", $"{node.FullPath} 没有项目级历史记录", "info");
            return;
        }

        // 项目历史只有三列，没有可点开的版本，所以直接摊在日志里而不是再开一个窗口
        LogService.Instance.AddLog("SosView",
            $"{node.FullPath} 项目历史 {rows.Count} 条：", "info");
        foreach (var r in rows.Take(50))
            LogService.Instance.AddLog("SosView", $"  {r.Date}  {r.User}  {r.Project}", "info");
    }

    /// <summary>
    /// 项目级 diff 概览：只比「本地有没有这一份」，不取文件内容 —— 所以很快。
    /// 逐行对比请对具体文件点「显示 diff」（那条会真的把两个版本取下来做行级比对）。
    /// 之所以不做成"整项目逐文件拉下来比"，是因为一个项目几十上百个文件，
    /// 那样点一下要等几分钟，比不做还糟。
    /// </summary>
    private async Task ShowProjectDiffAsync(SosProjectNode node)
    {
        if (node == null) return;

        IsBusy = true;
        var res = await _sosService.GetFileListAsync(node.FullPath);
        IsBusy = false;

        if (!res.Success)
        {
            LogService.Instance.AddLog("SosView", $"读取 {node.FullPath} 文件清单失败：{res.Error}", "error");
            return;
        }

        var rows = ParseFileList(res);
        var missing = new List<string>();
        int local = 0;

        foreach (var f in rows)
        {
            if (File.Exists(Path.Combine(workDir, f.FileName))) local++;
            else missing.Add(f.FileName);
        }

        LogService.Instance.AddLog("SosView",
            $"{node.FullPath} 差异概览：服务器 {rows.Count} 个，本地已有 {local} 个，"
            + $"本地缺 {missing.Count} 个", "info");

        foreach (var name in missing.Take(20))
            LogService.Instance.AddLog("SosView", $"  本地缺：{name}", "info");
        if (missing.Count > 20)
            LogService.Instance.AddLog("SosView", $"  …还有 {missing.Count - 20} 个没列出来", "info");

        LogService.Instance.AddLog("SosView",
            "要逐行看差异，在右侧文件列表里对具体文件点「显示差异」", "info");
    }

    // ================= 单文件 diff =================
    //
    // 项目级「显示差异」只比「工作区里有没有这一份」，很快但不看内容；
    // 逐行对比是这一条：服务器那份先落临时目录（105 是直接覆盖写入的，绝不能写进工作区），
    // 两边都读成文本再交给 DiffDialog 算行级红绿。
    // 二进制格式（.docx/.xlsx/.pdf…）不做假 diff —— 说清原因，再把两份各自用系统默认程序打开。

    /// <summary>能按行比对的文本扩展名；不在这里的一律当二进制处理（与历史窗口保持同一张表）</summary>
    private static readonly HashSet<string> DiffTextExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "", ".txt", ".md", ".markdown", ".csv", ".log", ".json", ".xml", ".ini", ".cfg",
        ".yaml", ".yml", ".cs", ".py", ".js", ".ts", ".sql", ".html", ".htm",
        ".bat", ".cmd", ".ps1", ".sh", ".java", ".cpp", ".c", ".h", ".xaml", ".config",
    };

    private async Task ShowFileDiffAsync(SosFileItem file)
    {
        if (file == null) return;
        EnsureWorkDir();

        string project = string.IsNullOrWhiteSpace(file.ParentPath) ? CurrentProject : file.ParentPath;
        string localPath = Path.Combine(_sosService.Config.SosWorkDir, file.FileName);

        // 工作区里都没有，比出来只会是「整篇新增」，没有信息量 —— 先说清楚要先取一份
        if (!File.Exists(localPath))
        {
            LogService.Instance.AddLog("SosView",
                $"工作区里没有 {file.FileName}，先「获取最新版本」把本地那份取下来再比较", "notice");
            return;
        }

        CleanOldDiffTemp();
        string tempDir = Path.Combine(Path.GetTempPath(), "SosDiff", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string remotePath = Path.Combine(tempDir, file.FileName);

        IsBusy = true;
        SosCommandResult res = await _sosService.GetFileAsync(project, file.FileName, tempDir);
        IsBusy = false;

        if (!res.Success)
        {
            LogService.Instance.AddLog("SosView", $"取服务器最新版失败：{res.Error}", "error");
            TryDeleteDir(tempDir);
            return;
        }

        string ext = Path.GetExtension(file.FileName);
        if (!DiffTextExts.Contains(ext))
        {
            // 已经交给外部程序打开的文件删不掉，这份临时目录留着；下次比对前会清旧的
            LogService.Instance.AddLog("SosView",
                $"{ext} 是二进制格式，没有可比较的文本行；已分别打开工作区那份和服务器最新版", "notice");
            try
            {
                Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
                Process.Start(new ProcessStartInfo(remotePath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("SosView", $"打开文件失败：{ex.Message}", "error");
            }
            return;
        }

        try
        {
            string left = TextFileReader.Read(localPath);
            string right = TextFileReader.Read(remotePath);
            var li = new FileInfo(localPath);

            var p = new DialogParameters
            {
                { "LocalContent", left },
                { "RemoteContent", right },
                { "LeftTitle", $"工作区：{file.FileName}（{li.LastWriteTime:MM-dd HH:mm}）" },
                { "RightTitle", $"服务器：v{(string.IsNullOrWhiteSpace(file.Version) ? "?" : file.Version)}" },
            };

            _dialogService.ShowDialog("DiffDialog", p);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"比对失败：{ex.Message}", "error");
        }
        finally
        {
            // 内容已经读进内存，临时文件可以走了
            TryDeleteDir(tempDir);
        }
    }

    /// <summary>删临时目录，删不掉就算了（可能还被别的程序占着）</summary>
    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch
        {
            // 临时目录清理失败不影响比对结果，不记日志也不弹窗
        }
    }

    /// <summary>清掉两天前的比对临时目录：二进制那条约完不会自己删</summary>
    private static void CleanOldDiffTemp()
    {
        try
        {
            string root = Path.Combine(Path.GetTempPath(), "SosDiff");
            if (!Directory.Exists(root)) return;

            foreach (string d in Directory.GetDirectories(root))
            {
                try
                {
                    if (Directory.GetLastWriteTime(d) < DateTime.Now.AddDays(-2))
                        Directory.Delete(d, true);
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>项目属性：项目路径 / 文件数 / 本地工作区，以及这个项目里有哪些文件被人锁着。</summary>
    private async Task ShowProjectInfoAsync(SosProjectNode node)
    {
        if (node == null) return;

        IsBusy = true;
        var res = await _sosService.GetFileListAsync(node.FullPath);
        IsBusy = false;

        if (!res.Success)
        {
            LogService.Instance.AddLog("SosView", $"读取 {node.FullPath} 属性失败：{res.Error}", "error");
            return;
        }

        var rows = ParseFileList(res);
        int locked = rows.Count(f => f.Status == SosFileStatus.CheckByOther
                                     || f.Status == SosFileStatus.CheckedOut);

        LogService.Instance.AddLog("SosView", "项目属性", "info");
        LogService.Instance.AddLog("SosView", $"  项目：{node.FullPath}");
        LogService.Instance.AddLog("SosView", $"  本级文件：{rows.Count} 个，其中被签出 {locked} 个");
        LogService.Instance.AddLog("SosView", $"  工作区：{workDir}");
    }

    /// <summary>
    /// 设置工作区。WPF 这一版是**单工作区**模型（所有项目平铺在同一个本地目录，
    /// 不像 pbc-tool 那样每个项目一个落点），所以这里改的是全局 SosWorkDir。
    /// </summary>
    private void OnSetWorkDir(SosProjectNode node)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择工作区目录（获取最新版的文件会落到这里）",
            InitialDirectory = Directory.Exists(workDir) ? workDir : "",
            Multiselect = false,
        };

        if (dlg.ShowDialog() != true) return;

        workDir = dlg.FolderName;
        _sosService.Config.SosWorkDir = workDir;
        // 只留一个真源：SaveAppConfig 序列化的是 ConfigModel，这里把它钉到刚改的那份对象上，
        // 避免再次出现「界面改了、盘上没变」。
        _storageService.ConfigModel.SosConfig = _sosService.Config;
        _storageService.SaveAppConfig("SOS 工作区");

        LogService.Instance.AddLog("SosView", $"工作区已设为 {workDir}", "info");
    }

    /// <summary>浏览工作区：在本机文件管理器里打开</summary>
    private void OnBrowseWorkDir(SosProjectNode node)
    {
        try
        {
            if (!Directory.Exists(workDir)) Directory.CreateDirectory(workDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{workDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"打开工作区失败：{ex.Message}", "error");
        }
    }

    /// <summary>获取最新版（整项目，非递归 —— 递归会顺带把子项目全拉下来，太大了）</summary>
    private async Task OnGetProjectLatestAsync(SosProjectNode node)
    {
        if (node == null) return;

        IsBusy = true;
        LogService.Instance.AddLog("SosView", $"开始获取 {node.FullPath} 的最新版到 {workDir}", "notice");
        var res = await _sosService.GetProjectAsync(node.FullPath, workDir);
        IsBusy = false;

        LogService.Instance.AddLog("SosView",
            res.Success ? $"{node.FullPath} 获取完成" : $"获取失败：{res.Error}",
            res.Success ? "success" : "error");

        await LoadFileListAsync();
    }

    private async Task OnProjectCheckOutAsync(SosProjectNode node)
    {
        if (node == null) return;

        IsBusy = true;
        LogService.Instance.AddLog("SosView", $"开始签出 {node.FullPath}", "notice");
        var res = await _sosService.CheckOutProjectAsync(node.FullPath, workDir, recursive: true);
        IsBusy = false;

        // 命令层会把「成功 N 个 / 跳过 M 个」写在输出里，原样带到日志，别自己另编一句
        foreach (var line in SplitLines(res.Output).Take(200))
            LogService.Instance.AddLog("SosView", "  " + line, "info");
        if (!res.Success)
            LogService.Instance.AddLog("SosView", $"签出失败：{res.Error}", "error");

        await LoadFileListAsync();
    }

    private async Task OnProjectCheckInAsync(SosProjectNode node)
    {
        if (node == null) return;

        IsBusy = true;
        LogService.Instance.AddLog("SosView", $"开始签入 {node.FullPath}", "notice");
        var res = await _sosService.CheckInProjectAsync(node.FullPath, workDir, recursive: true);
        IsBusy = false;

        foreach (var line in SplitLines(res.Output).Take(200))
            LogService.Instance.AddLog("SosView", "  " + line, "info");
        if (!res.Success)
            LogService.Instance.AddLog("SosView", $"签入失败：{res.Error}", "error");

        await LoadFileListAsync();
    }

    private async Task OnProjectUndoCheckOutAsync(SosProjectNode node)
    {
        if (node == null) return;

        IsBusy = true;
        LogService.Instance.AddLog("SosView", $"开始取消签出 {node.FullPath}", "notice");
        var res = await _sosService.UndoProjectCheckoutAsync(node.FullPath, workDir, recursive: true);
        IsBusy = false;

        foreach (var line in SplitLines(res.Output).Take(200))
            LogService.Instance.AddLog("SosView", "  " + line, "info");
        if (!res.Success)
            LogService.Instance.AddLog("SosView", $"取消签出失败：{res.Error}", "error");

        await LoadFileListAsync();
    }

    private static IEnumerable<string> SplitLines(string? text)
        => (text ?? "").Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                       .Select(x => x.Trim())
                       .Where(x => x.Length > 0);

    /// <summary>
    /// 屏蔽 / 取消屏蔽项目（SourceOffSite 的 Cloak Project）。
    ///
    /// 和官方客户端一样是**本地状态**：只写 %APPDATA%\TestStudio\sos-cloak.json，
    /// 不发任何协议帧（测试服实测 1~198 号指令里没有这一条，详见 SosCloakStore 的注释）。
    /// 屏蔽后「取最新版 / 签出 / 签入 / 取消签出 / 显示差异」这类递归操作会整体跳过它及其子树，
    /// 直接选中它自己再做单次操作仍照常。
    /// </summary>
    private void OnToggleCloak(SosProjectNode node)
    {
        if (node == null) return;

        if (node.FullPath == "$/")
        {
            LogService.Instance.AddLog("SosView", "根项目不能屏蔽（屏蔽 $/ 等于什么都不做）", "notice");
            return;
        }

        var cloaked = Core.Services.SosCloakStore.Toggle(node.FullPath);
        node.IsCloaked = cloaked;   // 立刻反映到灰度与菜单文案，不必重载整棵树

        LogService.Instance.AddLog("SosView",
            cloaked
                ? $"已屏蔽 {node.FullPath}：取最新版 / 签出 / 签入 这类递归操作会跳过它（只影响本机）"
                : $"已取消屏蔽 {node.FullPath}",
            "success");
    }

    private async Task OnDeleteAsync(object item)
    {
        if (item == null) return;

        string path = "";
        string? fileName = null;
        string displayName = "";
        bool isFolder = false;

        // 1. 提取路径信息
        if (item is SosFileItem file)
        {
            path = file.ParentPath;
            fileName = file.FileName;
            displayName = file.FileName;
        }
        else if (item is SosProjectNode node)
        {
            if (node.FullPath == "$/") return; // 禁止删除根目录
            path = node.FullPath;
            displayName = node.Name;
            isFolder = true;
        }

        // 2. 获取当前的永久删除设置
        bool isPermanent = _sosService.Config.IsPermanent;

        // 3. 安全确认弹窗 (根据是否永久删除，改变提示文字)
        string warningMsg = isPermanent
            ? $"【警告】您已开启永久删除！\n确定要从服务器彻底销毁 [{displayName}] 吗？此操作不可恢复！"
            : $"确定要将 [{displayName}] 放入回收站吗？";

        var confirm = MessageBox.Show(warningMsg, "确认删除",
            MessageBoxButton.YesNo,
            isPermanent ? MessageBoxImage.Error : MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        // 4. 执行删除
        IsBusy = true;
        var result = await _sosService.DeleteAsync(path, fileName, isPermanent);

        if (result.Success)
        {
            LogService.Instance.AddLog("SosView", $"{(isPermanent ? "永久销毁" : "逻辑删除")}成功: {displayName}", "success");

            // 5. 刷新 UI
            if (isFolder)
                await LoadProjectTreeAsync(); // 文件夹删了，刷新树
            else
                await LoadFileListAsync();    // 文件删了，刷新列表
        }
        else
        {
            MessageBox.Show($"删除失败: {result.Error}");
        }
        IsBusy = false;
    }

    // --- 文件共享逻辑 ---
    private async Task OnShareFile(SosProjectNode node)
    {
        if (node == null) return;

        var p = new DialogParameters { { "TargetProject", node.FullPath } };

        _dialogService.Show("ShareFileDialog", p, async r =>
        {
            // 1. 必须首先检查 Result 是否为 OK
            // 2. 检查 Parameters 是否不为 null
            if (r.Result == ButtonResult.OK && r.Parameters != null)
            {
                // 3. 使用 GetValue 获取集合
                var files = r.Parameters.GetValue<List<SosFileItem>>("Files");

                // 4. 【核心修复】检查 files 集合本身是否为 null
                if (files != null && files.Count > 0)
                {
                    IsBusy = true;
                    try
                    {
                        int count = 1;
                        foreach (var file in files)
                        {
                            // 再次检查 file 内部属性防止二次异常
                            if (file != null && !string.IsNullOrEmpty(file.FileName))
                            {
                                LogService.Instance.AddLog("SosView", $"正在处理第 {count++}/{files.Count} 个文件...", "info");
                                await _sosService.ShareFileAsync(file.ParentPath, file.FileName, node.FullPath);
                            }
                        }
                        // 操作完成后刷新当前列表
                        await LoadFileListAsync();
                    }
                    catch (Exception ex)
                    {
                        LogService.Instance.AddLog("SosView", $"共享操作异常: {ex.Message}", "error");
                    }
                    finally
                    {
                        IsBusy = false;
                    }
                }
                else
                {
                    LogService.Instance.AddLog("SosView", "未选择任何文件进行共享", "notice");
                }
            }
        });
    }

    private async Task OnShareFileAsync(SosFileItem file)
    {
        if (file == null) return;

        // 获取目标项目路径
        string shareToPath = Microsoft.VisualBasic.Interaction.InputBox(
            $"将文件 [{file.FileName}] 共享至 (输入目标项目路径):", "文件共享", "$/");

        if (string.IsNullOrWhiteSpace(shareToPath)) return;

        IsBusy = true;
        // 调用 ShareFileAsync (SourceProject, FileName, TargetProject)
        var result = await _sosService.ShareFileAsync(CurrentProject, file.FileName, shareToPath);

        if (result.Success)
        {
            _eventAggregator.GetEvent<CommandExecutedEvent>().Publish(result);
        }
        else
        {
            LogService.Instance.AddLog("SosView", $"共享失败: {result.Error}", "error");

        }
        IsBusy = false;
    }

    private void ExecuteOpenUploadDialog(SosProjectNode node)
    {
        if (node == null) return;

        // 1. 准备参数，传入目标 SOS 路径
        var p = new DialogParameters { { "TargetProject", node.FullPath } };

        // 2. 调起弹窗
        _dialogService.Show("UploadFile", p, async r =>
        {
            if (r.Result == ButtonResult.OK)
            {
                // 如果上传成功，刷新当前项目的文件列表
                LogService.Instance.AddLog("SosView", "批量上传任务已完成", "success");

                // 确保如果当前就在选中的目录下，刷新显示
                if (CurrentProject == node.FullPath)
                {
                    await LoadFileListAsync();
                    await RefreshLocalDbFolderAsync(node.FullPath); // 同步本地 SQLite
                }
            }
        });
    }

    // 统一处理右键菜单文件操作
    private async Task ExecuteRenameAsync(object item)
    {
        if (item == null) return;

        string oldName = "";
        string fullPath = "";
        bool isFolder = false;

        // 1. 根据类型提取信息
        if (item is SosFileItem file)
        {
            oldName = file.FileName;
            // 拼接文件的完整路径
            string separator = CurrentProject.EndsWith("/") ? "" : "/";
            fullPath = $"{CurrentProject}{separator}{oldName}";
            isFolder = false;
        }
        else if (item is SosProjectNode node)
        {
            oldName = node.Name;
            fullPath = node.FullPath; // 文件夹本身就存了 FullPath
            isFolder = true;
        }

        if (string.IsNullOrEmpty(fullPath)) return;

        // 2. 获取新名称
        string newName = Microsoft.VisualBasic.Interaction.InputBox(
            $"请输入 [{(isFolder ? "文件夹" : "文件")}] 的新名称:",
            "重命名",
            oldName);

        if (string.IsNullOrWhiteSpace(newName) || newName == oldName) return;

        IsBusy = true;

        // 3. 执行重命名 (调用之前修改过的通用 RenameAsync)
        var result = await _sosService.RenameAsync(fullPath, newName);

        if (result.Success)
        {
            LogService.Instance.AddLog("SosView", $"重命名成功: {newName}", "info");

            // 4. 刷新界面
            if (isFolder)
            {
                // 如果是文件夹重命名，刷新左侧项目树
                await LoadProjectTreeAsync();
            }
            else
            {
                // 如果是文件重命名，刷新右侧文件列表
                await LoadFileListAsync();
            }
        }
        else
        {
            // 显示错误提示 (利用之前集成的错误码)
            LogService.Instance.AddLog("SosView", $"重命名失败: {result.Error}", "error");

        }

        IsBusy = false;
    }

    // 检查并确保工作区配置
    /// <summary>
    /// 落盘前的闸门：返回一个**确定可写**的工作区目录，不可用就回退并回写配置。
    /// <para>以前这里直接 <c>Directory.CreateDirectory(配置值)</c>：配置指向一个不存在的盘
    /// （默认 <c>D:\SosWorkDir</c>，而现场机器常常没有 D 盘）时直接抛
    /// <c>DirectoryNotFoundException</c>，异常被调用方的 catch 吞掉，界面上就是「点了没反应」。</para>
    /// </summary>
    private string EnsureWorkDir()
    {
        var resolved = SosWorkDirResolver.Resolve(_sosService.Config.SosWorkDir, out var note);

        if (note != null)
        {
            LogService.Instance.AddLog("SosView", note, "error");
            _sosService.Config.SosWorkDir = resolved;
            try { _storageService.SaveAppConfig(); } catch { /* 落盘失败不影响本次操作 */ }
        }

        workDir = resolved;
        return resolved;
    }

    // 修改文件只读/可写属性
    private void SetFileReadOnly(string fileName, bool isReadOnly)
    {
        string path = Path.Combine(_sosService.Config.SosWorkDir, fileName);
        if (!File.Exists(path)) return;

        var attributes = File.GetAttributes(path);
        if (isReadOnly)
            File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
        else
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
    }

    private async Task CheckOut(SosFileItem file)
    {
        if (file == null) return;
        IsBusy = true;

        try
        {
            EnsureWorkDir();
            var project = string.IsNullOrWhiteSpace(file.ParentPath) ? CurrentProject : file.ParentPath;
            SosCommandResult result = await _sosService.CheckOutFileAsync(project, file.FileName, workDir);

            if (result != null)
            {
                _eventAggregator.GetEvent<CommandExecutedEvent>().Publish(result);

                if (result.Success)
                {

                    // 关键逻辑：操作成功后，立即更新本地模型属性

                    file.Status = SosFileStatus.CheckedOut;
                    file.LockedBy = _sosService.Config.Name; // 显示为当前登录用户

                    // 关键：通知所有关联该 Item 的命令刷新 CanExecute 状态
                    CheckOutCommand.RaiseCanExecuteChanged();

                    LogService.Instance.AddLog("SosView", $"文件 {file.FileName} 签出成功", "info");

                    // 操作成功后，立即触发局部同步
                    // 这样数据库里的 Version、Date 或者是新增的文件就能立刻被搜索到
                    await RefreshLocalDbFolderAsync(project);

                    await LoadFileListAsync();
                }
                else
                {
                    // 之前的实现在这里什么都不做：签出失败（410 被别人锁着、工作区不可写…）
                    // 只在界面上表现为「点了没反应」。
                    ReportFileOpFailure($"签出 {file.FileName} 失败", result.Error, workDir);
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"文件 {file.FileName} 签出异常: {ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CheckIn(SosFileItem file)
    {
        if (file == null) return;

        // 1. 弹出签入对话框
        var p = new DialogParameters { { "FileName", file.FileName } };

        _dialogService.Show("CheckInDialog", p, async r =>
        {
            if (r.Result == ButtonResult.OK)
            {
                // 2. 提取用户选择的参数
                bool keepCheckedOut = r.Parameters.GetValue<bool>("KeepCheckedOut");
                bool removeLocal = r.Parameters.GetValue<bool>("RemoveLocalCopy");
                string comment = r.Parameters.GetValue<string>("Comment");

                IsBusy = true;
                try
                {
                    // 3. 执行 SOS 签入命令 (传入注释)
                    // 注意：如果你的服务支持 KeepCheckedOut (-keep) 参数，请在 CheckInFileAsync 中添加
                    var project = string.IsNullOrWhiteSpace(file.ParentPath) ? CurrentProject : file.ParentPath;
                    var result = await _sosService.CheckInFileAsync(project, file.FileName, workDir, comment);

                    if (result.Success)
                    {
                        string localPath = Path.Combine(_sosService.Config.SosWorkDir, file.FileName);

                        // 4. 后续处理 A：根据 SOP，如果不保留签出，则恢复为只读
                        if (!keepCheckedOut)
                        {
                            SetFileReadOnly(file.FileName, true);
                            file.LockedBy = "";
                            file.Status = SosFileStatus.Normal;
                        }
                        else
                        {
                            // 如果保留签出，状态依然是 CheckedOut
                            file.Status = SosFileStatus.CheckedOut;
                        }

                        // 5. 后续处理 B：更新本地基准时间和版本
                        if (File.Exists(localPath))
                        {
                            var fileInfo = new FileInfo(localPath);
                            await _dbService.UpdateLocalSyncMetadataAsync(
                                file.ParentPath,
                                file.FileName,
                                file.Version,
                                fileInfo.LastWriteTime.ToString("yyyy/MM/dd HH:mm:ss"));
                        }

                        // 6. 后续处理 C：如果用户勾选了删除本地副本
                        if (removeLocal)
                        {
                            SafeDeleteFile(localPath);
                        }

                        // 7. 刷新界面
                        await RefreshLocalDbFolderAsync(project);
                        await LoadFileListAsync();

                        LogService.Instance.AddLog("SosView", $"文件 {file.FileName} 签入成功", "success");
                        CheckInCommand.RaiseCanExecuteChanged();
                    }
                    else
                    {
                        ReportFileOpFailure($"签入 {file.FileName} 失败", result.Error, workDir);
                    }
                }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("SosView", $"签入异常: {ex.Message}", "error");
                }
                finally { IsBusy = false; }
            }
        });
    }

    private void SafeDeleteFile(string localPath)
    {
        if (string.IsNullOrEmpty(localPath) || !File.Exists(localPath)) return;

        try
        {
            // 1. 去掉只读、隐藏等干扰属性
            File.SetAttributes(localPath, FileAttributes.Normal);

            // 2. 执行删除
            File.Delete(localPath);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"删除文件失败: {ex.Message}", "warning");
        }
    }

    private async Task UndoCheckOut(SosFileItem file)
    {
        if (file == null) return;

        IsBusy = true;

        try
        {
            var project = string.IsNullOrWhiteSpace(file.ParentPath) ? CurrentProject : file.ParentPath;
            SosCommandResult result = await _sosService.UndoCheckOutAsync(project, file.FileName, workDir);

            if (result != null)
            {
                _eventAggregator.GetEvent<CommandExecutedEvent>().Publish(result);

                // 3. 关键：重命名成功后必须刷新列表，因为文件名变了
                if (result.Success)
                {
                    file.Status = SosFileStatus.Normal;
                    file.LockedBy = ""; // 清空用户

                    // 关键：通知所有关联该 Item 的命令刷新 CanExecute 状态

                    UndoCheckOutCommand.RaiseCanExecuteChanged();

                    LogService.Instance.AddLog("SosView", $"{file.FileName} UnDoCheckOut成功", "info");

                    // 操作成功后，立即触发局部同步
                    // 这样数据库里的 Version、Date 或者是新增的文件就能立刻被搜索到
                    await RefreshLocalDbFolderAsync(CurrentProject);

                    await LoadFileListAsync();
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SosView", $"执行 UnDoCheckOut 异常: {ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task GetLatestFile(SosFileItem file)
    {
        EnsureWorkDir();

        // 1. 获取环境状态
        bool isShiftDown = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        bool configAlwaysShow = _sosService.Config.AlwaysShowGetDialog;

        // 2. 判定是否需要显示对话框
        if (configAlwaysShow || isShiftDown)
        {
            var p = new DialogParameters { { "FileName", file.FileName } };

            _dialogService.Show("GetLatestFileDialog", p, async r =>
            {
                if (r.Result == ButtonResult.OK)
                {
                    // 更新配置逻辑
                    bool onlyShift = r.Parameters.GetValue<bool>("OnlyShowOnShift");
                    _sosService.Config.AlwaysShowGetDialog = !onlyShift;

                    // 提取参数
                    bool makeWritable = r.Parameters.GetValue<bool>("MakeWritable");
                    var conflict = r.Parameters.GetValue<ConflictResolution>("ConflictAction");

                    await ExecuteGetLogic(file, makeWritable, conflict);
                }
            });
        }
        else
        {
            // 默认静默获取 (不覆盖本地已编辑)
            await ExecuteGetLogic(file, false, ConflictResolution.Skip);
        }
    }

    // 核心执行逻辑
    private async Task ExecuteGetLogic(SosFileItem file, bool allowWrite, ConflictResolution conflict)
    {
        // 1. 如果本地已编辑，且选项不是 Overwrite，则终止
        if (file.IsActuallyEdited && conflict != ConflictResolution.Overwrite)
        {
            LogService.Instance.AddLog("SosView", $"跳过已修改文件: {file.FileName}", "notice");
            return;
        }

        IsBusy = true;
        // 增加 -force 参数处理 (如果你的服务支持)
        var res = await _sosService.GetFileAsync(file.ParentPath, file.FileName, _sosService.Config.SosWorkDir);

        if (res.Success)
        {
            string localPath = Path.Combine(_sosService.Config.SosWorkDir, file.FileName);
            var fileInfo = new FileInfo(localPath);

            // 更新基准时间 (关键修复点：防止获取后立即变 Edited)
            string diskTime = fileInfo.LastWriteTime.ToString("yyyy/MM/dd HH:mm:ss");
            await _dbService.UpdateLocalSyncMetadataAsync(file.ParentPath, file.FileName, file.Version, diskTime);

            // 设置只读/可写属性
            SetFileReadOnly(file.FileName, !allowWrite);

            LogService.Instance.AddLog("SosView", $"{file.FileName} 获取成功 (模式: {(allowWrite ? "可写" : "只读")})", "success");
            await LoadFileListAsync();
        }
        IsBusy = false;
    }

    private async Task GetLatestFilesBatch(List<SosFileItem> files)
    {
        if (files == null || !files.Any()) return;
        EnsureWorkDir();

        bool isShiftDown = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        bool configAlwaysShow = _sosService.Config.AlwaysShowGetDialog;

        // 1. 弹出对话框 (只弹一次，获取全局配置)
        if (configAlwaysShow || isShiftDown)
        {
            // 显示第一个文件的名字作为标题，或者显示“多个文件”
            string titleName = files.Count == 1 ? files[0].FileName : $"{files.Count} 个文件";
            var p = new DialogParameters { { "FileName", titleName } };

            _dialogService.Show("GetLatestFileDialog", p, async r =>
            {
                if (r.Result == ButtonResult.OK)
                {
                    bool onlyShift = r.Parameters.GetValue<bool>("OnlyShowOnShift");
                    _sosService.Config.AlwaysShowGetDialog = !onlyShift;

                    bool makeWritable = r.Parameters.GetValue<bool>("MakeWritable");
                    var conflict = r.Parameters.GetValue<ConflictResolution>("ConflictAction");

                    // 批量执行
                    await ProcessBatchGet(files, makeWritable, conflict);
                }
            });
        }
        else
        {
            // 静默批量获取
            await ProcessBatchGet(files, false, ConflictResolution.Skip);
        }
    }

    // 批量循环执行逻辑
    private async Task ProcessBatchGet(List<SosFileItem> files, bool allowWrite, ConflictResolution conflict)
    {
        IsBusy = true;
        int successCount = 0;

        foreach (var file in files)
        {
            // 调用之前的核心执行逻辑
            // 注意：ExecuteGetLogic 内部有 IsBusy = true，批量时需要特殊处理，建议把 IsBusy 移出到此处
            bool success = await ExecuteGetLogicInternal(file, allowWrite, conflict);
            if (success) successCount++;
        }

        // 循环结束后统一刷新
        await LoadFileListAsync();
        IsBusy = false;

        LogService.Instance.AddLog("SosView", $"批量获取完成: 成功 {successCount}/{files.Count}", "success");
    }

    // 剥离出来的单一执行逻辑，不带刷新和 IsBusy 控制
    private async Task<bool> ExecuteGetLogicInternal(SosFileItem file, bool allowWrite, ConflictResolution conflict)
    {
        // 冲突判定
        if (file.IsActuallyEdited && conflict != ConflictResolution.Overwrite)
        {
            return false;
        }

        var res = await _sosService.GetFileAsync(file.ParentPath, file.FileName, _sosService.Config.SosWorkDir);
        if (res.Success)
        {
            string localPath = Path.Combine(_sosService.Config.SosWorkDir, file.FileName);
            var fileInfo = new FileInfo(localPath);
            string diskTime = fileInfo.LastWriteTime.ToString("yyyy/MM/dd HH:mm:ss");

            await _dbService.UpdateLocalSyncMetadataAsync(file.ParentPath, file.FileName, file.Version, diskTime);
            SetFileReadOnly(file.FileName, !allowWrite);
            return true;
        }
        return false;
    }

    // 辅助方法：抓取服务器最新状态并更新本地 DB
    private async Task RefreshLocalDbFolderAsync(string projectPath)
    {
        var res = await _sosService.GetFileListAsync(projectPath);
        if (res.Success)
        {
            var latestFiles = ParseFileList(res);
            // 更新本地 SQLite
            await _dbService.SyncSingleFolderAsync(projectPath, latestFiles);
        }
    }

    private async Task NavigateToProjectAsync(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath)) return;

        try
        {
            IsBusy = true;

            // 规范化路径：如果是 "$/"，直接选中根节点即可
            if (fullPath == "$/")
            {
                var root = ProjectTree.FirstOrDefault(x => x.Name == "$/");
                if (root != null) root.IsSelected = true;
                return;
            }

            // 1. 分割路径，例如 "$/A/B" -> ["A", "B"]
            // 排除掉根符号
            var parts = fullPath.Replace("$/", "").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);

            // 2. 从根节点开始
            SosProjectNode? currentNode = ProjectTree.FirstOrDefault(x => x.Name == "$/");

            if (currentNode == null) return;

            currentNode.IsExpanded = true;

            foreach (var part in parts)
            {
                // 确保当前层级已加载
                if (currentNode.Children.Count == 1 && currentNode.Children[0].Name == "加载中...")
                {
                    await ExpandNodeAsync(currentNode);
                }

                // 寻找匹配的子节点
                var nextNode = currentNode.Children.FirstOrDefault(c => c.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
                if (nextNode != null)
                {
                    currentNode = nextNode;
                    currentNode.IsExpanded = true;
                }
                else
                {
                    break; // 找不到了，停在当前层
                }
            }

            // 3. 最终定位
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                currentNode.IsSelected = true;
                // 只有跳转成功，才退出搜索模式并显示该目录
                IsSearchResultsMode = false;
                CurrentProject = currentNode.FullPath;
                // 这里的 setter 应当触发 LoadFileListAsync 加载这个目录下的所有文件
            });
        }
        finally
        {
            IsBusy = false;
        }
    }

    // 完善过滤谓词逻辑 (FileFilter)
    private bool FileFilter(object obj)
    {
        if (obj is SosFileItem file)
        {
            // A. 文本模糊搜索过滤
            bool nameMatch = string.IsNullOrWhiteSpace(SearchText) ||
                             file.FileName.Contains(SearchText, StringComparison.OrdinalIgnoreCase);

            // B. 扩展名过滤
            bool extMatch = SelectedExtension == "所有类型" ||
                            file.FileName.EndsWith(SelectedExtension, StringComparison.OrdinalIgnoreCase);

            return nameMatch && extMatch;
        }
        return false;
    }

    private async Task LoadProjectTreeAsync11()
    {
        IsBusy = true;

        // 【核心修复】：将 Clear 和 Add 包裹在 Invoke 中
        Application.Current.Dispatcher.Invoke(() =>
        {
            ProjectTree.Clear();
        });

        try
        {
            // ✅ 手动创建 $/ 根节点
            var rootNode = new SosProjectNode
            {
                Name = "$/",
                FullPath = "$/",
                Level = 0  // 根节点为 0 层
            };
            rootNode.OnExpanded = async (n) => await ExpandNodeAsync(n);

            // 此处的 Children 也是 ObservableCollection，同样需要保护
            Application.Current.Dispatcher.Invoke(() =>
            {
                rootNode.Children.Add(new SosProjectNode { Name = "加载中..." });
                ProjectTree.Add(rootNode);
            });

            // ✅ 自动展开根节点，触发首次加载
            rootNode.IsExpanded = true;
        }
        finally
        {
            IsBusy = false;
        }
    }


    private async Task LoadProjectTreeAsync()
    {
        IsBusy = true;
        Application.Current.Dispatcher.Invoke(() => ProjectTree.Clear());

        try
        {
            // 1. 获取要同时打开的库
            var targetDatabases = _sosService.Config.GetMultiActiveDatabases();

            // 如果没配置多库，退化为单库模式，取基础配置的库
            if (targetDatabases.Count == 0)
            {
                string defaultDb = _sosService.Config.UsePath ? _sosService.Config.Database : _sosService.Config.Alias;
                if (!string.IsNullOrEmpty(defaultDb)) targetDatabases.Add(defaultDb);
            }


            // 1. 定义一个用于产品的颜色池 (黄, 天蓝, 亮绿, 粉红, 橙色, 紫色)
            string[] colorPool = { "#FAD000", "#00BFFF", "#32CD32", "#FF69B4", "#FF8C00", "#9370DB" };
            int colorIndex = 0;


            // 2. 循环生成多根
            foreach (var dbId in targetDatabases)
            {

                // 2. 依次获取一个颜色
                string dbColor = colorPool[colorIndex % colorPool.Length];
                colorIndex++;

                // 虚拟数据库根节点
                var dbRoot = new SosProjectNode
                {
                    Name = dbId,
                    FullPath = "DB_ROOT",
                    Level = -1,
                    DbIdentifier = dbId,
                    IsDbRoot = true,
                     NodeColor = dbColor // 3. 赋予动态颜色
                };

                // 真实的 $/ 根节点
                var realRootNode = new SosProjectNode
                {
                    Name = "$/",
                    FullPath = "$/",
                    Level = 0,
                    DbIdentifier = dbId
                };

                realRootNode.OnExpanded = async (n) => await ExpandNodeAsync(n);
                realRootNode.Children.Add(new SosProjectNode { Name = "加载中..." });

                dbRoot.Children.Add(realRootNode);

                Application.Current.Dispatcher.Invoke(() => ProjectTree.Add(dbRoot));

                // 默认展开最外层虚拟节点
                dbRoot.IsExpanded = true;
            }

            // 工作区被自动搬家时，第一次加载树的时候告诉用户一声 ——
            // 否则文件「获取不到本地」时，没人知道落点已经不是原来那个目录了。
            if (_workDirFallbackNote != null)
            {
                var note = _workDirFallbackNote;
                _workDirFallbackNote = null;
                MessageBox.Show($"{note}\n\n可在项目树右键「设置工作区」改回你想要的目录。",
                    "工作区已自动调整", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally { IsBusy = false; }
    }

    private void SwitchDatabaseContext(string dbIdentifier)
    {
        if (string.IsNullOrEmpty(dbIdentifier) || _lastUsedId == dbIdentifier) return;

        LogService.Instance.AddLog("SosView", $"正在切换工作区至: {dbIdentifier}", "info");

        // 1. 切换底层 SQLite 缓存库
        _dbService.Init(dbIdentifier);
        _lastUsedId = dbIdentifier;

        // 2. 动态修改 SOS 进程调用时的目标库
        // 简单判断逻辑：包含斜杠或 .ini 通常是路径，否则视为别名
        if (dbIdentifier.Contains("\\") || dbIdentifier.Contains("/") || dbIdentifier.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
        {
            _sosService.Config.Database = dbIdentifier;
            _sosService.Config.UsePath = true;
            _sosService.Config.UseAlias = false;
        }
        else
        {
            _sosService.Config.Alias = dbIdentifier;
            _sosService.Config.UseAlias = true;
            _sosService.Config.UsePath = false;
        }

        // 3. 刷新同步时间显示
        _lastSyncTime = _dbService.GetLastSyncTime();
        RaisePropertyChanged(nameof(LastSyncDisplay));
    }

    private async Task LoadFileListAsync()
    {
        if (string.IsNullOrEmpty(CurrentProject)) return;
        IsBusy = true;

        var result = await _sosService.GetFileListAsync(CurrentProject);
        if (result.Success)
        {
            var files = ParseFileList(result);
            string workDir = _sosService.Config.SosWorkDir;

            foreach (var file in files)
            {
                file.ParentPath = CurrentProject;

                // 1. 读取本地日期
                if (!string.IsNullOrEmpty(workDir))
                {
                    string localFilePath = Path.Combine(workDir, file.FileName);
                    file.LocalDate = File.Exists(localFilePath)
                        ? new FileInfo(localFilePath).LastWriteTime.ToString("yyyy/MM/dd HH:mm:ss")
                        : "未下载";
                }

                // 2. 读取本地版本
                file.LocalVersion = await _dbService.GetLocalVersionAsync(file.ParentPath, file.FileName);

                UpdateFileStatus(file);

            }

            Application.Current.Dispatcher.Invoke(() =>
            {
                FileList.Clear();
                foreach (var f in files) FileList.Add(f);
                RaisePropertyChanged(nameof(FileCountStatus));
            });
        }
        IsBusy = false;
    }

    private void UpdateFileStatus(SosFileItem file)
    {
        string currentLoginUser = _sosService.Config.Name;

        // 签出判定
        if (!string.IsNullOrEmpty(file.LockedBy))
        {
            if (file.LockedBy.Equals(currentLoginUser, StringComparison.OrdinalIgnoreCase))
            {
                // 如果本地文件已经被修改（日期较新），且已签出，显示为 Edited
                if (file.IsLocalNewer) file.Status = SosFileStatus.CheckedOut;
                else file.Status = SosFileStatus.CheckedOut;
            }
            else file.Status = SosFileStatus.CheckByOther;
            return;
        }

        // 使用新的 IsActuallyEdited 逻辑
        if (file.IsActuallyEdited && file.Status != SosFileStatus.CheckedOut)
        {
            file.Status = SosFileStatus.Edited;
            return;
        }

        // 3. 版本落后判定 (Old): 本地有版本记录且小于远程版本
        if (!string.IsNullOrEmpty(file.LocalVersion) &&
            int.TryParse(file.LocalVersion, out int lv) &&
            int.TryParse(file.Version, out int rv) && lv < rv)
        {
            file.Status = SosFileStatus.Old;
            return;
        }

        // 4. 默认状态
        file.Status = SosFileStatus.Normal;
    }

    private async Task ExpandNodeAsync(SosProjectNode node)
    {
        // 1. 安全检查
        if (node == null || node.IsLoading) return;

        // 2. 只有当确实存在“加载中”占位符时才执行网络请求
        if (node.Children.Any(x => x.Name == "加载中..."))
        {
            node.IsLoading = true;
            try
            {
                var result = await _sosService.GetProjectTreeAsync(node.FullPath);

                if (result.Success)
                {
                    // 先清空所有子项（包括占位符）
                    node.Children.Clear();

                    // 解析结果
                    var subFolders = ParseProjectTree(result, node.FullPath, node.Level, node.DbIdentifier);

                    if (subFolders != null && subFolders.Count > 0)
                    {
                        foreach (var child in subFolders)
                        {
                            node.Children.Add(child);
                        }
                    }
                    else
                    {
                        LogService.Instance.AddLog("SosView", $"[ {node.FullPath} ] 无子目录", "notice");
                    }

                    // 【最关键的一步】：标记加载完成，彻底闭环
                    node.MarkChildrenLoaded();
                }
                else
                {
                    // 如果服务器报错，不设置 _childrenLoaded，允许用户折叠后重试
                    LogService.Instance.AddLog("SosView", $"加载失败: {result.Error}", "warning");
                    node.IsLoading = false;
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("SosView", $"网络异常: {ex.Message}", "error");
                node.IsLoading = false;
            }
        }
    }

    /// <summary>
    /// 目录树：直接取协议层解析好的行（Parent 已经是完整路径），不再看缩进文本。
    /// </summary>
    private List<SosProjectNode> ParseProjectTree(SosCommandResult res, string parentPath, int parentLevel, string dbIdentifier)
    {
        var children = new List<SosProjectNode>();
        var rows = res?.DataAs<List<SosTreeNode>>();
        if (rows == null) return children;

        string parentKey = parentPath.TrimEnd('/');
        string prefix = parentPath.EndsWith("/") ? parentPath : parentPath + "/";

        foreach (var row in rows)
        {
            if (string.IsNullOrEmpty(row.Name)) continue;
            // 只要直接子项：Parent 就是查询的那个项目
            if (!string.Equals(row.Parent.TrimEnd('/'), parentKey, StringComparison.OrdinalIgnoreCase))
                continue;

            var newNode = new SosProjectNode
            {
                Name = row.Name,
                FullPath = prefix + row.Name,
                Level = parentLevel + 1,
                DbIdentifier = dbIdentifier
            };

            newNode.OnExpanded = async (n) => await ExpandNodeAsync(n);
            newNode.Children.Add(new SosProjectNode { Name = "加载中..." });
            children.Add(newNode);
        }
        return children.OrderBy(n => n.Name).ToList();
    }

    /// <summary>
    /// 文件清单：直接取协议层解析好的行（名/版本/日期/签出人都已分开），
    /// 不再靠「下一行是不是数字」猜边界。
    /// </summary>
    private List<SosFileItem> ParseFileList(SosCommandResult res)
    {
        var files = new List<SosFileItem>();
        var rows = res?.DataAs<List<SosFileRow>>();
        if (rows == null) return files;

        string currentLoginUser = _sosService.Config.Name;

        foreach (var row in rows)
        {
            var file = new SosFileItem
            {
                FileName = row.Name,
                Version = row.Version,
                CheckInDate = DateTime.TryParse(row.Date, out DateTime dt)
                    ? dt.ToString("yyyy/MM/dd HH:mm:ss")
                    : row.Date
            };

            if (!string.IsNullOrEmpty(row.LockedBy))
            {
                file.LockedBy = row.LockedBy;
                file.Status = string.Equals(row.LockedBy, currentLoginUser, StringComparison.OrdinalIgnoreCase)
                    ? SosFileStatus.CheckedOut
                    : SosFileStatus.CheckByOther;
            }
            else
            {
                file.LockedBy = "";
                file.Status = SosFileStatus.Normal;
            }

            files.Add(file);
        }
        return files;
    }

    #endregion
}