using Agent.Services;
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using Microsoft.Playwright;
using Shared.Services;
using System.Collections.ObjectModel;
using System.Windows;
using TestModule.Execution;
using Tools.Services;

namespace TestModule.ViewModels;

public enum MenuGroupStatus
{
    Pending,
    Running,
    Passed,
    Failed
}

public class PerformanceViewModel : BindableBase, INavigationAware
{
    private CancellationTokenSource _cts;

    private bool _isCancelRequested = false;

    /// <summary>
    /// ★ 2026-12-02（C3 业务侧）：本轮巡检的任务账 id。null = 没记账（建账失败也不影响巡检）。
    /// <para>放在字段而不是局部变量：取消/异常是在**外层** catch 里收口的，
    /// 那里拿不到 <c>RunWithProgressAsync</c> 的局部变量 —— 账就会永远停在 Running，
    /// 下次启动被恢复成 Interrupted，看起来像"巡检崩了"。</para>
    /// </summary>
    private string? _inspectionTaskId;

    // 一级菜单分组列表（绑定到 ListBox
    public ObservableCollection<MenuGroupItem> MenuGroups { get; } = new();

    // MenuCode → MenuTestItem 快速查找（运行期间使用）
    private Dictionary<string, MenuTestItem> _menuItemMap = new();

    #region 属性

    private string _uRL;
    public string Url
    {
        get => _uRL;
        set => SetProperty(ref _uRL, value);
    }

    private string _websiteTitle;
    public string WebsiteTitle
    {
        get => _websiteTitle;
        set => SetProperty(ref _websiteTitle, value);
    }

    /// <summary>
    /// 是否在跑完后追加一次 Lighthouse 评分（写穿到配置，下次打开界面还是勾着的状态）。
    /// ★ 默认关：一次 30~60 秒，巡检不需要它；只有要出对外报告时才开。
    /// </summary>
    private bool _enableLighthouse;
    public bool EnableLighthouse
    {
        get => _enableLighthouse;
        set
        {
            if (!SetProperty(ref _enableLighthouse, value)) return;

            var cfg = _storageService?.ConfigModel?.PerformanceTestConfig;
            if (cfg is not null) cfg.EnableLighthouse = value;
        }
    }

    /// <summary>
    /// Lighthouse 评分目标（写穿到配置）。留空 = 自动取本次最慢的非出错页。
    /// </summary>
    private string _lighthouseUrl = string.Empty;
    public string LighthouseUrl
    {
        get => _lighthouseUrl;
        set
        {
            if (!SetProperty(ref _lighthouseUrl, value)) return;

            var cfg = _storageService?.ConfigModel?.PerformanceTestConfig;
            if (cfg is not null) cfg.LighthouseUrl = value ?? string.Empty;
        }
    }

    private string _userName;
    public string UserName
    {
        get => _userName;
        set => SetProperty(ref _userName, value);
    }

    private string _passWord;
    public string PassWord
    {
        get => _passWord;
        set => SetProperty(ref _passWord, value);
    }

    private bool _isStopButtonEnable = false;
    public bool IsStopButtonEnable
    {
        get => _isStopButtonEnable;
        set => SetProperty(ref _isStopButtonEnable, value);
    }

    private bool _isRunAllButtonEnable = true;
    public bool IsRunAllButtonEnable
    {
        get => _isRunAllButtonEnable;
        set => SetProperty(ref _isRunAllButtonEnable, value);
    }

    private bool _isBusy = false;
    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    private string _stopButtonText = "STOP";
    public string StopButtonText
    {
        get => _stopButtonText;
        set => SetProperty(ref _stopButtonText, value);
    }

