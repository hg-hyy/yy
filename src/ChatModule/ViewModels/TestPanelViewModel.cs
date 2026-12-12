using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Data;

namespace ChatModule.ViewModels;

public class TestPanelViewModel : BindableBase, IDialogAware
{
    public string Title => "AI配置";

    private readonly IStudioInterface _appContext;
    private readonly IEventAggregator _ea;
    public DelegateCommand<TestCaseStep> SelectStepCommand { get; }   // ← 新增
    public DelegateCommand<TestCaseItem> ToggleExpandCommand { get; }   // ← 新增
    public TestPanelViewModel(IStudioInterface studioInterface, IEventAggregator ea)
    {
        _appContext = studioInterface;
        _ea = ea;

        TestItems = _appContext.TestCaseItems;
        SelectStepCommand = new DelegateCommand<TestCaseStep>(OnSelectStep);   // ← 新增
    ToggleExpandCommand = new DelegateCommand<TestCaseItem>(OnToggleExpand);
        _testView = CollectionViewSource.GetDefaultView(TestItems);
        _testView.Filter = FilterTests;

        _ea.GetEvent<IsRunningEvent>().Subscribe(isRunning => IsRunning = isRunning);
        _ea.GetEvent<TestExecutionFinishedEvent>().Subscribe(OnExecutionFinished, ThreadOption.UIThread);
        _ea.GetEvent<TestItemStatusChangedEvent>().Subscribe(OnItemStatusChanged, ThreadOption.UIThread);
    }

    private readonly ICollectionView _testView;
    public ObservableCollection<TestCaseItem> TestItems { get; }

    /// <summary>列表实际绑定源：带搜索/状态过滤的视图（过滤后才和统计口径一致）。</summary>
    public ICollectionView TestView => _testView;

    private bool _watchingCollection;

    /// <summary>
    /// 开始盯住用例集合的增删。由视图在 Loaded 时调用 —— 面板每次 navigate 都会新建
    /// 本 VM，在构造函数里直接订阅会让旧 VM 被集合长期持有（泄漏且白刷新）。
    /// </summary>
    public void StartWatchingCollection()
    {
        if (_watchingCollection) return;
        TestItems.CollectionChanged += OnTestItemsCollectionChanged;
        _watchingCollection = true;

        // 打开面板时可能刚换过用例，先对齐一次
        OnTestItemsCollectionChanged(TestItems, null);
    }

    public void StopWatchingCollection()
    {
        if (!_watchingCollection) return;
        TestItems.CollectionChanged -= OnTestItemsCollectionChanged;
        _watchingCollection = false;
    }

