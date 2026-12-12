using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Shared.Extensions;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;

namespace TestModule.ViewModels;

public class SelectionItem : BindableBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; }
    public string Category { get; set; } // 用于分组：需求文档、模板等
    public object RawObject { get; set; } // 原始对象引用 (TestPlan, Template 等)
    public string Icon { get; set; } // 可选：对应不同类型的图标

    /// <summary>排序用的时间戳（取自 LastModifiedDate，缺失时回落 ImportOrCreatedDate）。</summary>
    public DateTime SortTime { get; set; } = DateTime.MinValue;

    /// <summary>列表右侧显示的时间文本（MM-dd HH:mm）；没有时间信息时为空串。</summary>
    public string TimeText { get; set; } = string.Empty;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public class SelectionGroup : BindableBase
{
    public string Title { get; set; } // 组标题，如“需求文档”

    /// <summary>全量项目（未过滤、未排序）——搜索与排序都以它为源。</summary>
    public List<SelectionItem> AllItems { get; } = new();

    /// <summary>界面显示的集合（过滤 + 排序后的结果）。</summary>
    public ObservableCollection<SelectionItem> Items { get; } = new();

    private SelectionItem _selectedItem;
    public SelectionItem SelectedItem
    {
        get => _selectedItem;
        set => SetProperty(ref _selectedItem, value);
    }

    public bool IsSingleSelection { get; set; } // 是否为单选类别

    /// <summary>是否参与搜索过滤（只有文档类分组参与；"生成模式""目标语言"等选项组不参与，
    /// 否则搜索会把它们过滤空，用户选不到生成模式，生成直接静默失败）。</summary>
    public bool IsSearchable { get; set; }

    public bool HasVisibleItems => Items.Count > 0;

    /// <summary>标题右侧的计数；搜索时显示"命中/总数"。</summary>
    public string CountText => AllItems.Count == Items.Count
        ? Items.Count.ToString()
        : $"{Items.Count}/{AllItems.Count}";

    public string SelectionTypeLabel => IsSingleSelection ? " [单选]" : " [多选]";

    /// <summary>重建 Items 后刷新派生属性（计数、空状态）。</summary>
    internal void NotifyItemsChanged()
    {
        RaisePropertyChanged(nameof(HasVisibleItems));
        RaisePropertyChanged(nameof(CountText));
    }
}

public class GenerationPanelViewModel : BindableBase, IDialogAware
{
    /// 动态输入字段列表（下拉选择框集合）
    public ObservableCollection<InputFieldModel> InputFields { get; } = new();

    public ObservableCollection<SelectionGroup> LeftGroups { get; set; } = new();

    public ObservableCollection<SelectionItem> SelectedItems { get; set; } = new();

    public SelectionItem RightSelected { get; set; } // 右侧选中的项

    // --- 绑定属性 ---
    private GenerationMode _currentMode;
    public GenerationMode CurrentMode
    {
        get => _currentMode;
        set => SetProperty(ref _currentMode, value);
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    private bool _isGenerateMindmap;
    public bool IsGenerateMindmap
    {
        get => _isGenerateMindmap;
        set => SetProperty(ref _isGenerateMindmap, value);
    }

    private string _addon="";
    public string Addon
    {
        get => _addon;
        set => SetProperty(ref _addon, value);
    }

    // --- 搜索 / 排序 ---

    private string _searchText = string.Empty;
    /// <summary>搜索关键字：按名称模糊匹配（不区分大小写）。空串=不过滤。</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value)) return;

            ApplyFilterAndSort();
            RaisePropertyChanged(nameof(HasSearchText));
            ClearSearchCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);

    private bool _sortByTime;
    /// <summary>按时间排序（默认最新在前）。关闭时保持资源加载的原始顺序。</summary>
    public bool SortByTime
    {
        get => _sortByTime;
        set
        {
            if (!SetProperty(ref _sortByTime, value)) return;
            ApplyFilterAndSort();
        }
    }

    private bool _sortDescending = true;
    /// <summary>时间排序方向：true=最新在前，false=最早在前。</summary>
    public bool SortDescending
    {
        get => _sortDescending;
        set
        {
            if (!SetProperty(ref _sortDescending, value)) return;

            ApplyFilterAndSort();
            RaisePropertyChanged(nameof(SortDirectionText));
        }
    }

