using Core.Events;
using Core.Interfaces;
using Core.Models;
using Shared.Extensions;
using Shared.Helpers;
using Core.Helpers;
using Shared.Services;
using Core.Services;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using Tools.Services;

namespace TestModule.ViewModels;

// 时长类定义
public record DurationOption(string Label, int Minutes);

public class ConfigViewModel : BindableBase, IDialogAware
{

    #region 通用

    public string Title => "运行配置";

    private string _formTitle = "新增产品";
    public string FormTitle
    {
        get => _formTitle;
        set => SetProperty(ref _formTitle, value);
    }


    private bool _isPasswordVisible = false;
    public bool IsPasswordVisible
    {
        get => _isPasswordVisible;
        set => SetProperty(ref _isPasswordVisible, value);
    }

    private string _currentNav = "Workspace";
    public string CurrentNav
    {
        get => _currentNav;
        set => SetProperty(ref _currentNav, value);
    }

    private bool _isEnabled;
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    private bool _isAddVersion;
    public bool IsAddVersion
    {
        get => _isAddVersion;
        set => SetProperty(ref _isAddVersion, value);
    }

    private string _saveStatusText;
    public string SaveStatusText
    {
        get => _saveStatusText;
        set => SetProperty(ref _saveStatusText, value);
    }

    public Action<bool> CloseAction { get; set; }
    public DelegateCommand CancelCommand { get; }

    public DelegateCommand TogglePasswordCommand { get; }

    #endregion

    #region ctor

    private IStorageService _storageService;

    private readonly IEventAggregator _ea;

    private readonly IStudioInterface _appContext;

    private ISosCommandService _sosCommandService;

    public ConfigViewModel(
        IEventAggregator eventAggregator,
        IStorageService localStorageService,
        ZenTaoViewModel zenTaoVM,
        IStudioInterface studioInterface,
        ISosCommandService sosCommandService,
        WeChatService weChatService,
            WeChatCallbackServer callbackServer
        )
    {
        _ea = eventAggregator;

        _appContext = studioInterface;

        _storageService = localStorageService;

        _sosCommandService = sosCommandService;

        _weChatService = weChatService;

        CancelCommand = new DelegateCommand(OnCancel);
        // 新增：重置/新建命令
        ResetFormCommand = new DelegateCommand(OnResetForm);

        TogglePasswordCommand = new DelegateCommand(() =>
            {
                IsPasswordVisible = !IsPasswordVisible;
            });


        JumpToWorkspaceConfigCommand = new DelegateCommand(() =>
        {
            CurrentNav = "Workspace";

            _ea.GetEvent<SwitchPanel>().Publish(CurrentNav);

        });

        JumpToProductConfigCommand = new DelegateCommand(() =>
        {
            CurrentNav = "Product";

            _ea.GetEvent<SwitchPanel>().Publish(CurrentNav);
        });

        //加载工作空间
        LoadWorkSpaceData();

        ActiveWorkspaceCommand = new DelegateCommand(OnActiveWorkspaceConfig);

        AddWorkspaceCommand = new DelegateCommand(OnAddWorkspace);

        DeleteWorkspaceCommand = new DelegateCommand<WorkspaceModel>(OnDeleteWorkspace);

        CancleAddWorkspaceCommand = new DelegateCommand(() => IsAddingNewWorkspace = !IsAddingNewWorkspace);

        ConfirmAddWorkspaceCommand = new DelegateCommand(OnConfirmAddWorkspace);

        OpenConfigDirCommand = new DelegateCommand(OnOpenConfigDir);

        ReloadConfigCommand = new DelegateCommand(OnReloadConfig);

        ScanWorkspacesCommand = new DelegateCommand(() =>
        {
            // LoadWorkSpaceData 内部会先 ScanWorkspacesFromDisk，这里直接重载即可
            LoadWorkSpaceData();
        });

        // 产品
        LoadProductConfig();
        AddNewProductCommand = new DelegateCommand(OnAddNewProduct);
        EditProductCommand = new DelegateCommand(OnEditProduct);
        ConfirmAddProductCommand = new DelegateCommand(OnConfirmAddProduct);
        CancelAddNewProductCommand = new DelegateCommand(() => IsProductEdit = !IsProductEdit);
        DeleteProductCommand = new DelegateCommand<ProductModel>(OnDeleteProduct);

        //版本
        AddNewVersionCommand = new DelegateCommand(OnAddNewVersion);
        EditVersionCommand = new DelegateCommand(OnEditVersion);
        ConfirmAddNewVersionCommand = new DelegateCommand(OnConfirmAddNewVersion);
        CancelAddVersionCommand = new DelegateCommand(() => IsVersionEdit = !IsVersionEdit);
        DeleteVersionCommand = new DelegateCommand<VersionModel>(OnDeleteVersion);
        ToggleVersionFixedCommand = new DelegateCommand(OnToggleVersionFixed);
        CreateFromRequirementCommand = new DelegateCommand(OnCreateFromRequirement);

        // 禅道
        ZenTaoVM = zenTaoVM;
        SaveZentaofConfigCommand = new DelegateCommand(OnSaveZentaoConfig);

        // 性能
        OnLoadPerfConfig();
        ReLoadPerfConfigCommand = new DelegateCommand(ReLoadPerfConfig);
        SavePerfConfigCommand = new DelegateCommand(OnSavePerfConfig);
        AddExcludeKeywordCommand = new DelegateCommand(OnAddExcludeKeyword);
        DeleteExcludeKeywordCommand = new DelegateCommand<string>(OnDeleteExcludeKeyword);
        AddMenuRuleCommand = new DelegateCommand(OnAddMenuRule);
        DeleteMenuRuleCommand = new DelegateCommand<MenuRuleVM>(OnDeleteMenuRule);
        AddCustomFuncCommand = new DelegateCommand(OnAddCustomFunc);
        DeleteCustomFuncCommand = new DelegateCommand<CustomFuncVM>(OnDeleteCustomFunc);

        //Sos
        LoadSosConfig();
        LoadConfigCommand = new DelegateCommand(LoadSosConfig);
        BrowseWorkDirCommand = new DelegateCommand(OnBrowsePath);
        TestConnectionCommand = new DelegateCommand(async () => await OnConnectionAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);
        RefreshDatabasesCommand = new DelegateCommand(async () => await OnRefreshDatabasesAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);
        SaveConfigCommand = new DelegateCommand(OnSaveSosConfig);
        BrowseSosHomeCommand = new DelegateCommand(OnBrowseSosHome);
        AddToMultiDbCommand = new DelegateCommand(OnAddToMultiDb);

        // wechat
        _ = OnFetchOrg();

        RecentSchedules = _storageService.ConfigModel.WeComConfig.HistorySchedules;

        _ = SyncHistorySchedules();

        // 默认选中“1小时”
        SelectedDuration = DurationOptions.FirstOrDefault(d => d.Minutes == 60);
        SaveWechatConfigCommand = new DelegateCommand(OnSaveConfig);
        TestWeComCommand = new DelegateCommand(async () => await OnTestConnection());
        FetchOrgCommand = new DelegateCommand(async () => await OnFetchOrg());
        CreateScheduleCommand = new DelegateCommand(async () => await OnSubmitSchedule());
        CancleCreateScheduleCommand = new DelegateCommand(() => IsScheduleEdit = false);
        DeleteScheduleCommand = new DelegateCommand(async () => await OnDeleteSchedule());
        ShowUserPickerCommand = new DelegateCommand(() => IsUserPickerOpen = true);
        ConfirmUsersCommand = new DelegateCommand(OnConfirmUsers);
        SyncScheduleCommand = new DelegateCommand(async () => SyncHistorySchedules());

    }

    #endregion

    #region active

    public DelegateCommand JumpToWorkspaceConfigCommand { get; }
    public DelegateCommand JumpToProductConfigCommand { get; }

    #endregion

    #region 工作空间

    public bool HasAnyWorkspace => Workspaces.Count > 0;

    public ObservableCollection<WorkspaceModel> Workspaces { get; } = new();

    private WorkspaceModel _selectedWorkspace;
    public WorkspaceModel SelectedWorkspace
    {
        get => _selectedWorkspace;
        set
        {
            if (SetProperty(ref _selectedWorkspace, value) && value != null)
            {

                IsAddingNewWorkspace = false;

                // 切换工作空间 = 放弃当前打开的产品/版本编辑表单，
                // 否则表单里残留的是上一个空间的产品/版本内容
                IsProductEdit = false;
                IsVersionEdit = false;
                IsEditingVersion = false;

                // 2. 联动刷新产品列表
                RefreshProductList();

                // 3. 尝试恢复该空间上次选中的产品
                var lastProductName = value?.LastProductName;
                // 配置里的 LastProductName 可能与产品实际名称大小写不一致（历史数据），必须忽略大小写匹配
                var restored = ProductModels.FirstOrDefault(p =>
                                   string.Equals(p.ProductName, lastProductName, StringComparison.OrdinalIgnoreCase))
                               ?? ProductModels.FirstOrDefault();

                if (restored != null)
                {
                    // 有产品：ActiveProduct Setter 内部会刷新版本列表并恢复上次版本
                    ActiveProduct = restored;
                }
                else
                {
                    // 空工作空间（典型：刚新建的）：显式清空整条选择链。
                    // 不能只依赖 ActiveProduct=null 的级联——WPF 各 ListBox 的
                    // TwoWay 回写时序不确定，一旦某一步没走到，底部"当前选中版本"
                    // 就会一直显示上一个空间的版本（用户实测现象）。
                    ActiveProduct = null;
                    ActiveVersion = null;
                    SelectedVersion = null;
                    SelectedProduct = null;

                    // 表单字段一并清掉，避免残留上一个空间的内容
                    ProductName = "";
                    ProductDescription = "";
                    ProductVersion = "";
                    VersionDescription = "";
                }

                RaisePropertyChanged(nameof(HasAnyWorkspace));
                RaisePropertyChanged(nameof(HasAnyProduct));
                RaisePropertyChanged(nameof(HasAnyVersion));
            }
        }
    }

    private bool _isAddingNewWorkspace = false;
    public bool IsAddingNewWorkspace
    {
        get => _isAddingNewWorkspace;
        set => SetProperty(ref _isAddingNewWorkspace, value);
    }

    private string _newWorkspaceName;
    public string NewWorkspaceName
    {
        get => _newWorkspaceName;
        set => SetProperty(ref _newWorkspaceName, value);
    }

