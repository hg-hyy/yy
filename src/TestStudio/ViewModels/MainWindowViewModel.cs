using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using GitModule;
using GitModule.Events;
using Microsoft.Win32;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using TestStudio.Views;

namespace TestStudio.ViewModels;

public class DesignMainWindowViewModel : BindableBase
{
    private bool _isPaletteOpen;

    public bool IsPaletteOpen
    {
        get => _isPaletteOpen;
        set
        {
            SetProperty(ref _isPaletteOpen, value);
        }
    }
    public DesignMainWindowViewModel()
    {
        IsPaletteOpen = false;
    }
}

public class MainWindowViewModel : BindableBase
{
    #region 资源树

    private int _internalCount = 0;

    private string _explorerBadgeValue;
    public string ExplorerBadgeValue
    {
        get => _explorerBadgeValue;
        set => SetProperty(ref _explorerBadgeValue, value);
    }

    private bool _isExplorerBadgeVisible;
    public bool IsExplorerBadgeVisible
    {
        get => _isExplorerBadgeVisible;
        set => SetProperty(ref _isExplorerBadgeVisible, value);
    }

    #region Git 源代码管理（角标 / 状态栏）

    private string _gitBadgeValue = string.Empty;
    /// <summary>Git ActivityBar 角标文字（更改文件数，99+ 截断）。</summary>
    public string GitBadgeValue
    {
        get => _gitBadgeValue;
        set => SetProperty(ref _gitBadgeValue, value);
    }

    private bool _isGitBadgeVisible;
    public bool IsGitBadgeVisible
    {
        get => _isGitBadgeVisible;
        set => SetProperty(ref _isGitBadgeVisible, value);
    }

    private string _gitBranchText = string.Empty;
    public string GitBranchText
    {
        get => _gitBranchText;
        set => SetProperty(ref _gitBranchText, value);
    }

    private string _gitChangeCountText = string.Empty;
    public string GitChangeCountText
    {
        get => _gitChangeCountText;
        set => SetProperty(ref _gitChangeCountText, value);
    }

    private bool _isGitStatusVisible;
    /// <summary>状态栏 Git 项是否显示：打开仓库才显示，不展示虚假的同步状态。</summary>
    public bool IsGitStatusVisible
    {
        get => _isGitStatusVisible;
        set => SetProperty(ref _isGitStatusVisible, value);
    }

    private string _gitStatusToolTip = string.Empty;
    public string GitStatusToolTip
    {
        get => _gitStatusToolTip;
        set => SetProperty(ref _gitStatusToolTip, value);
    }

    private bool _gitHasConflicts;
    public bool GitHasConflicts
    {
        get => _gitHasConflicts;
        set => SetProperty(ref _gitHasConflicts, value);
    }

    /// <summary>
    /// 应用 Git 模块广播的仓库摘要。GitModule 在快照应用后发布 GitIndicatorChangedEvent（一次性广播），
    /// 本 ViewModel 在构造时即订阅（早于模块初始化），因此角标与状态栏无需直接引用 Git 服务。
    /// </summary>
    private void OnGitIndicatorChanged(GitIndicatorInfo info)
    {
        IsGitStatusVisible = info.HasRepository;
        GitBranchText = info.BranchText;
        GitChangeCountText = info.HasRepository
            ? (info.ChangeCount == 0 ? "无更改" : $"{info.ChangeCount} 个更改")
            : string.Empty;
        GitBadgeValue = info.ChangeCount > 99 ? "99+" : info.ChangeCount.ToString();
        IsGitBadgeVisible = info.HasRepository && info.ChangeCount > 0;
        GitStatusToolTip = info.ToolTip;
        GitHasConflicts = info.HasConflicts;
    }

    #endregion


    private void OnExplorerFileCount(int count)
    {

        // 如果当前不在资源管理器视图，或者即使在也显示提醒
        _internalCount += count;
        ExplorerBadgeValue = _internalCount > 99 ? "99+" : _internalCount.ToString();
        IsExplorerBadgeVisible = _internalCount > 0;
    }

    #endregion

    #region 状态栏

    public ObservableCollection<NotificationModel> Notifications { get; } = new();
    // 记录 Popup 被自动关闭的时间
    private DateTime _notificationClosedAt = DateTime.MinValue;

    // 状态栏"产品/版本切换"弹窗的自动关闭时间戳（防抖，见 ToggleProductCommand）
    private DateTime _productPanelClosedAt = DateTime.MinValue;

    private string _cursor;
    public string Cursor
    {
        get => _cursor;
        set => SetProperty(ref _cursor, value);
    }

    private string _encoding;
    public string Encoding
    {
        get => _encoding;
        set => SetProperty(ref _encoding, value);
    }

    private string _language;
    public string Language
    {
        get => _language;
        set => SetProperty(ref _language, value);
    }
    private string _selection;
    public string Selection
    {
        get => _selection;
        set => SetProperty(ref _selection, value);
    }

    private bool _isDirty;
    public bool IsDirty
    {
        get => _isDirty;
        set => SetProperty(ref _isDirty, value);
    }

    private bool _isEditorContext;
    /// <summary>当前内容区是否停在编辑器视图（AvalonView）。</summary>
    public bool IsEditorContext
    {
        get => _isEditorContext;
        private set
        {
            if (SetProperty(ref _isEditorContext, value))
                RaisePropertyChanged(nameof(IsStatusInfoVisible));
        }
    }

    private bool _hasOpenDocument;
    /// <summary>编辑器里是否真的打开了文档；没有文档就没有「已保存」可言。</summary>
    public bool HasOpenDocument
    {
        get => _hasOpenDocument;
        private set
        {
            if (SetProperty(ref _hasOpenDocument, value))
                RaisePropertyChanged(nameof(IsStatusInfoVisible));
        }
    }

    /// <summary>状态栏编辑信息（语言/光标/编码/已保存）只在编辑器且有文档时显示。</summary>
    public bool IsStatusInfoVisible => IsEditorContext && HasOpenDocument;

