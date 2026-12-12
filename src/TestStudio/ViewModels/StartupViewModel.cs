using Core.Events;
using GitModule.Infrastructure;
using GitModule.Services;
using Core.Interfaces;
using Core.Models;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace TestStudio.ViewModels;

public class StartupViewModel : BindableBase
{
    #region 属性

    private readonly Prism.Events.IEventAggregator _eventAggregator;

    private List<RecentProductModel> _allProducts = new();

    public ObservableCollection<RecentProductModel> FilteredProducts { get; } = new();

    private RecentProductModel _selectedProduct;
    public RecentProductModel SelectedProduct
    {
        get => _selectedProduct;
        set => SetProperty(ref _selectedProduct, value);
    }

    private bool _isAutoCreateWorkspace = true; // 默认勾选
    public bool IsAutoCreateWorkspace
    {
        get => _isAutoCreateWorkspace;
        set => SetProperty(ref _isAutoCreateWorkspace, value);
    }

    private bool _isNewProductFlyoutOpen;
    public bool IsNewProductFlyoutOpen { get => _isNewProductFlyoutOpen; set => SetProperty(ref _isNewProductFlyoutOpen, value); }

    private string _searchText;
    public string SearchText { get => _searchText; set { SetProperty(ref _searchText, value); FilterProducts(); } }

    private string _newProductName;
    public string NewProductName { get => _newProductName; set => SetProperty(ref _newProductName, value); }

    private string _validationMessage;
    public string ValidationMessage { get => _validationMessage; set => SetProperty(ref _validationMessage, value); }

    private string _newProductVersion = "";
    public string NewProductVersion { get => _newProductVersion; set => SetProperty(ref _newProductVersion, value); }

    public event Action<RecentProductModel> ProductSelected;

    #endregion

    #region 命令
    public DelegateCommand<RecentProductModel> OpenProductCommand { get; }
    public DelegateCommand<RecentProductModel> RemoveProductCommand { get; }
    public DelegateCommand OpenFolderCommand { get; }
    public DelegateCommand ShowNewProductCommand { get; }
    public DelegateCommand CreateProductCommand { get; }
    public DelegateCommand CancelNewProductCommand { get; }
    public DelegateCommand ContinueWithoutProductCommand { get; }

    /// <summary>起始页右侧：打开一个已有的工作区目录。</summary>
    public DelegateCommand OpenWorkspaceCommand { get; }

    /// <summary>起始页右侧：克隆远程存储库并在克隆后打开。</summary>
    public DelegateCommand CloneRepositoryCommand { get; }

    #endregion

    #region ctor

    private readonly IStorageService _storageService;
    private readonly IGitService _gitService;
    private readonly IGitDialogService _gitDialogs;
    public StartupViewModel(
        IStorageService storageService,
        Prism.Events.IEventAggregator eventAggregator,
        IGitService gitService,
        IGitDialogService gitDialogs)
    {
        _storageService = storageService;
        _eventAggregator = eventAggregator;
        _gitService = gitService;
        _gitDialogs = gitDialogs;

        OpenProductCommand = new DelegateCommand<RecentProductModel>(OnOpenProduct);

        RemoveProductCommand = new DelegateCommand<RecentProductModel>(OnRemoveProduct);

        OpenFolderCommand = new DelegateCommand(OnOpenFolder);

        ShowNewProductCommand = new DelegateCommand(() =>
        {
            // 打开时清空上次输入，避免残留
            NewProductName = "";
            NewProductVersion = "";
            ValidationMessage = "";
            IsNewProductFlyoutOpen = true;
        });

        CreateProductCommand = new DelegateCommand(OnCreateProduct);

        CancelNewProductCommand = new DelegateCommand(() => IsNewProductFlyoutOpen = false);

        ContinueWithoutProductCommand = new DelegateCommand(() => ProductSelected?.Invoke(null));

        OpenWorkspaceCommand = new DelegateCommand(OnOpenWorkspace);
        CloneRepositoryCommand = new DelegateCommand(() => _ = OnCloneRepositoryAsync());

        LoadRecentProducts();
    }

    #endregion

    #region 命令实现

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
        var recent = new RecentProductModel
        {
            Name = info.Value.product,
            Path = selectedPath,
            Version = info.Value.version,
            LastOpened = DateTime.Now
        };

