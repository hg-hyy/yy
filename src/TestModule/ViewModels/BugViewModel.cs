using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Shared.Services;
using Core.Services;
using System.Diagnostics;
using System.IO;
using Tools.Services;

namespace TestModule.ViewModels;

public class BugViewModel : BindableBase
{
    private TestBug _currentBug;
    public TestBug CurrentBug
    {
        get => _currentBug;
        set => SetProperty(ref _currentBug, value);
    }

    public DelegateCommand ResolveCommand { get; }
    public DelegateCommand CarryOverCommand { get; }

    // 新增：当前激活版本（用于"在哪个版本修复"的下拉选择）
    private string _resolveInVersion;
    public string ResolveInVersion
    {
        get => _resolveInVersion;
        set => SetProperty(ref _resolveInVersion, value);
    }

    public bool CanResolve => CurrentBug?.Status == BugStatus.Active;

    // UI 绑定的辅助属性：判断是否为遗留 Bug
    public bool IsLegacy => CurrentBug != null &&
                           _appContext.CurrentVersionModel != null &&
                           CurrentBug.DiscoveredInVersion != _appContext.CurrentVersionModel.VersionNumber;

    // 修复引导：推荐当前活跃版本
    public string SuggestVersion => _appContext.CurrentVersionModel?.VersionNumber ?? "未知版本";


    public DelegateCommand SaveCommand { get; }
    public DelegateCommand OpenZenDaoConfigCommand { get; }
    public DelegateCommand ImportZenTaoCommand { get; }

    private readonly IStorageService _storageService;

    private readonly IZenTaoService _zenTaoService;

    private readonly IDialogService _dialogService;

    private IEventAggregator _ea;

    private IStudioInterface _appContext;


    public BugViewModel(IEventAggregator eventAggregator, IStorageService storageService, IDialogService dialogService, IZenTaoService zenTaoService,IStudioInterface studioInterface)
    {
        _storageService = storageService;
        _zenTaoService = zenTaoService;
        _dialogService = dialogService;
        _appContext = studioInterface;

        _ea = eventAggregator;

        // 订阅从资源管理器发来的选择事件
        _ea.GetEvent<SelectBugEvent>().Subscribe(OnOpenBugInfoModel);

        SaveCommand = new DelegateCommand(OnSave);
        OpenZenDaoConfigCommand = new DelegateCommand(OnOpenZenDaoConfig);
        ImportZenTaoCommand = new DelegateCommand(OnImportZenTao);
        ResolveCommand = new DelegateCommand(OnResolve, () => CanResolve)
           .ObservesProperty(() => CurrentBug);
        CarryOverCommand = new DelegateCommand(OnCarryOver, () => CanResolve)
            .ObservesProperty(() => CurrentBug);
        _resolveInVersion = _appContext.CurrentVersionModel?.VersionNumber ?? "";

    }
    // 标记为已修复
    private void OnResolve()
    {
        if (CurrentBug == null) return;

        string fixVersion = ResolveInVersion;
        if (string.IsNullOrWhiteSpace(fixVersion))
        {
            LogService.Instance.AddLog("Bug", "请先填写修复版本号", "warning");
            return;
        }

        // 2026-11-10：补上「在哪次执行中确认修复」——旧实现硬编码传空串，FixedInRunId 永远是死字段。
        // 取值口径：该缺陷所属用例最近一次执行记录，且执行时间必须晚于缺陷创建（否则那是发现它的那次，不是验证修复的那次）。
        string fixedInRunId = ResolveFixedInRunId();

        _storageService.ResolveBug(
            bugId: CurrentBug.Id,
            productName: CurrentBug.ProductName,
            discoveredInVersion: CurrentBug.DiscoveredInVersion,
            fixedInVersion: fixVersion,
            fixedInRunId: fixedInRunId,
            closeRemark: CurrentBug.CloseRemark);

        // 刷新本地对象状态
        CurrentBug.Status = BugStatus.Resolved;
        CurrentBug.FixedInVersion = fixVersion;

        CurrentBug.History.Add(new BugHistoryItem
        {
            Index = CurrentBug.History.Count + 1,
            Date = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            User = _appContext.CurrentUser?.Username ?? "Admin",
            Action = $"标记为已在 {fixVersion} 中修复。"
        });

        RaisePropertyChanged(nameof(CanResolve));
        _ea.GetEvent<RefreshExplorerEvent>().Publish();
        LogService.Instance.AddLog("Bug", $"Bug {CurrentBug.Id} 已标记为在 {fixVersion} 修复", "success");
    }