    private string _statusText = "就绪";
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            SetProperty(ref _isRunning, value);

        }
    }

    private bool _isNotificationPanelOpen;
    public bool IsNotificationPanelOpen
    {
        get => _isNotificationPanelOpen;
        set
        {
            // 从 true → false 时，记录自动关闭时间戳
            if (_isNotificationPanelOpen && !value)
                _notificationClosedAt = DateTime.UtcNow;

            SetProperty(ref _isNotificationPanelOpen, value);
        }
    }
    private void OnRunning(bool isRun)
    {
        if (isRun)
        {
            IsRunning = true; StatusText = "测试用例执行中...";
        }
        else
        { IsRunning = false; StatusText = "Ready."; }
    }
    private void OnStatusChanged(StatusBarInfo info)
    {
        Cursor = info.Cursor;
        Encoding = info.Encoding;
        Language = info.Language;
        IsDirty = info.IsDirty;
        Selection = info.Selection;
        HasOpenDocument = info.HasDocument;
    }

    private void OnCopyLogRequested(string log)
    {
        if (log == null) return;

        Clipboard.SetText(log);

        StatusText = "日志已复制";
    }



    #endregion

    #region sos
    private SosStatus _sosStatus = SosStatus.Disconnected;
    // 补充这个属性：判断是否正在同步
    public bool IsSosSyncing => SosStatus == SosStatus.Syncing;
    public SosStatus SosStatus
    {
        get => _sosStatus;
        set
        {
            if (SetProperty(ref _sosStatus, value))
            {
                RaisePropertyChanged(nameof(SosStatusColor));
                RaisePropertyChanged(nameof(SosStatusText));
                RaisePropertyChanged(nameof(SosStatusTooltip));
                RaisePropertyChanged(nameof(IsSosSyncing));
            }
        }
    }

    // 状态背景色 (用于左下角色块，仿 VSCode Remote 状态)
    public string SosStatusColor => SosStatus switch
    {
        SosStatus.Connected => "#16825D",   // VSCode 经典远程绿 (或者 #0E639C 经典蓝)
        SosStatus.Syncing => "#D97706",     // 橙黄色 (代表正在后台同步)
        SosStatus.Disconnected => "#C72E2E",// 警告红 (离线)
        _ => "#4B5563"
    };

    // 状态描述
    public string SosStatusText => SosStatus switch
    {
        SosStatus.Connected => "SOS: 已连接",
        SosStatus.Syncing => "SOS: 同步中...",
        SosStatus.Disconnected => "SOS: 离线",
        _ => "SOS: 未知"
    };

    public string SosStatusTooltip => SosStatus switch
    {
        SosStatus.Connected => "SOS 服务器连接正常",
        SosStatus.Syncing => "正在同步多数据库索引与缓存...",
        SosStatus.Disconnected => "无法连接到 SOS 服务器，请检查网络配置",
        _ => ""
    };


    public DelegateCommand OpenSosConfigCommand { get; }

    #endregion


    #region 命令面板

    public Visibility MainWebViewVisibility => IsPaletteOpen ? Visibility.Collapsed : Visibility.Visible;

    private bool _isOverlayVisible;

    public bool IsOverlayVisible
    {
        get => _isOverlayVisible;
        set => SetProperty(ref _isOverlayVisible, value);
    }

    private bool _isPaletteOpen;
    public bool IsPaletteOpen
    {
        get => _isPaletteOpen;
        set
        {
            if (SetProperty(ref _isPaletteOpen, value))
            {
                // 当面板打开时，通知 WebView 所在的容器隐藏
                // 这能彻底解决 Airspace 点击穿透和遮挡问题
                RaisePropertyChanged(nameof(MainWebViewVisibility));
            }
        }
    }

    #endregion

    #region 命令
    public DelegateCommand<string> NavCommand { get; }
    public DelegateCommand OpenSettingCommand { get; }
    public DelegateCommand OpenUserProfileCommand { get; }
    public DelegateCommand OpenConfigCommand { get; }
    public DelegateCommand OpenGitPanelCommand { get; }

    public DelegateCommand OpenStartCommand { get; }
    public DelegateCommand ExitCommand { get; }
    public DelegateCommand ShowGenScriptCommand { get; }
    public DelegateCommand ShowGenApiCommand { get; }
    public DelegateCommand ShowGenPlanCommand { get; }
    public DelegateCommand ShowGenMindmapCommand { get; }
    public DelegateCommand OpenMindWorkbenchCommand { get; }
    public DelegateCommand ShowGenCaseCommand { get; }
    public DelegateCommand ShowGenReportCommand { get; }
    public DelegateCommand ShowGenScenarioCommand { get; }
    public DelegateCommand ShowGenFlowCommand { get; }
    public DelegateCommand ShowGenSmokeCommand { get; }
    public DelegateCommand OpenHelloCommand { get; }
    public DelegateCommand OpenAboutCommand { get; }
    public DelegateCommand OpenAllPanelCommand { get; }
    public DelegateCommand OpenTreePanelCommand { get; }
    public DelegateCommand OpenChatPanelCommand { get; }
    /// <summary>企微机器人观察面板（2026-12-10，ImModule）。</summary>
    public DelegateCommand OpenWeComCommand { get; }
    public DelegateCommand OpenAiPanelCommand { get; }
    public DelegateCommand OpenLogPanelCommand { get; }

    public DelegateCommand OpenMcpCommand { get; }
    public DelegateCommand OpenTestExplorerCommand { get; }

    public DelegateCommand<string> NavigateTabCommand { get; }
    public DelegateCommand OpenPaletteCommand { get; }
    public DelegateCommand ClosePaletteCommand { get; }
    public DelegateCommand CloseOverlayCommand { get; }
    public DelegateCommand StatusBarErrorClickCommand { get; }
    public DelegateCommand StatusBarWarningClickCommand { get; }
    public DelegateCommand ToggleNotificationCommand { get; }
    public DelegateCommand<NotificationModel> DismissNotificationCommand { get; }
    public DelegateCommand ClearAllNotificationsCommand { get; }


    #endregion

    #region ctor

    private IEventAggregator _ea;

    private readonly IDialogService _dialogService;

    private readonly IRegionManager _regionManager;
    public LogService LogService => LogService.Instance;

    private readonly IStudioInterface _appContext;

    private readonly ILogService _log;

    private readonly IStorageService _storageService;

    /// <summary>状态栏右侧的主机资源监控（CPU/内存/磁盘/网络），生命周期与主窗口一致。</summary>
    public SystemMonitorViewModel SystemMonitor { get; }

    public MainWindowViewModel(
        IRegionManager regionManager,
        IEventAggregator ea,
        IDialogService dialogService,
        IStudioInterface appContext,
        ILogService logService,
        IStorageService storageService
        )
    {
        _ea = ea;

        _dialogService = dialogService;

        _regionManager = regionManager;

        _appContext = appContext;

        _log = logService;

        _storageService = storageService;

        SystemMonitor = new SystemMonitorViewModel();

        ShowGenScriptCommand = new DelegateCommand(() => OnOpenGeneratePanel(GenerationMode.TestScript));

        ShowGenApiCommand = new DelegateCommand(() => OnOpenGeneratePanel(GenerationMode.TestApi));

        ShowGenPlanCommand = new DelegateCommand(() => OnOpenGeneratePanel(GenerationMode.TestPlan));

        ShowGenMindmapCommand = new DelegateCommand(() => OnOpenGeneratePanel(GenerationMode.TestMindmap));
        OpenMindWorkbenchCommand = new DelegateCommand(() => _regionManager.RequestNavigate("ContentRegion", "MindFlowView"));

        ShowGenCaseCommand = new DelegateCommand(() => OnOpenGeneratePanel(GenerationMode.TestCase));

        ShowGenReportCommand = new DelegateCommand(() => OnOpenGeneratePanel(GenerationMode.TestReport));

        ShowGenScenarioCommand = new DelegateCommand(() => OnOpenGeneratePanel(GenerationMode.TestScenario));

        ShowGenFlowCommand = new DelegateCommand(() => OnOpenGeneratePanel(GenerationMode.TestFlow));

        ShowGenSmokeCommand = new DelegateCommand(() => OnOpenGeneratePanel(GenerationMode.TestSmock));

        NavCommand = new DelegateCommand<string>(OnExecuteNav);

        // 状态栏/角标 Git 项点击 → 打开源代码管理面板（与 ActivityBar 入口同一路径）。
        OpenGitPanelCommand = new DelegateCommand(OpenGitChangesPanel);

        OpenAllPanelCommand = new DelegateCommand(OnOpenAllPanelEvent);

        OpenTreePanelCommand = new DelegateCommand(OnToggleExplorePanel);

        OpenChatPanelCommand = new DelegateCommand(OnToggleChatPanel);
        OpenWeComCommand = new DelegateCommand(() => NavigateOrCollapse("WeComView"));

        OpenAiPanelCommand = new DelegateCommand(OnToggleAiChatPanel);

        OpenLogPanelCommand = new DelegateCommand(OnToggleLogPanel);

        OpenConfigCommand = new DelegateCommand(OnOpenSettingPanel);

        OpenFolderCommand = new DelegateCommand(OnOpenFolder);

        OpenStartCommand = new DelegateCommand(OnOpenStart);

        ExitCommand = new DelegateCommand(OnExit);

        OpenHelloCommand = new DelegateCommand(OnOpenDashboard);

        OpenSettingCommand = new DelegateCommand(OnOpenSetting);

        OpenAboutCommand = new DelegateCommand(OnOpenAbout);

        NavigateTabCommand = new DelegateCommand<string>((dir) =>
        {
            _ea.GetEvent<NavigateTabEvent>().Publish(dir);

        });

        OpenUserProfileCommand = new DelegateCommand(OnOpenUserProfile);

        OpenMcpCommand = new DelegateCommand(OnOpenMcpCommand);

        OpenTestExplorerCommand = new DelegateCommand(OnToggleTestPanelCommand);

        OpenProductCommand = new DelegateCommand<RecentProductModel>(OnOpenProduct);

        _ea.GetEvent<SosStatusChangedEvent>().Subscribe(status =>
        {
            SosStatus = status;
        }, ThreadOption.UIThread);


        // 订阅文件增加事件
        _ea.GetEvent<FileCountChangedEvent>().Subscribe(OnExplorerFileCount);


        _ea.GetEvent<LogModeChangedEvent>().Subscribe(UpdateLogLayout);

        _ea.GetEvent<CopyLogItem_ClickedEvent>().Subscribe(OnCopyLogRequested);

        _ea.GetEvent<ToggleAiChatPanelEvent>().Subscribe(OnToggleAiChatPanel, ThreadOption.UIThread);

        _ea.GetEvent<OpenAiChatPanelEvent>().Subscribe(OnOpenAiChatPanel, ThreadOption.UIThread);

        _ea.GetEvent<ToggleLogPanelEvent>().Subscribe(OnToggleLogPanel, ThreadOption.UIThread);

        _ea.GetEvent<OpenLogPanelEvent>().Subscribe(OnOpenLogPanel, ThreadOption.UIThread);

        _ea.GetEvent<ClosePaletteEvent>().Subscribe(() => IsPaletteOpen = false);

        _ea.GetEvent<SettingEvent>().Subscribe(OnOpenSettingPanel, ThreadOption.UIThread);

        _ea.GetEvent<UserProfileEvent>().Subscribe(OnOpenUserProfile, ThreadOption.UIThread);

        // Git 源代码管理：仓库摘要广播 → ActivityBar 角标 / 状态栏。
        // keepSubscriberReferenceAlive：主窗口 VM 生命周期与窗口一致，避免弱引用被剪枝后角标停止更新。
        _ea.GetEvent<GitIndicatorChangedEvent>().Subscribe(OnGitIndicatorChanged, ThreadOption.UIThread, keepSubscriberReferenceAlive: true);

        // ★ 2026-11-04：Agent 建完项目后请求切换环境。
        //   走事件而不是让 Agent 直接改 CurrentProductModel（只读）——切换要经过
        //   SyncConfigEnvironment + 关于产品上下文的重建，只有 UI 层做才完整。
        _ea.GetEvent<SwitchProductRequestedEvent>().Subscribe(
            product => { if (product != null) OnOpenProduct(product); },
            ThreadOption.UIThread,
            keepSubscriberReferenceAlive: true);

        // 状态栏"更改数"点击 → 打开 Git 更改面板（GitModule 发布，本 VM 早于模块初始化即订阅）。
        _ea.GetEvent<GitOpenChangesPanelEvent>().Subscribe(OpenGitChangesPanel, ThreadOption.UIThread);

        // 订阅 Splitter 拖动完成事件
        _ea.GetEvent<SplitterDragCompletedEvent>().Subscribe(OnSplitterDragCompleted, ThreadOption.UIThread);

        ToggleNotificationCommand = new DelegateCommand(() =>
        {
            // 若 Popup 刚被 StaysOpen=False 关闭（300ms 内），则本次点击正是触发关闭的那次
            // 忽略，避免重新打开
            if (!_isNotificationPanelOpen &&
                (DateTime.UtcNow - _notificationClosedAt).TotalMilliseconds < 300)
            {
                return;
            }

            IsNotificationPanelOpen = !IsNotificationPanelOpen;
        });

        ToggleProductCommand = new DelegateCommand(() =>
        {
            // 与通知面板同样的防抖：Popup 刚被 StaysOpen=False 关闭（300ms 内）时，
            // 忽略这次点击，避免"点开→瞬间被自己的点击关掉→又立刻重开"的抖动，
            // 以及"点了没反应/关不掉"的体验问题。
            if (!_isProductPanelOpen &&
                (DateTime.UtcNow - _productPanelClosedAt).TotalMilliseconds < 300)
            {
                return;
            }

            IsProductPanelOpen = !IsProductPanelOpen;

            // 打开时刷新一次列表，保证能看到最新的产品/版本（含在其他入口刚建的）
            if (IsProductPanelOpen)
                _ = LoadRecentProductsAsync();
        });

        DismissNotificationCommand = new DelegateCommand<NotificationModel>(
            n => { if (n != null) Notifications.Remove(n); });

        ClearAllNotificationsCommand = new DelegateCommand(
            () => Notifications.Clear());

        // 订阅通知事件
        _ea.GetEvent<ShowNotificationEvent>().Subscribe(OnShowNotification, ThreadOption.UIThread);

        // 订阅错误警告点击 → 跳转到错误列表 Tab
        _ea.GetEvent<StatusBarClickEvent>().Subscribe(
            target =>
            {
                _ea.GetEvent<OpenLogPanelEvent>().Publish();
                _ea.GetEvent<SwitchLogTabEvent>().Publish(target); // 0=错误列表 1=输出
            }, ThreadOption.UIThread);

        StatusBarErrorClickCommand = new DelegateCommand(() =>
        {
            _ea.GetEvent<OpenLogPanelEvent>().Publish();
            _ea.GetEvent<SwitchLogTabEvent>().Publish(0); // 跳到错误列表 Tab
            IsNotificationPanelOpen = false;
        });

        StatusBarWarningClickCommand = new DelegateCommand(() =>
        {
            _ea.GetEvent<OpenLogPanelEvent>().Publish();
            _ea.GetEvent<SwitchLogTabEvent>().Publish(0);
            IsNotificationPanelOpen = false;
        });

        _ea.GetEvent<IsRunningEvent>().Subscribe(OnRunning);

        _ea.GetEvent<StatusBarEvent>().Subscribe(OnStatusChanged);

        _ea.GetEvent<EditorContextEvent>().Subscribe(
            isEditor => IsEditorContext = isEditor, ThreadOption.UIThread);

        CloseOverlayCommand = new DelegateCommand(() =>
        {
            IsOverlayVisible = false;
            regionManager.Regions["OverlayRegion"].RemoveAll();
            regionManager.Regions["CommandPaletteRegion"].RemoveAll();
        });

        OpenPaletteCommand = new DelegateCommand(() =>
        {
            // 1. 改变状态（这会通过绑定自动切换 UI 显隐）
            IsPaletteOpen = true;

            // 2. 导航到命令面板视图
            regionManager.RequestNavigate("CommandPaletteRegion", "CommandView");
        });


        ClosePaletteCommand = new DelegateCommand(() => IsPaletteOpen = false);

        _ea.GetEvent<AiNavigationEvent>().Subscribe(OnAiNavigateCommand, ThreadOption.UIThread);

        // 2. 订阅 AI 侧边栏控制请求
        _ea.GetEvent<AiSidebarControlEvent>().Subscribe(payload =>
        {
            switch (payload.Target)
            {
                case "Tree":
                    if (IsTreeOpen != payload.IsOpen) OnToggleExplorePanel();
                    break;
                case "Ai":
                    if (IsAiOpen != payload.IsOpen) OnToggleAiChatPanel();
                    break;
                case "Log":
                    if (IsLogOpen != payload.IsOpen) OnToggleLogPanel();
                    break;
            }
        }, ThreadOption.UIThread);

        // 状态栏产品/版本显示：ProductChangedEvent 可能由启动页/配置弹窗等多个入口发布，
        // 固定 UI 线程订阅，避免跨线程更新绑定集合。
        _ea.GetEvent<ProductChangedEvent>().Subscribe(UpdateProduct, ThreadOption.UIThread);

        _ea.GetEvent<ProductEvent>().Subscribe(async () => await LoadRecentProductsAsync(), ThreadOption.UIThread);



        // 关键：监听 ContentRegion 的导航历史记录
        // 等到 Region 实例化完成后执行（或者在 OnNavigatedTo 中执行）
        _regionManager.Regions.CollectionChanged += (s, e) =>
        {
            if (_regionManager.Regions.ContainsRegionWithName("ContentRegion"))
            {
                var region = _regionManager.Regions["ContentRegion"];
                region.NavigationService.Navigated += OnContentRegionNavigated;
            }
        };

        // 耗时操作改为异步或延迟触发
        Application.Current.Dispatcher.InvokeAsync(async () =>
        {
            await LoadRecentProductsAsync();
        }, DispatcherPriority.Background);

        UpdateLogLayout(LogMode);

    }

    private void OnOpenStart()
    {

        var startupWindow = new Startup();
        // GitModule 的服务在模块 RegisterTypes 里注册，时机可能晚于 Shell 构造：
        // 这里惰性解析，避免把模块依赖塞进构造函数导致启动期解析失败。
        var gitService = Prism.Ioc.ContainerLocator.Container.Resolve<GitModule.Services.IGitService>();
        var gitDialogs = Prism.Ioc.ContainerLocator.Container.Resolve<GitModule.Infrastructure.IGitDialogService>();
        var startupVM = new StartupViewModel(_storageService, _ea, gitService, gitDialogs);
        startupWindow.DataContext = startupVM;
        startupWindow.Owner = Application.Current.MainWindow;

        startupVM.ProductSelected += (recentProduct) =>
        {
            if (recentProduct != null)
            {
                AsyncAppConfig(_storageService, recentProduct);
            }
            startupWindow.DialogResult = true;
            startupWindow.Close();
        };

        if (startupWindow.ShowDialog() == true)
        {
            _ea.GetEvent<RefreshExplorerEvent>().Publish("启动加载");
            _ea.GetEvent<MessageEvent>().Publish("ProjectSelected");
        }
    }

    private void OnExit()
    {
        Application.Current.Shutdown();
    }

    #endregion

    #region 产品

    // 使用 ListCollectionView 来支持分组
    public ICollectionView GroupedProducts { get; private set; }

    private List<RecentProductModel> _allProducts = new();
    public ObservableCollection<RecentProductModel> FilteredProducts { get; } = new();

    private string _searchText;
    public string SearchText { get => _searchText; set { SetProperty(ref _searchText, value); FilterProducts(); } }

    private string _productName = "";
    public string ProductName
    {
        get => _productName;
        set => SetProperty(ref _productName, value);
    }

    private bool _isProductPanelOpen;
    public bool IsProductPanelOpen
    {
        get => _isProductPanelOpen;
        set
        {
            // 从 true → false 时，记录自动关闭时间戳（供 ToggleProductCommand 防抖，
            // 避免 StaysOpen=False 的Popup刚被点击关闭、同一波点击又把面板重新打开）
            if (_isProductPanelOpen && !value)
                _productPanelClosedAt = DateTime.UtcNow;

            SetProperty(ref _isProductPanelOpen, value);
        }
    }

    private RecentProductModel _selectedProduct;
    public RecentProductModel SelectedProduct
    {
        get => _selectedProduct;
        set => SetProperty(ref _selectedProduct, value);
    }

    public DelegateCommand<RecentProductModel> OpenProductCommand { get; }
    public DelegateCommand OpenFolderCommand { get; }
    public DelegateCommand ToggleProductCommand { get; }

    private void OnOpenProduct(RecentProductModel product)
    {
        // 优先使用参数，参数为空则使用属性
        var target = product ?? SelectedProduct;

        if (target == null) return;

        // 核心逻辑：如果点击的产品不属于当前工作空间，自动执行环境切换
        if (target.WorkspaceName != _storageService.ConfigModel.CurrentWorkspaceName)
        {
            // 内部会更新 CurrentWorkspaceName 并保存配置
            _storageService.SyncConfigEnvironment(target.WorkspaceName, target.Name, target.Version);
        }

        // 2. 【防御性修复】确保 target.Path 是最新的
        // 防止因为某些极端情况导致 target.Path 还是旧的
        string verifiedPath = _storageService.GetVersionRoot(target.WorkspaceName, target.Name, target.Version);
        target.Path = verifiedPath;


        // 检查路径真实性
        if (!Directory.Exists(target.Path))
        {
            MessageBox.Show($"产品路径不存在: \n{target.Path}", "提示");
            return;
        }


        AsyncAppConfig(_storageService, target);

        _ea.GetEvent<RefreshExplorerEvent>().Publish("切换产品");

        _ea.GetEvent<MessageEvent>().Publish("ProjectSelected");

        _ea.GetEvent<MessageEvent>().Publish("ActivityUpdated");

        IsProductPanelOpen = false;

    }

    private void AsyncAppConfig(IStorageService storage, RecentProductModel recentProduct)
    {
        var product = storage.ActivateProduct(recentProduct);

        if (product != null)
        {
            // 成功激活
            _appContext.SetActiveProduct(product, product.ActiveVersionModel);

            string displayInfo = $"{product.ProductName} {product.ActiveVersionModel.VersionNumber}";
            _ea.GetEvent<ProductChangedEvent>().Publish(displayInfo);
            _ea.GetEvent<ProductEvent>().Publish();

            // 切换产品 = 可能换了工作空间：把 Git 模块指向新空间根目录
            PublishWorkspaceRepository();
        }
        else
        {
            // 激活失败的处理：清除当前上下文
            _appContext.SetActiveProduct(null, null);
            // 通知状态栏复位（旧实现不发布，状态栏一直显示上一个产品，与实际上下文不一致）
            _ea.GetEvent<ProductChangedEvent>().Publish("");

            MessageBox.Show("无法激活该项目，配置可能已被手动更改或删除。请尝试重新扫描工作空间。", "提示");
        }
    }

    /// <summary>
    /// 把当前工作空间的根目录交给 Git 模块接管（幂等：已有仓库只是重新打开，
    /// 没有则按"工作空间默认 git 管理"初始化）。没有这一步，切换/重启后
    /// Git 模块没有打开任何仓库，状态栏的更改数/分支就无从显示。
    /// </summary>
    private void PublishWorkspaceRepository()
    {
        try
        {
            var wsName = _storageService.CurrentWorkspace?.Name;
            if (string.IsNullOrEmpty(wsName)) return;

            _ea.GetEvent<WorkspaceGitInitRequestedEvent>()
                .Publish(Path.Combine(_storageService.WorkspacesRoot, wsName));
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("MainWindow", $"工作空间 Git 仓库接管失败: {ex.Message}");
        }
    }

    public async Task LoadRecentProductsAsync()
    {
        _allProducts.Clear();

        var config = _storageService.ConfigModel;
        var currentWsName = config.CurrentWorkspaceName;


        // 获取当前激活的产品名和版本
        var activeProdName = _appContext.CurrentProductModel?.ProductName;
        var activeVerNum = _appContext.CurrentVersionModel?.VersionNumber;


        // 遍历所有工作空间
        foreach (var workspace in config.Workspaces.Values)
        {
            var recentProducts = _storageService.BuildFromWorkspace(workspace);
            foreach (var p in recentProducts)
            {
                p.WorkspaceName = workspace.Name;
                // 设置分组逻辑
                p.GroupHeader = (workspace.Name == currentWsName)
                    ? $"活动工作空间 ({workspace.Name})"
                    : "其他";

                // 标记当前正在使用的产品（可以在 UI 上加个打勾图标）
                p.IsActive = (p.Name == activeProdName && p.Version == activeVerNum);

                _allProducts.Add(p);
            }
        }

        FilterProducts();

        // 创建分组视图
        GroupedProducts = CollectionViewSource.GetDefaultView(FilteredProducts);
        GroupedProducts.GroupDescriptions.Clear();
        // 按 GroupHeader 分组
        GroupedProducts.GroupDescriptions.Add(new PropertyGroupDescription(nameof(RecentProductModel.GroupHeader)));

        RaisePropertyChanged(nameof(GroupedProducts));
    }

    private void FilterProducts()
    {
        FilteredProducts.Clear();
        var list = string.IsNullOrWhiteSpace(SearchText)
            ? _allProducts
            : _allProducts.Where(p => p.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase));

        foreach (var p in list.OrderByDescending(x => x.LastOpened))
            FilteredProducts.Add(p);
    }

    private void OnOpenFolder()
    {
        var dialog = new OpenFolderDialog { Title = "选择版本目录 (例如: V3.0)" };
        if (dialog.ShowDialog() != true) return;

        string selectedPath = dialog.FolderName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // 1. 核心改进：从物理路径解析结构 (Workspaces\{ws}\{product}\{version})
        var info = _storageService.ParseManagedPath(selectedPath);

        if (info == null)
        {
            MessageBox.Show("所选文件夹不符合标准的目录结构：\n...\\Workspaces\\工作空间\\产品名\\版本号\n\n请确保在 Workspaces 目录下选择具体的版本文件夹。", "结构识别失败");
            return;
        }

        // 2. 自动同步配置环境 (即使 CurrentWorkspace 是 null 也能处理)
        _storageService.SyncConfigEnvironment(info.Value.ws, info.Value.product, info.Value.version);

        // 3. 构建最近项目并打开
        var recentProduct = new RecentProductModel
        {
            Name = info.Value.product,
            Path = selectedPath,
            Version = info.Value.version,
            LastOpened = DateTime.Now
        };
        AsyncAppConfig(_storageService, recentProduct);

        _ea.GetEvent<RefreshExplorerEvent>().Publish("打开产品");

        _ea.GetEvent<MessageEvent>().Publish("ProjectSelected");
    }

    #endregion

    #region 侧边栏

    private string _currentActiveView = string.Empty;
    public string CurrentActiveView
    {
        get => _currentActiveView;
        set => SetProperty(ref _currentActiveView, value);
    }


    private const double DefaultHeight = 300;
    private const double DefaultWidth = 300;

    private double _lastTreeWidth = DefaultWidth;

    private double _lastAiWidth = DefaultWidth;

    private double _lastLogHeight = DefaultHeight;

    private bool _isAllOpen = false;
    public bool IsAllOpen
    {
        get => _isAllOpen;
        set => SetProperty(ref _isAllOpen, value);
    }



    private bool _isAiOpen = false;
    public bool IsAiOpen
    {
        get => _isAiOpen;
        set => SetProperty(ref _isAiOpen, value);
    }

    private bool _isLogOpen = false;
    public bool IsLogOpen
    {
        get => _isLogOpen;
        set => SetProperty(ref _isLogOpen, value);
    }

    private bool _isTreeOpen = true;
    public bool IsTreeOpen
    {
        get => _isTreeOpen;
        set => SetProperty(ref _isTreeOpen, value);
    }

    private GridLength _treePanelWidth = new GridLength(300);
    public GridLength TreePanelWidth
    {
        get => _treePanelWidth;
        set
        {
            if (SetProperty(ref _treePanelWidth, value))
            {
                // 只要宽度发生变化，自动维护状态
                if (value.Value > 0)
                {
                    _lastTreeWidth = value.Value;
                    IsTreeOpen = true;  // 宽度大于0，必然是打开
                }
                else
                {
                    IsTreeOpen = false; // 宽度等于0，必然是折叠
                }
            }
        }
    }


    private LogPanelMode _logMode = LogPanelMode.Full;
    public LogPanelMode LogMode
    {
        get => _logMode;
        set => SetProperty(ref _logMode, value);

    }


    private GridLength _aiPanelWidth = new GridLength(0);
    public GridLength AiPanelWidth
    {
        get => _aiPanelWidth;
        set
        {
            SetProperty(ref _aiPanelWidth, value);
            if (value.Value > 0) _lastAiWidth = value.Value;
        }
    }

    private GridLength _logPanelHeight = new GridLength(0);
    public GridLength LogPanelHeight
    {
        get => _logPanelHeight;
        set
        {
            SetProperty(ref _logPanelHeight, value);
            if (value.Value > 0) _lastLogHeight = value.Value;
        }
    }


    private void OnAiNavigateCommand(string payload)
    {
        var parts = payload.Split('|'); // 拆分 TestExecution 和 参数部分
        var viewName = parts[0];
        var p = new NavigationParameters();

        if (parts.Length > 1)
        {
            // 拆分 AutoRun=Pick&CaseName=登录
            var queryParams = parts[1].Split('&');
            foreach (var query in queryParams)
            {
                var kv = query.Split('=');
                if (kv.Length == 2) p.Add(kv[0], kv[1]);
            }
        }

        // 导航
        if (viewName.Equals("Explorer", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenExplorePanel();
            _regionManager.RequestNavigate("ExplorerRegion", "ExplorerPanel");
            _regionManager.RequestNavigate("ContentRegion", "HelloView");
            _appContext.CurrentView = "ExplorerPanel";
        }
        else if (viewName.Equals("TestRunView", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenExplorePanel();
            _regionManager.RequestNavigate("ExplorerRegion", "TestRunView", p);
            _regionManager.RequestNavigate("ContentRegion", "Webview", p);
            _appContext.CurrentView = "TestRunView";
        }
        else if (viewName.Equals("CodegenView", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenExplorePanel();
            _regionManager.RequestNavigate("ExplorerRegion", "TestRunView");
            _regionManager.RequestNavigate("ContentRegion", "CodegenView");
            _appContext.CurrentView = "CodegenView";

        }
        else if (viewName.Equals("SecurityToolsView", StringComparison.OrdinalIgnoreCase))
        {
            //_regionManager.RequestNavigate("ExplorerRegion", "ExplorerPanel");
            _regionManager.RequestNavigate("ContentRegion", "SecurityToolsView");
            _appContext.CurrentView = "SecurityToolsView";

        }
        else if (viewName.Equals("PerformanceView", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenExplorePanel();
            _regionManager.RequestNavigate("ExplorerRegion", "PerformanceView", p);
            _regionManager.RequestNavigate("ContentRegion", "Webview", p);
            _appContext.CurrentView = "PerformanceView";

        }
        else if (viewName.Equals("DeployView", StringComparison.OrdinalIgnoreCase))
        {
            //_regionManager.RequestNavigate("ExplorerRegion", "ExplorerPanel");
            _regionManager.RequestNavigate("ContentRegion", "DeployView");
            _appContext.CurrentView = "DeployView";

        }
        else if (viewName.Equals("MonitorView", StringComparison.OrdinalIgnoreCase))
        {
            // 稳定性测试（侧栏第 4 项）。旧代码没有这个分支，AI 说"去稳定性测试"会落到
            // else 回首页；而侧栏自己走的是 MonitorView，两边对不上。
            _regionManager.RequestNavigate("ContentRegion", "MonitorView", p);
            _appContext.CurrentView = "MonitorView";

        }
        else if (viewName.Equals("NodeExporterView", StringComparison.OrdinalIgnoreCase))
        {
            // ★ 2026-10-31：NodeExporterView **这个视图在产品里不存在**（只有 MonitorView）。
            //   老 SwitchView 把 "stability" 映射到它，RequestNavigate 静默失败，
            //   CurrentView 却写成 "NodeExporterView" 这个幽灵值 —— agent 之后一直以为自己
            //   站在稳定性页。这里保留分支只为兼容历史调用方（老提示词/脚本可能还记得这个名字），
            //   实际导航到 MonitorView。
            LogService.Instance.AddLog("MainWindowViewModel",
                "收到 NodeExporterView 导航请求：该视图不存在，已改为 MonitorView", "warning");
            _regionManager.RequestNavigate("ContentRegion", "MonitorView", p);
            _appContext.CurrentView = "MonitorView";

        }
        else if (viewName.Equals("SosView", StringComparison.OrdinalIgnoreCase))
        {
            _regionManager.RequestNavigate("ContentRegion", "SosView", p);
            _appContext.CurrentView = "SosView";

        }
        else if (viewName.Equals("ElectricalDesignView", StringComparison.OrdinalIgnoreCase))
        {
            _regionManager.RequestNavigate("ContentRegion", "ElectricalDesignView", p);
            _appContext.CurrentView = "ElectricalDesignView";

        }
        else if (viewName.Equals("MindFlowView", StringComparison.OrdinalIgnoreCase))
        {
            _regionManager.RequestNavigate("ContentRegion", "MindFlowView", p);
            _appContext.CurrentView = "MindFlowView";

        }
        else if (viewName.Equals("ScenarioView", StringComparison.OrdinalIgnoreCase))
        {
            _regionManager.RequestNavigate("ContentRegion", "ScenarioView", p);
            _appContext.CurrentView = "ScenarioView";

        }
        else if (viewName.Equals("GitControlView", StringComparison.OrdinalIgnoreCase))
        {
            OpenGitChangesPanel();

        }
        else if (viewName.Equals("TasksView", StringComparison.OrdinalIgnoreCase))
        {
            // ★ 2026-12-07（G5）：任务中心。漏了这个分支的后果是 AI 说"打开任务中心"落到
            //   else 回首页，而 CurrentView 又被写成 ExplorerPanel —— agent 之后一直以为自己
            //   站在资源管理器。StudioViewCatalogTests 专门钉"目录里每个 Key 都有分支"。
            _regionManager.RequestNavigate("ContentRegion", "TasksView", p);
            _appContext.CurrentView = "TasksView";

        }
        else if (viewName.Equals("FileHistoryView", StringComparison.OrdinalIgnoreCase))
        {
            // ★ 2026-12-08（G9）：文件历史。同样不能漏分支 —— 漏了 AI 说"打开历史"会静默回首页。
            _regionManager.RequestNavigate("ContentRegion", "FileHistoryView", p);
            _appContext.CurrentView = "FileHistoryView";

        }
        else
        {
            OnOpenExplorePanel();
            _regionManager.RequestNavigate("ExplorerRegion", "ExplorerPanel");
            _regionManager.RequestNavigate("ContentRegion", "HelloView");
            _appContext.CurrentView = "ExplorerPanel";
        }
    }

    private void OnSplitterDragCompleted(SplitterDragCompletedPayload payload)
    {
        switch (payload.Target)
        {
            case "Tree":
                _lastTreeWidth = payload.Size;
                IsTreeOpen = true;
                break;
            case "Ai":
                _lastAiWidth = payload.Size;
                IsAiOpen = true;
                break;
            case "Log":
                _lastLogHeight = payload.Size;
                IsLogOpen = true;
                break;
        }
    }

    private void OnOpenAllPanelEvent()
    {
        if (IsAllOpen)
        {
            TreePanelWidth = new GridLength(_lastTreeWidth);
            AiPanelWidth = new GridLength(_lastAiWidth);
            LogPanelHeight = new GridLength(_lastLogHeight);
            IsTreeOpen = IsAiOpen = IsLogOpen = true;
            IsAllOpen = false;
        }
        else
        {
            TreePanelWidth = new GridLength(0);
            AiPanelWidth = new GridLength(0);
            LogPanelHeight = new GridLength(0);
            IsTreeOpen = IsAiOpen = IsLogOpen = false;
            IsAllOpen = true;
        }
    }

    public void OnOpenExplorePanel()
    {
        TreePanelWidth = IsTreeOpen ? new GridLength(_lastTreeWidth) : new GridLength(DefaultWidth);
        IsTreeOpen = !IsTreeOpen;
    }

    private void OnToggleExplorePanel()
    {
        TreePanelWidth = IsTreeOpen ? new GridLength(0) : new GridLength(_lastTreeWidth);
    }


    private void NavigateOrCollapse(string viewName)
    {
        // 情况 1: 面板已经打开，且点击的是当前同一个面板 -> 关闭它
        if (IsAiOpen && CurrentActiveView == viewName)
        {
            AiPanelWidth = new GridLength(0);
            IsAiOpen = false;
            CurrentActiveView = string.Empty; // 清空高亮
        }
        // 情况 2: 面板是关闭的，或者切换到了另一个面板 -> 打开并导航
        else
        {
            AiPanelWidth = new GridLength(_lastAiWidth);
            IsAiOpen = true;

            // 执行导航并通知 UI 高亮
            _regionManager.RequestNavigate("AiChatRegion", viewName);
            CurrentActiveView = viewName;
        }
    }


    private void OnToggleAiChatPanel()
    {
        NavigateOrCollapse("ChatPanel");
    }

    private void OnToggleChatPanel()
    {
        AiPanelWidth = IsAiOpen ? new GridLength(0) : new GridLength(_lastAiWidth);
        IsAiOpen = !IsAiOpen;

    }

    private void OnToggleTestPanelCommand()
    {
        NavigateOrCollapse("TestPanel");
    }


    public void OnOpenAiChatPanel()
    {
        AiPanelWidth = IsAiOpen ? new GridLength(_lastAiWidth) : new GridLength(DefaultWidth);
        IsAiOpen = !IsAiOpen;
    }

    private void OnToggleLogPanel()
    {
        LogPanelHeight = IsLogOpen ? new GridLength(0) : new GridLength(_lastLogHeight);
        IsLogOpen = !IsLogOpen;
    }

    private void OnOpenLogPanel()
    {
        LogPanelHeight = IsAiOpen ? new GridLength(_lastAiWidth) : new GridLength(DefaultWidth);
        IsLogOpen = !IsLogOpen;
    }

    private void OnOpenUserProfile()
    {
        // 调用弹窗，参数依次是：弹窗名、参数、回调函数
        _dialogService.Show("UserProfile", null, r =>
        {
            // 这里的 r 就是弹窗返回的 IDialogResult
            if (r.Result == ButtonResult.OK)
            {

                //_log.AddLog("MainWindow", "用户配置已保存", "info");
            }
            else
            {
                //_log.AddLog("MainWindow", "用户取消配置", "info");
            }
        });
    }

    private void OnOpenMcpCommand()
    {
        // 调用弹窗，参数依次是：弹窗名、参数、回调函数
        _dialogService.Show("AiManagerView", null, r =>
        {
            // 这里的 r 就是弹窗返回的 IDialogResult
            if (r.Result == ButtonResult.OK)
            {

                _log.AddLog("MainWindow", "MCP配置已保存", "info");
            }
            else
            {
                //_log.AddLog("MainWindow", "用户取消配置", "info");
            }
        });
    }


    private void OnOpenSettingPanel()
    {
        // 调用弹窗，参数依次是：弹窗名、参数、回调函数
        _dialogService.Show("ConfigView", null, r =>
        {
            // 这里的 r 就是弹窗返回的 IDialogResult
            if (r.Result == ButtonResult.OK)
            {

                //_log.AddLog("MainWindow", "配置已保存", "info");
            }
            else
            {
                //_log.AddLog("MainWindow", "用户取消配置", "info");
            }
        });
    }

    private void OnOpenDashboard()
    {
        _regionManager.RequestNavigate("ContentRegion", "HelloView");

        //_log.AddLog("MainWindow", "Dashboard 打开成功", "info");
    }

    private void OnOpenSetting()
    {
        // 调用弹窗，参数依次是：弹窗名、参数、回调函数
        _dialogService.Show("SettingView", null, r =>
        {
            // 这里的 r 就是弹窗返回的 IDialogResult
            if (r.Result == ButtonResult.OK)
            {

                //_log.AddLog("MainWindow", "配置已保存", "info");
            }
            else
            {
                //_log.AddLog("MainWindow", "用户取消配置", "info");
            }
        });

    }

    private void OnOpenAbout()
    {
        var dialog = new AboutView();

        dialog.Owner = Application.Current.MainWindow;


        if (dialog.ShowDialog() == true)
        {
            //_log.AddLog("MainWindow", "about", "info");

        }
    }

    private void OnOpenGeneratePanel(GenerationMode mode)
    {
        var p = new DialogParameters { { "mode", mode } };

        // 调用弹窗，参数依次是：弹窗名、参数、回调函数
        _dialogService.Show("GenerationPanel", p, r =>
        {
            // 这里的 r 就是弹窗返回的 IDialogResult
            if (r.Result == ButtonResult.OK)
            {
                //_log.AddLog("MainWindow", " >>> UserProfile Config successfully", "info");
            }
            else
            {
                //_log.AddLog("MainWindow", "用户取消生成", "warning");
            }
        });

    }

    private void OnShowNotification(NotificationModel notification)
    {
        Notifications.Insert(0, notification); // 最新的在最上面
        IsNotificationPanelOpen = true;

        // 自动关闭（Info/Success 5秒后自动消失）
        if (notification.AutoDismiss)
        {
            Task.Delay(5000).ContinueWith(_ =>
            {
                Application.Current.Dispatcher.Invoke(() => Notifications.Remove(notification));
            });
        }
    }


    #endregion

    #region 日志

    // 日志面板起始列
    private int _logStartColumn = 0;
    public int LogStartColumn
    {
        get => _logStartColumn;
        set => SetProperty(ref _logStartColumn, value);
    }

    // 日志面板跨列数
    private int _logColumnSpan = 5;
    public int LogColumnSpan
    {
        get => _logColumnSpan;
        set => SetProperty(ref _logColumnSpan, value);
    }

    // Tree 跨行数
    private int _treeRowSpan = 1;
    public int TreeRowSpan
    {
        get => _treeRowSpan;
        set => SetProperty(ref _treeRowSpan, value);
    }

    // AI 跨行数
    private int _aiRowSpan = 1;
    public int AiRowSpan
    {
        get => _aiRowSpan;
        set => SetProperty(ref _aiRowSpan, value);
    }

    // 实现 UpdateProduct 方法
    private void UpdateProduct(string info)
    {
        // 始终以 AppContext 中真正激活的模型为准
        if (_appContext.CurrentProductModel != null && _appContext.CurrentVersionModel != null)
        {
            ProductName = string.IsNullOrEmpty(info) ? "选择产品" : info;
        }
        else
        {
            ProductName = "未选择产品";
        }

        // 刷新 Popup
        LoadRecentProductsAsync();
    }

    private Thickness _treeMargin;
    public Thickness TreeMargin
    {
        get => _treeMargin;
        set => SetProperty(ref _treeMargin, value);
    }

    private Thickness _aiMargin;
    public Thickness AiMargin
    {
        get => _aiMargin;
        set => SetProperty(ref _aiMargin, value);
    }

    private Thickness _logMargin;
    public Thickness LogMargin
    {
        get => _logMargin;
        set => SetProperty(ref _logMargin, value);
    }


    private void UpdateLogLayout111(LogPanelMode logMode)
    {
        LogMode = logMode; // 更新属性以触发 UI 刷新
        switch (LogMode)
        {
            case LogPanelMode.Full:
                // 日志占满底部5列，tree和ai都只在上面
                LogStartColumn = 0;
                LogColumnSpan = 5;
                TreeRowSpan = 1;
                AiRowSpan = 1;
                break;

            case LogPanelMode.MiddleOnly:
                // 日志只占中间1列，tree和ai都延伸到底部
                LogStartColumn = 2;
                LogColumnSpan = 1;
                TreeRowSpan = 3;
                AiRowSpan = 3;
                break;

            case LogPanelMode.LeftAndMiddle:
                // 日志占左+中(col 0~2)，ai延伸到底部
                LogStartColumn = 0;
                LogColumnSpan = 3;
                TreeRowSpan = 1;
                AiRowSpan = 3;
                break;

            case LogPanelMode.RightAndMiddle:
                // 日志占中+右(col 2~4)，tree延伸到底部
                LogStartColumn = 2;
                LogColumnSpan = 3;
                TreeRowSpan = 3;
                AiRowSpan = 1;
                break;
        }
    }


    private void UpdateLogLayout(LogPanelMode logMode)
    {
        LogMode = logMode; // 更新属性以触发 UI 刷新
        switch (LogMode)
        {
            case LogPanelMode.Full:
                // 日志占满底部5列，tree和ai都只在上面
                LogStartColumn = 0;
                LogColumnSpan = 5;
                TreeRowSpan = 1;
                AiRowSpan = 1;

                // Tree 和 AI 底部与 Splitter 留出间距，Log 左右留间距
                TreeMargin = new Thickness(0, 0, 0, 0);
                AiMargin = new Thickness(0, 0, 0, 0);
                LogMargin = new Thickness(4, 0, 4, 4); // 底部留 4px 给窗口边缘
                break;

            case LogPanelMode.MiddleOnly:
                // 日志只占中间1列，tree和ai都延伸到底部
                LogStartColumn = 2;
                LogColumnSpan = 1;
                TreeRowSpan = 3;
                AiRowSpan = 3;

                // Tree 和 AI 延展到底部，底部各留 4px；Log 夹在中间，上下左右贴好
                TreeMargin = new Thickness(0, 0, 0, 4);
                AiMargin = new Thickness(0, 0, 0, 4);
                LogMargin = new Thickness(0, 0, 0, 4);
                break;

            case LogPanelMode.LeftAndMiddle:
                // 日志占左+中(col 0~2)，ai延伸到底部
                LogStartColumn = 0;
                LogColumnSpan = 3;
                TreeRowSpan = 1;
                AiRowSpan = 3;

                TreeMargin = new Thickness(0, 0, 0, 0);
                AiMargin = new Thickness(0, 0, 0, 4); // 只有 AI 到底部
                LogMargin = new Thickness(4, 0, 0, 4);
                break;

            case LogPanelMode.RightAndMiddle:
                // 日志占中+右(col 2~4)，tree延伸到底部
                LogStartColumn = 2;
                LogColumnSpan = 3;
                TreeRowSpan = 3;
                AiRowSpan = 1;

                TreeMargin = new Thickness(0, 0, 0, 4); // 只有 Tree 到底部
                AiMargin = new Thickness(0, 0, 0, 0);
                LogMargin = new Thickness(0, 0, 4, 4);
                break;
        }
    }


    #endregion

    #region 导航

    // 控制调试条显隐
    private bool _isDebugToolbarVisible = false;
    public bool IsDebugToolbarVisible
    {
        get => _isDebugToolbarVisible;

        set => SetProperty(ref _isDebugToolbarVisible, value);
    }

    // 之前定义的属性
    private string _currentView;
    public string CurrentView
    {
        get => _currentView;
        set => SetProperty(ref _currentView, value);
    }

    private string _currentStep = "0";
    public string CurrentStep
    {
        get => _currentStep;
        set => SetProperty(ref _currentStep, value);
    }

    private string _sidebarTitle = "资源管理器";
    public string SidebarTitle
    {
        get => _sidebarTitle;
        set => SetProperty(ref _sidebarTitle, value);
    }

    // 导航参数
    private void NavigateWithParam(string step, NavigationParameters p)
    {
        CurrentStep = step;
        if (step == "1")
        {
            _regionManager.RequestNavigate("ExplorerRegion", "TestRunView", p);
            _regionManager.RequestNavigate("ContentRegion", "Webview", p);
        }
    }

    // 辅助方法：定义每个 Step 默认应该显示的 Content 视图
    private string GetTargetContentViewName(string step)
    {
        return step switch
        {
            "0" => "HelloView",
            "1" => "Webview",
            "2" => "CodegenView",
            "3" => "SecurityToolsView",
            "4" => "MonitorView",
            "5" => "Webview",
            "6" => "DeployView",
            "7" => "SosView",
            _ => string.Empty
        };
    }

    private void OnContentRegionNavigated(object sender, RegionNavigationEventArgs e)
    {
        // 自动获取当前导航到的 View 名称（例如 "HelloView" 或 "EditorView"）
        CurrentView = e.Uri.ToString();

        // 只有 AvalonView 是带状态栏编辑信息的编辑器；离开它立即隐藏光标/编码/已保存，
        // 否则首页、监控页会残留上一个编辑器留下的假状态。
        if (!string.Equals(CurrentView, "AvalonView", StringComparison.OrdinalIgnoreCase))
            IsEditorContext = false;
    }

    private void OnExecuteNav(string step)
    {
        if (_appContext.Isrunning)
        {
            IsRunning = true;

            return;
        }


        // --- 新增：获取当前 ContentRegion 正在显示的视图名称 ---
        var currentActiveView = _regionManager.Regions["ContentRegion"].ActiveViews.FirstOrDefault()?.GetType().Name;

        // --- 新增：获取该 Step 预期对应的 Content 视图名称 ---
        string targetView = GetTargetContentViewName(step);


        // 判断逻辑修改：
        // 只有当 [Step 相同] 且 [当前内容区显示的就是该 Step 的主视图] 时，才执行“折叠/展开”
        if (CurrentStep == step && currentActiveView == targetView)
        {
            IsExplorerBadgeVisible = false;

            _internalCount = 0;
            // 再次点击当前图标 -> 切换侧边栏显隐
            TreePanelWidth = TreePanelWidth.Value > 0 ? new GridLength(0) : new GridLength(300);
        }
        else
        {
            // 否则：不论是切换了功能模块，还是从“文档编辑状态”跳回“主状态”，都执行导航

            // 自动展开/关闭侧边栏逻辑
            // ★ 2026-12-07（G5）：任务中心也不需要资源树（它是全局面板，与当前产品/版本无关）
            if (step == "3" || step == "4" || step == "6" || step == "7" || step == "8" || step == "9"
                || step == "11")
            {
                TreePanelWidth = new GridLength(0);
            }
            else
            {

                TreePanelWidth = new GridLength(300);
            }

            // 点击新图标 -> 确保打开并切换内容

            IsDebugToolbarVisible = (step == "1");

            CurrentStep = step; // 这一步会触发 XAML 中的 Style Triggers

            // 执行真正的导航逻辑
            Navigate(step);
        }
    }

    private void Navigate(string step)
    {

        //var contentRegion = _regionManager.Regions["ContentRegion"];
        //contentRegion.RemoveAll();
        switch (step)
        {
            case "0":
                SidebarTitle = "资源管理器";

                var parameters = new NavigationParameters();

                parameters.Add("SidebarTitle", SidebarTitle);

                _regionManager.RequestNavigate("ExplorerRegion", "ExplorerPanel", parameters);

                _regionManager.RequestNavigate("ContentRegion", "HelloView", r =>
                {
                    if (r.Exception != null)
                    {
                        MessageBox.Show(r.Exception.ToString());
                    }
                    else
                    {
                        //MessageBox.Show("导航成功");
                    }
                });

                _appContext.CurrentView = "ExplorerPanel";
                break;

            case "1":
                SidebarTitle = "功能测试";
                var p = new NavigationParameters();
                p.Add("Mode", "Automation"); // 标记现在是自动化模式
                _regionManager.RequestNavigate("ExplorerRegion", "TestRunView");
                _regionManager.RequestNavigate("ContentRegion", "Webview", p);
                _appContext.CurrentView = "TestRunView";
                break;

            case "2":
                SidebarTitle = "Codegen";
                _regionManager.RequestNavigate("ExplorerRegion", "TestRunView");
                //_regionManager.RequestNavigate("ContentRegion", "ApiTester");
                _regionManager.RequestNavigate("ContentRegion", "CodegenView");
                // ★ 2026-10-31：原来写的是 "TestRunView"（ExploreRegion 的名字），
                //   可侧栏高亮判的是 ContentRegion 的名字（TargetView=CodegenView），
                //   而且 agent 读到的"当前页面"也跟着变成功能测试页 —— 一处赋值两个错。
                _appContext.CurrentView = "CodegenView";

                break;

            ///// 导航时传参
            ///
            ///var param = new NavigationParameters { { "tab", 5 } }; // Nuclei 是第5个tab（0-based）
            ///_regionManager.RequestNavigate("ContentRegion", "SecurityToolsView", param);

            case "3":
                SidebarTitle = "安全测试";
                //_regionManager.RequestNavigate("ExplorerRegion", "TestRunView");
                //_regionManager.RequestNavigate("ContentRegion", "ApiTester");
                _regionManager.RequestNavigate("ContentRegion", "SecurityToolsView");
                // ★ 2026-10-31：这一支原来**根本不写 CurrentView**，于是切到安全测试后，
                //   CurrentView 还停在上一个页面 —— agent 被明确告知"你在功能测试页"，
                //   用户在安全测试页问"这个页面的东西"，模型就答非所问。
                _appContext.CurrentView = "SecurityToolsView";
                break;

            case "4":
                SidebarTitle = "稳定性测试";
                //_regionManager.RequestNavigate("ExplorerRegion", "TestRunView");
                //_regionManager.RequestNavigate("ContentRegion", "ApiTester");
                _regionManager.RequestNavigate("ContentRegion", "MonitorView");
                // ★ 2026-10-31：同上一支，原来漏写 CurrentView。
                _appContext.CurrentView = "MonitorView";
                break;

            case "5":
                SidebarTitle = "性能测试";
                p = new NavigationParameters();
                p.Add("Mode", "Automation"); // 标记现在是自动化模式
                _regionManager.RequestNavigate("ExplorerRegion", "PerformanceView");
                _regionManager.RequestNavigate("ContentRegion", "Webview", p);
                _appContext.CurrentView = "PerformanceView";
                break;

            case "6":
                SidebarTitle = "主机运维";
                p = new NavigationParameters();
                p.Add("Mode", "Automation"); // 标记现在是自动化模式
                //_regionManager.RequestNavigate("ExplorerRegion", "ExplorerPanel");
                _regionManager.RequestNavigate("ContentRegion", "DeployView", p);
                _appContext.CurrentView = "DeployView";
                break;

            case "7":
                SidebarTitle = "SOS";
                p = new NavigationParameters();
                p.Add("Mode", "Automation"); // 标记现在是自动化模式
                //_regionManager.RequestNavigate("ExplorerRegion", "ExplorerPanel");
                _regionManager.RequestNavigate("ContentRegion", "SosView", p);
                _appContext.CurrentView = "SosView";
                break;

            case "8":
                SidebarTitle = "电气设计";
                p = new NavigationParameters();
                p.Add("Mode", "Automation"); // 标记现在是自动化模式
                _regionManager.RequestNavigate("ContentRegion", "ElectricalDesignView", p);
                _appContext.CurrentView = "ElectricalDesignView";
                break;

            case "9":
                SidebarTitle = "思维导图";
                p = new NavigationParameters();
                p.Add("Mode", "Automation"); // 标记现在是自动化模式
                _regionManager.RequestNavigate("ContentRegion", "MindFlowView", p);
                _appContext.CurrentView = "MindFlowView";
                break;

            case "10":
                SidebarTitle = "源代码管理";
                OpenGitChangesPanel();
                break;

            case "11":
                // ★ 2026-12-07（G5）：任务中心
                SidebarTitle = "任务中心";
                p = new NavigationParameters();
                p.Add("Mode", "Automation");
                _regionManager.RequestNavigate("ContentRegion", "TasksView", p);
                _appContext.CurrentView = "TasksView";
                break;

            case "12":
                // ★ 2026-12-08（G9）：文件历史 / 回退
                SidebarTitle = "文件历史";
                p = new NavigationParameters();
                p.Add("Mode", "Automation");
                _regionManager.RequestNavigate("ContentRegion", "FileHistoryView", p);
                _appContext.CurrentView = "FileHistoryView";
                break;
        }
    }

    /// <summary>
    /// 打开 Git 更改面板（源代码管理）。状态栏更改数、ActivityBar 角标、命令面板共用。
    /// </summary>
    private void OpenGitChangesPanel()
    {
        OnOpenExplorePanel();
        _regionManager.RequestNavigate("ExplorerRegion", GitViewNames.GitControl);
        _appContext.CurrentView = "GitControlView";
    }

    #endregion
}


public static class CornerClip
{
    public static readonly DependencyProperty RadiusProperty =
        DependencyProperty.RegisterAttached(
            "Radius", typeof(CornerRadius), typeof(CornerClip),
            new PropertyMetadata(new CornerRadius(0), OnRadiusChanged));

    public static void SetRadius(FrameworkElement element, CornerRadius value) =>
        element.SetValue(RadiusProperty, value);
    public static CornerRadius GetRadius(FrameworkElement element) =>
        (CornerRadius)element.GetValue(RadiusProperty);

    private static void OnRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;

        fe.SizeChanged -= OnSizeChanged;
        fe.SizeChanged += OnSizeChanged;
        UpdateClip(fe); // 立即应用一次（应对已经有尺寸的情况）
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateClip((FrameworkElement)sender);

    private static void UpdateClip(FrameworkElement fe)
    {
        var r = GetRadius(fe);
        double w = fe.ActualWidth, h = fe.ActualHeight;
        if (w <= 0 || h <= 0) { fe.Clip = null; return; }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(r.TopLeft, 0), true, true);
            ctx.LineTo(new Point(w - r.TopRight, 0), true, false);
            ctx.ArcTo(new Point(w, r.TopRight), new Size(r.TopRight, r.TopRight), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(new Point(w, h - r.BottomRight), true, false);
            ctx.ArcTo(new Point(w - r.BottomRight, h), new Size(r.BottomRight, r.BottomRight), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(new Point(r.BottomLeft, h), true, false);
            ctx.ArcTo(new Point(0, h - r.BottomLeft), new Size(r.BottomLeft, r.BottomLeft), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(new Point(0, r.TopLeft), true, false);
            ctx.ArcTo(new Point(r.TopLeft, 0), new Size(r.TopLeft, r.TopLeft), 0, false, SweepDirection.Clockwise, true, false);
        }
        geo.Freeze();
        fe.Clip = geo;
    }
}