        ProductSelected?.Invoke(recent);
    }

    /// <summary>起始页「打开工作区」：选择工作区目录（或工作区下的版本目录）并打开其中的产品。</summary>
    private void OnOpenWorkspace()
    {
        var dialog = new OpenFolderDialog { Title = "选择工作区文件夹（或工作区下的版本目录）" };
        if (dialog.ShowDialog() != true) return;

        OpenWorkspacePath(dialog.FolderName);
    }

    /// <summary>
    /// 把路径当作工作区打开：能解析成"版本目录"就直接打开该产品，
    /// 否则按工作区根目录处理（必要时登记到配置里），打开其中最近使用的产品。
    /// </summary>
    private bool OpenWorkspacePath(string rawPath)
    {
        var path = rawPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // 1) 直接选中了 Workspaces\ws\product\version
        var managed = _storageService.ParseManagedPath(path);
        if (managed is { product: not null, version: not null } info)
        {
            _storageService.SyncConfigEnvironment(info.ws, info.product, info.version);
            ProductSelected?.Invoke(new RecentProductModel
            {
                Name = info.product,
                Path = path,
                Version = info.version,
                LastOpened = DateTime.Now
            });
            return true;
        }

        // 2) 当作工作区根目录
        var workspaceName = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(workspaceName))
        {
            MessageBox.Show("无法从所选路径识别工作区名称。", "打开工作区");
            return false;
        }

        _storageService.ScanWorkspacesFromDisk();
        if (!_storageService.ConfigModel.Workspaces.TryGetValue(workspaceName, out var workspace))
        {
            workspace = new WorkspaceModel
            {
                Name = workspaceName,
                Description = "从磁盘打开的工作区"
            };
            _storageService.ConfigModel.Workspaces[workspaceName] = workspace;
            _storageService.SaveAppConfig("打开工作区");
        }

        var latest = _storageService.BuildFromWorkspace(workspace)
            .OrderByDescending(p => p.LastOpened)
            .FirstOrDefault();

        if (latest is null)
        {
            MessageBox.Show(
                $"工作区「{workspaceName}」下还没有可打开的产品/版本。\n\n可以在主界面里创建新项目，或选择该工作区下的版本目录。",
                "打开工作区");
            return false;
        }

        _storageService.SyncConfigEnvironment(workspaceName, latest.Name, latest.Version);
        ProductSelected?.Invoke(latest);
        return true;
    }

    /// <summary>起始页「克隆存储库」：克隆完成后尝试作为工作区打开，并让 Git 面板切换到该仓库。</summary>
    private async Task OnCloneRepositoryAsync()
    {
        var input = _gitDialogs.RequestClone(_storageService.WorkspacesRoot);
        if (input is null) return; // 用户取消

        GitModule.Models.GitOperationResult<GitModule.Models.GitStatusSnapshot> result;
        try
        {
            result = await _gitService.CloneRepositoryAsync(input.Value.Url, input.Value.TargetPath).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"克隆失败：{ex.Message}", "克隆存储库");
            return;
        }

        if (!result.Succeeded)
        {
            MessageBox.Show(result.Message, "克隆存储库");
            return;
        }

        // 让 Git 面板直接显示克隆下来的仓库
        _eventAggregator.GetEvent<GitModule.Events.GitOpenRepositoryRequestedEvent>()
            .Publish(input.Value.TargetPath);

        if (!OpenWorkspacePath(input.Value.TargetPath))
        {
            MessageBox.Show(
                $"仓库已克隆到：\n{input.Value.TargetPath}\n\n该目录不是 TestStudio 工作区结构，已保留在磁盘上，可稍后作为工作区打开。",
                "克隆完成");
        }
    }

    private void OnOpenProduct(RecentProductModel product)
    {
        // 优先使用参数，参数为空则使用属性
        var target = product ?? SelectedProduct;

        if (target == null) return;

        // 列表现在跨工作空间聚合，必须按条目自己的空间算路径；
        // 老数据没有 WorkspaceName 时退回当前工作空间。
        string wsName = string.IsNullOrWhiteSpace(target.WorkspaceName)
            ? _storageService.ConfigModel.CurrentWorkspaceName
            : target.WorkspaceName;

        string verifiedPath = string.IsNullOrWhiteSpace(wsName)
            ? target.Path
            : _storageService.GetVersionRoot(wsName, target.Name, target.Version);

        if (!Directory.Exists(verifiedPath))
        {
            MessageBox.Show($"产品路径已不存在: \n{verifiedPath}", "提示");
            return;
        }

        // 跨工作空间切换：不先同步环境，ActivateProduct 会在“当前工作空间”里找不到这个产品，
        // 表现就是点了没反应 / 弹“无法激活该项目”。
        if (!string.IsNullOrEmpty(wsName)
            && !string.Equals(wsName, _storageService.ConfigModel.CurrentWorkspaceName, StringComparison.Ordinal))
        {
            _storageService.SyncConfigEnvironment(wsName, target.Name, target.Version);
        }

        target.WorkspaceName = wsName;
        target.Path = verifiedPath;

        // 触发事件通知 App.xaml.cs
        ProductSelected?.Invoke(target);
    }

    public void LoadRecentProducts()
    {
        _allProducts.Clear();

        var config = _storageService.ConfigModel;

        // ★ 启动页要能切到任意工作空间的项目。旧实现只列 CurrentWorkspace，
        //   别的空间的项目在这里根本没有入口（主界面产品面板是按工作空间聚合的）。
        foreach (var workspace in config.Workspaces.Values)
        {
            foreach (var p in _storageService.BuildFromWorkspace(workspace))
            {
                p.WorkspaceName = workspace.Name;
                _allProducts.Add(p);
            }
        }

        FilterProducts();
    }

    private void OnRemoveProduct(RecentProductModel product)
    {
        var target = product ?? SelectedProduct;
        if (target == null) return;

        var result = MessageBox.Show(
            $"确定要删除产品「{target.Name}」吗？\n这将同时删除该产品在磁盘上的所有文件，且无法恢复。",
            "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        // 列表跨工作空间聚合后，必须按条目自己的空间删除；
        // 用 CurrentWorkspace 会在「跨空间删除」时把当前空间的同名产品目录删掉。
        string wsName = string.IsNullOrWhiteSpace(target.WorkspaceName)
            ? _storageService.ConfigModel.CurrentWorkspaceName
            : target.WorkspaceName;

        _storageService.ConfigModel.Workspaces.TryGetValue(wsName ?? "", out var workSpace);

        // FIX: 按 ProductName 字段查找，不能用字典 Key（Key 是 ConfigAlias，可能跟 ProductName 不一致）
        var entry = workSpace?.ProductModels.Values
            .FirstOrDefault(v => v.ProductName == target.Name);

        if (entry != null)
        {
            try
            {
                // 产品根目录 = Workspaces\{工作空间}\{产品名}（ProductPath 指向版本目录，
                // 且未激活过的产品 ProductPath 为空，所以统一按结构拼接，更可靠）
                string productRoot = Path.Combine(_storageService.WorkspacesRoot, workSpace!.Name, target.Name);

                if (Directory.Exists(productRoot))
                    Directory.Delete(productRoot, recursive: true);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"删除产品文件夹失败：{ex.Message}\n配置记录仍会被移除。", "警告");
            }

            // 关键修复：必须把产品从配置字典里删掉。
            // 旧实现只删了本地列表和磁盘目录，ConfigModel 里的记录仍在，
            // 重启后 BuildFromWorkspace 又会把它列出来（文件夹已没了，点进去报"路径不存在"），
            // 状态栏/配置页也会继续显示这个"幽灵产品"。
            var kv = workSpace!.ProductModels.FirstOrDefault(
                x => x.Value != null && x.Value.ProductName == target.Name);
            if (kv.Key != null)
                workSpace.ProductModels.Remove(kv.Key);

            if (workSpace.LastProductName == target.Name) workSpace.LastProductName = null;

            _storageService.SaveAppConfig("删除产品");

            // 广播产品变更，让状态栏产品列表/资源管理器等同步刷新
            _eventAggregator.GetEvent<ProductEvent>().Publish();
            _eventAggregator.GetEvent<RefreshExplorerEvent>().Publish("删除产品");
        }

        _allProducts.RemoveAll(p => p.Name == target.Name
            && string.Equals(p.WorkspaceName ?? "", wsName ?? "", StringComparison.Ordinal));

        FilterProducts();

        if (SelectedProduct?.Name == target.Name
            && string.Equals(SelectedProduct.WorkspaceName ?? "", wsName ?? "", StringComparison.Ordinal))
            SelectedProduct = null;
    }

    private void OnCreateProduct()
    {
        if (string.IsNullOrWhiteSpace(NewProductName))
        {
            ValidationMessage = "产品名称不能为空";
            return;
        }

        // 关键修复：版本号必须填写。
        // 旧实现允许空版本号，Path.Combine(..., "") 会把"版本目录"解析成产品目录本身，
        // 配置里留下一个 VersionNumber="" 的幽灵版本，后续激活/切换全乱。
        if (string.IsNullOrWhiteSpace(NewProductVersion))
        {
            ValidationMessage = "版本号不能为空（如 V1.0）";
            return;
        }

        // 与配置页保持一致：版本号统一大写规范化，避免 "v1.0"/"V1.0" 被当成两个版本
        string normalizedVersion = NewProductVersion.Trim().ToUpperInvariant();

        var currentWorkSpace = _storageService.CurrentWorkspace;
        var createdWorkspace = false;

        // 1. 如果工作空间不存在时的处理
        if (currentWorkSpace == null)
        {
            if (IsAutoCreateWorkspace)
            {
                // 自动创建工作空间
                var newWorkSpace = new WorkspaceModel
                {
                    Name = NewProductName,
                    Description = $"自动创建的工作空间 - {NewProductName}"
                };

                _storageService.ConfigModel.Workspaces.Add(newWorkSpace.Name, newWorkSpace);
                _storageService.ConfigModel.CurrentWorkspaceName = newWorkSpace.Name;

                // 必须先保存一次，以便后续 InitializeProductStructure 能找到路径
                _storageService.SaveAppConfig("自动创建工作空间");
                currentWorkSpace = newWorkSpace;
                createdWorkspace = true;
            }
            else
            {
                MessageBox.Show("当前尚未创建工作空间，请勾选“自动创建”或前往设置中心创建。");
                return;
            }
        }

        // 2. 检查产品和版本冲突 (不区分大小写)
        var existingProduct = currentWorkSpace.ProductModels.Values
            .FirstOrDefault(p => p.ProductName == NewProductName);

        if (existingProduct != null)
        {
            if (existingProduct.ProductVersions.Any(v =>
                    v.VersionNumber.Equals(normalizedVersion, StringComparison.OrdinalIgnoreCase)))
            {
                ValidationMessage = $"产品「{NewProductName}」的版本 {normalizedVersion} 已存在。";
                return;
            }
        }

        ValidationMessage = "";

        // 3. 执行物理目录初始化
        try { _storageService.InitializeProductStructure(currentWorkSpace.Name, NewProductName, normalizedVersion); }
        catch (Exception ex) { MessageBox.Show($"创建失败: {ex.Message}"); return; }

        // 4. 更新模型
        if (existingProduct == null)
        {
            existingProduct = new ProductModel { ProductName = NewProductName};
            currentWorkSpace.ProductModels.Add(NewProductName, existingProduct);
        }

        var newVersion = new VersionModel
        {
            VersionNumber = normalizedVersion,
            CreatedDate = DateTime.Now
        };
        existingProduct.ProductVersions.Add(newVersion);
        existingProduct.ActiveVersionModel = newVersion;
        currentWorkSpace.LastProductName = NewProductName;

        _storageService.SaveAppConfig("创建新项目");

        // 新建工作区时自动初始化 Git 仓库（工作区根目录），由 GitModule 订阅处理
        if (createdWorkspace)
        {
            var workspaceRoot = Path.Combine(_storageService.WorkspacesRoot, currentWorkSpace.Name);
            _eventAggregator.GetEvent<WorkspaceGitInitRequestedEvent>().Publish(workspaceRoot);
        }

        // 5. 跳转
        var newRecentItem = new RecentProductModel
        {
            Name = NewProductName,
            Path = _storageService.GetVersionRoot(currentWorkSpace.Name,NewProductName, normalizedVersion),
            LastOpened = DateTime.Now,
            Version = normalizedVersion
        };

        IsNewProductFlyoutOpen = false;
        ProductSelected?.Invoke(newRecentItem);
    }

    #endregion
}