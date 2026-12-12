using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared.Behaviors;
using Shared.Converters;
using Shared.Extensions;
using Shared.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Tools.Services;


namespace ExplorerModule.ViewModels;

public record PropertyEntry(string Key, string Value, string Category);

public class ExplorerPanelViewModel : BindableBase, INavigationAware
{
    // ── 树形数据源
    public ObservableCollection<ExplorerItemModel> ProjectTree { get; } = new();

    private ObservableCollection<VersionModel> _productVersions;
    public ObservableCollection<VersionModel> ProductVersions
    {
        get => _productVersions;
        set => SetProperty(ref _productVersions, value);
    }

    private bool _isAllExpanded;
    public bool IsAllExpanded
    {
        get => _isAllExpanded;
        set => SetProperty(ref _isAllExpanded, value);
    }

    private ExplorerItemModel _selectedItem;
    public ExplorerItemModel SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetProperty(ref _selectedItem, value))
                UpdatePropertyEntries(value);
        }
    }

    // 回退为 object,保持与 XAML Behavior 声明类型一致
    private ObservableCollection<object> _selectedNodes = new();
    public ObservableCollection<object> SelectedNodes
    {
        get => _selectedNodes;
        set => SetProperty(ref _selectedNodes, value);
    }

    private bool _isPropertyPanelVisible;
    public bool IsPropertyPanelVisible
    {
        get => _isPropertyPanelVisible;
        set => SetProperty(ref _isPropertyPanelVisible, value);
    }

    public ObservableCollection<PropertyEntry> PropertyEntries { get; } = new();

    // ── Commands 
    public DelegateCommand<object> ShowPropertiesCommand { get; }
    public DelegateCommand ClosePropertiesCommand { get; }
    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand<object> SaveCommand { get; }
    public DelegateCommand<object> OpenCommand { get; }
    public DelegateCommand<object> RenameCommand { get; }
    public DelegateCommand<object> DeleteCommand { get; }
    public DelegateCommand<object> ExportCommand { get; }
    public DelegateCommand<object> ShowInExplorerCommand { get; }
    public DelegateCommand ToggleExpandCollapseCommand { get; }
    public DelegateCommand<object> NewApiCommand { get; }
    public DelegateCommand<object> NewFolderCommand { get; }
    public DelegateCommand<ItemMoveParams> MoveItemCommand { get; }
    public DelegateCommand<FileDropParams> DropFilesCommand { get; }

    /// <summary>显式导入入口(2026-11-10):选择文件后按扩展名路由到对应目录(Excel → TestCases).</summary>
    public DelegateCommand ImportFilesCommand { get; }

    // ── Services 
    private readonly IStudioInterface _appContext;
    private readonly IDialogService _dialogService;
    private readonly IDialogServiceEx _dialog;
    private readonly IStorageService _storageService;
    private readonly IEventAggregator _ea;
    private readonly IRegionManager _regionManager;
    private readonly IDocumentService _documentService;

    #region ctor

    public ExplorerPanelViewModel(
        IEventAggregator eventAggregator,
        IRegionManager regionManager,
        IDialogServiceEx dialogServiceEx,
        IDialogService dialogService,
        IDocumentService documentService,
        IStudioInterface studioInterface,
        IStorageService storageService)
    {
        _ea = eventAggregator;
        _appContext = studioInterface;
        _dialogService = dialogService;
        _dialog = dialogServiceEx;
        _documentService = documentService;
        _storageService = storageService;
        _regionManager = regionManager;

        MoveItemCommand = new DelegateCommand<ItemMoveParams>(OnMoveItem);
        NewFolderCommand = new DelegateCommand<object>(OnNewFolder);
        RefreshCommand = new DelegateCommand(async () => await OnRefresh());
        NewApiCommand = new DelegateCommand<object>(OnNewApi);
        ClosePropertiesCommand = new DelegateCommand(() => IsPropertyPanelVisible = false);

        DropFilesCommand = new DelegateCommand<FileDropParams>(p =>
        {
            if (p != null) ImportFiles(p.Files, p.Target);
        });

        // 2026-11-10:Excel 用例导入原来只能靠拖拽(用户反馈"找不到入口")——这里给一个显式按钮入口,
        // 与拖拽走完全相同的 ImportFiles(按扩展名路由到 TestCases 目录).
        ImportFilesCommand = new DelegateCommand(() =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "导入文件（Excel 用例 / 需求文档 / 设计文档等）",
                Filter = "支持的文件|*.xlsx;*.xls;*.docx;*.doc;*.md;*.txt;*.pdf;*.json|所有文件|*.*",
                Multiselect = true,
            };

            if (dialog.ShowDialog() == true && dialog.FileNames.Length > 0)
            {
                ImportFiles(dialog.FileNames, SelectedItem);
            }
        });

        SaveCommand = new DelegateCommand<object>(
            p => { if (p is ExplorerItemModel item) OnSave(item); });

        OpenCommand = new DelegateCommand<object>(
            p => { if (p is ExplorerItemModel item) OnOpen(item); });

        RenameCommand = new DelegateCommand<object>(
            p => { if (p is ExplorerItemModel item) OnRename(item); });

        // FIX: DeleteCommand 直接传入方法组,不再多包一层 lambda
        DeleteCommand = new DelegateCommand<object>(OnDelete);

        ExportCommand = new DelegateCommand<object>(OnExport);

        ShowPropertiesCommand = new DelegateCommand<object>(p =>
        {
            if (p is ExplorerItemModel item) SelectedItem = item;
            IsPropertyPanelVisible = true;
        });

        ShowInExplorerCommand = new DelegateCommand<object>(
            p => { if (p is ExplorerItemModel item) OnOpenInExplorer(item); });

        ToggleExpandCollapseCommand = new DelegateCommand(() =>
        {
            IsAllExpanded = !IsAllExpanded;
            SetExpandedAll(ProjectTree, IsAllExpanded);
        });


        _ea.GetEvent<RefreshExplorerEvent>().Subscribe(async (reason) => await LoadAllData());

        _ea.GetEvent<NewApiEvent>().Subscribe(OnNewApi);

        _ea.GetEvent<RequestOpenFileEvent>().Subscribe(requestedPath =>
        {
            Application.Current.Dispatcher.InvokeAsync(() => OpenFileNodeWhenReadyAsync(requestedPath));
        });

        _ea.GetEvent<MessageEvent>().Subscribe(async msg =>
        {
            if (msg == "ProjectSelected")
            {
                // 这里的 await 会配合 Task.Run 让 UI 线程立即释放
                await LoadAllData(msg);
            }
        }, ThreadOption.PublisherThread); // 保持在发布线程或切到后台

        LoadAllData();
    }

    #endregion

    #region new

    private FileSystemWatcher _fileWatcher;

    private readonly HashSet<string> _recentProcessedPaths = new();

    private void SetupWatcher(string rootPath)
    {
        if (string.IsNullOrEmpty(rootPath) || !Directory.Exists(rootPath))
        {
            // 目标目录还不存在(新建产品/版本,切换中的瞬态):先停掉旧监听,避免盯着过期路径
            StopWatcher();
            return;
        }

        StopWatcher();

        try
        {
            // 2026-11-10(切换产品 NRE 修复):
            // 旧实现是 `_fileWatcher = new FileSystemWatcher(...) { ... }; _fileWatcher.Created += ...`
            // new 抛异常(权限/路径非法)时 _fileWatcher 仍为 null,紧接着的 += 直接 NRE.
            // 现在先建到局部变量,挂完事件再赋值——任何一步失败都不会留下半初始化状态.
            var watcher = new FileSystemWatcher(rootPath)
            {
                IncludeSubdirectories = true,
                EnableRaisingEvents = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
            };

            watcher.Created += (s, e) =>
            {
                if (Directory.Exists(e.FullPath)) return;

                string path = e.FullPath;

                // --- 核心去重逻辑 ---
                lock (_recentProcessedPaths)
                {
                    if (_recentProcessedPaths.Contains(path))
                    {
                        return;
                    }
                    _recentProcessedPaths.Add(path);
                }

                Task.Delay(200).ContinueWith(_ =>
                {
                    lock (_recentProcessedPaths) { _recentProcessedPaths.Remove(path); }
                });

                Application.Current.Dispatcher.Invoke(() =>
                {
                    _ea.GetEvent<FileCountChangedEvent>().Publish(1);
                    LogService.Instance.AddLog("ExplorerPanelView", $"新增文件 【{e.Name}】", "info");
                });
            };

            _fileWatcher = watcher;
        }
        catch (Exception ex)
        {
            _fileWatcher = null;
            LogService.Instance.AddLog("Explorer", $"文件监听启动失败（{rootPath}）：{ex.Message}", "warning");
        }
    }

    private void StopWatcher()
    {
        if (_fileWatcher != null)
        {
            _fileWatcher.EnableRaisingEvents = false;
            _fileWatcher.Dispose();
            _fileWatcher = null;
        }
    }

    #endregion

    #region Loading

    private HashSet<string> _tempExpandedStates;
    // ★ 展开状态是否"可信":当前上下文有快照就为 true(空集=用户全折叠,也是有效状态)
    private bool _tempExpansionStateValid;
    // 当前 ProjectTree 属于哪个上下文(工作空间|产品|版本);null = 当前没有树
    private string _currentTreeContext;
    private bool _isRebuildingTree;
    private DispatcherTimer _expansionSaveTimer;

    private string GetIconForTestType(TestType type) => type switch
    {
        TestType.Functional => "\uea71",
        TestType.Performance => "\ueba0",
        TestType.Stability => "\uea61",
        TestType.Safety => "\uea83",
        TestType.API => "\uea79",
        TestType.Scenario => "\ueb21",
        TestType.Smoke => "\uead2",
        _ => "\uea7f"
    };

    private string GetColorForTestType(TestType type) => type switch
    {
        TestType.Functional => "#3280FC",
        TestType.Performance => "#BB6AFB",
        TestType.Stability => "#28A745",
        TestType.Safety => "#F43F5E",
        TestType.API => "#00D2D2",
        TestType.Scenario => "#6366F1",
        TestType.Smoke => "#FF9D00",
        _ => "#94A3B8"
    };

    private DateTime GetItemSortTime(ExplorerItemModel node)
    {
        if (node.DataObject != null)
        {
            return node.DataObject switch
            {
                TestPlan p => p.LastModifiedDate,
                TestCase c => c.LastModifiedDate,
                TestReport r => r.LastModifiedDate,
                TestBug b => b.LastModifiedDate,
                ApiRequestModel a => a.LastModifiedDate,
                ScenarioModel s => s.LastModifiedDate,
                TestScript t => t.LastModifiedDate,
                FlowModel f => f.LastModifiedDate,
                MindMap m => m.LastModifiedDate,
                _ => DateTime.MinValue
            };
        }

        if (!string.IsNullOrEmpty(node.FilePath) &&
            (File.Exists(node.FilePath) || Directory.Exists(node.FilePath)))
            return Directory.GetLastWriteTime(node.FilePath);

        return DateTime.MinValue;
    }

    //  虚拟节点使用专用前缀"virtual|",避免与物理路径冲突
    private string GetNodeUniqueKey(ExplorerItemModel node)
    {
        if (node.IsVirtual)
            return $"virtual|{node.StepNumber}|{node.Name}";
        if (!string.IsNullOrEmpty(node.FilePath))
            return node.FilePath;
        return $"{node.StepNumber}|{node.Name}";
    }

    private void SetExpandedAll(IEnumerable<ExplorerItemModel> nodes, bool expanded)
    {
        foreach (var node in nodes)
        {
            node.IsExpanded = expanded;
            if (node.Children?.Count > 0)
                SetExpandedAll(node.Children, expanded);
        }
    }

    /// <summary>
    /// 从持久化状态中还原单个节点的展开标记.
    /// defaultExpanded:首次启动(无历史状态)时使用的默认值.
    /// </summary>
    private void RestoreNodeExpansion(ExplorerItemModel node, bool defaultExpanded = false)
    {
        // ★ 修复"双击图纸把已折叠项目全部展开":
        //   只有"从来没快照过"(首次启动)才用 defaultExpanded;否则一律按快照,
        //   否则 defaultExpanded:true 会在每次刷新时把用户折叠的节点顶回去.
        if (_tempExpandedStates == null || !_tempExpansionStateValid)
        {
            node.IsExpanded = defaultExpanded;
            return;
        }
        node.IsExpanded = _tempExpandedStates.Contains(GetNodeUniqueKey(node));
    }

    private ExplorerItemModel BuildCategoryFolder(ProductModel product, FolderCategory cat)
    {
        if (product == null || product.ActiveVersionModel == null)
            return null;

        string path = _storageService.GetFolder(
            product.ProductName, product.ActiveVersionModel.VersionNumber, cat);

        var categoryRoot = new ExplorerItemModel
        {
            Name = GetCnCategoryName(cat),
            ItemType = ExplorerItemType.Folder,
            Icon = cat == FolderCategory.Bugs ? "\ueaaf" : "\uea83",
            IconColor = cat == FolderCategory.Bugs ? "#F43F5E" : "#D19A66",
            StepNumber = (int)cat,
            FilePath = path
        };
        RestoreNodeExpansion(categoryRoot, defaultExpanded: false);

        if (cat == FolderCategory.Bugs)
        {
            var currentFileNames = new HashSet<string>();
            var currentBugsNodes = new List<ExplorerItemModel>();
            var attachmentNodes = new List<ExplorerItemModel>();

            if (Directory.Exists(path))
            {
                foreach (var file in Directory.GetFiles(path, "*.*"))
                {
                    var node = CreateFileNode(file, cat);
                    if (node != null)
                    {
                        if (node.Origin == DocOrigin.Generate && node.DataObject is TestBug)
                        {
                            node.Icon = "\ueaaf";
                            currentBugsNodes.Add(node);
                            currentFileNames.Add(Path.GetFileName(file));
                        }
                        else
                        {
                            attachmentNodes.Add(node);
                        }
                    }
                }
            }

            if (currentBugsNodes.Any() || attachmentNodes.Any())
            {
                var currentFolder = new ExplorerItemModel
                {
                    Name = "新增 Bug",
                    ItemType = ExplorerItemType.Folder,
                    Icon = "\uea60",
                    IconColor = "#e41286",
                    IsVirtual = true
                };
                RestoreNodeExpansion(currentFolder, defaultExpanded: true);
                currentBugsNodes.OrderByDescending(GetItemSortTime).ToList().ForEach(currentFolder.Children.Add);
                attachmentNodes.OrderByDescending(GetItemSortTime).ToList().ForEach(currentFolder.Children.Add);
                categoryRoot.Children.Add(currentFolder);
            }

            var allProductBugs = _storageService.GetAllBugsByProduct(product.ProductName);

            // 当前版本的 Bug 已经挂在"新增 Bug"下,这里排除,否则同一个 Bug 会同时出现在两个分组里
            var reslovedBugs = allProductBugs.Where(b =>
                b.Status == BugStatus.Resolved &&
                !currentFileNames.Contains($"{b.Id}.json")).ToList();
            if (reslovedBugs.Any())
            {
                var reslovedFolder = new ExplorerItemModel
                {
                    Name = "已解决 Bug",
                    ItemType = ExplorerItemType.Folder,
                    Icon = "\ueab2",
                    IconColor = "#09eb54",
                    IsVirtual = true
                };
                RestoreNodeExpansion(reslovedFolder, defaultExpanded: true);

                foreach (var bug in reslovedBugs)
                {
                    string originalPath = Path.Combine(
                        _storageService.GetFolder(product.ProductName, bug.DiscoveredInVersion, FolderCategory.Bugs),
                        $"{bug.Id}.json");

                    reslovedFolder.Children.Add(new ExplorerItemModel
                    {
                        Name = bug.Name,
                        FilePath = originalPath,
                        ItemType = ExplorerItemType.File,
                        Icon = "\ueaaf",
                        IconColor = "#F59E0B",
                        StepNumber = (int)FolderCategory.Bugs,
                        DataObject = bug,
                        Origin = DocOrigin.Generate
                    });
                }
                categoryRoot.Children.Add(reslovedFolder);
            }

            var legacyBugs = allProductBugs.Where(b =>
                b.Status == BugStatus.Active &&
                b.DiscoveredInVersion != product.ActiveVersionModel.VersionNumber &&
                !currentFileNames.Contains($"{b.Id}.json")
            ).ToList();

            if (legacyBugs.Any())
            {
                var legacyFolder = new ExplorerItemModel
                {
                    Name = "遗留 Bug",
                    ItemType = ExplorerItemType.Folder,
                    Icon = "\ueb67",
                    IconColor = "#fbd26a",
                    IsVirtual = true
                };
                RestoreNodeExpansion(legacyFolder, defaultExpanded: true);

                foreach (var bug in legacyBugs)
                {
                    string originalPath = Path.Combine(
                        _storageService.GetFolder(product.ProductName, bug.DiscoveredInVersion, FolderCategory.Bugs),
                        $"{bug.Id}.json");

                    legacyFolder.Children.Add(new ExplorerItemModel
                    {
                        Name = bug.Name,
                        FilePath = originalPath,
                        ItemType = ExplorerItemType.File,
                        Icon = "\ueaaf",
                        IconColor = "#F59E0B",
                        StepNumber = (int)FolderCategory.Bugs,
                        DataObject = bug,
                        Origin = DocOrigin.Generate
                    });
                }
                categoryRoot.Children.Add(legacyFolder);
            }
        }
        else
        {
            foreach (var dir in Directory.GetDirectories(path).OrderByDescending(d => Directory.GetLastWriteTime(d)))
            {
                var dirNode = new ExplorerItemModel { Name = Path.GetFileName(dir), ItemType = ExplorerItemType.Folder, FilePath = dir, StepNumber = (int)cat, Icon = "\uEA83" };
                RestoreNodeExpansion(dirNode, false);
                ScanDirectoryRecursive(dirNode, dir);
                categoryRoot.Children.Add(dirNode);
            }

            var files = Directory.GetFiles(path, "*.*", SearchOption.TopDirectoryOnly);
            var systemNodes = new List<ExplorerItemModel>();
            var importedNodes = new List<ExplorerItemModel>();

            foreach (var file in files)
            {
                var node = CreateFileNode(file, cat);
                if (node == null) continue;
                if (node.Origin == DocOrigin.Generate) systemNodes.Add(node);
                else importedNodes.Add(node);
            }

            foreach (var group in GroupByTestType(systemNodes)) categoryRoot.Children.Add(group);
            importedNodes.OrderByDescending(GetItemSortTime).ToList().ForEach(categoryRoot.Children.Add);
        }

        // 保留原来"永远挂载"的语义(原代码里这行判断是被注释掉的)
        return categoryRoot;
    }

    // 保留旧签名做薄包装,防止其他地方还在调用 AddCategoryFolder(parent, product, cat)
    private void AddCategoryFolder(ExplorerItemModel parent, ProductModel product, FolderCategory cat)
    {
        var node = BuildCategoryFolder(product, cat);
        if (node != null)
            parent.Children.Add(node);
    }


    private List<ExplorerItemModel> BuildCategoriesParallel(
    ProductModel product, FolderCategory[] cats, int maxDegreeOfParallelism = 4)
    {
        var results = new ExplorerItemModel[cats.Length];

        Parallel.For(0, cats.Length,
            new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism },
            i =>
            {
                try
                {
                    results[i] = BuildCategoryFolder(product, cats[i]);
                }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("Explorer", $"分类 {cats[i]} 加载出错: {ex.Message}", "error");
                    results[i] = null;
                }
            });

        return results.Where(r => r != null).ToList();
    }


    private List<ExplorerItemModel> GroupByTestType(List<ExplorerItemModel> nodes)
    {
        if (nodes.Count == 0) return new List<ExplorerItemModel>();

        return nodes
            .GroupBy(n => n.DataObject switch
            {
                TestPlan p => p.Type,
                TestCase c => c.Type,
                TestReport r => r.Type,
                TestBug b => b.Type,
                ApiRequestModel a => a.Type,
                _ => TestType.Functional
            })
            .OrderBy(g => g.Key)
            .Select(group =>
            {
                // 将枚举转换为中文显示
                string chineseTypeName = group.Key switch
                {
                    TestType.Functional => "功能测试",
                    TestType.Performance => "性能测试",
                    TestType.Stability => "稳定性测试",
                    TestType.Safety => "安全测试",
                    TestType.API => "接口测试",
                    TestType.Scenario => "场景测试",
                    TestType.Smoke => "冒烟测试",
                    _ => "通用类型"
                };


                var folder = new ExplorerItemModel
                {
                    Name = chineseTypeName,
                    ItemType = ExplorerItemType.Folder,
                    Icon = GetIconForTestType(group.Key),
                    IconColor = GetColorForTestType(group.Key),
                    StepNumber = group.First().StepNumber,
                    FilePath = null,   // 虚拟节点无物理路径
                    IsVirtual = true,
                    GroupType = group.Key
                };
                // FIX: defaultExpanded=true 保证首次启动时虚拟分组默认展开
                RestoreNodeExpansion(folder, defaultExpanded: true);

                foreach (var item in group.OrderByDescending(GetItemSortTime))
                    folder.Children.Add(item);

                return folder;
            })
            .ToList();
    }

    // 统一使用 GetNodeUniqueKey,解决虚拟节点键不一致问题.
    // ★ 只记录文件夹:文件节点没有展开语义;旧实现把每个文件路径都写进配置,
    //   既膨胀配置文件,也让"空集合 = 用户全部折叠"这个约定永远不成立.
    private HashSet<string> GetExpansionState(IEnumerable<ExplorerItemModel> nodes)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes ?? Enumerable.Empty<ExplorerItemModel>())
        {
            if (node.IsExpanded && node.ItemType != ExplorerItemType.File)
                set.Add(GetNodeUniqueKey(node));
            foreach (var key in GetExpansionState(node.Children))
                set.Add(key);
        }
        return set;
    }

    // ── 展开状态持久化 ─────────────────────────────────────────
    // 每个"工作空间|产品|版本"独立保存:切换版本再切回来不会丢;
    // 没有记录 = 首次进入该上下文 → 用各节点自己的默认展开值.

    private static string BuildTreeContextKey(string workspaceName, string productName, string versionNumber)
        => $"{workspaceName ?? ""}|{productName ?? ""}|{versionNumber ?? ""}";

    private Dictionary<string, HashSet<string>> GetExpandedStates()
    {
        var states = _storageService.TreeModel.ExpandedFolderStates;
        if (states == null)
        {
            states = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            _storageService.TreeModel.ExpandedFolderStates = states;
        }
        return states;
    }

    /// <summary>把当前 ProjectTree 的展开状态记到它所属的上下文(只写内存,不落盘).</summary>
    private void CaptureExpansionState()
    {
        if (_currentTreeContext == null) return;
        GetExpandedStates()[_currentTreeContext] = GetExpansionState(ProjectTree);
    }

    /// <summary>立即落盘(退出,切走视图,以及延迟保存的收尾).</summary>
    public void SaveExpansionStateNow()
    {
        if (_currentTreeContext == null) return;

        var states = GetExpandedStates();
        var current = GetExpansionState(ProjectTree);
        // 状态没变就不写文件:加载时控件容器生成也会触发一次 Expanded 事件
        if (states.TryGetValue(_currentTreeContext, out var existing) && existing.SetEquals(current))
            return;

        states[_currentTreeContext] = current;
        _storageService.SaveTreeConfig();
    }

    /// <summary>
    /// 延迟落盘:展开/折叠会连续触发很多次(还有"全部展开"),
    /// 合并成一次写文件,避免每点一下都做 IO.
    /// </summary>
    public void ScheduleExpansionSave()
    {
        if (_isRebuildingTree || _currentTreeContext == null) return;

        if (_expansionSaveTimer == null)
        {
            _expansionSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _expansionSaveTimer.Tick += (_, _) =>
            {
                _expansionSaveTimer.Stop();
                SaveExpansionStateNow();
            };
        }
        _expansionSaveTimer.Stop();
        _expansionSaveTimer.Start();
    }

    public async Task LoadAllData(string reason = null)
    {
        // 在最外层开启计时
        var sw = Stopwatch.StartNew();
        await Task.Run(async () =>
        {
            try
            {
                if (_appContext.CurrentProductModel?.ActiveVersionModel == null)
                {
                    await Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        // 停用产品前先保住旧树的展开状态,否则下次切回来就是默认值
                        CaptureExpansionState();
                        _currentTreeContext = null;
                        ProjectTree.Clear();
                    });
                    return;
                }

                ProductModel productModel;

                if (_appContext.CurrentProductModel == null)
                {
                    var productName = _storageService.CurrentWorkspace?.LastProductName;
                    productModel = _storageService.CurrentWorkspace?.ProductModels.Values
                        .FirstOrDefault(pm => pm.ProductName == productName);

                    if (productModel != null)
                    {
                        productModel.ActiveVersionModel = productModel.ProductVersions
                            .FirstOrDefault(v => v.VersionNumber == productModel.LastActiveVersion);
                    }

                    _appContext.SetActiveProduct(productModel, productModel?.ActiveVersionModel);
                }
                else
                {
                    productModel = _appContext.CurrentProductModel;
                }

                if (productModel?.ProductVersions == null) return;
                if (productModel.ActiveVersionModel == null) return;

                // 2026-11-10(状态栏切换产品 NRE):切产品瞬间 CurrentWorkspace 可能还没就绪,
                // 这里直接 .Name 会 NRE;且工作区/版本目录可能尚未生成(新建产品时).
                var workspace = _storageService.CurrentWorkspace;
                if (workspace == null) return;

                string projectPath = _storageService.GetVersionRoot(
                    workspace.Name,
                    productModel.ProductName,
                    productModel.ActiveVersionModel.VersionNumber);

                if (!string.IsNullOrWhiteSpace(projectPath) && Directory.Exists(projectPath))
                    SetupWatcher(projectPath);
                else
                    StopWatcher();   // 目录还不存在:先停掉旧 watcher,避免监听过期路径

                // 1. 旧树属于上一个上下文:先把它记下来(必须在 UI 线程读 UI 绑定的树)
                await Application.Current.Dispatcher.InvokeAsync(CaptureExpansionState);

                // 2. 新上下文:有快照按快照还原(空集 = 用户全部折叠,也有效);
                //    没有快照 = 首次进入,各节点用自己的默认展开值.
                //    ★ 旧实现只在"废弃的 LoadAllData111"里把状态标记为可信,
                //      实际加载路径的 _tempExpansionStateValid 永远是 false ⇒
                //      每次刷新/重启都退回默认展开,用户折叠的节点被顶回去.
                string contextKey = BuildTreeContextKey(
                    _storageService.CurrentWorkspace?.Name,
                    productModel.ProductName,
                    productModel.ActiveVersionModel.VersionNumber);
                if (GetExpandedStates().TryGetValue(contextKey, out var savedExpanded))
                {
                    _tempExpandedStates = new HashSet<string>(savedExpanded, StringComparer.OrdinalIgnoreCase);
                    _tempExpansionStateValid = true;
                }
                else
                {
                    _tempExpandedStates = null;
                    _tempExpansionStateValid = false;
                }
                _currentTreeContext = contextKey;

                // 2. 全部构建工作留在后台线程(这部分不碰 ProjectTree,安全)
                var templateRoot = new ExplorerItemModel
                {
                    Name = "全局测试模板",
                    ItemType = ExplorerItemType.Folder,
                    Icon = "\uea83",
                    IconColor = "#D19A66"
                };
                RestoreNodeExpansion(templateRoot, defaultExpanded: false);

                var templateCats = new[]
                {
                FolderCategory.TestCaseTemplates, FolderCategory.PromptTemplates,
                FolderCategory.WordTemplates, FolderCategory.SkillTemplates
            };
                BuildCategoriesParallel(productModel, templateCats).ForEach(templateRoot.Children.Add);

                var versionRoot = new ExplorerItemModel
                {
                    Name = $"{productModel.ProductName}_{productModel.ActiveVersionModel.VersionNumber}",
                    ItemType = ExplorerItemType.Folder,

                    Icon = "\uea83",
                    IconColor = "#FFCC00", // 定版后图标显示为绿色锁定状态
                    IsFixed = productModel.ActiveVersionModel.IsFixed, // 核心:赋值定版状态
                };
                RestoreNodeExpansion(versionRoot, defaultExpanded: true);

                var versionCats = new[]
                {
                FolderCategory.PRDocuments, FolderCategory.DSDocuments,
                FolderCategory.TestPlans, FolderCategory.TestCases,
                FolderCategory.Scenarios, FolderCategory.TestScripts, 
                FolderCategory.MindMaps,FolderCategory.ElectricalDesign,
                FolderCategory.RunnedTestCases, FolderCategory.Logs,
                FolderCategory.Bugs, FolderCategory.TestReports, FolderCategory.FlowGraph,
                // ★ 2026-12-08：QA 周期工作区（过程与门禁）。产物本体仍在上面那几个分类里，
                //   这里只有 cycles/*/check.md 与工具/模板，所以放在末尾。
                FolderCategory.QaWorkspace,
                // ★★★ 2026-11-17:**Temp(临时文件)必须进资源树**.
                //   事故:Agent 把提取结果写到 Temp 再 OpenResource 打开,工具回"成功",
                //   资源树里却没有这个分类 ⇒ Explorer 找不到节点 ⇒ 日志刷"打开文件失败:资源树中找不到该文件",
                //   界面上什么都没有.分类枚举里一直有 Temp(=24),只是这棵树没列它.
                FolderCategory.Temp
            };
                BuildCategoriesParallel(productModel, versionCats).ForEach(versionRoot.Children.Add);

                var apiRoot = new ExplorerItemModel
                {
                    Name = "API接口",
                    ItemType = ExplorerItemType.Folder,
                    Icon = "\uea79",
                    IconColor = "#3B82F6",
                    StepNumber = 7
                };
                RestoreNodeExpansion(apiRoot, defaultExpanded: true);

                var apiCats = new[] { FolderCategory.Http, FolderCategory.Mqtt, FolderCategory.Websocket };
                BuildCategoriesParallel(productModel, apiCats).ForEach(apiRoot.Children.Add);

                versionRoot.Children.Add(apiRoot);

                // ★ 2026-12-02：任务（执行账）**不是产品/版本资源** —— 落盘在数据根
                //   `logs/tasks`，跨产品、跨版本都存在，所以它是第三棵根，**不进 versionCats**。
                //   进了 versionCats 就会为每个版本建一个空 `Tasks` 目录（GetFolder 按枚举名建），
                //   而任务文件根本不在那里 ⇒ 用户看到永远空的目录。
                var tasksRoot = BuildTasksRoot();

                // 3. 只有"挂到 ProjectTree"这一步(以及所有 ObservableCollection 写操作)回到 UI 线程
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    // 重建期间树在换内容,此时触发的 Expanded/Collapsed 不是用户操作,不落盘
                    _isRebuildingTree = true;
                    try
                    {
                        ProjectTree.Clear();
                        ProjectTree.Add(templateRoot);
                        ProjectTree.Add(versionRoot);
                        if (tasksRoot != null) ProjectTree.Add(tasksRoot);
                    }
                    finally
                    {
                        _isRebuildingTree = false;
                    }

                    // 停止计时
                    sw.Stop();
                    if (!string.IsNullOrEmpty(reason))
                    {

                        LogService.Instance.AddLog("ExplorerPanel",
                            $"{reason} {productModel.ProductName}{productModel.ActiveVersionModel.VersionNumber} " +
                            $"加载成功，耗时: {sw.ElapsedMilliseconds}ms", "alert");
                    }
                });
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("Explorer", $"加载出错: {ex.Message}", "error");
            }
        });
    }

    /// <summary>
    /// 「执行任务」根节点：**只读列示** <see cref="TaskStateStore.Root"/> 下的任务账。
    ///
    /// <para>★ 2026-12-02（审计 C3 的基础设施那一半）：任务账此前只活在文件里 ——
    /// <c>TaskList</c> 工具能查，界面上完全看不到。用户问"刚才那个任务跑完没 / 卡在哪一步"
    /// 只能去问模型，而资源树是"东西在哪"的唯一入口。</para>
    ///
    /// <para><b>刻意只做三件事</b>：列出来、按更新时间倒序、双击按纯文本打开 JSON。
    /// 不改落盘位置（任务是运行时状态，不属于某个产品版本）；不接性能巡检/用例执行的
    /// 状态机（那属于改业务）；不提供重命名/删除（账是证据，误删就是丢证据）。</para>
    ///
    /// <para>没有任务时返回 null（不占位）：常驻一个空节点只会让人以为"功能坏了"。</para>
    /// </summary>
    private ExplorerItemModel? BuildTasksRoot()
    {
        try
        {
            var tasks = TaskStateStore.ListRecent(50);
            if (tasks.Count == 0) return null;

            var root = new ExplorerItemModel
            {
                Name = "执行任务",
                ItemType = ExplorerItemType.Folder,
                Icon = "\uea83",
                IconColor = "#8B5CF6",
            };
            RestoreNodeExpansion(root, defaultExpanded: false);

            foreach (var task in tasks)
            {
                var (icon, color) = TaskStatusBadge(task.Status);
                root.Children.Add(new ExplorerItemModel
                {
                    Name = DescribeTask(task),
                    FilePath = TaskStateStore.PathFor(task.Id),
                    ItemType = ExplorerItemType.File,
                    Icon = icon,
                    IconColor = color,
                    StepNumber = (int)FolderCategory.Tasks,
                    // 只读：账不是"生成物"，别让它走进可编辑/可重命名的路径
                    Origin = DocOrigin.Import,
                });
            }

            return root;
        }
        catch (Exception ex)
        {
            // 列示失败不能把整棵树带下去（资源树加载是主流程）
            LogService.Instance.AddLog("Explorer", $"任务账列示失败: {ex.Message}", "warning");
            return null;
        }
    }

    /// <summary>任务节点标题：<c>标题（已完成步数/总步数 · 状态）</c>。</summary>
    private static string DescribeTask(TaskRecord task)
    {
        int total = task.Steps?.Count ?? 0;
        int done = task.Steps?.Count(s => s.Status is TaskStepStatus.Succeeded or TaskStepStatus.Skipped) ?? 0;
        string progress = total > 0 ? $"{done}/{total} · " : "";
        return $"{task.Title}（{progress}{TaskStatusText(task.Status)}）";
    }

    private static string TaskStatusText(TaskRunStatus status) => status switch
    {
        TaskRunStatus.Pending => "待开始",
        TaskRunStatus.Running => "运行中",
        TaskRunStatus.Succeeded => "已完成",
        TaskRunStatus.Failed => "失败",
        TaskRunStatus.Cancelled => "已取消",
        TaskRunStatus.Interrupted => "已中断（结果未知）",
        _ => status.ToString()
    };

    /// <summary>状态 → 图标/颜色。颜色是主信号（图标只是区分"是文件"）。</summary>
    private static (string Icon, string Color) TaskStatusBadge(TaskRunStatus status) => status switch
    {
        TaskRunStatus.Running => ("\uead2", "#3B82F6"),      // 蓝：正在跑
        TaskRunStatus.Succeeded => ("\ueab2", "#22C55E"),    // 绿：完成
        TaskRunStatus.Failed => ("\uea7f", "#F43F5E"),       // 红：失败
        TaskRunStatus.Interrupted => ("\uea7f", "#F59E0B"),  // 琥珀：结果未知（要核实产物）
        _ => ("\uea7f", "#94A3B8")                            // 灰：待开始/已取消
    };

    private void ScanDirectoryRecursive(ExplorerItemModel parentNode, string physicalPath)
    {
        if (!Directory.Exists(physicalPath)) return;

        foreach (var dir in Directory.GetDirectories(physicalPath))
        {
            int stepId = _storageService.FolderStepMapping
                .GetValueOrDefault(Path.GetFileName(dir), parentNode.StepNumber);

            var folderNode = new ExplorerItemModel
            {
                Name = Path.GetFileName(dir),
                ItemType = ExplorerItemType.Folder,
                Icon = "\uEA83",
                IconColor = "#D19A66",
                StepNumber = stepId,
                FilePath = dir
            };
            RestoreNodeExpansion(folderNode, defaultExpanded: false);
            parentNode.Children.Add(folderNode);
            ScanDirectoryRecursive(folderNode, dir);
        }

        foreach (var file in Directory.GetFiles(physicalPath))
        {
            var node = CreateFileNode(file, (FolderCategory)parentNode.StepNumber);
            if (node != null) parentNode.Children.Add(node);
        }
    }

    private ExplorerItemModel? CreateFileNode(string filePath, FolderCategory category)
    {
        string ext = Path.GetExtension(filePath).ToLower();
        string displayName = Path.GetFileName(filePath);
        object? dataObject = null;
        DocOrigin origin = DocOrigin.Import;

        if (ext is ".feature" or ".txt")
        {
            if (category == FolderCategory.Scenarios)
            {
                // 单个文件被占用/编码异常不应让整棵树扫描失败
                try
                {
                    dataObject = new ScenarioModel
                    {
                        Name = Path.GetFileNameWithoutExtension(filePath),
                        Content = File.ReadAllText(filePath),
                        FilePath = filePath,
                        Origin = DocOrigin.Import
                    };
                }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("ExplorerPanel",
                        $"读取场景文件失败（按普通文本展示）: {filePath} — {ex.Message}", "warning");
                }
            }
        }
        else if (ext == ".json")
        {
            try
            {
                (dataObject, displayName) = ParseJsonByCategory(File.ReadAllText(filePath), filePath, displayName, category);
                origin = DocOrigin.Generate;
            }
            catch (Exception ex)
            {
                origin = DocOrigin.Import;
                LogService.Instance.AddLog("ExplorerPanel",
                    $"解析JSON失败（该文件按原文件名/导入态展示）: {filePath} — {ex.Message}", "error");
            }
        }

        // .py / .js 等脚本文件:保持 Imported + null DataObject,无需额外处理
        var (icon, color) = GetVsCodeStyleIcon(displayName, category);

        if (origin == DocOrigin.Import && ext == ".json")
            color = "#808080";

        return new ExplorerItemModel
        {
            Name = displayName,
            FilePath = filePath,
            ItemType = ExplorerItemType.File,
            Icon = icon,
            IconColor = color,
            StepNumber = (int)category,
            DataObject = dataObject,
            Origin = origin,
            IsSelected = false
        };
    }

    private (object? dataObject, string displayName) ParseJsonByCategory(
        string json, string filePath, string displayName, FolderCategory category)
    {
        switch (category)
        {
            case FolderCategory.PRDocuments:
                var prd = JsonConvert.DeserializeObject<PRDocument>(json);
                if (IsValid(prd?.Id, prd?.Name)) return (prd, prd!.Name);

                var story = JsonConvert.DeserializeObject<ZenDaoStory>(json);
                if (IsValid(story?.Title, story?.Spec)) return (story, story!.Title);
                break;

            case FolderCategory.DSDocuments:
                var ds = JsonConvert.DeserializeObject<DSDocument>(json);
                if (IsValid(ds?.Id, ds?.Name)) return (ds, ds!.Name);
                break;

            case FolderCategory.TestPlans:
                var plan = JsonConvert.DeserializeObject<TestPlan>(json);
                if (IsValid(plan?.Id, plan?.Name)) return (plan, plan!.Name);
                break;

            case FolderCategory.TestCases:
            case FolderCategory.RunnedTestCases:
                var tc = JsonConvert.DeserializeObject<TestCase>(json);
                if (IsValid(tc?.Id, tc?.Name)) return (tc, (tc!.Name ?? displayName) + ".xlsx");
                break;

            case FolderCategory.Bugs:
                var bug = JsonConvert.DeserializeObject<TestBug>(json);
                if (IsValid(bug?.Id, bug?.Name)) return (bug, bug!.Name);
                break;

            case FolderCategory.TestReports:
                try
                {
                    var rpt = JsonConvert.DeserializeObject<TestReport>(json);
                    if (IsValid(rpt?.Id, rpt?.Name)) return (rpt, rpt!.Name);
                }
                catch (JsonSerializationException)
                {
                    // 历史数据里存在把流程图存进 TestReports 的文件
                    // (status 是 TestFlowStatus.NotRun,不是 TestReport 的 DocStatus).
                    // 不把异常抛给调用方,下面按形状再识别一次.
                }

                if (LooksLikeFlowJson(json))
                {
                    var misplacedFlow = TryParseFlowModel(json, filePath);
                    if (misplacedFlow != null) return (misplacedFlow, misplacedFlow.Name);
                }
                break;

            case FolderCategory.Scenarios:
                var sc = JsonConvert.DeserializeObject<ScenarioModel>(json);
                if (IsValid(sc?.Id, sc?.Name))
                {
                    sc!.FilePath = filePath;
                    return (sc, sc.Name);
                }
                break;

            case FolderCategory.Http:
            case FolderCategory.Mqtt:
            case FolderCategory.Websocket:
                var api = JsonConvert.DeserializeObject<ApiRequestModel>(json);
                if (IsValid(api?.Id, api?.Name)) return (api, api!.Name);
                break;

            case FolderCategory.TestPlanTemplates:
                var tpt = JsonConvert.DeserializeObject<TestPlanTemplate>(json);
                if (IsValid(tpt?.Id, tpt?.Name)) return (tpt, tpt!.Name);
                break;

            case FolderCategory.TestCaseTemplates:
                var tct = JsonConvert.DeserializeObject<TestCaseTemplate>(json);
                if (IsValid(tct?.Id, tct?.Name)) return (tct, tct!.Name);
                break;

            case FolderCategory.TestReportTemplates:
                var trt = JsonConvert.DeserializeObject<TestReportTemplate>(json);
                if (IsValid(trt?.Id, trt?.Name)) return (trt, trt!.Name);
                break;

            case FolderCategory.FlowGraph:
                if (!LooksLikeFlowJson(json)) break;

                var flow = TryParseFlowModel(json, filePath);
                if (flow != null) return (flow, flow.Name);
                break;

            case FolderCategory.TestScripts:
                var script = JsonConvert.DeserializeObject<TestScript>(json);
                if (IsValid(script?.Id, script?.Name))
                {
                    script!.FilePath = filePath;
                    return (script, script.Name + script.Extension);
                }
                break;

            case FolderCategory.MindMaps:
                // MindFlow 富格式文档:标题在 mfDoc.title(反序列化成旧 MindMap 模型拿不到)
                if (filePath.EndsWith(".mindflow.json", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var mft = Newtonsoft.Json.Linq.JObject.Parse(json)["mfDoc"]?["title"]?.ToString();
                        if (!string.IsNullOrEmpty(mft)) return (null, mft);
                    }
                    catch { }
                    return (null, displayName);
                }
                var mm = JsonConvert.DeserializeObject<MindMap>(json);
                if (IsValid(mm?.Id, mm?.Title))
                {
                    mm!.FilePath = filePath;
                    return (mm, mm.Title);
                }
                break;

            case FolderCategory.ElectricalDesign:
                // 电气工程文档:标题在 metadata.title(文件名是 {tabId}.elec.json,反序列化拿不到)
                try
                {
                    var elecT = Newtonsoft.Json.Linq.JObject.Parse(json)["metadata"]?["title"]?.ToString();
                    if (!string.IsNullOrEmpty(elecT)) return (null, elecT);
                }
                catch { }
                return (null, displayName);

            case FolderCategory.SkillTemplates:
                // 仅展示技能名称,不挂 DataObject.
                // ★ 2026-10-20:技能目录会被递归扫描,里面混着附属 JSON——
                //   references/audit-rules.json 是规则**数组**,scripts 下还有辅助文件,
                //   旧实现无条件 DeserializeObject<SkillModel>,遇到数组即抛
                //   "Cannot deserialize the current JSON array into SkillModel".
                //   现在按形状宽容读取展示名,取不到就返回 null 走原文件名,
                //   绝不把异常抛给调用方(资源树扫描必须对异构文件宽容).
                var skillName = TryReadSkillDisplayName(json);
                if (!string.IsNullOrWhiteSpace(skillName)) return (null, skillName);
                break;

            default:
                try
                {
                    var raw = JsonConvert.DeserializeObject<dynamic>(json);
                    return (raw, (string?)raw?.Name ?? displayName);
                }
                catch { }
                break;
        }

        return (null, displayName);
    }

    /// <summary>
    /// ★ 2026-10-20:从技能目录下的 JSON 里读"技能展示名"(仅用于资源树显示,不挂 DataObject).
    /// 容忍三种形态:① 常规技能定义对象(Id+Name,Pascal/camel 均可);
    /// ② 技能包清单(如 skill.json:name + description/version/entry,无 Id);
    /// ③ SkillModel 数组(多技能导出包)→ 取首个有效项.
    /// 其他任意 JSON(references 规则表等附属文件)返回 null,由调用方用原文件名展示.
    /// 全程不抛异常——JSON 损坏也按"读不到"处理.
    /// </summary>
    private static string? TryReadSkillDisplayName(string json)
    {
        try
        {
            var token = JToken.Parse(json);
            return token switch
            {
                JArray arr => arr.Select(ReadSkillNameFromToken)
                    .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
                _ => ReadSkillNameFromToken(token)
            };
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadSkillNameFromToken(JToken token)
    {
        if (token is not JObject obj) return null;

        string? Pick(string key) =>
            obj[key]?.Type == JTokenType.String ? obj[key]!.ToString() : null;

        var name = Pick("Name") ?? Pick("name");
        if (string.IsNullOrWhiteSpace(name)) return null;

        // 有名无实(如规则数组元素只有 id/title):要求至少一个技能特征字段,
        // 避免把 references 里的附属 JSON 误当技能定义显示.
        var looksLikeSkill =
            Pick("Id") != null || Pick("id") != null ||
            obj["ImplementationType"] != null || obj["ToolDefinition"] != null ||
            obj["Content"] != null ||
            obj["Entry"] != null || obj["entry"] != null ||
            obj["Description"] != null || obj["description"] != null ||
            obj["Version"] != null || obj["version"] != null;

        return looksLikeSkill ? name : null;
    }

    // 辅助:验证业务模型的基础字段
    private static bool IsValid(string? id, string? name) =>
        !string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name);

    /// <summary>流程图 JSON 的形状判据(节点/连线),不依赖它放在哪个分类目录.</summary>
    private static bool LooksLikeFlowJson(string json) =>
        json.Contains("\"nodes\"", StringComparison.OrdinalIgnoreCase) ||
        json.Contains("\"connections\"", StringComparison.OrdinalIgnoreCase);

    /// <summary>按流程图解析;缺 Id/Name 时用文件名补齐,避免双击后 DataObject 为空.</summary>
    private static FlowModel? TryParseFlowModel(string json, string filePath)
    {
        try
        {
            var settings = new JsonSerializerSettings
            { Formatting = Formatting.Indented, Converters = { new PointJsonConverter() } };
            var flow = JsonConvert.DeserializeObject<FlowModel>(json, settings);
            if (flow == null) return null;

            string stem = Path.GetFileNameWithoutExtension(filePath);
            if (string.IsNullOrWhiteSpace(flow.Id))
                flow.Id = string.IsNullOrWhiteSpace(stem) ? Guid.NewGuid().ToString("N") : stem;
            if (string.IsNullOrWhiteSpace(flow.Name))
                flow.Name = string.IsNullOrWhiteSpace(stem) ? "未命名流程" : stem;
            flow.FilePath = filePath;
            return flow;
        }
        catch
        {
            return null;
        }
    }

    // MindFlow 文档:.mindflow.json(富格式)或 .md(Markdown 大纲)—— 双击走 MindFlow 工作台
    private static bool IsMindFlowFile(string? path) =>
        !string.IsNullOrEmpty(path) &&
        (path.EndsWith(".mindflow.json", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(".md", StringComparison.OrdinalIgnoreCase));

    // 电气工程文件:.elec.json(工作区保存格式)/ .json / .elec —— 双击走电气设计工作台
    private static bool IsElectricalFile(string? path) =>
        !string.IsNullOrEmpty(path) &&
        (path.EndsWith(".elec.json", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(".elec", StringComparison.OrdinalIgnoreCase));

    private void UpdatePropertyEntries(ExplorerItemModel item)
    {
        PropertyEntries.Clear();
        if (item == null) return;

        AddProperty("名称", item.Name);
        AddProperty("类型", item.ItemType.ToString());
        AddProperty("路径", item.FilePath);
        AddProperty("来源", item.OriginTag);

        switch (item.DataObject)
        {
            case TestPlan p:
                AddProperty("类别", p.Type.ToString());
                AddProperty("状态", p.Status.ToString());
                AddProperty("创建", p.ImportOrCreatedDate);
                AddProperty("修改", p.LastModifiedDate.ToString("g"));
                break;
            case TestCase c:
                AddProperty("类别", c.Type.ToString());
                AddProperty("状态", c.IsReview.ToString());
                AddProperty("创建", c.ImportOrCreatedDate);
                AddProperty("修改", c.LastModifiedDate.ToString("g"));
                break;
            case TestReport r:
                AddProperty("类别", r.Type.ToString());
                AddProperty("状态", r.Status.ToString());
                AddProperty("创建", r.ImportOrCreatedDate);
                AddProperty("修改", r.LastModifiedDate.ToString("g"));
                break;
            case ApiRequestModel a:
                AddProperty("类别", a.Type.ToString());
                AddProperty("协议", a.Protocol.ToString());
                AddProperty("创建", a.ImportOrCreatedDate);
                AddProperty("修改", a.LastModifiedDate.ToString("g"));
                break;
            case TestBug b:
                AddProperty("类别", b.Type.ToString());
                AddProperty("状态", b.Status.ToString());
                AddProperty("创建", b.ImportOrCreatedDate);
                AddProperty("修改", b.LastModifiedDate.ToString("g"));
                break;
            case ScenarioModel s:
                AddProperty("类别", s.Type.ToString());
                AddProperty("状态", s.Status.ToString());
                AddProperty("创建", s.ImportOrCreatedDate);
                AddProperty("修改", s.LastModifiedDate.ToString("g"));
                break;
            case FlowModel f:
                AddProperty("类别", f.Type.ToString());
                AddProperty("状态", f.Status.ToString());
                AddProperty("创建", f.ImportOrCreatedDate);
                AddProperty("修改", f.LastModifiedDate.ToString("g"));
                break;
            case TestScript t:
                AddProperty("类别", t.Type.ToString());
                AddProperty("状态", t.Status.ToString());
                AddProperty("创建", t.ImportOrCreatedDate);
                AddProperty("修改", t.LastModifiedDate.ToString("g"));
                break;
            case MindMap m:
                AddProperty("类别", m.Type.ToString());
                AddProperty("创建", m.ImportOrCreatedDate);
                AddProperty("修改", m.LastModifiedDate.ToString("g"));
                break;
        }
    }

    private void AddProperty(string key, string value) =>
        PropertyEntries.Add(new PropertyEntry(key,
            string.IsNullOrEmpty(value) ? "-" : value, "General"));

    private string GetFriendlyCategoryName(FolderCategory cat) => cat switch
    {
        FolderCategory.PRDocuments => "Requirements",
        FolderCategory.DSDocuments => "Architecture",
        FolderCategory.TestPlans => "Test Plans",
        FolderCategory.TestCases => "Test Cases",
        FolderCategory.RunnedTestCases => "Test Result",
        FolderCategory.TestReports => "Test Reports",
        FolderCategory.Http => "HTTP Requests",
        FolderCategory.Mqtt => "MQTT Sub",
        FolderCategory.Websocket => "WS Channels",
        FolderCategory.TestPlanTemplates => "Plan Templates",
        FolderCategory.TestCaseTemplates => "Case Templates",
        FolderCategory.TestReportTemplates => "Report Templates",
        FolderCategory.PromptTemplates => "Prompt Templates",
        FolderCategory.WordTemplates => "Word Templates",
        FolderCategory.FlowGraph => "Test FlowGraph",
        FolderCategory.Scenarios => "Test Scenarios",
        FolderCategory.Bugs => "Test Bugs",
        FolderCategory.Logs => "Test Logs",
        FolderCategory.TestScripts => "Test Script",
        FolderCategory.MindMaps => "Test MindMaps",
        FolderCategory.ElectricalDesign => "Electrical Design",
        FolderCategory.Temp => "Temp",
        _ => cat.ToString()
    };

    private string GetCnCategoryName(FolderCategory cat) => cat switch
    {
        FolderCategory.PRDocuments => "需求文档",
        FolderCategory.DSDocuments => "设计文档",
        FolderCategory.TestPlans => "测试方案",
        FolderCategory.TestCases => "测试用例",
        FolderCategory.RunnedTestCases => "测试结果",
        FolderCategory.TestReports => "测试报告",
        FolderCategory.Http => "HTTP 接口",
        FolderCategory.Mqtt => "MQTT 订阅",
        FolderCategory.Websocket => "WS 通道",
        FolderCategory.TestPlanTemplates => "方案模板",
        FolderCategory.TestCaseTemplates => "用例模板",
        FolderCategory.TestReportTemplates => "报告模板",
        FolderCategory.PromptTemplates => "提示词模板",
        FolderCategory.SkillTemplates => "技能模板",
        FolderCategory.WordTemplates => "文档模板",
        FolderCategory.FlowGraph => "测试流程",
        FolderCategory.Scenarios => "业务场景",
        FolderCategory.Bugs => "缺陷管理",
        FolderCategory.Logs => "运行日志",
        FolderCategory.TestScripts => "测试脚本",
        FolderCategory.MindMaps => "测试脑图",
        FolderCategory.ElectricalDesign => "电气设计",
        FolderCategory.Temp => "临时文件",
        FolderCategory.Tasks => "执行任务",
        _ => cat.ToString()
    };
    private string GetViewNameByStep(int step) => step switch
    {
        //1 => "StoryView",
        2 or 15 or 17 => "HtmlView",
        3 or 7 or 14 or 21 => "AvalonView",
        12 or 22 or 23 => "ScenarioView",
        19 => "FlowView",
        4 or 16 => "TestCaseView",
        5 => "TestResultView",
        6 => "BugView",
        25 => "MindFlowView",
        26 => "ElectricalDesignView",
        9 or 10 or 11 => "ApiTestView",
        _ => "Kong"
    };

    private (string Icon, string Color) GetVsCodeStyleIcon(string fileName, FolderCategory category)
    {
        const string ColorRed = "#F43F5E";
        const string ColorBlue = "#3B82F6";
        const string ColorGreen = "#22C55E";
        const string ColorYellow = "#EAB308";
        const string ColorPurple = "#8B5CF6";
        const string ColorIndigo = "#6366F1";
        const string ColorGray = "#94A3B8";

        string ext = Path.GetExtension(fileName).ToLower();

        return category switch
        {
            FolderCategory.PRDocuments => ("\ueb91", ColorRed),
            FolderCategory.DSDocuments => ("\uea91", ColorGray),
            FolderCategory.TestPlans => ("\ueab6", ColorBlue),
            FolderCategory.TestCases => ("\ueab1", ColorGreen),
            FolderCategory.RunnedTestCases => ("\ueab1", "#10B981"),
            FolderCategory.TestReports => ("\uea94", ColorPurple),
            FolderCategory.Bugs => ("\uebe2", ColorRed),
            FolderCategory.Http => ("\ueab0", ColorBlue),
            FolderCategory.Mqtt => ("\ueb05", ColorYellow),
            FolderCategory.Websocket => ("\ueafc", ColorIndigo),
            FolderCategory.Scenarios => ("\ueb21", ColorIndigo),
            FolderCategory.FlowGraph => ("\ueb21", ColorIndigo),
            FolderCategory.PromptTemplates => ("\ueb6d", "#FFCC00"),
            FolderCategory.TestPlanTemplates or
            FolderCategory.TestCaseTemplates or
            FolderCategory.TestReportTemplates => ("\ueafb", ColorYellow),
            FolderCategory.WordTemplates => ("\ueae3", ColorBlue),
            _ => ext switch
            {
                ".pdf" => ("\ueb91", ColorRed),
                ".xlsx" => ("\ueab1", ColorGreen),
                ".md" => ("\ueab6", ColorBlue),
                ".json" => ("\ueb0f", ColorYellow),
                _ => ("\uea7f", ColorGray)
            }
        };
    }

    #endregion

    #region Commands

    private ExplorerItemModel? FindNodeByPath(IEnumerable<ExplorerItemModel> nodes, string path)
    {
        foreach (var node in nodes)
        {
            if (string.Equals(node.FilePath, path, StringComparison.OrdinalIgnoreCase))
                return node;
            var found = FindNodeByPath(node.Children, path);
            if (found != null) return found;
        }
        return null;
    }

    private void OnNewFolder(object param)
    {
        if (param is not ExplorerItemModel target || target.ItemType != ExplorerItemType.Folder) return;

        if (string.IsNullOrWhiteSpace(target.FilePath) || !Directory.Exists(target.FilePath))
        {
            LogService.Instance.AddLog("Explorer", "该目录是虚拟分区，无法创建物理文件夹", "warning");
            return;
        }

        _dialogService.ShowDialog("RenamePanel",
            new DialogParameters { { "oldName", "新建文件夹" } }, r =>
            {
                if (r.Result != ButtonResult.OK) return;
                var newName = r.Parameters.GetValue<string>("NewName");
                if (string.IsNullOrWhiteSpace(newName)) return;

                try
                {
                    string newPath = Path.Combine(target.FilePath, newName);
                    if (!Directory.Exists(newPath))
                    {
                        Directory.CreateDirectory(newPath);
                        LogService.Instance.AddLog("Explorer", $"已创建文件夹: {newName}", "success");
                        _ = LoadAllData();
                    }
                }
                catch (Exception ex) { MessageBox.Show($"创建文件夹失败: {ex.Message}"); }
            });
    }

    private void OnMoveItem(ItemMoveParams param)
    {
        if (param?.Sources == null || param.Target == null) return;

        // 虚拟分组是聚合视图,没有物理位置,不能作为移动源
        if (param.Sources.Any(s => s.IsVirtual))
        {
            var names = string.Join("、", param.Sources.Where(s => s.IsVirtual).Select(s => $"「{s.Name}」"));
            _dialog.Show("ExplorerPanel",
                $"{names} 是自动聚合的虚拟分组，不能移动。", MessageBoxType.Warning);
            return;
        }

        // 前置校验:不允许移动到子目录
        foreach (var source in param.Sources)
        {
            if (IsAncestorOf(source, param.Target))
            {
                _dialog.Show("ExplorerPanel", "不能将文件夹移动到其子目录中", MessageBoxType.Warning);
                return;
            }
        }

        bool sameDirHintShown = false;

        foreach (var source in param.Sources.ToList())
        {
            try
            {
                if (param.Target.IsVirtual)
                {
                    if (!param.Target.GroupType.HasValue)
                    {
                        // Bug 聚合分组(新增/已解决/遗留)的分组依据是 Bug 状态,拖入无意义
                        _dialog.Show("ExplorerPanel",
                            $"「{param.Target.Name}」是自动聚合的虚拟分组，不能作为拖拽目标。",
                            MessageBoxType.Warning);
                        return;
                    }
                    if (UpdateDataObjectTypeAndSave(source, param.Target.GroupType.Value))
                        MoveInUiOnly(source, param.Target);
                    continue;
                }

                if (string.IsNullOrEmpty(param.Target.FilePath) || !Directory.Exists(param.Target.FilePath))
                {
                    LogService.Instance.AddLog("Explorer", $"目标路径无效: {param.Target.FilePath}", "error");
                    continue;
                }

                string newPath = Path.Combine(param.Target.FilePath, Path.GetFileName(source.FilePath));

                // 从虚拟分组拖回所属类别根目录时,物理文件本来就在该目录里:
                // 分组由文件内容中的测试类型决定,不能靠拖拽脱离,所以不做物理移动,也不该提示“已存在”
                if (PathsEqual(newPath, source.FilePath))
                {
                    if (!sameDirHintShown)
                    {
                        sameDirHintShown = true;
                        _dialog.Show("ExplorerPanel",
                            $"「{source.Name}」已经在「{param.Target.Name}」目录中。虚拟分组由测试类型自动划分，拖到根目录不会脱离分组。",
                            MessageBoxType.Warning);
                    }
                    continue;
                }

                if ((File.Exists(newPath) || Directory.Exists(newPath)) &&
                    !_dialog.Show("ExplorerPanel", $"{source.Name} 已存在，是否覆盖？", MessageBoxType.Warning))
                    continue;

                if (source.ItemType == ExplorerItemType.File)
                    File.Move(source.FilePath, newPath, overwrite: true);
                else
                    MoveDirectory(source.FilePath, newPath);

                UpdateFullPaths(source, newPath);
                source.StepNumber = param.Target.StepNumber;
                MoveInUiOnly(source, param.Target);
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("Explorer", $"移动失败: {ex.Message}", "error");
            }
        }

        SelectedNodes?.Clear();
        SyncAllIsMultiSelected();
    }

    private bool UpdateDataObjectTypeAndSave(ExplorerItemModel node, TestType newType)
    {
        if (node.DataObject == null)
        {
            LogService.Instance.AddLog("Explorer", $"{node.Name} DataObject 为空", "error");
            return false;
        }

        if (string.IsNullOrEmpty(node.FilePath) || !File.Exists(node.FilePath))
        {
            LogService.Instance.AddLog("Explorer", $"文件路径无效: {node.FilePath}", "error");
            return false;
        }

        bool changed = false;
        switch (node.DataObject)
        {
            case TestPlan p: p.Type = newType; changed = true; break;
            case TestCase c: c.Type = newType; changed = true; break;
            case TestReport r: r.Type = newType; changed = true; break;
            case TestBug b: b.Type = newType; changed = true; break;
            case ApiRequestModel a: a.Type = newType; changed = true; break;
            case ScenarioModel s: s.Type = newType; changed = true; break;
            case TestScript t: t.Type = newType; changed = true; break;
            case FlowModel f: f.Type = newType; changed = true; break;
            default:
                LogService.Instance.AddLog("Explorer",
                    $"不支持的类型: {node.DataObject.GetType().Name}", "error");
                return false;
        }

        if (!changed) return false;

        try
        {
            var settings = new JsonSerializerSettings { Formatting = Formatting.Indented };
            if (node.DataObject is FlowModel)
                settings.Converters.Add(new PointJsonConverter());

            File.WriteAllText(node.FilePath, JsonConvert.SerializeObject(node.DataObject, settings));
            LogService.Instance.AddLog("Explorer", $"{node.Name} 类型已更新为 {newType}", "info");
            return true;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Explorer", $"保存失败: {ex.Message}", "error");
            return false;
        }
    }

    private void MoveInUiOnly(ExplorerItemModel source, ExplorerItemModel target)
    {
        var oldParent = FindParentInFullTree(source);
        if (oldParent != null)
            oldParent.Children.Remove(source);
        else
            foreach (var root in ProjectTree)
                root.Children.Remove(source);

        target.Children.Add(source);
        target.IsExpanded = true;
    }

    private ExplorerItemModel? FindParentInFullTree(ExplorerItemModel target)
    {
        foreach (var root in ProjectTree)
        {
            var found = FindParentRecursive(root, target);
            if (found != null) return found;
        }
        return null;
    }

    private ExplorerItemModel? FindParentRecursive(ExplorerItemModel node, ExplorerItemModel target)
    {
        if (node.Children.Contains(target)) return node;
        foreach (var child in node.Children)
        {
            var found = FindParentRecursive(child, target);
            if (found != null) return found;
        }
        return null;
    }

    private bool IsAncestorOf(ExplorerItemModel ancestor, ExplorerItemModel node)
    {
        var parent = FindParentInFullTree(node);
        while (parent != null)
        {
            if (parent == ancestor) return true;
            parent = FindParentInFullTree(parent);
        }
        return false;
    }

    private static bool PathsEqual(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void MoveDirectory(string sourceDir, string targetDir)
    {
        try { Directory.Move(sourceDir, targetDir); }
        catch (IOException)
        {
            CopyDirectory(sourceDir, targetDir);
            Directory.Delete(sourceDir, true);
        }
    }

    private void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
    }

    private void UpdateFullPaths(ExplorerItemModel node, string newPath)
    {
        node.FilePath = newPath;
        foreach (var child in node.Children)
            UpdateFullPaths(child, Path.Combine(newPath, child.Name));
    }

    private void OnNewApi(object param)
    {
        if (param is not ExplorerItemModel targetNode) return;

        // 1. 确定协议类型
        var protocol = ApiProtocol.HTTP;
        string nodeName = targetNode.Name.ToLower();

        // 目录名命中注册表里的协议(或其别名)⇒ 这类接口天然走 ProtocolKit,不用为每个协议改这里
        var kitDescriptor = ProtocolKit.ProtocolRegistry.FindDescriptor(nodeName);

        if (nodeName.Contains("mqtt") || targetNode.StepNumber == 10)
            protocol = ApiProtocol.MQTT;
        else if (nodeName.Contains("websocket") || targetNode.StepNumber == 11)
            protocol = ApiProtocol.WebSocket;
        else if (kitDescriptor != null)
            protocol = ApiProtocol.ProtocolKit;

        // 2. 创建模型(协议类接口的三个字段语义:方法=操作键,URL=点位地址,Params=连接参数)
        var newApi = new ApiRequestModel
        {
            Id = Guid.NewGuid().ToString(),
            Name = $"新建 {(kitDescriptor?.DisplayName ?? protocol.ToString())} 接口",
            Protocol = protocol,
            ProtocolKey = kitDescriptor?.Key ?? "",
            Method = protocol switch
            {
                ApiProtocol.HTTP => "GET",
                ApiProtocol.ProtocolKit => kitDescriptor!.Operations.FirstOrDefault()?.Key ?? "read",
                _ => "PUBLISH",
            },
            Url = protocol switch
            {
                ApiProtocol.HTTP => "http://127.0.0.1:3000",
                // 顺排地址先给一个,比空白框好改;协议没声明地址规则时留空
                ApiProtocol.ProtocolKit => kitDescriptor!.SuggestAddress(0),
                _ => "127.0.0.1",
            },
            LastModifiedDate = DateTime.Now,
            ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
        };

        try
        {
            // 3. 核心逻辑:确定保存目录
            string saveDir;

            // 如果当前点击的是文件夹,且有物理路径,则直接用它
            if (targetNode.ItemType == ExplorerItemType.Folder && !string.IsNullOrEmpty(targetNode.FilePath))
            {
                saveDir = targetNode.FilePath;
            }
            else
            {
                // 降级方案:使用存储服务提供的默认类别根目录
                var product = _appContext.CurrentProductModel;
                saveDir = _storageService.GetFolder(
                    product.ProductName,
                    product.ActiveVersionModel.VersionNumber,
                    (FolderCategory)targetNode.StepNumber);
            }

            if (!Directory.Exists(saveDir)) Directory.CreateDirectory(saveDir);

            // 4. 手动执行文件写入,确保落在选中的子文件夹里
            string fullPath = Path.Combine(saveDir, $"{newApi.Id}.json");
            string json = JsonConvert.SerializeObject(newApi, Formatting.Indented);
            File.WriteAllText(fullPath, json);

            LogService.Instance.AddLog("ExplorerPanel", $"已在 {Path.GetFileName(saveDir)} 创建新接口", "success");

            // 5. 刷新 UI 和发布事件
            Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                await LoadAllData();
                // 在加载完后尝试选中它(可选)
                _ea.GetEvent<SelectApiEvent>().Publish(newApi);
            }, DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Explorer", $"创建接口失败: {ex.Message}", "error");
        }
    }


    private void OnRename(ExplorerItemModel item)
    {
        if (item == null) return;

        // 虚拟分组是按测试类型/Bug 状态自动聚合出来的视图,没有物理实体,改名无意义
        if (item.IsVirtual)
        {
            _dialog.Show("ExplorerPanel",
                $"「{item.Name}」是自动聚合的虚拟分组，不能重命名。", MessageBoxType.Warning);
            return;
        }

        // 如果是导入的文件(没有 DataObject),则必须物理改名
        if (item.Origin == DocOrigin.Import || item.DataObject == null)
        {
            PerformPhysicalRename(item); // 走物理改名逻辑
            return;
        }

        _dialogService.ShowDialog("RenamePanel",
            new DialogParameters { { "oldName", item.Name } }, r =>
            {
                if (r.Result != ButtonResult.OK) return;

                var newName = r.Parameters.GetValue<string>("NewName");

                if (string.IsNullOrWhiteSpace(newName) || newName == item.Name) return;

                item.Name = newName;
                try
                {
                    switch (item.StepNumber)
                    {
                        case 1 when item.DataObject is PRDocument prd:
                            prd.Name = newName; _storageService.SavePRDocument(prd); break;
                        case 1 when item.DataObject is ZenDaoStory story:
                            story.Title = newName; _storageService.SaveZenDaoStory(story); break;
                        case 2 when item.DataObject is DSDocument ds:
                            ds.Name = newName; _storageService.SaveDSDocument(ds); break;
                        case 3 when item.DataObject is TestPlan plan:
                            plan.Name = newName; _storageService.SaveTestPlan(plan); break;
                        case 4 when item.DataObject is TestCase tc:
                            // ★ 保存前先同步:内存里 TestCaseSteps 可能已被录制导入改过,
                            //   不同步就落盘会用旧 RawData 覆盖新步骤.
                            tc.SyncStepsToTestCaseList();
                            tc.Name = newName; _storageService.SaveTestCase(tc); break;
                        case 5 when item.DataObject is TestCase tcr:
                            tcr.Name = newName; _storageService.SaveRunedTestCase(tcr); break;
                        case 6 when item.DataObject is TestBug bug:
                            bug.Name = newName; _storageService.SaveBug(bug); break;
                        case 7 when item.DataObject is TestReport rpt:
                            rpt.Name = newName; _storageService.SaveTestReport(rpt); break;
                        case 9 or 10 or 11 when item.DataObject is ApiRequestModel api:
                            api.Name = newName; _storageService.SaveApiRequest(api); break;
                        case 12 when item.DataObject is ScenarioModel sc:
                            sc.Name = newName; _storageService.SaveScenario(sc); break;
                        case 19 when item.DataObject is FlowModel flow:
                            flow.Name = newName; _storageService.SaveFlowGraph(flow); break;
                        case 22 when item.DataObject is TestScript ts:
                            ts.Name = newName; _storageService.SaveTestScript(ts); break;
                    }
                    LogService.Instance.AddLog("ExplorerPanel", $"已重命名为: {newName}", "notice");
                }
                catch (Exception ex)
                {
                    _dialog.Show("ExplorerPanel", $"重命名失败: {ex.Message}", MessageBoxType.Error);

                    item.Name = item.Name; // 触发 UI 刷新
                }
            });
    }

    private void OnRename222(ExplorerItemModel item)
    {
        // 如果是导入的文件(没有 DataObject),则必须物理改名
        if (item.Origin == DocOrigin.Import || item.DataObject == null)
        {
            PerformPhysicalRename(item); // 走物理改名逻辑
            return;
        }

        // 如果是系统生成的业务文件(Generate),保持 ID 文件名,只改内部数据
        _dialogService.ShowDialog("RenamePanel",
            new DialogParameters { { "oldName", item.Name } }, r =>
            {
                if (r.Result != ButtonResult.OK) return;
                var newName = r.Parameters.GetValue<string>("NewName");
                if (string.IsNullOrWhiteSpace(newName) || newName == item.Name) return;

                try
                {
                    // 1. 仅仅更新内存对象的 Name 属性
                    UpdateModelName(item.DataObject, newName);

                    // 2. 依然保存到原有的 FilePath (文件名是 ID,不改变)
                    var settings = new JsonSerializerSettings { Formatting = Formatting.Indented };
                    if (item.DataObject is FlowModel)
                        settings.Converters.Add(new PointJsonConverter());

                    string json = JsonConvert.SerializeObject(item.DataObject, settings);
                    File.WriteAllText(item.FilePath, json);

                    // 3. 关键:只更新 TreeView 显示的名称
                    item.Name = newName;

                    LogService.Instance.AddLog("Explorer", $"名称已更新为: {newName}", "info");
                }
                catch (Exception ex)
                {
                    _dialog.Show("ExplorerPanel", $"重命名失败: {ex.Message}", MessageBoxType.Error);
                }
            });
    }
    // 辅助方法:统一修改 DataObject 内部的 Name
    private void UpdateModelName(object dataObj, string newName)
    {
        switch (dataObj)
        {
            case ZenDaoStory m: m.Title = newName; break;
            case PRDocument m: m.Name = newName; break;
            case DSDocument m: m.Name = newName; break;
            case TestPlan m: m.Name = newName; break;
            case TestCase m: m.Name = newName; break;
            case TestReport m: m.Name = newName; break;
            case TestBug m: m.Name = newName; break;
            case ApiRequestModel m: m.Name = newName; break;
            case ScenarioModel m: m.Name = newName; break;
            case FlowModel m: m.Name = newName; break;
            case TestScript m: m.Name = newName; break;
            case MindMap m: m.Title = newName; break;
        }
    }

    private void PerformPhysicalRename(ExplorerItemModel item)
    {
        if (item == null) return;

        if (string.IsNullOrEmpty(item.FilePath))
        {
            _dialog.Show("ExplorerPanel",
                $"「{item.Name}」没有对应的物理路径，无法重命名。", MessageBoxType.Warning);
            return;
        }

        _dialogService.ShowDialog("RenamePanel", new DialogParameters { { "oldName", item.Name } }, r =>
        {
            if (r.Result != ButtonResult.OK) return;
            var newName = r.Parameters.GetValue<string>("NewName")?.Trim();
            if (string.IsNullOrWhiteSpace(newName) || newName == item.Name) return;

            if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                _dialog.Show("ExplorerPanel", "名称包含非法字符，重命名未执行。", MessageBoxType.Error);
                return;
            }

            try
            {
                bool isFolder = item.ItemType == ExplorerItemType.Folder;
                string parentDir = Path.GetDirectoryName(item.FilePath);
                if (string.IsNullOrEmpty(parentDir))
                {
                    _dialog.Show("ExplorerPanel", "无法确定父目录，重命名未执行。", MessageBoxType.Error);
                    return;
                }

                // 文件重命名时保留原扩展名,避免用户只输入名称导致后续无法识别
                if (!isFolder)
                {
                    string oldExt = Path.GetExtension(item.FilePath);
                    if (!string.IsNullOrEmpty(oldExt) &&
                        !string.Equals(Path.GetExtension(newName), oldExt, StringComparison.OrdinalIgnoreCase))
                        newName += oldExt;
                }

                string newPath = Path.Combine(parentDir, newName);
                if (string.Equals(newPath, item.FilePath, StringComparison.OrdinalIgnoreCase)) return;
                if (File.Exists(newPath) || Directory.Exists(newPath))
                {
                    _dialog.Show("ExplorerPanel", $"「{newName}」已存在，重命名未执行。", MessageBoxType.Warning);
                    return;
                }

                if (isFolder)
                {
                    Directory.Move(item.FilePath, newPath);
                    item.Name = newName;
                    UpdateFullPaths(item, newPath);
                }
                else
                {
                    File.Move(item.FilePath, newPath);
                    item.FilePath = newPath;
                    item.Name = Path.GetFileName(newPath);
                }

                LogService.Instance.AddLog("ExplorerPanel", $"已重命名为: {newName}", "notice");
            }
            catch (Exception ex)
            {
                _dialog.Show("ExplorerPanel", $"重命名失败: {ex.Message}", MessageBoxType.Error);
            }
        });
    }

    private void OnDelete(object param)
    {
        var targets = new List<ExplorerItemModel>();

        if (SelectedNodes?.Any() == true)
            // ✅ OfType<> 过滤,避免强转异常
            targets.AddRange(SelectedNodes.OfType<ExplorerItemModel>());

        // 无多选时降级为单项删除
        if (!targets.Any() && param is ExplorerItemModel single)
            targets.Add(single);

        if (!targets.Any()) return;

        // 虚拟分组没有任何物理实体:删掉节点刷新后还会重新聚合出来,直接拦截并说明原因
        if (targets.Any(t => t.IsVirtual))
        {
            var names = string.Join("、", targets.Where(t => t.IsVirtual).Select(t => $"「{t.Name}」"));
            _dialog.Show("ExplorerPanel",
                $"{names} 是自动聚合的虚拟分组，不能直接删除。请删除分组内的文件。",
                MessageBoxType.Warning);
            return;
        }

        if (!_dialog.Show("ExplorerPanel",
                $"确认删除选中的 {targets.Count} 项？", MessageBoxType.Warning))
            return;

        foreach (var item in targets.ToList())   // ToList 防止集合遍历中途变更
        {
            RemoveItemFromTree(item);
            PerformPhysicalDelete(item);
        }

        SelectedNodes?.Clear();
        SyncAllIsMultiSelected();
    }

    private void RemoveItemFromTree(ExplorerItemModel target)
    {
        foreach (var root in ProjectTree)
            if (FindAndRemove(root, target)) break;
    }

    private bool FindAndRemove(ExplorerItemModel parent, ExplorerItemModel target)
    {
        if (parent.Children.Contains(target))
        {
            parent.Children.Remove(target);
            return true;
        }
        foreach (var child in parent.Children)
            if (FindAndRemove(child, target)) return true;
        return false;
    }

    private void PerformPhysicalDelete(ExplorerItemModel item)
    {
        try
        {
            if (string.IsNullOrEmpty(item.FilePath)) return;

            if (item.ItemType == ExplorerItemType.Folder)
            {
                if (Directory.Exists(item.FilePath))
                    Directory.Delete(item.FilePath, true);
                return;
            }

            if (item.DataObject == null)
            {
                if (File.Exists(item.FilePath)) File.Delete(item.FilePath);
                return;
            }

            // 导入来源的流程图 / 场景直接删物理文件
            if ((item.DataObject is FlowModel fg && fg.Origin == TestFlowGraph.Import) ||
                (item.DataObject is ScenarioModel sm && sm.Origin == DocOrigin.Import))
            {
                if (File.Exists(item.FilePath)) File.Delete(item.FilePath);
                return;
            }

            switch (item.StepNumber)
            {
                case 1 when item.DataObject is PRDocument prd:
                    _storageService.DeletePRDocument(prd.Id); break;
                case 1 when item.DataObject is ZenDaoStory story:
                    _storageService.DeleteStory(story.Id); break;
                case 2: _storageService.DeleteDSDocument(((DSDocument)item.DataObject).Id); break;
                case 3 when item.DataObject is TestPlan planToDelete:
                    {
                        // 2026-11-10:删方案前提示其下用例/报告数量——删除后它们会变成"未关联",
                        // 旧实现静默删除,用户只能在产品详情的"未关联系"里才发现资产被孤立.
                        int caseCount = _storageService.GetTestCases()
                            .Count(c => c.TestPlanId == planToDelete.Id);
                        int reportCount = _storageService.GetTestReports()
                            .Count(r => r.TestPlanId == planToDelete.Id);

                        if (caseCount + reportCount > 0)
                        {
                            var choice = MessageBox.Show(
                                $"方案「{planToDelete.Name}」下有 {caseCount} 条用例、{reportCount} 个测试报告。\n\n" +
                                "删除方案后，这些资产会变成「未关联」（仍可在产品详情的「未关联系」里找到，不会被删除）。\n" +
                                "是否继续删除方案？",
                                "删除方案", MessageBoxButton.OKCancel, MessageBoxImage.Warning);

                            if (choice != MessageBoxResult.OK) return;
                        }

                        _storageService.DeleteTestPlan(planToDelete.Id);
                        break;
                    }
                // ★ 2026-10-29:按"Id + FilePath"双路删除,否则导入型用例(文件名不是 {id}.json)删不掉
                case 4: _storageService.DeleteTestCaseFile((TestCase)item.DataObject); break;
                case 5: _storageService.DeleteRunedTestCase(((TestCase)item.DataObject).Id); break;
                case 6: _storageService.DeleteBug(((TestBug)item.DataObject).Id); break;
                case 7: _storageService.DeleteTestReport(((TestReport)item.DataObject).Id); break;
                case 9 or 10 or 11:
                    var apiId = ((ApiRequestModel)item.DataObject).Id;
                    _storageService.DeleteApiRequest(apiId);
                    _ea.GetEvent<FileDeletedEvent>().Publish(apiId);
                    break;
                case 12: _storageService.DeleteScenario(((ScenarioModel)item.DataObject).Id); break;
                case 15: _storageService.DeleteTestPlanTemplate(((TestPlanTemplate)item.DataObject).Id); break;
                case 16: _storageService.DeleteTestCaseTemplate(((TestCaseTemplate)item.DataObject).Id); break;
                case 17: _storageService.DeleteTestReportTemplate(((TestReportTemplate)item.DataObject).Id); break;
                case 19: _storageService.DeleteFlowGraph(((FlowModel)item.DataObject).Id); break;
                case 22: _storageService.DeleteTestScript(((TestScript)item.DataObject).Id); break;
            }
            if (File.Exists(item.FilePath)) File.Delete(item.FilePath);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ExplorerPanel", $"删除失败: {item.Name} - {ex.Message}", "error");
        }
    }

    private void SyncAllIsMultiSelected()
    {
        void Walk(IEnumerable<ExplorerItemModel> nodes)
        {
            foreach (var n in nodes)
            {
                n.IsMultiSelected = false;
                if (n.Children?.Any() == true)
                    Walk(n.Children);
            }
        }
        Walk(ProjectTree);
    }

    private async void OnExport(object param)
    {
        if (param is not ExplorerItemModel item) return;

        if (item.DataObject == null)
        {
            LogService.Instance.AddLog("ExportService", "文件不支持导出，请右键打开文件夹查看", "warning");
            return;
        }

        var wordDir = _storageService.GetFolder("", "", FolderCategory.WordTemplates);

        // ★ 2026-11-04:四类方案/报告(功能/稳定性/性能/安全)共用一套 Word 套版;
        //   若某类需要专属版式,放 `plan_safety.docx` / `report_performance.docx` 即可自动优先命中,
        //   没有就回落到 plan.docx / report.docx —— 不用改代码.
        static string ResolveTpl(string dir, string baseName, TestType type)
        {
            var typed = Path.Combine(dir, $"{baseName}_{type.ToString().ToLowerInvariant()}.docx");
            return File.Exists(typed) ? typed : Path.Combine(dir, $"{baseName}.docx");
        }

        if (item.StepNumber is 3 or 7)
        {
            var sfd = new SaveFileDialog
            {
                Filter = "Word Files (*.docx)|*.docx|Markdown Files (*.md)|*.md",
                FileName = item.Name
            };
            if (sfd.ShowDialog() != true) return;

            string content = string.Empty, title = string.Empty, template = string.Empty;

            if (item.DataObject is TestPlan plan)
            {
                content = plan.Content;
                // 生成时 Name 已带类型(如"..._稳定性测试方案_261104"),别再追加一次变成"...方案测试方案"
                title = plan.Name.Contains("测试方案") ? plan.Name : $"{plan.Name}测试方案";
                template = ResolveTpl(wordDir, "plan", plan.Type);
            }
            else if (item.DataObject is TestReport rpt)
            {
                content = rpt.Content;
                title = rpt.Name.Contains("测试报告") ? rpt.Name : $"{rpt.Name}测试报告";
                template = ResolveTpl(wordDir, "report", rpt.Type);
            }

            try
            {
                if (Path.GetExtension(sfd.FileName).ToLower() == ".md")
                {
                    await File.WriteAllTextAsync(sfd.FileName, content, System.Text.Encoding.UTF8);
                    _ea.Notify("导出 Markdown", "导出成功", NotificationType.Success);
                }
                else
                {
                    _documentService.ExportMarkdownToWord(content, template, "", sfd.FileName, title);
                    _ea.Notify("导出 Word", "导出成功", NotificationType.Success);
                }
            }
            catch (Exception ex)
            {
                _ea.Notify("导出失败", ex.Message, NotificationType.Error);
            }
        }
        else if (item.StepNumber is 4 or 5 && item.DataObject is TestCase tc)
        {
            _documentService.GenerateTestCaseExcelAsync(tc);
        }
    }

    private void OnOpenInExplorer(ExplorerItemModel item)
    {
        if (string.IsNullOrEmpty(item.FilePath))
        {
            _dialog.Show("ExplorerPanel", "该节点没有关联的物理路径", MessageBoxType.Warning);
            return;
        }

        if (File.Exists(item.FilePath))
        {
            // 文件:打开资源管理器并高亮选中该文件
            Process.Start("explorer.exe", $"/select,\"{item.FilePath}\"");
        }
        else if (Directory.Exists(item.FilePath))
        {
            // 文件夹:直接打开目录
            Process.Start("explorer.exe", $"\"{item.FilePath}\"");
        }
        else
        {
            _dialog.Show("ExplorerPanel", $"路径不存在:\n{item.FilePath}", MessageBoxType.Error);
        }
    }

    private async Task OnRefresh() => await LoadAllData();

    private void OnSave(ExplorerItemModel item) => OnItemSelected(item);

    private void OnOpen(ExplorerItemModel item)
    {
        if (item?.ItemType != ExplorerItemType.File) return;

        SelectedItem = item;

        // ★ 2026-10-24:按扩展名优先分发(双击打开).旧实现只看 StepNumber 导航视图——
        //   电气分类(26)下 .elecproj/.svg 只会把 ContentRegion 切到 ElectricalDesignView 且不带路径,
        //   .md 也没有分支 ⇒ 用户实测"双击 .elecproj/.svg/.md 没反应".
        if (!string.IsNullOrEmpty(item.FilePath) && File.Exists(item.FilePath))
        {
            var ext = Path.GetExtension(item.FilePath).ToLowerInvariant();
            switch (ext)
            {
                case ".elecproj":
                    // 工程包(Pages[])≠ 单页图纸(cells/nodes)⇒ 走电气工作台的工程导入,不是 OpenElectricalFile
                    _regionManager.RequestNavigate("ContentRegion", "ElectricalDesignView");
                    _appContext.CurrentView = "ExplorerPanel";
                    OpenElectricalProjectAsync(item.FilePath!);
                    return;
                case ".svg":
                case ".html":
                case ".htm":
                    _regionManager.RequestNavigate("ContentRegion", "HtmlView");
                    _appContext.CurrentView = "ExplorerPanel";
                    _ea.GetEvent<WebViewHtmlPdfEvent>().Publish(item.FilePath!);
                    return;
                case ".md":
                    _regionManager.RequestNavigate("ContentRegion", "ScenarioView");
                    _appContext.CurrentView = "ExplorerPanel";
                    _ea.GetEvent<OpenRawFileEvent>().Publish(item.FilePath!);
                    return;
                // ★ 2026-11-17:Temp 里的中间产物多是 .txt/.log,旧实现没有分支 ⇒ 双击/远程打开
                //   落到"按 StepNumber 找视图"→ Temp(24) 没有视图 → 静默什么都不发生.
                case ".txt":
                case ".log":
                    _regionManager.RequestNavigate("ContentRegion", "ScenarioView");
                    _appContext.CurrentView = "ExplorerPanel";
                    _ea.GetEvent<OpenRawFileEvent>().Publish(item.FilePath!);
                    return;
            }
        }

        // 分类只代表存放位置,不代表内容:存在"流程图被放进 TestReports"这类历史错位文件,
        // 按实际解析出的模型打开,避免落在错误视图里显示空白.
        if (item.DataObject is FlowModel displacedFlow)
        {
            OpenFlowGraph(displacedFlow);
            return;
        }

        if (item.StepNumber == (int)FolderCategory.FlowGraph)
        {
            LogService.Instance.AddLog("Explorer",
                $"流程文件解析失败，无法打开: {item.FilePath}", "error");
            return;
        }

        string viewName = GetViewNameByStep(item.StepNumber);
        if (string.IsNullOrEmpty(viewName))
        {
            // ★ 2026-11-17 兜底:分类没有专属视图(Temp 就是)时按纯文本打开.
            //   旧实现到这里直接 return —— 用户/Agent 看到的是"打开成功了,但界面没反应".
            if (!string.IsNullOrEmpty(item.FilePath) && File.Exists(item.FilePath))
            {
                _regionManager.RequestNavigate("ContentRegion", "ScenarioView");
                _appContext.CurrentView = "ExplorerPanel";
                _ea.GetEvent<OpenRawFileEvent>().Publish(item.FilePath!);
                LogService.Instance.AddLog("Explorer",
                    $"按纯文本打开（该分类没有专属视图）: {item.Name}", "info");
            }
            return;
        }

        _regionManager.RequestNavigate("ContentRegion", viewName);
        _appContext.CurrentView = "ExplorerPanel";
        OnItemSelected(item);
    }

    private void OpenFlowGraph(FlowModel flow)
    {
        _regionManager.RequestNavigate("ContentRegion", "FlowView");
        _appContext.CurrentView = "FlowView";

        // 导航后 FlowView 可能尚未完成 Loaded;ViewModel 构造时已订阅,仍延后到 Loaded
        // 优先级投递,避免新实例尚未创建就丢事件.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
            _ea.GetEvent<SelectFlowGraphEvent>().Publish(flow);
        else
            dispatcher.BeginInvoke(
                new Action(() => _ea.GetEvent<SelectFlowGraphEvent>().Publish(flow)),
                DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 双击 .elecproj:导航到电气工作台后,把工程原文交给它的 ImportProjectJsonAsync(json, name, path, replace, persist).
    /// ★ 跨模块不强引用 ElectricalModule(避免模块依赖倒挂)→ 反射取视图 DataContext 调方法;
    ///   导航是异步的 ⇒ Dispatcher 重试最多 6 次(每次 200ms)等 VM 就绪.
    /// </summary>
    private void OpenElectricalProjectAsync(string path, int attempt = 0)
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                var region = _regionManager.Regions["ContentRegion"];
                var view = region?.Views.FirstOrDefault(v => v.GetType().Name == "ElectricalDesignView");
                var dc = (view as FrameworkElement)?.DataContext;
                var import = dc?.GetType().GetMethod("ImportProjectJsonAsync");
                if (import == null)
                {
                    if (attempt < 6) { await Task.Delay(200); OpenElectricalProjectAsync(path, attempt + 1); return; }
                    LogService.Instance.AddLog("Explorer", $"双击打开电气工程失败：电气工作台未就绪（{path}）", "warning");
                    return;
                }

                var json = await File.ReadAllTextAsync(path);
                var name = Path.GetFileNameWithoutExtension(path);
                var task = import.Invoke(dc, new object?[] { json, name, path, true, true }) as Task;
                if (task != null) await task;
                LogService.Instance.AddLog("Explorer", $"双击打开电气工程：{path}", "info");
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("Explorer", $"双击打开电气工程异常: {ex.Message}", "error");
            }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnItemSelected(ExplorerItemModel item)
    {
        if (item?.ItemType != ExplorerItemType.File) return;

        switch (item.StepNumber)
        {
            case 1 or 2:
                if (item.DataObject is PRDocument prd && File.Exists(prd.FilePath))

                    _ea.GetEvent<WebViewHtmlPdfEvent>().Publish(prd.FilePath);

                else if (item.DataObject is ZenDaoStory story)
                {
                    // 导航是异步的:必须等 StoryView/ViewModel 创建完成后再发事件,
                    // 否则首次打开时订阅还没建立,事件被丢掉,页面看起来“没反应”
                    _regionManager.RequestNavigate("ContentRegion", "StoryView", result =>
                    {
                        if (result.Success)
                            _ea.GetEvent<SelectedStoyEvent>().Publish(
                                new StoryNavParams { Story = story, IsOffline = true });
                    });
                }

                else if (item.DataObject is DSDocument ds && File.Exists(ds.FilePath))
                    _ea.GetEvent<WebViewHtmlPdfEvent>().Publish(ds.FilePath);

                else if (File.Exists(item.FilePath))
                {
                    var ext = Path.GetExtension(item.FilePath);

                    // 新增:识别 Word 需求文档 (.docx)
                    if (string.Equals(ext, ".docx", StringComparison.OrdinalIgnoreCase))
                    {
                        // 1. 智能拆解 Word 文档
                        var parsedStories = _documentService.ParseDocx(item.FilePath);

                        // 2. 自动存入本地持久化库,并加入分析列表
                        foreach (var importedStory in parsedStories)
                        {
                            _storageService.SaveImportedAnalysis(importedStory.StoryId, importedStory.Title, importedStory.MarkdownAnalysis);
                        }

                        // 3. 导航到 StoryView 页面,等 ViewModel 就绪后再推送需求
                        _regionManager.RequestNavigate("ContentRegion", "StoryView", result =>
                        {
                            if (result.Success)
                                _ea.GetEvent<ImportWordStoriesEvent>().Publish(parsedStories);
                        });
                    }
                    else if(ext == ".pdf")
                    {

                        _regionManager.RequestNavigate("ContentRegion", "HtmlView");
                        _ea.GetEvent<WebViewHtmlPdfEvent>().Publish(item.FilePath);
                    }
                    else if (ext == ".md")
                    {
                        _regionManager.RequestNavigate("ContentRegion", "ScenarioView");
                        _ea.GetEvent<OpenRawFileEvent>().Publish(item.FilePath);
                    }
                    else
                    {
                        // 如果文件存在但不是 pdf/md,导航到 StoryView
                        _regionManager.RequestNavigate("ContentRegion", "StoryView");
                    }
                }
                else
                {
                    _regionManager.RequestNavigate("ContentRegion", "StoryView");
                }
                break;

            case 3:
                if (item.DataObject is TestPlan planModel)
                    _ea.GetEvent<OpenFileInEditorEvent>().Publish(
                        new WebViewNavParams<object> { Model = planModel });
                else
                    _ea.GetEvent<OpenFileInEditorEvent>().Publish(item.FilePath);
                break;

            case 7:
                if (item.DataObject is TestReport rptModel)
                {
                    _ea.GetEvent<OpenFileInEditorEvent>().Publish(
                        new WebViewNavParams<object> { Model = rptModel });
                }
                else
                {
                    if (Path.GetExtension(item.FilePath).ToLower() == ".html")
                    {
                        _regionManager.RequestNavigate("ContentRegion", "HtmlView");
                        _ea.GetEvent<WebViewHtmlPdfEvent>().Publish(item.FilePath);
                    }
                    else
                        _ea.GetEvent<OpenFileInEditorEvent>().Publish(item.FilePath);
                }
                break;

            case 12:
                if (item.DataObject is ScenarioModel sc)
                    _ea.GetEvent<SelectScenarioEvent>().Publish(sc);
                else

                    _ea.GetEvent<OpenRawFileEvent>().Publish(item.FilePath);
                break;

            case 22:
                if (item.DataObject is TestScript ts)
                    _ea.GetEvent<SelectTestScriptEvent>().Publish(ts);
                else
                    _ea.GetEvent<OpenRawFileEvent>().Publish(item.FilePath);
                break;

            case 23:
                if (item.DataObject is SkillModel skill)
                    _ea.GetEvent<SelectSkillModelEvent>().Publish(skill);
                else
                    _ea.GetEvent<OpenRawFileEvent>().Publish(item.FilePath);
                break;

            case 25:
                if (item.DataObject is MindMap mm)
                    _ea.GetEvent<SelectMindMapEvent>().Publish(mm);
                else if (IsMindFlowFile(item.FilePath))
                {
                    LogService.Instance.AddLog("Explorer", $"双击 MindFlow 文件，发布 OpenMindFlowFileEvent: {item.FilePath}", "info");
                    _ea.GetEvent<OpenMindFlowFileEvent>().Publish(item.FilePath);
                }
                else
                    _ea.GetEvent<OpenRawFileEvent>().Publish(item.FilePath);
                break;

            case 26:
                if (IsElectricalFile(item.FilePath))
                {
                    LogService.Instance.AddLog("Explorer", $"双击电气工程文件，发布 OpenElectricalFileEvent: {item.FilePath}", "info");
                    _ea.GetEvent<OpenElectricalFileEvent>().Publish(item.FilePath);
                }
                else
                    _ea.GetEvent<OpenRawFileEvent>().Publish(item.FilePath);
                break;

            case 19 when item.DataObject is FlowModel flow:
                _ea.GetEvent<SelectFlowGraphEvent>().Publish(flow);
                break;

            case 19:
                LogService.Instance.AddLog("Explorer",
                    $"流程文件数据为空，无法打开: {item.FilePath}", "error");
                break;

            case 14 or 21:
                _ea.GetEvent<OpenFileInEditorEvent>().Publish(item.FilePath);
                break;

            // ★ 2026-11-15:导入器在 catch 里返回 null(IDocumentService 的返回类型仍是非空,
            //   但历史签名不能动).旧代码直接 imported.FilePath → NullReferenceException.
            //   更关键:产品用例是 TestCase JSON,DataObject 解析失败说明格式不对(例如模型
            //   手写的一段自定义数组),此时不能把它当成 Excel 表去读 —— 要明确告诉用户.
            case 4:
                if (item.DataObject is TestCase tc4)
                    _ea.GetEvent<SelectTestCaseEvent>().Publish(tc4);
                else if (!IsSpreadsheet(item.FilePath))
                    ReportUnsupportedCaseFile(item.FilePath, "测试用例");
                else
                {
                    var imported = _documentService.ImportTestCaseExcel(item.FilePath);
                    if (imported is null)
                    {
                        ReportUnsupportedCaseFile(item.FilePath, "测试用例");
                        break;
                    }
                    imported.FilePath = item.FilePath;
                    imported.Origin = DocOrigin.Import;
                    _ea.GetEvent<SelectTestCaseEvent>().Publish(imported);
                }
                break;

            case 16:
                if (item.DataObject is TestCaseTemplate tct)
                    _ea.GetEvent<SelectTestCaseTemplateEvent>().Publish(tct);
                else if (!IsSpreadsheet(item.FilePath))
                    ReportUnsupportedCaseFile(item.FilePath, "用例模板");
                else
                {
                    var imported = _documentService.ImportTestCaseTemplateExcel(item.FilePath);
                    if (imported is null)
                    {
                        ReportUnsupportedCaseFile(item.FilePath, "用例模板");
                        break;
                    }
                    imported.FilePath = item.FilePath;
                    imported.Origin = DocOrigin.Import;
                    _ea.GetEvent<SelectTestCaseTemplateEvent>().Publish(imported);
                }
                break;

            case 5:
                if (item.DataObject is TestCase tc5)
                    _ea.GetEvent<SelectRunnedTaseCaseEvent>().Publish(tc5);
                else if (!IsSpreadsheet(item.FilePath))
                    ReportUnsupportedCaseFile(item.FilePath, "测试结果");
                else
                {
                    var imported = _documentService.ImportTestCaseExcel(item.FilePath);
                    if (imported is null)
                    {
                        ReportUnsupportedCaseFile(item.FilePath, "测试结果");
                        break;
                    }
                    imported.FilePath = item.FilePath;
                    imported.Origin = DocOrigin.Import;
                    _ea.GetEvent<SelectRunnedTaseCaseEvent>().Publish(imported);
                }
                break;

            case 6 when item.DataObject is TestBug bug:
                _ea.GetEvent<SelectBugEvent>().Publish(bug);
                break;

            case 9 or 10 or 11 when item.DataObject is ApiRequestModel api:
                _ea.GetEvent<SelectApiEvent>().Publish(api);
                break;

            case 15:
                if (item.DataObject is TestPlanTemplate tpt)
                    _ea.GetEvent<WebViewHtmlPdfEvent>().Publish(tpt.FilePath);
                else if (Path.GetExtension(item.FilePath).ToLower() == ".pdf")
                    _ea.GetEvent<WebViewHtmlPdfEvent>().Publish(item.FilePath);
                break;

            case 17:
                if (item.DataObject is TestReportTemplate trt)
                    _ea.GetEvent<WebViewHtmlPdfEvent>().Publish(trt.FilePath);
                else if (Path.GetExtension(item.FilePath).ToLower() == ".pdf")
                    _ea.GetEvent<WebViewHtmlPdfEvent>().Publish(item.FilePath);
                break;
        }
    }

    public void ImportFiles(string[] filePaths, ExplorerItemModel? targetNode = null)
    {
        var product = _appContext.CurrentProductModel;
        if (product == null) return;

        foreach (var filePath in filePaths)
        {
            try
            {
                string ext = Path.GetExtension(filePath).ToLower();
                string fileName = Path.GetFileName(filePath);

                string destDir;
                if (targetNode?.IsVirtual == true)
                {
                    // 虚拟分组没有物理目录:先落到分组所属类别,归到哪个组由文件内容的测试类型决定
                    var cat = targetNode.GroupType.HasValue &&
                              Enum.IsDefined(typeof(FolderCategory), targetNode.StepNumber)
                        ? (FolderCategory)targetNode.StepNumber
                        : RouteFileToCategory(fileName, ext);
                    destDir = _storageService.GetFolder(product.ProductName,
                        product.ActiveVersionModel.VersionNumber, cat);
                }
                else if (targetNode?.ItemType == ExplorerItemType.Folder && !string.IsNullOrEmpty(targetNode.FilePath))
                {
                    destDir = targetNode.FilePath;
                }
                else
                {
                    destDir = _storageService.GetFolder(product.ProductName,
                        product.ActiveVersionModel.VersionNumber, RouteFileToCategory(fileName, ext));
                }

                if (!Directory.Exists(destDir)) Directory.CreateDirectory(destDir);

                string dest = Path.Combine(destDir, fileName);
                if (File.Exists(dest))
                    dest = Path.Combine(destDir,
                        $"{Path.GetFileNameWithoutExtension(fileName)}_{DateTime.Now:HHmmss}{ext}");

                File.Copy(filePath, dest);

                LogService.Instance.AddLog("ExplorerPanel",
                    $"导入成功: {fileName} -> {Path.GetFileName(destDir)}", "success");
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ExplorerPanel",
                    $"导入失败: {Path.GetFileName(filePath)} - {ex.Message}", "error");
            }
        }

        if (targetNode?.IsVirtual == true)
            LogService.Instance.AddLog("ExplorerPanel",
                $"「{targetNode.Name}」是自动聚合的虚拟分组，导入的文件按内容中的测试类型归组", "notice");

        Application.Current.Dispatcher.Invoke(async () => await LoadAllData());
    }

    private FolderCategory RouteFileToCategory(string fileName, string ext)
    {
        string name = fileName.ToLower();
        if (name.Contains("需求")) return FolderCategory.PRDocuments;
        if (name.Contains("设计")) return FolderCategory.DSDocuments;
        if (name.Contains("方案")) return FolderCategory.TestPlans;
        if (name.Contains("报告")) return FolderCategory.TestReports;
        if (name.Contains("用例")) return FolderCategory.TestCases;
        if (name.Contains("缺陷") || name.Contains("bug")) return FolderCategory.Bugs;

        return ext switch
        {
            ".pdf" => name.Contains("需求") ? FolderCategory.PRDocuments : FolderCategory.DSDocuments,
            ".xlsx" or ".xls" => FolderCategory.TestCases,
            ".md" => name.Contains("方案") ? FolderCategory.TestPlans : FolderCategory.TestReports,
            ".json" => FolderCategory.Scenarios,
            ".py" or ".js" => FolderCategory.TestScripts,
            _ => FolderCategory.PRDocuments
        };
    }

    #endregion

    #region Navigation

    public void OnNavigatedTo(NavigationContext navigationContext)
    {
        if (string.IsNullOrEmpty(_appContext.PendingOpenFile)) return;

        Application.Current.Dispatcher.InvokeAsync(
            () => OpenFileNodeWhenReadyAsync(_appContext.PendingOpenFile),
            DispatcherPriority.Background);
    }

    /// <summary>
    /// 打开指定文件的树节点,必要时等资源树加载完成.
    /// 资源树由 <see cref="LoadAllData"/> 异步构建:导航/工具调用到达时树往往还是空的,
    /// 旧实现只查一次,查不到就静默 return —— 现象就是"对话里说打开文档,界面毫无反应".
    /// </summary>
    private async Task OpenFileNodeWhenReadyAsync(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return;

        ExplorerItemModel? node = null;
        // 最多等 5 秒(50 × 100ms):覆盖"刚切完产品/版本,树正在重建"的情况
        for (int i = 0; i < 50; i++)
        {
            node = FindNodeByPath(ProjectTree, filePath);
            if (node != null) break;
            await Task.Delay(100);
        }

        if (string.Equals(_appContext.PendingOpenFile, filePath, StringComparison.OrdinalIgnoreCase))
            _appContext.PendingOpenFile = null;

        // ★★★ 2026-11-17:树可能是"文件刚被 Agent 写出来"之前的快照.
        //   实测:Agent 写到 Temp → 立刻 OpenResource → 节点不存在 ⇒ 只有一条 error 日志,
        //   界面上什么都不发生,模型还看到"打开成功",于是反复重试.
        //   这里补一次重建再找——代价是一次树刷新,远小于"打不开还说不清为什么".
        if (node == null && File.Exists(filePath))
        {
            try
            {
                await LoadAllData("AI 打开文件前刷新");
                node = FindNodeByPath(ProjectTree, filePath);
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("Explorer",
                    $"打开前刷新资源树失败（继续按原结果处理）: {ex.Message}", "warning");
            }
        }

        if (node == null)
        {
            LogService.Instance.AddLog("Explorer",
                $"打开文件失败：资源树中找不到该文件（{filePath}）。"
                + "常见原因：该分类没有列进资源树（如 Temp），或文件不在当前产品/版本目录下。", "error");
            return;
        }

        // ★★★ 2026-11-17:**先展开祖先再选中**.
        //   分类目录默认是折叠的(RestoreNodeExpansion(categoryRoot, defaultExpanded: false)),
        //   只设 IsSelected 的话节点藏在看不见的地方 ⇒ 用户看到的是"左侧什么都没变".
        //   滚动交给 View:只有它能拿到 TreeViewItem 容器去 BringIntoView.
        var expanded = ExpandAncestors(node);

        SelectedItem = node;
        node.IsSelected = true;

        if (expanded)
        {
            try { _ea.GetEvent<Core.Events.RevealTreeItemEvent>().Publish(node); }
            catch { /* 无 UI 实例(头部无界面的 harness)不影响打开 */ }
        }

        OnOpen(node);
        LogService.Instance.AddLog("Explorer", $"AI 远程打开: {node.Name}", "info");
    }

    /// <summary>
    /// 把目标节点的所有祖先设为展开(包含顶层分区的 Expander 节点).
    /// <returns>true = 找到了路径且已展开;false = 这个节点不在当前树里.</returns>
    /// </summary>
    private bool ExpandAncestors(ExplorerItemModel target)
    {
        var path = new List<ExplorerItemModel>();
        if (!FindPathToNode(ProjectTree, target, path)) return false;

        foreach (var node in path)
        {
            if (ReferenceEquals(node, target)) continue;
            node.IsExpanded = true;
        }
        return true;
    }

    private static bool FindPathToNode(
        IEnumerable<ExplorerItemModel> nodes, ExplorerItemModel target, List<ExplorerItemModel> path)
    {
        foreach (var node in nodes)
        {
            path.Add(node);
            if (ReferenceEquals(node, target)) return true;
            if (FindPathToNode(node.Children, target, path)) return true;
            path.RemoveAt(path.Count - 1);
        }
        return false;
    }

    public bool IsNavigationTarget(NavigationContext navigationContext) => false;

    public void OnNavigatedFrom(NavigationContext navigationContext)
    {
        StopWatcher();
        SaveExpansionStateNow();
    }

    /// <summary>只有 Excel 表才该交给 ImportTestCase*Excel;产品用例是 TestCase JSON.</summary>
    private static bool IsSpreadsheet(string? path)
    {
        var ext = Path.GetExtension(path ?? string.Empty);
        return ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".xls", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// ★ 2026-11-15:选中一个既不是产品格式,也不是 Excel 表的文件时给可见提示.
    /// 旧行为是把它塞进 Excel 导入器 → 返回 null → 空引用崩溃(用户无反馈).
    /// 典型来源:所需生成工具没挂载时,模型手写了一段自定义 JSON 冒充用例产物.
    /// </summary>
    private void ReportUnsupportedCaseFile(string? filePath, string kind)
    {
        LogService.Instance.AddLog("Explorer",
            $"无法打开{kind}：{filePath} 不是产品可识别的格式，也不是 .xlsx/.xls 表格", "error");
        _ea.Notify($"无法打开{kind}",
            "该文件格式不被识别（需要产品用例格式或 Excel 表）。请用生成工具产出，或先询问用户如何处理。",
            NotificationType.Error);
    }

    #endregion
}
