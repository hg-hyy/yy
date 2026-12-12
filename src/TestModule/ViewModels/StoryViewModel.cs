using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Microsoft.Win32;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using Tools.Services;

namespace TestModule.ViewModels;


public class StoryViewModel : BindableBase
{

    public IEnumerable<StoryCategory> AllCategories => Enum.GetValues(typeof(StoryCategory)).Cast<StoryCategory>();

    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand OpenStoyCommand { get; }
    public DelegateCommand ToggleDetailCommand { get; }
    public DelegateCommand RefreshProductsCommand { get; }
    public DelegateCommand SyncStoriesCommand { get; }
    public DelegateCommand SaveCommand { get; }
    public DelegateCommand PushToZenTaoCommand { get; }
    public DelegateCommand AddCommand { get; }

    public DelegateCommand<StoryAnalysisItem> ToggleEditModeCommand { get; }
    public DelegateCommand<StoryAnalysisItem> SaveEditCommand { get; }

    public DelegateCommand<string> CopyMessageCommand { get; }


    // 新增：AI 分析相关命令
    public DelegateCommand<StoryAnalysisItem> AnalyzeSingleCommand { get; }
    public DelegateCommand AnalyzeAllCommand { get; }
    public DelegateCommand ClearAnalysisListCommand { get; }
    public DelegateCommand<ZenDaoStory> ToggleAnalysisSelectionCommand { get; }

    private readonly IZenTaoService _zenTaoService;

    private readonly IStorageService _storageService;

    private readonly IEventAggregator _ea;
    private readonly IAgentFactory _agentFactory; // 注入 AI 工厂

    #region ctor
    public StoryViewModel(IZenTaoService zenTaoService,
        IStorageService storageService,
        IEventAggregator eventAggregator,
        IAgentFactory agentFactory
        )
    {
        _zenTaoService = zenTaoService;
        _storageService = storageService;
        _ea = eventAggregator;
        _agentFactory = agentFactory;

        //初始化模板
        InitTemplates();

        // 先初始化空集合，保证绑定与搜索在同数据到达前也能正常工作
        Products = new ObservableCollection<ZenDaoProduct>();
        Stories = new ObservableCollection<ZenDaoStory>();

        ExportToMarkdownCommand = new DelegateCommand(OnExportToMarkdown);
        ToggleSelectAllExportCommand = new DelegateCommand(OnToggleSelectAllExport);

        OpenStoyCommand = new DelegateCommand(OnToggleStayPanel);
        ToggleDetailCommand = new DelegateCommand(OnToggleDetailPanel);

        // 初始化命令
        RefreshCommand = new DelegateCommand(async () => await RefreshSelectedStoryAsync(), () => SelectedStory != null)
            .ObservesProperty(() => SelectedStory);

        RefreshProductsCommand = new DelegateCommand(async () => await LoadProductsAsync());

        SyncStoriesCommand = new DelegateCommand(async () => await LoadStoriesAsync(SelectedProduct), () => SelectedProduct != null)
            .ObservesProperty(() => SelectedProduct);

        SaveCommand = new DelegateCommand(OnSave);

        PushToZenTaoCommand = new DelegateCommand(OnPushToZenTao, () => SelectedStory != null)
            .ObservesProperty(() => SelectedStory);

        AddCommand = new DelegateCommand(OnAddStory, () => SelectedProduct != null)
            .ObservesProperty(() => SelectedProduct);


        CopyMessageCommand = new DelegateCommand<string>(OnCopyMessage);

        // 切换编辑/预览模式命令
        ToggleEditModeCommand = new DelegateCommand<StoryAnalysisItem>(item =>
        {
            if (item != null)
            {
                item.IsEditingAi = !item.IsEditingAi;
            }
        });


        SaveEditCommand = new DelegateCommand<StoryAnalysisItem>(item =>
        {
            if (item == null) return;
            item.IsEditingAi = false; // 退出编辑模式，切回 Markdown 渲染预览

            // 使用隔离的方法持久化 AI 内容
            _storageService.SaveAiAnalysis(item.Story.Id, item.Story.Title, item.AiAnalysis, SelectedTemplate?.Name ?? "默认模板");

            // 更新状态徽章标记
            item.Story.HasLocalAiCache = true;

            LogService.Instance.AddLog("StoryView", $"需求 #{item.Story.Id} AI 分析内容已保存成功。", "success");
        });

        // AI 命令绑定
        AnalyzeSingleCommand = new DelegateCommand<StoryAnalysisItem>(async (item) => await RunStoryAnalysisAsync(item));
        AnalyzeAllCommand = new DelegateCommand(async () => await RunAllStoriesAnalysisAsync());
        ClearAnalysisListCommand = new DelegateCommand(OnClearAnalysisList);
        ToggleAnalysisSelectionCommand = new DelegateCommand<ZenDaoStory>(OnToggleAnalysisSelection);

        // 订阅 Word 导入事件
        _ea.GetEvent<ImportWordStoriesEvent>().Subscribe(OnImportWordStories);

        _ea.GetEvent<SelectedStoyEvent>().Subscribe(OnSelectedZenDaoStory);

        // 初始加载
        _ = LoadProductsAsync();

    }