    public string SortDirectionText => SortDescending ? "新→旧" : "旧→新";

    // --- 命令 ---
    public DelegateCommand GenerateCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand MoveRightCommand { get; }
    public DelegateCommand MoveLeftCommand { get; }
    public DelegateCommand ClearSearchCommand { get; }
    public DelegateCommand ToggleSortDirectionCommand { get; }

    #region ctor

    private readonly IStorageService _storageService;
    private readonly IStudioInterface _appContext;
    private readonly IGenerateService _generateService;
    private readonly IBackgroundTaskService _backgroundTasks;
    public GenerationPanelViewModel(
        IStudioInterface studioInterface,
        IGenerateService generateService, 
        IStorageService storageService,
        IBackgroundTaskService backgroundTasks)
    {
        _appContext = studioInterface;

        _storageService = storageService;

        _generateService = generateService;

        _backgroundTasks = backgroundTasks;

        // 只有在非忙碌状态下才允许点击生成
        GenerateCommand = new DelegateCommand(async () => await ExecuteGenerateNew(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);

        CancelCommand = new DelegateCommand(() =>
        RequestClose.Invoke(ButtonResult.Cancel));

        MoveRightCommand = new DelegateCommand(OnMoveRight);

        MoveLeftCommand = new DelegateCommand(OnMoveLeft);

        ClearSearchCommand = new DelegateCommand(() => SearchText = string.Empty, () => HasSearchText);

        ToggleSortDirectionCommand = new DelegateCommand(() => SortDescending = !SortDescending);

    }
    
    #endregion

    // --- 弹窗生命周期逻辑 ---
    private void OnMoveRight()
    {
        // 获取所有组中勾选的项
        var itemsToMove = LeftGroups.SelectMany(g => g.Items).Where(i => i.IsSelected).ToList();

        foreach (var item in itemsToMove)
        {
            MoveItemToRight(item);
        }
    }

    private void MoveItemToRight(SelectionItem item)
    {
        var targetGroup = LeftGroups.FirstOrDefault(g => g.Title == item.Category);
        if (targetGroup == null) return;

        // 如果是单选类别且右侧已存在同类
        if (targetGroup.IsSingleSelection)
        {
            var existing = SelectedItems.FirstOrDefault(x => x.Category == item.Category);
            if (existing != null)
            {
                // 先把旧的退回左侧原组
                SelectedItems.Remove(existing);
                if (!targetGroup.AllItems.Contains(existing)) targetGroup.AllItems.Add(existing);
                targetGroup.Items.Add(existing);
                existing.IsSelected = false;
            }
        }

        // 添加新的到右侧
        SelectedItems.Add(item);
        targetGroup.Items.Remove(item);
        // ★ AllItems 也要同步移除：否则改搜索词重建列表时，已选到右侧的项会重新出现在左边
        targetGroup.AllItems.Remove(item);
        targetGroup.NotifyItemsChanged();
        item.IsSelected = false;
    }

    // 命令：退回左侧
    private void OnMoveLeft()
    {
        var itemsToReturn = SelectedItems.Where(i => i.IsSelected).ToList();

        foreach (var item in itemsToReturn)
        {
            var targetGroup = LeftGroups.FirstOrDefault(g => g.Title == item.Category);
            if (targetGroup != null)
            {
                if (!targetGroup.AllItems.Contains(item)) targetGroup.AllItems.Add(item);
                SelectedItems.Remove(item);
                item.IsSelected = false;
            }
        }

        // 退回后按当前搜索词/排序重建左列表（退回的项若被搜索词过滤掉就暂时不显示，但仍在 AllItems 里）
        ApplyFilterAndSort();
    }

    /// <summary>
    /// 按当前搜索词与排序设置重建各分组的显示集合。
    /// 搜索只作用于文档类分组（IsSearchable），"生成模式""目标语言"等选项组永远保持完整。
    /// </summary>
    private void ApplyFilterAndSort()
    {
        var keyword = SearchText?.Trim() ?? string.Empty;

        foreach (var group in LeftGroups)
        {
            IEnumerable<SelectionItem> query = group.AllItems;

            if (group.IsSearchable && keyword.Length > 0)
            {
                query = query.Where(i =>
                    (!string.IsNullOrEmpty(i.Name) && i.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(i.TimeText) && i.TimeText.Contains(keyword, StringComparison.OrdinalIgnoreCase)));
            }

            // OrderBy 是稳定排序：没有时间信息的项（选项组）保持原有顺序
            if (SortByTime)
            {
                query = SortDescending
                    ? query.OrderByDescending(i => i.SortTime)
                    : query.OrderBy(i => i.SortTime);
            }

            var visible = query.ToList();

            group.Items.Clear();
            foreach (var item in visible)
                group.Items.Add(item);

            group.NotifyItemsChanged();
        }
    }

    /// <summary>从模型取排序时间：优先 LastModifiedDate，缺失时回落 ImportOrCreatedDate。</summary>
    private static (DateTime Time, string Text) ResolveTime(object raw)
    {
        DateTime? time = null;

        if (raw is TestBase tb)
        {
            if (tb.LastModifiedDate != default) time = tb.LastModifiedDate;
            else if (!string.IsNullOrWhiteSpace(tb.ImportOrCreatedDate) &&
                     DateTime.TryParse(tb.ImportOrCreatedDate, out var parsed))
                time = parsed;
        }

        return time is null
            ? (DateTime.MinValue, string.Empty)
            : (time.Value, time.Value.ToString("MM-dd HH:mm"));
    }

    /// 根据模式初始化不同的表单字段
    private void InitializeForm(GenerationMode mode)
    {
        InputFields.Clear();
        LeftGroups.Clear();
        SelectedItems.Clear();

        SelectedTestType = TestType.Functional;

        switch (mode)
        {
            case GenerationMode.TestPlan:
                Title = "GENERATE TEST PLAN";
                CreateGroup("需求文档", _storageService.GetPRDocuments());
                CreateGroup("设计文档", _storageService.GetDSDocuments());
                CreateGroup("测试类型", TestTypeOptions, isSingle: true);
                SelectDefaultTestType();
                break;

            case GenerationMode.TestMindmap:
                Title = "GENERATE TEST Mindmap";
                CreateGroup("测试方案", _storageService.GetTestPlans(), isSingle: true);
                break;

            case GenerationMode.TestCase:
                Title = "GENERATE TEST CASES";
                CreateGroup("测试方案", _storageService.GetTestPlans(), isSingle: true);
                CreateGroup("测试用例模板", _storageService.GetTestCaseTemplates(), isSingle: true);
                break;


            case GenerationMode.TestReport:
                Title = "GENERATE TEST REPORT";
                CreateGroup("测试方案", _storageService.GetTestPlans(), isSingle: true);
                CreateGroup("测试类型", TestTypeOptions, isSingle: true);
                SelectDefaultTestType();
                CreateGroup("测试用例结果", _storageService.GetRunnedTestCases());
                break;

            case GenerationMode.TestApi:
                Title = "GENERATE API INTERFACES";
                CreateGroup("设计文档", _storageService.GetDSDocuments());
                break;

            case GenerationMode.TestSmock:
                Title = "GENERATE SMOKE TESTCASES";
                CreateGroup("设计文档", _storageService.GetDSDocuments());
                CreateGroup("测试用例模板", _storageService.GetTestCaseTemplates(), isSingle: true);
                break;

            case GenerationMode.TestScenario:
                Title = "GENERATE SCENARIO TESTCASES";
                CreateGroup("需求文档", _storageService.GetPRDocuments());
                break;

            case GenerationMode.TestFlow:
                Title = "GENERATE SCENARIO TESTFLOWS";
                CreateGroup("需求文档", _storageService.GetPRDocuments());
                CreateGroup("设计文档", _storageService.GetDSDocuments());

                // 新增：Gherkin/Feature 文件选择（可选，单选）
                // ScenarioModel 已经支持 .feature 文件，Content 里存有原始 Gherkin 文本
                var gherkinScenarios = _storageService.GetScenarios()
                    .Where(s => !string.IsNullOrWhiteSpace(s.Content))
                    .ToList();

                if (gherkinScenarios.Any())
                    CreateGroup("Gherkin文件", gherkinScenarios, isSingle: true);

                var flowModes = new List<ScenarioMode>
                    {
                        new ScenarioMode { Name = "自然语言描述 (Standard)", Mode = "desc" },
                        new ScenarioMode { Name = "Gherkin 行为驱动 (BDD)", Mode = "gherkin" },
                    };
                CreateGroup("生成模式", flowModes, isSingle: true);
                break;

            case GenerationMode.TestScript:
                Title = "GENERATE AUTOMATION SCRIPTS";
                CreateGroup("需求文档", _storageService.GetPRDocuments(), isSingle: false);

                //CreateGroup("设计文档", _localStorageService.GetDSDocuments(), isSingle: false);

                var languages = new List<ScriptLanguageOption>
                {
                    new ScriptLanguageOption { Name = "Python", Extension = ".py", LanguageEnum = ScriptLanguage.Python },
                    new ScriptLanguageOption { Name = "JavaScript", Extension = ".js", LanguageEnum = ScriptLanguage.JavaScript },
                };
                CreateGroup("目标语言", languages, isSingle: true);
                break;
        }
    }

    /// <summary>参与搜索过滤的文档类分组（选项组如"生成模式""目标语言"不在其中）。</summary>
    private static readonly HashSet<string> SearchableCategories = new(StringComparer.Ordinal)
    {
        "需求文档", "设计文档", "测试方案",
        "测试用例模板", "测试用例结果",
        "Gherkin文件", "Gherkin 文件",
    };

    /// <summary>
    /// 「测试类型」选项（2026-11-04）：四类方案/报告的章节结构不同，生成前必须明确是哪一类。
    /// <see cref="CreateGroup"/> 用 dynamic 取 <c>Name</c> 显示，所以这里必须有 public Name。
    /// </summary>
    public sealed record TestTypeOption(TestType Type, string Name);

    private static readonly TestTypeOption[] TestTypeOptions =
    [
        new(TestType.Functional, "功能测试"),
        new(TestType.Stability, "稳定性测试"),
        new(TestType.Performance, "性能测试"),
        new(TestType.Safety, "安全测试"),
    ];

    private TestType _selectedTestType = TestType.Functional;
    /// <summary>本次生成使用的测试类型（方案/报告两类模式才有意义）。</summary>
    public TestType SelectedTestType
    {
        get => _selectedTestType;
        private set => SetProperty(ref _selectedTestType, value);
    }

    /// <summary>
    /// 默认把「功能测试」放到右侧已选：不给默认态的话界面上四项全是空的，
    /// 用户不点也能生成，但看到的却是"没选类型"——猜不到实际走的是功能测试。
    /// </summary>
    private void SelectDefaultTestType()
    {
        var group = LeftGroups.FirstOrDefault(g => g.Title == "测试类型");
        if (group == null) return;

        var item = group.AllItems.FirstOrDefault(i => i.RawObject is TestTypeOption o && o.Type == TestType.Functional);
        if (item == null || SelectedItems.Contains(item)) return;

        group.Items.Remove(item);
        group.AllItems.Remove(item);
        group.NotifyItemsChanged();
        SelectedItems.Add(item);
    }

    private void CreateGroup(string title, IEnumerable<object> rawList, bool isSingle = false)
    {
        var group = new SelectionGroup
        {
            Title = title,
            IsSingleSelection = isSingle,
            IsSearchable = SearchableCategories.Contains(title),
        };

        foreach (var raw in rawList)
        {
            dynamic d = raw;

            var (time, timeText) = ResolveTime(raw);

            group.AllItems.Add(new SelectionItem
            {
                Name = d.Name,
                Category = title,
                RawObject = raw,
                SortTime = time,
                TimeText = timeText,
            });
        }

        LeftGroups.Add(group);

        // 建组时立刻按当前搜索词/排序填一次（搜索框里已经有字时切模式也不会错位）
        ApplyFilterAndSort();
    }

    private void SyncSelectedItemsToContext()
    {
        _appContext.Selection.Clear();

        foreach (var item in SelectedItems)
        {
            var raw = item.RawObject;
            if (raw == null) continue;

            // 根据分类分发到集合或单选属性
            switch (item.Category)
            {
                case "需求文档":
                    if (raw is PRDocument prd) _appContext.Selection.PRDocuments.Add(prd);
                    break;
                case "设计文档":
                    if (raw is DSDocument ds) _appContext.Selection.DSDocuments.Add(ds);
                    break;
                case "测试用例结果":
                    if (raw is TestCase tc) _appContext.Selection.RunnedTestCases.Add(tc);
                    break;

                // 以下是单选项，直接赋值即可
                case "测试方案":
                    _appContext.Selection.TestPlan = raw as TestPlan;
                    break;
                // ★ 2026-11-04：方案模板已下线（结构在提示词里），选择项与落库一并移除
                case "测试类型":
                    if (raw is TestTypeOption opt) SelectedTestType = opt.Type;
                    break;
                case "测试用例模板":
                    _appContext.Selection.TestCaseTemplate = raw as TestCaseTemplate;
                    break;
                case "Gherkin文件":
                    _appContext.Selection.ScenarioModel = raw as ScenarioModel;
                    break;
                case "目标语言":
                    _appContext.Selection.Language = raw as ScriptLanguageOption;
                    break;
                case "是否生成思维导图":
                    _appContext.Selection.IsGenerateMindmap = raw is true;
                    break;
                case "生成模式":
                    _appContext.Selection.Mode = raw as ScenarioMode;
                    break;
                case "附件说明":
                    _appContext.Selection.AddonContent = raw?.ToString(); // 使用 ToString() 比 as string 更稳健
                    break;
            }
        }
    }

    /// 核心生成逻辑
/*    private async Task ExecuteGenerate()
    {

        IsBusy = true;

        LogService.Instance.AddLog("GenerationPanel", $"开始生成任务: {_currentMode}", "notice");

        try
        {
            switch (_currentMode)
            {
                case GenerationMode.TestPlan:

                    var prdDoc = SelectedItems.FirstOrDefault(x => x.Category == "需求文档")?.RawObject as PRDocument;

                    var dSDocument = SelectedItems.FirstOrDefault(x => x.Category == "设计文档")?.RawObject as DSDocument;

                    var template = SelectedItems.FirstOrDefault(x => x.Category == "测试方案模板")?.RawObject as TestPlanTemplate;

                    _appContext.CurrentSelectedPRDocument = prdDoc;

                    _appContext.CurrentSelectedDSDocument = dSDocument;

                    _appContext.CurrentSelectedTestPlanTemplate = template;

                    _appContext.IsGenerateMindmap = IsGenerateMindmap;

                    LogService.Instance.AddLog("GenerationPanel", "测试方案生成任务下发成功。", "success");

                    _storageService.LogActivity(action: "执行", target: $"生成测试方案", user: "admin", status: "Success");


                    _ = _generateService.GenerateTestPlan(_appContext.CurrentProductModel);

                    break;

                case GenerationMode.TestMindmap:

                    var testPlan = SelectedItems.FirstOrDefault(x => x.Category == "测试方案")?.RawObject as TestPlan;

                    _appContext.CurrentSelectedTestPlan = testPlan;


                    LogService.Instance.AddLog("GenerationPanel", "测试思维导图生成任务下发成功。", "success");

                    _storageService.LogActivity(action: "执行", target: $"生成测试思维导图", user: "admin", status: "Success");

                    _ = _generateService.GenerateMindmap(_appContext.CurrentProductModel);

                    break;

                case GenerationMode.TestCase:

                    testPlan = SelectedItems.FirstOrDefault(x => x.Category == "测试方案")?.RawObject as TestPlan;

                    var testCaseTemplate = SelectedItems.FirstOrDefault(x => x.Category == "测试用例模板")?.RawObject as TestCaseTemplate;

                    _appContext.CurrentSelectedTestCaseTemplate = testCaseTemplate;

                    _appContext.CurrentSelectedTestPlan = testPlan;


                    LogService.Instance.AddLog("GenerationPanel", "测试用例生成任务下发成功。", "success");

                    _storageService.LogActivity(action: "执行", target: $"生成测试用例", user: "admin", status: "Success");

                    _ = _generateService.GenerateTestCase(_appContext.CurrentProductModel);

                    break;

                case GenerationMode.TestReport:

                    var testReportTemplate = SelectedItems.FirstOrDefault(x => x.Category == "测试报告模板")?.RawObject as TestReportTemplate;

                    testPlan = SelectedItems.FirstOrDefault(x => x.Category == "测试方案")?.RawObject as TestPlan;

                    var runnedTestCase = SelectedItems.FirstOrDefault(x => x.Category == "测试用例结果")?.RawObject as TestCase;

                    _appContext.CurrentSelectedTestReportTemplate = testReportTemplate;

                    _appContext.CurrentSelectedTestPlan = testPlan;

                    _appContext.CurrentSelectedRunnedTestCase = runnedTestCase;

                    LogService.Instance.AddLog("GenerationPanel", "测试报告生成任务下发成功。", "success");

                    _storageService.LogActivity(action: "执行", target: $"生成测试报告", user: "admin", status: "Success");

                    _ = _generateService.GenerateTestReport(_appContext.CurrentProductModel);

                    break;

                case GenerationMode.TestApi:

                    dSDocument = SelectedItems.FirstOrDefault(x => x.Category == "设计文档")?.RawObject as DSDocument;

                    _appContext.CurrentSelectedDSDocument = dSDocument;

                    _ = _generateService.GenerateTestApi(_appContext.CurrentProductModel);

                    break;

                case GenerationMode.TestSmock:

                    dSDocument = SelectedItems.FirstOrDefault(x => x.Category == "设计文档")?.RawObject as DSDocument;

                    _appContext.CurrentSelectedDSDocument = dSDocument;

                    testCaseTemplate = SelectedItems.FirstOrDefault(x => x.Category == "测试用例模板")?.RawObject as TestCaseTemplate;

                    _appContext.CurrentSelectedTestCaseTemplate = testCaseTemplate;

                    _storageService.LogActivity(action: "执行", target: $"生成冒烟测试用例", user: "admin", status: "Success");

                    _ = _generateService.GenerateSmokeTestCase(_appContext.CurrentProductModel);

                    break;

                case GenerationMode.TestScenario:

                    prdDoc = SelectedItems.FirstOrDefault(x => x.Category == "需求文档")?.RawObject as PRDocument;

                    _appContext.CurrentSelectedPRDocument = prdDoc;

                    _storageService.LogActivity(action: "执行", target: $"生成业务场景", user: "admin", status: "Success");

                    _ = _generateService.GenerateTestScenario(_appContext.CurrentProductModel);

                    break;

                case GenerationMode.TestFlow:
                    prdDoc = SelectedItems.FirstOrDefault(x => x.Category == "需求文档")?.RawObject as PRDocument;
                    dSDocument = SelectedItems.FirstOrDefault(x => x.Category == "设计文档")?.RawObject as DSDocument;

                    _appContext.CurrentSelectedPRDocument = prdDoc;
                    _appContext.CurrentSelectedDSDocument = dSDocument;

                    // 新增：写入选中的 Gherkin 内容
                    var gherkinItem = SelectedItems.FirstOrDefault(x => x.Category == "Gherkin 文件");
                    _appContext.CurrentGherkinContent = (gherkinItem?.RawObject as ScenarioModel)?.Content;

                    var currentMode = SelectedItems.FirstOrDefault(x => x.Category == "生成模式");
                    _appContext.CurrentMode = currentMode?.RawObject as ScenarioMode;
                    _appContext.CurrentAddon = Addon;

                    _storageService.LogActivity(action: "执行", target: "生成测试流", user: "admin", status: "Success");
                    _ = _generateService.GenerateTestFlow(_appContext.CurrentProductModel);
                    break;

                case GenerationMode.TestScript:

                    prdDoc = SelectedItems.FirstOrDefault(x => x.Category == "需求文档")?.RawObject as PRDocument;

                    var language = SelectedItems.FirstOrDefault(x => x.Category == "目标语言");

                    _appContext.CurrentSelectedPRDocument = prdDoc;

                    _appContext.CurrentSelectedLanguage = language.RawObject as ScriptLanguageOption;

                    _storageService.LogActivity(action: "执行", target: $"生成脚本", user: "admin", status: "Success");

                    _ = _generateService.GenerateAutomationScript(_appContext.CurrentProductModel);

                    break;
            }

            // 4. 关闭对话框
            RequestClose.Invoke(ButtonResult.OK);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GenerationPanel", $"生成任务下发失败: {ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
            RequestClose.Invoke(ButtonResult.OK);

        }
    }
*/
    
    private async Task ExecuteGenerateNew()
    {
        IsBusy = true;

        LogService.Instance.AddLog("GenerationPanel", $"开始生成任务: {CurrentMode}", "notice");

        try
        {
            // 核心：一键同步所有选中项到上下文
            SyncSelectedItemsToContext();

            // 统一记录日志（如果有通用的逻辑）
            string targetName = CurrentMode.GetDescription();

            _storageService.LogActivity("执行", $"生成{targetName}", "admin", "Success");

            // 核心分支：只负责分发任务
            var product = _appContext.CurrentProductModel;

            var taskContext = _appContext.Selection.Clone();

            var mode = CurrentMode;

            // ★ 生成任务登记为后台任务：对话框立刻关闭，状态栏显示进度并可随时取消。
            //   任务体在 UI 上下文中执行（与旧的 `_ = generationTask` 一致），
            //   只是多了状态/进度/取消三件事。
            _backgroundTasks.Start($"{targetName}生成", "生成", async (task, ct) =>
            {
                task.Detail = $"正在生成{targetName}…";

                var result = await DispatchGenerationAsync(mode, product, taskContext, ct);

                // 取消：交给服务标记 Cancelled，不当作失败
                if (ct.IsCancellationRequested) return;

                if (!result.IsSuccess)
                    throw new InvalidOperationException(result.Message);

                task.Progress = 100;
                task.Detail = string.IsNullOrWhiteSpace(result.Summary) ? $"{targetName}生成完成" : result.Summary;
            });

            LogService.Instance.AddLog("GenerationPanel", $"{targetName}任务下发成功。", "success");

            RequestClose.Invoke(ButtonResult.OK);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("GenerationPanel", $"生成任务下发失败: {ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
            if (!IsBusy) RequestClose.Invoke(ButtonResult.OK);
        }
    }

    /// <summary>按生成模式分发到对应服务方法（统一带上取消令牌）。</summary>
    private Task<GenerationResult> DispatchGenerationAsync(
        GenerationMode mode, ProductModel product, SelectionContext taskContext, CancellationToken ct)
    {
        return mode switch
        {
            GenerationMode.TestPlan => _generateService.GenerateTestPlan(product, taskContext, ct, SelectedTestType),
            GenerationMode.TestMindmap => _generateService.GenerateMindmap(product, taskContext, ct),
            GenerationMode.TestCase => _generateService.GenerateTestCase(product, taskContext, ct),
            GenerationMode.TestReport => _generateService.GenerateTestReport(product, taskContext, ct, SelectedTestType),
            GenerationMode.TestApi => _generateService.GenerateTestApi(product, taskContext, ct),
            GenerationMode.TestSmock => _generateService.GenerateSmokeTestCase(product, taskContext, ct),
            GenerationMode.TestScenario => _generateService.GenerateTestScenario(product, taskContext, ct),
            GenerationMode.TestFlow => _generateService.GenerateTestFlow(product, taskContext, ct),
            GenerationMode.TestScript => _generateService.GenerateAutomationScript(product, taskContext, ct),
            _ => Task.FromResult(new GenerationResult { IsSuccess = false, Message = $"不支持的生成模式: {mode}" }),
        };
    }
    
    // --- IDialogAware 接口成员 ---

    public string _title = "AI 生成配置";
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }
    public DialogCloseListener RequestClose { get; }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        // 从参数中获取生成模式
        if (parameters.TryGetValue<GenerationMode>("mode", out var mode))
        {
            CurrentMode = mode;
            InitializeForm(mode);
        }
    }
    public bool CanCloseDialog() => true;
    public void OnDialogClosed() { }
}