    private bool _isRunning = false;
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            if (SetProperty(ref _isRunning, value))
            {
                _appContext.Isrunning = value;
                _ea.GetEvent<IsRunningEvent>().Publish(value);
            }
        }
    }

    #endregion

    public DelegateCommand RunPerfCommand { get; set; }
    public DelegateCommand StopCommand { get; set; }

    #region ctor

    private IStudioInterface _appContext;
    private readonly IEventAggregator _ea;
    private IStorageService _storageService;

    public PerformanceViewModel(IEventAggregator ea, IStorageService storageService,IStudioInterface studioInterface)
    {
        _appContext = studioInterface;
        _ea = ea;
        _storageService = storageService;
        _enableLighthouse = storageService?.ConfigModel?.PerformanceTestConfig?.EnableLighthouse ?? false;
        _lighthouseUrl = storageService?.ConfigModel?.PerformanceTestConfig?.LighthouseUrl ?? string.Empty;

        RunPerfCommand = new DelegateCommand(OnRunPerformanceTest);

        StopCommand = new DelegateCommand(OnStop);

        _ea.GetEvent<AiRunPerformanceTestEvent>().Subscribe(() =>
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (RunPerfCommand.CanExecute())
                    OnRunPerformanceTest();
            });
        }, ThreadOption.UIThread);


        _ea.GetEvent<UserConfigChangedEvent>().Subscribe(LoadAllData);

    }

    #endregion

    #region 命令实现

    private void LoadAllData()
    {
        var usermodel = _storageService.ConfigModel.UserConfig;
        Url = usermodel.Url;
        UserName = usermodel.Username;
        PassWord = usermodel.Password;
        WebsiteTitle = _storageService.ConfigModel.PerformanceTestConfig.WebsiteTitle;
        LogService.Instance.AddLog("PerfTestView", "数据已加载");
    }

    /// <summary>
    /// 根据可测试菜单列表构建分组视图模型。
    /// 规则：MenuNameAll 中第一个 "→" 之前的部分为分组键。
    /// </summary>
    private void BuildMenuGroups(List<MenuItem> testableMenus)
    {
        MenuGroups.Clear();
        _menuItemMap.Clear();

        var groupDict = new Dictionary<string, MenuGroupItem>(StringComparer.Ordinal);

        foreach (var menu in testableMenus)
        {
            string groupKey = menu.MenuNameAll.Contains('→')
                ? menu.MenuNameAll.Split('→')[0].Trim()
                : menu.MenuName;

            if (!groupDict.TryGetValue(groupKey, out var group))
            {
                group = new MenuGroupItem { GroupName = groupKey };
                groupDict[groupKey] = group;
                MenuGroups.Add(group);
            }

            var item = new MenuTestItem { Menu = menu };
            group.Children.Add(item);

            _menuItemMap[menu.MenuCode] = item;
        }
    }

    private void OnPerfProgress(object? sender, PerfProgressEventArgs e)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            if (!_menuItemMap.TryGetValue(e.Menu.MenuCode, out var item)) return;

            var group = MenuGroups.FirstOrDefault(g => g.Children.Contains(item));

            switch (e.Stage)
            {
                case PerfProgressStage.Started:
                    item.Status = MenuTestStatus.Running;
                    if (group != null)
                    {
                        group.IsExpanded = true;
                        group.RefreshStatus();
                    }
                    break;

                case PerfProgressStage.Completed when e.Record != null:
                    bool isError = e.Record.Status == PerformanceStatus.Error;
                    item.Status = isError ? MenuTestStatus.Failed : MenuTestStatus.Passed;
                    item.LoadTimeMs = isError ? 0 : e.Record.LoadTimeMs;
                    // 兼容 PerformanceRecord 可能没有 ErrorMessage 属性的情况
                    item.ErrorMessage = isError
                        ? (TryGetErrorMessage(e.Record) ?? "执行失败")
                        : null;
                    if (group != null) group.RefreshStatus();
                    break;

                case PerfProgressStage.Completed:
                    item.Status = MenuTestStatus.Failed;
                    item.ErrorMessage = "未知错误";
                    if (group != null) group.RefreshStatus();
                    break;
            }
        });
    }

    /// <summary>
    /// 安全提取错误消息（兼容 PerformanceRecord 各版本字段命名）
    /// </summary>
    private static string? TryGetErrorMessage(PerformanceRecord record)
    {
        // 通过反射兼容字段名差异，避免直接依赖不确定的属性名
        var type = record.GetType();
        foreach (var name in new[] { "ErrorMessage", "Error", "Remark", "Message" })
        {
            var prop = type.GetProperty(name);
            if (prop != null)
            {
                var val = prop.GetValue(record) as string;
                if (!string.IsNullOrEmpty(val)) return val;
            }
        }
        return null;
    }

    private void OnStop()
    {
        if (!IsRunning) return;
        _isCancelRequested = true;

        Application.Current.Dispatcher.Invoke(() =>
        {
            StopButtonText = "Stopping...";
            IsStopButtonEnable = false;
        });

        _cts?.Cancel();
        LogService.Instance.AddLog("PerformanceView", "停止指令已发送，等待当前步骤完成", "warning");
    }

    private async void OnRunPerformanceTest()
    {
        if (IsRunning) return;

        _cts = new CancellationTokenSource();

        try
        {
            IsRunning = true;
            IsBusy = true;
            IsRunAllButtonEnable = false;
            _ea.GetEvent<OpenLogPanelEvent>().Publish();
            _isCancelRequested = false;
            IsStopButtonEnable = true;
            _storageService.LogActivity(action: "执行了", target: "页面性能测试", user: "admin", status: "Success");

            var config = _storageService.ConfigModel.PerformanceTestConfig;

            LogService.Instance.AddLog("PerformanceView",
                $"============ 开始性能测试: {config.WebsiteTitle} =============", "alert");

            if (config.ExcludeKeywords.Any())
            {
                config.MenuFilter = menu =>
                    !config.ExcludeKeywords.Any(k =>
                        (menu.MenuNameAll ?? menu.MenuName).Contains(k));
            }

            // ★★★ 2026-11-17：agent 发起的请求可以带参数（阈值 / 只看指定页面）。
            //   阈值只在本次生效，跑完还原——否则会悄悄改掉用户在界面上的配置。
            int keepPassMs = config.Thresholds.PassMs;
            string keepProfile = config.NetworkProfile;
            if (PerfRunBridge.PendingRequest is { } runReq)
            {
                // ★ 2026-11-17（第 2 步）：网络档也只对本次生效。限速会改变测得的时长，
                //   写进配置就等于悄悄换了口径 —— 历史曲线与基线会全部失效。
                if (!string.IsNullOrWhiteSpace(runReq.NetworkProfile))
                {
                    config.NetworkProfile = PerfBaselineStore.NormalizeProfile(runReq.NetworkProfile);
                    LogService.Instance.AddLog("PerformanceView",
                        $"本次网络档 {config.NetworkProfile}（不写入配置）", "info");
                }

                if (runReq.ThresholdMs > 0)
                {
                    config.Thresholds.PassMs = runReq.ThresholdMs;
                    LogService.Instance.AddLog("PerformanceView",
                        $"本次使用阈值 {runReq.ThresholdMs}ms（不写入配置）", "info");
                }

                if (runReq.Filters.Count > 0)
                {
                    var filters = runReq.Filters;
                    var exclude = config.ExcludeKeywords?.ToList() ?? new List<string>();
                    config.MenuFilter = menu =>
                    {
                        string name = menu.MenuNameAll ?? menu.MenuName ?? "";
                        return filters.Any(f => name.Contains(f, StringComparison.OrdinalIgnoreCase))
                            && !exclude.Any(k => name.Contains(k));
                    };
                    LogService.Instance.AddLog("PerformanceView",
                        $"本次只测包含 [{string.Join(", ", filters)}] 的页面", "info");
                }
            }

            var perfTestService = new PerfTestService(config);

            perfTestService.Progress += OnPerfProgress;

            try
            {
                // ★ 2026-12-02（C3 业务侧）：一次巡检 = 一条任务账。
                //   建账失败返回 null，巡检照常跑（账是旁路证据，不是执行前提）。
                _inspectionTaskId = InspectionTaskLedger.Start(
                    $"性能巡检 {DateTime.Now:MM-dd HH:mm}",
                    Core.Models.AgentPlanMode.CurrentSessionId);

                await RunWithProgressAsync(perfTestService, config);
            }
            finally
            {
                if (config.Thresholds.PassMs != keepPassMs) config.Thresholds.PassMs = keepPassMs;
                if (config.NetworkProfile != keepProfile) config.NetworkProfile = keepProfile;
            }
        }
        catch (OperationCanceledException)
        {
            // 用户点停止：账要结清，否则重启后被恢复成 Interrupted，看起来像崩了
            InspectionTaskLedger.Cancel(_inspectionTaskId, "用户手动停止");
            LogService.Instance.AddLog("PerformanceView", "性能测试已手动停止", "warning");
            PerfRunBridge.Fail("性能测试被手动停止，没有得到完整结果。");
        }
        catch (Exception ex)
        {
            InspectionTaskLedger.Finish(_inspectionTaskId, ok: false, reason: ex.Message);
            LogService.Instance.AddLog("PerformanceView", $"执行出错: {ex.Message}", "error");
            PerfRunBridge.Fail($"性能测试执行出错：{ex.Message}");
        }
        finally
        {
            _inspectionTaskId = null;

            Application.Current.Dispatcher.Invoke(() =>
            {
                IsRunning = false;
                IsBusy = false;
                IsRunAllButtonEnable = true;
                StopButtonText = "STOP";
                _cts?.Dispose();
                _cts = null;
                IsStopButtonEnable = false;
            });
        }
    }

    private async Task RunWithProgressAsync(
        PerfTestService perfTestService,
        PerformanceTestConfig config)
    {
        using var playwright = await Playwright.CreateAsync();

        IBrowser? browser = null;

        int connectRetry = 0;

        while (connectRetry < 3)
        {
            try
            {
                browser = await playwright.Chromium.ConnectOverCDPAsync("http://127.0.0.1:9222");
                break;
            }
            catch
            {
                LogService.Instance.AddLog("PerformanceView",$"等待端口就绪 ({++connectRetry}/3)...", "info");
                await Task.Delay(500);
            }
        }

        if (browser == null)
        {
            LogService.Instance.AddLog("PerformanceView", "无法连接到 Playwright，调试端口未响应。", "error");
            return;
        }

        IPage? page = browser.Contexts.SelectMany(c => c.Pages)
                      .FirstOrDefault(p =>
                          !p.Url.StartsWith("extension://") &&
                          !p.Url.Contains("background"));

        if (page == null)
            page = await browser.Contexts[0].NewPageAsync();

        // ★★★ 2026-11-17（第 2 步）：网络档。默认 off 什么都不做；
        //   选了档位就施加限速，`await using` 保证方法退出（含异常/取消）时一定还原。
        var throttleProfile = PerfNetworkThrottle.Resolve(config.NetworkProfile);
        await using var throttleGuard = await PerfNetworkThrottle.AcquireAsync(page, throttleProfile);
        if (throttleProfile is not null)
        {
            LogService.Instance.AddLog("PerformanceView",
                $"已施加网络限速: {throttleProfile.Display}（跑完自动还原）", "warning");
        }

        // ── 阶段 1：先挂菜单监听，再登录（登录会触发菜单接口）
        // 监听任务内部自带缓存/DOM 兜底，这里必须 await 到它结束：
        // 半路用 WaitAsync 放弃，任务之后抛出的异常没人观察，会变成"未处理异常"弹窗。
        InspectionTaskLedger.Begin(_inspectionTaskId, InspectionTaskLedger.PhaseLogin);
        using var menuCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var menuTask = perfTestService.FetchMenuItemAsync(page, menuCts.Token, waitSeconds: 20);
        _ = menuTask.ContinueWith(t => { _ = t.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        bool loggedIn = await LoginAsync(page);

        List<MenuItem> menuList;
        if (loggedIn)
        {
            try
            {
                menuList = await menuTask;
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("PerformanceView", $"菜单获取失败: {ex.Message}", "warning");
                menuList = new List<MenuItem>();
            }
        }
        else
        {
            // 没登录成功，菜单接口不会发生：立刻收掉监听，只做一次短促的本地兜底
            menuCts.Cancel();
            try { await menuTask; }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("PerformanceView", $"菜单监听结束: {ex.Message}", "warning");
            }

            menuList = await perfTestService.ParseMenuFromLocalStorageAsync(page, 3000);
            if (menuList.Count == 0)
                menuList = await perfTestService.ParseMenuFromDomAsync(page);

            if (menuList.Count > 0)
            {
                LogService.Instance.AddLog("PerformanceView",
                    $"未确认登录状态，但已从本地缓存/DOM 取得 {menuList.Count} 个菜单项，继续执行。", "warning");
            }
        }

        if (menuList.Count == 0)
        {
            InspectionTaskLedger.Abort(_inspectionTaskId, InspectionTaskLedger.PhaseLogin,
                "no-menu", loggedIn ? "已登录但没取到菜单项" : "未取到菜单项（可能没登录成功）");
            LogService.Instance.AddLog("PerformanceView",
                loggedIn
                    ? "已登录但未获取到任何菜单项，性能测试中止。请确认控制台菜单已加载完成（接口、本地缓存、DOM 均未命中）。"
                    : "未获取到任何菜单项，性能测试中止。请确认被测系统可正常登录后重试。", "error");
            return;
        }

        // 分类
        var noPathMenus = menuList.Where(m =>
            string.IsNullOrWhiteSpace(m.ResourceUrl) ||
            m.ResourceUrl.Trim() == "#" ||
            m.ResourceType == "3").ToList();

        var hasPathMenus = menuList.Except(noPathMenus).ToList();
        var excludedMenus = hasPathMenus
            .Where(m => !(config.MenuFilter?.Invoke(m) ?? true)).ToList();
        var testableMenus = hasPathMenus.Except(excludedMenus).ToList();

        LogService.Instance.AddLog("PerformanceView",
            $"【菜单】总计:{menuList.Count} = 无路径目录:{noPathMenus.Count} + 配置过滤:{excludedMenus.Count} + 可测试:{testableMenus.Count}",
            "notice");

        InspectionTaskLedger.Done(_inspectionTaskId, InspectionTaskLedger.PhaseLogin,
            [$"可测试页面 {testableMenus.Count} 个"]);

        // ── 在 UI 线程构建分组（Progress 事件之前完成）
        Application.Current.Dispatcher.Invoke(() => BuildMenuGroups(testableMenus));

        // ── 阶段 2：顺序测试，每个菜单会触发 Progress 事件
        if (config.TestMenuPage && testableMenus.Any())
        {
            LogService.Instance.AddLog("PerformanceView",
                $"开始执行 {testableMenus.Count} 个页面的响应测试...", "notice");

            InspectionTaskLedger.Begin(_inspectionTaskId, InspectionTaskLedger.PhasePages);

            LogService.Instance.AddLog("PerformanceView",
                $"进程内存（巡检开始）：{CurrentMemoryMb()} MB" +
                (config.MemoryGuardMb > 0 ? $"，软上限 {config.MemoryGuardMb} MB" : ""), "info");

            bool isFirst = true;
            try
            {
                foreach (var menu in testableMenus)
                {
                    _cts.Token.ThrowIfCancellationRequested();

                    if (isFirst)
                    {
                        isFirst = false;
                        if (menu.RouteType != "1")
                            await ClearFirstIframeAsync(page, menu.Id);
                    }

                    await perfTestService.ClickMenuAndMeasureAsync(page, menu, _cts.Token);
                    await Task.Delay(300, _cts.Token);
                }
            }
            catch (PerfRunAbortedException ex)
            {
                // ★ 2026-11-17：浏览器死亡/内存超限 ⇒ 立刻停整轮。
                //   继续跑只会把剩下每页都记成"出错"，还会把本进程拖到 OOM 崩溃。
                InspectionTaskLedger.Fail(_inspectionTaskId, InspectionTaskLedger.PhasePages,
                    "perf-aborted", ex.Message);
                LogService.Instance.AddLog("PerformanceView",
                    $"巡检中止：{ex.Message}（已测 {perfTestService.MeasuredCount} 页，已测数据照常出报告）", "warning");
            }

            if (!perfTestService.Aborted)
            {
                InspectionTaskLedger.Done(_inspectionTaskId, InspectionTaskLedger.PhasePages,
                    [$"已测 {perfTestService.MeasuredCount} 页"]);
            }

            LogService.Instance.AddLog("PerformanceView",
                $"进程内存（巡检结束）：{CurrentMemoryMb()} MB", "info");
        }

        if (perfTestService.Aborted)
        {
            // 浏览器已经没了，自定义功能点必然全错——跳过并说清楚
            InspectionTaskLedger.Skip(_inspectionTaskId, InspectionTaskLedger.PhaseCustom,
                "巡检已中止（浏览器不可用），自定义功能点必然全错");
            LogService.Instance.AddLog("PerformanceView",
                "巡检已中止，跳过自定义功能点测试", "warning");
        }
        else if (config.TestCustomFunc && config.CustomFunctions.Any())
        {
            InspectionTaskLedger.Begin(_inspectionTaskId, InspectionTaskLedger.PhaseCustom);
            LogService.Instance.AddLog("PerformanceView", "开始执行自定义功能点测试...", "info");
            await Task.Delay(1000, _cts.Token);

            foreach (var func in config.CustomFunctions)
            {
                _cts.Token.ThrowIfCancellationRequested();
                await perfTestService.TestCustomFunctionAsync(page, func, menuList, _cts.Token);
            }

            InspectionTaskLedger.Done(_inspectionTaskId, InspectionTaskLedger.PhaseCustom,
                [$"自定义功能点 {config.CustomFunctions.Count} 项"]);
        }
        else
        {
            // 本次没开/没配：记"跳过"而不是留一个永远 Pending 的步骤
            InspectionTaskLedger.Skip(_inspectionTaskId, InspectionTaskLedger.PhaseCustom, "本次未启用");
        }

        // ── 阶段 3：生成报告
        InspectionTaskLedger.Begin(_inspectionTaskId, InspectionTaskLedger.PhaseReport);
        var perfResult = new PerformanceTestResult { StartTime = DateTime.Now };
        perfResult.Records.AddRange(perfTestService.Records);
        perfResult.EndTime = DateTime.Now;
        perfResult.AbortReason = perfTestService.AbortReason;

        // ── 第 3 步：Lighthouse 可选评分（默认关，一次 30~60 秒）──────────
        bool wantLighthouse = PerfRunBridge.PendingRequest?.EnableLighthouse ?? config.EnableLighthouse;
        if (wantLighthouse)
        {
            // 目标优先级：本次请求 → 界面配置 → 最慢的非出错页 → 当前页
            string target = LighthouseExporter.PickTarget(
                perfResult.Records,
                string.IsNullOrWhiteSpace(PerfRunBridge.PendingRequest?.LighthouseUrl)
                    ? config.LighthouseUrl
                    : PerfRunBridge.PendingRequest!.LighthouseUrl,
                page.Url);

            LogService.Instance.AddLog("PerformanceView",
                $"开始 Lighthouse 评分：{target}（连接 9222 复用登录态，约 30~60 秒）...", "info");

            // ★★★ 2026-11-19：**先把这个页面顶到前台**。
            //   Chromium 对"不可见的标签/被遮挡的窗口"会暂停渲染，Lighthouse 一旦连的是
            //   一个不渲染的 target，就只会得到 NO_FCP（用户报的就是这条）。
            //   顶到前台是我们在这一侧唯一能做对的事；剩下的如果还不行，由 RunWithFallbackAsync
            //   换独立无头浏览器兜底。
            try { await page.BringToFrontAsync(); } catch { /* 不支持就跳过，不影响主流程 */ }

            // 登录态随 Cookie 走：回退到独立无头浏览器时要把这份登录态带过去，
            // 否则评的是登录页（分数看着很好，其实毫无意义）。
            IReadOnlyList<Microsoft.Playwright.Cookie>? cookies = null;
            try
            {
                var raw = await page.Context.CookiesAsync();
                cookies = raw.Select(c => new Microsoft.Playwright.Cookie
                {
                    Name = c.Name,
                    Value = c.Value,
                    Domain = c.Domain,
                    Path = c.Path,
                    Expires = c.Expires,
                    HttpOnly = c.HttpOnly,
                    Secure = c.Secure,
                    SameSite = c.SameSite,
                }).ToList();
            }
            catch { }

            perfResult.Lighthouse = await LighthouseExporter
                .RunWithFallbackAsync(target, cookies, timeoutSec: 240, _cts?.Token ?? CancellationToken.None);

            var lh = perfResult.Lighthouse;
            if (lh.Ok)
            {
                LogService.Instance.AddLog("PerformanceView",
                    $"Lighthouse 性能分 {lh.Score100}（LCP {lh.LcpMs:F0}ms / TBT {lh.TbtMs:F0}ms / CLS {lh.Cls:F3}）"
                    + (string.IsNullOrWhiteSpace(lh.Note) ? "" : $"｜{lh.Note}"),
                    lh.Score100 >= 90 ? "success" : lh.Score100 >= 50 ? "warning" : "error");
            }
            else
            {
                // 导出失败不算测试失败：报告里保留原因，性能数据照常可用
                LogService.Instance.AddLog("PerformanceView",
                    $"Lighthouse 未产出评分：{lh.Error}", "warning");
            }
        }

        var reportService = new PerfTestReportService(_storageService);
        string html = reportService.GenerateHtml(null, Array.Empty<TestCaseItem>(), perfResult, "性能测试报告");
        string md = reportService.GenerateMarkdown(null, Array.Empty<TestCaseItem>(), perfResult);

        var productModel = _appContext.CurrentProductModel;
        var p = productModel.ProductName;
        var v = productModel.ActiveVersionModel.VersionNumber;
        var name = $"{p}_{v}_性能报告";

        reportService.Save(html, md, p, v, name);

        InspectionTaskLedger.Done(_inspectionTaskId, InspectionTaskLedger.PhaseReport,
            [$"报告 {p}_{v}_性能报告"]);

        // ── 基线对比（2026-11-17 第 2 步）──────────────────────────────
        // 顺序很重要：先读旧基线做对比，再把本次写回去。反过来永远"没有回归"。
        string profile = PerfBaselineStore.NormalizeProfile(config.NetworkProfile);
        var previous = PerfBaselineStore.Load(p, v, profile);
        var regressions = PerfBaselineStore.Compare(previous, perfResult.Records);

        var summary = PerfRunSummary.From(
            perfResult,
            config.Thresholds.PassMs,
            perfResult.EndTime - perfResult.StartTime);

        summary.NetworkProfile = profile;
        summary.Regressions = regressions;
        summary.Lighthouse = perfResult.Lighthouse;
        summary.Aborted = perfTestService.Aborted;
        summary.AbortReason = perfTestService.AbortReason;

        PerfBaselineStore.Save(
            PerfBaselineStore.FromResult(perfResult, p, v, profile, config.Thresholds.PassMs));

        if (previous is null)
        {
            LogService.Instance.AddLog("PerformanceView",
                "已建立性能基线（下次跑完会自动比出回归）", "info");
        }
        else if (regressions.Count > 0)
        {
            LogService.Instance.AddLog("PerformanceView",
                $"与基线相比 {regressions.Count} 项回归（>{PerfBaselineStore.RegressionRatio:P0}）："
                + string.Join("；", regressions.Take(3).Select(x => x.Text())), "warning");
        }
        else
        {
            LogService.Instance.AddLog("PerformanceView", "与基线相比无回归", "success");
        }

        // ★ 2026-11-17：把结果摘要交回 agent（此前它只能"已指令切换"，读不到任何数）
        PerfRunBridge.Report(summary);

        // ★ 2026-12-02（C3 业务侧）：整轮结账。中止的巡检记 Failed 并写明原因 ——
        //   账要能回答"这次到底跑完没"，而不是停在 Running 等下次启动被恢复成 Interrupted。
        InspectionTaskLedger.Finish(_inspectionTaskId, ok: !perfTestService.Aborted,
            reason: perfTestService.AbortReason);
    }

    /// <summary>本进程当前占用（MB）。巡检前后各打一行，出事时能看出是"泄漏"还是"本来就满"。</summary>
    private static long CurrentMemoryMb()
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            return proc.WorkingSet64 / (1024 * 1024);
        }
        catch { return -1; }
    }

    private static async Task ClearFirstIframeAsync(IPage page, string menuId)
    {
        await page.EvaluateAsync("""
        async (resourceId) => {
            await new Promise(resolve => {
                let times = 15;
                const iv = setInterval(() => {
                    const frame = document.querySelector(`[name="radpFrame${resourceId}"]`);
                    if (frame) frame.remove();
                    if (--times <= 0) { clearInterval(iv); resolve(); }
                }, 100);
            });
        }
    """, menuId);
    }

    // 各被测系统登录表单结构不同（radp 壳用 placeholder，旧站点用 name=username），
    // 统一按"配置选择器 → 常见选择器"逐个探测，避免死等某个不存在的元素。
    private static readonly string[] DefaultUserSelectors =
    {
        "input[placeholder='请输入登录名']",
        "input[placeholder*='登录名']",
        "input[placeholder*='账号']",
        "input[placeholder*='用户名']",
        "input[name='username']",
        "input[name='userName']"
    };

    private static readonly string[] DefaultPasswordSelectors =
    {
        "input[placeholder='请输入密码']",
        "input[name='password']",
        "input[type='password']"
    };

    private static readonly string[] DefaultLoginButtonSelectors =
    {
        "button:has-text('登录')",
        "button[type='submit']",
        ".el-button--primary:has-text('登录')"
    };

    public async Task<bool> LoginAsync(IPage page)
    {
        var profile = SiteProfile.Current;
        try
        {
            string loginUrl = string.IsNullOrWhiteSpace(profile.LoginUrl) ? Url : profile.LoginUrl;
            LogService.Instance.AddLog("PerformanceView", $"正在导航至登录页: {loginUrl}", "info");

            await page.GotoAsync(loginUrl, new()
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 30000
            });

            var userSelector = await FindFirstSelectorAsync(
                page, BuildSelectors(profile.UserSelector, DefaultUserSelectors), 10000);

            if (userSelector == null)
            {
                if (await IsLoggedInPageAsync(page))
                {
                    LogService.Instance.AddLog("PerformanceView", "自动恢复登录状态，无需重复登录。", "notice");
                    return true;
                }

                string title = "";
                try { title = await page.TitleAsync(); } catch { }
                LogService.Instance.AddLog("PerformanceView",
                    $"未检测到登录表单（当前页面: {page.Url}，标题: {title}），请检查登录地址或站点选择器配置。", "error");
                return false;
            }

            var pwdSelector = await FindFirstSelectorAsync(
                page, BuildSelectors(profile.PasswordSelector, DefaultPasswordSelectors), 5000);
            if (pwdSelector == null)
            {
                LogService.Instance.AddLog("PerformanceView", "未检测到密码输入框，登录中止。", "error");
                return false;
            }

            var buttonSelector = await FindFirstSelectorAsync(
                page, BuildSelectors(profile.LoginButtonSelector, DefaultLoginButtonSelectors), 5000);
            if (buttonSelector == null)
            {
                LogService.Instance.AddLog("PerformanceView", "未检测到登录按钮，登录中止。", "error");
                return false;
            }

            await page.FillAsync(userSelector, UserName, new() { Timeout = 8000 });
            await Task.Delay(300);
            await page.FillAsync(pwdSelector, PassWord, new() { Timeout = 8000 });
            await Task.Delay(300);
            await page.ClickAsync(buttonSelector, new() { Timeout = 8000 });

            var deadline = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < deadline)
            {
                if (await IsLoggedInPageAsync(page))
                {
                    LogService.Instance.AddLog("PerformanceView", $"登录成功（{page.Url}）", "notice");
                    return true;
                }
                await Task.Delay(400);
            }

            LogService.Instance.AddLog("PerformanceView",
                $"已提交登录，但 25 秒内未确认进入主界面（当前页面: {page.Url}）。", "warning");
            return false;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("PerformanceView", $"登录异常: {ex.Message}", "error");
            return false;
        }
    }

    private static List<string> BuildSelectors(string? configured, IEnumerable<string> defaults)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) list.Add(configured);
        foreach (var selector in defaults)
        {
            if (!list.Contains(selector)) list.Add(selector);
        }
        return list;
    }

    private static async Task<string?> FindFirstSelectorAsync(
        IPage page, IReadOnlyList<string> selectors, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        do
        {
            foreach (var selector in selectors)
            {
                try
                {
                    // 登录页常有多套表单（扫码/账号），只认可见的那个，避免填到隐藏输入框
                    var locator = page.Locator(selector).First;
                    if (await locator.CountAsync() > 0 && await locator.IsVisibleAsync())
                        return selector;
                }
                catch
                {
                    // 选择器非法 / 页面导航中，换下一个
                }
            }
            await Task.Delay(250);
        } while (DateTime.UtcNow < deadline);

        return null;
    }

    private static async Task<bool> IsLoggedInPageAsync(IPage page)
    {
        var url = page.Url ?? string.Empty;
        if (url.Length == 0 || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            return false;

        var profile = SiteProfile.Current;
        if (profile.LoggedInPathSegments?.Any(s =>
                !string.IsNullOrWhiteSpace(s) && url.Contains(s, StringComparison.OrdinalIgnoreCase)) == true)
            return true;

        if (url.Contains("/index/appframe", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("/Home/Index", StringComparison.OrdinalIgnoreCase))
            return true;

        if (url.Contains("/login", StringComparison.OrdinalIgnoreCase))
            return false;

        // 剩下的是"顶层路由"形态：以页面里已有主壳（radp iframe 或菜单）为准，
        // 避免把仍停在登录页的根地址误判成已登录。
        if (page.Frames.Any(f =>
                (f.Name ?? "").StartsWith("radpFrame", StringComparison.OrdinalIgnoreCase)))
            return true;

        try
        {
            return await page.Locator(".el-menu-item, [data-menu-id], li.menu-item, .nav-item").CountAsync() > 0;
        }
        catch
        {
            return false;
        }
    }

    #endregion

    #region Navigate

    public void OnNavigatedTo(NavigationContext navigationContext)
    {
        LoadAllData();

        if (navigationContext.Parameters.TryGetValue<string>("AutoRun", out var action))
        {
            Application.Current.Dispatcher.BeginInvoke(new Action(async () =>
            {
                await Task.Delay(200);
                if (action == "Perf")
                {
                    if (RunPerfCommand.CanExecute()) OnRunPerformanceTest();
                }
            }));
        }
    }

    public bool IsNavigationTarget(NavigationContext navigationContext) => true;
    public void OnNavigatedFrom(NavigationContext navigationContext) { }

    #endregion
}
