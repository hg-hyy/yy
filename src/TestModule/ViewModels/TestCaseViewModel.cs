using Core.Enums;
using Core.Services;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Shared.Extensions;
using Newtonsoft.Json;
using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;

namespace TestModule.ViewModels;

public class TestCaseViewModel : BindableBase
{
    // 全量原始数据，分页/删除/保存都基于此
    private List<IDictionary<string, object>> _allRawData = new();

    // 当前页数据，绑定到 DataGrid
    public ObservableCollection<IDictionary<string, object>> DynamicTestCases { get; } = new();

    // 存放过滤后的结果，分页逻辑将基于此
    private List<IDictionary<string, object>> _filteredRawData = new();

    private CancellationTokenSource _searchCts;

    #region 属性绑定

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
                        // 执行过滤并刷新页面
                        Application.Current.Dispatcher.Invoke(() => ApplyFilter());
                    }
                });
            }
        }
    }

    // ── 修改分页属性以适配过滤后的数据
    public int TotalCount => _filteredRawData.Count; // 基于过滤后的

    public int TotalPages => _filteredRawData.Count == 0
        ? 1
        : (int)Math.Ceiling(_filteredRawData.Count / (double)PageSize);

    // ── 分页属性 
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

    private string _totalTestCasesText = "0 条";
    public string TotalTestCasesText
    {
        get => _totalTestCasesText;
        set => SetProperty(ref _totalTestCasesText, value);
    }

    #endregion

    public DelegateCommand PrevPageCommand { get; }
    public DelegateCommand NextPageCommand { get; }
    public DelegateCommand GenerateCommand { get; }
    public DelegateCommand AddRowCommand { get; }
    public DelegateCommand DeleteRowsCommand { get; }
    public DelegateCommand SaveCommand { get; }
    public DelegateCommand ClearSearchCommand { get; }
    public DelegateCommand<IDictionary<string, object>> AskAiCommand { get; }
    public DelegateCommand<IDictionary<string, object>> CopyCaseCommand { get; }

    #region ctor

    private readonly IEventAggregator _ea;

    private readonly IStudioInterface _appContext;

    private IStorageService _storageService;

    private readonly IDialogServiceEx _dialog;


    public TestCaseViewModel(
        IEventAggregator ea, 
        IStorageService storageService, 
        IDialogServiceEx dialogServiceEx,
        IStudioInterface studioInterface)
    {
        _ea = ea;

        _appContext = studioInterface;

        _storageService = storageService;

        _dialog = dialogServiceEx;

        SelectedItems = new ObservableCollection<object>();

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

        _ea.GetEvent<SelectTestCaseEvent>().Subscribe(OnSelectedTestCase);

        _ea.GetEvent<SelectTestCaseTemplateEvent>().Subscribe(OnSelectedTestCaseTemplate);

        // ★ 其他视图（TestRunView/TestResultView）保存了同一用例后，重新加载显示，
        //   避免两个编辑入口各改一半、互不刷新（用户看到的仍是旧数据）。
        //   keepSubscriberReferenceAlive：本 VM 挂 ContentRegion 视图，防被 GC 剪枝。
        _ea.GetEvent<TestCaseSavedEvent>().Subscribe(OnTestCaseSaved, ThreadOption.PublisherThread, true);

    }

    // 其他视图保存了用例 → 若正是当前显示的用例则重载（保留搜索/分页过滤）
    private void OnTestCaseSaved(string caseId)
    {
        var current = _appContext.CurrentSelectedTestCase;
        if (current == null || current.Id != caseId) return;

        var rows = current.TestCaseItemList.Select(item => (IDictionary<string, object>)item.RawData).ToList();
        var keepSearch = SearchText;
        LoadData(rows);
        SearchText = keepSearch;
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
        TotalTestCasesText = $"{_filteredRawData.Count} 条" + (string.IsNullOrWhiteSpace(SearchText) ? "" : $" (过滤结果)");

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
    }


    // ── 事件订阅处理
    private void OnSelectedTestCase(TestCase testCase)
    {
        if (testCase == null) return;

        _appContext.CurrentSelectedTestCase = testCase;

        // ★ 右侧「测试管理」面板绑的是 AppContext.TestCaseItems（当前用例的可执行项）：
        //   这里换用例若不重写这份集合，面板会一直停在上一份用例上。
        //   跑批期间不换：面板要显示正在执行的那份，否则状态更新会写到别的用例上。
        if (!_appContext.Isrunning)
            _appContext.SyncTestCaseItems(testCase);

        // ★ 2026-10-30：先归一（含清掉旧版「元数据」键）再取列名。
        //   加载走的是 StorageService.LoadItems<T> 泛型反序列化，不经过 Normalize；
        //   直接从 RawData.Keys 建列的话，旧文件/旧 Excel 里的「元数据」会变成一列，
        //   而 DataGrid 是 TwoWay 绑定 —— 点一下就把第二真源写回去了。
        testCase.Normalize();

        // ★ 拉取时按结构化步骤重算派生列：旧版本把每一步的「预期输出」写死成
        //   「步骤执行成功」，盘上还留着；不重算就会在表格里冒充"已验证"。
        //   步骤为空的旧格式用例保持原样（不覆盖盘上的纯文本）。
        if (testCase.TestCaseItemList.Any(x => x.TestCaseSteps.Count > 0))
            testCase.SyncStepsToTestCaseList();

        var firstRowKeys = testCase.TestCaseItemList.FirstOrDefault()?.RawData.Keys.ToList();


        if (firstRowKeys != null)
            _ea.GetEvent<RequestRebuildColumnsEvent>().Publish(firstRowKeys);

        // 统一走 LoadData，自动处理分页
        LoadData(testCase.TestCaseItemList.Select(item => (IDictionary<string, object>)item.RawData));
    }

    private void OnSelectedTestCaseTemplate(TestCaseTemplate testCaseTemplate)
    {
        if (testCaseTemplate == null) return;
        TestCase testCase = new();
        // 通知 UI 重建列
        var firstRowKeys = testCaseTemplate.ColumnNames.ToList();
        if (firstRowKeys != null)
            _ea.GetEvent<RequestRebuildColumnsEvent>().Publish(firstRowKeys);

        // 统一走 LoadData，自动处理分页
        LoadData(testCase.TestCaseItemList.Cast<IDictionary<string, object>>());

    }

    // ── CRUD 操作
    private void OnAddRow()
    {
        //var cols = _appContext.CurrentSelectedTestCaseTemplate?.ColumnNames;
        //if (cols == null) return;


        // 从执行结果数据推断列名（包含状态、执行结果详情、关联Bug等追加列）
        var cols = _allRawData.FirstOrDefault()?.Keys.ToList();
        if (cols == null || cols.Count == 0) return;


        var newRow = cols.ToDictionary(c => c, c => (object)"");


        // 必须初始化 Excel 匹配依赖的 Key
        string newId = "TC_" + Guid.NewGuid().ToString().Substring(0, 2);
        newRow["用例编号"] = newId;
        newRow["用例名称"] = "新用例";
        newRow["步骤描述"] = "1. ";

        _allRawData.Add(newRow);       // 同步写入全量数据
        ApplyFilter();
        RefreshPage();                 // 跳到最后一页可选，这里保持当前页刷新
        RaisePropertyChanged(nameof(TotalCount));
        RaisePropertyChanged(nameof(TotalPages));
        TotalTestCasesText = $"{_allRawData.Count} 条";
    }

    /// <summary>
    /// 删除选中的用例项（★ 2026-10-29 修复"假删除"）。
    ///
    /// 旧实现的缺陷：只从内存 `_allRawData` 移除，**既不落盘也不删文件**。
    /// 后果是用户以为删掉了，一刷新/重进页面又原样回来；
    /// 更糟的是界面还开着这条用例时点「保存」，会被 `SaveTestCase` 把文件写回磁盘。
    ///
    /// 现在的语义 = 删除即落盘：
    ///   · 还有剩余项 → 按剩余行重建集合并写回（步骤复用原 item，不重新猜）；
    ///   · 一条不剩 → 连用例集文件一起删掉（否则会留下一个 0 条用例的空壳文件）。
    /// </summary>
    private void OnDeleteRows()
    {
        if (SelectedItems == null || SelectedItems.Count == 0) return;

        var toRemove = SelectedItems.Cast<IDictionary<string, object>>().ToList();
        if (toRemove.Count == 0) return;

        var current = _appContext.CurrentSelectedTestCase;
        if (current == null)
        {
            _dialog.Show("TestCaseView", "没有选中的用例集，无法删除。", MessageBoxType.Warning);
            return;
        }

        int remain = _allRawData.Count - toRemove.Count;
        bool deleteWholeCase = remain <= 0;

        string prompt = deleteWholeCase
            ? $"将删除「{current.Name}」的全部 {toRemove.Count} 条用例。\n\n"
              + "这是该用例集的最后一批，删除后会同时从磁盘移除整个用例集文件，无法撤销。\n\n确定删除？"
            : $"确认删除选中的 {toRemove.Count} 条用例？\n\n"
              + $"删除后剩余 {remain} 条，改动立即写入磁盘。";

        if (!_dialog.Show("TestCaseView", prompt, MessageBoxType.Warning)) return;

        // ① 内存：移出表格并刷新分页/统计
        foreach (var item in toRemove)
            _allRawData.Remove(item);

        ApplyFilter();
        if (CurrentPage > TotalPages) CurrentPage = TotalPages;
        RefreshPage();

        // ② 同步到 AppContext（按「用例编号」复用原 item，保留结构化步骤）
        SyncToAppContext();

        // ③ 落盘
        try
        {
            if (_appContext.TestCaseItems.Count == 0)
            {
                _storageService.DeleteTestCaseFile(current);
                _appContext.CurrentSelectedTestCase = null;
                _appContext.TestCaseItems.Clear();

                Core.Services.LogService.Instance.AddLog("TestCaseView",
                    $"[删除用例集] 「{current.Name}」已从磁盘移除（{toRemove.Count} 条用例全部删除）", "warning");
            }
            else
            {
                current.TestCaseItemList = _appContext.TestCaseItems.ToList();
                current.SyncStepsToTestCaseList();
                current.LastModifiedDate = DateTime.Now;

                if (current.Origin == DocOrigin.Import)
                    _storageService.SaveTestCaseToExcel(current);
                else
                    _storageService.SaveTestCase(current);

                Core.Services.LogService.Instance.AddLog("TestCaseView",
                    $"[删除用例] 「{current.Name}」删除 {toRemove.Count} 条，剩余 {current.TestCaseItemList.Count} 条，已写入磁盘",
                    "notice");
            }

            // ④ 通知资源管理器重建树、执行页重载列表（否则它们还是旧快照）
            _ea.GetEvent<RefreshExplorerEvent>().Publish();
            if (_appContext.CurrentSelectedTestCase != null)
                _ea.GetEvent<TestCaseSavedEvent>().Publish(current.Id);
        }
        catch (Exception ex)
        {
            _dialog.Show("TestCaseView", $"删除已生效但写盘失败：{ex.Message}", MessageBoxType.Error, false);
            Core.Services.LogService.Instance.AddLog("TestCaseView",
                $"[删除用例] 写盘失败：{ex.Message}", "error");
        }
    }

    /// <summary>
    /// 删掉用例集的物理文件。
    /// 细节见 <see cref="IStorageService.DeleteTestCaseFile"/>：按 Id 删标准 json，
    /// 再按 FilePath 兜掉导入型（Excel）文件 —— 只按 Id 删会漏掉导入用例。
    /// 删除失败不抛：文件被占用时应该让用户看到"删不掉"的原因，而不是整条命令崩掉。
    /// </summary>
    private void DeleteCaseFile(TestCase testCase) => _storageService.DeleteTestCaseFile(testCase);

    private void OnManualSave()
    {
        SyncToAppContext();

        var currentTestCase = _appContext.CurrentSelectedTestCase;

        if (currentTestCase != null)
        {
            // ★ 单一真源：步骤来自 SyncToAppContext 里按 Id 复用的原 item（TestCaseSteps 本体），
            //   这里只把**派生文本列**重算一遍，保证落盘的「步骤描述/预期输出」与步骤永远一致。
            currentTestCase.TestCaseItemList = _appContext.TestCaseItems.ToList();
            currentTestCase.SyncStepsToTestCaseList();
            currentTestCase.LastModifiedDate = DateTime.Now;

            // 结构性告警：不阻断保存，但必须让用户知道"改了也不会生效"的原因
            if (_pendingStepTextDrift > 0)
            {
                Core.Services.LogService.Instance.AddLog("TestCaseView",
                    $"[单一真源] {_pendingStepTextDrift} 条用例的「步骤描述」与结构化步骤不一致，已按步骤重算覆盖。"
                    + "步骤只能通过步骤编辑器或重新生成修改，直接改文本不会生效。", "warning");
            }
            if (_pendingOrphanRows > 0)
            {
                Core.Services.LogService.Instance.AddLog("TestCaseView",
                    $"[单一真源] {_pendingOrphanRows} 行没有对应的结构化步骤（Excel 新增/手工加行），"
                    + "已被标记为不可执行，请重新生成该用例。", "warning");
            }

            if (currentTestCase.Origin == DocOrigin.Import)
            {
                try
                {
                    // 专门处理 Excel 回写，不写执行结果
                    _storageService.SaveTestCaseToExcel(currentTestCase);

                    _dialog.Show("TestCaseView", $"保存成功", MessageBoxType.Success, false);

                    //MessageBox.Show("保存成功");
                }
                catch (Exception ex)
                {
                    _dialog.Show("TestCaseView", $"保存失败{ex.Message}", MessageBoxType.Error, false);

                    MessageBox.Show(ex.Message);
                }
            }
            else
            {
                _storageService.SaveTestCase(currentTestCase);

                _dialog.Show("TestCaseView", $"保存成功", MessageBoxType.Success, false);

                //MessageBox.Show("保存成功");
            }
            // 通知其他视图（TestRunView 等）用例已变更，避免两个编辑入口各改一半、互不刷新
            _ea.GetEvent<TestCaseSavedEvent>().Publish(currentTestCase.Id);
        }
    }

    // ── 保存辅助
    //
    // ★ 2026-10-29 单一真源改造：
    //   旧实现用 `FromRawData(row)` 造新 item（步骤为空），再靠 `SyncRawTextToMetadata`
    //   从"步骤描述"文本里按「内容相同 / 序号相同」猜回 ToolName/ToolArgs。
    //   猜不中 → 该步变成无工具步骤 → 执行时只能交给 AI；措辞一改就串位。
    //   现在：行只承载展示/可编辑的文本列，**步骤一律复用原 item 的 TestCaseSteps**。
    //   用户在文本列上的改动不再"反向编造步骤"，而是明确提示（见 OnManualSave 的告警）。
    private void SyncToAppContext()
    {
        var current = _appContext.CurrentSelectedTestCase;
        var byId = (current?.TestCaseItemList ?? new List<TestCaseItem>())
            .Where(i => !string.IsNullOrWhiteSpace(i.Id))
            .GroupBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        _appContext.TestCaseItems.Clear();
        int textDrift = 0, orphans = 0;

        foreach (var row in _allRawData)
        {
            var dict = row as Dictionary<string, object> ?? row.ToDictionary(k => k.Key, v => v.Value);
            string id = dict.TryGetValue("用例编号", out var idv) ? idv?.ToString() ?? "" : "";

            if (id.Length > 0 && byId.TryGetValue(id, out var origin))
            {
                // 文本漂移检测：行上的「步骤描述」与结构化步骤重算结果不一致 = 用户改了只读派生列
                if (dict.TryGetValue("步骤描述", out var rowText))
                {
                    string expected = RenderStepsText(origin);
                    string actual = rowText?.ToString() ?? "";
                    if (Normalize(expected) != Normalize(actual)) textDrift++;
                }

                origin.RawData = dict;          // 行上的非步骤列（预期输出/备注等）生效
                _appContext.TestCaseItems.Add(origin);
                continue;
            }

            // 行没有对应的原 item（Excel 新增/手工加行）：保留行数据，但步骤为空 → 闸门会拦
            var fresh = new TestCaseItem
            {
                Id = id.Length > 0 ? id : Guid.NewGuid().ToString(),
                Name = dict.TryGetValue("用例名称", out var nm) ? nm?.ToString() ?? "未命名" : "未命名",
                RawData = dict
            };
            orphans++;
            _appContext.TestCaseItems.Add(fresh);
        }

        _pendingStepTextDrift = textDrift;
        _pendingOrphanRows = orphans;
    }

    private int _pendingStepTextDrift;
    private int _pendingOrphanRows;

    /// <summary>按结构化步骤渲染「步骤描述」（与 TestCase.SyncStepsToTestCaseList 同一口径）。</summary>
    private static string RenderStepsText(TestCaseItem item)
      => string.Join("\r\n", item.TestCaseSteps.OrderBy(s => s.StepNumber).Select(s =>
            string.IsNullOrEmpty(s.ToolName)
                ? $"{s.StepNumber}. {s.StepAction}"
                : $"{s.StepNumber}. [{s.ToolName}|tool={s.ToolName} args={s.ToolArgs}] {s.StepAction}"));

    private static string Normalize(string? s)
        => Regex.Replace((s ?? "").Replace("\r\n", "\n").Trim(), @"[ \t]+", " ");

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
    
    #endregion
}