    // 标记为遗留（下个版本跟踪）
    private void OnCarryOver()
    {
        if (CurrentBug == null) return;

        CurrentBug.IsCarriedOver = true;
        CurrentBug.CloseRemark = "遗留，下版本修复";

        CurrentBug.History.Add(new BugHistoryItem
        {
            Index = CurrentBug.History.Count + 1,
            Date = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            User = _appContext.CurrentUser?.Username ?? "Admin",
            Action = "标记为遗留问题，转至下一版本跟踪。"
        });

        _storageService.SaveBug(CurrentBug);
        LogService.Instance.AddLog("Bug", $"Bug {CurrentBug.Id} 已标记为遗留", "info");
    }


    private void OnBugSelected(TestBug bug)
    {
        if (bug == null) return;

        // 模拟禅道的历史记录数据生成
        bug.History.Clear();
        bug.History.Add(new BugHistoryItem { Index = 1, Date = bug.ImportOrCreatedDate.ToString(), User = bug.CreatedBy, Action = "创建。" });
        if (!string.IsNullOrEmpty(bug.AssignedTo?.Account))
        {
            // 旧数据里 AssignedTo 可能为 null；显示时用姓名，不能用对象 ToString
            var assignee = string.IsNullOrWhiteSpace(bug.AssignedTo.Realname)
                ? bug.AssignedTo.Account
                : bug.AssignedTo.Realname;
            bug.History.Add(new BugHistoryItem { Index = 2, Date = bug.ImportOrCreatedDate.ToString(), User = bug.CreatedBy, Action = $"指派给 {assignee}。" });
        }

        CurrentBug = bug;
    }


    private void OnOpenBugInfoModel(TestBug testBug)
    {

        if (testBug != null)
        {
            CurrentBug = testBug;
            // 自动填充修复版本为当前推荐版本，减少用户操作（修复引导）
            if (string.IsNullOrEmpty(ResolveInVersion))
            {
                ResolveInVersion = SuggestVersion;
            }

            // 刷新 UI 状态
            RaisePropertyChanged(nameof(IsLegacy));
            RaisePropertyChanged(nameof(SuggestVersion));
            RaisePropertyChanged(nameof(CanResolve));
        }

    }

    private void OnSave()
    {
        if (CurrentBug == null) return;

        // 更新历史记录：添加一条“编辑”记录
        CurrentBug.History.Add(new BugHistoryItem
        {
            Index = CurrentBug.History.Count + 1,
            Date = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            User = "Admin", // 实际应取当前用户
            Action = "修改了 Bug 详情内容。",
            
        });

        CurrentBug.LastModifiedDate = DateTime.Now;

        var p = _appContext.CurrentProductModel.ProductName;
        var v = _appContext.CurrentVersionModel.VersionNumber;

        CurrentBug.ProductName = p;
        CurrentBug.Version = v;

        // 持久化到本地 JSON
        _storageService.SaveBug(CurrentBug);

        LogService.Instance.AddLog("Bug", $"Bug {CurrentBug.Id} 已保存。");
    }