    #endregion

    #region 需求列表面板

    private const double DefaultWidth = 300;

    private double _lastStoryWidth = DefaultWidth;

    private bool _isStoryOpen = true;
    public bool IsStoryOpen
    {
        get => _isStoryOpen;
        set => SetProperty(ref _isStoryOpen, value);
    }


    private GridLength _storyPanelWith = new GridLength(DefaultWidth);
    public GridLength StoryPanelWith
    {
        get => _storyPanelWith;
        set
        {
            if (value.Value > 0) _lastStoryWidth = value.Value;
            if (SetProperty(ref _storyPanelWith, value))
            {
                // 拖拽分隔条同样会改变列宽，这里同步开合状态，避免按钮状态与界面不一致
                var open = value.Value > 0;
                if (_isStoryOpen != open)
                    SetProperty(ref _isStoryOpen, open, nameof(IsStoryOpen));
            }
        }
    }

    public void OnToggleStayPanel()
    {
        StoryPanelWith = IsStoryOpen ? new GridLength(0) : new GridLength(_lastStoryWidth);
    }
    #endregion

    #region 需求详细面板

    private double _lastDetailWidth = DefaultWidth;

    private bool _isDetailOpen = false;
    public bool IsDetailOpen
    {
        get => _isDetailOpen;
        set => SetProperty(ref _isDetailOpen, value);
    }


    private GridLength _detailPanelWith = new GridLength(0);
    public GridLength DetailPanelWith
    {
        get => _detailPanelWith;
        set
        {
            if (value.Value > 0) _lastDetailWidth = value.Value;
            if (SetProperty(ref _detailPanelWith, value))
            {
                var open = value.Value > 0;
                if (_isDetailOpen != open)
                    SetProperty(ref _isDetailOpen, open, nameof(IsDetailOpen));
            }
        }
    }

    public void OnToggleDetailPanel()
    {
        DetailPanelWith = IsDetailOpen ? new GridLength(0) : new GridLength(_lastDetailWidth);
    }
    #endregion

    #region 属性

    private ObservableCollection<ZenDaoProduct> _products;
    public ObservableCollection<ZenDaoProduct> Products
    {
        get => _products;
        set => SetProperty(ref _products, value);
    }

    private ZenDaoProduct _selectedProduct;
    public ZenDaoProduct SelectedProduct
    {
        get => _selectedProduct;
        set
        {
            if (!SetProperty(ref _selectedProduct, value)) return;

            // 切换/清空产品时先清掉上一个产品的需求，避免加载失败后仍显示旧产品的数据
            Stories = new ObservableCollection<ZenDaoStory>();
            SelectedStory = null;

            if (value == null) return;

            // 切换产品即记住选择，重启后仍回到这个产品；名称与 ID 一起存，断网时也认得
            var config = _storageService.ConfigModel.ZenTaoConfig;
            if (config != null &&
                (config.ProductId != value.Id ||
                 !string.Equals(config.ProductName, value.Name, StringComparison.Ordinal)))
            {
                config.ProductId = value.Id;
                config.ProductName = value.Name ?? string.Empty;
                _storageService.SaveAppConfig("禅道");
            }

            _ = LoadStoriesAsync(value);
        }
    }

    private ObservableCollection<ZenDaoStory> _stories;
    public ObservableCollection<ZenDaoStory> Stories
    {
        get => _stories;
        set
        {
            if (SetProperty(ref _stories, value))
            {
                // 初始化 CollectionView 支持即时过滤
                StoriesView = CollectionViewSource.GetDefaultView(_stories);
                StoriesView.Filter = FilterStory;
            }
        }
    }

