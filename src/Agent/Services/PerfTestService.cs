using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Microsoft.Playwright;
using Newtonsoft.Json;
using Core.Services;
using System.Text;

namespace Agent.Services;

public class StepPerfTimer : IDisposable
{
    private readonly string _name;
    private readonly string _funcType;
    private readonly PerformanceTestConfig _config;
    private readonly PerfTestService _service;
    private readonly System.Diagnostics.Stopwatch _sw;
    private bool _stopped;

    internal StepPerfTimer(string name, string funcType,
        PerformanceTestConfig config, PerfTestService service)
    {
        _name = name;
        _funcType = funcType;
        _config = config;
        _service = service;
        _sw = System.Diagnostics.Stopwatch.StartNew();
    }

    public void Stop(bool success, string remark = "")
    {
        if (_stopped) return;
        _stopped = true;
        _sw.Stop();

        if (success)
            _service.AddRecord(_name, _funcType, _sw.ElapsedMilliseconds, _config, remark);
        else
            _service.AddErrorRecord(_name, _funcType, remark);
    }

    public void Dispose()
    {
        if (!_stopped) Stop(true); // 未手动 Stop 视为成功
    }
}

/// <summary>
/// 巡检必须整体停下来(而不是"这一页出错")的情形:浏览器进程死了,内存到顶了.
/// <para>为什么单独一个异常类型:<c>ClickMenuAndMeasureAsync</c> 原来把所有异常都吞成一条
/// "出错"记录,于是浏览器在第 14 页崩掉后,剩下 16 页每页都"成功"记一条 Process exited,
/// 报告看起来像"16 个页面自己坏了",真实原因是**浏览器已经没了**.</para>
/// </summary>
/// <summary>
/// 整轮中止(浏览器进程退出 / 内存超限 / 工作流中断).
///
/// <para>★ 2026-11-18:实现 <see cref="Core.Models.IFatalToolError"/>,于是 <c>ToolError.Classify</c>
/// 会把它归成 <c>Fatal</c> 而不是 <c>UpstreamBroken</c>——两者的处置完全不同:前者是"停下整轮",
/// 后者是"换个方式再试".混在一起就会重演 11-17 那次"整轮中断被记成 16 个页面各自出错".</para>
/// </summary>
public sealed class PerfRunAbortedException(string reason)
    : Exception(reason), Core.Models.IFatalToolError
{
    public string FatalReason => Message;
}

public partial class PerfTestService : IPerfTestService
{
    private readonly PerformanceRunContext _perfCtx = new();

    /// <summary>本次是否已中止(浏览器死亡 / 内存超限).</summary>
    public bool Aborted { get; private set; }

    /// <summary>中止原因(人读).</summary>
    public string? AbortReason { get; private set; }

    /// <summary>已测页数(中止时用于说明"测到第几页").</summary>
    public int MeasuredCount => _perfCtx.PerfRecords.Count;

    private readonly PerformanceTestConfig _config;

    // ── 构造函数
    public PerfTestService(PerformanceTestConfig config)
    {
        _config = config;
    }

    // ── 公开结果访问 
    public IReadOnlyList<PerformanceRecord> Records => _perfCtx.PerfRecords;

    /// <summary>
    /// 每个菜单测试开始/完成时触发.
    /// 订阅者在 UI 线程之外收到通知,需要自行 Dispatch.
    /// </summary>
    public event EventHandler<PerfProgressEventArgs>? Progress;

    private void ReportStarted(MenuItem menu)
        => Progress?.Invoke(this, new PerfProgressEventArgs
        {
            Menu = menu,
            Stage = PerfProgressStage.Started
        });

    private void ReportCompleted(MenuItem menu, PerformanceRecord record)
        => Progress?.Invoke(this, new PerfProgressEventArgs
        {
            Menu = menu,
            Stage = PerfProgressStage.Completed,
            Record = record
        });

    internal void AddRecord(string name, string funcType, long ms,
    PerformanceTestConfig config, string remark = "")
    => _perfCtx.Record(name, funcType, ms, config, remark);

    internal void AddErrorRecord(string name, string funcType, string error)
        => _perfCtx.RecordError(name, funcType, error);

    //  1. 获取菜单列表(拦截 getUserPageResource 接口响应)
    public Task<List<MenuItem>> FetchMenuItemAsync(object pageHandle, CancellationToken ct = default)
        => FetchMenuItemAsync(pageHandle, ct, null);

    /// <summary>
    /// 同上,waitSeconds 可覆盖站点配置的菜单等待窗口(调用方已单独完成登录时可缩短失败路径).
    /// </summary>
    public async Task<List<MenuItem>> FetchMenuItemAsync(
        object pageHandle, CancellationToken ct, int? waitSeconds)
    {

        // 强转回 IPage
        if (pageHandle is not IPage page)
            throw new ArgumentException("参数必须是 Playwright 的 IPage 对象", nameof(pageHandle));

        var tcs = new TaskCompletionSource<List<MenuItem>>(TaskCreationOptions.RunContinuationsAsynchronously);