    private void OnTestItemsCollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
    {
        // 换用例会把 TestCaseItems 整片清空重填：过滤视图和统计都必须重算，
        // 否则面板还停在上一份用例上（就是"列表内容不更新"）。
        _testView.Refresh();
        RefreshStats();
    }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set => SetProperty(ref _isRunning, value);
    }

    private TestCaseItem _selectedTest;
    public TestCaseItem SelectedTest
    {
        get => _selectedTest;
        set => SetProperty(ref _selectedTest, value);
    }

    // ← 新增:当前展开详情的步骤
    private TestCaseStep _selectedStep;
    public TestCaseStep SelectedStep
    {
        get => _selectedStep;
        set => SetProperty(ref _selectedStep, value);
    }


    private string _searchText;
    public string SearchText
    {
        get => _searchText;
        set { if (SetProperty(ref _searchText, value)) _testView.Refresh(); }
    }

    private StatusFilter _currentFilter = StatusFilter.All;
    public StatusFilter CurrentFilter
    {
        get => _currentFilter;
        set { if (SetProperty(ref _currentFilter, value)) _testView.Refresh(); }
    }

    // ── 聚合指标(修复 TotalCount 悬空绑定的 Bug) ──
    public int TotalCount => TestItems.Count;
    public int PassedCount => TestItems.Count(x => x.Status == TestCaseStatus.Passed);
    public int FailedCount => TestItems.Count(x => x.Status == TestCaseStatus.Failed);
    public int RunningCount => TestItems.Count(x => x.Status == TestCaseStatus.Running);
    public int BlockedCount => TestItems.Count(x =>
        x.Status == TestCaseStatus.Failed && x.RawData.TryGetValue("状态", out var s) && s?.ToString() == "Blocked");
    public int FinishedCount => PassedCount + FailedCount;

    public double PassRate => FinishedCount == 0 ? 0 : Math.Round(PassedCount * 100.0 / FinishedCount, 1);
    private void OnToggleExpand(TestCaseItem item)
    {
        if (item == null) return;
        item.IsExpanded = !item.IsExpanded;
    }

    // ← 新增:点击步骤 → 手风琴展开/收起,并同步选中所属用例
    private void OnSelectStep(TestCaseStep step)
    {
        if (step == null) return;

        // 清掉之前选中步骤的高亮(跨所有用例查找,避免残留)
        foreach (var item in TestItems)
            foreach (var s in item.TestCaseSteps)
                s.IsSelected = false;

        step.IsSelected = true;
        SelectedStep = step;

        if (step.ParentItem != null)
            SelectedTest = step.ParentItem;
    }

    public double AvgDurationSec
    {
        get
        {
            var durations = TestItems
                .Where(x => x.RawData.TryGetValue("执行耗时", out var d) && d != null)
                .Select(x => double.TryParse(x.RawData["执行耗时"].ToString().TrimEnd('s'), out var v) ? v : 0)
                .Where(v => v > 0).ToList();
            return durations.Any() ? Math.Round(durations.Average(), 1) : 0;
        }
    }

    // AI/录制/人工步骤占比,用于展示"智能化程度"
    public int AiRepairedStepCount => TestItems
        .SelectMany(x => x.TestCaseSteps)
        .Count(s => s.ExecutedBy == "ai");

    public int ManualInterventionCount => TestItems.Sum(x => x.ManualCount);

    public int BugCreatedCount => TestItems.Count(x => !string.IsNullOrEmpty(x.BugId));

    private bool FilterTests(object obj)
    {
        if (obj is not TestCaseItem item) return false;

        bool matchSearch = string.IsNullOrWhiteSpace(SearchText) ||
            item.DisplayName.Contains(SearchText, StringComparison.OrdinalIgnoreCase);

        bool matchFilter = CurrentFilter switch
        {
            StatusFilter.Passed => item.Status == TestCaseStatus.Passed,
            StatusFilter.Failed => item.Status == TestCaseStatus.Failed,
            StatusFilter.Running => item.Status == TestCaseStatus.Running,
            _ => true
        };

        return matchSearch && matchFilter;
    }

    public void RefreshStats()
    {
        RaisePropertyChanged(nameof(TotalCount));
        RaisePropertyChanged(nameof(PassedCount));
        RaisePropertyChanged(nameof(FailedCount));
        RaisePropertyChanged(nameof(RunningCount));
        RaisePropertyChanged(nameof(BlockedCount));
        RaisePropertyChanged(nameof(FinishedCount));
        RaisePropertyChanged(nameof(PassRate));
        RaisePropertyChanged(nameof(AvgDurationSec));
        RaisePropertyChanged(nameof(AiRepairedStepCount));
        RaisePropertyChanged(nameof(ManualInterventionCount));
        RaisePropertyChanged(nameof(BugCreatedCount));
    }

    private void OnExecutionFinished()
    {
        RefreshStats();
        var firstFailed = TestItems.FirstOrDefault(x => x.Status == TestCaseStatus.Failed);
        if (firstFailed != null) SelectedTest = firstFailed;
    }

    private void OnItemStatusChanged(TestCaseItem item)
    {
        // 状态变了会影响「只看失败/通过/执行中」的过滤结果，视图必须跟着刷。
        _testView.Refresh();
        RefreshStats();
    }

    #region dialog
    public DialogCloseListener RequestClose { get; }
    public bool CanCloseDialog() => true;
    public void OnDialogOpened(IDialogParameters parameters) { }
    public void OnDialogClosed() { }
    private void OnCancel() => RequestClose.Invoke(ButtonResult.Cancel);
    #endregion
}

public enum StatusFilter { All, Passed, Failed, Running }