    private string _description;
    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value);
    }

    public DelegateCommand OpenConfigDirCommand { get; }
    public DelegateCommand ReloadConfigCommand { get; }
    public DelegateCommand ScanWorkspacesCommand { get; }
    public DelegateCommand CancleAddWorkspaceCommand { get; }
    public DelegateCommand ConfirmAddWorkspaceCommand { get; }
    public DelegateCommand AddWorkspaceCommand { get; }
    public DelegateCommand<WorkspaceModel> DeleteWorkspaceCommand { get; }
    public DelegateCommand ActiveWorkspaceCommand { get; }

    // 打开配置目录
    private void OnOpenConfigDir()
    {
        try
        {
            string path = _storageService.AppDataRoot;

            // 确保目录存在
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }

            // 使用 Windows 资源管理器打开文件夹
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = path,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开目录: {ex.Message}");
        }
    }

    //重新加载配置文件
    private void OnReloadConfig()
    {
        // 1. 调用 Service 重新读取磁盘 JSON
        _storageService.ReloadConfigs();

        // 2. 重新初始化 UI 集合
        LoadWorkSpaceData();

        RaisePropertyChanged(nameof(HasAnyWorkspace));
        RaisePropertyChanged(nameof(HasAnyProduct));
        RaisePropertyChanged(nameof(HasAnyVersion));


        // 3. 发布事件通知其他界面同步
        _ea.GetEvent<ProductEvent>().Publish();

        _ea.GetEvent<WorkspaceChangedEvent>().Publish();

        _ea.GetEvent<RefreshExplorerEvent>().Publish("重载配置");

        MessageBox.Show("运行配置重载成功！", "提示");
    }

    //加载工作空间及产品
    private void LoadWorkSpaceData()
    {
        // 打开配置对话框时先把磁盘结构同步进配置：
        // 1) 磁盘上新增的工作空间/产品/版本自动进配置（与"扫描工作空间"按钮同源）；
        // 2) 顺带清理历史污染——.git 等隐藏目录曾被误识别成产品/工作空间。
        _storageService.ScanWorkspacesFromDisk();

        // 1. 填充工作空间列表
        Workspaces.Clear();
        foreach (var ws in _storageService.ConfigModel.Workspaces.Values)
            Workspaces.Add(ws);

        // 2. 确定要选中的工作空间名称
        var lastWsName = _storageService.ConfigModel.CurrentWorkspaceName;

        // 3. 找到目标对象
        var targetWs = Workspaces.FirstOrDefault(x => x.Name == lastWsName)
                      ?? Workspaces.FirstOrDefault();

        // 4. 关键：设置 SelectedWorkspace。
        // 这会触发 SelectedWorkspace 的 Setter：RefreshProductList → 恢复 ActiveProduct
        // → ActiveProduct Setter 里 RefreshVersionList 并恢复 ActiveVersion，级联全链路刷新。
        SelectedWorkspace = targetWs;

        RaisePropertyChanged(nameof(HasAnyWorkspace));
        RaisePropertyChanged(nameof(HasAnyProduct));
        RaisePropertyChanged(nameof(HasAnyVersion));
    }

    private void OnAddWorkspace()
    {
        IsAddingNewWorkspace = true;
    }

    //添加
    private void OnConfirmAddWorkspace()
    {
        if (string.IsNullOrWhiteSpace(NewWorkspaceName)) return;

        if (_storageService.ConfigModel.Workspaces.ContainsKey(NewWorkspaceName))
        {
            MessageBox.Show("工作空间名称已存在");
            return;
        }

        var ws = new WorkspaceModel
        {
            Name = NewWorkspaceName,
            Description = string.IsNullOrWhiteSpace(Description) ? "新创建的工作空间" : Description
        };
        _storageService.ConfigModel.Workspaces.Add(ws.Name, ws);

        Workspaces.Add(ws);

        _storageService.InitializeWorkspace(ws.Name);

        // 新建工作区时自动初始化 Git 仓库（由 GitModule 订阅处理）
        _ea.GetEvent<WorkspaceGitInitRequestedEvent>()
            .Publish(Path.Combine(_storageService.WorkspacesRoot, ws.Name));

        // 关键修复：新建后立即把"当前工作空间"切过来。
        // 旧实现不动 ConfigModel.CurrentWorkspaceName，导致：
        // 1) 激活/启动页/状态栏仍按旧空间查找产品，新产品激活失败（ActivateProduct 用 CurrentWorkspace）；
        // 2) InitializeProductStructure 内部走 CurrentWorkspace，会把新产品的目录建到旧空间下面。
        _storageService.ConfigModel.CurrentWorkspaceName = ws.Name;

        SelectedWorkspace = ws;

        IsAddingNewWorkspace = false;
        NewWorkspaceName = "";
        Description = ""; // FIX: 清空，避免下次新增时残留上次的描述

        RaisePropertyChanged(nameof(HasAnyWorkspace));
        _storageService.SaveAppConfig("新增工作空间");

        // 通知其他界面（资源管理器/状态栏产品列表/聊天面板等）同步新工作空间
        _ea.GetEvent<WorkspaceChangedEvent>().Publish();
        _ea.GetEvent<ProductEvent>().Publish();
    }

    //删除
    private void OnDeleteWorkspace(WorkspaceModel ws)
    {
        if (ws == null) return;

        // 1. 至少保留一个工作空间检查
        if (Workspaces.Count <= 1)
        {
            MessageBox.Show("系统至少需要保留一个工作空间。", "无法删除", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 2. 检查工作空间内是否包含产品 (核心修改)
        if (ws.ProductModels != null && ws.ProductModels.Count > 0)
        {
            MessageBox.Show(
                $"无法删除工作空间「{ws.Name}」，因为该空间下还存在 {ws.ProductModels.Count} 个产品配置。\n\n请先删除该工作空间内的所有产品后再执行此操作。",
                "操作受限",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        // 3. 检查是否为当前正在使用的激活空间 (可选：建议也加上逻辑保护)
        // 如果用户正在此空间下打开终端或编辑器，删除可能会导致句柄锁定
        if (_appContext.CurrentProductModel != null &&
            _storageService.ConfigModel.CurrentWorkspaceName == ws.Name)
        {
            MessageBox.Show("该工作空间当前正在激活使用中，请先切换到其他工作空间后再删除。", "禁止删除");
            return;
        }

        // 4. 执行删除确认
        if (MessageBox.Show($"确定删除空的工作空间 {ws.Name}？", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            try
            {
                bool wasActiveWorkspace = _storageService.ConfigModel.CurrentWorkspaceName == ws.Name;


                // 如果删掉的是当前选中的，切换到第一个
                var nextTarget = Workspaces.FirstOrDefault(x => x != ws);
                if (SelectedWorkspace == ws && nextTarget != null)
                {
                    // 提前切换选中项，避免 WPF 自动设为 null 导致的闪烁或失效
                    SelectedWorkspace = nextTarget;
                }
                // 从配置字典中移除
                // 从 UI 列表移除
                Workspaces.Remove(ws);
                _storageService.ConfigModel.Workspaces.Remove(ws.Name);

                if (wasActiveWorkspace)
                {
                    // 关键修复：删除的正是当前工作空间时，必须把 CurrentWorkspaceName
                    // 指向切换后的空间。旧实现留悬空值，CurrentWorkspace 只能按字典序
                    // 随机兜底，导致启动页/状态栏/目录初始化读到另一个空间。
                    var fallback = nextTarget?.Name
                                   ?? _storageService.ConfigModel.Workspaces.Keys.FirstOrDefault();
                    if (!string.IsNullOrEmpty(fallback))
                        _storageService.ConfigModel.CurrentWorkspaceName = fallback;

                    _appContext.SetActiveProduct(null, null);
                }

                // 物理删除该工作空间在磁盘上的空目录 (包含 McpServer, Templates 等子目录)
                string wsPath = Path.Combine(_storageService.WorkspacesRoot, ws.Name);
                if (Directory.Exists(wsPath))
                {
                    // 注意：因为已经检查过没有 Product 了，所以这里理论上只剩下 McpServer, Templates 等空文件夹
                    Directory.Delete(wsPath, true);
                }

                _storageService.SaveAppConfig("删除工作空间");
                _ea.GetEvent<WorkspaceChangedEvent>().Publish();
                _ea.GetEvent<ProductEvent>().Publish();
                _ea.Notify("ConfigView", $"工作空间 {ws.Name} 已删除", NotificationType.Success);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"物理删除文件夹失败（可能被占用）: {ex.Message}");
            }
        }
    }

    // 工作空间切换逻辑
    private void OnActiveWorkspaceConfig()
    {
        if (SelectedWorkspace == null || ActiveProduct == null || ActiveVersion == null)
        {
            MessageBox.Show("请确保已选择 空间、产品和版本！");
            return;
        }

        // 1. 更新全局活跃状态
        _storageService.ConfigModel.CurrentWorkspaceName = SelectedWorkspace.Name;

        // 确保工作空间自身目录（McpServer/Templates 等）存在，
        // 从磁盘扫描进来的工作空间可能只有产品目录
        _storageService.InitializeWorkspace(SelectedWorkspace.Name);

        if (ActiveProduct != null && ActiveVersion != null)
        {
            // 记录最后一次选中的状态
            SelectedWorkspace.LastProductName = ActiveProduct.ProductName;
            ActiveProduct.ActiveVersionModel = ActiveVersion;
            ActiveProduct.LastActiveVersion = ActiveVersion.VersionNumber;

            // 初始化磁盘结构（显式传工作空间名，避免依赖 CurrentWorkspace 时序）
            _storageService.InitializeProductStructure(
                SelectedWorkspace.Name, ActiveProduct.ProductName, ActiveVersion.VersionNumber);

            SyncProductBasePath(ActiveProduct, ActiveVersion);

            // 通知全局上下文：当前“真正”在使用的产品变了
            _appContext.SetActiveProduct(ActiveProduct, ActiveVersion);
        }
        else
        {
            _appContext.SetActiveProduct(null, null);
        }

        // 2. 持久化到 JSON
        _storageService.SaveAppConfig("激活运行配置");

        string info = $"{ActiveProduct.ProductName} {ActiveVersion.VersionNumber}";

        // 3. 发送全局事件

        _ea.GetEvent<MessageEvent>().Publish("ProjectSelected");

        _ea.GetEvent<MessageEvent>().Publish("ActivityUpdated");

        _ea.GetEvent<ProductChangedEvent>().Publish(info);

        _ea.GetEvent<ProductEvent>().Publish();

        _ea.GetEvent<RefreshExplorerEvent>().Publish();

        _ea.GetEvent<WorkspaceChangedEvent>().Publish();

        // 4. 把 Git 模块指向新工作空间的仓库（幂等 init + 打开）：
        //    状态栏的更改数/分支、源代码管理面板都以这个仓库为准，
        //    否则切换工作空间后仍停留在上一个空间的仓库上。
        try
        {
            _ea.GetEvent<WorkspaceGitInitRequestedEvent>()
                .Publish(Path.Combine(_storageService.WorkspacesRoot, SelectedWorkspace.Name));
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ConfigView", $"工作空间 Git 仓库接管失败: {ex.Message}");
        }

        _ea.Notify("ConfigView", $"【{info}】已激活", NotificationType.Success);
    }


    #endregion

    #region 产品

    public bool HasAnyProduct => ProductModels.Count > 0;

    public ObservableCollection<string> PresetProductNames { get; } = new();

    public ObservableCollection<ProductModel> ProductModels { get; } = new();

    public ObservableCollection<VersionModel> Versions { get; set; } = new();


    private bool _isProductEdit;
    public bool IsProductEdit
    {
        get => _isProductEdit;
        set => SetProperty(ref _isProductEdit, value);
    }

    private ProductModel _activeProduct;
    public ProductModel ActiveProduct
    {
        get => _activeProduct;
        set
        {
            if (SetPropertyByReference(ref _activeProduct, value))
            {
                if (value != null)
                {
                    // 选中产品时，自动填充编辑表单
                    ProductName = value.ProductName;
                    ProductDescription = value.ProductDescription;

                    // 2. 联动刷新版本列表
                    RefreshVersionList();

                    // 3. 尝试恢复该产品上次选中的版本
                    var lastVersionNum = value?.LastActiveVersion;
                    ActiveVersion = Versions.FirstOrDefault(v => v.VersionNumber == lastVersionNum)
                                   ?? Versions.FirstOrDefault();

                }
                else
                {
                    // 清空产品时，版本列表与选中项一并清空
                    RefreshVersionList();
                    ActiveVersion = null;
                }

                // 4. 同步"产品配置页"的选中项，保证两个页面始终指向同一个产品
                SyncSelectedProduct(value);

                RaisePropertyChanged(nameof(HasAnyProduct));
            }
        }
    }

    /// <summary>
    /// 把"激活页"的产品选择同步到"配置页"（不经过 SelectedProduct setter，避免回环）。
    /// </summary>
    private void SyncSelectedProduct(ProductModel value)
    {
        if (ReferenceEquals(_selectedProduct, value)) return;

        SetPropertyByReference(ref _selectedProduct, value);

        if (value != null)
        {
            IsProductEdit = false;
            IsAddVersion = true;
            LoadProductModelToForm(value);
        }
        else
        {
            IsAddVersion = false;
        }

        RaisePropertyChanged(nameof(IsProductSelected));
    }

    private ProductModel _selectedProduct;
    public ProductModel SelectedProduct
    {
        get => _selectedProduct;
        set
        {
            if (SetPropertyByReference(ref _selectedProduct, value))
            {
                if (value != null)
                {
                    IsProductEdit = false;
                    IsAddVersion = true;
                    // 直接传递对象
                    LoadProductModelToForm(value);

                    // 关键修复：配置页点选产品时必须同步刷新版本列表。
                    // 旧实现只加载表单不刷新版本，导致版本列表停留在上一个产品的版本，
                    // 后续"新增版本"会把版本加到 UI 列表里形成串产品的混乱列表。
                    SyncActiveProduct(value);
                }
                else
                {
                    // 取消选中时同步激活页，避免两页选择态脱节
                    // （旧实现置 null 什么都不做，激活页仍显示该产品）
                    IsAddVersion = false;
                    ActiveProduct = null;
                }

                RaisePropertyChanged(nameof(IsProductSelected));
            }
        }
    }

    /// <summary>
    /// 把"配置页"的产品选择同步到"激活页"（不经过 ActiveProduct setter，避免回环）。
    /// </summary>
    private void SyncActiveProduct(ProductModel value)
    {
        if (ReferenceEquals(_activeProduct, value)) return;

        SetPropertyByReference(ref _activeProduct, value);

        ProductName = value.ProductName;
        ProductDescription = value.ProductDescription;

        RefreshVersionList();

        var lastVersionNum = value?.LastActiveVersion;
        ActiveVersion = Versions.FirstOrDefault(v => v.VersionNumber == lastVersionNum)
                       ?? Versions.FirstOrDefault();

        RaisePropertyChanged(nameof(HasAnyProduct));
    }

    /// <summary>产品配置页是否有选中的产品（控制"编辑产品"按钮可用性）。</summary>
    public bool IsProductSelected => _selectedProduct != null;

    /// <summary>
    /// ProductModel / VersionModel 重写了 Equals（只比名称、版本号），切换工作空间后新旧空间的
    /// 同名/同版本对象会被 SetProperty 判成"没变化"，选中项就停在旧对象上：
    /// 表现为"当前选中版本"不随工作空间变化、定版改了列表里却像没生效。这里必须按引用判断。
    /// </summary>
    private bool SetPropertyByReference<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        where T : class
    {
        if (ReferenceEquals(field, value)) return false;

        field = value;
        RaisePropertyChanged(propertyName);
        return true;
    }

    private string _productName;
    public string ProductName { get => _productName; set => SetProperty(ref _productName, value); }

    private string _productPath;
    public string ProductPath { get => _productPath; set => SetProperty(ref _productPath, value); }

    private string _productDescription;
    public string ProductDescription { get => _productDescription; set => SetProperty(ref _productDescription, value); }

    //版本
    public bool HasAnyVersion => Versions.Count > 0;

    private bool _isVersionEdit;
    public bool IsVersionEdit
    {
        get => _isVersionEdit;
        set => SetProperty(ref _isVersionEdit, value);
    }

    private bool _isEditingVersion;
    /// <summary>版本编辑表单是否处于"编辑已有版本"模式（此时版本号不可改，只允许改描述）。</summary>
    public bool IsEditingVersion
    {
        get => _isEditingVersion;
        set
        {
            if (SetProperty(ref _isEditingVersion, value))
                RaisePropertyChanged(nameof(VersionFormTitle));
        }
    }

    /// <summary>版本编辑表单标题（新增/编辑动态切换）。</summary>
    public string VersionFormTitle => IsEditingVersion ? "编辑版本信息" : "新增版本";

    private VersionModel _activeVersion;
    public VersionModel ActiveVersion
    {
        get => _activeVersion;
        set
        {
            if (SetPropertyByReference(ref _activeVersion, value))
            {
                // 同步"产品配置页"的选中版本，保证两个页面始终指向同一个版本
                SyncSelectedVersion(value);
            }
        }
    }

    /// <summary>
    /// 把"激活页"的版本选择同步到"配置页"（不经过 SelectedVersion setter，避免回环）。
    /// </summary>
    private void SyncSelectedVersion(VersionModel value)
    {
        if (ReferenceEquals(_selectedVersion, value)) return;

        SetPropertyByReference(ref _selectedVersion, value);

        if (value != null)
            LoadVersionToForm(value);

        RaisePropertyChanged(nameof(IsVersionSelected));
    }

    private VersionModel _selectedVersion;
    public VersionModel SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (SetPropertyByReference(ref _selectedVersion, value))
            {
                IsVersionEdit = false;
                if (value != null)
                {
                    // 直接传递对象
                    LoadVersionToForm(value);

                    // 配置页点选版本时同步激活页的选中版本
                    if (!ReferenceEquals(_activeVersion, value))
                        SetPropertyByReference(ref _activeVersion, value);
                }
                else
                {
                    // 取消选中时同步激活页，避免两页选择态脱节
                    ActiveVersion = null;
                }

                RaisePropertyChanged(nameof(IsVersionSelected));
            }
        }
    }

    /// <summary>产品配置页是否有选中的版本（控制"编辑版本"按钮可用性）。</summary>
    public bool IsVersionSelected => _selectedVersion != null;

    private string _productVersion;
    public string ProductVersion { get => _productVersion; set => SetProperty(ref _productVersion, value); }

    private string _versionDescription;
    public string VersionDescription { get => _versionDescription; set => SetProperty(ref _versionDescription, value); }


    //产品命令
    public DelegateCommand AddNewProductCommand { get; }
    public DelegateCommand EditProductCommand { get; }
    public DelegateCommand ConfirmAddProductCommand { get; }
    public DelegateCommand CancelAddNewProductCommand { get; }
    public DelegateCommand<ProductModel> DeleteProductCommand { get; }
    public DelegateCommand SaveVersionConfigCommand { get; }

    public DelegateCommand ToggleVersionFixedCommand { get; }

    /// <summary>根据需求分析创建产品/版本（2026-11-10）。</summary>
    public DelegateCommand CreateFromRequirementCommand { get; }

    //版本命令
    public DelegateCommand AddNewVersionCommand { get; }
    public DelegateCommand EditVersionCommand { get; }
    public DelegateCommand ConfirmAddNewVersionCommand { get; }
    public DelegateCommand CancelAddVersionCommand { get; }
    public DelegateCommand<VersionModel> DeleteVersionCommand { get; }



    // 提取出的刷新方法，保持 UI 集合同步
    private void RefreshProductList()
    {
        ProductModels.Clear();
        if (SelectedWorkspace?.ProductModels != null)
        {
            foreach (var p in SelectedWorkspace.ProductModels.Values)
                ProductModels.Add(p);
        }
    }

    /// <summary>
    /// 产品名称下拉的来源：本地 ProductIdMap + 禅道配置里拉到的产品名。
    /// TestStudio 侧用名称、禅道侧用 ID，两边靠名称对齐，所以新建产品时能直接从下拉里选。
    /// </summary>
    private void RefreshPresetProductNames()
    {
        var config = _storageService.ConfigModel;
        var names = config.ProductIdMap.Keys
            .Concat(config.ZenTaoConfig?.ProductMap?.Values ?? Enumerable.Empty<string>())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.Ordinal);

        PresetProductNames.Clear();
        foreach (var name in names)
            PresetProductNames.Add(name);
    }

    private void RefreshVersionList()
    {
        Versions.Clear();
        if (ActiveProduct?.ProductVersions != null)
        {
            foreach (var v in ActiveProduct.ProductVersions)
                Versions.Add(v);
        }
    }

    //产品实现
    private void LoadProductModelToForm(ProductModel productModel)
    {
        if (productModel == null) return;
        ProductName = productModel.ProductName;
        ProductDescription = productModel.ProductDescription;
        FormTitle = "编辑产品信息";
    }

    private void OnAddNewProduct()
    {
        IsProductEdit = true;

        // 每次打开表单都重新合并一次，保证刚在禅道配置里拉到的产品名也能出现
        RefreshPresetProductNames();

        // 关键修复：置空 ActiveProduct 会经 SyncSelectedProduct 同步清空 SelectedProduct，
        // 这是 OnConfirmAddProduct 区分"新增/编辑"的依据。
        // 旧实现不清 SelectedProduct：用户此前点选过产品后，再点"+产品"填新名称，
        // 确认时走的是【编辑】分支——把之前选中的旧产品改名，新product根本没建，
        // 甚至会把旧产品对象写进新工作空间的字典，造成跨空间污染。
        ActiveProduct = null;

        ProductName = "";
        ProductPath = "";
        ProductVersion = "";
        ProductDescription = "";
        FormTitle = "新增产品";
    }

    /// <summary>打开"编辑产品信息"表单（版本/产品编辑入口）。</summary>
    private void OnEditProduct()
    {
        if (SelectedProduct == null)
        {
            MessageBox.Show("请先在产品列表中选择要编辑的产品。", "提示");
            return;
        }

        IsProductEdit = true;
        RefreshPresetProductNames();
        LoadProductModelToForm(SelectedProduct);
    }

    private void OnDeleteProduct(ProductModel product)
    {
        if (product == null) return;

        if (SelectedWorkspace == null)
        {
            MessageBox.Show("请先选择工作空间。", "提示");
            return;
        }

        // 禁止删除当前正在使用的产品
        if (_appContext.CurrentProductModel != null &&
            _appContext.CurrentProductModel.ProductName == product.ProductName)
        {
            MessageBox.Show(
                $"产品 {product.ProductName} 当前正在激活使用中，无法删除。\n\n请先在“工作空间配置”切换到其他产品或工作空间后再尝试删除。",
                "禁止操作", MessageBoxButton.OK, MessageBoxImage.Stop);
            return;
        }

        if (product.ProductVersions.Count > 0)
        {
            MessageBox.Show("该产品下还存在版本，请先删除所有版本后再删除产品。", "无法删除");
            return;
        }

        var result = MessageBox.Show($"确定删除产品 {product.ProductName}？", "确认", MessageBoxButton.YesNo);
        if (result == MessageBoxResult.Yes)
        {
            try
            {
                string workspacePath = SelectedWorkspace.Name;
                string productRootPath = Path.Combine(_storageService.WorkspacesRoot, workspacePath, product.ProductName);

                if (Directory.Exists(productRootPath))
                {
                    Directory.Delete(productRootPath, true);
                }

                SelectedWorkspace.ProductModels.Remove(product.ProductName);

                ProductModels.Remove(product);

                // 关键修复：删除后若激活/选中项正是被删产品，必须清零。
                // 旧实现留着悬空引用：激活页继续显示已删产品，"新增版本"会把版本
                // 加到已删除的产品对象上（保存后又"复活"）。
                if (ReferenceEquals(ActiveProduct, product))
                    ActiveProduct = null;
                if (ReferenceEquals(SelectedProduct, product))
                    SelectedProduct = null;

                // 如果被删产品正是工作空间记录的上次产品，清理记录
                if (SelectedWorkspace.LastProductName == product.ProductName)
                    SelectedWorkspace.LastProductName = "";

                RaisePropertyChanged(nameof(HasAnyProduct));

                _storageService.SaveAppConfig("删除产品");

                _ea.GetEvent<ProductEvent>().Publish();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"磁盘操作失败: {ex.Message}");
            }
        }
    }

    private void OnConfirmAddProduct()
    {
        if (string.IsNullOrWhiteSpace(ProductName))
        {
            MessageBox.Show("产品名称不能为空");
            return;
        }

        var workspace = SelectedWorkspace;
        if (workspace == null) return;

        // 情况 A：SelectedProduct 为 null -> 说明是点击了 "+" 进来的，执行【新增】
        if (SelectedProduct == null)
        {
            if (workspace.ProductModels.ContainsKey(ProductName))
            {
                MessageBox.Show("该产品名称已存在");
                return;
            }

            var newProduct = new ProductModel
            {
                ProductName = ProductName,
                ProductDescription = ProductDescription
            };

            // 写入数据源
            workspace.ProductModels.Add(ProductName, newProduct);
            // 同步到 UI 列表
            ProductModels.Add(newProduct);

            // 关键修复：新建后立即选中。
            // 旧实现注释掉了这行，导致 SelectedProduct 仍为 null：
            // "添加版本"按钮禁用（IsAddVersion=false）、版本列表为空、
            // 点"确认新增版本"还会报"请先选择一个产品"，新产品根本无法继续配置。
            ActiveProduct = newProduct;
        }
        // 情况 B：SelectedProduct 不为 null -> 说明是选中了列表项后点"编辑"进来的，执行【编辑】
        else
        {
            // 如果改了名字，需要处理字典 Key 的同步
            if (SelectedProduct.ProductName != ProductName)
            {
                if (workspace.ProductModels.ContainsKey(ProductName))
                {
                    MessageBox.Show("该产品名称已存在");
                    return;
                }

                string oldName = SelectedProduct.ProductName;

                workspace.ProductModels.Remove(oldName);
                SelectedProduct.ProductName = ProductName;
                workspace.ProductModels[ProductName] = SelectedProduct;

                // 产品改名后同步磁盘目录：旧名目录存在且新名目录不存在时才迁移，
                // 避免配置改了名、磁盘还是旧目录导致后续路径全部错位。
                TryRenameProductDirectory(workspace.Name, oldName, ProductName);
            }
            SelectedProduct.ProductDescription = ProductDescription;
            LoadProductModelToForm(SelectedProduct);
        }

        IsProductEdit = false;
        RaisePropertyChanged(nameof(HasAnyProduct));
        _storageService.SaveAppConfig("保存产品配置");
        _ea.GetEvent<ProductEvent>().Publish();
    }

    /// <summary>
    /// 产品改名时尝试把磁盘上的产品目录从旧名迁移到新名（尽力而为，失败只告警不阻断）。
    /// </summary>
    private void TryRenameProductDirectory(string workspaceName, string oldName, string newName)
    {
        if (string.IsNullOrEmpty(oldName) || string.IsNullOrEmpty(newName)) return;
        if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            string oldRoot = Path.Combine(_storageService.WorkspacesRoot, workspaceName, oldName);
            string newRoot = Path.Combine(_storageService.WorkspacesRoot, workspaceName, newName);

            if (Directory.Exists(oldRoot) && !Directory.Exists(newRoot))
            {
                Directory.Move(oldRoot, newRoot);
                LogService.Instance.AddLog("ConfigView",
                    $"产品目录已随改名迁移: {oldName} -> {newName}", "notice");
            }
            else if (Directory.Exists(oldRoot) && Directory.Exists(newRoot))
            {
                LogService.Instance.AddLog("ConfigView",
                    $"产品 {newName} 已改名，但新目录已存在且旧目录仍在，请手动核对目录结构。", "warning");
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ConfigView", $"产品改名目录迁移失败: {ex.Message}", "warning");
        }
    }

    /// <summary>
    /// 版本改名时尝试把磁盘上的版本目录从旧版本号迁移到新版本号（尽力而为）。
    /// </summary>
    private void TryRenameVersionDirectory(string workspaceName, string productName, string oldVersion, string newVersion)
    {
        if (string.IsNullOrEmpty(oldVersion) || string.IsNullOrEmpty(newVersion)) return;
        if (string.Equals(oldVersion, newVersion, StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            string oldPath = Path.Combine(_storageService.WorkspacesRoot, workspaceName, productName, oldVersion);
            string newPath = Path.Combine(_storageService.WorkspacesRoot, workspaceName, productName, newVersion);

            if (Directory.Exists(oldPath) && !Directory.Exists(newPath))
            {
                Directory.Move(oldPath, newPath);
                LogService.Instance.AddLog("ConfigView",
                    $"版本目录已随改名迁移: {productName}/{oldVersion} -> {newVersion}", "notice");
            }
            else if (Directory.Exists(oldPath) && Directory.Exists(newPath))
            {
                LogService.Instance.AddLog("ConfigView",
                    $"版本 {newVersion} 目录已存在且旧目录仍在，请手动核对目录结构。", "warning");
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ConfigView",
                $"版本改名目录迁移失败: {ex.Message}（配置已改，磁盘目录请手动核对）", "warning");
        }
    }

    private void SyncProductBasePath(ProductModel product, VersionModel version)
    {
        if (product == null || version == null) return;

        // 关键修复：必须用当前选中的工作空间，不能用 CurrentWorkspace。
        // 用户在"产品配置页"管理的是 SelectedWorkspace（可能刚新建/切换），
        // 用 CurrentWorkspace 会把 ProductPath 指到另一个工作空间的目录下。
        var wsName = SelectedWorkspace?.Name ?? _storageService.CurrentWorkspace?.Name;
        if (string.IsNullOrEmpty(wsName)) return;

        product.ProductPath = _storageService.GetVersionRoot(wsName, product.ProductName, version.VersionNumber);
    }

    private void LoadProductConfig()
    {
        if (_storageService.CurrentWorkspace == null)
        {
            return;
        }

        var productModels = _storageService.CurrentWorkspace?.ProductModels.Values.ToList();

        var lastActiveProductName = SelectedWorkspace?.LastProductName;

        ProductModels.Clear();

        foreach (var pModel in productModels)
        {
            ProductModels.Add(pModel);
        }

        RefreshPresetProductNames();

        // 恢复工作空间状态从内存
        if (_appContext.CurrentProductModel != null)
        {
            // 必须在 AllProducts 集合里找到名字相同的那个“实例”
            var matchedProduct = ProductModels.FirstOrDefault
                (x => x.ProductName == _appContext.CurrentProductModel.ProductName);

            if (matchedProduct != null)
            {
                // 这会触发 ActiveProduct 的 Setter：刷新版本列表并恢复上次激活的版本
                ActiveProduct = matchedProduct;

                // 接着在版本列表里找到与全局上下文匹配的“实例”
                var activeVerNum = _appContext.CurrentProductModel.ActiveVersionModel?.VersionNumber;
                var matchedVersion = ActiveProduct.ProductVersions.FirstOrDefault(v =>
                    v.VersionNumber == activeVerNum);

                if (matchedVersion != null)
                    ActiveVersion = matchedVersion;
            }
        }

        // 恢复工作空间状态从配置文件
        else
        {
            // 必须在 AllProducts 集合里找到名字相同的那个“实例”
            var matchedProduct = ProductModels.FirstOrDefault
                (x => x.ProductName == lastActiveProductName);

            if (matchedProduct != null)
            {
                // ActiveProduct Setter 已按 LastActiveVersion（缺失时回落第一个）恢复版本，
                // 这里不要再赋值 ActiveVersion，否则 LastActiveVersion 为空时会把刚恢复的版本清成 null
                ActiveProduct = matchedProduct;
            }
        }

        RaisePropertyChanged(nameof(HasAnyProduct));
        RaisePropertyChanged(nameof(HasAnyVersion));
    }

    //版本实现
    private void OnAddNewVersion()
    {
        IsEditingVersion = false;
        IsVersionEdit = true;
        ProductVersion = "";
        // 关键修复：清空描述。旧实现不清，表单里会残留上一个选中版本的描述，
        // 用户不注意就会把旧描述带到新版本上。
        VersionDescription = "";
    }

    /// <summary>打开"编辑版本信息"表单（只允许改描述，版本号是目录名不可改）。</summary>
    private void OnEditVersion()
    {
        if (SelectedVersion == null)
        {
            MessageBox.Show("请先在版本列表中选择要编辑的版本。", "提示");
            return;
        }

        IsEditingVersion = true;
        IsVersionEdit = true;
        LoadVersionToForm(SelectedVersion);
    }

    private void LoadVersionToForm(VersionModel model)
    {
        // model 现在是对象，直接取其属性
        ProductVersion = model?.VersionNumber ?? "";
        VersionDescription = model?.Description ?? "";
    }

    private void OnDeleteVersion(VersionModel model)
    {
        if (model == null) return;

        if (SelectedWorkspace == null)
        {
            MessageBox.Show("请先选择工作空间。", "提示");
            return;
        }

        // 以"版本对象"为准找到真正所属的产品（引用相等），
        // 避免 SelectedProduct 残留上个工作空间/产品时删错对象、配置与 UI 脱节。
        var product = SelectedWorkspace?.ProductModels.Values
            .FirstOrDefault(p => p.ProductVersions.Any(v => ReferenceEquals(v, model)))
            ?? SelectedProduct;

        if (product == null)
        {
            MessageBox.Show("请先在版本列表中选择要删除的版本。", "提示");
            return;
        }

        // ---新增定版保护-- -
        if (model.IsFixed)
        {
            MessageBox.Show(
                $"版本 {model.VersionNumber} 已定版（锁定），无法删除。\n若需删除，请先选中该版本并点击“取消定版”。",
                "操作受限", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 禁止删除当前正在使用的版本
        if (_appContext.CurrentProductModel != null &&
            _appContext.CurrentProductModel.ProductName == product.ProductName &&
            _appContext.CurrentVersionModel != null &&
            _appContext.CurrentVersionModel.VersionNumber == model.VersionNumber)
        {
            MessageBox.Show(
                $"版本 {model.VersionNumber} 当前正在激活使用中（终端或编辑器已打开），禁止删除。\n\n请先在“工作空间配置”中切换到其他版本或产品后再试。",
                "禁止操作", MessageBoxButton.OK, MessageBoxImage.Stop);
            return;
        }

        var result = MessageBox.Show(
            $"确定删除版本 {model.VersionNumber}？\n警告：这将永久删除磁盘文件夹及其所有测试数据！",
            "删除确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            try
            {
                // 物理删除
                string versionPath = _storageService.GetVersionRoot(SelectedWorkspace.Name, product.ProductName, model.VersionNumber);
                if (Directory.Exists(versionPath))
                {
                    Directory.Delete(versionPath, true);
                }

                // 数据移除
                product.ProductVersions.Remove(model);
                Versions.Remove(model);

                // 关键修复：删除后重置选中/激活项，避免残留已删版本
                // （旧实现不清，激活页继续显示已删版本，点"确认激活"会激活一个不存在的版本）
                if (ReferenceEquals(ActiveVersion, model))
                    ActiveVersion = null;
                if (ReferenceEquals(SelectedVersion, model))
                    SelectedVersion = null;

                // 清理产品上记录的激活版本
                if (product.ActiveVersionModel != null &&
                    product.ActiveVersionModel.VersionNumber == model.VersionNumber)
                {
                    product.ActiveVersionModel = null;
                }
                if (product.LastActiveVersion == model.VersionNumber)
                    product.LastActiveVersion = "";

                RaisePropertyChanged(nameof(HasAnyVersion));

                _storageService.SaveAppConfig("删除版本");
                _ea.GetEvent<ProductEvent>().Publish();
                _ea.Notify("ConfigView", $"版本 {model.VersionNumber} 已移除", NotificationType.Success);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"删除失败，文件可能仍被占用: {ex.Message}");
            }
        }
    }

    private void OnConfirmAddNewVersion()
    {
        if (SelectedProduct == null)
        {
            MessageBox.Show("请先选择一个产品");
            return;
        }

        if (SelectedWorkspace == null)
        {
            MessageBox.Show("请先选择工作空间");
            return;
        }

        // 编辑已有版本：版本号、描述都允许修改
        if (IsEditingVersion && SelectedVersion != null)
        {
            string newVersionNumber = (ProductVersion ?? "").Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(newVersionNumber))
            {
                MessageBox.Show("版本号不能为空");
                return;
            }

            string oldVersionNumber = SelectedVersion.VersionNumber;

            // 改了版本号：重命名需要同步 模型 → 磁盘目录 → 激活记录
            if (!string.Equals(newVersionNumber, oldVersionNumber, StringComparison.OrdinalIgnoreCase))
            {
                var duplicate = SelectedProduct.ProductVersions.FirstOrDefault(v =>
                    !ReferenceEquals(v, SelectedVersion) &&
                    v.VersionNumber.Equals(newVersionNumber, StringComparison.OrdinalIgnoreCase));
                if (duplicate != null)
                {
                    MessageBox.Show($"版本 {newVersionNumber} 已存在");
                    return;
                }

                // 磁盘目录迁移（尽力而为，失败只告警不阻断）
                TryRenameVersionDirectory(
                    SelectedWorkspace.Name, SelectedProduct.ProductName, oldVersionNumber, newVersionNumber);

                // INPC：版本列表/底部详情/激活页会自动刷新
                SelectedVersion.VersionNumber = newVersionNumber;

                // 同步产品上记录的激活版本号
                if (string.Equals(SelectedProduct.LastActiveVersion, oldVersionNumber, StringComparison.OrdinalIgnoreCase))
                    SelectedProduct.LastActiveVersion = newVersionNumber;

                // 改名的正是当前激活版本时，刷新状态栏显示
                if (ReferenceEquals(_appContext.CurrentVersionModel, SelectedVersion))
                {
                    _ea.GetEvent<ProductChangedEvent>()
                        .Publish($"{SelectedProduct.ProductName} {newVersionNumber}");
                }
            }

            SelectedVersion.Description = VersionDescription ?? "";
            SyncProductBasePath(SelectedProduct, SelectedVersion);

            IsVersionEdit = false;
            IsEditingVersion = false;
            _storageService.SaveAppConfig("编辑版本");
            _ea.GetEvent<ProductEvent>().Publish();
            _ea.Notify("ConfigView", $"版本 {SelectedVersion.VersionNumber} 信息已更新", NotificationType.Success);
            return;
        }

        if (string.IsNullOrWhiteSpace(ProductVersion))
        {
            MessageBox.Show("请输入版本号");
            return;
        }


        string normalizedVersion = ProductVersion.Trim().ToUpperInvariant();

        // 1. 查找或创建版本对象

        var existingVersion = SelectedProduct.ProductVersions.FirstOrDefault(x =>
            x.VersionNumber.Equals(normalizedVersion, StringComparison.OrdinalIgnoreCase));

        if (existingVersion != null)
        {

            MessageBox.Show($"{normalizedVersion}版本已存在");
            return;
        }


        var version = new VersionModel
        {
            VersionNumber = normalizedVersion,
            CreatedDate = DateTime.Now,
            Description = VersionDescription
        };
        SelectedProduct.ProductVersions.Add(version);
        // 同步到 UI 用的字符串列表
        Versions.Add(version);

        // 初始化磁盘结构（必须显式传 SelectedWorkspace：
        // 旧实现走 CurrentWorkspace，在"产品配置页"管理其他工作空间时，
        // 会把版本目录建到当前激活工作空间下面，配置与磁盘彻底错位）
        _storageService.InitializeProductStructure(
            SelectedWorkspace.Name, SelectedProduct.ProductName, version.VersionNumber);
        SyncProductBasePath(SelectedProduct, version);

        // 新建后立即选中，激活页/详情区立即可见
        SelectedVersion = version;

        // 保存并关闭编辑框
        IsVersionEdit = false;
        RaisePropertyChanged(nameof(HasAnyVersion));
        _storageService.SaveAppConfig("新增版本");

        _ea.GetEvent<ProductEvent>().Publish();
    }


    // 1. 切换定版状态逻辑
    private void OnToggleVersionFixed()
    {
        if (SelectedVersion == null)
        {
            MessageBox.Show("请先选择要设置的版本。", "提示");
            return;
        }

        // 切换状态；定版时记录时间，解除定版时清掉，保证 Dashboard 显示的定版时间真实
        SelectedVersion.IsFixed = !SelectedVersion.IsFixed;
        SelectedVersion.FixedDate = SelectedVersion.IsFixed ? DateTime.Now : null;

        // 如果当前选中的版本正是活跃版本，同步更新活跃模型（触发 UI 更新）
        if (ActiveVersion != null && ActiveVersion.VersionNumber == SelectedVersion.VersionNumber)
        {
            ActiveVersion.IsFixed = SelectedVersion.IsFixed;
            if (!ReferenceEquals(ActiveVersion, SelectedVersion))
                ActiveVersion.FixedDate = SelectedVersion.FixedDate;
        }

        _storageService.SaveAppConfig("修改版本定版状态");

        // 通知资源管理器刷新（以便更新图标）
        _ea.GetEvent<ProductEvent>().Publish();

        string status = SelectedVersion.IsFixed ? "已定版" : "已解除定版";

        _ea.GetEvent<RefreshExplorerEvent>().Publish("UpdateVersionStatus");

        _ea.Notify("版本配置", $"版本 {SelectedVersion.VersionNumber} {status}", NotificationType.Success);
    }


    #endregion

    #region 禅道

    public ZenTaoViewModel ZenTaoVM { get; }
    public DelegateCommand LoadZentaoConfigCommand { get; }
    public DelegateCommand SaveZentaofConfigCommand { get; }
    private void OnSaveZentaoConfig()
    {
        _ea.GetEvent<SaveAllConfigEvent>().Publish();

    }

    #endregion

    #region 性能

    // 性能测试属性
    public ObservableCollection<string> PerfExcludeKeywords { get; } = new();
    public ObservableCollection<MenuRuleVM> PerfMenuRules { get; } = new();
    public ObservableCollection<CustomFuncVM> PerfCustomFunctions { get; } = new();
    public ObservableCollection<string> AvailableStrategyNames { get; } = new();

    private PerformanceTestConfig _perfConfig;
    public PerformanceTestConfig PerfConfig
    {
        get => _perfConfig;
        set => SetProperty(ref _perfConfig, value);
    }

    private string _perfWebsiteTitle = "";
    public string PerfWebsiteTitle
    { get => _perfWebsiteTitle; set => SetProperty(ref _perfWebsiteTitle, value); }

    private string _perfWebsiteUrl = "";
    public string PerfWebsiteUrl
    { get => _perfWebsiteUrl; set => SetProperty(ref _perfWebsiteUrl, value); }

    private int _perfExcellentMs = 1000;
    public int PerfExcellentMs
    {
        get => _perfExcellentMs;
        set
        {
            if (SetProperty(ref _perfExcellentMs, value))
                RaisePropertyChanged(nameof(PerfThresholdError));
        }
    }

    private int _perfPassMs = 3000;
    public int PerfPassMs
    {
        get => _perfPassMs;
        set
        {
            if (SetProperty(ref _perfPassMs, value))
                RaisePropertyChanged(nameof(PerfThresholdError));
        }
    }

    /// <summary>阈值校验提示，空字符串表示合法</summary>
    public string PerfThresholdError =>
        PerfExcellentMs <= 0 ? "优秀阈值必须 > 0" :
        PerfPassMs <= 0 ? "通过阈值必须 > 0" :
        PerfExcellentMs >= PerfPassMs ? "优秀阈值必须 < 通过阈值" : "";

    private bool _perfTestMenuPage = true;
    public bool PerfTestMenuPage
    { get => _perfTestMenuPage; set => SetProperty(ref _perfTestMenuPage, value); }

    private bool _perfTestCustomFunc;
    public bool PerfTestCustomFunc
    { get => _perfTestCustomFunc; set => SetProperty(ref _perfTestCustomFunc, value); }

    // ── 关键字输入 
    private string _newExcludeKeyword = "";
    public string NewExcludeKeyword
    {
        get => _newExcludeKeyword;
        set
        {
            if (SetProperty(ref _newExcludeKeyword, value))
                AddExcludeKeywordCommand.RaiseCanExecuteChanged(); // Bug #6 Fix
        }
    }

    // ── 菜单规则 ──
    private MenuRuleVM _selectedMenuRule;
    public MenuRuleVM SelectedMenuRule
    {
        get => _selectedMenuRule;
        set
        {
            SetProperty(ref _selectedMenuRule, value);
            RaisePropertyChanged(nameof(IsMenuRuleSelected)); // Bug #4 Fix：计算属性
        }
    }

    // Bug #4 Fix：改为计算属性，永远与选中项同步
    public bool IsMenuRuleSelected => SelectedMenuRule != null;

    // ── 自定义功能 
    private CustomFuncVM _selectedCustomFunc;
    public CustomFuncVM SelectedCustomFunc
    {
        get => _selectedCustomFunc;
        set
        {
            SetProperty(ref _selectedCustomFunc, value);
            RaisePropertyChanged(nameof(IsCustomFuncSelected)); // Bug #4 Fix
        }
    }

    public DelegateCommand ReLoadPerfConfigCommand { get; }
    public DelegateCommand SavePerfConfigCommand { get; }
    public DelegateCommand AddExcludeKeywordCommand { get; }
    public DelegateCommand<string> DeleteExcludeKeywordCommand { get; }
    public DelegateCommand AddMenuRuleCommand { get; }
    public DelegateCommand<MenuRuleVM> DeleteMenuRuleCommand { get; }
    public DelegateCommand AddCustomFuncCommand { get; }
    public DelegateCommand<CustomFuncVM> DeleteCustomFuncCommand { get; }
    public bool IsCustomFuncSelected => SelectedCustomFunc != null;

    public void OnLoadPerfConfig()
    {
        var c = _storageService.ConfigModel.PerformanceTestConfig;
        var u = _storageService.ConfigModel.UserConfig;

        PerfWebsiteTitle = c.WebsiteTitle;
        PerfWebsiteUrl = u.Url;
        PerfExcellentMs = c.Thresholds.ExcellentMs;
        PerfPassMs = c.Thresholds.PassMs;
        PerfTestMenuPage = c.TestMenuPage;
        PerfTestCustomFunc = c.TestCustomFunc;

        PerfExcludeKeywords.Clear();
        foreach (var kw in c.ExcludeKeywords)
            PerfExcludeKeywords.Add(kw);

        PerfMenuRules.Clear();
        foreach (var r in c.MenuRules)
            PerfMenuRules.Add(new MenuRuleVM
            {
                ResourceUrlContains = r.ResourceUrlContains ?? "",
                StrategyName = r.StrategyName ?? "default"
            });

        PerfCustomFunctions.Clear();
        foreach (var f in c.CustomFunctions)
            PerfCustomFunctions.Add(new CustomFuncVM
            {
                ResourceName = f.ResourceName ?? "",
                FunctionName = f.FunctionName,
                ClickSelector = f.ClickSelector,
                IsNewBrowserTab = f.IsNewBrowserTab,
                StrategyName = ResolveStrategyName(f.Strategy, c)
            });

        AvailableStrategyNames.Clear();
        foreach (var key in c.Strategies.Keys)
            AvailableStrategyNames.Add(key);
    }

    public void ReLoadPerfConfig()
    {

        var config = new PerformanceTestConfig();

        var excludeKeywords = new List<string> { "系统管理", "个人中心", "配置中心" };

        config.ExcludeKeywords = excludeKeywords;
        config.WebsiteTitle = "富岛安全管理网关软件";
        config.Thresholds = new PerformanceThresholds { ExcellentMs = 1000, PassMs = 3000 };
        config.TestMenuPage = true;
        config.TestCustomFunc = false;

        config.MenuRules.Clear();
        config.MenuRules.Add(new MenuRule
        {
            ResourceUrlContains = "/iotweb/",
            StrategyName = "iotWeb",
            Strategy = config.Strategies["iotWeb"]
        });
        config.MenuRules.Add(new MenuRule
        {
            ResourceUrlContains = "/index/",
            StrategyName = "rpf5",
            Strategy = config.Strategies["rpf5"]
        });
        config.MenuRules.Add(new MenuRule
        {
            ResourceUrlContains = "/kibana/",
            StrategyName = "systemLog",
            Strategy = config.Strategies["systemLog"]
        });
        config.MenuRules.Add(new MenuRule
        {
            ResourceUrlContains = "/scwg/",
            StrategyName = "scwg",
            Strategy = config.Strategies["scwg"]
        });

        config.CustomFunctions.Add(new CustomFuncItem
        {
            ResourceName = "常减压加工智能排产",
            ClickSelector = ".el-table__body a.alink",
            FunctionName = "排产结果查看",
            IsNewBrowserTab = true,
            Strategy = config.Strategies["default"]
        });


        _storageService.ConfigModel.PerformanceTestConfig = config;

        _storageService.SaveAppConfig();
    }


    /// <summary>反向从 Strategy 列表推算策略名称（用于加载已有配置）</summary>
    private static string ResolveStrategyName(
        List<WaitStrategy> strategy, PerformanceTestConfig config)
    {
        if (strategy == null || strategy.Count == 0) return "default";
        foreach (var kv in config.Strategies)
        {
            if (kv.Value == null || kv.Value.Count != strategy.Count) continue;
            bool match = true;
            for (int i = 0; i < kv.Value.Count; i++)
            {
                var a = kv.Value[i]; var b = strategy[i];
                if (a.Selector != b.Selector || a.State != b.State
                    || a.IsAll != b.IsAll || a.Sleep != b.Sleep)
                { match = false; break; }
            }
            if (match) return kv.Key;
        }
        return "default";
    }

    private void OnSavePerfConfig()
    {
        var c = _storageService.ConfigModel.PerformanceTestConfig;

        c.WebsiteTitle = PerfWebsiteTitle;
        //c.WebsiteUrl = PerfWebsiteUrl;
        c.Thresholds.ExcellentMs = PerfExcellentMs;
        c.Thresholds.PassMs = PerfPassMs;
        c.TestMenuPage = PerfTestMenuPage;
        c.TestCustomFunc = PerfTestCustomFunc;
        c.ExcludeKeywords = PerfExcludeKeywords.ToList();

        c.MenuRules.Clear();
        foreach (var vm in PerfMenuRules)
            c.MenuRules.Add(new MenuRule
            {
                ResourceUrlContains = vm.ResourceUrlContains,
                StrategyName = vm.StrategyName,
                Strategy = c.Strategies.TryGetValue(vm.StrategyName, out var ms)
                           ? ms : c.DefaultStrategy
            });

        c.CustomFunctions.Clear();
        foreach (var vm in PerfCustomFunctions)
            c.CustomFunctions.Add(new CustomFuncItem
            {
                ResourceName = vm.ResourceName,
                FunctionName = vm.FunctionName,
                ClickSelector = vm.ClickSelector,
                IsNewBrowserTab = vm.IsNewBrowserTab,
                Strategy = c.Strategies.TryGetValue(vm.StrategyName, out var fs)
                           ? fs : c.DefaultStrategy
            });
    }

    private void OnAddExcludeKeyword()
    {
        var kw = NewExcludeKeyword?.Trim();
        if (string.IsNullOrEmpty(kw) || PerfExcludeKeywords.Contains(kw)) return;
        PerfExcludeKeywords.Add(kw);
        NewExcludeKeyword = "";
    }

    private void OnDeleteExcludeKeyword(string keyword)
    {
        if (!string.IsNullOrEmpty(keyword)) PerfExcludeKeywords.Remove(keyword);
    }

    private void OnAddMenuRule()
    {
        var rule = new MenuRuleVM { ResourceUrlContains = "/new-path/", StrategyName = "default" };
        PerfMenuRules.Add(rule);
        SelectedMenuRule = rule;
    }

    private void OnDeleteMenuRule(MenuRuleVM rule)
    {
        if (rule == null) return;
        PerfMenuRules.Remove(rule);
        if (SelectedMenuRule == rule) SelectedMenuRule = null;
    }

    private void OnAddCustomFunc()
    {
        var func = new CustomFuncVM
        {
            ResourceName = "",
            FunctionName = "新功能",
            ClickSelector = "",
            StrategyName = "default"
        };
        PerfCustomFunctions.Add(func);
        SelectedCustomFunc = func;
    }

    private void OnDeleteCustomFunc(CustomFuncVM func)
    {
        if (func == null) return;
        PerfCustomFunctions.Remove(func);
        if (SelectedCustomFunc == func) SelectedCustomFunc = null;
    }

    #endregion

    #region sos
    public DelegateCommand TestConnectionCommand { get; }
    public DelegateCommand RefreshDatabasesCommand { get; }
    public DelegateCommand SaveConfigCommand { get; }
    public DelegateCommand LoadConfigCommand { get; }
    public DelegateCommand BrowseSosHomeCommand { get; }
    public DelegateCommand BrowseWorkDirCommand { get; }

    public DelegateCommand AddToMultiDbCommand { get; }

    private SosConfig _config;
    public SosConfig Config
    {
        get => _config;
        set => SetProperty(ref _config, value);
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    private string _testResult = "";
    public string TestResult
    {
        get => _testResult;
        set => SetProperty(ref _testResult, value);
    }

    private void LoadSosConfig()
    {
        Config = _storageService.ConfigModel.SosConfig;
    }

    private void OnSaveSosConfig()
    {
        _storageService.ConfigModel.SosConfig = Config;

        _storageService.SaveAppConfig("SOS");

        _ea.GetEvent<SosConfigChangedEvent>().Publish();
    }

    private async Task OnConnectionAsync()
    {
        IsBusy = true;

        TestResult = "正在连接...";

        var result = await _sosCommandService.GetDatabasesAsync();

        TestResult = result.Success
            ? $"连接成功！\n{result.Output}"
            : $"连接失败：{result.Error}";

        if (result.Success)
        {
            LogService.Instance.AddLog("ConnectionView", $"SOS 服务器 {TestResult}", "notice");

            _ea.GetEvent<ConnectionStatusChangedEvent>().Publish(true);
        }

        IsBusy = false;
    }

    private void OnBrowsePath()
    {
        var dialog = new System.Windows.Forms.FolderBrowserDialog();
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            Config.SosWorkDir = dialog.SelectedPath;
    }

    // 刷新数据库
    private async Task OnRefreshDatabasesAsync()
    {
        if (string.IsNullOrWhiteSpace(Config.Server)) return;

        IsBusy = true;
        try
        {
            var result = await _sosCommandService.GetDatabasesAsync();
            if (result.Success)
            {
                // 1. 直接取协议层解析好的别名/路径列表，不再拆文本
                var incomingDatabases = result.DataAs<List<string>>() ?? new List<string>();

                bool hasNew = false;
                foreach (var db in incomingDatabases)
                {
                    string trimmedDb = db.Trim();
                    if (string.IsNullOrEmpty(trimmedDb)) continue;

                    // 2. 核心逻辑：如果 Config.Databases 中不包含当前路径，则添加
                    // 使用 StringComparison.OrdinalIgnoreCase 忽略大小写差异
                    if (!Config.Databases.Any(x => x.Equals(trimmedDb, StringComparison.OrdinalIgnoreCase)))
                    {
                        Config.Databases.Add(trimmedDb);
                        hasNew = true;
                    }
                }

                // 3. 如果当前没有选中数据库，或者当前选中的不在列表中，默认选中第一个
                if (string.IsNullOrEmpty(Config.Database) && Config.Databases.Count > 0)
                {
                    Config.Database = Config.Databases[0];
                }

                // 4. 如果有新添加的内容，保存配置到文件
                if (hasNew)
                {
                    _storageService.SaveAppConfig("sos databases");
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Refresh", $"刷新数据库失败: {ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnBrowseSosHome()
    {
        // 使用 WPF 自己的 OpenFolderDialog (.NET 8.0+)
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择 SOS Home 目录",
            //InitialDirectory = WorkDir // 可选：设置初始路径
        };

        // ShowDialog 返回的是 bool? (Nullable Boolean)
        if (dialog.ShowDialog() == true)
        {
            Config.SosHome = dialog.FolderName;
        }
    }


    // 3. 实现添加逻辑
    private void OnAddToMultiDb()
    {
        // 1. 根据单选框状态获取当前应该添加的项（路径 或 别名）
        string targetDb = Config.UsePath ? Config.Database : Config.Alias;

        if (string.IsNullOrWhiteSpace(targetDb)) return;

        // 2. 获取当前已经存在的库列表，防止重复添加
        var existingDbs = Config.GetMultiActiveDatabases();

        if (!existingDbs.Contains(targetDb, StringComparer.OrdinalIgnoreCase))
        {
            // 3. 追加到字符串中
            if (string.IsNullOrWhiteSpace(Config.MultiActiveDatabasesStr))
            {
                Config.MultiActiveDatabasesStr = targetDb;
            }
            else
            {
                // 保证换行拼接
                Config.MultiActiveDatabasesStr = Config.MultiActiveDatabasesStr.TrimEnd() + Environment.NewLine + targetDb;
            }

            // 4. 强制刷新 UI 显示 (如果 Config 实现了 INotifyPropertyChanged，这一步其实可以省略，但为了保险起见我们可以通知外层)
            RaisePropertyChanged(nameof(Config));
        }
    }

    #endregion


    #region WeChat

    private readonly WeChatService _weChatService;

    // 配置对象
    public WeChatConfig WeChatConfig => _storageService.ConfigModel.WeComConfig;

    private bool _isScheduleEdit;
    public bool IsScheduleEdit
    {
        get => _isScheduleEdit;
        set => SetProperty(ref _isScheduleEdit, value);
    }


    // 部门列表
    private ObservableCollection<DeptInfo> _departments = new();
    public ObservableCollection<DeptInfo> Departments
    {
        get => _departments;
        set => SetProperty(ref _departments, value);
    }

    // 成员列表
    private ObservableCollection<UserDetail> _users = new();
    public ObservableCollection<UserDetail> Users
    {
        get => _users;
        set => SetProperty(ref _users, value);
    }

    // 选中的部门 (用于联动过滤成员)
    private DeptInfo _selectedDept;
    public DeptInfo SelectedDept
    {
        get => _selectedDept;
        set
        {
            if (SetProperty(ref _selectedDept, value))
            {
                _ = FilterUsersByDept(value?.id);
            }
        }
    }


    // --- 时间相关数据源 ---
    public ObservableCollection<string> Hours { get; } = new(Enumerable.Range(0, 24).Select(i => i.ToString("D2")));
    public ObservableCollection<string> Minutes { get; } = new(Enumerable.Range(0, 12).Select(i => (i * 5).ToString("D2"))); // 每5分钟一个档
    public ObservableCollection<DurationOption> DurationOptions { get; } = new()
    {
        new DurationOption("30分钟", 30),
        new DurationOption("1小时", 60),
        new DurationOption("1.5小时", 90),
        new DurationOption("2小时", 120),
        new DurationOption("3小时", 180)
    };

    private DateTime _selectedDate = DateTime.Now.Date;
    public DateTime SelectedDate { get => _selectedDate; set => SetProperty(ref _selectedDate, value); }

    private string _selectedHour = DateTime.Now.Hour.ToString("D2");
    public string SelectedHour { get => _selectedHour; set => SetProperty(ref _selectedHour, value); }

    private string _selectedMinute = "00";
    public string SelectedMinute { get => _selectedMinute; set => SetProperty(ref _selectedMinute, value); }

    private DurationOption _selectedDuration;
    public DurationOption SelectedDuration { get => _selectedDuration; set => SetProperty(ref _selectedDuration, value); }

    private bool _isWholeDay;
    public bool IsWholeDay { get => _isWholeDay; set => SetProperty(ref _isWholeDay, value); }

    private ObservableCollection<MeetingRoom> _meetingRooms = new();
    public ObservableCollection<MeetingRoom> MeetingRooms { get => _meetingRooms; set => SetProperty(ref _meetingRooms, value); }

    private MeetingRoom _selectedRoom;
    public MeetingRoom SelectedRoom { get => _selectedRoom; set => SetProperty(ref _selectedRoom, value); }

    // 参与者显示文本
    private string _scheduleAttendeesDisplay;
    public string ScheduleAttendeesDisplay { get => _scheduleAttendeesDisplay; set => SetProperty(ref _scheduleAttendeesDisplay, value); }

    // Popup 相关
    private bool _isUserPickerOpen;
    public bool IsUserPickerOpen { get => _isUserPickerOpen; set => SetProperty(ref _isUserPickerOpen, value); }

    private string _userSearchText;
    public string UserSearchText
    {
        get => _userSearchText;
        set { if (SetProperty(ref _userSearchText, value)) RaisePropertyChanged(nameof(FilteredUsers)); }
    }

    // 过滤后的列表（供 ListView 绑定）
    public IEnumerable<UserDetail> FilteredUsers
    {
        get
        {
            if (string.IsNullOrWhiteSpace(UserSearchText))
                return Users;

            return Users.Where(u => u.name.Contains(UserSearchText, StringComparison.OrdinalIgnoreCase) ||
                                    u.userid.Contains(UserSearchText, StringComparison.OrdinalIgnoreCase));
        }
    }

    // 日程控制台属性
    private string _scheduleTitle = "新建日程";
    public string ScheduleTitle { get => _scheduleTitle; set => SetProperty(ref _scheduleTitle, value); }

    private string _scheduleStart = DateTime.Now.AddHours(2).ToString("yyyy-MM-dd HH:mm:ss");
    public string ScheduleStart { get => _scheduleStart; set => SetProperty(ref _scheduleStart, value); }

    private string _scheduleAttendees; // 多个ID逗号隔开
    public string ScheduleAttendees { get => _scheduleAttendees; set => SetProperty(ref _scheduleAttendees, value); }


    // 必须使用 ObservableCollection，这样增加数据时 ListView 才会自动刷新
    private ObservableCollection<ScheduleDataDisplay> _recentSchedules = new();
    public ObservableCollection<ScheduleDataDisplay> RecentSchedules
    {
        get => _recentSchedules;
        set => SetProperty(ref _recentSchedules, value);
    }

    // 按钮文字动态切换：是“立即创建”还是“保存修改”
    public string SubmitButtonText => string.IsNullOrEmpty(CurrentScheduleId) ? "立即创建" : "保存修改";

    private ScheduleDataDisplay _selectedRecentSchedule;
    public ScheduleDataDisplay SelectedRecentSchedule
    {
        get => _selectedRecentSchedule;
        set
        {
            // 当用户在列表中点击某一行时
            if (SetProperty(ref _selectedRecentSchedule, value) && value != null)
            {
                // 调用回填方法（注意：这里是异步调用，使用 _ = 忽略 Task）
                _ = OnScheduleSelected(value.Id);
            }
        }
    }

    private string _currentScheduleId;
    public string CurrentScheduleId { get => _currentScheduleId; set => SetProperty(ref _currentScheduleId, value); }

    public DelegateCommand ResetFormCommand { get; }
    public DelegateCommand SaveWechatConfigCommand { get; }
    public DelegateCommand TestWeComCommand { get; }
    public DelegateCommand FetchOrgCommand { get; }
    public DelegateCommand CreateScheduleCommand { get; }
    public DelegateCommand CancleCreateScheduleCommand { get; }
    public DelegateCommand DeleteScheduleCommand { get; }
    public DelegateCommand ShowUserPickerCommand { get; }
    public DelegateCommand ConfirmUsersCommand { get; }
    public DelegateCommand SyncScheduleCommand { get; }

    private void OnSaveConfig()
    {
        _storageService.SaveAppConfig("WeComSettings");
        MessageBox.Show("配置已保存，部分设置（如端口）重启后生效。");
    }

    private async Task OnTestConnection()
    {
        try
        {
            string token = await _weChatService.GetAccessToken();
            MessageBox.Show($"连接成功！\nAccessToken: {token.Substring(0, 15)}...");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"连接失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task OnFetchsimpleOrg()
    {
        try
        {
            // 1. 获取部门列表
            var deptRes = await _weChatService.GetDepartmentsimplelist();
            if (deptRes?.ErrCode == 0)
            {
                Departments.Clear();
                deptRes.department_id.ForEach(d => Departments.Add(d));
            }

            // 2. 获取成员详情列表
            var userList = await _weChatService.GetAllUsersAsync();
            Users.Clear();
            userList.ForEach(u => Users.Add(u));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"同步组织架构失败: {ex.Message}");
        }
    }

    private async Task OnFetchOrg()
    {
        try
        {
            // 1. 获取部门列表 (现在包含名称了)
            var deptRes = await _weChatService.GetDepartmentList();
            if (deptRes?.ErrCode == 0 && deptRes.department != null)
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    Departments.Clear();
                    foreach (var dept in deptRes.department)
                    {
                        Departments.Add(dept);
                    }
                });
            }


            // 2. 获取成员详情列表
            var userList = await _weChatService.GetAllUsersAsync();

            Application.Current.Dispatcher.Invoke(() =>
            {
                Users.Clear();
                userList.ForEach(u => Users.Add(u));
            });
            // 3. 同步会议室
            var rooms = await _weChatService.GetMeetingRooms();
            Application.Current.Dispatcher.Invoke(() =>
            {
                MeetingRooms.Clear();
                foreach (var room in rooms)
                {
                    MeetingRooms.Add(room);
                }

                // 默认选中第一个或提示请选择
                if (MeetingRooms.Any())
                    SelectedRoom = MeetingRooms.FirstOrDefault();
            });

        }
        catch (Exception ex)
        {
            MessageBox.Show($"同步组织架构失败: {ex.Message}");
        }
    }

    private async Task FilterUsersByDept(int? deptId)
    {
        if (deptId == null) return;
        var allUsers = await _weChatService.GetAllUsersAsync();
        Users.Clear();
        var filtered = allUsers.Where(u => u.department.Contains(deptId.Value));
        foreach (var user in filtered) Users.Add(user);
    }

    private async Task OnCreateSchedule()
    {
        if (string.IsNullOrEmpty(ScheduleTitle)) return;

        try
        {

            // 1. 合并开始时间
            DateTime start = SelectedDate.Date
                .AddHours(int.Parse(SelectedHour))
                .AddMinutes(int.Parse(SelectedMinute));

            DateTime end;

            if (IsWholeDay)
            {
                // 全天日程：开始时间设为当天 00:00:00，结束时间为当天 23:59:59
                start = SelectedDate.Date;
                end = start.AddDays(1).AddSeconds(-1);
            }
            else
            {
                // 普通日程：根据时长计算结束时间
                int minutesToAdd = SelectedDuration?.Minutes ?? 60;
                end = start.AddMinutes(minutesToAdd);
            }

            // 2. 构造请求
            var req = new WeChatScheduleRequest
            {
                Schedule = new ScheduleInfo
                {
                    summary = ScheduleTitle,
                    start_time = WeChatService.ToUnixTimestamp(start),
                    end_time = WeChatService.ToUnixTimestamp(end),
                    is_whole_day = (uint)(IsWholeDay ? 1 : 0),
                    location = SelectedRoom?.name, // 使用选中的会议室名称
                    attendees = Users.Where(u => u.IsSelected).Select(u => new Attendee { userid = u.userid }).ToList()
                }
            };

            string sid = await _weChatService.CreateSchedule(req);
            if (!string.IsNullOrEmpty(sid))
            {
                CurrentScheduleId = sid;
                MessageBox.Show("日程创建成功！");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"创建失败: {ex.Message}");
        }
    }

    private async Task OnDeleteSchedule()
    {
        if (string.IsNullOrEmpty(CurrentScheduleId)) return;

        if (MessageBox.Show("确定要删除此日程吗？", "确认", MessageBoxButton.YesNo) == MessageBoxResult.No)
            return;

        try
        {
            bool success = await _weChatService.DeleteSchedule(CurrentScheduleId);
            if (success)
            {
                // 1. 从 UI 集合中移除
                var itemToRemove = RecentSchedules.FirstOrDefault(x => x.Id == CurrentScheduleId);
                if (itemToRemove != null)
                {
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        RecentSchedules.Remove(itemToRemove);
                    });
                }

                // 2. 重置表单状态
                OnResetForm();

                // 3. 持久化更新后的列表
                _storageService.SaveAppConfig("DeleteSchedule");

                MessageBox.Show("日程已成功删除");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除失败: {ex.Message}");
        }
    }

    // --- 逻辑：回填 UI ---
    private async Task OnScheduleSelected(string scheduleId)
    {
        if (string.IsNullOrEmpty(scheduleId)) return;

        var detail = await _weChatService.GetScheduleDetailAsync(scheduleId);
        if (detail == null) return;

        // 1. 基本信息回填
        CurrentScheduleId = detail.schedule_id;
        ScheduleTitle = detail.summary;
        IsWholeDay = detail.is_whole_day == 1;
        SelectedRoom = MeetingRooms.FirstOrDefault(r => r.name == detail.location);

        // 2. 时间回填
        DateTime start = WeChatService.FromUnixTimestamp(detail.start_time);
        DateTime end = WeChatService.FromUnixTimestamp(detail.end_time);

        SelectedDate = start.Date;
        SelectedHour = start.Hour.ToString("D2");
        SelectedMinute = ((start.Minute / 5) * 5).ToString("D2");

        // 3. 计算时长并回填下拉框
        int durationMinutes = (int)(end - start).TotalMinutes;
        SelectedDuration = DurationOptions.FirstOrDefault(d => d.Minutes == durationMinutes)
                           ?? DurationOptions.FirstOrDefault(d => d.Minutes == 60);

        // 4. 参与者勾选回填
        foreach (var user in Users)
        {
            user.IsSelected = detail.attendees?.Any(a => a.userid == user.userid) ?? false;
        }
        // 更新参与者显示文字
        OnConfirmUsers();

        RaisePropertyChanged(nameof(SubmitButtonText));
    }

    private void OnResetForm()
    {

        IsScheduleEdit = true;
        // 1. 清空当前 ID，这样 SubmitButtonText 就会变回 "立即创建"
        CurrentScheduleId = string.Empty;

        // 2. 清空表单
        ScheduleTitle = "新会议";
        ScheduleAttendeesDisplay = string.Empty;
        foreach (var u in Users) u.IsSelected = false;

        // 3. 时间重置为当前
        SelectedDate = DateTime.Now;
        SelectedHour = DateTime.Now.Hour.ToString("D2");
        SelectedMinute = "00";

        // 4. 通知界面刷新
        RaisePropertyChanged(nameof(SubmitButtonText));
        SelectedRecentSchedule = null; // 取消列表选中状态
    }

    // --- 核心逻辑：提交（创建或更新） ---
    private async Task OnSubmitSchedule()
    {
        try
        {
            // --- 1. 计算时间戳 ---
            DateTime start = SelectedDate.Date.AddHours(int.Parse(SelectedHour)).AddMinutes(int.Parse(SelectedMinute));
            int duration = SelectedDuration?.Minutes ?? 60;
            DateTime end = IsWholeDay ? start.Date.AddDays(1).AddSeconds(-1) : start.AddMinutes(duration);

            // --- 2. 准备数据对象 ---
            var scheduleData = new ScheduleDetail
            {
                summary = ScheduleTitle,
                start_time = WeChatService.ToUnixTimestamp(start),
                end_time = WeChatService.ToUnixTimestamp(end),
                is_whole_day = (uint)(IsWholeDay ? 1 : 0),
                location = SelectedRoom?.name,
                attendees = Users.Where(u => u.IsSelected).Select(u => new AttendeeInfo { userid = u.userid }).ToList()
            };

            // --- 3. 判断是更新还是创建 ---
            if (string.IsNullOrEmpty(CurrentScheduleId))
            {
                // 执行创建
                var req = new WeChatScheduleRequest
                {
                    Schedule = new ScheduleInfo
                    {
                        summary = ScheduleTitle,
                        start_time = WeChatService.ToUnixTimestamp(start),
                        end_time = WeChatService.ToUnixTimestamp(end),
                        is_whole_day = (uint)(IsWholeDay ? 1 : 0),
                        location = SelectedRoom?.name, // 使用选中的会议室名称
                        attendees = Users.Where(u => u.IsSelected).Select(u => new Attendee { userid = u.userid }).ToList()
                    }
                };

                string newSid = await _weChatService.CreateSchedule(req);

                if (!string.IsNullOrEmpty(newSid))
                {
                    // 构造一个要在列表显示的简易对象
                    var displayItem = new ScheduleDataDisplay
                    {
                        Id = newSid,
                        Summary = ScheduleTitle, // 当前输入的标题
                                                 // 格式化当前选中的时间显示在列表中
                        TimeStr = $"{SelectedDate:MM-dd} {SelectedHour}:{SelectedMinute}"
                    };

                    // UI 线程安全更新
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        // 插入到列表的第一行
                        RecentSchedules.Insert(0, displayItem);
                    });
                }
            }
            else
            {
                // 执行更新
                scheduleData.schedule_id = CurrentScheduleId;
                bool success = await _weChatService.UpdateScheduleAsync(scheduleData);
                if (success)
                {
                    MessageBox.Show("日程更新成功！");
                }
            }

            IsScheduleEdit = false;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"提交失败: {ex.Message}");
        }
    }

    private void OnConfirmUsers()
    {
        // 1. 筛选出所有被勾选的人
        var selected = Users.Where(u => u.IsSelected).ToList();

        // 2. 更新界面显示的文本（如: "张三, 李四"）
        ScheduleAttendeesDisplay = string.Join(", ", selected.Select(u => u.name));

        // 3. 关闭 Popup
        IsUserPickerOpen = false;

        // 4. (可选) 清空搜索框
        UserSearchText = string.Empty;
    }

    private async Task SyncHistorySchedules()
    {
        if (RecentSchedules.Count == 0) return;

        // 遍历历史列表，调用 GetDetail 同步最新的标题和时间
        foreach (var item in RecentSchedules.ToList())
        {
            var detail = await _weChatService.GetScheduleDetailAsync(item.Id);
            if (detail != null)
            {
                item.Summary = detail.summary;
                item.TimeStr = WeChatService.FromUnixTimestamp(detail.start_time).ToString("yyyy-MM-dd HH:mm");
            }
            else
            {
                // 如果 API 返回空，说明日程可能在企微后台被删除了，本地也移除
                RecentSchedules.Remove(item);
            }
        }
    }

    #endregion

    #region dialog
    public DialogCloseListener RequestClose { get; }
    public bool CanCloseDialog() => true;
    public void OnDialogOpened(IDialogParameters parameters) { }
    public void OnDialogClosed() { }
    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.OK);
    }

    #endregion

    /// <summary>
    /// 「根据需求分析创建产品/版本」（2026-11-10 用户需求）：
    /// 扫当前工作区各版本 PRDocuments 下最新的需求纪要 → 解析会议结论里的版本号/定版时间；
    /// 产品不存在 ⇒ 建产品+版本；产品在但版本不在 ⇒ 建版本；版本已存在 ⇒ 提示，不重复建。
    /// </summary>
    private void OnCreateFromRequirement()
    {
        try
        {
            var ws = SelectedWorkspace;
            if (ws == null)
            {
                MessageBox.Show("请先选择工作空间", "创建产品/版本", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 1) 只扫「当前激活版本」的 PRDocuments（与 HelloView 同口径，用户确认这是正确设计）
            var documents = _storageService.GetPRDocuments() ?? new List<PRDocument>();
            var candidates = documents
                .Where(d => !string.IsNullOrWhiteSpace(d.FilePath) && File.Exists(d.FilePath))
                .Where(d =>
                {
                    var ext = Path.GetExtension(d.FilePath).ToLowerInvariant();
                    return ext is ".docx" or ".md";
                })
                // 优先「需求分析纪要」，其次按修改时间最新
                .OrderByDescending(d => Path.GetFileName(d.FilePath)
                    .Contains("需求分析纪要", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(d => File.GetLastWriteTime(d.FilePath))
                .ToList();

            if (candidates.Count == 0)
            {
                MessageBox.Show("未找到需求分析文档：请先把需求纪要放进「产品 / 版本 / PRDocuments」目录。",
                    "创建产品/版本", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var latestPath = candidates[0].FilePath;

            // 2) 解析会议结论
            string text = RequirementDocParser.ReadDocumentText(latestPath);
            var (versionNumber, dueDate) = RequirementDocParser.ParseMeetingConclusion(text);
            if (string.IsNullOrWhiteSpace(versionNumber))
            {
                MessageBox.Show($"未能从「{Path.GetFileName(latestPath)}」解析出版本号。\n" +
                                "会议结论里需要有「版本号同步更新为: V3.0.xxxxxx」这样的写法。",
                    "创建产品/版本", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            versionNumber = versionNumber.Trim().ToUpperInvariant();

            // 3) 定产品：当前选中的产品 → 文件名猜测
            string? productName = SelectedProduct?.ProductName
                                  ?? RequirementDocParser.GuessProductName(Path.GetFileName(latestPath));
            if (string.IsNullOrWhiteSpace(productName))
            {
                MessageBox.Show("无法确定产品名：请先在左侧选择产品，或把产品名写进需求文档文件名。",
                    "创建产品/版本", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 4) 已存在检查
            ws.ProductModels.TryGetValue(productName, out var existingProduct);
            if (existingProduct?.ProductVersions.Any(v =>
                    string.Equals(v.VersionNumber, versionNumber, StringComparison.OrdinalIgnoreCase)) == true)
            {
                MessageBox.Show($"版本 {versionNumber} 已存在（{productName}），无需重复创建。",
                    "创建产品/版本", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            bool newProduct = existingProduct == null;

            // 5) 建目录 + 更新模型
            _storageService.InitializeProductStructure(ws.Name, productName, versionNumber);

            if (existingProduct == null)
            {
                existingProduct = new ProductModel { ProductName = productName };
                ws.ProductModels[productName] = existingProduct;
            }

            var newVersion = new VersionModel
            {
                VersionNumber = versionNumber,
                CreatedDate = DateTime.Now,
                // 会议结论里的定版时间直接落成版本的定版记录（IsFixed），首页"已定版 · 日期"即用它
                IsFixed = dueDate.HasValue,
                FixedDate = dueDate,
                Description = dueDate.HasValue ? $"定版时间：{dueDate.Value:yyyy-MM-dd}" : "",
            };
            existingProduct.ProductVersions.Add(newVersion);
            existingProduct.ActiveVersionModel = newVersion;
            ws.LastProductName = productName;

            _storageService.SaveAppConfig("根据需求分析创建产品版本");

            // 6) 刷新 UI + 通知其他界面
            LoadWorkSpaceData();
            RaisePropertyChanged(nameof(HasAnyProduct));
            RaisePropertyChanged(nameof(HasAnyVersion));
            _ea.GetEvent<ProductEvent>().Publish();
            _ea.GetEvent<WorkspaceChangedEvent>().Publish();
            _ea.GetEvent<RefreshExplorerEvent>().Publish("根据需求分析创建产品版本");

            string dueText = dueDate.HasValue ? dueDate.Value.ToString("yyyy-MM-dd") : "（纪要没解析到定版时间）";
            MessageBox.Show(
                $"{(newProduct ? "已创建产品并建版本" : "已创建版本")}：{productName} / {versionNumber}\n定版时间：{dueText}",
                "创建成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ConfigView", $"根据需求分析创建产品/版本失败：{ex.Message}", "error");
            MessageBox.Show($"创建失败：{ex.Message}", "创建产品/版本", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}