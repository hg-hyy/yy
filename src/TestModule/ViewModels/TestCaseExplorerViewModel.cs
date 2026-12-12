using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;

namespace TestModule.ViewModels;

public class TestCaseExplorerViewModel : BindableBase
{
    private readonly IStudioInterface _appContext;
    private readonly IEventAggregator _ea;

    public TestCaseExplorerViewModel(IStudioInterface studioInterface, IEventAggregator ea)
    {
        _appContext = studioInterface;
        _ea = ea;

        // 绑定 AppContext 中的集合（确保引用一致）
        TestItems = _appContext.TestCaseItems;

        // 设置视图用于过滤和搜索
        _testView = CollectionViewSource.GetDefaultView(TestItems);
        _testView.Filter = FilterTests;

        // 监听运行状态，动态更新统计
        _ea.GetEvent<IsRunningEvent>().Subscribe(isRunning => IsRunning = isRunning);
        _ea.GetEvent<TestExecutionFinishedEvent>().Subscribe(OnExecutionFinished, ThreadOption.UIThread);
        _ea.GetEvent<TestItemStatusChangedEvent>().Subscribe(OnItemStatusChanged, ThreadOption.UIThread);
    }

    private readonly ICollectionView _testView;
    public ObservableCollection<TestCaseItem> TestItems { get; }

    private TestCaseItem _selectedTest;
    public TestCaseItem SelectedTest
    {
        get => _selectedTest;
        set => SetProperty(ref _selectedTest, value);
    }

    private string _searchText;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
                _testView.Refresh();
        }
    }

    // 统计属性（可以通过监听集合变化或手动触发）
    public int PassedCount => TestItems.Count(x => x.Status == TestCaseStatus.Passed);
    public int FailedCount => TestItems.Count(x => x.Status == TestCaseStatus.Failed);
    public int RunningCount => TestItems.Count(x => x.Status == TestCaseStatus.Running);
    public int FinishedCount => PassedCount + FailedCount;

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set => SetProperty(ref _isRunning, value);
    }

    private bool FilterTests(object obj)
    {
        if (string.IsNullOrWhiteSpace(SearchText)) return true;
        var item = obj as TestCaseItem;
        return item.DisplayName.Contains(SearchText, StringComparison.OrdinalIgnoreCase);
    }

    public void RefreshStats()
    {
        RaisePropertyChanged(nameof(PassedCount));
        RaisePropertyChanged(nameof(FailedCount));
        RaisePropertyChanged(nameof(RunningCount));
    }

    private void OnExecutionFinished()
    {
        // 强制通知 UI 重新读取统计属性
        RefreshStats();

        // 如果有需要，可以在这里自动选中第一个失败的用例，方便用户查看
        var firstFailed = TestItems.FirstOrDefault(x => x.Status == TestCaseStatus.Failed);
        if (firstFailed != null)
        {
            SelectedTest = firstFailed;
        }
    }
    private void OnItemStatusChanged(TestCaseItem item)
    {
        // 实时触发统计数字刷新
        RefreshStats();

        // VS 体验：如果该用例失败了，我们可以让界面逻辑根据需要进行反馈
        // 比如：如果当前没有选中的项，或者用户开启了“自动跟踪失败”，就选中它
        if (item.Status == TestCaseStatus.Failed)
        {
            // SelectedTest = item; // 慎用，可能会干扰用户正在查看的内容
        }
    }

}