    private ZenDaoStory _selectedStory;
    public ZenDaoStory SelectedStory
    {
        get => _selectedStory;
        set
        {
            if (SetProperty(ref _selectedStory, value))
            {
                LoadStoryDetailAsync(value);
            }
        }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    private int _productsRequestId;
    private int _storiesRequestId;
    private int _detailRequestId;

    /// <summary>从资源树/Word 导入打开的需求，待产品列表加载完成后重新定位选中。</summary>
    private ZenDaoStory _pendingStory;

    private bool _isPushing;

    #endregion

    #region 方法


    private void OnCopyMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            LogService.Instance.AddLog("StoryView", "复制失败：内容为空", "warning");
            return;
        }

        try
        {
            // 写入系统剪贴板
            System.Windows.Clipboard.SetText(text);
            LogService.Instance.AddLog("StoryView", "已复制分析结果到剪贴板！", "success");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StoryView", $"剪贴板访问异常: {ex.Message}", "error");
        }
    }

    private async void LoadStoryDetailAsync(ZenDaoStory story)
    {
        if (story == null) return;

        // 如果 Spec 已经有内容，说明是本地打开的完整版或缓存，不必再拉详情
        if (!string.IsNullOrEmpty(story.Spec)) return;

        var requestId = ++_detailRequestId;
        try
        {
            var detail = await _zenTaoService.GetStoryAsync(story.Id);

            // 请求期间用户可能已切换到别的需求，丢弃过期结果
            if (requestId != _detailRequestId) return;

            if (detail != null && detail.Id > 0)
            {
                // 必须写回发起请求的那个对象，而不是当前 SelectedStory
                UpdateStoryDetail(story, detail);
            }
            else
            {
                LogService.Instance.AddLog("StoryView", $"需求 #{story.Id} 详情获取失败（可能已删除或无权限）", "warning");
            }
        }
        catch (Exception ex)
        {
            if (requestId == _detailRequestId)
                LogService.Instance.AddLog("StoryView", $"需求 #{story.Id} 详情加载异常: {ex.Message}", "error");
        }
    }


    private void UpdateStoryDetail(ZenDaoStory target, ZenDaoStory source)
    {
        if (target == null || source == null) return;

        // 同步列表接口缺失的关键字段，绑定会自动刷新
        target.Title = source.Title ?? target.Title;
        target.Spec = source.Spec ?? target.Spec;
        target.Verify = source.Verify ?? target.Verify;

        target.OpenedBy = source.OpenedBy ?? target.OpenedBy;
        target.AssignedTo = source.AssignedTo ?? target.AssignedTo;
        target.OpenedDate = source.OpenedDate ?? target.OpenedDate;
        target.AssignedDate = source.AssignedDate ?? target.AssignedDate;
        target.LastEditedBy = source.LastEditedBy ?? target.LastEditedBy;
        target.LastEditedDate = source.LastEditedDate ?? target.LastEditedDate;
    }

    private void OnSelectedZenDaoStory(StoryNavParams navParams)
    {
        var story = navParams?.Story;
        if (story == null) return;

        SelectedViewIndex = 0;

        var targetProduct = Products?.FirstOrDefault(p => p.Id == story.Product);
        if (targetProduct != null && !ReferenceEquals(targetProduct, SelectedProduct))
        {
            // 先切换产品，待需求列表加载完成后由 _pendingStory 重新定位
            _pendingStory = story;
            SelectedProduct = targetProduct;
            return;
        }

        var existing = Stories?.FirstOrDefault(s => s.Id == story.Id);
        if (existing != null)
        {
            SelectedStory = existing;
            return;
        }

        // 服务器列表尚未加载（或这是资源树里的本地草稿），先放入列表以便正常选中
        _pendingStory = story;
        if (Stories == null) Stories = new ObservableCollection<ZenDaoStory>();
        Stories.Add(story);
        SelectedStory = story;
    }

    private async Task LoadProductsAsync()
    {
        var requestId = ++_productsRequestId;
        IsBusy = true;
        try
        {
            var list = await _zenTaoService.GetProductsAsync();
            if (requestId != _productsRequestId) return;

            Products = new ObservableCollection<ZenDaoProduct>(list);
            PersistProductMap(list);

            if (list.Count == 0)
            {
                SelectedProduct = null;
                LogService.Instance.AddLog("StoryView",
                    "未获取到产品列表，请先在禅道配置中完成连接测试并确认账号权限。", "warning");
                return;
            }

            // 从资源树点开某条需求时，优先定位到它所属的产品
            var pid = _pendingStory != null && _pendingStory.Product > 0
                ? _pendingStory.Product
                : _storageService.ConfigModel.ZenTaoConfig?.ProductId ?? 0;
            var target = Products.FirstOrDefault(p => p.Id == pid) ?? Products[0];
            SelectedProduct = target; // 配置的产品不存在时回退到第一个，避免整页空白
            if (target.Id != pid)
                LogService.Instance.AddLog("StoryView", $"配置的产品 #{pid} 不存在，已切换到 [{target.Name}]", "warning");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StoryView", $"加载产品列表异常: {ex.Message}", "error");
        }
        finally
        {
            if (requestId == _productsRequestId) IsBusy = false;
        }
    }

    /// <summary>缓存禅道产品 ID→名称：TestStudio 用名称展示，调接口时仍用 ID。</summary>
    private void PersistProductMap(IReadOnlyList<ZenDaoProduct> list)
    {
        var config = _storageService.ConfigModel.ZenTaoConfig;
        if (config == null) return;

        var map = list
            .Where(p => p.Id > 0 && !string.IsNullOrWhiteSpace(p.Name))
            .GroupBy(p => p.Id)
            .ToDictionary(g => g.Key, g => g.First().Name);

        if (SameProductMap(config.ProductMap, map)) return;

        config.ProductMap = map;
        _storageService.SaveAppConfig("禅道");
    }

    private static bool SameProductMap(Dictionary<int, string> left, Dictionary<int, string> right)
    {
        if (left == null || left.Count != right.Count) return false;
        foreach (var item in right)
        {
            if (!left.TryGetValue(item.Key, out var name) ||
                !string.Equals(name, item.Value, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private async Task LoadStoriesAsync(ZenDaoProduct product)
    {
        if (product == null) return;

        var requestId = ++_storiesRequestId;
        IsBusy = true;
        try
        {
            LogService.Instance.AddLog("StoryView", $"正在加载产品 [{product.Name}] 的需求...");
            var list = await _zenTaoService.GetStoriesAsync(product.Id) ?? new List<ZenDaoStory>();

            // 请求期间切换了产品或再次同步，丢弃过期结果，避免张冠李戴
            if (requestId != _storiesRequestId || !ReferenceEquals(SelectedProduct, product)) return;

            // 合并本地保存过、但禅道列表里没有的需求（本地草稿）
            var merged = new List<ZenDaoStory>(list);
            var ids = list.Select(s => s.Id).ToHashSet();
            foreach (var local in _storageService.GetStorys())
            {
                if (local == null || local.Id <= 0 || string.IsNullOrWhiteSpace(local.Title)) continue;
                if (local.Product != product.Id || ids.Contains(local.Id)) continue;
                merged.Add(local);
                ids.Add(local.Id);
            }

            var previousId = SelectedStory?.Id;
            var collection = new ObservableCollection<ZenDaoStory>(merged);

            var cachedIds = _storageService.LoadAll().Keys.ToHashSet();
            foreach (var s in collection)
                s.HasLocalAiCache = cachedIds.Contains(s.Id); // 已分析过的打上标记

            Stories = collection;

            if (_pendingStory != null)
            {
                var pending = _pendingStory;
                _pendingStory = null;
                var match = collection.FirstOrDefault(s => s.Id == pending.Id);
                if (match == null)
                {
                    // 资源树里的本地草稿/离线需求不在服务端列表中，补入列表以保持选中态
                    collection.Add(pending);
                    match = pending;
                }
                SelectedStory = match;
                SelectedViewIndex = 0;
            }
            else
            {
                SelectedStory = previousId != null
                    ? collection.FirstOrDefault(s => s.Id == previousId)
                    : null;
            }

            if (merged.Count == 0)
                LogService.Instance.AddLog("StoryView", $"产品 [{product.Name}] 下没有需求。", "warning");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StoryView", $"加载需求列表异常: {ex.Message}", "error");
        }
        finally
        {
            if (requestId == _storiesRequestId) IsBusy = false;
        }
    }

    private async Task RefreshSelectedStoryAsync()
    {
        var story = SelectedStory;
        if (story == null) return;

        try
        {
            var detail = await _zenTaoService.GetStoryAsync(story.Id);
            if (!ReferenceEquals(SelectedStory, story)) return;

            if (detail != null && detail.Id > 0)
                UpdateStoryDetail(story, detail);
            else
                LogService.Instance.AddLog("StoryView", $"需求 #{story.Id} 刷新失败（可能已删除或无权限）", "warning");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StoryView", $"刷新需求异常: {ex.Message}", "error");
        }
    }

    private void OnAddStory()
    {
        if (SelectedProduct == null)
        {
            LogService.Instance.AddLog("StoryView", "请先选择所属产品再新建需求。", "warning");
            return;
        }

        var maxLoadedId = Stories != null && Stories.Count > 0 ? Stories.Max(s => s.Id) : 0;
        int newId = Math.Max(Math.Max(_storageService.ConfigModel.NextStoryId, maxLoadedId + 1), 1);

        var story = new ZenDaoStory
        {
            Id = newId,
            Title = "新需求" + newId,
            Product = SelectedProduct.Id,
            Spec = "这里填入需求描述",
            Verify = "这里填入验收信息",
            Type = nameof(TestType.Functional),
            Pri = 3,
            Status = StoryStatus.Draft,
            OpenedBy = _storageService.ConfigModel.ZenTaoConfig?.ZenDaoUser,
            OpenedDate = DateTime.Now,
            AssignedTo = _storageService.ConfigModel.ZenTaoConfig?.ZenDaoUser,
            AssignedDate = DateTime.Now

        };

        // 立即更新配置中的计数器并保存，防止下次获取到重复的
        _storageService.ConfigModel.NextStoryId = newId + 1;
        _storageService.SaveAppConfig();

        // 必须加入列表，否则 ListBox 无法选中，看起来像“点了没反应”
        Stories ??= new ObservableCollection<ZenDaoStory>();
        Stories.Add(story);
        SelectedStory = story;
        SelectedViewIndex = 0;

        LogService.Instance.AddLog("StoryView", $"已新建本地需求草稿 #{newId}，编辑后点击“本地保存”。", "info");
    }

    private void OnSave()
    {
        if (SelectedStory == null) return;

        try
        {
            _storageService.SaveZenDaoStory(SelectedStory);

            if (Stories != null && !Stories.Any(s => s.Id == SelectedStory.Id))
                Stories.Add(SelectedStory);

            LogService.Instance.AddLog("StoryView", $"需求已保存到本地: {SelectedStory.Title}", "success");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StoryView", $"本地保存失败: {ex.Message}", "error");
        }
    }

    private async void OnPushToZenTao()
    {
        if (SelectedStory == null || SelectedProduct == null || _isPushing) return;

        var story = SelectedStory;
        var product = SelectedProduct;

        _isPushing = true;
        LogService.Instance.AddLog("StoryView", $"正在推送需求 #{story.Id} 到禅道...");
        try
        {
            var result = await _zenTaoService.CreateStoryAsync(product.Id, story) ?? string.Empty;

            if (result.Contains("成功"))
            {
                // 已同步到禅道：删除本地草稿并按服务端数据刷新，避免列表里出现本地/服务端两份
                _storageService.DeleteStory(story.Id);
                LogService.Instance.AddLog("StoryView", $"需求 [{story.Title}] 推送成功", "success");

                var pushedTitle = story.Title;
                await LoadStoriesAsync(product);
                SelectedStory = Stories?.FirstOrDefault(s =>
                    string.Equals(s.Title, pushedTitle, StringComparison.OrdinalIgnoreCase)) ?? SelectedStory;
            }
            else if (result.Contains("已存在"))
                LogService.Instance.AddLog("StoryView", $"需求 [{story.Title}] 已存在于禅道，未重复创建", "warning");
            else
                LogService.Instance.AddLog("StoryView", $"需求 [{story.Title}] 推送失败: {result}", "error");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StoryView", $"推送异常: {ex.Message}", "error");
        }
        finally
        {
            _isPushing = false;
        }
    }

    #endregion

    #region 搜索过滤与集合

    private string _searchText;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                StoriesView?.Refresh();
            }
        }
    }



    private ICollectionView _storiesView;
    public ICollectionView StoriesView
    {
        get => _storiesView;
        private set => SetProperty(ref _storiesView, value);
    }

    private bool FilterStory(object obj)
    {
        if (obj is not ZenDaoStory story) return false;
        if (string.IsNullOrWhiteSpace(SearchText)) return true;

        var keyword = SearchText.Trim();
        return (story.Title != null && story.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            || story.Id.ToString().Contains(keyword);
    }

    #endregion

    #region 需求分析页面相关

    // 视图切换：0 为详情页，1 为需求分析页
    private int _selectedViewIndex = 0;
    public int SelectedViewIndex
    {
        get => _selectedViewIndex;
        set => SetProperty(ref _selectedViewIndex, value);
    }

    // 需求分析列表集合
    public ObservableCollection<StoryAnalysisItem> AnalysisStories { get; } = new();

    private void OnToggleAnalysisSelection(ZenDaoStory story)
    {
        if (story == null) return;

        var existing = AnalysisStories.FirstOrDefault(x => x.Story.Id == story.Id);
        if (story.IsSelectedForAnalysis)
        {
            if (existing == null)
            {
                var newItem = new StoryAnalysisItem { Story = story };

                var localCache = _storageService.LoadAll();
                if (localCache.TryGetValue(story.Id, out var record))
                {
                    // 各归各路，互不串扰
                    newItem.AiAnalysis = record.AiAnalysis;
                    newItem.ImportedAnalysis = record.ImportedAnalysis;
                    newItem.IsExpanded = false;
                }

                AnalysisStories.Add(newItem);
            }
        }
        else
        {
            if (existing != null)
            {
                AnalysisStories.Remove(existing);
            }
        }
    }

    private void OnClearAnalysisList()
    {
        foreach (var item in AnalysisStories)
        {
            item.Story.IsSelectedForAnalysis = false;
        }
        AnalysisStories.Clear();
    }

    /// <summary>
    /// 一键批量分析全部选中需求
    /// </summary>
    private async Task RunAllStoriesAnalysisAsync()
    {
        foreach (var item in AnalysisStories)
        {
            await RunStoryAnalysisAsync(item);
        }
    }

    #endregion

    #region 需求分析与模板扩展

    public ObservableCollection<AnalysisTemplate> Templates { get; } = new();

    private AnalysisTemplate _selectedTemplate;
    public AnalysisTemplate SelectedTemplate
    {
        get => _selectedTemplate;
        set => SetProperty(ref _selectedTemplate, value);
    }

    // 导出与全选命令
    public DelegateCommand ExportToMarkdownCommand { get; }
    public DelegateCommand ToggleSelectAllExportCommand { get; }

    private void InitTemplates()
    {
        Templates.Add(new AnalysisTemplate
        {
            Name = "需求分析模板",
            PromptInstruction =
                "你是一位资深系统架构师。你必须严格按照以下结构输出需求分析结果：\n" +
                "### 1）需求背景\n" +
                "- **提出角色**：需求的提出人及面向的角色。\n" +
                "- **应用场景**：系统在何种业务上下文、触发条件或操作路径下使用。\n" +
                "- **核心价值**：直接带来的业务价值与后续决策支撑。\n\n" +
                "### 2）技术可行性\n" +
                "- **技术实现**：推荐的前后端通信机制与架构实现方案。\n" +
                "- **性能影响**：高频写入、并发、网络传输及前端防抖优化评估。\n\n" +
                "### 3）系统关联性\n" +
                "- 024 系统构成不需要调整。\n\n" +
                "### 4）实现目标\n" +
                "- **实现范围**：明确本次需求实施的明确边界（包涵内容及排他内容）。\n" +
                "- **达成标准**：交付与验收的核心度量准则（字段精度、查询切片维度等）。\n\n" +
                "【输出要求】：严禁输出任何客套话。第一行必须直接输出“### 1）需求背景”！"
        });

        SelectedTemplate = Templates.First();
    }


    private async Task RunStoryAnalysisAsync(StoryAnalysisItem item)
    {
        if (item == null || item.IsAnalyzing) return;

        item.IsAnalyzing = true;
        item.IsExpanded = true;
        item.AiAnalysis = "AI 正在按照指定模板深度分析中，请稍候...";

        try
        {
            if (string.IsNullOrEmpty(item.Story.Spec))
            {
                var fullStory = await _zenTaoService.GetStoryAsync(item.Story.Id);
                UpdateStoryDetail(item.Story, fullStory);
            }

            var promptInstruction = SelectedTemplate?.PromptInstruction ?? "请全面分析以下需求。";
            var agent = _agentFactory.CreateGeneralAgent("StoryAnalyzer", promptInstruction);

            // 如果左侧有 Word 导入的分析，可以一并喂给 AI 进行升级补充！
            string extraContext = !string.IsNullOrEmpty(item.ImportedAnalysis)
                ? $"\n【原Word文档分析参考】:\n{item.ImportedAnalysis}"
                : "";

            string userPrompt = $"【需求 ID】: #{item.Story.Id}\n" +
                                $"【需求标题】: {item.Story.Title}\n" +
                                $"【需求描述】: {item.Story.PlainSpec}\n" +
                                $"【验收标准】: {item.Story.PlainVerify}{extraContext}";

            var result = await agent.SendAsync(userPrompt);
            var cleaned = CleanAiOutput(result);

            if (string.IsNullOrWhiteSpace(cleaned))
            {
                item.AiAnalysis = "分析失败: AI 未返回有效内容";
                LogService.Instance.AddLog("StoryView", $"需求 #{item.Story.Id} AI 分析未返回有效内容", "warning");
                return;
            }

            // 填充到右侧 AI 分析（显示与落盘保持一致，避免下次加载又出现客套话）
            item.AiAnalysis = cleaned;
            item.Story.HasLocalAiCache = true;

            // 落地保存 AI 分析
            _storageService.SaveAiAnalysis(item.Story.Id, item.Story.Title, cleaned, SelectedTemplate?.Name ?? "AI深度分析");
        }
        catch (Exception ex)
        {
            item.AiAnalysis = $"分析失败: {ex.Message}";
            LogService.Instance.AddLog("StoryView", $"需求 #{item.Story.Id} AI 分析异常: {ex.Message}", "error");
        }
        finally
        {
            item.IsAnalyzing = false;
        }
    }

    /// <summary>
    /// 清洗 AI 输出的开场白废话与结尾客套话
    /// </summary>
    private static string CleanAiOutput(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return string.Empty;

        var text = rawText.Trim();

        // 1. 去除 AI 可能自带的外部 markdown 代码块包裹 (如 ```markdown ... ```)
        text = Regex.Replace(text, @"^```(?:markdown|md)?\r?\n", "", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\r?\n```$", "");

        // 2. 核心清洗：寻找正文起始标记
        // 匹配模式包含：以 ### 开头，或者以 1）/ 1. / (1) / 一、 开头的“需求背景”大纲
        var headerRegex = new Regex(
            @"(?m)^(?:\s*#{1,4}\s*)?(?:1\s*[\)）\.]|\(1\)|一\s*[\.、])\s*(?:需求)?背景.*$",
            RegexOptions.Compiled);

        var match = headerRegex.Match(text);
        if (match.Success)
        {
            // 直接截取从第一小节大纲开始的全部内容，前导废话全部丢弃
            text = text.Substring(match.Index).Trim();
        }
        else
        {
            // 备用兜底规则：如果没命中第一节特定词，但有 Markdown 标题 (以 # 开头)，从第一个标题开始截取
            var titleMatch = Regex.Match(text, @"(?m)^#{1,4}\s+.*$");
            if (titleMatch.Success && titleMatch.Index > 0)
            {
                text = text.Substring(titleMatch.Index).Trim();
            }
            else
            {
                // 次级兜底：过滤掉开头的常见客套行（以“好的”、“很高兴”、“作为”开头的段落）
                text = Regex.Replace(text, @"^(?:好的|没问题|作为|收到|以下是)[^\r\n]*\r?\n+", "", RegexOptions.IgnoreCase).Trim();
            }
        }

        // 3. 去除文末可能多余的客套总结语（如“希望以上分析对您有所帮助...”）
        text = Regex.Replace(text, @"\r?\n+(?:希望以上|如有其他|以上内容|祝您).*$", "", RegexOptions.IgnoreCase).Trim();

        return text;
    }

    private void OnToggleSelectAllExport()
    {
        if (!AnalysisStories.Any()) return;
        bool targetState = !AnalysisStories.All(x => x.IsSelectedForExport);
        foreach (var story in AnalysisStories)
        {
            story.IsSelectedForExport = targetState;
        }
    }

    /// <summary>
    /// 导出勾选且已分析的需求到 Markdown 文件
    /// </summary>
    private void OnExportToMarkdown()
    {
        var exportItems = AnalysisStories
            .Where(x => x.IsSelectedForExport && !string.IsNullOrWhiteSpace(x.AiAnalysis))
            .ToList();

        if (!exportItems.Any())
        {
            MessageBox.Show("请先勾选已完成 AI 分析的需求！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出需求分析报告",
            Filter = "Markdown 文件 (*.md)|*.md",
            FileName = $"需求分析报告_{DateTime.Now:yyyyMMdd_HHmmss}.md"
        };

        if (dialog.ShowDialog() == true)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# 软件需求 AI 深度分析报告");
            sb.AppendLine($"> 导出时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}  |  使用模板: {SelectedTemplate?.Name}");
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();

            // 目录索引
            sb.AppendLine("## 目录索引");
            foreach (var item in exportItems)
            {
                sb.AppendLine($"- [#{item.Story.Id} - {item.Story.Title}](#story-{item.Story.Id})");
            }
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();

            // 详情内容
            foreach (var item in exportItems)
            {
                sb.AppendLine($"<a id=\"story-{item.Story.Id}\"></a>");
                sb.AppendLine($"## #{item.Story.Id} {item.Story.Title}");
                sb.AppendLine();
                sb.AppendLine("**【原始需求描述】**");
                sb.AppendLine(string.IsNullOrWhiteSpace(item.Story.PlainSpec) ? "_无描述_" : item.Story.PlainSpec);
                sb.AppendLine();
                if (item.HasImportedAnalysis)
                {
                    sb.AppendLine("### 📄 文档原稿分析");
                    sb.AppendLine(item.ImportedAnalysis);
                    sb.AppendLine();
                }

                if (item.HasAiAnalysis)
                {
                    sb.AppendLine("### 🤖 AI 深度分析");
                    sb.AppendLine(item.AiAnalysis);
                    sb.AppendLine();
                }
                sb.AppendLine();
                sb.AppendLine("---\n");
                sb.AppendLine();
            }

            File.WriteAllText(dialog.FileName, sb.ToString(), Encoding.UTF8);
            MessageBox.Show($"成功导出 {exportItems.Count} 条需求分析至:\n{dialog.FileName}", "导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    #endregion


    /// 处理从 Word 拆解出来的需求与分析
    private void OnImportWordStories(List<ParsedStoryRequirement> parsedList)
    {
        if (parsedList == null || !parsedList.Any()) return;

        AnalysisStories.Clear();

        foreach (var parsedItem in parsedList)
        {
            var matchedStory = Stories?.FirstOrDefault(s => s.Id == parsedItem.StoryId);
            if (matchedStory == null)
            {
                matchedStory = new ZenDaoStory
                {
                    Id = parsedItem.StoryId,
                    Title = parsedItem.Title,
                    Spec = parsedItem.SpecDescription,
                    OpenedDate = DateTime.Now
                };
            }

            matchedStory.IsSelectedForAnalysis = true;

            var analysisItem = new StoryAnalysisItem
            {
                Story = matchedStory,
                IsAnalyzing = false,
                ImportedAnalysis = parsedItem.MarkdownAnalysis,
                IsExpanded = false,
                IsSelectedForExport = false
            };

            // 仅持久化导入文档内容到本地
            _storageService.SaveImportedAnalysis(matchedStory.Id, matchedStory.Title, parsedItem.MarkdownAnalysis);

            // 检查本地持久化是否真正做过 AI 分析，严禁把 Word 内容赋予 AiAnalysis
            var cachedAi = _storageService.GetAiAnalysis(matchedStory.Id);
            if (!string.IsNullOrEmpty(cachedAi))
            {
                analysisItem.AiAnalysis = cachedAi;
            }

            AnalysisStories.Add(analysisItem);
        }

        SelectedViewIndex = 1;
    }

}

public class DesignStoryViewModel : BindableBase
{
    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }


    public DesignStoryViewModel()
    {
        IsBusy = false;
    }
}