        // 监听接口响应(兼容新旧两个端点)
        // ★ 处理器必须在本方法返回前解绑:它可能在此后的页面跳转,浏览器连接释放后才被触发,
        //   那时 TextAsync 会抛 "Cannot access a disposed object: SemaphoreSlim";
        //   而且每轮测试都会挂一个新监听,不解绑会越积越多.
        async void OnResponse(object? sender, IResponse resp)
        {
            if (tcs.Task.IsCompleted) return;
            if (!resp.Url.Contains("getUserPageResource") &&
                !resp.Url.Contains("getStationPageResource"))
                return;

            try
            {
                string body = await resp.TextAsync();
                if (tcs.Task.IsCompleted) return;

                var result = ParseMenuResponse(body);
                if (result.Count > 0) tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                // 页面关闭 / 导航中断时读到一半失败属于正常现象,不刷 error
                if (!IsDisposedError(ex))
                    LogService.Instance.AddLog("PerfService",
                        $"解析菜单响应失败: {ex.Message}", "warning");
            }
        }

        page.Response += OnResponse;

        // ★ 等待窗口必须**覆盖登录耗时**:监听器是在登录前挂上的,
        //   而菜单接口只会在登录成功,控制台加载后才发生.
        //   调用方若已单独完成登录,可传更小的 waitSeconds 缩短失败路径.
        var profile = Core.Models.SiteProfile.Current;
        using var timeout = new CancellationTokenSource(
            Math.Max(5, waitSeconds ?? profile.MenuWaitSeconds) * 1000);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        // ★ 谁先到用谁:接口响应可能早就错过(页面已渲染完,响应在监听器挂上前就发生了),
        //   而前端登录后必然把整棵菜单树写进 localStorage(*_LOCAL_MENU_LIST).
        //   给 3s 宽限让**接口响应优先**(它带最新的权限/租户上下文),
        //   之后允许本地缓存抢先返回 —— 否则每轮都要干等满 60s 才拿到菜单(实测固定开销 64s).
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // 把站点配置的菜单缓存键正则注入页面(页面上下文里读取)
            try
            {
                await page.EvaluateAsync("""(pat) => { window.__MENU_CACHE_KEY__ = pat; }""",
                    profile.MenuCacheKeyPattern ?? "_LOCAL_MENU_LIST$");
            }
            catch { }

            while (!tcs.Task.IsCompleted)
            {
                linked.Token.ThrowIfCancellationRequested();

                if (sw.Elapsed.TotalSeconds >= 3)
                {
                    var cached = await ParseMenuFromLocalStorageOnceAsync(page);
                    if (cached.Count > 0)
                    {
                        LogService.Instance.AddLog("PerfService",
                            $"菜单接口响应未捕获（页面已加载），已从本地缓存解析到 {cached.Count} 个菜单项（{sw.Elapsed.TotalSeconds:F1}s）", "info");
                        tcs.TrySetResult(cached);
                        break;
                    }
                }

                await Task.Delay(500, linked.Token);
            }

            return await tcs.Task.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 兜底:本地缓存 → DOM
            var fromStorage = await ParseMenuFromLocalStorageAsync(page);
            if (fromStorage.Count > 0)
            {
                LogService.Instance.AddLog("PerfService",
                    $"菜单接口响应未捕获（页面已加载），已从本地缓存解析到 {fromStorage.Count} 个菜单项", "info");
                return fromStorage;
            }

