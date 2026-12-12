using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using System.Collections.ObjectModel;
using System.Windows;
using Shared.Extensions;
using Shared.Services;
using Core.Services;

namespace TestModule.ViewModels;

public class TestResultViewModel : BindableBase
{
    // 全量原始数据，分页/删除/保存都基于此
    private List<IDictionary<string, object>> _allRawData = new();

    // 当前页数据，绑定到 DataGrid
    public ObservableCollection<IDictionary<string, object>> DynamicTestCases { get; } = new();

    // 过滤逻辑
    private List<IDictionary<string, object>> _filteredRawData = new();

    private CancellationTokenSource _searchCts;

    #region 绑定数据

    private string _searchText;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                _searchCts?.Cancel();
                _searchCts = new CancellationTokenSource();

                // 延迟 300 毫秒执行过滤，防止用户连续输入时频繁计算
                Task.Delay(300, _searchCts.Token).ContinueWith(t =>
                {
                    if (!t.IsCanceled)
                    {
                        // ✅ 修改：执行过滤并刷新页面
                        Application.Current.Dispatcher.Invoke(() => ApplyFilter());
                    }
                });
            }
        }
    }

    // ── 统计属性 
    private string _passedTestsText;
    public string PassedTestsText
    {
        get { return _passedTestsText; }
        set => SetProperty(ref _passedTestsText, value);
    }

    private string _totalTestsText;
    public string TotalTestsText
    {
        get { return _totalTestsText; }
        set => SetProperty(ref _totalTestsText, value);
    }

    private string _failedTestsText;
    public string FailedTestsText
    {
        get { return _failedTestsText; }
        set => SetProperty(ref _failedTestsText, value);
    }

    private string _passRateText;
    public string PassRateText
    {
        get { return _passRateText; }
        set => SetProperty(ref _passRateText, value);
    }


    // ── 分页属性
    public int TotalCount => _filteredRawData.Count; // 基于过滤后的

    public int TotalPages => _filteredRawData.Count == 0
        ? 1
        : (int)Math.Ceiling(_filteredRawData.Count / (double)PageSize);

    private int _currentPage = 1;
    public int CurrentPage
    {
        get => _currentPage;
        set => SetProperty(ref _currentPage, value);
    }

    private int _pageSize = 5;
    public int PageSize
    {
        get => _pageSize;
        set
        {
            if (SetProperty(ref _pageSize, value))
            {
                CurrentPage = 1;
                RefreshPage();
            }
        }
    }

    // ── UI 状态属性 
    private ObservableCollection<dynamic> _selectedItems;
    public ObservableCollection<dynamic> SelectedItems
    {
        get => _selectedItems;
        set => SetProperty(ref _selectedItems, value);
    }

    private double _progressBarValue;
    public double ProgressBarValue
    {
        get => _progressBarValue;
        set => SetProperty(ref _progressBarValue, value);
    }

    private string _progressMessage;
    public string ProgressMessage
    {
        get => _progressMessage;
        set => SetProperty(ref _progressMessage, value);
    }

    private bool _isProgressVisible;
    public bool IsProgressVisible
    {
        get => _isProgressVisible;
        set => SetProperty(ref _isProgressVisible, value);
    }

    #endregion

    public DelegateCommand PrevPageCommand { get; }
    public DelegateCommand NextPageCommand { get; }
    public DelegateCommand GenerateCommand { get; }
    public DelegateCommand AddRowCommand { get; }
    public DelegateCommand DeleteRowsCommand { get; }
    public DelegateCommand ClearSearchCommand { get; }
    public DelegateCommand SaveCommand { get; }
    public DelegateCommand<IDictionary<string, object>> AskAiCommand { get; }
    public DelegateCommand<IDictionary<string, object>> CopyCaseCommand { get; }

    #region ctor

    private readonly IDialogServiceEx _dialog;

    private readonly IEventAggregator _ea;

    private readonly IStudioInterface _appContext;

    private IStorageService _storageService;

    public TestResultViewModel(
        IEventAggregator ea, 
        IDialogServiceEx dialogServiceEx,
        IStorageService storageService,
        IStudioInterface studioInterface)
    {
        _ea = ea;
        _appContext = studioInterface;
        _storageService = storageService;
        _dialog = dialogServiceEx;

        SelectedItems = new ObservableCollection<object>();

        // 业务命令
        AddRowCommand = new DelegateCommand(OnAddRow);
        SaveCommand = new DelegateCommand(OnManualSave);
        DeleteRowsCommand = new DelegateCommand(OnDeleteRows);
        ClearSearchCommand = new DelegateCommand(() => SearchText = "");

        AskAiCommand = new DelegateCommand<IDictionary<string, object>>(OnAskAi);
        CopyCaseCommand = new DelegateCommand<IDictionary<string, object>>(OnCopyCase);

        // 分页命令
        PrevPageCommand = new DelegateCommand(
                () => { CurrentPage--; RefreshPage(); },
                () => CurrentPage > 1)
            .ObservesProperty(() => CurrentPage);

        NextPageCommand = new DelegateCommand(
                () => { CurrentPage++; RefreshPage(); },
                () => CurrentPage < TotalPages)
            .ObservesProperty(() => CurrentPage);

        _ea.GetEvent<SelectRunnedTaseCaseEvent>().Subscribe(OnSelectedRunnedTestCase, ThreadOption.UIThread, true);

    }

    #endregion

    #region 方法实现

    // 全量数据入口，所有数据变更都经过此方法
    public void LoadData(IEnumerable<IDictionary<string, object>> data)
    {
        _allRawData = data.ToList();

        // 初始化时，过滤后的数据等于全量数据
        _filteredRawData = _allRawData;

        CurrentPage = 1;
        UpdateStatistics();
        RefreshPage();
    }

    // 过滤逻辑
    private void ApplyFilter()
    {
        if (string.IsNullOrWhiteSpace(SearchText))
        {
            _filteredRawData = _allRawData;
        }
        else
        {
            string search = SearchText.ToLower();
            _filteredRawData = _allRawData.Where(row =>
            {
                // 扫描字典中所有的值
                return row.Values.Any(v => v != null && v.ToString().ToLower().Contains(search));
            }).ToList();
        }

        // 过滤后必须重置页码并更新 UI 统计
        CurrentPage = 1;
        UpdateStatistics();
        RefreshPage();
    }

    // 统一更新统计信息的方法
    private void UpdateStatistics()
    {
        RaisePropertyChanged(nameof(TotalCount));
        RaisePropertyChanged(nameof(TotalPages));

        // 刷新分页按钮状态
        PrevPageCommand.RaiseCanExecuteChanged();
        NextPageCommand.RaiseCanExecuteChanged();
    }

    // 刷新当前页显示
    private void RefreshPage()
    {
        var pageData = _filteredRawData
            .Skip((CurrentPage - 1) * PageSize)
            .Take(PageSize);

        DynamicTestCases.Clear();
        foreach (var row in pageData)
            DynamicTestCases.Add(row);

        // 确保按钮状态随之改变
        PrevPageCommand.RaiseCanExecuteChanged();
        NextPageCommand.RaiseCanExecuteChanged();
        UpdateSummaryCalculations();
    }

    private void OnSelectedRunnedTestCase(TestCase testCase)
    {
        if (testCase == null) return;

        _appContext.CurrentSelectedRunnedTestCase = testCase;

        // ★ 2026-10-30：同 TestCaseViewModel —— 先归一再去列名。
        //   旧结果文件里的「元数据」列会被 TwoWay 绑定写回，等于让废弃的第二真源复活。
        testCase.Normalize();
        var firstRowKeys = testCase.TestCaseItemList.FirstOrDefault()?.RawData.Keys.ToList();
        if (firstRowKeys != null)
            _ea.GetEvent<RequestRebuildColumnsEvent>().Publish(firstRowKeys);

        // 统一走 LoadData，自动处理分页
        LoadData(testCase.TestCaseItemList.Select(item => (IDictionary<string, object>)item.RawData));
    }

    private void UpdateSummaryCalculations()
    {
        if (_allRawData == null || _allRawData.Count == 0)
        {
            TotalTestsText = "0";
            PassedTestsText = "0";
            FailedTestsText = "0";
            PassRateText = "0.0%";
            return;
        }

        int total = _allRawData.Count;

        int passed = _allRawData.Count(row =>
        {
            row.TryGetValue("状态", out var v1);
            row.TryGetValue("Status", out var v2);
            row.TryGetValue("结果", out var v3);
            row.TryGetValue("Result", out var v4);

            var statusValue = (v1 ?? v2 ?? v3 ?? v4)?.ToString();

            if (string.IsNullOrEmpty(statusValue)) return false;

            return statusValue.Equals("Passed", StringComparison.OrdinalIgnoreCase) ||
                   statusValue.Equals("通过", StringComparison.OrdinalIgnoreCase) ||
                   statusValue.Equals("Success", StringComparison.OrdinalIgnoreCase);
        });

        int failed = _allRawData.Count(row =>
        {
            row.TryGetValue("状态", out var v1);
            row.TryGetValue("Status", out var v2);
            row.TryGetValue("结果", out var v3);
            row.TryGetValue("Result", out var v4);

            var statusValue = (v1 ?? v2 ?? v3 ?? v4)?.ToString();

            if (string.IsNullOrEmpty(statusValue)) return false;

            return statusValue.Equals("Failed", StringComparison.OrdinalIgnoreCase) ||
                   statusValue.Equals("失败", StringComparison.OrdinalIgnoreCase) ||
                   statusValue.Equals("未通过", StringComparison.OrdinalIgnoreCase);
        });

        //int failed = total - passed;
        double rate = total > 0 ? (double)passed / total * 100 : 0;

        TotalTestsText = total.ToString();
        PassedTestsText = passed.ToString();
        FailedTestsText = failed.ToString();
        PassRateText = $"{rate:F1}%";
    }

    // ── CRUD 操作 
    private void OnAddRow()
    {
        // 从执行结果数据推断列名（包含状态、执行结果详情、关联Bug等追加列）
        var cols = _allRawData.FirstOrDefault()?.Keys.ToList();
        if (cols == null || cols.Count == 0) return;

        var newRow = cols.ToDictionary(c => c, c => (object)"");
        _allRawData.Add(newRow);
        ApplyFilter();

        CurrentPage = TotalPages; // 跳到最后一页让用户看到新行
        RefreshPage();
        RaisePropertyChanged(nameof(TotalCount));
        RaisePropertyChanged(nameof(TotalPages));
        TotalTestsText = $"{_allRawData.Count} 条";
    }
    private void OnDeleteRows()
    {
        if (SelectedItems == null || SelectedItems.Count == 0) return;

        var toRemove = SelectedItems.Cast<IDictionary<string, object>>().ToList();

        if (_dialog.Show("TestResultView", $"确认删除选中的 {toRemove.Count} 项？", MessageBoxType.Warning))
        {
            // 同步从全量数据删除
            foreach (var item in toRemove)
                _allRawData.Remove(item);
        }
        ApplyFilter();

        // 同步回执行结果对象
        SyncToRunnedTestCase();

        RaisePropertyChanged(nameof(TotalCount));
        TotalTestsText = $"{_allRawData.Count} 条";

        if (CurrentPage > TotalPages)
            CurrentPage = TotalPages;

        RefreshPage();
    }

    private void OnManualSave()
    {
        var runnedCase = _appContext.CurrentSelectedRunnedTestCase;
        if (runnedCase == null) return;

        // ★ 2026-10-29 单一真源：按「用例编号」复用原 item（它带着真正的 TestCaseSteps 与执行结果），
        //   不再从 DataGrid 行文本重建步骤 —— 旧做法重建出的 item 步骤恒为空，
        //   落盘后要靠元数据"猜"回来，正是数据分叉的源头。
        runnedCase.TestCaseItemList = RebuildItemsFromRows(runnedCase);
        runnedCase.SyncStepsToTestCaseList();   // 只重算「步骤描述 / 预期输出」派生列

        try
        {
            //string json = JsonConvert.SerializeObject(runnedCase, Formatting.Indented);
            //File.WriteAllText(filePath, json);

            runnedCase.LastModifiedDate = DateTime.Now;
            _storageService.SaveRunedTestCase(runnedCase);

            // 执行结果关联的原始用例也要能让用例表格视图知道有变更
            var originCaseId = string.IsNullOrEmpty(runnedCase.SourceTestCaseId)
                ? runnedCase.Id
                : runnedCase.SourceTestCaseId;
            _ea.GetEvent<TestCaseSavedEvent>().Publish(originCaseId);


            _dialog.Show("TestCaseView", $"测试结果保存成功", MessageBoxType.Success, false);
            //MessageBox.Show("保存成功");
            LogService.Instance.AddLog("TestResultView", $"测试结果已保存: {runnedCase.Name}", "success");
        }

        catch (Exception ex)
        {
            _dialog.Show("TestCaseView", $"测试结果保存异常:{ex.Message}", MessageBoxType.Success, false);
            LogService.Instance.AddLog("TestResultView", $"测试结果保存异常: {ex.Message}", "error");
        }
    }

    // 同步辅助方法，只同步到执行结果，不动原始用例
    /// <summary>
    /// 按 DataGrid 行重建执行结果里的用例项。
    /// ★ 单一真源：行只承载**可编辑的展示列**；步骤与执行状态一律复用原 item
    ///   （`TestCaseSteps` 才是步骤本体）。找不到同 Id 原 item 的行（Excel 新增/手工加行）
    ///   会明确标注不可执行，而不是生成一个"有文本没步骤"的空壳。
    /// </summary>
    private List<TestCaseItem> RebuildItemsFromRows(TestCase runnedCase)
    {
        var byId = (runnedCase.TestCaseItemList ?? new List<TestCaseItem>())
            .Where(i => !string.IsNullOrWhiteSpace(i.Id))
            .GroupBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var result = new List<TestCaseItem>();
        foreach (var row in _allRawData)
        {
            var dict = row as Dictionary<string, object> ?? row.ToDictionary(k => k.Key, v => v.Value);
            string id = dict.TryGetValue("用例编号", out var v) ? v?.ToString() ?? "" : "";

            if (id.Length > 0 && byId.TryGetValue(id, out var origin))
            {
                origin.RawData = dict;      // 行上的编辑（实际结果/备注等）仍然生效
                result.Add(origin);         // 步骤与状态跟着原 item 走
                continue;
            }

            var fresh = TestCaseItem.FromRawData(dict);
            fresh.RawData["不可执行原因"] = "该行没有对应的结构化步骤（Excel/手工新增），需重新生成";
            result.Add(fresh);
        }
        return result;
    }

    private void SyncToRunnedTestCase()
    {
        var runnedCase = _appContext.CurrentSelectedRunnedTestCase;
        if (runnedCase == null) return;

        runnedCase.TestCaseItemList = RebuildItemsFromRows(runnedCase);
    }

    // ── 右键菜单
    private void OnAskAi(IDictionary<string, object> row)
    {
        if (row == null) return;
        string data = string.Join("\n", row.Select(kv => $"{kv.Key}: {kv.Value}"));

        _ea.GetEvent<OpenAiChatPanelEvent>().Publish();

        _ea.GetEvent<AskAiEvent>().Publish($"请分析该用例：\n{data}");


    }

    private void OnCopyCase(IDictionary<string, object> row)
    {
        if (row == null) return;
        var values = row.Where(kv => !kv.Key.StartsWith("_")).Select(kv => kv.Value?.ToString() ?? "");
        string text = string.Join("\t", values);
        if (!string.IsNullOrEmpty(text))
            Clipboard.SetText(text);
    }

    // ── 进度条辅助 
    private void ShowProgress(string message, double value)
    {
        IsProgressVisible = true;
        ProgressMessage = message;
        ProgressBarValue = value;
    }

    private void UpdateProgress(string message, double value)
    {
        ProgressMessage = message;
        ProgressBarValue = value;
    }

    private void HideProgress() => IsProgressVisible = false;

    #endregion

}