    private void OnOpenZenDaoConfig()
    {
        // 调用弹窗，参数依次是：弹窗名、参数、回调函数
        _dialogService.ShowDialog("ZenTaoView", null, r =>
        {
            // 这里的 r 就是弹窗返回的 IDialogResult
            if (r.Result == ButtonResult.OK)
            {

                //LogService.Instance.AddLog("ZenTaoView", "禅道配置已保存", "info");
            }
            else
            {
                //LogService.Instance.AddLog("ZenTaoView", "用户取消配置", "info");
            }
        });
    }

    private async void OnImportZenTao()
    {
        if (CurrentBug == null) return;

        var config = _storageService.ConfigModel.ZenTaoConfig;
        if (config == null || config.ProductId <= 0)
        {
            LogService.Instance.AddLog("BugView", "导入失败：请先在禅道配置中选择目标产品。", "warning");
            return;
        }

        try
        {
            LogService.Instance.AddLog("BugView", "导入 Bug 中...");

            var result = await _zenTaoService.CreateBugAsync(config.ProductId, CurrentBug) ?? string.Empty;

            if (result.Contains("成功"))
            {
                CurrentBug.History.Add(new BugHistoryItem
                {
                    Date = DateTime.Now.ToString(),
                    User = "System",
                    Action = "已成功导入到禅道"
                });
                LogService.Instance.AddLog("BugView", $"Bug [{CurrentBug.Name}] 导入成功", "success");
            }
            else if (result.Contains("已存在"))
            {
                LogService.Instance.AddLog("BugView", $"Bug [{CurrentBug.Name}] 已存在于禅道，未重复创建", "warning");
            }
            else
            {
                LogService.Instance.AddLog("BugView", $"Bug [{CurrentBug.Name}] 导入失败: {result}", "error");
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("BugView", $"导入失败: {ex.Message}", "error");
        }
    }

    private async void OnFetchStories()
    {
        var productId = _storageService.ConfigModel.ZenTaoConfig?.ProductId ?? 0;
        if (productId <= 0)
        {
            LogService.Instance.AddLog("ZenTao", "未选择产品，无法获取需求列表", "warning");
            return;
        }

        var stories = await _zenTaoService.GetStoriesAsync(productId);
        foreach (var s in stories)
        {
            LogService.Instance.AddLog("ZenTao", $"获取到需求: {s.Title}");
        }
    }


    public DelegateCommand OpenScreenshotFolderCommand => new DelegateCommand(() =>
    {
        if (File.Exists(CurrentBug?.ScreenshotPath))
        {
            Process.Start("explorer.exe", $"/select,\"{CurrentBug.ScreenshotPath}\"");
        }
    });

    /// <summary>
    /// 推导「确认修复」对应的执行记录 Id（2026-11-10）。
    /// 找不到（用例没再执行过、执行早于缺陷创建、或缺陷没记 TestCaseId）时返回空串——
    /// 宁可不填，也不要拿发现缺陷的那次执行冒充修复验证。
    /// </summary>
    private string ResolveFixedInRunId()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(CurrentBug?.TestCaseId)) return "";

            DateTime created;
            if (!DateTime.TryParse(CurrentBug.ImportOrCreatedDate, out created))
                created = DateTime.MinValue;

            var latestRun = _storageService.GetRunnedTestCases()
                .Where(r => r.SourceTestCaseId == CurrentBug.TestCaseId)
                .OrderByDescending(r => r.LastModifiedDate)
                .FirstOrDefault();

            if (latestRun == null)
            {
                LogService.Instance.AddLog("Bug", "未找到该用例的执行记录，FixedInRunId 留空", "notice");
                return "";
            }

            if (latestRun.LastModifiedDate < created)
            {
                LogService.Instance.AddLog("Bug",
                    "最近一次执行早于缺陷创建时间（无修复验证执行），FixedInRunId 留空", "notice");
                return "";
            }

            return latestRun.Id ?? "";
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Bug", $"推导修复执行记录失败：{ex.Message}", "warning");
            return "";
        }
    }
}