            LogService.Instance.AddLog("PerfService",
                "等待菜单接口超时，尝试从 DOM 解析", "warning");
            return await ParseMenuFromDomAsync(page);
        }
        finally
        {
            try { page.Response -= OnResponse; } catch { }
            // 结果已由本地缓存/兜底路径给出时,迟到的响应不应再落在无人等待的 TCS 上
            tcs.TrySetCanceled();
        }
    }

    private static bool IsDisposedError(Exception ex)
        => ex is ObjectDisposedException ||
           ex.Message.Contains("disposed", StringComparison.OrdinalIgnoreCase);

    /// <summary>只读一次 localStorage 的菜单缓存(不做轮询).</summary>
    private async Task<List<MenuItem>> ParseMenuFromLocalStorageOnceAsync(IPage page)
    {
        try
        {
            string json = await page.EvaluateAsync<string>("""
                (() => {
                    const keyRe = new RegExp(window.__MENU_CACHE_KEY__ || '_LOCAL_MENU_LIST$', 'i');
                    for (let i = 0; i < localStorage.length; i++) {
                        const k = localStorage.key(i) || '';
                        if (!keyRe.test(k)) continue;
                        const v = localStorage.getItem(k);
                        if (v && v.length > 2) return v;
                    }
                    return '';
                })()
                """);

            if (string.IsNullOrWhiteSpace(json)) return new List<MenuItem>();
            return ParseMenuResponse(json);
        }
        catch (Microsoft.Playwright.PlaywrightException ex)
        {
            // about:blank / 不透明源上访问 localStorage 会抛 SecurityError ——
            // 这是"页面还没到真站点",不是错误,继续等即可(不必刷日志).
            if (ex.Message.Contains("localStorage") || ex.Message.Contains("SecurityError"))
                return new List<MenuItem>();
            return new List<MenuItem>();
        }
        catch { return new List<MenuItem>(); }
    }

    /// <summary>
    /// 从 localStorage 的菜单缓存解析菜单树.
    /// 前端(radp 框架)登录成功后会把 getUserPageResource 的原始响应写入
    /// localStorage 的"*_LOCAL_MENU_LIST"键 —— 这是唯一在"响应已错过"时还能拿到
    /// 完整菜单(含 resourceId / 子菜单)的来源.
    /// </summary>
    public async Task<List<MenuItem>> ParseMenuFromLocalStorageAsync(object pageHandle, int waitMs = 8000)
    {
        if (pageHandle is not IPage page) return new List<MenuItem>();

        try
        {
            // ★ 菜单缓存是控制台加载后**才写入** localStorage 的,登录刚完成时可能还没有 →
            //   这里轮询等待,别一读为空就判死刑.
            string json = string.Empty;
            var deadline = DateTime.UtcNow.AddMilliseconds(waitMs);
            do
            {
                json = await page.EvaluateAsync<string>("""
                    (() => {
                        const keyRe = new RegExp(window.__MENU_CACHE_KEY__ || '_LOCAL_MENU_LIST$', 'i');
                        for (let i = 0; i < localStorage.length; i++) {
                            const k = localStorage.key(i) || '';
                            if (!keyRe.test(k)) continue;
                            const v = localStorage.getItem(k);
                            if (v && v.length > 2) return v;
                        }
                        return '';
                    })()
                    """);

                if (!string.IsNullOrWhiteSpace(json)) break;
                await Task.Delay(400);
            } while (DateTime.UtcNow < deadline);

            if (string.IsNullOrWhiteSpace(json)) return new List<MenuItem>();

            var items = ParseMenuResponse(json);
            LogService.Instance.AddLog("PerfService",
                $"本地缓存菜单解析：{items.Count} 项", "info");
            return items;
        }
        catch (Exception ex)
        {
            if (IsDisposedError(ex))
            {
                LogService.Instance.AddLog("PerfService",
                    "页面/浏览器已关闭，跳过本地缓存菜单解析", "info");
                return new List<MenuItem>();
            }

            LogService.Instance.AddLog("PerfService",
                $"本地缓存菜单解析失败: {ex.Message}", "warning");
            return new List<MenuItem>();
        }
    }

    // ── 降级:从 DOM 直接解析菜单
    public async Task<List<MenuItem>> ParseMenuFromDomAsync(object pageHandle)
    {

        // 强转回 IPage
        if (pageHandle is not IPage page)
            throw new ArgumentException("参数必须是 Playwright 的 IPage 对象", nameof(pageHandle));
        var items = new List<MenuItem>();

        string json;
        try
        {
            json = await page.EvaluateAsync<string>("""
                (() => {
                    const result = [];
                    const selectors = [
                        '.el-menu-item[data-resource-id]',
                        '[data-menu-id]',
                        '.nav-item[data-id]',
                        'li.menu-item'
                    ];
                    let found = [];
                    for (const sel of selectors) {
                        found = [...document.querySelectorAll(sel)];
                        if (found.length > 0) break;
                    }
                    found.forEach((el, i) => {
                        const id   = el.dataset?.resourceId || el.dataset?.menuId || el.dataset?.id || String(i);
                        const name = (el.innerText || el.textContent || '').trim().split('\n')[0].trim();
                        if (name.length > 0 && name.length < 30)
                            result.push({ id, menuName: name, menuNameAll: name, resourceType: '2', routeType: '0', menuCode: id, iframeName: 'radpFrame' + id, resourceUrl: '' });
                    });
                    return JSON.stringify(result);
                })()
            """);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("PerfService",
                IsDisposedError(ex)
                    ? "页面/浏览器已关闭，跳过 DOM 菜单解析"
                    : $"DOM 菜单解析失败: {ex.Message}",
                "warning");
            return items;
        }

        try
        {
            var raw = JsonConvert.DeserializeObject<List<dynamic>>(json ?? "[]");
            foreach (var r in raw ?? new List<dynamic>())
            {
                items.Add(new MenuItem
                {
                    Id = r.id?.ToString() ?? "",
                    MenuName = r.menuName?.ToString() ?? "",
                    MenuNameAll = r.menuNameAll?.ToString() ?? "",
                    ResourceType = r.resourceType?.ToString() ?? "2",
                    RouteType = r.routeType?.ToString() ?? "0",
                    MenuCode = r.menuCode?.ToString() ?? "",
                    IframeName = r.iframeName?.ToString() ?? "",
                    ResourceUrl = r.resourceUrl?.ToString() ?? ""
                });
            }
        }
        catch { /* 解析失败返回空列表 */ }

        return items;
    }

    // ── 解析接口 JSON 响应,构建扁平菜单列表 
    public List<MenuItem> ParseMenuResponse(string responseBody)
    {
        var result = new List<MenuItem>();
        if (string.IsNullOrWhiteSpace(responseBody)) return result;

        // 接口被重定向到登录页/错误页时返回的是 HTML,硬解析只会得到
        // "Unexpected character ...: <" 这类毫无信息量的报错
        if (responseBody.TrimStart().StartsWith("<", StringComparison.Ordinal))
        {
            LogService.Instance.AddLog("PerfService",
                "菜单接口返回的是 HTML（通常是未登录或会话已失效），已跳过解析", "warning");
            return result;
        }

        try
        {
            var root = JsonConvert.DeserializeObject<dynamic>(responseBody);

            dynamic data;
            if (root is Newtonsoft.Json.Linq.JArray bareArray)
            {
                // ★ localStorage 里缓存的是**裸数组**(没有 {code,data} 外壳)——
                //   接口响应的外壳在写入前就被前端剥掉了,这里必须能直接吃数组.
                data = bareArray;
            }
            else
            {
                string code = root?.code?.ToString() ?? "";
                if (code != "1" && code != "200") return result;

                data = root?.data;
            }

            if (data == null) return result;

            void Traverse(dynamic nodes, MenuItem? parent, int level)
            {
                if (nodes == null) return;
                foreach (var node in nodes)
                {
                    string resourceType = node?.resourceType?.ToString() ?? "";
                    // 跳过页面控件(4),内嵌页面(5)
                    if (resourceType is "4" or "5") continue;

                    string id = node?.id?.ToString() ?? "";
                    string menuName = node?.resourceName?.ToString() ?? "";
                    string resourceUrl = node?.resourceUrl?.ToString() ?? "";
                    string routeType = node?.routeType?.ToString() ?? "0";
                    string menuCode = node?.resourceId?.ToString() ?? id;

                    string fullName = parent != null
                        ? $"{parent.MenuNameAll}→{menuName}"
                        : menuName;

                    // 目录(3)只递归,不加入结果
                    var item = new MenuItem
                    {
                        Id = id,
                        ResourceType = resourceType,
                        RouteType = routeType,
                        IframeName = $"radpFrame{id}",
                        IframeUrl = resourceUrl,
                        ResourceUrl = resourceUrl,
                        MenuCode = menuCode,
                        MenuName = menuName,
                        MenuNameAll = fullName,
                        Level = level
                    };

                    if (resourceType != "3") result.Add(item);

                    Traverse(node?.children, item, level + 1);
                }
            }

            Traverse(data, null, 1);

            // 一级菜单补全 iframeName(与 JS 版逻辑一致)
            for (int i = 0; i < result.Count; i++)
            {
                var m = result[i];
                if (m.ResourceType == "1" && string.IsNullOrEmpty(m.IframeUrl))
                {
                    var first = result.Skip(i + 1).FirstOrDefault(x =>
                        x.ResourceType == "2" &&
                        x.MenuNameAll.StartsWith(m.MenuName + "→") &&
                        !string.IsNullOrEmpty(x.IframeUrl));
                    if (first != null)
                    {
                        m.Id = first.Id;
                        m.IframeName = first.IframeName;
                        m.IframeUrl = first.IframeUrl;
                        m.RouteType = first.RouteType;
                        // m.MenuNameAll = first.MenuNameAll; // ⚠️ 建议注释掉这一行,保持一级菜单原本的名字
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("PerfService",
                $"ParseMenuResponse 失败: {ex.Message}", "error");
        }
        return result;
    }

    //  2. 点击菜单并计时(对应 JS 版 clickOneMenuByPostMessage)
    public async Task<PerformanceRecord> ClickMenuAndMeasureAsync(
        object pageHandle, MenuItem menu, CancellationToken ct = default)
    {
        // 强转回 IPage
        if (pageHandle is not IPage page)
            throw new ArgumentException("参数必须是 Playwright 的 IPage 对象", nameof(pageHandle));

        // ── 0. 先确认还测得下去(2026-11-17 事故:浏览器第 14 页死亡后仍继续跑了 16 页)
        EnsureCanContinue(page);

        // ── 通知:开始测试该菜单
        ReportStarted(menu);

        // ★★★ 2026-11-17(第 2 步):跳转**之前**取性能基线.
        //   SPA 里 buffered 条目是"应用启动以来"的累计值,不设下界会把启动时的 LCP
        //   算到本次菜单头上;基线里的 timeOrigin 还能区分"同文档增量"与"新文档全篇".
        string? vitalsBaseline = _config.CollectVitals
            ? await PerfVitalsCollector.CaptureBaselineAsync(page, menu.IframeName).ConfigureAwait(false)
            : null;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // 通过 postMessage 跳转(与 JS 版完全一致)
            await page.EvaluateAsync("""
                (resourceId) => {
                    window.postMessage(JSON.stringify({
                        postName: "radp::jumpMenu",
                        data: { value: resourceId, params: {}, isReset: false }
                    }), "*");
                }
            """, menu.MenuCode);

            // 执行对应策略(等待页面就绪)
            var strategy = GetStrategy(menu);

            IPage? targetFrame = null;
            if (menu.RouteType != "1")
            {
                // iframe 页面:等待 iframe 出现
                targetFrame = null; // 使用 page.Frame() 定位
                await WaitForIframeAsync(page, menu.IframeName, ct);
            }

            await ExecStrategyAsync(page, menu.IframeName, strategy, ct);

            sw.Stop();

            // ★ 采集 Web Vitals(失败只让指标缺失,不影响本次记录)
            WebVitals? vitals = null;
            if (_config.CollectVitals)
            {
                vitals = await PerfVitalsCollector
                    .CollectAsync(page, menu.IframeName, vitalsBaseline)
                    .ConfigureAwait(false);
            }

            var rec = _perfCtx.Record(menu.MenuNameAll, "菜单页面", sw.ElapsedMilliseconds, _config);
            rec.Vitals = vitals;

            // ★ 2026-11-17:记下这页的真实地址(Lighthouse 要“测指定页”得先知道地址).
            //   iframe 页取 iframe 自己的 Url,否则取主文档;取不到就留空(不编造).
            try
            {
                var frame = string.IsNullOrWhiteSpace(menu.IframeName)
                    ? null
                    : page.Frames.FirstOrDefault(f => f.Name == menu.IframeName);
                rec.PageUrl = frame?.Url ?? page.Url ?? "";
            }
            catch
            {
                rec.PageUrl = "";
            }

            LogService.Instance.AddLog("PerfService",
                FormatPerfLog(rec), GetLogLevel(rec.Status));

            // ── 通知:菜单测试完成
            ReportCompleted(menu, rec);

            // 关闭非激活的 Tag(防止内存堆积,对应 JS 版的标签清理逻辑)
            await CloseInactiveTabsAsync(page);

            return rec;
        }
        catch (PerfRunAbortedException)
        {
            throw;   // 让上层立刻停止整轮,不要记成"这一页出错"
        }
        catch (Exception ex)
        {
            sw.Stop();

            // 浏览器进程没了 / 上下文被关:这不是某一页的问题,后面每一页都会同样失败
            if (IsRunFatal(ex))
            {
                Abort(IsMemoryFatal(ex)
                    ? "浏览器进程因内存不足退出（页面太多或被测系统占用过大）"
                    : $"浏览器进程已退出（{ex.Message}），后续页面无法继续");
                throw new PerfRunAbortedException(AbortReason!);
            }

            var rec = _perfCtx.RecordError(menu.MenuNameAll, "菜单页面", ex.Message);
            LogService.Instance.AddLog("PerfService",
                $"[出错] {menu.MenuNameAll}: {ex.Message}", "error");
            return rec;
        }
    }

    //  3. 测试自定义功能(对应 JS 版 testCustomFunction)
    public async Task<PerformanceRecord> TestCustomFunctionAsync(
        IPage page, CustomFuncItem funcItem,
        List<MenuItem> allMenus, CancellationToken ct = default)
    {
        var menu = FindMenu(funcItem, allMenus);
        if (menu == null)
        {
            string key = funcItem.ResourceName ?? funcItem.Id ?? funcItem.ResourceUrl ?? "未知";
            return _perfCtx.RecordError($"菜单不存在: {key}", "自定义功能", "菜单不存在，请检查配置");
        }

        // 先跳转到该菜单
        await page.EvaluateAsync("""
            (code) => window.postMessage(JSON.stringify({
                postName: "radp::jumpMenu",
                data: { value: code, params: {}, isReset: false }
            }), "*")
        """, menu.MenuCode);

        await WaitForIframeAsync(page, menu.IframeName, ct);

        IFrame? frame = page.Frames.FirstOrDefault(f => f.Name == menu.IframeName);
        if (frame == null)
        {
            return _perfCtx.RecordError(
                $"{menu.MenuNameAll}→{funcItem.FunctionName}",
                "自定义功能", "iframe 未找到");
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (funcItem.IsNewBrowserTab)
            {
                // 等待新 Tab 弹出并计时
                var newPage = await WaitForNewPageAsync(page, async () =>
                    await frame.ClickAsync(funcItem.ClickSelector), ct);

                await ExecStrategyOnPageAsync(newPage, funcItem.Strategy, ct);
                sw.Stop();
                await newPage.CloseAsync();
            }
            else
            {
                await frame.ClickAsync(funcItem.ClickSelector);
                await ExecStrategyAsync(page, menu.IframeName, funcItem.Strategy, ct);
                sw.Stop();
            }

            var rec = _perfCtx.Record(
                $"{menu.MenuNameAll}→{funcItem.FunctionName}",
                "自定义功能", sw.ElapsedMilliseconds, _config);

            LogService.Instance.AddLog("PerfService",
                FormatPerfLog(rec), GetLogLevel(rec.Status));
            return rec;
        }
        catch (Exception ex)
        {
            sw.Stop();
            return _perfCtx.RecordError(
                $"{menu.MenuNameAll}→{funcItem.FunctionName}",
                "自定义功能", ex.Message);
        }
    }

    //  4. 执行等待策略(对应 JS 版 execStrategy)
    private async Task ExecStrategyAsync(
        IPage page, string iframeName,
        List<WaitStrategy> strategy, CancellationToken ct)
    {
        // 尝试获取目标 frame(可能还未加载)
        IFrame? frame = page.Frames.FirstOrDefault(f => f.Name == iframeName);

        foreach (var item in strategy)
        {
            if (item.Sleep > 0)
            {
                await Task.Delay(item.Sleep, ct);
                continue;
            }

            if (string.IsNullOrEmpty(item.Selector)) continue;

            var state = item.State switch
            {
                "hidden" => WaitForSelectorState.Hidden,
                "attached" => WaitForSelectorState.Attached,
                "detached" => WaitForSelectorState.Detached,
                _ => WaitForSelectorState.Visible
            };

            try
            {
                IPage targetCtx = page; // 默认主页面
                if (frame != null && iframeName != "")
                {
                    // 尝试在 iframe 内等待
                    if (item.IsAll)
                    {
                        var els = frame.Locator(item.Selector);
                        int count = await els.CountAsync();
                        for (int i = 0; i < count; i++)
                            await els.Nth(i).WaitForAsync(new() { State = state, Timeout = 15000 });
                    }
                    else
                    {
                        await frame.WaitForSelectorAsync(item.Selector,
                            new FrameWaitForSelectorOptions { State = state, Timeout = 15000 });
                    }
                }
                else
                {
                    await page.WaitForSelectorAsync(item.Selector,
                        new PageWaitForSelectorOptions { State = state, Timeout = 15000 });
                }
            }
            catch (TimeoutException)
            {
                // 策略超时不阻断,继续下一条
                LogService.Instance.AddLog("PerfService",
                    $"策略等待超时: {item.Selector}", "warning");
            }
        }
    }

    private async Task ExecStrategyOnPageAsync(
        IPage page, List<WaitStrategy> strategy, CancellationToken ct)
    {
        foreach (var item in strategy)
        {
            if (item.Sleep > 0) { await Task.Delay(item.Sleep, ct); continue; }
            if (string.IsNullOrEmpty(item.Selector)) continue;
            try
            {
                var state = item.State switch
                {
                    "hidden" => WaitForSelectorState.Hidden,
                    "attached" => WaitForSelectorState.Attached,
                    _ => WaitForSelectorState.Visible
                };
                await page.WaitForSelectorAsync(item.Selector,
                    new PageWaitForSelectorOptions { State = state, Timeout = 15000 });
            }
            catch { /* 超时不阻断 */ }
        }
    }

    //  5. 获取菜单策略(对应 JS 版 getStrategy)
    private List<WaitStrategy> GetStrategy(MenuItem menu)
    {
        // 1. 查找匹配的规则
        var rule = _config.MenuRules.FirstOrDefault(r => MatchRule(r, menu));

        if (rule != null)
        {
            // 2. 规则内如果有自定义列表,优先使用
            if (rule.Strategy != null && rule.Strategy.Any()) return rule.Strategy;

            // 3. 否则根据 StrategyName 从字典中获取
            if (!string.IsNullOrEmpty(rule.StrategyName) &&
                _config.Strategies.TryGetValue(rule.StrategyName, out var namedStrategy))
            {
                return namedStrategy;
            }
        }

        // 4. 最后回退到默认策略
        return _config.DefaultStrategy;
    }

    private static bool MatchRule(MenuRule rule, MenuItem menu)
    {
        if (!string.IsNullOrEmpty(rule.Id)) return rule.Id == menu.Id;
        if (!string.IsNullOrEmpty(rule.ResourceId)) return rule.ResourceId == menu.MenuCode;
        if (!string.IsNullOrEmpty(rule.ResourceName)) return rule.ResourceName == menu.MenuName;
        if (!string.IsNullOrEmpty(rule.ResourceUrl)) return rule.ResourceUrl == menu.ResourceUrl;
        if (rule.ResourceUrlContains != null) return menu.ResourceUrl.Contains(rule.ResourceUrlContains);
        return false;
    }

    private static MenuItem? FindMenu(CustomFuncItem item, List<MenuItem> menus)
        => menus.FirstOrDefault(m => MatchRule(new MenuRule
        {
            Id = item.Id,
            ResourceId = item.ResourceId,
            ResourceName = item.ResourceName,
            ResourceUrl = item.ResourceUrl,
            ResourceUrlContains = item.ResourceUrlContains
        }, m));

    // ── 等待指定 iframe 出现 
    private static async Task WaitForIframeAsync(IPage page, string iframeName,
        CancellationToken ct, int timeoutMs = 15000)
    {
        if (string.IsNullOrEmpty(iframeName)) return;

        int elapsed = 0;
        while (elapsed < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            if (page.Frames.Any(f => f.Name == iframeName)) return;
            await Task.Delay(200, ct);
            elapsed += 200;
        }
    }

    // ── 等待新页面弹出 
    private static async Task<IPage> WaitForNewPageAsync(
        IPage page, Func<Task> trigger, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<IPage>();
        page.Context.Page += (_, p) => tcs.TrySetResult(p);
        await trigger();
        return await tcs.Task.WaitAsync(ct);
    }

    // ── 关闭非激活 Tag(防止内存堆积)
    /// <summary>
    /// 每页开始前的两道闸:浏览器还连着吗,本进程内存还够吗.
    /// <para>两条都是"再往下跑只会更糟"的情形,所以直接抛 <see cref="PerfRunAbortedException"/>,
    /// 由上层停止整轮并保留已测数据 —— 而不是让程序在某个时刻突然 OOM 崩掉.</para>
    /// </summary>
    private void EnsureCanContinue(IPage page)
    {
        if (Aborted) throw new PerfRunAbortedException(AbortReason ?? "已中止");

        try
        {
            if (page?.Context?.Browser is { } browser && !browser.IsConnected)
            {
                Abort($"浏览器连接已断开（已测 {MeasuredCount} 页），后续页面无法继续");
                throw new PerfRunAbortedException(AbortReason!);
            }
        }
        catch (PerfRunAbortedException) { throw; }
        catch { /* 取不到浏览器状态就当它还在,别因为探测本身失败停下 */ }

        int capMb = _config.MemoryGuardMb;
        if (capMb <= 0) return;

        try
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            long mb = proc.WorkingSet64 / (1024 * 1024);
            if (mb > capMb)
            {
                Abort($"本进程内存 {mb} MB 超过上限 {capMb} MB（已测 {MeasuredCount} 页），已主动停止以免崩溃");
                throw new PerfRunAbortedException(AbortReason!);
            }
        }
        catch (PerfRunAbortedException) { throw; }
        catch { }
    }

    private void Abort(string reason)
    {
        if (Aborted) return;
        Aborted = true;
        AbortReason = reason;
        LogService.Instance.AddLog("PerfService", $"⚠ 巡检中止：{reason}", "warning");
    }

    /// <summary>这些异常意味着"整轮跑不下去了",不是某一页的毛病.</summary>
    internal static bool IsRunFatal(Exception ex)
    {
        string m = ex?.Message ?? "";
        return m.Contains("Process exited", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Target page, context or browser has been closed", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Target closed", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Browser has been closed", StringComparison.OrdinalIgnoreCase)
            || m.Contains("browser has disconnected", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Browser has been disconnected", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>浏览器是被内存拖死的(消息里通常是 OOM / out of memory).</summary>
    internal static bool IsMemoryFatal(Exception ex)
    {
        string m = ex?.Message ?? "";
        return m.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
            || m.Contains("OOM", StringComparison.Ordinal);
    }

    private static async Task CloseInactiveTabsAsync(IPage page)
    {
        try
        {
            await page.EvaluateAsync("""
                () => {
                    const tags = document.querySelectorAll('#tags-view-id .tags-li:not(.active)');
                    tags.forEach(tag => {
                        const closeBtn = tag.querySelector('.el-icon-close, [class*="close"]');
                        closeBtn?.click();
                    });
                }
            """);
        }
        catch { }
    }

    // ── 日志格式化 
    private static string FormatPerfLog(PerformanceRecord rec)
        => $"[{rec.FuncType}] {rec.MenuName}: {rec.LoadTimeMs / 1000.0:F2}s  {rec.StatusText}";

    private static string GetLogLevel(PerformanceStatus s) => s switch
    {
        PerformanceStatus.Excellent => "success",
        PerformanceStatus.Pass => "warning",
        PerformanceStatus.Slow => "error",
        _ => "error"
    };

    #region PerformanceTestOrchestrator

    public async Task<PerformanceTestResult> RunStandaloneAsync(
    IPage page,
     Func<IPage, Task> loginFunc, // 传入登录逻辑
    CancellationToken ct = default)
    {
        var result = new PerformanceTestResult { StartTime = DateTime.Now };

        // 1. 获取原始菜单列表
        // 任务内部已有超时与 localStorage/DOM 兜底,必须等它结束;
        // WaitAsync 半路放弃会让它之后的异常无人观察(未处理异常弹窗).
        var menuTask = FetchMenuItemAsync(page, ct);
        _ = menuTask.ContinueWith(t => { _ = t.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);


        await loginFunc(page);

        List<MenuItem> menuList;
        try
        {
            menuList = await menuTask;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("PerfTestService", $"菜单获取失败: {ex.Message}", "warning");
            menuList = new List<MenuItem>();
        }

        // ======================== 核心逻辑:互斥分类 ========================

        // A. 找出所有【物理不可测】的菜单 (无路径,是目录,或URL仅为#)
        var noPathMenus = menuList.Where(m =>
            string.IsNullOrWhiteSpace(m.ResourceUrl) ||
            m.ResourceUrl.Trim() == "#" ||
            m.ResourceType == "3"
        ).ToList();

        // B. 剩余的菜单(有物理路径的)
        var hasPathMenus = menuList.Except(noPathMenus).ToList();

        // C. 在有路径的菜单中,找出【被配置过滤】的菜单 (命中 ExcludeKeywords)
        var excludedMenus = hasPathMenus.Where(m => !(_config.MenuFilter?.Invoke(m) ?? true)).ToList();

        // D. 剩下的就是最终【可测试】的菜单
        var testableMenus = hasPathMenus.Except(excludedMenus).ToList();

        // ======================== 日志对账输出 ========================

        // 1. 打印对账汇总
        LogService.Instance.AddLog("PerfTestService",
            $"【菜单】总计:{menuList.Count} =  无路径目录:{noPathMenus.Count} + 配置过滤:{excludedMenus.Count} + 可测试:{testableMenus.Count}", "notice");

        // 2. 打印 [无路径/目录] 清单
        if (noPathMenus.Any())
        {
            var sb = new StringBuilder();
            sb.AppendLine("无路径菜单\n" + new string('-', 60));
            sb.AppendLine($"【类别 1：无路径/目录】共计: {noPathMenus.Count} 个 ");
            sb.AppendLine(string.Format("{0,-10} | {1,-20} | {2,-30}", "ID", "菜单名称", "完整路径"));
            foreach (var m in noPathMenus)
            {
                sb.AppendLine(string.Format("{0,-10} | {1,-20} | {2,-30}", m.Id, m.MenuName, m.MenuNameAll));
            }
            LogService.Instance.AddLog("PerfTestService", sb.ToString(), "step");
        }

        // 3. 打印 [配置过滤] 清单
        if (excludedMenus.Any())
        {
            var sb = new StringBuilder();
            sb.AppendLine("已过滤菜单\n" + new string('-', 60));
            sb.AppendLine($"【类别 2：已被配置过滤】共计: {excludedMenus.Count} 个");
            sb.AppendLine(string.Format("{0,-10} | {1,-20} | {2,-30}", "ID", "菜单名称", "资源路径"));
            foreach (var m in excludedMenus)
            {
                string displayUrl = m.ResourceUrl.Length > 30 ? m.ResourceUrl[..27] + "..." : m.ResourceUrl;
                sb.AppendLine(string.Format("{0,-10} | {1,-20} | {2,-30}", m.Id, m.MenuName, displayUrl));
            }
            LogService.Instance.AddLog("PerfTestService", sb.ToString(), "warning");
        }

        // 4. 打印 [可测试] 清单
        if (testableMenus.Any())
        {
            var sb = new StringBuilder();
            sb.AppendLine("可测试菜单\n" + new string('=', 60));
            sb.AppendLine($"【类别 3：最终可测试清单】共计: {testableMenus.Count} 个");
            sb.AppendLine(string.Format("{0,-10} | {1,-20} | {2,-30}", "ID", "菜单名称", "资源路径"));
            foreach (var m in testableMenus)
            {
                string displayUrl = m.ResourceUrl.Length > 30 ? m.ResourceUrl[..27] + "..." : m.ResourceUrl;
                sb.AppendLine(string.Format("{0,-10} | {1,-20} | {2,-30}", m.Id, m.MenuName, displayUrl));
            }
            LogService.Instance.AddLog("PerfTestService", sb.ToString(), "alert");
        }

        // ======================== 执行测试阶段 ========================

        // 5. 执行菜单页面测试
        if (_config.TestMenuPage)
        {
            LogService.Instance.AddLog("PerfTestService",
                $"开始执行 {testableMenus.Count} 个页面的响应测试...", "notice");

            bool isFirst = true;
            foreach (var menu in testableMenus)
            {
                ct.ThrowIfCancellationRequested();

                if (isFirst)
                {
                    isFirst = false;
                    // 第一个菜单:iframe 类页面特殊处理,防止旧 iframe 干扰
                    if (menu.RouteType != "1")
                        await ClearFirstIframeAsync(page, menu.Id);
                }

                await ClickMenuAndMeasureAsync(page, menu, ct);
                await Task.Delay(300, ct);
            }
        }

        // 6. 执行自定义功能测试
        if (_config.TestCustomFunc && _config.CustomFunctions.Any())
        {
            LogService.Instance.AddLog("PerfTestService", "开始执行自定义功能点测试...", "info");
            await Task.Delay(1000, ct);

            foreach (var func in _config.CustomFunctions)
            {
                ct.ThrowIfCancellationRequested();
                await TestCustomFunctionAsync(page, func, menuList, ct);
            }
        }

        result.Records.AddRange(Records);
        result.EndTime = DateTime.Now;

        LogSummary(result);
        return result;
    }


    // ── 私有:清除第一个 iframe 的预加载(对应 JS 版逻辑)────────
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

    // ── 打印汇总日志 
    private static void LogSummary(PerformanceTestResult result)
    {
        LogService.Instance.AddLog("PerfOrchestrator", "============ 性能测试汇总 ============", "alert");
        LogService.Instance.AddLog("PerfOrchestrator",
            $"总计: {result.TotalCount}  成功: {result.SuccessCount}" +
            $"  失败: {result.ErrorCount}  慢: {result.SlowCount}" +
            $"  均值: {result.AvgLoadMs / 1000.0:F2}s", "notice");
    }

    public async Task<List<MenuItem>> GetInitialMenuListAsync(IPage page)
    {
        // 获取原始菜单并过滤掉不可测项
        var raw = await FetchMenuItemAsync(page);
        return raw.Where(m => !string.IsNullOrEmpty(m.ResourceUrl) && m.ResourceType != "3"
                             && (_config.MenuFilter?.Invoke(m) ?? true)).ToList();
    }

    public async Task<PerformanceRecord> MeasureSingleMenuAsync(IPage page, MenuItem menu, CancellationToken ct)
    {
        // 复用原来的计时逻辑,但只执行单个菜单
        return await ClickMenuAndMeasureAsync(page, menu, ct);
    }


    #endregion

}
