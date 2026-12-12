using Agent.Providers;
using Core.Interfaces;
using Core.Models;
using Microsoft.Playwright;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Core.Services;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;

namespace Agent.Tools;

public static class LocatorExtensions
{
    public static async Task HighlightAsync(this ILocator locator)
    {
        try
        {
            await locator.EvaluateAsync("el => { " +
                "el.style.outline = '3px solid #3B82F6'; " +
                "el.style.outlineOffset = '2px';" +
                "el.style.boxShadow = '0 0 10px #3B82F6'; }");
            await Task.Delay(800);
        }
        catch { }
    }
}

public class PlaywrightEventArgs : EventArgs
{
    public string Action { get; init; } = string.Empty;
    public string? Selector { get; init; }
    public string? Value { get; init; }
    public bool Success { get; init; }
}

public class PlaywrightConfiguration
{
    public string Browser { get; set; } = "Chromium";
    public bool Headless { get; set; } = false;
    public int ViewportWidth { get; set; } = 1280;
    public int ViewportHeight { get; set; } = 720;
    public int DefaultTimeout { get; set; } = 30000;
    public bool ScreenshotOnFailure { get; set; } = true;
    public bool RecordVideo { get; set; } = false;
    public bool EnableTrace { get; set; } = false;
    public bool IgnoreHttpsErrors { get; set; } = false;
    public string? BaseUrl { get; set; }
    public Dictionary<string, string> ExtraHttpHeaders { get; set; } = new();
    public int SlowMo { get; set; } = 0;
}

public class PlaywrightTools:IPlaywrightTools
{
    public IPage? _page;

    public List<MenuItem> MenuItems = new();

    public PlaywrightConfiguration _config = new();

    public IFrame? _currentFrame;

    /// <summary>断言等待上限（秒）：异步渲染的页面要等，读一次就判会误报"页面没内容"。</summary>
    private const int AssertWaitSeconds = 12;

    /// <summary>进入当前 frame 时使用的定位方式（自愈用：帧被 SUT 重建后按此重新解析）</summary>
    private string? _currentFrameSelector;

    /// <summary>进入当前 frame 时的 URL（判同帧/判活）</summary>
    private string? _currentFrameUrl;

    /// <summary>当前是否处于 iframe 上下文（执行引擎据此同步 IsInIframe）</summary>
    public bool IsInIframe => _currentFrame != null;

    /// <summary>
    /// 工业协议步骤（protocol_call）的执行器：一次用例运行共用一条链路和一个变量池。
    /// 协议、操作、参数名全部来自 provider 描述子 ⇒ 加新协议不需要动这里。
    /// </summary>
    public ProtocolStepRunner Protocol { get; } = new("Web 自动化用例");

    /// <summary>用例跑完释放协议链路：留着陈旧 PLC 连接会咬到下一个用例。</summary>
    public void CloseProtocolSessions() => Protocol.CloseSessions();

    /// <summary>
    /// 菜单语义兜底的重入闸（★ 2026-10-29，2026-11-29 修为 AsyncLocal）：
    /// ClickByText 在找不到文本时会尝试 MenuItems → QuickNavigate，
    /// 而 QuickNavigate 内部又会调 ClickByText(menu.MenuName) —— 必须防重入，
    /// 否则菜单树与页面文本都不匹配时无限递归。
    ///
    /// <para>★★★ 为什么不能是 ThreadStatic（11-29 结构性风险）：闸在 <c>await QuickNavigate</c>
    /// **之前**置 true、在 <c>finally</c> 里置 false，而 await 会切换线程——finally 清掉的是
    /// 另一个线程的槽位，原线程的 true 永久残留，此后该线程上所有菜单兜底都被静默跳过
    /// （表现是"用了一阵子后，某些菜单点不动了"，不报错）。AsyncLocal 随 ExecutionContext
    /// 流动，await 前后是同一个值，finally 能正确复位；且并发调用各走各的上下文，互不串闸。</para>
    /// </summary>
    private static readonly AsyncLocal<bool> _inMenuFallback = new();

    /// <summary>当前 frame 的 URL（主页面时为空串），供 AI 上下文展示</summary>
    public string CurrentFrameUrl => _currentFrame?.Url ?? "";

    /// <summary>frame 切换通知（URL 变化时可观测）</summary>
    public event Action<string>? FrameSwitched;


    private readonly IPerfTestService _perfService;


    public event EventHandler<PlaywrightEventArgs>? ActionPerformed;

    public void SetPage(object pageInstance)
    {
        // 换页先摘旧页的弹窗处理器：留着会跨页重复处理，旧页关闭后回调也会抛错
        if (_dialogBoundPage != null)
        {
            try { _dialogBoundPage.Dialog -= OnPageDialog; } catch { }
            _dialogBoundPage = null;
        }

        _page = pageInstance as IPage;
        // ★ 2026-11-09：注入进来的页即「主页面」——SwitchToPage(0) 的回退目标。
        //   切页只改 _page，不动这里，否则切出去就再也回不来。
        _mainPage = _page;

        // ★ 2026-12-02：登记"当前有页面的实例"，供 AgentMiddlewares 在工具失败时截现场图。
        //   必须在这里登记（不是构造时）：构造发生在用例开始前，那时还没有页面。
        if (_page is not null) RememberAsLastPageOwner();
        else ForgetAsLastPageOwner();

        BindDialogHandler();
    }

    /// <summary>
    /// 惰性页面来源（2026-12-06，见 <see cref="Core.Interfaces.IPlaywrightTools.PageProvider"/>）。
    /// <para>执行链走"推"（<see cref="SetPage"/>），聊天链走"拉"（本属性）。两者共存：
    /// 手上有活页就直接用，绝不为了一次取页把执行链的页换掉。</para>
    /// </summary>
    public Func<CancellationToken, Task<(object? Page, string? Error)>>? PageProvider { get; set; }

    /// <summary>
    /// 拿到一个**可操作**的页面：手上有活页就用它；没有就向 <see cref="PageProvider"/> 要一次。
    ///
    /// <para><b>为什么必须在每个入口调一次</b>：旧实现直接 <c>_page.GotoAsync(...)</c>，
    /// 聊天模式下 <c>_page</c> 为 null ⇒ <c>NullReferenceException</c> ⇒ 工具返回
    /// "Object reference not set to an instance of an object."。模型据此判断"浏览器引擎坏了"，
    /// 于是改用 HTTP 兜底——真正的病因（没人给聊天链绑页）被彻底掩盖。
    /// 宁可返回一句人话，也不要抛一个指向错误的异常。</para>
    ///
    /// <para><b>为什么判 IsClosed 而不只判 null</b>：页面整页跳转/被用户关掉后引用还在，
    /// 旧页上的每次操作都会失败一次再靠 catch 自愈（协同工具已踩过同样的坑）。</para>
    /// </summary>
    private async Task<(IPage? Page, string? Error)> EnsurePageAsync(CancellationToken token)
    {
        if (_page is not null)
        {
            bool closed;
            try { closed = _page.IsClosed; } catch { closed = true; }
            if (!closed) return (_page, null);
        }

        if (PageProvider is null)
            return (null, "当前会话没有绑定浏览器页面。请先在「功能测试」页打开待测系统"
                        + "（内置浏览器在该端口上开 CDP），或按 logs/browser-engine.txt 配置引擎。");

        try
        {
            var (raw, error) = await PageProvider(token).ConfigureAwait(false);
            if (raw is not IPage page)
                return (null, error ?? "页面提供方没有返回可操作的页面。");

            SetPage(page);
            return (page, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (null, "取页面失败：" + ex.Message); }
    }

    public PlaywrightTools(IPerfTestService perfTestService)
    {
        _perfService = perfTestService;
    }

    // 取消令牌包装工具
    /// <summary>
    /// 让任意不接受 CancellationToken 的 Playwright Task 响应取消信号。
    /// 取消时立即抛出 OperationCanceledException，并让 Playwright Task 在后台自然结束。
    /// </summary>
    private static async Task<T> WithCancellationAsync<T>(
        Task<T> playwrightTask, CancellationToken token)
    {
        if (!token.CanBeCanceled)
            return await playwrightTask;

        var cancelSignal = Task.Delay(Timeout.Infinite, token);
        var winner = await Task.WhenAny(playwrightTask, cancelSignal);

        if (winner == cancelSignal)
            throw new OperationCanceledException("Playwright 操作已被取消", token);

        return await playwrightTask;
    }

    /// <summary>
    /// 触发一次布局重建，结果丢弃。
    ///
    /// <para><b>为什么需要它</b>：moli 这类"结构优先"的无头引擎按需构建布局树
    /// （<c>LayoutPolicy::OnDemand</c>：只有截图/录屏/PDF 才 build），
    /// 新渲染出来的元素在**被请求几何之前** <c>getBoundingClientRect</c> 全是 0。
    /// Playwright 据此判定"不可见" ⇒ <c>WaitForSelector(visible)</c>、
    /// <c>locator.IsVisible()</c>、坐标点击全部失真。截图是这些引擎里唯一稳定的重建触发。</para>
    ///
    /// <para><b>为什么按需调用</b>：只在"判定已经失败"的分支里调，正常路径一分钱不花；
    /// 对 WebView2/Chromium 只是多一张不落盘的截图，语义不变。</para>
    ///
    /// <para>代价：实测 ~100ms/次（moli 1.1.26，1440×900）。失败一律吞掉——
    /// 预热是尽力而为，不该改变判定结论。</para>
    /// </summary>
    private async Task WarmLayoutAsync(CancellationToken token = default)
    {
        try
        {
            if (_page is null) return;
            await WithCancellationAsync(
                _page.ScreenshotAsync(new PageScreenshotOptions { Timeout = 15_000 }), token);
        }
        catch { /* 预热失败不影响判定 */ }
    }

    /// <summary>
    /// 读文本，带两级兜底（2026-11-18，第 2/3 条）。
    ///
    /// <para><b>要解决的两个真实故障</b>（都在 moli 上实测到，但判据本身与引擎无关）：</para>
    /// <list type="number">
    /// <item><b>未渲染 ⇒ 空文本</b>：moli 的布局按需构建，切完 iframe 立刻取 innerText 会得到 ""，
    /// 断言就以"实际为 ''"失败（实测 6~7 条）。</item>
    /// <item><b>取到的是 HTML 片段</b>：某些路径返回 textContent 语义，
    /// 于是 <c>&lt;noscript&gt;</c> 里的"请启用 JavaScript"混进正文（实测出现
    /// <c>实际为 '&lt;strong&gt;We're sorry but ... without JavaScript'</c>）。
    /// innerText 本不该含标签，所以"以 &lt; 开头且含已知标签"是可靠的未渲染信号。</item>
    /// </list>
    ///
    /// <para><b>顺序</b>：先正常取 → 异常就预热后重取 → 仍异常就在页面里直接算 innerText
    /// （绕开 locator 路径）。正常路径只多一次字符串判断。</para>
    /// </summary>
    private async Task<string> ReadTextWithFallbackAsync(
        ILocator locator, string selector, CancellationToken token)
    {
        string text;
        try
        {
            text = await WithCancellationAsync(
                locator.InnerTextAsync(new() { Timeout = 5_000 }), token);
        }
        catch (OperationCanceledException) { throw; }
        catch { text = ""; }

        if (!LooksUnrendered(text)) { /* 仍需走 ③ 补 SVG 文本 */ }
        else
        {
            // ① 预热后重取：几何/渲染树建起来，innerText 才有内容
            await WarmLayoutAsync(token);
            try
            {
                text = await WithCancellationAsync(
                    locator.InnerTextAsync(new() { Timeout = 5_000 }), token);
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            // ② 仍异常：在页面里直接算 innerText（浏览器的原生语义，天然不含 noscript/隐藏文本）
            if (LooksUnrendered(text))
            {
                try
                {
                    var sel = string.IsNullOrWhiteSpace(selector) ? "body" : selector;
                    var js = @"(sel) => {
                        const el = document.querySelector(sel) || document.body;
                        return (el.innerText || '').trim();
                    }";
                    var direct = await WithCancellationAsync(ContextEvaluateAsync(js, sel), token);
                    if (!LooksUnrendered(direct)) text = direct;
                }
                catch { }
            }
        }

        // ③ 图表页补全：**innerText 天然不含 SVG 的 &lt;text&gt;**
        //    Chromium 的 innerText 会走进 SVG 子树，moli 不会 —— 实测同一张 Highcharts 图：
        //    真 Chromium 读到 "CPU使用率(%) 上位机 下位机"，moli 只读到筛选条，
        //    于是"图表明明已渲染（svg path 存在）但图例读不到"的断言假失败。
        //    ★ 只补 SVG 的 text 节点，**不用 textContent 全局**：后者会把 script/style/
        //      noscript 的源码混进正文，反而制造假绿。
        try
        {
            var sel = string.IsNullOrWhiteSpace(selector) ? "body" : selector;
            var svgText = await WithCancellationAsync(ContextEvaluateAsync(@"([sel]) => {
                const root = document.querySelector(sel) || document.body;
                if (!root || !root.querySelectorAll) return '';
                const parts = [];
                root.querySelectorAll('svg text').forEach(n => {
                    const t = (n.textContent || '').replace(/\s+/g, ' ').trim();
                    if (t) parts.push(t);
                });
                return parts.join('\u0001');
            }", new object[] { sel }), token);

            if (!string.IsNullOrEmpty(svgText))
            {
                var missing = svgText.Split('\u0001')
                    .Where(p => p.Length > 0 && !text.Contains(p, StringComparison.Ordinal))
                    .ToList();
                if (missing.Count > 0)
                {
                    var joined = string.Join("\n", missing);
                    text = text.Length == 0 ? joined : text + "\n" + joined;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 补全是尽力而为，不该改变判定结论 */ }

        return text;   // 兜底都不行：返回原样，让断言照实报告
    }

    /// <summary>
    /// 这段文本是否"明显还没渲染好"（空 / HTML 片段 / 浏览器 noscript 兜底文案）。
    /// <para>判据刻意保守：只在**整段以 &lt; 开头**且含已知标签时才判异常，
    /// 避免把正文里的 "a &lt; b" 之类误判成未渲染。</para>
    /// </summary>
    private static bool LooksUnrendered(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;

        var t = text.TrimStart();
        if (t.StartsWith("<", StringComparison.Ordinal))
        {
            foreach (var tag in new[] { "<strong", "<div", "<span", "<p>", "<noscript", "<script", "<style", "<!doctype" })
                if (t.Contains(tag, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return t.Contains("doesn't work properly without JavaScript", StringComparison.OrdinalIgnoreCase)
            || t.Contains("Enable JavaScript", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WithCancellationAsync(
        Task playwrightTask, CancellationToken token)
    {
        // ★ 修复：旧实现用 playwrightTask.ContinueWith(_ => true, ExecuteSynchronously)
        //   包装——续作任务恒为 RanToCompletion，原任务的异常被静默吞掉 →
        //   点击/输入实际失败（元素未找到、帧已 detachment、超时）却向 AI 报告
        //   "点击成功" → 假绿 → 步骤"走不通"却显示通过，AI 后续全部错位。
        //   现在直接 await 原任务，异常自然传播给各调用方的失败处理。
        if (!token.CanBeCanceled)
        {
            await playwrightTask;
            return;
        }

        var cancelSignal = Task.Delay(Timeout.Infinite, token);
        var winner = await Task.WhenAny(playwrightTask, cancelSignal);

        if (winner == cancelSignal)
            throw new OperationCanceledException("Playwright 操作已被取消", token);

        await playwrightTask;   // ★ await 原任务（而非续作）——失败必须抛出来
    }


    // 选择器解析（frame 感知：_currentFrame 非空时全部在 iframe 内解析）
    // ★ 修复：旧实现永远走 _page.Locator，导致 force_click/hover/select_option/
    //   scroll_into_view/set_input_files/js_click 在 iframe 内全部"找不到元素"。
    public ILocator ParseSelector(string selector) => ParseSelectorCore(selector).First;

    /// <summary>
    /// 未取 .First 的定位器（歧义计数用）。
    /// ★ 旧实现让 SmartClick 数 .First 包装后的 locator → Count 恒 ≤ 1，
    ///   "作用域内匹配 N 处"的歧义提示成了死代码——AI 永远收不到"请用 row/index"的反馈。
    /// </summary>
    public ILocator ParseSelectorCore(string selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
            return ContextLocator("body");

        if (selector.StartsWith("text="))
        {
            string innerText = selector["text=".Length..].Trim('\'', '"');
            return _currentFrame != null
                ? _currentFrame.GetByText(innerText)
                : _page.GetByText(innerText);
        }

        if (selector.StartsWith("placeholder:"))
        {
            string p = selector["placeholder:".Length..].Trim();
            return _currentFrame != null
                ? _currentFrame.GetByPlaceholder(p)
                : _page.GetByPlaceholder(p);
        }

        if (selector.StartsWith("label:"))
        {
            string l = selector["label:".Length..].Trim();
            return _currentFrame != null
                ? _currentFrame.GetByLabel(l)
                : _page.GetByLabel(l);
        }

        if (selector.StartsWith("role="))
        {
            var match = Regex.Match(selector,
                @"role=(?<role>\w+)\[name=['""](?<name>.+)['""]\]");
            if (match.Success)
            {
                var role = Enum.Parse<AriaRole>(match.Groups["role"].Value, true);
                var name = match.Groups["name"].Value;
                return _currentFrame != null
                    ? _currentFrame.GetByRole(role, new() { Name = name })
                    : _page.GetByRole(role, new() { Name = name });
            }
        }

        try { return ContextLocator(selector); }
        catch
        {
            return _currentFrame != null
                ? _currentFrame.GetByText(selector)
                : _page.GetByText(selector);
        }
    }

    /// <summary>当前上下文（iframe 优先，否则主页面）的 CSS Locator 工厂</summary>
    private ILocator ContextLocator(string selector) =>
        _currentFrame != null
            ? _currentFrame.Locator(selector)
            : _page.Locator(selector);

    /// <summary>当前上下文里该选择器是否有命中（探测作用域用；异常一律当"没有"，绝不外抛）。</summary>
    private async Task<bool> HasMatchAsync(string selector, CancellationToken token)
    {
        try
        {
            return await WithCancellationAsync(ContextLocator(selector).CountAsync(), token) > 0;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    // ─────────────────────────────────────────────────────────────
    // ★ 弹窗作用域 + 行/列索引（2026-10-15 真实 e2e 驱动出来的机制）
    // 富岛网关「新建连接配置」弹窗：表格行内输入框无 placeholder/name/id，
    // N 行 × 6 列全是 .el-input__inner —— 旧 .First 永远命中第一处，
    // 且 prompt 层无法表达"第 2 行第 3 个输入框"，只能给工具加机制：
    //   ① 可见 .el-dialog 自动成为作用域（selector 已含 .el-dialog 则不重复前缀）
    //   ② row    = .el-table__row 的第 N 行（0 起）
    //   ③ index  = 目标在作用域内的第 N 个（0 起）
    //   ④ scope  = auto(默认，有弹窗限定弹窗) / dialog(强制) / page(强制跳过)
    // 统一改写为 Playwright 引擎选择器链（".el-dialog >> .el-table__row >> nth=1
    // >> input >> nth=2"），再走原有 dispatch，对既有行为零侵入。
    // ─────────────────────────────────────────────────────────────

    /// <summary>当前上下文是否存在可见弹窗（ElementUI .el-dialog / ly-global-modal）</summary>
    private async Task<bool> HasVisibleDialogAsync(CancellationToken token = default)
    {
        try
        {
            // ★ Playwright 的 EvaluateAsync<string> 对 JS 布尔返回会序列化成 "True"/"False"
            //   （C# bool.ToString()，非 JSON 小写）→ 旧写法 raw == "true" 恒 false，
            //   弹窗作用域静默失效。必须用 bool.TryParse（大小写不敏感）。
            var raw = await WithCancellationAsync(ContextEvaluateAsync(@"() => {
                const sels = ['.el-dialog__wrapper', '.el-dialog', '[role=dialog]', '.ly-global-modal', '.el-message-box'];
                for (const sel of sels) {
                    for (const w of document.querySelectorAll(sel)) {
                        const s = getComputedStyle(w);
                        const r = w.getBoundingClientRect();
                        if (s.display !== 'none' && s.visibility !== 'hidden' && r.width > 0 && r.height > 0)
                            return true;
                    }
                }
                return false;
            }"), token);
            return bool.TryParse(raw, out var visible) && visible;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    /// <summary>
    /// 动作作用域改写：返回可直接交给 ParseSelector/dispatch 的选择器。
    /// 无需作用域时原样返回（零行为变化）。
    /// </summary>
    private async Task<string> ApplyActionScopeAsync(
        string selector, int? row, int? index, string scope, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(selector)) return selector;

        bool forcePage = string.Equals(scope, "page", StringComparison.OrdinalIgnoreCase);
        bool forceDialog = string.Equals(scope, "dialog", StringComparison.OrdinalIgnoreCase);

        bool dialogVisible = !forcePage && await HasVisibleDialogAsync(token);
        if (forceDialog && !dialogVisible)
            return $"[作用域错误]: 指定了 scope=dialog 但当前没有可见弹窗";

        // 快路径：无行/列索引、无弹窗作用域需求 → 原样返回
        if (row == null && index == null &&
            (!dialogVisible || selector.Contains(".el-dialog") || forcePage))
            return selector;

        // 前缀形式转引擎/CSS 形式（placeholder: 最常见）
        string core = selector;
        if (core.StartsWith("placeholder:"))
        {
            var ph = core["placeholder:".Length..].Trim().Replace("\"", "\\\"");
            core = $"input[placeholder=\"{ph}\"]";
        }
        else if (core.StartsWith("label:"))
        {
            var lb = core["label:".Length..].Trim().Replace("\"", "\\\"");
            core = $"internal:label=\"{lb}\"";
        }
        else if (core.StartsWith("role="))
        {
            // role=button[name=查询] → button[name=查询]（近似：ARIA role 映射常用标签）
            var m = Regex.Match(core, @"role=(?<r>\w+)\[name=['""](?<n>[^'""]+)['""]\]");
            if (m.Success)
                core = $"{m.Groups["r"].Value.ToLower()}[name=\"{m.Groups["n"].Value}\"]";
        }

        var parts = new List<string>();
        if (dialogVisible && !forcePage && !core.Contains(".el-dialog"))
        {
            // ★ 2026-11-09 探测式作用域（修「下拉选不了」的根因）：
            //   旧实现只要弹窗可见就无条件拼 `.el-dialog >>`。但 Element UI 的下拉面板
            //   (.el-select-dropdown) / 日期面板 (.el-picker-panel) / 级联面板默认 append-to-body，
            //   挂在 body 末尾 —— 它们在 .el-dialog 内**永远命中不了**，于是「弹窗里选下拉」
            //   成了死路：AI 反复点、反复失败，只能用 scope=page 手动绕过，而它并不知道。
            //   现在先探一次：dialog 内命中不了、全页能命中 ⇒ 判定为 popper，不加前缀。
            bool hitInDialog = await HasMatchAsync($".el-dialog >> {core}", token);
            bool hitGlobal = !hitInDialog && await HasMatchAsync(core, token);
            if (!hitGlobal) parts.Add(".el-dialog");
            else LogService.Instance.AddLog("PlaywrightTools",
                $"作用域探测: [{core}] 不在弹窗内但全页命中 ⇒ 判为 body 级 popper，不加 .el-dialog 前缀",
                "info");
        }
        if (row != null)
        {
            parts.Add(".el-table__row");
            parts.Add($"nth={row.Value}");
        }
        parts.Add(core);
        if (index != null)
            parts.Add($"nth={index.Value}");

        string rewritten = string.Join(" >> ", parts);
        LogService.Instance.AddLog("PlaywrightTools",
            $"作用域改写: [{selector}] row={row?.ToString() ?? "-"} index={index?.ToString() ?? "-"} " +
            $"scope={scope ?? "auto"} → [{rewritten}]", "info");
        return rewritten;
    }

    /// <summary>作用域描述（结果消息用，给 AI 反馈它到底点了哪）</summary>
    private async Task<string> ScopeDescAsync(int? row, int? index, CancellationToken token)
    {
        var tags = new List<string> { _currentFrame != null ? "iframe" : "主页面" };
        if (await HasVisibleDialogAsync(token)) tags.Add("弹窗");
        if (row != null) tags.Add($"第{row.Value + 1}行");
        if (index != null) tags.Add($"第{index.Value + 1}个");
        return string.Join("/", tags);
    }

    /// <summary>当前上下文的 JS 执行器（iframe 优先）</summary>
    private Task<string> ContextEvaluateAsync(string script, object? arg = null) =>
        _currentFrame != null
            ? _currentFrame.EvaluateAsync<string>(script, arg)
            : _page.EvaluateAsync<string>(script, arg);

    /// <summary>上下文描述（日志用）</summary>
    private string ContextTag => _currentFrame != null ? "[iframe]" : "[主页面]";

    /// <summary>
    /// 带 URL 的上下文标记（AI 据此判断自己当前在哪一层，杜绝盲目切帧）。
    /// </summary>
    private string ContextTagWithUrl
    {
        get
        {
            if (_currentFrame == null) return "[主页面]";
            try { return $"[iframe {ShortUrl(_currentFrame.Url)}]"; }
            catch { return "[iframe]"; }
        }
    }

    /// <summary>URL 缩略：去掉 query（SUT 用 ?ts= 周期重导航，query 变化不代表换了页）</summary>
    private static string ShortUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        int q = url.IndexOf('?');
        string s = q > 0 ? url[..q] : url;
        return s.Length > 60 ? s[..60] + "…" : s;
    }

    /// <summary>
    /// 动作失败时的上下文提示：告诉 AI 当前在哪一层、下一步该做什么，
    /// 把"盲目重试 switch_to_iframe"变成"按提示一步收敛"。
    /// </summary>
    private string FrameFailureHint()
    {
        if (_currentFrame != null)
            return $"（当前上下文：iframe {ShortUrl(_currentFrame.Url)}；若目标在主页面请先 switch_to_main_frame）";
        return "（当前在主页面；若目标在内容区 iframe 请先 switch_to_iframe，可先 list_frames 确认）";
    }

    public bool IsPlaywrightSyntax(string selector) =>
        selector.Contains(":has-text(") ||
        selector.Contains(":has(") ||
        selector.Contains(":is(") ||
        selector.Contains(":not(") ||
        selector.Contains(">>") ||
        selector.StartsWith("text=") ||
        selector.StartsWith("role=") ||
        selector.StartsWith("label=") ||
        selector.StartsWith("placeholder=");

    // 提供一个格式化后的字符串供日志打印
    public string GetNavigationMap(List<MenuItem> menuItems)
    {
        if (!menuItems.Any()) return "未获取到菜单结构。";
        var sb = new StringBuilder();
        foreach (var m in menuItems)
        {
            sb.AppendLine($"- {m.MenuNameAll} (ID: {m.MenuCode}, Iframe: {m.IframeName}, 类型: {m.ResourceType})");
        }
        return sb.ToString();
    }

    public async Task<string> GetMenuItemAsync(TestBridgeProvider testBridgeProvider,CancellationToken token = default)
    {
        try
        {
            // 调用 PerformanceTestService 的逻辑获取菜单
            MenuItems = await _perfService.FetchMenuItemAsync(_page, token);
            testBridgeProvider.NavigationMenu = MenuItems;
            if (MenuItems == null || !MenuItems.Any())
                return "未能探测到系统菜单结构";

            // 返回菜单描述，包含关键的 Iframe 信息
            var summary = GetNavigationMap(MenuItems);

            return summary;
        }
        catch (Exception ex)
        {
            return $"探测失败: {ex.Message}";
        }
    }

    [Description("快速导航")]
    public async Task<string> QuickNavigate(
        [Description("菜单的完整路径或名称，如：设备管理→设备配置")] string menuName,
        CancellationToken token = default)
    {
        var menu = MenuItems.FirstOrDefault(m =>
            m.MenuNameAll == menuName || m.MenuName == menuName);

        if (menu == null)
            return $"错误：在导航地图中找不到名为 [{menuName}] 的菜单。";

        // ★★★ 2026-11-18：**一次导航必须有总时限**。
        //   上一版加了"路由没到位就重试"，却没限制总时长 —— 兜底点击又在
        //   **内容区 iframe** 里找菜单名（菜单其实在主框架），必然找不到，
        //   于是一步要等满 30s 超时，整批直接卡死（实测 2 分半没走出第一步）。
        //   现在：12 秒封顶，超时就如实报"没到位"—— 慢一步可以接受，拖垮整批不行。
        // ★ 2026-12-09：12s → 30s。实测（192.168.18.136 / moli 1.1.31）整个流程
        //   "切 iframe + 等路由 3s + 二次 postMessage + 等路由 3s + 兜底点击 1.5s + 等路由 3s"
        //   在慢页面上会超过 12s，于是**URL 已经是目标了**仍被判"没切到"——
        //   现象是 55 条用例全红且失败摘要里"当前"和"目标"一模一样。
        //   30s 仍封顶：慢一步可以接受，拖垮整批不行。
        using var navCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        navCts.CancelAfter(TimeSpan.FromSeconds(30));
        var navToken = navCts.Token;

        try
        {
            var profile = Core.Models.SiteProfile.Current;

            // ★ 菜单跳转方式可配置（SiteProfile）：
            //   Auto（默认）= 先 postMessage，不生效再真实点击；
            //   PostMessage   = 只认 postMessage（radp 壳）；
            //   Click         = 只认真实点击（不认 postMessage 的壳）。
            if (profile.JumpMode != MenuJumpMode.Click)
                await EvaluateJumpMessageAsync(menu, profile, token);

            // ★ 不能只看 ResourceType：rt=1 既可能是目录，也可能是**顶层页面**
            //   （管控平台的「网关监视」rt=1 但带 URL，且业务页在 iframe 里）。
            //   判据改成"菜单 URL 与当前页 URL 是否同址"：
            //   同址 → 就是当前外层页面（网关侧「系统概览」），不必切 iframe；
            //   不同址 → 是 iframe 里的业务页，必须切进去。
            bool isOuterPage = profile.Carrier == PageCarrierMode.Top
                               || (profile.Carrier == PageCarrierMode.Auto && IsSamePagePath(menu.IframeUrl, _page?.Url));

            if (isOuterPage)
                return $"[快速导航成功]: 已展开目录 {menuName}（当前外层页面即目标页）";

            await Task.Delay(800, navToken);

            // ★ 顶层路由页面（如管控平台的 /index/audit、/index/lessee）：菜单点击后由**主框架**
            //   自己换路由，根本没有 iframe。旧实现一律去切 iframe → 必然失败
            //   （"可见 iframe 共 0 个，索引 0 无效"），用例全部判失败。
            //   判据：跳转后主框架 URL 是否就是菜单 URL。
            if (IsSamePagePath(menu.IframeUrl, _page?.Url))
                return $"[快速导航成功]: 已进入 {menuName}（顶层页面，主框架已切换）。";

            var switchResult = await SwitchToIframe(selector: $"iframe[name='{menu.IframeName}']", token: navToken);

            if (switchResult.Contains("失败"))
                switchResult = await SwitchToIframe(index: 0, token: navToken);

            // ★★★ 2026-11-18：**切进 iframe ≠ 页面已经切到目标菜单**。
            //   postMessage 只是"请求"，壳完全可以不理；旧实现在这里直接返回"已进入 X"，
            //   于是后面所有断言都落在**上一个页签**上 —— 实测 8 条失败全是这个形态
            //   （"期望包含 '采集状态'，实际为 '设备信息…'"）。
            //   判据用 hash 路由（#/tagsSnapshot）：壳换页 = iframe 的 hash 变了。
            if (!switchResult.Contains("失败") && await WaitForFrameRouteAsync(menu.IframeUrl, 3_000, token))
                return $"[快速导航成功]: 已进入 {menuName}。状态: {switchResult}";

            // 没到目标页：再推一次 postMessage（壳偶尔丢第一条），然后再走真实点击兜底
            if (profile.JumpMode != MenuJumpMode.Click && !switchResult.Contains("失败"))
            {
                await EvaluateJumpMessageAsync(menu, profile, token);
                if (await WaitForFrameRouteAsync(menu.IframeUrl, 3_000, token))
                    return $"[快速导航成功]: 已进入 {menuName}（第二次 postMessage 后到位）。状态: {switchResult}";
            }

            // ★ 兜底：有些壳（管控平台 /index/appframe）**不认 postMessage 跳转**，
            //   只有真实点击菜单才会把业务页挂进 iframe / 切换主框架路由。
            //   旧实现到这里就返回"失败"，整轮用例的断言全落在空壳页面上。
            if (profile.JumpMode != MenuJumpMode.PostMessage)
            {
                var clickOk = await TryClickMenuInShellAsync(menu.MenuName, navToken);
                if (clickOk)
                {
                    var clickRes = $"主框架点击「{menu.MenuName}」成功";
                    await Task.Delay(1_500, navToken);

                    if (IsSamePagePath(menu.IframeUrl, _page?.Url))
                        return $"[快速导航成功]: 已进入 {menuName}（顶层页面，真实点击后主框架已切换）。状态: {clickRes}";

                    if (switchResult.Contains("失败"))
                    {
                        switchResult = await SwitchToIframe(selector: $"iframe[name='{menu.IframeName}']", token: navToken);
                        if (switchResult.Contains("失败"))
                            switchResult = await SwitchToIframe(index: 0, token: navToken);
                    }

                    if (await WaitForFrameRouteAsync(menu.IframeUrl, 3_000, token))
                        return $"[快速导航成功]: 已进入 {menuName}（真实点击后到位）。状态: {clickRes} → {switchResult}";

                    // ★ 到此仍没到位：**不许再说"成功"**。谎报成功会让 5 个断言全部
                    // 落在旧页面上，报告里显示的是"内容不符"，而真正的问题是"没跳过去"。
                    return $"[快速导航失败]: 点击了 {menuName}，但内容区仍停在 "
                         + $"{ShortUrl(_currentFrame?.Url ?? _page?.Url)}（目标 {menu.IframeUrl}）。"
                         + $"状态: {clickRes} → {switchResult}";
                }
            }

            return switchResult.Contains("失败")
                ? $"[快速导航失败]: 无法切到 {menuName} 的内容区（{switchResult}），目标 {menu.IframeUrl}"
                : $"[快速导航失败]: 已切到 {menuName} 的 iframe，但路由没有变化（当前 "
                  + $"{ShortUrl(_currentFrame?.Url ?? _page?.Url)}，目标 {menu.IframeUrl}）。"
                  + "壳可能没有响应 postMessage，请确认站点配置的 jumpMode。";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // ★ 2026-12-09：到点前**再判一次**是否其实已经到位。
            //   旧实现直接报失败，于是"慢一点但已经到了"被记成失败，
            //   摘要里还会出现"当前 == 目标"这种自相矛盾的行。
            if (IsSamePagePath(menu.IframeUrl, _currentFrame?.Url) || IsSamePagePath(menu.IframeUrl, _page?.Url))
                return $"[快速导航成功]: 已进入 {menuName}（超时预算末尾才到位，已按实际状态判定）。";

            return $"[快速导航失败]: {menuName} 在 30 秒内没有切到（当前 "
                 + $"{ShortUrl(_currentFrame?.Url ?? _page?.Url)}，目标 {menu.IframeUrl}）。"
                 + "已放弃本次导航，避免拖住后续步骤。";
        }
        catch (Exception ex)
        {
            return $"[快速导航失败]: {ex.Message}";
        }
    }

    /// <summary>
    /// 在**主框架**里按文本点击菜单。
    ///
    /// <para><b>为什么不复用 <see cref="ClickByText"/></b>：那个方法跟着 <c>_currentFrame</c>
    /// 走，而现在恰恰是"已经切进内容区 iframe"的时候要回头点壳上的菜单 ——
    /// 在业务 iframe 里找菜单名永远找不到（实测：某一步卡满 30s 超时）。</para>
    /// </summary>
    private async Task<bool> TryClickMenuInShellAsync(string text, CancellationToken token)
    {
        try
        {
            var loc = _page.GetByText(text, new() { Exact = true }).First;
            if (await WithCancellationAsync(loc.CountAsync(), token) == 0) return false;

            await WithCancellationAsync(
                loc.ClickAsync(new() { Timeout = 3_000 }), token);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }
    /// <summary>让壳把业务页挂进内容区（radp 的 <c>radp::jumpMenu</c> postMessage）。</summary>
    private async Task EvaluateJumpMessageAsync(MenuItem menu, SiteProfile profile, CancellationToken token)
    {
        string jumpName = string.IsNullOrWhiteSpace(profile.JumpMessageName)
            ? "radp::jumpMenu"
            : profile.JumpMessageName;

        await WithCancellationAsync(_page.EvaluateAsync("""
            ([resourceId, postName]) => {
                window.postMessage(JSON.stringify({
                    postName: postName,
                    data: { value: resourceId, params: {}, isReset: false }
                }), "*");
            }
        """, new object[] { menu.MenuCode, jumpName }), token);
    }

    /// <summary>
    /// 等内容区的 **hash 路由**变成目标菜单。
    ///
    /// <para><b>为什么用 hash 而不是"内容里有没有某个词"</b>：词是断言的事，
    /// 导航只该关心"哪个页面"；而 radp 这类壳的每一次换页都会改 <c>#/xxx</c>。</para>
    ///
    /// <para>没有 hash 的菜单（普通地址）不做校验，返回 true —— 不能因为拿不到判据就判失败。</para>
    /// </summary>
    private async Task<bool> WaitForFrameRouteAsync(string? menuUrl, int timeoutMs, CancellationToken token)
    {
        var expected = ExtractHashRoute(menuUrl);
        if (expected.Length == 0) return true;

        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            if (RouteMatches(expected)) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(200, token);
        }
    }

    private bool RouteMatches(string expected)
    {
        // 先看当前上下文（内容区 iframe），再看主框架：有些壳是主框架换 hash
        var actual = ExtractHashRoute(_currentFrame?.Url);
        if (actual.Length == 0) actual = ExtractHashRoute(_page?.Url);
        return actual.Length > 0 && string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>取 <c>#</c> 之后的路由（去掉 query 与首尾斜杠，统一小写）。</summary>
    internal static string ExtractHashRoute(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";

        int i = url.IndexOf('#');
        if (i < 0 || i == url.Length - 1) return "";

        var hash = url[(i + 1)..];
        int q = hash.IndexOf('?');
        if (q >= 0) hash = hash[..q];

        return hash.Trim().Trim('/').ToLowerInvariant();
    }

    [Description("导出、下载文件：点导出按钮并等文件落到 Downloads。能区分「下载」「打开新页面预览」「后台生成中」三种结局")]
    public async Task<string> ExportFile(
        [Description("导出按钮显示的文字，例如：'导出'（留空=「导出」）")] string text = "",
        [Description("等待下载的最长秒数，默认 30；大数据量导出可调大到 120")] int timeoutSeconds = 30,
        CancellationToken token = default)
    {
        string target = string.IsNullOrEmpty(text) ? "导出" : text;
        int waitSec = Math.Clamp(timeoutSeconds <= 0 ? 30 : timeoutSeconds, 5, 600);

        try
        {
            // ★ 2026-11-09：三种结局并行等，不能只等下载。
            //   旧实现硬编码 10 秒且只等 Download 事件 —— 后端生成上万行 Excel 时 10s 必误判失败；
            //   而"导出"实际打开预览页/打印页时根本没有 Download 事件，AI 会反复点、点到轮次耗尽。
            int pagesBefore = _page?.Context?.Pages.Count ?? 0;
            var downloadTask = _page.WaitForDownloadAsync(new PageWaitForDownloadOptions { Timeout = waitSec * 1000 });

            string clickResult = await ClickByText(target, tagHint: "", token: token);
            if (clickResult.Contains("失败"))
                return $"[失败]: 无法点击导出按钮 '{target}'。{clickResult}";

            IDownload download;
            try
            {
                download = await downloadTask.WaitAsync(TimeSpan.FromSeconds(waitSec), token);
            }
            catch (TimeoutException)
            {
                return await DiagnoseNoDownloadAsync(target, pagesBefore, waitSec, token);
            }

            string fileName = download.SuggestedFilename;
            if (!fileName.Contains(".")) fileName += ".xlsx";

            // ★ 2026-10-28 路径铁律：下载统一放 {BaseDirectory}/TestStudio/Downloads
            string exportFilePath = Path.Combine(Core.Services.DataRoot.Resolve(), "Downloads");
            if (!Directory.Exists(exportFilePath)) Directory.CreateDirectory(exportFilePath);

            // ★ 同名不覆盖：同一用例多次导出会互相盖掉，"文件是否存在/大小"的断言随之失真
            string savePath = Path.Combine(exportFilePath, fileName);
            if (File.Exists(savePath))
            {
                string stem = Path.GetFileNameWithoutExtension(fileName);
                string ext = Path.GetExtension(fileName);
                for (int i = 2; File.Exists(savePath) && i < 1000; i++)
                    savePath = Path.Combine(exportFilePath, $"{stem}-{i}{ext}");
            }

            await download.SaveAsAsync(savePath);

            LogService.Instance.AddLog("PlaywrightTools", $"导出成功: {savePath}", "info");
            return $"[FINISH] SUCCESS: 文件 '{Path.GetFileName(savePath)}' 已成功保存到服务器路径 {savePath}。该步骤已完成。";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"[异常]: 导出失败：{ex.Message}{FrameFailureHint()}";
        }
    }

    /// <summary>
    /// 点了导出却没等到下载：分清「开了新页面」「后台生成中」「按钮根本没生效」。
    /// 目的是让 AI 下一步有明确动作，而不是拿同一句话原样重试到轮次耗尽。
    /// </summary>
    private async Task<string> DiagnoseNoDownloadAsync(
        string target, int pagesBefore, int waitSec, CancellationToken token)
    {
        var pages = _page?.Context?.Pages;
        if (pages != null && pages.Count > pagesBefore)
        {
            string newestTitle = "";
            try { newestTitle = (await pages[pages.Count - 1].TitleAsync()).Trim(); } catch { }
            return $"[ExportFile] [打开了新页面]: 点「{target}」后没有下载，而是新开了页面「{newestTitle}」。" +
                   "先 ListPages 看清单，再用 SwitchToPage 接管；若该页是预览/打印页，无需再等下载。";
        }

        // 页面是否出现"生成中/导出中"提示 ⇒ 异步任务，需要等或去任务列表取
        bool pending = false;
        try
        {
            string raw = await WithCancellationAsync(
                ContextEvaluateAsync("""
                () => {
                    const kw = ['导出中', '生成中', '正在导出', '正在生成', '请稍候', '处理中'];
                    const t = (document.body && document.body.innerText) || '';
                    return kw.some(k => t.indexOf(k) >= 0) ? '1' : '0';
                }
                """), token);
            pending = raw == "1";
        }
        catch { }

        if (pending)
            return $"[ExportFile] [后台生成中]: 页面出现「导出中/生成中」提示，{waitSec}s 内未落盘。" +
                   "请稍后重试本工具，或先切到「导出任务/下载中心」页面取文件。";

        return $"[ExportFile] [未检测到下载]: 点「{target}」后 {waitSec}s 内既无下载也无新页面。" +
               "排查顺序：① 按钮文字是否精确（用 SnapshotInteractive 看真实文案）" +
               " ② 是否还有二次确认弹窗（确认框被默认取消，可先 SetDialogPolicy(\"accept\")）" +
               " ③ 是否要先选条件/日期范围再导出。";
    }

    [Description("导航到指定URL")]

    public async Task<string> NavigateAsync(
        [Description("完整的目标 URL 地址，如 http://192.168.1.1/#/login")] string url,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(url))
                return "[导航失败]: 未提供有效的 URL";

            // ★ 2026-12-06：聊天链没人推页 ⇒ 先要一次。没有页时返回人话，不抛 NRE。
            var (page, pageError) = await EnsurePageAsync(token);
            if (page is null)
            {
                RaiseAction("navigate", url, null, false);
                return $"[NavigateAsync] [导航失败]: {pageError}";
            }

            var response = await WithCancellationAsync(
                page.GotoAsync(url, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 30_000
                }),
                token);

            try
            {
                await WithCancellationAsync(
                    page.WaitForLoadStateAsync(LoadState.NetworkIdle,
                        new() { Timeout = 10_000 }),
                    token);
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 忽略网络空闲超时 */ }

            RaiseAction("navigate", url, null, true);
            return $"[NavigateAsync] [导航成功]: {url} (HTTP {response?.Status ?? 0})";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            RaiseAction("navigate", url, null, false);
            return $"[NavigateAsync] [导航失败]: {ex.Message}";
        }
    }


    [Description("点击页面元素")]

    public async Task<string> SmartClick(
        [Description("CSS 选择器，如 button#login、.submit-btn")] string selector,
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行，用于弹窗/表格内同构元素")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个，用于同 placeholder/同 class 的重复元素")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            var scoped = await ApplyActionScopeAsync(selector, row, index, scope, token);
            if (scoped.StartsWith("[作用域错误]")) return scoped;

            try
            {
                // ── 帧内自愈：帧被 SUT 重建/重导航时自动恢复并重试一次，AI 无需手动重切 ──
                await WithFrameHealAsync(async () =>
                {
                    await WithCancellationAsync(
                        ParseSelector(scoped).ClickAsync(new() { Timeout = 8000 }),
                        token);
                }, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // ── iframe 智能兜底：当前上下文点不到 → 跨可见 frame 搜索后重试 ──
                if (!await TryAutoSwitchFrameForSelectorAsync(scoped, token))
                    throw;

                var retry = ParseSelector(scoped);
                await WithCancellationAsync(
                    retry.ClickAsync(new() { Timeout = 8000 }),
                    token);
            }

            await Task.Delay(500, token);
            string desc = await ScopeDescAsync(row, index, token);
            // ★ 计数必须用未取 .First 的定位器：数 .First 包装后的 locator 恒得 1，
            //   "作用域内匹配 N 处"的歧义提示会是死代码，AI 永远收不到 row/index 引导。
            int count = await SafeCountAsync(ParseSelectorCore(scoped), token);
            string hint = count > 1 && index == null && row == null
                ? $"（作用域内匹配 {count} 处，已点第 1 处；要其他处请用 row/index 参数）"
                : $"（{desc}）";
            return $"{ContextTagWithUrl} [SmartClick] [点击成功]: {scoped} {hint}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SmartClick] [点击失败]: {ex.Message}{FrameFailureHint()}"; }
    }

    /// <summary>安全计数（失败不炸，返回 -1 表示无法统计）</summary>
    private async Task<int> SafeCountAsync(ILocator locator, CancellationToken token)
    {
        try { return await WithCancellationAsync(locator.CountAsync(), token); }
        catch { return -1; }
    }

    [Description("强制点击元素，忽略可见性和遮挡")]

    public async Task<string> ForceClick(
        [Description("CSS 选择器，强制点击目标元素")] string selector,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            var locator = ParseSelector(selector);
            await WithCancellationAsync(
                locator.ClickAsync(new LocatorClickOptions
                {
                    Force = true,
                    Timeout = 8000
                }),
                token);

            await Task.Delay(800, token);
            return $"[ForceClick] [点击成功]: {selector}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[ForceClick] [点击失败]: {ex.Message}"; }
    }

    [Description("通过 JavaScript 触发点击事件,禁止点击导出按钮")]

    public async Task<string> JsClick(
        [Description("CSS 选择器，如 .title-name；与 text 至少提供一个")] string selector,
        [Description("元素的精确文本内容；与 selector 至少提供一个")] string text,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

                    string result;

                    if (!string.IsNullOrEmpty(text))
                    {
                        result = await WithCancellationAsync(
                            ContextEvaluateAsync(@"
                    (text) => {
                        const all = document.querySelectorAll('*');
                        for (const el of all) {
                            if (el.children.length === 0 &&
                                el.textContent.trim() === text) {
                                el.click();
                                el.dispatchEvent(new MouseEvent('click', {
                                    bubbles: true, cancelable: true, view: window
                                }));
                                return '[JsClick] 点击包含文本的元素成功: '
                                    + el.tagName + ' class=' + el.className;
                            }
                        }
                        return '[JsClick] [点击失败]: 未找到包含文本的元素: ' + text;
                    }", text.Trim()),
                            token);
                    }
                    else if (!string.IsNullOrEmpty(selector))
                    {
                        result = await WithCancellationAsync(
                            ContextEvaluateAsync(@"
                    (sel) => {
                        const el = document.querySelector(sel);
                        if (!el) return '[JsClick] 未找到元素: ' + sel;
                        el.click();
                        el.dispatchEvent(new MouseEvent('click', {
                            bubbles: true, cancelable: true, view: window
                        }));
                        return '[JsClick] [点击成功]: ' + sel;
                    }", selector),
                            token);
                    }
            else
            {
                return "[js_click] [点击失败]: 需要提供 selector 或 text 参数";
            }

            await Task.Delay(800, token);
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[js_click] [点击失败]: {ex.Message}"; }
    }

    [Description("通过文本点击按钮或链接,禁止点击导出按钮")]

    public async Task<string> ClickByText(
        [Description("按钮显示的精确文本，如「新建」「查询」「确定」")] string text,
        [Description("可选：元素标签提示，如 button、a，不确定可留空")] string tagHint = "",
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行（如行内「删除」按钮）")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        // ── 弹窗优先 / 行列索引：改写为引擎选择器链后走 SmartClick，失败再回退原策略 ──
        if (row != null || index != null ||
            (!string.Equals(scope, "page", StringComparison.OrdinalIgnoreCase)
             && await HasVisibleDialogAsync(token)))
        {
            var scoped = await ApplyActionScopeAsync($"text={text}", row, index, scope, token);
            if (!scoped.StartsWith("[作用域错误]"))
            {
                var scopedResult = await SmartClick(scoped, token: token);
                if (!scopedResult.Contains("[点击失败]") && !scopedResult.Contains("未找到"))
                    return scopedResult;
            }
        }

        var core = await ClickByTextCoreAsync(text, tagHint, token);
        if (!core.Contains("[点击失败]") && !core.Contains("未找到"))
            return core;

        // ── 菜单语义兜底（★ 2026-10-29）──
        //   这套 SUT：一级/二级菜单在 **iframe 外**，功能页在 iframe 内。
        //   主套件之所以从没踩过这个坑，是因为它不写"点某段文字"，而写 `quick_navigate(菜单名)`——
        //   工具内部掌握菜单树、iframe 名、顶层页判据，跳完**主动切帧**。
        //   录制产物只会退化成 `click_by_text("历史查询")`，于是停在 iframe 内时必然 miss。
        //   所以这里做同样的语义还原：文本命中菜单树 → 走 QuickNavigate，而不是裸点击。
        //   （放在"当前帧找不到"之后：功能页里若有同名按钮，仍然优先点它。）
        if (!_inMenuFallback.Value)
        {
            var menu = MenuItems.FirstOrDefault(m => m.MenuName == text || m.MenuNameAll == text);
            if (menu != null)
            {
                _inMenuFallback.Value = true;
                try
                {
                    var nav = await QuickNavigate(menu.MenuName, token);
                    if (!nav.Contains("失败") && !nav.Contains("错误"))
                    {
                        LogService.Instance.AddLog("PlaywrightTools",
                            $"[菜单语义兜底] 「{text}」按 quick_navigate 处理（菜单在 iframe 外，已自动切帧）", "warning");
                        return nav;
                    }
                }
                finally { _inMenuFallback.Value = false; }
            }
        }

        // ── 主框架兜底（★ 2026-10-29，用户实测）──
        //   这套 SUT 的**一级/二级菜单在 iframe 外**（左侧导航属于外层壳），
        //   业务功能页在 iframe 内。当前停在 iframe 时点「历史查询」「点位查询」这类
        //   导航项必然找不到（实测报「[点击失败], 未找到: 历史查询」）。
        //   这里临时切回主框架点，点完复位回原 iframe。
        try
        {
            var mainHit = await TryClickInMainFrameAsync(text, tagHint, token);
            if (mainHit != null) return mainHit;
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 兜底失败继续走原策略 */ }

        // ── iframe 智能兜底：当前上下文找不到文字 → 跨可见 frame 搜索 ──
        try
        {
            var visibleSelectors = await GetVisibleTopIframeSelectorsAsync(token);
            IFrame? hit = null;
            int hitCount = 0;
            foreach (var css in visibleSelectors)
            {
                var frameEl = await _page.QuerySelectorAsync(css);
                var frame = frameEl == null ? null : await frameEl.ContentFrameAsync();
                if (frame == null) continue;

                long count;
                try { count = await frame.GetByText(text, new() { Exact = true }).CountAsync(); }
                catch { continue; }

                if (count > 0) { hit = frame; hitCount++; }
            }

            if (hitCount == 1 && hit != null)
            {
                ApplyFrame(hit, $"唯一包含文本「{text}」的 iframe");
                LogService.Instance.AddLog("PlaywrightTools",
                    $"[iframe智能兜底] 已在唯一包含文本「{text}」的 iframe 中定位，URL: {hit.Url}", "warning");
                return await ClickByTextCoreAsync(text, tagHint, token);
            }
        }
        catch { /* 兜底失败返回原始结果 */ }

        return core;
    }

    /// <summary>
    /// 主框架兜底点击（菜单在 iframe 外的情况）。
    ///
    /// 背景（用户 2026-10-29 实测）：「进入 Iframe 后无法识别到左侧二级导航，一级、二级菜单
    /// 在 iframe 外，功能在 iframe 内，切换是个痛点」。录制的导航步骤是纯文本点击，
    /// 停在 iframe 内时必然 miss（报「[点击失败], 未找到: 历史查询」）。
    ///
    /// 做法：确认主框架里确实有这段文本才切，**临时**把上下文切到主框架点击，
    /// 然后复位回原 iframe（点菜单后业务页仍是同一个 iframe，只是内容重新导航）。
    /// 若原 iframe 已被重建（detached）则停在主框架，下一步的跨帧/placeholder 兜底会自己切回来。
    /// 返回 null 表示「主框架也没有」→ 调用方继续走原有策略。
    /// </summary>
    private async Task<string?> TryClickInMainFrameAsync(string text, string tagHint, CancellationToken token)
    {
        if (_currentFrame == null) return null;      // 已经在主框架，无需兜底

        bool inMain;
        try
        {
            inMain = await WithCancellationAsync(
                _page.GetByText(text, new() { Exact = true }).CountAsync(), token) > 0;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }

        if (!inMain) return null;                    // 主框架也没有 → 别瞎切

        var savedFrame = _currentFrame;
        var savedSelector = _currentFrameSelector;
        var savedUrl = _currentFrameUrl;

        _currentFrame = null;                        // 临时切出
        _currentFrameSelector = null;
        _currentFrameUrl = null;

        string result;
        try
        {
            result = await ClickByTextCoreAsync(text, tagHint, token);
        }
        finally
        {
            bool alive = false;
            try { alive = _page.Frames.Contains(savedFrame); } catch { }

            if (alive)
            {
                _currentFrame = savedFrame;          // 复位：业务页仍在 iframe 内
                _currentFrameSelector = savedSelector;
                _currentFrameUrl = savedUrl;
            }
            else
            {
                LogService.Instance.AddLog("PlaywrightTools",
                    "[主框架兜底] 点完菜单后原 iframe 已被重建，上下文停在主框架（下一步会自动重新切入）", "warning");
            }
        }

        if (result.Contains("[点击失败]") || result.Contains("未找到")) return null;

        LogService.Instance.AddLog("PlaywrightTools",
            $"[主框架兜底] 「{text}」在 iframe 外（菜单/导航），已点中并复位上下文", "warning");
        return $"{result}（主框架菜单，上下文已复位）";
    }

    private async Task<string> ClickByTextCoreAsync(
        string text, string tagHint, CancellationToken token, bool retried = false)    {
        if (Regex.IsMatch(text, @"^[a-f0-9]{8}-([a-f0-9]{4}-){3}[a-f0-9]{12}$", RegexOptions.IgnoreCase))
        {
            return $"[失败]: 你正在尝试通过技术 ID '{text}' 点击。请使用按钮上的可见文本（如'导出'、'查询'）。";
        }
        try
        {
            token.ThrowIfCancellationRequested();

            string frameDesc = _currentFrame != null ? "[iframe]" : "[主页面]";

            // 策略1：GetByRole Button
            try
            {
                ILocator btn = _currentFrame != null
                    ? _currentFrame.GetByRole(AriaRole.Button,
                        new() { Name = text, Exact = false })
                    : _page.GetByRole(AriaRole.Button,
                        new() { Name = text, Exact = false });

                if (await WithCancellationAsync(btn.CountAsync(), token) > 0)
                {
                    await WithCancellationAsync(
                        btn.First.ClickAsync(new() { Timeout = 5000 }), token);
                    await Task.Delay(600, token);
                    return $"{frameDesc} [ClickByText] [点击成功]: {text}";
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            // 策略2：GetByText
            try
            {
                ILocator byText = _currentFrame != null
                    ? _currentFrame.GetByText(text, new() { Exact = true })
                    : _page.GetByText(text, new() { Exact = true });

                if (await WithCancellationAsync(byText.CountAsync(), token) > 0)
                {
                    var el = byText.First;
                    var tag = await WithCancellationAsync(
                        el.EvaluateAsync<string>("el => el.tagName.toLowerCase()"), token);

                    if (tag == "span")
                    {
                        await WithCancellationAsync(
                            el.EvaluateAsync(@"el => {
                                const btn = el.closest(
                                    'button, a, [role=""button""], .el-button');
                                if (btn) { btn.click(); return true; }
                                el.click();
                            }"),
                            token);
                    }
                    else
                    {
                        await WithCancellationAsync(
                            el.ClickAsync(new() { Timeout = 5000 }), token);
                    }

                    await Task.Delay(600, token);
                    return $"{frameDesc} [ClickByText] [点击成功]: {text}";
                }
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // 策略2异常（如严格模式冲突）→ 不返回，继续策略3 JS 兜底
                LogService.Instance.AddLog("PlaywrightTools",
                    $"ClickByText 策略2(GetByText)异常，转策略3: {text}", "info");
            }

            // 策略3：JS 遍历
            var js = $$"""
            (() => {
                const text = {{JsonConvert.SerializeObject(text)}};
                const elems = [
                    ...document.querySelectorAll('button'),
                    ...document.querySelectorAll('[role="button"]'),
                    ...document.querySelectorAll('a.el-button, .el-link'),
                    ...document.querySelectorAll('a[class*="el-link"]'),
                ];
                for (const el of elems) {
                    const t = (el.innerText || el.textContent || '').trim();
                    if (t === text || t.includes(text)) {
                        const s = window.getComputedStyle(el);
                        if (s.display !== 'none' &&
                            s.visibility !== 'hidden' && !el.disabled) {
                            el.click();
                            el.dispatchEvent(new MouseEvent('click',
                                { bubbles:true, cancelable:true, view:window }));
                            return 'JS [点击成功]: ' + el.tagName + ' text=' + t;
                        }
                    }
                }
                const walker = document.createTreeWalker(
                    document.body, NodeFilter.SHOW_TEXT);
                let node;
                while (node = walker.nextNode()) {
                    if ((node.textContent || '').trim() === text) {
                        let el = node.parentElement;
                        while (el && el !== document.body) {
                            if (['BUTTON','A'].includes(el.tagName) ||
                                el.classList.contains('el-button') ||
                                el.classList.contains('el-link') ||
                                el.getAttribute('role') === 'button') {
                                el.click();
                                return 'TreeWalker [点击成功]: ' + el.className;
                            }
                            el = el.parentElement;
                        }
                    }
                }
                const all = elems
                    .map(e => `${e.tagName}[${e.className}]="${(e.innerText||'').trim()}"`)
                    .join('\n');
                return '[点击失败], 未找到: ' + text + '\n可见按钮:\n' + all;
            })()
            """;

            string jsResult = _currentFrame != null
                ? await WithCancellationAsync(
                    _currentFrame.EvaluateAsync<string>(js), token) ?? ""
                : await WithCancellationAsync(
                    _page.EvaluateAsync<string>(js), token) ?? "";

            await Task.Delay(600, token);
            return jsResult;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // ── 帧陈旧失效（SUT 重建/重导航 iframe）→ 自愈后重试一次，AI 无需手动重切 ──
            if (!retried && _currentFrame != null && IsTransientFrameError(ex)
                && await TryHealCurrentFrameAsync(token))
                return await ClickByTextCoreAsync(text, tagHint, token, retried: true);
            return $"[ClickByText] [点击失败]: {ex.Message}{FrameFailureHint()}";
        }
    }


    [Description("鼠标悬停元素")]
    public async Task<string> SmartHover(
        [Description("CSS 选择器，指定要悬停的目标元素")] string selector,
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            var scoped = await ApplyActionScopeAsync(selector, row, index, scope, token);
            if (scoped.StartsWith("[作用域错误]")) return scoped;
            await WithFrameHealAsync(async () =>
            {
                await WithCancellationAsync(
                    ParseSelector(scoped).HoverAsync(new LocatorHoverOptions { Timeout = 5000 }),
                    token);
            }, token);
            await Task.Delay(500, token);
            return $"{ContextTagWithUrl} [SmartHover] 悬停成功: {scoped}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SmartHover] [悬停失败]: {ex.Message}{FrameFailureHint()}"; }
    }

    [Description("向输入框输入文本")]

    public async Task<string> SmartType(
        [Description("输入框定位方式，优先用 placeholder: 前缀，也支持 label:、CSS:nth(N)、input[type=password]")] string selector,
        [Description("要输入的文本内容")] string text,
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行，用于弹窗/表格内同构输入框")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个，用于同 placeholder/同 class 的重复输入框")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            // 弹窗作用域 + 行/列索引：改写过则走引擎选择器链填充
            var scoped = await ApplyActionScopeAsync(selector, row, index, scope, token);
            if (scoped.StartsWith("[作用域错误]")) return scoped;
            if (scoped != selector)
                return await TypeByCss(scoped, text, token);

            if (selector.StartsWith("placeholder:"))
            {
                string ph = selector["placeholder:".Length..].Trim();
                return await TypeByPlaceholder(ph, text, token);
            }

            if (selector.StartsWith("label:"))
            {
                string label = selector["label:".Length..].Trim();
                return await TypeByLabel(label, text, token);
            }

            var nthMatch = Regex.Match(selector, @"(.+):nth\((\d+)\)");
            if (nthMatch.Success)
            {
                string baseSelector = nthMatch.Groups[1].Value.Trim();
                int nthIndex = int.Parse(nthMatch.Groups[2].Value);
                return await TypeByNth(baseSelector, nthIndex, text, token);
            }

            if (selector == "input[type=password]" ||
                selector == ".el-input__inner[type=password]")
                return await TypeByAttribute("type", "password", text, token);

            return await TypeByCss(selector, text, token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SmartType] [输入失败]: {ex.Message}"; }
    }


    [Description("根据Placeholder向输入框输入文本")]

    public async Task<string> TypeByPlaceholder(
        [Description("输入框的 placeholder 属性文字")] string placeholder,
        [Description("要输入的文本内容")] string text,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            // ★ 2026-10-29：先探测存在性。旧实现直接 ClearAsync，找不到要等满 30s 默认超时
            //   才失败，一批用例会被这种「静默等待」拖成几分钟；而且日志只有超时信息。
            ILocator probe = _currentFrame != null
                ? _currentFrame.GetByPlaceholder(placeholder)
                : _page.GetByPlaceholder(placeholder);
            if (await WithCancellationAsync(probe.CountAsync(), token) == 0)
            {
                // 当前 frame 没有 → 按 placeholder 跨 iframe 兜底一次（SUT 业务页都在 iframe 里），
                // 换到唯一命中的 frame 后继续往下填。
                if (!await TryAutoSwitchFrameForPlaceholderAsync(placeholder, token))
                    return $"{ContextTagWithUrl} [TypeByPlaceholder] [输入失败]: "
                         + $"页面上没有 placeholder 含「{placeholder}」的输入框{FrameFailureHint()}";
            }

            await WithFrameHealAsync(async () =>
            {
                ILocator locator = _currentFrame != null
                    ? _currentFrame.GetByPlaceholder(placeholder)
                    : _page.GetByPlaceholder(placeholder);

                await WithCancellationAsync(locator.First.ClearAsync(), token);
                await WithCancellationAsync(locator.First.FillAsync(text), token);
            }, token);
            await Task.Delay(300, token);
            return $"{ContextTagWithUrl} [placeholder='{placeholder}'] [输入成功]: {text}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"[TypeByPlaceholder] [输入失败]: {ex.Message}{FrameFailureHint()}";
        }
    }


    [Description("根据Label向输入框输入文本")]

    public async Task<string> TypeByLabel(
        [Description("表单 label 的显示文字")] string labelText,
        [Description("要输入的文本内容")] string text,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            // ★ 2026-10-29：先 CountAsync 探测再动手。旧实现直接 ClearAsync，
            //   找不到就等满 Playwright 默认超时（30s）才抛 —— 慢，而且日志只有一句
            //   「输入框未找到」，看不出是 label 不存在还是页面没切过来。
            ILocator locator = _currentFrame != null
                ? _currentFrame.GetByLabel(labelText)
                : _page.GetByLabel(labelText);

            if (await WithCancellationAsync(locator.CountAsync(), token) > 0)
            {
                await WithCancellationAsync(locator.First.ClearAsync(), token);
                await WithCancellationAsync(locator.First.FillAsync(text), token);
                await Task.Delay(300, token);
                return $"[label='{labelText}'] [输入成功]: {text}";
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // label 文本非法等异常都走下面的降级链，不在这里失败
        }

        // ★ 2026-10-29 治本（用户实测：`type` + `selector:"label:请输入标签点"` 必失败）：
        //   Element UI / Ant Design 的输入框**往往没有 <label>**，它的「标签文字」其实是
        //   placeholder；而录制产物里的 `label:xxx` 大多来自 codegen 的
        //   `GetByRole(Textbox, Name="xxx")` —— 无 label 的输入框，可访问名就是 placeholder
        //   （见 PlaywrightCodegenService 的 roleName 分支）。⇒ GetByLabel 恒 miss。
        //   降级顺序：placeholder（最常见）→ JS（label/el-form-item/aria/唯一可见框兜底）。
        string byPh = await TypeByPlaceholder(labelText, text, token);
        if (byPh.Contains("[输入成功]"))
            return $"[label='{labelText}'→placeholder] [输入成功]: {text}";

        return await TypeByLabelJs(labelText, text, token);
    }

    [Description("根据Label向输入框输入文本，用于 JS 降级定位")]

    public async Task<string> TypeByLabelJs(
        [Description("表单 label 的显示文字")] string labelText,
        [Description("要输入的文本内容")] string text,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            var js = $$"""
            (() => {
                const labelText = {{JsonConvert.SerializeObject(labelText)}};
                const text      = {{JsonConvert.SerializeObject(text)}};

                // 归一：去空白 + 去标签冒号/星号，避免「标签点：」「* 标签点」这类差异
                const norm = s => (s || '').replace(/\s+/g, '').replace(/[：:*＊]/g, '').toLowerCase();
                const want = norm(labelText);

                const inputs = [...document.querySelectorAll('input, textarea')]
                    .filter(el => !el.disabled && (el.type || '') !== 'hidden');

                const setValue = (el) => {
                    // 受控组件（React / Vue el-input）必须用原型上的 setter，
                    // 直接 el.value = 不会触发框架的数据绑定。
                    const proto = (el instanceof HTMLTextAreaElement)
                        ? window.HTMLTextAreaElement.prototype
                        : window.HTMLInputElement.prototype;
                    const desc = Object.getOwnPropertyDescriptor(proto, 'value');
                    if (desc && desc.set) desc.set.call(el, text); else el.value = text;
                    el.dispatchEvent(new Event('input',  { bubbles: true }));
                    el.dispatchEvent(new Event('change', { bubbles: true }));
                    el.dispatchEvent(new Event('blur',   { bubbles: true }));
                };
                const hit = (el, how) => {
                    try { el.focus(); } catch (e) {}
                    setValue(el);
                    return '[label JS/' + how + '] [输入成功]: ' + text;
                };

                // ① 原生 <label for=...> 或 <label> 包住 input
                const labels = [...document.querySelectorAll('label')]
                    .filter(l => norm(l.textContent).includes(want));
                for (const l of labels) {
                    const forId = l.getAttribute('for');
                    const el = forId ? document.getElementById(forId)
                                     : (l.parentElement && l.parentElement.querySelector('input, textarea'));
                    if (el) return hit(el, 'label');
                }

                // ② Element UI / AntD 的表单项：label 是 div/span，不是 <label>
                const items = [...document.querySelectorAll('.el-form-item, .ant-form-item')];
                for (const it of items) {
                    const lab = it.querySelector('.el-form-item__label, .ant-form-item-label');
                    if (lab && norm(lab.textContent).includes(want)) {
                        const el = it.querySelector('input, textarea');
                        if (el) return hit(el, 'form-item');
                    }
                }

                // ③ placeholder / aria-label / title —— 「请输入标签点」这类本来就是 placeholder
                const attrHit = inputs.find(el => (
                    norm(el.getAttribute('placeholder')) + '|' +
                    norm(el.getAttribute('aria-label')) + '|' +
                    norm(el.getAttribute('title'))
                ).includes(want));
                if (attrHit) return hit(attrHit, 'placeholder');

                // ★ 注意：这里**刻意不做**「页面上只有一个可见输入框就填它」的兜底 ——
                //   静默填错框会产出假绿（步骤"通过"但填错了字段），比红更难查。

                // ④ 失败必须给证据：把页面上真实的输入框列出来，便于下次定位
                const visible = inputs.filter(el => el.offsetParent !== null);
                const brief = visible.slice(0, 5).map(el => {
                    const ph = el.getAttribute('placeholder')
                            || el.getAttribute('aria-label')
                            || el.getAttribute('title') || '(无)';
                    return el.tagName.toLowerCase() + '[' + (el.type || '') + '] ' + ph;
                }).join(' ; ');
                return '[TypeByLabelJs] [输入框未找到]: ' + labelText
                     + '（可见输入框 ' + visible.length + ' 个' + (brief ? '：' + brief : '') + '）';
            })()
            """;

            string result = _currentFrame != null
                ? await WithCancellationAsync(
                    _currentFrame.EvaluateAsync<string>(js), token)
                : await WithCancellationAsync(
                    _page.EvaluateAsync<string>(js), token);

            return result ?? "[TypeByLabelJs] [输入成功]";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[TypeByLabelJs] [输入失败]: {ex.Message}"; }
    }


    [Description("根据索引向输入框输入文本")]

    public async Task<string> TypeByNth(
        [Description("CSS 选择器，匹配多个同类元素时使用")] string selector,
        [Description("目标元素的索引，从 0 开始")] int index,
        [Description("要输入的文本内容")] string text,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            ILocator locator = _currentFrame != null
                ? _currentFrame.Locator(selector).Nth(index)
                : _page.Locator(selector).Nth(index);

            await WithCancellationAsync(locator.ClearAsync(), token);
            await WithCancellationAsync(locator.FillAsync(text), token);
            await Task.Delay(300, token);
            return $"[{selector}:nth({index})] [输入成功]: {text}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[TypeByNth] [输入失败]: {ex.Message}"; }
    }

    [Description("根据属性向输入框输入文本")]
    public async Task<string> TypeByAttribute(
        [Description("HTML 属性名，如 type、name、data-field")] string attr,
        [Description("属性值，如 password、username")] string value,
        [Description("要输入的文本内容")] string text,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            string sel = $"input[{attr}='{value}']";
            ILocator locator = _currentFrame != null
                ? _currentFrame.Locator(sel).First
                : _page.Locator(sel).First;

            await WithCancellationAsync(locator.ClearAsync(), token);
            await WithCancellationAsync(locator.FillAsync(text), token);
            await Task.Delay(300, token);
            return $"[input[{attr}={value}]] [输入成功]: {text}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[TypeByAttribute] [输入失败]: {ex.Message}"; }
    }

    [Description("根据css向输入框输入文本")]
    public async Task<string> TypeByCss(
        [Description("输入框的 CSS 选择器")] string selector,
        [Description("要输入的文本内容")] string text,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            await WithFrameHealAsync(async () =>
            {
                ILocator locator = _currentFrame != null
                    ? _currentFrame.Locator(selector).First
                    : _page.Locator(selector).First;

                await WithCancellationAsync(locator.ClearAsync(), token);
                await WithCancellationAsync(
                    locator.FillAsync(text, new() { Timeout = 8000 }), token);
            }, token);
            await Task.Delay(300, token);
            return $"{ContextTagWithUrl} [{selector}] [输入成功]: {text}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[TypeByCss] [输入失败]: {ex.Message}{FrameFailureHint()}"; }
    }


    [Description("等待元素出现")]
    public async Task<string> SmartWaitForSelector(
        [Description("CSS 选择器，指定要等待的目标元素")] string selector,
        [Description("等待状态：visible（默认）/ attached / hidden / detached")] string state,
        [Description("超时毫秒数，默认 10000")] string timeout,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            int ms = int.TryParse(timeout, out var t) ? t : 10000;
            var stateEnum = state switch
            {
                "hidden" => WaitForSelectorState.Hidden,
                "attached" => WaitForSelectorState.Attached,
                "detached" => WaitForSelectorState.Detached,
                _ => WaitForSelectorState.Visible
            };

            Task waitTask = _currentFrame != null
                ? _currentFrame.WaitForSelectorAsync(selector,
                    new FrameWaitForSelectorOptions
                    { State = stateEnum, Timeout = ms })
                : _page.WaitForSelectorAsync(selector,
                    new PageWaitForSelectorOptions
                    { State = stateEnum, Timeout = ms });

            await WithCancellationAsync(waitTask, token);

            return $"[SmartWaitForSelector] [等待元素成功]: 元素已{state}: {selector}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"[SmartWaitForSelector] [等待元素失败]: {selector} — {ex.Message}";
        }
    }


    [Description("等待页面加载状态")]
    public async Task<string> SmartWaitForLoadState(
        [Description("加载状态：networkidle / domcontentloaded / load")] string state,
        [Description("超时毫秒数，默认 15000")] string timeoutStr,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            int timeout = int.TryParse(timeoutStr, out int t) ? t : 15000;
            var loadState = state?.ToLower() switch
            {
                "networkidle" => LoadState.NetworkIdle,
                "domcontentloaded" => LoadState.DOMContentLoaded,
                "load" => LoadState.Load,
                _ => LoadState.NetworkIdle
            };

            await WithCancellationAsync(
                _page.WaitForLoadStateAsync(loadState,
                    new PageWaitForLoadStateOptions { Timeout = timeout }),
                token);

            return $"[SmartWaitForLoadState] [等待页面状态成功]: {state ?? "networkidle"}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"[SmartWaitForLoadState] [等待页面状态失败]: {ex.Message}";
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // 步骤就绪门（★ 2026-10-30，用户实测："网络卡的时候步骤太快，页面还没渲染"）
    //
    // 为什么不是把固定 sleep 调大：
    //   现有实现里散落着 Task.Delay(300/500/600/800/1500)，那是**按快网猜出来的数字**。
    //   网络一慢、后端响应慢、iframe 内页面重新渲染，固定延迟必然不够；
    //   而为了慢网把延迟调大，快网时又白白浪费（且永远猜不准）。
    //   正确做法是**问页面**："你还在动吗？"——用一个短窗口的 DOM 静默判定，
    //   快网几乎零开销，慢网自动多等。
    //
    // 判定：MutationObserver 观察 document 的 childList/attributes/characterData，
    //   连续 quietMs 毫秒无变更 ⇒ 渲染稳定，立即返回；
    //   超过 maxWaitMs 仍未静下来（SPA 轮询/动画/雪崩渲染）⇒ 也放行，不拖死整轮。
    //   document.readyState === 'loading' 期间一律视作"仍在动"。
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// 就绪门静默窗口（毫秒）：连续这么久无 DOM 变更即认为渲染稳定。
    /// 300 是"快网几乎无感 / 慢网能兜住请求往返"的折中值：
    /// 太小会在「请求已发出、响应还没回、DOM 暂时不动」时误判为稳定。
    /// </summary>
    public static int StepReadyQuietMs { get; set; } = 300;

    /// <summary>就绪门上限（毫秒）：超时也放行。设 0 表示关闭就绪门。</summary>
    public static int StepReadyMaxWaitMs { get; set; } = 8000;

    /// <summary>
    /// 等当前上下文（iframe 或主框架）渲染稳定。返回实际等待毫秒数。
    /// 调用方据此决定日志：正常快网返回值很小（≈quietMs），不必刷屏。
    /// </summary>
    public async Task<int> AwaitPageReadyAsync(
        int quietMs = 0, int maxWaitMs = 0, CancellationToken token = default)
    {
        if (quietMs <= 0) quietMs = StepReadyQuietMs;
        if (maxWaitMs <= 0) maxWaitMs = StepReadyMaxWaitMs;
        if (quietMs <= 0 || maxWaitMs <= 0) return 0;      // 配 0 = 关闭

        var frame = _currentFrame;
        var page = _page;
        if (frame == null && page == null) return 0;

        const string js = """
            (args) => new Promise(resolve => {
              const quiet = args.quiet, maxWait = args.maxWait;
              const start = Date.now();
              let last = Date.now();
              let obs = null;
              try {
                obs = new MutationObserver(() => { last = Date.now(); });
                obs.observe(document.documentElement || document, {
                  childList: true, subtree: true, attributes: true, characterData: true
                });
              } catch (e) { }
              const finish = () => {
                try { if (obs) obs.disconnect(); } catch (e) { }
                resolve(Date.now() - start);
              };
              const tick = () => {
                const now = Date.now();
                if (document.readyState === 'loading') last = now;   // 文档还在加载 ⇒ 仍算"在动"
                if (now - start >= maxWait) return finish();
                if (now - last >= quiet) return finish();
                setTimeout(tick, 40);
              };
              tick();
            })
            """;

        try
        {
            var arg = new { quiet = quietMs, maxWait = maxWaitMs };
            double waited = frame != null
                ? await WithCancellationAsync(frame.EvaluateAsync<double>(js, arg), token)
                : await WithCancellationAsync(page!.EvaluateAsync<double>(js, arg), token);
            return (int)waited;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // execution context destroyed（正在导航）/ 跨域受限 / iframe 已重建
            // —— 都是"页面正在变化"的正常信号，不是失败。
            // 退回一个保守短等待，剩下的交给 Playwright 的元素自动等待。
            try { await Task.Delay(Math.Min(quietMs, 300), token); } catch { }
            return quietMs;
        }
    }

    [Description("等待超时")]
    public async Task<string> SmartWaitForTimeout(
        [Description("等待的毫秒数，如 200、500、1000")] string timeoutStr,
        CancellationToken token = default)
    {
        try
        {
            int ms = int.TryParse(timeoutStr, out int t) ? t : 1000;
            // ★ 2026-11-09 封顶 30s：原实现直接 Task.Delay(传入值)，AI 传 999999 就是死等 16 分钟，
            //   期间只在用户点停止时才醒。等待本身几乎从不该超过 30s，超了就该换 WaitForModal/
            //   WaitForResponse/SmartWaitForSelector 这类有条件的等待。
            int capped = Math.Clamp(ms, 0, 30000);
            await Task.Delay(capped, token);
            return capped == ms
                ? $"[SmartWaitForTimeout] [等待成功] {capped} 毫秒"
                : $"[SmartWaitForTimeout] [等待成功] 请求 {ms} 毫秒，已封顶为 {capped} 毫秒（上限 30s；要等更久请改用有条件的等待工具）";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"[SmartWaitForTimeout] [等待失败]: {ex.Message}";
        }
    }


    [Description("等待弹窗")]
    public async Task<string> WaitForModal(
        [Description("弹窗标题文字，留空则等待任意弹窗出现")] string titleText = "",
        [Description("等待超时毫秒数，默认 10000")] int timeoutMs = 10000,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            // ★ 兼容两种弹窗形态（2026-10-15 e2e 实测）：
            //   a) 标准 ElementUI：.el-dialog__wrapper（可见时 display:flex，关闭时 display:none）
            //   b) 本项目旧形态：.ly-global-modal.visible .el-dialog
            // 轮询等待任一可见弹窗；带标题时校验 .el-dialog__title 文本。
            var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
            string? seenTitle = null;
            while (DateTime.UtcNow < deadline)
            {
                token.ThrowIfCancellationRequested();
                seenTitle = await WithCancellationAsync(ContextEvaluateAsync(@"() => {
                    const wraps = [
                        ...document.querySelectorAll('.el-dialog__wrapper'),
                        ...document.querySelectorAll('.ly-global-modal.visible'),
                        ...document.querySelectorAll('.el-message-box__wrapper')
                    ];
                    for (const w of wraps) {
                        const s = getComputedStyle(w);
                        const r = w.getBoundingClientRect();
                        if (s.display === 'none' || s.visibility === 'hidden' || r.width === 0 || r.height === 0) continue;
                        const t = w.querySelector('.el-dialog__title, .el-message-box__title, [class*=title]');
                        return t ? (t.textContent || '').trim() : '';
                    }
                    return null;
                }"), token);

                if (seenTitle != null &&
                    (string.IsNullOrEmpty(titleText) ||
                     seenTitle.Contains(titleText, StringComparison.Ordinal)))
                {
                    return $"[WaitForModal] [等待弹窗显示成功]" +
                           (string.IsNullOrEmpty(seenTitle) ? "" : $": {seenTitle}");
                }

                await Task.Delay(300, token);
            }

            return $"[WaitForModal] [等待弹窗显示失败]: {timeoutMs}ms 内未看到可见弹窗" +
                   (string.IsNullOrEmpty(titleText) ? "" : $"（标题包含「{titleText}」）");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[WaitForModal] [等待弹窗显示失败]: {ex.Message}"; }
    }


    [Description("获取元素文本")]
    public async Task<string> SmartGetText(
        [Description("CSS 选择器，留空或传 body 获取全页文本")] string selector,
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            // ★ 2026-12-06：没有活页时先向 PageProvider 要一次（聊天链没人推页）
            var (_, pageError) = await EnsurePageAsync(token);
            if (pageError is not null) return $"[SmartGetText] [获取失败]: {pageError}";

            if (_currentFrame != null)
            {
                if (string.IsNullOrEmpty(selector) || selector == "body")
                    return GuardFullPage(await ReadTextWithFallbackAsync(
                        _currentFrame.Locator("body"), "body", token));

                var scoped = await ApplyActionScopeAsync(selector, row, index, scope, token);
                if (scoped.StartsWith("[作用域错误]")) return scoped;

                await WithCancellationAsync(
                    _currentFrame.WaitForSelectorAsync(selector,
                        new() { Timeout = 5000 }),
                    token);
                return await ReadTextWithFallbackAsync(
                    _currentFrame.Locator(scoped), scoped, token);
            }

            if (string.IsNullOrEmpty(selector) || selector == "body")
                return GuardFullPage(await ReadTextWithFallbackAsync(
                    _page.Locator("body"), "body", token));

            var scopedMain = await ApplyActionScopeAsync(selector, row, index, scope, token);
            if (scopedMain.StartsWith("[作用域错误]")) return scopedMain;
            var locator = ParseSelector(scopedMain);
            return await ReadTextWithFallbackAsync(locator, scopedMain, token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SmartGetText] [获取文本失败]: {ex.Message}"; }
    }

    /// <summary>
    /// ★ 2026-11-14（借鉴 Agent-Reach 的 <c>_readable()</c>）：全页文本若明显是登录墙/验证页，
    /// 明确标注出来。
    ///
    /// <para><b>为什么</b>：旧实现把「请登录」「Just a moment...」「Access denied」原样返回，
    /// 模型会把它们当成页面内容继续分析（"这个页面没有测试按钮"），用户拿到的结论是错的。
    /// 这类页面文本通常极短，所以只在**短文本 + 命中关键词**时才标注。</para>
    ///
    /// <para><b>边界</b>：只标注、不改写正文；只对全页读取生效（指定选择器说明模型知道自己在读哪里），
    /// 阈值取 200 字符是保守选择——宁可漏判（多给原文），不可误判（把正常短页面说成登录墙）。</para>
    /// </summary>
    private static string GuardFullPage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text ?? "";
        if (text.Length >= 200) return text;

        var lower = text.ToLowerInvariant();
        var hit = new[]
        {
            "请登录", "请先登录", "登录后", "登入", "sign in", "log in", "login",
            "验证码", "安全验证", "just a moment", "access denied", "enable javascript",
            "403 forbidden", "unauthorized",
        }.Any(k => lower.Contains(k));

        if (!hit) return text;

        return "[注意] 当前页面疑似登录墙/验证页（文本仅 " + text.Length + " 字符且命中「登录/验证」关键词）。\n"
               + "以下为页面原文，不代表业务内容：需要登录请让用户本人完成，不要据此判断功能是否正常，\n"
               + "也不要把这段文字当作页面正文写进结论或报告。\n"
               + "---\n"
               + text;
    }


    [Description("断言文本内容")]
    public async Task<string> AssertTextAsync(
        [Description("CSS 选择器，指定要断言的目标元素")] string selector,
        [Description("期望包含的文本内容（不区分大小写）")] string expectedText,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            // ★★ 2026-12-09：**等到内容出现再判失败**，不要读一次就下结论。
            //   实测（192.168.18.136）：备份还原 / 访问控制的表体是**异步渲染**的，
            //   点击后 8 秒内 body 还是空的（截图能看到菜单已选中、内容区空白），
            //   于是断言记成"期望包含 '备份'，实际为 ''"——看着像页面缺功能。
            //   Playwright 的自动等待只作用于动作，不作用于 InnerText，所以这里自己轮询。
            //   每轮重新 ParseSelector：期间可能发生帧切换，旧 locator 会失效。
            string actualText = "";
            var deadline = DateTime.UtcNow.AddSeconds(AssertWaitSeconds);
            while (true)
            {
                try
                {
                    actualText = await WithCancellationAsync(
                        ParseSelector(selector).InnerTextAsync(), token);
                }
                catch (OperationCanceledException) { throw; }
                catch { actualText = ""; }

                if (actualText.Contains(expectedText, StringComparison.OrdinalIgnoreCase))
                    return $"[AssertTextAsync] [断言成功]: 文本包含 '{expectedText}'";

                if (DateTime.UtcNow >= deadline) break;
                await Task.Delay(300, token);
            }

            // ★★ 2026-12-09（跑 192.168.18.136 实测）：「内容明明在，断言却读不到」。
            //   实测两条：DM-08 访问控制（安全规则表在，读到的却是上半页）、
            //   DM-06 备份还原（正文为空）。共同点是**内容在下一层帧里** ——
            //   壳是 iframe 套 iframe，切到外层后 body 只有外壳那点字。
            //   这里在判失败前向**子帧**再找一层：只在文本确实存在于子帧时才判成功，
            //   不会把"页面真的没有"洗成通过（找不到仍然如实报失败）。
            if (expectedText.Length > 0)
            {
                // ★ 不能只找子帧：实测这两页的业务内容与"上半页"是**兄弟帧**关系
                //   （同一个壳下挂了多个 iframe），只查 ChildFrames 会漏。这里查全页所有帧。
                var childFrames = _page.Frames.Where(f => !ReferenceEquals(f, _currentFrame)).ToList();
                foreach (var child in childFrames)
                {
                    try
                    {
                        var childText = await WithCancellationAsync(
                            child.Locator("body").InnerTextAsync(), token);
                        if (childText != null &&
                            childText.Contains(expectedText, StringComparison.OrdinalIgnoreCase))
                        {
                            var from = _currentFrame?.Url ?? "主框架";
                            _currentFrame = child;
                            return $"[AssertTextAsync] [断言成功]: 文本包含 '{expectedText}'"
                                 + $"（在子帧里找到：{from} → {child.Url}）";
                        }
                    }
                    catch { /* 子帧可能已 detach / 跨域，跳过 */ }
                }
            }

            if (_config.ScreenshotOnFailure)
                await SmartScreenshot($"assert-fail-{DateTime.Now:yyMMddHHmm}.png", token);

            return $"[AssertTextAsync] [断言失败]: " +
                   $"期望包含 '{expectedText}', 实际为 '{actualText}'";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"[AssertTextAsync] [断言失败]: {ex.Message}";
        }
    }


    [Description("断言元素状态或文本")]
    public async Task<string> SmartAssert(
        [Description("CSS 选择器，指定要断言的目标元素")] string selector,
        [Description("断言类型：text（默认，断言文本内容）/ visible（断言可见性）/ value（断言输入框 value）")] string type,
        [Description("期望值：文本内容，或可见性时传 true / false")] string expected,
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        string contextName = _currentFrame != null ? "[IFrame]" : "[主页面]";
        try
        {
            token.ThrowIfCancellationRequested();

            var scoped = await ApplyActionScopeAsync(selector, row, index, scope, token);
            if (scoped.StartsWith("[作用域错误]")) return scoped;

            ILocator locator = ParseSelector(scoped);

            string assertType = type?.ToLower() ?? "text";

            // ★ 2026-10-29 断言能力扩展：原来只有 visible / value / text(包含) 三种，
            //   表达力太弱（无法断言"不等于/行数/数值大小/正则"），导致用例只能写
            //   "页面含某关键字"这种弱断言。新增：
            //   not_contains（不包含）、equals（完全相等）、count（元素个数）、
            //   number（数值比较，期望写作 >90 / >=90 / <1 / ==5）、
            //   regex（正则匹配）、exists / not_exists（存在性）、not_visible（不可见）。
            if (assertType == "not_contains")
            {
                string actualText = await ReadTextWithFallbackAsync(locator, scoped, token);
                bool hit = actualText.Contains(expected ?? "", StringComparison.OrdinalIgnoreCase);
                return hit
                    ? $"{contextName} [断言失败]: 期望不包含 '{expected}'，实际包含"
                    : $"{contextName} [断言成功]: 文本不包含 '{expected}'";
            }
            else if (assertType == "equals")
            {
                string actualText = (await ReadTextWithFallbackAsync(locator, scoped, token)).Trim();
                string exp = (expected ?? "").Trim();
                return string.Equals(actualText, exp, StringComparison.OrdinalIgnoreCase)
                    ? $"{contextName} [断言成功]: 文本等于 '{exp}'"
                    : $"{contextName} [断言失败]: 期望等于 '{exp}'，实际为 '{actualText}'";
            }
            else if (assertType == "count")
            {
                // ★ 必须用**未取 .First** 的定位器：ParseSelector 返回的是 ParseSelectorCore(x).First，
                //   CountAsync() 恒 ≤ 1 → 断言"表头 7 列"永远报"实际 1"（2026-10-29 实测：
                //   `.el-table__header th`、`tbody tr:first-child td` 一律回 1）。
                int cnt = await WithCancellationAsync(ParseSelectorCore(scoped).CountAsync(), token);
                int expCnt = int.TryParse(expected, out var ec) ? ec : -1;
                if (expCnt < 0)
                    return $"{contextName} [断言失败]: count 断言的期望值不是整数（'{expected}'）";
                return cnt == expCnt
                    ? $"{contextName} [断言成功]: 元素个数 {cnt}（符合期望 {expCnt}）"
                    : $"{contextName} [断言失败]: 元素个数实际 {cnt}，期望 {expCnt}";
            }
            else if (assertType == "number")
            {
                string raw = await WithCancellationAsync(
                    locator.InnerTextAsync(new() { Timeout = 5000 }), token);
                // 取第一个可解析为数字的片段
                var numText = System.Text.RegularExpressions.Regex.Match(raw ?? "", @"-?\d+(\.\d+)?").Value;
                if (!double.TryParse(numText, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var num))
                    return $"{contextName} [断言失败]: 期望做数值比较，但实际文本不是数字（'{raw}'）";
                if (!TryCompareNumber(num, expected ?? "", out var cmp))
                    return $"{contextName} [断言失败]: number 断言的期望写法不合法（'{expected}'，应形如 >90 / >=90 / <1 / ==5）";
                return cmp
                    ? $"{contextName} [断言成功]: 数值 {num} 满足 '{expected}'"
                    : $"{contextName} [断言失败]: 数值 {num} 不满足 '{expected}'";
            }
            else if (assertType == "regex")
            {
                // ★ 2026-11-18：必须走**同一个**文本读取口径。
                //   原来这里直取 locator.InnerTextAsync ⇒ 绕过了"预热重取 / 页面内直算 /
                //   SVG text 补全"三层兜底，于是同一条用例里 text 断言能过、regex 断言
                //   过不了（实测 DM-01：`下位机` 通过、`CPU使用率(%)…上位机` 失败）。
                string actualText = await ReadTextWithFallbackAsync(locator, scoped, token);
                bool hit = false;
                try
                {
                    hit = System.Text.RegularExpressions.Regex.IsMatch(actualText ?? "", expected ?? "");
                }
                catch (Exception ex)
                {
                    return $"{contextName} [断言失败]: 正则不合法（{ex.Message}）";
                }
                return hit
                    ? $"{contextName} [断言成功]: 文本匹配正则 '{expected}'"
                    : $"{contextName} [断言失败]: 文本不匹配正则 '{expected}'";
            }
            else if (assertType == "exists" || assertType == "not_exists")
            {
                int cnt = await WithCancellationAsync(locator.CountAsync(), token);
                bool wantExist = assertType == "exists";
                bool exist = cnt > 0;
                return exist == wantExist
                    ? $"{contextName} [断言成功]: 元素{(wantExist ? "存在" : "不存在")}（匹配 {scoped}，命中 {cnt}）"
                    : $"{contextName} [断言失败]: 期望元素{(wantExist ? "存在" : "不存在")}，实际命中 {cnt}（匹配 {scoped}）";
            }
            else if (assertType == "not_visible")
            {
                bool isVisible = await WithCancellationAsync(locator.IsVisibleAsync(), token);

                // ★ 2026-11-18：**假绿比假失败危险**。"不可见"的结论必须复核一次：
                //   结构优先引擎在几何未算时把一切都判成不可见，于是"期望不可见"永远成立。
                if (!isVisible)
                {
                    await WarmLayoutAsync(token);
                    isVisible = await WithCancellationAsync(locator.IsVisibleAsync(), token);
                }

                return !isVisible
                    ? $"{contextName} [断言成功]: 元素确实不可见"
                    : $"{contextName} [断言失败]: 期望不可见，实际可见";
            }
            else if (assertType == "visible")
            {
                bool expectedVisible = expected?.ToLower() != "false";
                try
                {
                    await WithCancellationAsync(
                        locator.WaitForAsync(new()
                        {
                            State = WaitForSelectorState.Visible,
                            Timeout = 3000
                        }),
                        token);
                }
                catch (OperationCanceledException) { throw; }
                catch { }

                bool isVisible = await WithCancellationAsync(
                    locator.IsVisibleAsync(), token);

                // ★ 2026-11-18：判成"不可见"时先触发一次布局重建再判。
                //   结构优先引擎（moli 等）的几何是按需算的：切页签后新渲染的元素
                //   getBoundingClientRect 全 0，Playwright 据此判"不可见"——断言会假失败
                //   （实测：同一批用例 14 通过 / 13 失败，失败原因全是"可见性实际为 False"）。
                //   只在失败分支调用 ⇒ 正常路径零开销；对 WebView2 只是一张不保存的截图。
                if (!isVisible && expectedVisible)
                {
                    await WarmLayoutAsync(token);
                    isVisible = await WithCancellationAsync(
                        locator.IsVisibleAsync(), token);
                }

                return isVisible == expectedVisible
                    ? $"{contextName} [断言成功]: 元素 {scoped} 可见性符合预期({isVisible})"
                    : $"{contextName} [断言失败]: 元素 {scoped} 可见性实际为 {isVisible}，期望为 {expectedVisible}";
            }
            else if (assertType == "value")
            {
                string actualValue = await WithCancellationAsync(
                    locator.InputValueAsync(new() { Timeout = 5000 }), token);

                return actualValue.Contains(expected ?? "", StringComparison.OrdinalIgnoreCase)
                    ? $"{contextName} [断言成功]: 输入框值包含 '{expected}'"
                    : $"{contextName} [断言失败]: 期望值包含 '{expected}', 实际为 '{actualValue}'";
            }
            else
            {
                string actualText = await ReadTextWithFallbackAsync(locator, scoped, token);

                return actualText.Contains(expected, StringComparison.OrdinalIgnoreCase)
                    ? $"{contextName} [断言成功]: 文本包含 '{expected}'"
                    : $"{contextName} [断言失败]: 期望包含 '{expected}', 实际为 '{actualText}'";
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"{contextName} [断言失败]: {ex.Message}"; }
    }

    /// <summary>数值比较：期望形如 &gt;90 / &gt;=90 / &lt;1 / ==5 / 90（等于）。</summary>
    public static bool TryCompareNumber(double actual, string expected, out bool result)
    {
        result = false;
        var e = (expected ?? "").Trim();
        if (e.Length == 0) return false;

        string op = "==";
        if (e.StartsWith(">=") || e.StartsWith("<=") || e.StartsWith("==") || e.StartsWith("!=")
            || e.StartsWith(">") || e.StartsWith("<"))
        {
            op = e[..2];
            if (op is ">=" or "<=" or "==" or "!=") { }
            else { op = e[..1]; }
            e = e[op.Length..].Trim();
        }

        if (!double.TryParse(e, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var target))
            return false;

        result = op switch
        {
            ">" => actual > target,
            ">=" => actual >= target,
            "<" => actual < target,
            "<=" => actual <= target,
            "!=" => Math.Abs(actual - target) > 1e-9,
            _ => Math.Abs(actual - target) <= 1e-9,
        };
        return true;
    }

    [Description("下拉选项")]
    public async Task<string> SmartSelectOption(
        [Description("select 元素的 CSS 选择器")] string selector,
        [Description("选项的 value 属性值；仅原生 select 生效")] string value,
        [Description("选项的显示文本。★非原生下拉（el-select 等）只认这个，请优先填它")] string label,
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            var scoped = await ApplyActionScopeAsync(selector, row, index, scope, token);
            if (scoped.StartsWith("[作用域错误]")) return scoped;
            var locator = ParseSelector(scoped);
            await locator.HighlightAsync();
            token.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(value) && string.IsNullOrEmpty(label))
                return "[SmartSelectOption] [选择选项失败]: 未提供 value 或 label 参数";

            // ★ 2026-11-09：原生 <select> 与非原生下拉（el-select / cascader / autocomplete）是
            //   两条完全不同的路径。旧实现对后者直接 SelectOptionAsync ⇒
            //   "Element is not a <select> element" 超时失败；而 SUT 里绝大多数下拉是
            //   el-select（div + 只读 input + body 级 popper）⇒ 全站下拉都选不了。
            bool isNativeSelect;
            try
            {
                isNativeSelect = await WithCancellationAsync(
                    locator.EvaluateAsync<bool>("el => el.tagName === 'SELECT'"), token);
            }
            catch { isNativeSelect = false; }

            if (isNativeSelect)
            {
                if (!string.IsNullOrEmpty(value))
                {
                    await WithCancellationAsync(
                        locator.SelectOptionAsync(new SelectOptionValue { Value = value }), token);
                    return $"[SmartSelectOption] [选择选项成功]: value='{value}'（原生 select）";
                }
                await WithCancellationAsync(
                    locator.SelectOptionAsync(new SelectOptionValue { Label = label }), token);
                return $"[SmartSelectOption] [选择选项成功]: label='{label}'（原生 select）";
            }

            return await PickDropdownOptionAsync(locator, value, label, token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SmartSelectOption] [选择选项失败]: {ex.Message}"; }
    }


    /// <summary>
    /// 非原生下拉（el-select / el-cascader / el-autocomplete / el-dropdown）选择：
    /// 点开触发元素 → 在可见 popper 里按文本点选项 → 校验下拉已收起。
    /// 搜索范围包含 body 级 popper（Element 默认 append-to-body），因此不受 dialog 作用域限制。
    /// 失败时把「当前实际有哪些选项」回给 AI —— 否则它只会拿同一个错文案重试到轮次耗尽。
    /// </summary>
    private async Task<string> PickDropdownOptionAsync(
        ILocator trigger, string value, string label, CancellationToken token)
    {
        string want = (string.IsNullOrEmpty(label) ? value : label).Trim();

        var probe = await ProbeDropdownOptionAsync(want, token);
        if (probe == null)
            return "[SmartSelectOption] [选择选项失败]: 下拉探测脚本执行失败（页面可能已跳转/关闭）";

        // 没有任何可选项 ⇒ 还没展开，点开再探一次
        if (probe["err"]?.Value<string>() == "no-option")
        {
            try
            {
                await WithCancellationAsync(trigger.ClickAsync(new() { Timeout = 8000 }), token);
            }
            catch (Exception ex)
            {
                return $"[SmartSelectOption] [选择选项失败]: 下拉打不开（{ex.Message}）。" +
                       "目标可能不是下拉控件，或已被遮挡（可先 scroll_into_view，或用 SnapshotInteractive + ClickByIndex）。";
            }
            await Task.Delay(350, token);
            probe = await ProbeDropdownOptionAsync(want, token);
        }

        string err = probe?["err"]?.Value<string>() ?? "";
        if (err == "no-option")
            return "[SmartSelectOption] [选择选项失败]: 点开后仍找不到下拉面板。" +
                   "若控件在弹窗内，先用 SnapshotInteractive 确认它是否真的展开了。";

        if (err == "no-match")
        {
            string list = "";
            if (probe?["seen"] is JArray seen)
            {
                var names = new List<string>();
                foreach (var s in seen)
                {
                    var v = s.Value<string>();
                    if (!string.IsNullOrEmpty(v)) names.Add(v);
                }
                list = string.Join("、", names);
            }
            return $"[SmartSelectOption] [选择选项失败]: 面板里没有「{want}」。" +
                   $"现有选项：{(list.Length == 0 ? "(空)" : list)}。请按上述文案重试，不要猜。";
        }

        // 命中：点标记（若 popper 挂在顶层 body 而当前在 iframe，退回主页面定位）
        try
        {
            var pick = ContextLocator("[data-ts-pick='1']");
            if (_currentFrame != null && await SafeCountAsync(pick, token) == 0)
                pick = _page.Locator("[data-ts-pick='1']");

            await WithCancellationAsync(pick.ClickAsync(new() { Timeout = 8000 }), token);
        }
        catch (Exception ex)
        {
            return $"[SmartSelectOption] [选择选项失败]: 已定位到「{want}」但点击被拒（{ex.Message}）";
        }

        await Task.Delay(300, token);

        // 校验：下拉应已收起。仍展开 ⇒ 多半没选中（虚拟列表/被遮挡），不能报成功（假绿）
        bool stillOpen = false;
        try
        {
            string raw = await WithCancellationAsync(
                ContextEvaluateAsync("""
                () => {
                    const POPS = '.el-select-dropdown,.el-cascader__dropdown,.el-autocomplete-suggestion,'
                               + '.el-dropdown-menu,[role=listbox],.el-popper';
                    const vis = (el) => {
                        const r = el.getBoundingClientRect();
                        const s = getComputedStyle(el);
                        return r.width > 1 && r.height > 1 && s.display !== 'none' && s.visibility !== 'hidden';
                    };
                    return Array.from(document.querySelectorAll(POPS)).some(vis) ? '1' : '0';
                }
                """), token);
            stillOpen = raw == "1";
        }
        catch { /* 校验失败不影响主结论 */ }

        LogService.Instance.AddLog("PlaywrightTools",
            $"下拉选择: 「{want}」{(stillOpen ? "（点后仍展开，可能未生效）" : "")}", "info");

        return stillOpen
            ? $"[SmartSelectOption] [疑似未生效]: 已点「{want}」，但下拉面板仍展开。" +
              "可用 SnapshotInteractive 看当前状态，或改用 SmartClick 直接点选项文本。"
            : $"[SmartSelectOption] [选择选项成功]: 「{want}」（非原生下拉，已点中选项）";
    }

    /// <summary>
    /// 在可见 popper（无 popper 时全页兜底）里按文本给选项打标记。
    /// 返回 {ok,t} / {err:"no-option"} / {err:"no-match",seen:[...]}。
    /// 用"打标记 + 定位器点击"而不是回传坐标：跨 popper / 跨 iframe 都稳。
    /// </summary>
    private async Task<JObject?> ProbeDropdownOptionAsync(string want, CancellationToken token)
    {
        try
        {
            var raw = await WithCancellationAsync(
                ContextEvaluateAsync("""
                (a) => {
                    const want = (a.want || '').trim();
                    const OPT = 'li.el-select-dropdown__item,.el-select-dropdown__item,.el-cascader-node,'
                              + '.el-autocomplete-suggestion li,.el-dropdown-menu__item,[role=option]';
                    const POPS = '.el-select-dropdown,.el-cascader__dropdown,.el-autocomplete-suggestion,'
                               + '.el-dropdown-menu,[role=listbox],.el-popper';
                    const vis = (el) => {
                        const r = el.getBoundingClientRect();
                        const s = getComputedStyle(el);
                        return r.width > 1 && r.height > 1 && s.display !== 'none' && s.visibility !== 'hidden';
                    };
                    // 清掉上一轮标记，避免点到幽灵元素
                    document.querySelectorAll('[data-ts-pick]').forEach(e => e.removeAttribute('data-ts-pick'));

                    const pops = Array.from(document.querySelectorAll(POPS)).filter(vis);
                    const roots = pops.length ? pops : [document.body];
                    const pool = [];
                    for (const r of roots) {
                        for (const o of r.querySelectorAll(OPT)) {
                            if (vis(o) && !pool.includes(o)) pool.push(o);
                        }
                    }
                    if (!pool.length) return JSON.stringify({ err: 'no-option' });

                    const text = (o) => (o.innerText || o.textContent || '').replace(/\s+/g, ' ').trim();
                    // 精确优先，其次包含：「北京」不能被「北京市朝阳区」抢走
                    const hit = pool.find(o => text(o) === want) || pool.find(o => text(o).includes(want));
                    if (!hit) return JSON.stringify({ err: 'no-match', seen: pool.slice(0, 12).map(text) });

                    hit.setAttribute('data-ts-pick', '1');
                    return JSON.stringify({ ok: true, t: text(hit) });
                }
                """, new { want }),
                token);

            return string.IsNullOrEmpty(raw) ? null : JsonConvert.DeserializeObject<JObject>(raw);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    [Description("滚动元素到可视区域")]
    public async Task<string> SmartScrollIntoView(
        [Description("CSS 选择器，指定要滚动到可视区域的目标元素")] string selector,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            var locator = ParseSelector(selector);
            await WithCancellationAsync(
                locator.ScrollIntoViewIfNeededAsync(
                    new LocatorScrollIntoViewIfNeededOptions { Timeout = 5000 }),
                token);
            return $"[SmartScrollIntoView] [滚动成功]: {selector}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SmartScrollIntoView] [滚动失败]: {ex.Message}"; }
    }


    [Description("页面截图")]
    public async Task<string> SmartScreenshot(
        [Description("截图文件名，如 screenshot.png")] string filename,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            // ★ 2026-12-06：聊天链没人推页 ⇒ 先要一次
            var (shotPage, shotError) = await EnsurePageAsync(token);
            if (shotPage is null) return $"[SmartScreenshot] [截图失败]: {shotError}";

            // ★ 2026-12-02：根级截图改名 agent-screenshots —— 它是 **Agent 失败取证/流程截图**，
            //   而版本目录里的 Screenshots/ 是**用例执行截图**：同名不同义，最容易被当成重复目录删错。
            string screenshotPath = Core.Services.DataRoot.AgentScreenshots;
            if (!Directory.Exists(screenshotPath)) Directory.CreateDirectory(screenshotPath);

            var savePath = Path.Combine(screenshotPath, filename);

            await WithCancellationAsync(
                shotPage.ScreenshotAsync(new PageScreenshotOptions
                {
                    Path = savePath,
                    FullPage = false
                }),
                token);

            return $"[SmartScreenshot] [截图成功]: {savePath}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SmartScreenshot] [截图失败]: {ex.Message}"; }
    }


    [Description("上传文件")]

    public async Task<string> SmartSetInputFiles(
        [Description("input[type=file] 的 CSS 选择器")] string selector,
        [Description("本地文件的绝对路径")] string filePath,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            if (!File.Exists(filePath))
                return $"[SmartSetInputFiles] [文件不存在]: {filePath}";

            var locator = ParseSelector(selector);
            await WithCancellationAsync(
                locator.SetInputFilesAsync(filePath), token);

            return $"[SmartSetInputFiles] [上传文件成功]: {filePath}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"[SmartSetInputFiles] [文件上传失败]: {ex.Message}";
        }
    }


    [Description("执行 JavaScript 表达式")]

    public async Task<string> SmartEvaluate(
        [Description("在浏览器中执行的 JS 表达式，如 window.location.href")] string expression,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            // ★ 2026-12-06：聊天链没人推页 ⇒ 先要一次
            var (evalPage, evalError) = await EnsurePageAsync(token);
            if (evalPage is null) return $"[SmartEvaluate] [执行失败]: {evalError}";

            string result = _currentFrame != null
                ? await WithCancellationAsync(
                    _currentFrame.EvaluateAsync<string>(expression), token) ?? ""
                : await WithCancellationAsync(
                    evalPage.EvaluateAsync<string>(expression), token) ?? "";

            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SmartEvaluate] [执行失败]: {ex.Message}"; }
    }

    [Description("切换到 iframe。selector 支持 CSS（iframe[name='x'] / #id）或 name=xxx / url=xxx 简写；index 是「可见 iframe」序号。不确定时先调用 list_frames。★ 幂等：已在目标 iframe 时返回「无需重复切换」，不必每步都切。")]
    public async Task<string> SwitchToIframe(
        [Description("iframe 定位：CSS 选择器，或 name=名称 / url=地址片段；留空则按 index 选择")] string selector = "",
        [Description("可见 iframe 索引，从 0 开始，默认 0")] int index = 0,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            // ── 1. url= 简写：按 URL 片段匹配（SPA hash 路由最稳） ──
            if (!string.IsNullOrEmpty(selector) && selector.StartsWith("url="))
            {
                string urlPart = selector["url=".Length..].Trim();
                var byUrl = _page.Frames.FirstOrDefault(f =>
                    f != _page.MainFrame &&
                    f.Url.Contains(urlPart, StringComparison.OrdinalIgnoreCase));
                if (byUrl != null)
                    return ApplyFrame(byUrl, $"url 包含 [{urlPart}]", $"url={urlPart}");
            }

            // ── 2. name= 简写归一化成 CSS ──
            string css = (selector ?? "").Trim();
            if (css.StartsWith("name="))
                css = $"iframe[name='{css["name=".Length..].Trim()}']";

            // ── 3. CSS 匹配（带死选择器兜底：录制到的动态 id 在回放时早已失效） ──
            if (!string.IsNullOrEmpty(css))
            {
                var (frame, usedCss, note) = await ResolveFrameByCssWithFallbackAsync(css, token);

                // ★ iframe 是**异步创建**的：菜单跳转之后内容区要过一会儿才挂上 iframe。
                //   旧实现查不到就立刻判失败 → 后续断言全跑在空壳页面上
                //   （实测：管控平台的所有业务页都是"可见 iframe 共 0 个"）。
                //   这里轮询等待，给前端渲染留出时间。
                if (frame == null)
                {
                    for (int i = 0; i < 10 && frame == null; i++)
                    {
                        await Task.Delay(500, token);
                        (frame, usedCss, note) = await ResolveFrameByCssWithFallbackAsync(css, token);
                    }
                }

                if (frame != null)
                    return ApplyFrame(frame, note ?? $"选择器 [{usedCss}]", usedCss);
                return $"[SwitchToIframe] [失败]: 未找到 [{css}] 对应的 iframe。" +
                       await GetVisibleFrameSummaryAsync(token);
            }

            // ── 4. index：只统计「顶层可见 iframe」，与页面实际所见一致 ──
            // ★ 内容区的 iframe 是**异步创建**的：菜单跳转后可能还没挂上。
            //   旧实现查不到就立刻判失败 → 断言全落在外层壳上（实测平台偶发）。
            //   这里与 CSS 分支一样轮询等待。
            List<string> visibleSelectors = new();
            for (int attempt = 0; attempt < 10; attempt++)
            {
                visibleSelectors = await GetVisibleTopIframeSelectorsAsync(token);
                if (visibleSelectors.Count > 0) break;

                // ★★★ 2026-12-09（moli 实测）：**"可见"这个判据在结构优先引擎上恒为假**。
                //   实测 192.168.18.136：业务 iframe 的 display/visibility 都正常，
                //   但第一次算布局之前 getBoundingClientRect 是 0×0 ⇒ 被
                //   `r.width > 50` 过滤掉 ⇒ 永远"可见 iframe 共 0 个" ⇒ 55 条全红。
                //   截图是唯一能稳定触发 layout 的公开操作（产品的 WarmLayoutAsync 就是干这个）。
                if (attempt % 2 == 1) await WarmLayoutAsync(token);

                await Task.Delay(500, token);
            }

            if (visibleSelectors.Count == 0)
            {
                // 兜底：连一次布局都算不出来（或壳把 iframe 藏在 0 尺寸容器里）时，
                // 按"DOM 里挂着的顶层 iframe"切 —— 断言走的是 DOM，不需要几何。
                visibleSelectors = await GetTopIframeSelectorsAsync(token);
            }

            if (index >= 0 && index < visibleSelectors.Count)
            {
                var frameEl = await WithCancellationAsync(
                    _page.QuerySelectorAsync(visibleSelectors[index]), token);
                if (frameEl != null)
                {
                    var frame = await WithCancellationAsync(
                        frameEl.ContentFrameAsync(), token);
                    if (frame != null)
                        return ApplyFrame(frame, $"第 {index} 个可见 iframe", visibleSelectors[index]);
                }
            }

            return $"[SwitchToIframe] [失败]: 可见 iframe 共 {visibleSelectors.Count} 个，" +
                   $"索引 {index} 无效。" + await GetVisibleFrameSummaryAsync(token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SwitchToIframe] [失败]: {ex.Message}"; }
    }

    /// <summary>
    /// CSS 解析 iframe，带逐级兜底（治「录制步骤走不通」）：
    ///   1) 精确 CSS；
    ///   2) 选择器带运行期动态编号（#sframe611 / name='radpFrame611'）→ 去号稳定态重试；
    ///   3) 仍不中且全页只有一个可见顶层 iframe → 切它（带警告说明）。
    /// 返回 (frame, 实际使用的选择器, 兜底说明)。
    /// </summary>
    private async Task<(IFrame? frame, string usedCss, string? note)>
        ResolveFrameByCssWithFallbackAsync(string css, CancellationToken token)
    {
        // ★ 2026-11-09：改用「当前上下文」查询，而不是 _page。
        //   旧实现三个分支全部 _page.QuerySelectorAsync ⇒ **嵌套 iframe 永远切不进去**：
        //   已在业务 iframe 内、要找它内部的子 iframe 时，_page 上根本没有这个元素，
        //   于是返回"未找到"，两级 iframe 的管控平台直接变成死路。
        var frameEl = await QueryFrameElementAsync(css, token);
        if (frameEl != null)
        {
            var frame = await WithCancellationAsync(frameEl.ContentFrameAsync(), token);
            if (frame != null) return (frame, css, null);
        }

        // 2) 动态编号 → 稳定态（与录制侧 NormalizeFrameSelector 同规则）
        var stable = StripDynamicFrameNo(css);
        if (stable != css)
        {
            var el2 = await QueryFrameElementAsync(stable, token);
            if (el2 != null)
            {
                var f2 = await WithCancellationAsync(el2.ContentFrameAsync(), token);
                if (f2 != null)
                    return (f2, stable, $"原选择器 [{css}] 未命中（iframe 已重建），已用稳定选择器 [{stable}]");
            }
        }

        // 3) 唯一可见顶层 iframe → 直接切（SUT 内容区场景）
        var visible = await GetVisibleTopIframeSelectorsAsync(token);
        if (visible.Count == 1)
        {
            var el3 = await QueryFrameElementAsync(visible[0], token);
            if (el3 != null)
            {
                var f3 = await WithCancellationAsync(el3.ContentFrameAsync(), token);
                if (f3 != null)
                    return (f3, visible[0], $"原选择器 [{css}] 未命中，已切换到唯一可见 iframe [{visible[0]}]");
            }
        }
        return (null, css, null);
    }

    /// <summary>
    /// 在当前上下文（iframe 内则在其文档里）查元素句柄。嵌套 iframe 只能这样切进去；
    /// 用 ElementHandle 是因为 IFrame 只能从 frame 元素的句柄拿到。
    /// </summary>
    private async Task<IElementHandle?> QueryFrameElementAsync(string css, CancellationToken token)
    {
        try
        {
            return await WithCancellationAsync(ContextLocator(css).First.ElementHandleAsync(), token);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    /// <summary>
    /// 两个 URL 是否指向同一个页面路径（忽略 query/ts 参数）。
    /// ★ 菜单里的 URL 往往是**相对路径**（如 "/index/audit"），不能直接 new Uri()，
    ///   否则会抛异常→ 判定恒为 false → "顶层路由页面"永远识别不出来。
    /// </summary>
    internal static bool IsSamePagePath(string? a, string? b)
    {
        string pa = PathOf(a);
        string pb = PathOf(b);
        if (pa.Length == 0 || pb.Length == 0) return false;
        return string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 取 URL 的"可比较路径"（相对路径原样返回；绝对路径取 Path + **Fragment**，忽略 query）。
    ///
    /// <para>★★ 2026-12-09（跑 192.168.18.136 实测）：**Fragment 必须算进去**。
    /// 这类 SPA 的路由全在 hash 里（`/scwg/#/generalize`），而 `Uri.PathAndQuery` 不含 hash ⇒
    /// 绝对 URL 被裁成 `/scwg`、菜单里的相对路径却是 `/scwg/#/generalize`，
    /// 两边**永远不可能相等**。现象是"当前 URL 明明已经是目标，却报 12 秒没切到"，
    /// 后面所有断言都落在旧页面上 —— 最容易被误读成"SUT 页面不对"。</para>
    /// </summary>
    private static string PathOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        try
        {
            if (url.StartsWith("/")) return url.Split('?')[0].TrimEnd('/');

            var uri = new Uri(url);

            // ★ hash 路由的 query 在 fragment **里面**（`#/generalize?ts=123`），
            //   只对 PathAndQuery 剥 '?' 是不够的 —— 那样两边仍差一个 ts。
            var fragment = uri.Fragment;
            var mark = fragment.IndexOf('?');
            if (mark >= 0) fragment = fragment[..mark];

            var path = uri.PathAndQuery.Split('?')[0] + fragment;
            return path.TrimEnd('/');
        }
        catch { return url.Split('?')[0].TrimEnd('/'); }
    }

    /// <summary>去掉帧选择器里的运行期动态编号（委托录制侧真源，两侧规则永远一致）</summary>
    internal static string StripDynamicFrameNo(string css)
        => Agent.Services.PlaywrightCodegenService.NormalizeFrameSelector(css) ?? "iframe";

    /// <summary>
    /// 应用帧切换（幂等）：同一帧直接返回"无需重复切换"；
    /// 帧对象被换但 URL（去 query）相同 → 刷新引用（SUT ts 重导航场景）。
    /// </summary>
    private string ApplyFrame(IFrame frame, string how, string? selector = null)
    {
        string newUrl;
        try { newUrl = frame.Url ?? ""; } catch { newUrl = ""; }

        if (_currentFrame != null && ReferenceEquals(_currentFrame, frame))
            return $"[SwitchToIframe] 已在 iframe 内（URL: {ShortUrl(newUrl)}），无需重复切换";

        if (_currentFrame != null && !string.IsNullOrEmpty(newUrl) &&
            ShortUrl(_currentFrameUrl ?? "") == ShortUrl(newUrl))
        {
            // 同一逻辑帧被重建（元素替换 / ts 重导航）：只刷新引用，不当一次新切换
            _currentFrame = frame;
            _currentFrameSelector = selector ?? _currentFrameSelector;
            _currentFrameUrl = newUrl;
            FrameSwitched?.Invoke(newUrl);
            return $"[SwitchToIframe] iframe 已刷新（URL 未变: {ShortUrl(newUrl)}），引用已更新";
        }

        _currentFrame = frame;
        _currentFrameSelector = selector;
        _currentFrameUrl = newUrl;
        FrameSwitched?.Invoke(newUrl);
        return $"[SwitchToIframe] 已切换（{how}），URL: {newUrl}";
    }

    // ────────────────────────────────────────────────────────────
    // 帧自愈：SUT 会周期性以新 ts 重导航 iframe（元素可能被整体重建），
    //   _currentFrame 会陈旧失效 → 动作必失败 → AI 只能盲目重切 → 死循环。
    //   这里在动作失败时自动按记录的选择器重解析帧并重试一次，AI 无需介入。
    // ────────────────────────────────────────────────────────────

    /// <summary>当前 frame 是否还活着（未被拆除、内容不在导航中）</summary>
    private async Task<bool> IsFrameAliveAsync(CancellationToken token)
    {
        if (_currentFrame == null) return false;
        try
        {
            if (!_page.Frames.Contains(_currentFrame)) return false;   // 元素被替换 → 已 detached
            var rs = await WithCancellationAsync(
                _currentFrame.EvaluateAsync<string>("() => document.readyState"), token);
            return rs is "complete" or "interactive";
        }
        catch { return false; }   // Execution context destroyed（重导航中）
    }

    /// <summary>
    /// 按进入帧时记录的选择器重新解析帧（解析不到则退唯一可见帧），
    /// 并等内容就绪。成功返回 true。
    /// </summary>
    private async Task<bool> TryHealCurrentFrameAsync(CancellationToken token)
    {
        try
        {
            // 帧还活着 → 不是帧问题（元素真缺失），不自愈，交给外层兜底链
            if (await IsFrameAliveAsync(token)) return false;

            IFrame? healed = null;
            if (!string.IsNullOrEmpty(_currentFrameSelector))
            {
                var (f, _, _) = await ResolveFrameByCssWithFallbackAsync(_currentFrameSelector, token);
                healed = f;
            }
            if (healed == null)
            {
                var visible = await GetVisibleTopIframeSelectorsAsync(token);
                if (visible.Count == 1)
                {
                    var el = await WithCancellationAsync(_page.QuerySelectorAsync(visible[0]), token);
                    healed = el == null ? null : await WithCancellationAsync(el.ContentFrameAsync(), token);
                }
            }
            if (healed == null) return false;

            _currentFrame = healed;
            _currentFrameUrl = healed.Url;
            FrameSwitched?.Invoke(healed.Url);
            LogService.Instance.AddLog("PlaywrightTools",
                $"[iframe自愈] 帧已失效，按 [{_currentFrameSelector ?? "唯一可见帧"}] 恢复，URL: {healed.Url}", "warning");

            // 等内容就绪（SUT ts 重导航窗口内 readyState 会反复 loading）
            var dl = DateNow() + 5000;
            while (DateNow() < dl)
            {
                try
                {
                    var rs = await WithCancellationAsync(
                        _currentFrame.EvaluateAsync<string>("() => document.readyState"), token);
                    if (rs is "complete" or "interactive") return true;
                }
                catch { /* 还在导航 */ }
                await Task.Delay(300, token);
            }
            return true;   // 5s 仍 loading 也放行重试（由动作自身超时兜底）
        }
        catch { return false; }
    }

    private static long DateNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>是否属于"帧瞬时失效"类错误（值得自愈重试，而非真失败）</summary>
    private static bool IsTransientFrameError(Exception ex)
    {
        var m = ex.Message ?? "";
        return m.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || m.Contains("not visible", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Timeout", StringComparison.OrdinalIgnoreCase)
            || m.Contains("detached", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Execution context", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Cannot find", StringComparison.OrdinalIgnoreCase)
            || m.Contains("was destroyed", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 帧内动作执行器：失败时若帧已陈旧，自动恢复并重试一次。
    /// action 内必须重新解析 locator（自愈后 _currentFrame 已变）。
    /// </summary>
    private async Task WithFrameHealAsync(Func<Task> action, CancellationToken token)
    {
        try { await action(); }
        catch (Exception ex) when (ex is not OperationCanceledException
                                && _currentFrame != null && IsTransientFrameError(ex))
        {
            if (!await TryHealCurrentFrameAsync(token)) throw;
            await action();   // 重试再炸 → 抛给上层既有兜底链（跨帧搜索/失败话术）
        }
    }

    /// <summary>
    /// 跨 frame 智能兜底：当前上下文找不到 selector 时，
    /// 在可见的顶层 iframe 中查找唯一包含该元素的 frame 并切换。
    /// 多个 frame 都命中（歧义）时不切换，返回 false。
    /// </summary>
    private async Task<bool> TryAutoSwitchFrameForSelectorAsync(
        string selector, CancellationToken token)
    {
        try
        {
            var visibleSelectors = await GetVisibleTopIframeSelectorsAsync(token);
            if (visibleSelectors.Count == 0) return false;

            IFrame? hit = null;
            int hitCount = 0;
            foreach (var css in visibleSelectors)
            {
                var frameEl = await _page.QuerySelectorAsync(css);
                var frame = frameEl == null ? null : await frameEl.ContentFrameAsync();
                if (frame == null) continue;

                long count;
                try { count = await frame.Locator(selector).CountAsync(); }
                catch { continue; }

                if (count > 0) { hit = frame; hitCount++; }
            }

            if (hitCount == 1 && hit != null)
            {
                ApplyFrame(hit, $"唯一包含 [{selector}] 的 iframe");
                LogService.Instance.AddLog("PlaywrightTools",
                    $"[iframe智能兜底] 已在唯一包含 [{selector}] 的 iframe 中定位，URL: {hit.Url}", "warning");
                return true;
            }
        }
        catch { /* 兜底失败不影响主流程 */ }
        return false;
    }

    /// <summary>
    /// 跨 frame 智能兜底（placeholder 版）。
    ///
    /// ★ 2026-10-29：这套 SUT 的业务页几乎都在 iframe 里，输入框「找不到」多数是 frame
    ///   没切对。而旧的输入链路（TypeByPlaceholder / TypeByLabel）**完全没有跨帧兜底**，
    ///   只能干等 Playwright 默认 30s 超时再报「未找到」——用户侧就是「步骤卡住然后失败」。
    ///   这里按 placeholder 文本在可见顶层 iframe 里找**唯一**命中者并切入；
    ///   多个命中（歧义）不切换，交回上层报错。
    /// </summary>
    private async Task<bool> TryAutoSwitchFrameForPlaceholderAsync(string placeholder, CancellationToken token)
    {
        try
        {
            var visibleSelectors = await GetVisibleTopIframeSelectorsAsync(token);
            if (visibleSelectors.Count == 0) return false;

            IFrame? hit = null;
            int hitCount = 0;
            foreach (var css in visibleSelectors)
            {
                var frameEl = await _page.QuerySelectorAsync(css);
                var frame = frameEl == null ? null : await frameEl.ContentFrameAsync();
                if (frame == null || ReferenceEquals(frame, _currentFrame)) continue;

                long count;
                try { count = await frame.GetByPlaceholder(placeholder).CountAsync(); }
                catch { continue; }

                if (count > 0) { hit = frame; hitCount++; }
            }

            if (hitCount == 1 && hit != null)
            {
                ApplyFrame(hit, $"唯一包含 placeholder['{placeholder}'] 的 iframe");
                LogService.Instance.AddLog("PlaywrightTools",
                    $"[iframe智能兜底] 已按 placeholder['{placeholder}'] 切入 iframe，URL: {hit.Url}", "warning");
                return true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 兜底失败不影响主流程 */ }
        return false;
    }

    /// <summary>页面中「可见的顶层 iframe」的 CSS 选择器列表（index 语义真源）</summary>
    private async Task<List<string>> GetVisibleTopIframeSelectorsAsync(CancellationToken token)
    {
        var result = new List<string>();
        try
        {
            var json = await WithCancellationAsync(_page.EvaluateAsync<string>("""
                (() => {
                    const out = [];
                    document.querySelectorAll('iframe').forEach((f, i) => {
                        const r = f.getBoundingClientRect();
                        const st = window.getComputedStyle(f);
                        const visible = st.display !== 'none' && st.visibility !== 'hidden'
                                        && r.width > 50 && r.height > 50;
                        if (!visible) return;
                        const sel = f.id ? `iframe#${CSS.escape(f.id)}`
                                   : f.name ? `iframe[name='${f.name}']`
                                   : `iframe >> nth=${i}`;
                        out.push({ sel, name: f.name || '', id: f.id || '', src: f.src || '' });
                    });
                    return JSON.stringify(out);
                })()
                """), token);

            using var doc = System.Text.Json.JsonDocument.Parse(json ?? "[]");
            foreach (var el in doc.RootElement.EnumerateArray())
                result.Add(el.GetProperty("sel").GetString() ?? "");
        }
        catch { /* JS 探测失败时返回空列表，由调用方降级 */ }
        return result;
    }

    /// <summary>
    /// 顶层 iframe 清单（**不过滤可见性**）。给"结构优先"引擎兜底用：
    /// 它们的 iframe 在算布局之前宽高都是 0，用"可见"筛会得到空列表。
    /// </summary>
    private async Task<List<string>> GetTopIframeSelectorsAsync(CancellationToken token)
    {
        var result = new List<string>();
        try
        {
            var json = await WithCancellationAsync(_page.EvaluateAsync<string>("""
                (() => {
                    const out = [];
                    document.querySelectorAll('iframe').forEach((f, i) => {
                        const st = window.getComputedStyle(f);
                        if (st.display === 'none' || st.visibility === 'hidden') return;
                        const sel = f.id ? `iframe#${CSS.escape(f.id)}`
                                   : f.name ? `iframe[name='${f.name}']`
                                   : `iframe >> nth=${i}`;
                        out.push({ sel, name: f.name || '', src: f.src || '' });
                    });
                    return JSON.stringify(out);
                })()
                """), token);

            using var doc = System.Text.Json.JsonDocument.Parse(json ?? "[]");
            foreach (var el in doc.RootElement.EnumerateArray())
                result.Add(el.GetProperty("sel").GetString() ?? "");
        }
        catch { /* 探测失败返回空，由调用方如实报错 */ }
        return result;
    }

    /// <summary>可见 iframe 摘要（失败信息用，便于 AI/人工自愈）</summary>
    private async Task<string> GetVisibleFrameSummaryAsync(CancellationToken token)
    {
        try
        {
            var json = await WithCancellationAsync(_page.EvaluateAsync<string>("""
                (() => {
                    const out = [];
                    document.querySelectorAll('iframe').forEach((f, i) => {
                        const r = f.getBoundingClientRect();
                        const st = window.getComputedStyle(f);
                        const visible = st.display !== 'none' && st.visibility !== 'hidden'
                                        && r.width > 50 && r.height > 50;
                        out.push(`[${i}]${visible ? '可见' : '隐藏'} name='${f.name || ''}' id='${f.id || ''}' src='${(f.src || '').slice(0, 80)}'`);
                    });
                    return out.join(' ; ') || '（无 iframe）';
                })()
                """), token);
            return $"当前 iframe: {json}";
        }
        catch { return string.Empty; }
    }

    [Description("列出当前页面所有 iframe（index/name/id/url/可见性）。切换 iframe 前调用此工具确认目标。")]
    public async Task<string> ListFrames(CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            var sb = new StringBuilder();
            sb.AppendLine("=== iframe 清单（index 仅对可见iframe有效）===");

            var json = await WithCancellationAsync(_page.EvaluateAsync<string>("""
                (() => {
                    const out = [];
                    document.querySelectorAll('iframe').forEach((f, i) => {
                        const r = f.getBoundingClientRect();
                        const st = window.getComputedStyle(f);
                        const visible = st.display !== 'none' && st.visibility !== 'hidden'
                                        && r.width > 50 && r.height > 50;
                        out.push({
                            index: i, visible,
                            name: f.name || '(无)', id: f.id || '(无)',
                            src: (f.src || '(无)').slice(0, 120)
                        });
                    });
                    return JSON.stringify(out);
                })()
                """), token);

            int visibleIdx = 0;
            using var doc = System.Text.Json.JsonDocument.Parse(json ?? "[]");
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                bool vis = el.GetProperty("visible").GetBoolean();
                sb.AppendLine($"  [{el.GetProperty("index")}]{(vis ? $"可见→index={visibleIdx}" : "隐藏")} " +
                    $"name='{el.GetProperty("name").GetString()}' " +
                    $"id='{el.GetProperty("id").GetString()}' " +
                    $"src='{el.GetProperty("src").GetString()}'");
                if (vis) visibleIdx++;
            }

            if (doc.RootElement.GetArrayLength() == 0)
                sb.AppendLine("  （页面无 iframe，所有操作直接在主页面执行）");

            sb.AppendLine($"当前上下文: {(_currentFrame != null ? $"iframe（{_currentFrame.Url}）" : "主页面")}");
            return sb.ToString();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[ListFrames] [失败]: {ex.Message}"; }
    }

    [Description("按 URL 片段切换 iframe（SPA hash 路由最稳，如 url=daClientConnection）")]
    public async Task<string> SwitchToFrameByUrl(
        [Description("iframe 地址中包含的片段")] string urlPart,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(urlPart))
                return "[SwitchToFrameByUrl] [失败]: urlPart 不能为空";

            var frame = _page.Frames.FirstOrDefault(f =>
                f != _page.MainFrame &&
                f.Url.Contains(urlPart, StringComparison.OrdinalIgnoreCase));
            if (frame == null)
                return $"[SwitchToFrameByUrl] [失败]: 没有 URL 包含 [{urlPart}] 的 iframe。" +
                       await GetVisibleFrameSummaryAsync(token);

            return ApplyFrame(frame, $"url=[{urlPart}]");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SwitchToFrameByUrl] [失败]: {ex.Message}"; }
    }

    [Description("切换回主页面")]
    public Task<string> SwitchToMainFrame()
    {
        if (_currentFrame == null)
            // ★ 幂等成功也必须带「成功」标记：框架按返回文案判定步骤成败，
            //   旧文案"已在主页面，无需重复切换"不含成功标记 → 正常的重复切换被判失败，
            //   还会把用例拖进 AI 自愈 + 人工介入（一次 60s 等待）。
            return Task.FromResult("[SwitchToMainFrame] [切换到主页面成功]: 已在主页面，无需重复切换");
        _currentFrame = null;
        _currentFrameSelector = null;
        _currentFrameUrl = null;
        FrameSwitched?.Invoke("");
        return Task.FromResult("[SwitchToMainFrame] [切换到主页面成功]");
    }

    [Description("双击元素（表格行进入详情等场景）")]
    public async Task<string> DoubleClick(
        [Description("CSS 选择器")] string selector,
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var scoped = await ApplyActionScopeAsync(selector, row, index, scope, token);
            if (scoped.StartsWith("[作用域错误]")) return scoped;
            var locator = ParseSelector(scoped);
            await WithCancellationAsync(
                locator.DblClickAsync(new() { Timeout = 8000 }), token);
            await Task.Delay(500, token);
            return $"{ContextTag} [DoubleClick] [双击成功]: {scoped}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[DoubleClick] [双击失败]: {ex.Message}{FrameFailureHint()}"; }
    }

    [Description("键盘按键：先聚焦 selector（可留空表示当前焦点），再按下按键，如 Enter、Escape、Tab、Control+a")]
    public async Task<string> PressKey(
        [Description("按键名，如 Enter、Escape、Tab、ArrowDown、Control+a")] string key,
        [Description("可选：先聚焦的元素 CSS 选择器")] string selector = "",
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(key))
                return "[PressKey] [失败]: key 不能为空";

            if (!string.IsNullOrWhiteSpace(selector))
            {
                var scoped = await ApplyActionScopeAsync(selector, row, index, scope, token);
                if (scoped.StartsWith("[作用域错误]")) return scoped;
                var locator = ParseSelector(scoped);
                await WithCancellationAsync(
                    locator.FocusAsync(new() { Timeout = 5000 }), token);
            }

            await WithCancellationAsync(
                _page.Keyboard.PressAsync(key), token);
            await Task.Delay(300, token);
            return $"{ContextTag} [PressKey] [按键成功]: {key}" +
                   (string.IsNullOrWhiteSpace(selector) ? "" : $"（聚焦 {selector}）");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[PressKey] [按键失败]: {ex.Message}{FrameFailureHint()}"; }
    }

    [Description("勾选复选框/单选框（check）")]
    public async Task<string> Check(
        [Description("CSS 选择器")] string selector,
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var scoped = await ApplyActionScopeAsync(selector, row, index, scope, token);
            if (scoped.StartsWith("[作用域错误]")) return scoped;
            var locator = ParseSelector(scoped);
            await WithCancellationAsync(
                locator.CheckAsync(new() { Timeout = 8000 }), token);
            return $"{ContextTag} [Check] [勾选成功]: {scoped}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[Check] [勾选失败]: {ex.Message}{FrameFailureHint()}"; }
    }

    [Description("取消勾选复选框/单选框（uncheck）")]
    public async Task<string> Uncheck(
        [Description("CSS 选择器")] string selector,
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var scoped = await ApplyActionScopeAsync(selector, row, index, scope, token);
            if (scoped.StartsWith("[作用域错误]")) return scoped;
            var locator = ParseSelector(scoped);
            await WithCancellationAsync(
                locator.UncheckAsync(new() { Timeout = 8000 }), token);
            return $"{ContextTag} [Uncheck] [取消勾选成功]: {scoped}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[Uncheck] [取消勾选失败]: {ex.Message}{FrameFailureHint()}"; }
    }

    [Description("获取元素属性值（href、value、class、data-* 等）")]
    public async Task<string> GetAttribute(
        [Description("CSS 选择器")] string selector,
        [Description("属性名，如 href、value、class")] string attribute,
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行")] int? row = null,
        [Description("元素序号（0 起）：目标在作用域内的第 N 个")] int? index = null,
        [Description("作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面")] string scope = "auto",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var scoped = await ApplyActionScopeAsync(selector, row, index, scope, token);
            if (scoped.StartsWith("[作用域错误]")) return scoped;
            var locator = ParseSelector(scoped);
            var value = await WithCancellationAsync(
                locator.GetAttributeAsync(attribute, new() { Timeout = 8000 }), token);
            return value == null
                ? $"{ContextTag} [GetAttribute] 元素 [{selector}] 无属性 [{attribute}]"
                : $"{ContextTag} [GetAttribute] [{selector}] {attribute} = {value}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[GetAttribute] [失败]: {ex.Message}"; }
    }

    [Description("清空输入框内容（不输入新内容时使用）")]
    public async Task<string> ClearInput(
        [Description("CSS 选择器")] string selector,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var locator = ParseSelector(selector);
            await WithCancellationAsync(
                locator.ClearAsync(new() { Timeout = 8000 }), token);
            return $"{ContextTag} [ClearInput] [清空成功]: {selector}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[ClearInput] [清空失败]: {ex.Message}{FrameFailureHint()}"; }
    }

    [Description("等待页面导航/加载完成；提供 urlPart 时额外断言 URL 包含该片段")]
    public async Task<string> WaitForNavigation(
        [Description("期望 URL 包含的片段，可留空")] string urlPart = "",
        [Description("超时毫秒数，默认 15000")] string timeout = "15000",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            int ms = int.TryParse(timeout, out var t) ? t : 15000;

            await WithCancellationAsync(
                _page.WaitForLoadStateAsync(LoadState.NetworkIdle,
                    new PageWaitForLoadStateOptions { Timeout = ms }), token);

            if (!string.IsNullOrWhiteSpace(urlPart) &&
                !_page.Url.Contains(urlPart, StringComparison.OrdinalIgnoreCase))
                return $"[WaitForNavigation] [失败]: 当前 URL [{_page.Url}] 不包含 [{urlPart}]";

            return $"[WaitForNavigation] [等待导航成功]: {_page.Url}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[WaitForNavigation] [失败]: {ex.Message}"; }
    }

    public async Task<string> DetectPageStructure(
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            var result = await WithCancellationAsync(
                _page.EvaluateAsync<string>("""
                (() => {
                    const info = {
                        hasIframe: false, iframes: [],
                        menuItems: [], isElementUI: false
                    };

                    const iframes      = document.querySelectorAll('iframe');
                    info.hasIframe     = iframes.length > 0;
                    info.iframes       = Array.from(iframes).map((f, i) => ({
                        index:     i,
                        src:       f.src   || '(无 src)',
                        id:        f.id    || '(无 id)',
                        name:      f.name  || '(无 name)',
                        width:     f.offsetWidth,
                        height:    f.offsetHeight,
                        isVisible: f.offsetWidth > 100 && f.offsetHeight > 100
                    }));

                    info.isElementUI = !!document.querySelector(
                        '.el-button, .el-menu, .el-table, [class*="el-"]');

                    const menuSelectors = [
                        'nav a', '.el-menu-item', '.menu-item',
                        '[class*="nav"] a', '[class*="menu"] li',
                        'header a', '.top-nav a'
                    ];
                    const menuSet = new Set();
                    for (const sel of menuSelectors) {
                        document.querySelectorAll(sel).forEach(el => {
                            const text = (el.innerText || '').trim();
                            if (text.length > 0 && text.length < 20)
                                menuSet.add(text);
                        });
                    }
                    info.menuItems = [...menuSet].slice(0, 20);
                    info.hasModal  = !!document.querySelector(
                        '.el-dialog, .ly-global-modal, [role="dialog"], .modal');
                    info.isVue     = !!(window.__vue_app__ ||
                        document.querySelector('[data-v-]') || window.Vue);

                    return JSON.stringify(info, null, 2);
                })()
                """),
                token);

            using var doc = System.Text.Json.JsonDocument.Parse(result ?? "{}");
            var root = doc.RootElement;

            bool hasIframe = root.TryGetProperty("hasIframe", out var hi) && hi.GetBoolean();
            bool isElementUI = root.TryGetProperty("isElementUI", out var eu) && eu.GetBoolean();
            bool isVue = root.TryGetProperty("isVue", out var v) && v.GetBoolean();
            bool hasModal = root.TryGetProperty("hasModal", out var hm) && hm.GetBoolean();

            var sb = new StringBuilder();
            sb.AppendLine("=== 页面结构检测报告 ===");
            sb.AppendLine($"框架: {(isVue ? "Vue" : "[未知]")} + " +
                          $"{(isElementUI ? "ElementUI" : "其他 UI")}");
            sb.AppendLine($"iframe: {(hasIframe ? "[存在]" : "[不存在]")}");

            if (hasIframe && root.TryGetProperty("iframes", out var iframes))
            {
                foreach (var frame in iframes.EnumerateArray())
                {
                    int idx = frame.TryGetProperty("index", out var ii) ? ii.GetInt32() : 0;
                    string src = frame.TryGetProperty("src", out var is_) ? is_.GetString() ?? "" : "";
                    int w = frame.TryGetProperty("width", out var iw) ? iw.GetInt32() : 0;
                    int h = frame.TryGetProperty("height", out var ih) ? ih.GetInt32() : 0;
                    bool visible = frame.TryGetProperty("isVisible", out var iv) && iv.GetBoolean();
                    sb.AppendLine(
                        $"iframe[{idx}]: {(visible ? "[可见]" : "[隐藏]")} {w}×{h}px — {src}");
                }
            }

            sb.AppendLine($"弹窗容器: {(hasModal ? "[存在]" : "[不存在]")}");

            if (root.TryGetProperty("menuItems", out var menus))
            {
                var items = menus.EnumerateArray()
                    .Select(x => x.GetString() ?? "")
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList();
                if (items.Any())
                    sb.AppendLine($"菜单项: {string.Join("、", items)}");
            }

            sb.AppendLine();
            sb.AppendLine("=== AI 建议 ===");
            sb.AppendLine(hasIframe
                ? "[检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0"
                : "[检测成功]: 无 iframe，所有操作直接在主页面执行");

            if (isElementUI)
                sb.AppendLine("[ElementUI 页面]，按钮使用 click_by_text，" +
                              "输入框使用 .el-input__inner");
            if (hasModal)
                sb.AppendLine("[检测到弹窗组件]，弹出操作后使用 wait_for_modal");

            return sb.ToString();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[DetectPageStructure] [检测失败]: {ex.Message}"; }
    }

    public void RaiseAction(
        string action, string? selector, string? value, bool success)
    {
        ActionPerformed?.Invoke(this, new PlaywrightEventArgs
        {
            Action = action,
            Selector = selector,
            Value = value,
            Success = success
        });
    }

    /// <summary>工具参数（JSON 解出来的 object 字典）→ 协议执行器要的文本字典。</summary>
    private static IReadOnlyDictionary<string, string?> AsTextArgs(Dictionary<string, object> args)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in args) map[key] = value?.ToString();
        return map;
    }

    /// <summary>
    /// AI 在真实运行里直接调的协议工具（自愈/补步骤都要能用）。
    /// 协议、操作、参数名一律来自 provider 描述子 ⇒ 加新协议不用在这里加方法。
    /// </summary>
    [Description("读写工业协议设备（现场网关 / PLC / 仪表）。可选协议与参数名见上下文里的协议目录，例如 protocol=modbus_tcp、operation=read_holding_registers。")]
    public async Task<string> ProtocolCall(
        [Description("协议键，如 modbus_tcp、siemens_s7")] string protocol,
        [Description("操作键，如 read_holding_registers、write_coil、connect")] string operation,
        [Description("该操作的参数 JSON，键名按协议目录，如 {\"host\":\"192.168.18.149\",\"port\":502,\"address\":42,\"count\":1}；可带 connection / timeoutMs / output")] string argsJson = "",
        CancellationToken token = default)
    {
        var args = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["protocol"] = protocol,
            ["operation"] = operation,
        };

        if (!string.IsNullOrWhiteSpace(argsJson))
        {
            var extra = JsonConvert.DeserializeObject<Dictionary<string, object>>(argsJson) ?? new();
            foreach (var (key, value) in AsTextArgs(extra)) args[key] = value;
        }

        return await Protocol.RunAsync(args, token);
    }

    public async Task<string> ExecuteToolAsync(
        string toolName, string argumentsJson,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(argumentsJson))
            return "失败：参数为空";

        try
        {
            var args = JsonConvert.DeserializeObject<Dictionary<string, object>>(
                argumentsJson) ?? new();
            string GetArg(string key) =>
                args.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";
            int? GetIntArg(string key) =>
                args.TryGetValue(key, out var v) && int.TryParse(v?.ToString(), out var n) ? n : null;

            return toolName.ToLower() switch
            {
                "quick_navigate" =>
                    await QuickNavigate(GetArg("menuName"), token),

                "click" =>
                    await SmartClick(
                        GetArg("selector"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                "force_click" =>
                    await ForceClick(GetArg("selector"), token),

                "js_click" =>
                    await JsClick(GetArg("selector"), GetArg("text"), token),

                "hover" =>
                    await SmartHover(
                        GetArg("selector"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                "type" or "fill" =>
                    await SmartType(
                        GetArg("selector"), GetArg("text"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                "wait_for_selector" =>
                    await SmartWaitForSelector(
                        GetArg("selector"), GetArg("state"),
                        GetArg("timeout"), token),

                "wait_for_load_state" =>
                    await SmartWaitForLoadState(
                        GetArg("state"), GetArg("timeout"), token),

                "wait_for_timeout" =>
                    await SmartWaitForTimeout(GetArg("timeout"), token),

                "wait_for_modal" =>
                    await WaitForModal(
                        GetArg("title"),
                        int.TryParse(GetArg("timeout"), out var mt) ? mt : 10000,
                        token),

                "navigate" =>
                    await NavigateAsync(GetArg("url"), token),

                "export_file" =>
                    await ExportFile(GetArg("text"), GetIntArg("timeoutSeconds") ?? 30, token),

                // ★ 2026-11-09 新增工具的固化回放：没有这几支，AI 用新工具修好的步骤
                //   被固化后回放会撞到下面的 "未知工具"，等于每次都要重新自愈——
                //   token 白烧、且永远不收敛（修好了却记不住）。
                "snapshot_interactive" =>
                    await SnapshotInteractive(GetArg("scope"), GetArg("contains"), GetIntArg("max") ?? 60, token),

                "click_by_index" =>
                    await ClickByIndex(GetIntArg("idx") ?? 0, GetArg("scope"), token),

                "list_pages" =>
                    await ListPages(token),

                "switch_to_page" =>
                    await SwitchToPage(GetIntArg("index") ?? 0, token),

                "scroll_page" =>
                    await ScrollPage(GetArg("direction"), GetIntArg("pixels") ?? 600, token),

                "wait_for_response" =>
                    await WaitForResponse(
                        GetArg("urlPattern"), GetArg("clickSelector"),
                        GetIntArg("timeoutMs") ?? 15000, GetArg("method"), token),

                "set_dialog_policy" =>
                    await SetDialogPolicy(GetArg("policy"), GetArg("promptText")),

                "get_text" =>
                    await SmartGetText(
                        GetArg("selector"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                "select_option" =>
                    await SmartSelectOption(
                        GetArg("selector"), GetArg("value"),
                        GetArg("label"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                "scroll_into_view" =>
                    await SmartScrollIntoView(GetArg("selector"), token),

                "evaluate" =>
                    await SmartEvaluate(GetArg("expression"), token),

                "screenshot" =>
                    await SmartScreenshot(GetArg("path"), token),

                "set_input_files" =>
                    await SmartSetInputFiles(
                        GetArg("selector"), GetArg("path"), token),

                "assert" =>
                    await SmartAssert(
                        GetArg("selector"), GetArg("type"),
                        GetArg("expected"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                "detect_page_structure" =>
                    await DetectPageStructure(token),

                "switch_to_iframe" =>
                    await SwitchToIframe(
                        GetArg("selector"),
                        int.TryParse(GetArg("index"), out var idx) ? idx : 0,
                        token),

                "switch_to_main_frame" =>
                    await SwitchToMainFrame(),

                "switch_to_frame_by_url" =>
                    await SwitchToFrameByUrl(GetArg("url"), token),

                "list_frames" =>
                    await ListFrames(token),

                "double_click" =>
                    await DoubleClick(
                        GetArg("selector"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                "press_key" =>
                    await PressKey(
                        GetArg("key"), GetArg("selector"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                "check" =>
                    await Check(
                        GetArg("selector"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                "uncheck" =>
                    await Uncheck(
                        GetArg("selector"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                "get_attribute" =>
                    await GetAttribute(
                        GetArg("selector"), GetArg("attribute"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                "clear" =>
                    await ClearInput(GetArg("selector"), token),

                "wait_for_navigation" =>
                    await WaitForNavigation(GetArg("url"), GetArg("timeout"), token),

                "click_by_text" =>
                    await ClickByText(
                        GetArg("text"), GetArg("tag"),
                        GetIntArg("row"), GetIntArg("index"), GetArg("scope"), token),

                // 工业协议（Modbus TCP / S7 / 之后注册的协议）：一条步骤，参数按描述子走
                "protocol_call" =>
                    await Protocol.RunAsync(AsTextArgs(args), token),

                _ => $"未知工具: {toolName}"
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"工具执行异常: {ex.Message}";
        }
    }

    public static List<object> GetToolDefinitions() => new()
    {
        new {
            type = "function",
            function = new {
                name = "quick_navigate",
                description = "【导航首选】根据菜单名称直接跳转。支持一级或二级菜单。执行后会自动进入内容区Iframe。",
                parameters = new {
                    type = "object",
                    properties = new {
                        menuName = new { type = "string", description = "菜单路径，如'设备管理→设备配置'" }
                    },
                    required = new[] { "menuName" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "click",
                description = "点击页面上的指定元素。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new {
                            type        = "string",
                            description = "CSS 选择器，如 button#login、.submit-btn"
                        },
                        row    = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行，用于弹窗/表格内同构元素" },
                        index  = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个，用于同 placeholder/同 class 的重复元素" },
                        scope  = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "selector" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "force_click",
                description = "强制点击元素，忽略可见性和遮挡检查。适用于被遮挡或 display:none 的元素。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string", description = "CSS 选择器" }
                    },
                    required = new[] { "selector" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "js_click",
                description = "通过 JavaScript 直接触发点击事件，专门用于 Vue/React/Angular 渲染的非标准交互控件。当 click 和 force_click 都失败时使用。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new {
                            type        = "string",
                            description = "CSS 选择器，如 .title-name"
                        },
                        text = new {
                            type        = "string",
                            description = "元素的精确文本内容。selector 和 text 至少提供一个。"
                        }
                    }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "hover",
                description = "鼠标悬停在元素上，用于触发下拉菜单展开、tooltip 显示等 hover 事件。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string", description = "CSS 选择器" },
                        row      = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行" },
                        index    = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope    = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "selector" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name = "export_file",
                description = "专门用于处理页面上的下载或导出按钮。它会自动捕获下载流并将其保存为真实的 Excel/文件名称。",
                parameters = new {
                    type = "object",
                    properties = new {
                        text = new { type = "string", description = "导出按钮显示的文字，例如：'导出'" }
                    },
                    required = new[] { "text" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "type",
                description = """
                    向输入框填入文本。selector 支持多种写法（优先级从高到低）：
                    1. placeholder:文字   → 最精确，按 placeholder 定位
                    2. label:文字         → 按表单 label 定位
                    3. CSS:nth(N)         → 第 N 个匹配元素（从0开始）
                    4. input[type=password] → 密码框专用
                    5. .el-input__inner   → 匹配第一个（模糊，慎用）
                    弹窗/表格内有大量同构输入框时：有可见弹窗会自动限定在弹窗内；
                    再用 row（.el-table__row 第 N 行）+ index（作用域内第 N 个）精确定位，
                    例如弹窗表格第 2 行第 3 个输入框：selector=input, row=1, index=2。
                    """,
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new {
                            type        = "string",
                            description = "输入框定位方式，优先用 placeholder: 前缀"
                        },
                        text = new { type = "string", description = "要输入的内容" },
                        row    = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行" },
                        index  = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope  = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "selector", "text" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "wait_for_selector",
                description = "等待指定元素出现在页面上，操作前必须调用此工具确认元素可用。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string",  description = "CSS 选择器" },
                        state    = new { type = "string",  description = "等待状态：visible（默认）/ attached / hidden",
                                         @enum = new[] { "visible", "attached", "hidden" } },
                        timeout  = new { type = "integer", description = "超时毫秒数，默认 10000" }
                    },
                    required = new[] { "selector" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "wait_for_load_state",
                description = "等待页面达到指定加载状态，点击提交/跳转后调用。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        state   = new { type = "string",  description = "加载状态：networkidle / domcontentloaded / load",
                                         @enum = new[] { "networkidle", "domcontentloaded", "load" } },
                        timeout = new { type = "integer", description = "超时毫秒数，默认 15000" }
                    },
                    required = new[] { "state" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "wait_for_timeout",
                description = "强制等待指定的毫秒数。常用于 Vue/React 异步渲染、动画过渡。请谨慎使用。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        timeout = new { type = "integer", description = "等待的毫秒数，如 200, 500, 1000" }
                    },
                    required = new[] { "timeout" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "wait_for_modal",
                description = "等待 ly-global-modal 弹窗出现（ElementUI dialog）。点击「新建」「编辑」等按钮后必须调用。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        title   = new { type = "string",  description = "弹窗标题文字" },
                        timeout = new { type = "integer", description = "等待超时毫秒数，默认 10000" }
                    }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "navigate",
                description = "导航至指定的 URL 地址。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        url = new { type = "string", description = "完整的目标 URL 地址，如 http://192.168.1.1/#/login" }
                    },
                    required = new[] { "url" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "get_text",
                description = "获取指定元素的文本内容。留空或传 body 获取全页文本。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string", description = "CSS 选择器，留空则获取全页文本" },
                        row      = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行" },
                        index    = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope    = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "select_option",
                description = "从原生 <select> 下拉框中选择选项。★ 仅限原生 select：Element UI 的 .el-select 是 div 模拟（选项为 .el-select-dropdown__item），对它调用必报错——应先 click 展开再点击选项。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string", description = "select 元素的 CSS 选择器" },
                        value    = new { type = "string", description = "选项的 value 属性值，与 label 至少提供一个，value 优先" },
                        label    = new { type = "string", description = "选项的显示文本" },
                        row      = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行" },
                        index    = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope    = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "selector" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "scroll_into_view",
                description = "将目标元素滚动到可视区域内。点击前若元素不在视口内时使用。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string", description = "CSS 选择器" }
                    },
                    required = new[] { "selector" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "evaluate",
                description = "在浏览器上下文中执行任意 JavaScript 表达式并返回结果。用于获取动态状态或执行复杂交互。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        expression = new { type = "string", description = "要执行的 JS 表达式，如 window.location.href" }
                    },
                    required = new[] { "expression" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "screenshot",
                description = "对当前页面截图并保存到服务器。调试时使用，截图后立即调用 get_text 分析页面内容。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        path = new { type = "string", description = "截图文件名，如 screenshot.png" }
                    },
                    required = new[] { "path" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "set_input_files",
                description = "为 input[type=file] 文件选择器设置文件路径，用于文件上传操作。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string", description = "input[type=file] 的 CSS 选择器" },
                        path     = new { type = "string", description = "本地文件的绝对路径" }
                    },
                    required = new[] { "selector", "path" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "assert",
                description = "断言页面上指定元素的文本内容、数量、数值或可见性，用于验证操作结果。★ 表格类断言建议用 count（元素个数）与 number（数值比较），不要只靠 text 包含。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string", description = "CSS 选择器" },
                        type     = new { type = "string", description = "断言类型：text（默认，文本包含）/ not_contains / equals（完全相等）/ count（元素个数）/ number（数值比较）/ regex（正则）/ visible / not_visible / exists / not_exists / value（输入框值）",
                                         @enum = new[] { "text", "not_contains", "equals", "count", "number", "regex", "visible", "not_visible", "exists", "not_exists", "value" } },
                        expected = new { type = "string", description = "期望值：文本内容；count 传整数；number 传比较式（如 >90 / >=90 / <1 / ==5）；visible 传 true / false" },
                        row      = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行" },
                        index    = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope    = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "selector", "expected" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "detect_page_structure",
                description = "检测当前页面结构，包括 iframe、菜单项、弹窗容器、UI 框架等信息。任务开始前建议先调用。",
                parameters  = new {
                    type       = "object",
                    properties = new { }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "switch_to_iframe",
                description = "切换操作上下文到指定 iframe 内部。操作 iframe 内的元素前必须先调用此方法。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string",  description = "iframe 的 CSS 选择器，留空则按 index 选择" },
                        index    = new { type = "integer", description = "iframe 索引，从 0 开始，默认 0" }
                    }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "switch_to_main_frame",
                description = "将操作上下文切回主页面。从 iframe 切回主框架时调用。",
                parameters  = new {
                    type       = "object",
                    properties = new { }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "switch_to_frame_by_url",
                description = "按 URL 片段切换 iframe（SPA hash 路由最稳）。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        url = new { type = "string", description = "iframe 地址中包含的片段" }
                    },
                    required = new[] { "url" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "list_frames",
                description = "列出页面所有 iframe（index/name/id/url/可见性）。切换 iframe 前调用。",
                parameters  = new {
                    type       = "object",
                    properties = new { }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "double_click",
                description = "双击元素。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string", description = "CSS 选择器" },
                        row      = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行" },
                        index    = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope    = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "selector" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "press_key",
                description = "键盘按键（可先聚焦元素），如 Enter、Escape、Tab、Control+a。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        key      = new { type = "string", description = "按键名" },
                        selector = new { type = "string", description = "可选：先聚焦的元素" },
                        row      = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行" },
                        index    = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope    = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "key" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "check",
                description = "勾选复选框/单选框。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string", description = "CSS 选择器" },
                        row      = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行" },
                        index    = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope    = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "selector" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "uncheck",
                description = "取消勾选复选框/单选框。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string", description = "CSS 选择器" },
                        row      = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行" },
                        index    = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope    = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "selector" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "get_attribute",
                description = "获取元素属性值（href、value、class 等）。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector  = new { type = "string", description = "CSS 选择器" },
                        attribute = new { type = "string", description = "属性名" },
                        row       = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行" },
                        index     = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope     = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "selector", "attribute" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "clear",
                description = "清空输入框内容。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        selector = new { type = "string", description = "CSS 选择器" },
                        row      = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行" },
                        index    = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope    = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "selector" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "wait_for_navigation",
                description = "等待页面导航/加载完成，可断言 URL 片段。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        url     = new { type = "string", description = "期望 URL 包含的片段，可空" },
                        timeout = new { type = "integer", description = "超时毫秒数，默认 15000" }
                    }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "click_by_text",
                description = "通过按钮上的可见文字来点击按钮或链接。比 CSS 选择器更稳定，是点击操作的首选方式。有可见弹窗时自动优先在弹窗内找。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        text  = new { type = "string", description = "按钮显示的精确文本，如「新建」「查询」「确定」" },
                        tag   = new { type = "string", description = "可选：元素标签提示，如 button、a，不确定可留空" },
                        row   = new { type = "integer", description = "行号（0 起）：限定 .el-table__row 的第 N 行（如行内「删除」按钮）" },
                        index = new { type = "integer", description = "元素序号（0 起）：目标在作用域内的第 N 个" },
                        scope = new { type = "string", description = "作用域：auto=有弹窗则限定弹窗（默认）/dialog=强制弹窗/page=强制页面" }
                    },
                    required = new[] { "text" }
                }
            }
        },
        new {
            type = "function",
            function = new {
                name        = "protocol_call",
                description = "读写工业协议设备（modbus_tcp / siemens_s7 …）。可选协议、操作与参数名都由协议注册表描述子决定，其余参数按描述子平铺为同名键（host/port/address/count/value…），不要自己发明键名。",
                parameters  = new {
                    type       = "object",
                    properties = new {
                        protocol   = new { type = "string", description = "协议键，如 modbus_tcp、siemens_s7" },
                        operation  = new { type = "string", description = "操作键，如 read_holding_registers、write_coil" },
                        connection = new { type = "string", description = "连接名，留空用协议默认；同一用例内同名复用一条链路" },
                        timeoutMs  = new { type = "integer", description = "超时毫秒，默认 5000" },
                        output     = new { type = "string", description = "把读到的主值存进该变量，后续步骤用 ${变量} 取" }
                    },
                    required = new[] { "protocol", "operation" }
                }
            }
        }
    };

    // ── 私有辅助方法 ──────────────────────────────────────────────

    private ILocator ParseSelectorNew(string selector)
    {
        if (selector.StartsWith("text="))
        {
            string text = selector["text=".Length..];
            return _currentFrame != null
                ? _currentFrame.GetByText(text, new() { Exact = true })
                : _page.GetByText(text, new() { Exact = true });
        }

        if (selector.StartsWith("role="))
        {
            // role=button:name=提交  →  GetByRole
            var parts = selector["role=".Length..].Split(":name=", 2);
            var role = Enum.TryParse<AriaRole>(parts[0], true, out var r) ? r : AriaRole.Button;
            var name = parts.Length > 1 ? parts[1] : "";
            return _currentFrame != null
                ? _currentFrame.GetByRole(role, new() { Name = name })
                : _page.GetByRole(role, new() { Name = name });
        }

        return _currentFrame != null
            ? _currentFrame.Locator(selector)
            : _page.Locator(selector);
    }

    // ─────────────────────────────────────────────────────────────
    // ★ 2026-11-08 兜底定位：编号快照 + 按编号点击
    // 机制借自 browser-use（给可交互元素编号、让模型点编号），但不搬它的进程：
    // browser-use 走独立 BrowserSession，AI 看到/操作的是另一个浏览器实例，与执行链
    // 正在跑的 IPage 脱钩 ——「修的」不是「跑的」，且视觉通道在 GLM 上已被
    // GlmCompatibilityMiddleware 剥掉（图片输入不支持）。所以只内化「编号」这一条。
    // 解决的既有短板：SmartClick 必须先把选择器猜对；遇到无 id / 无 placeholder 的
    // 同构元素（富岛网关弹窗表格 N 行×6 列 .el-input__inner 那类）猜错后，AI 没有
    // 「我看到这些可点元素，点第 7 个」的表达方式，只能反复试选择器。
    // 与既有机制的关系：
    //   ① scope 语义与 SmartClick 一致（auto/dialog/page）：快照按作用域取材，
    //      点击再做一次守卫（auto 下拒绝点弹窗外目标，防点穿遮罩点背景）；
    //   ② 编号写在 DOM 属性 data-ts-idx 上，页面重渲染后必然失效 —— 失效不静默重试，
    //      而是明确回报「请重新快照」，避免 AI 拿着死编号继续瞎点（假绿是这里最大风险）。
    // ─────────────────────────────────────────────────────────────

    /// <summary>最近一次编号快照的上下文戳（切帧/重快照后编号才有效，便于回报准确原因）。</summary>
    private string _snapshotContext = "";

    [Description("列出页面可交互元素并编号。选择器猜不出来时（同构元素/无id/placeholder）先快照，再用 ClickByIndex 点编号")]
    public async Task<string> SnapshotInteractive(
        [Description("作用域：auto=有弹窗则只列弹窗/dialog=强制弹窗/page=强制整页")] string scope = "auto",
        [Description("只列文本包含该关键字的元素，留空=全部（缩小清单省 token）")] string contains = "",
        [Description("最多返回条数，默认 60")] int max = 60,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            string scopeNorm = string.IsNullOrWhiteSpace(scope) ? "auto" : scope.Trim().ToLowerInvariant();
            string containsNorm = (contains ?? "").Trim();
            int maxNorm = max <= 0 ? 60 : Math.Min(max, 200);

            var raw = await WithCancellationAsync(
                ContextEvaluateAsync("""
                (args) => {
                    const scope = args.scope, contains = (args.contains || '').toLowerCase(), max = args.max;
                    const DLG = '.el-dialog__wrapper,.el-dialog,[role=dialog],.ly-global-modal,.el-message-box';
                    // 展开的浮层：Element/Ant/Layui 默认 append-to-body，既不在 dialog 里也不是 dialog
                    const POP = '.el-select-dropdown,.el-cascader__dropdown,.el-autocomplete-suggestion,'
                              + '.el-dropdown-menu,.el-picker-panel,.el-date-picker,.el-popper,[role=listbox]';
                    const SEL = 'button,a[href],input,select,textarea,[role=button],[role=checkbox],'
                              + '[role=radio],[role=tab],[role=menuitem],[role=switch],[onclick],'
                              + '[contenteditable=true],[tabindex]:not([tabindex="-1"]),'
                              + '.el-button,.el-checkbox,.el-radio,.el-switch,.el-menu-item,.el-submenu__title,'
                              // ★ 下拉/级联/日期/树/菜单项：漏了这几类，"选下拉"在兜底路径上同样是死路
                              + '[role=option],.el-select-dropdown__item,.el-cascader-node,'
                              + '.el-autocomplete-suggestion li,.el-dropdown-menu__item,'
                              + '.el-date-table td,.el-tree-node__content';

                    const vis = (el) => {
                        if (!el.getClientRects || !el.getClientRects().length) return false;
                        const r = el.getBoundingClientRect();
                        if (r.width < 2 || r.height < 2) return false;
                        const s = getComputedStyle(el);
                        if (s.visibility === 'hidden' || s.display === 'none') return false;
                        if (parseFloat(s.opacity || '1') < 0.05) return false;
                        return true;
                    };
                    const inView = (el) => {
                        const r = el.getBoundingClientRect();
                        const vw = window.innerWidth || 0, vh = window.innerHeight || 0;
                        return r.bottom > 0 && r.right > 0 && r.top < vh && r.left < vw;
                    };

                    // 编号只对本次快照有效 → 先清旧标记，避免拿到上一轮的幽灵编号
                    document.querySelectorAll('[data-ts-idx]').forEach(e => e.removeAttribute('data-ts-idx'));

                    let roots = [document.documentElement], scopeLabel = 'page';
                    const dlgs = Array.from(document.querySelectorAll(DLG)).filter(vis);
                    const pops = Array.from(document.querySelectorAll(POP)).filter(vis);
                    if (scope === 'dialog' && dlgs.length === 0) return JSON.stringify({ error: 'no-dialog' });
                    if (scope !== 'page' && dlgs.length > 0) { roots = dlgs.slice(); scopeLabel = 'dialog'; }
                    // ★ 展开的下拉/日期/级联面板不在 dialog 内，旧实现永远编号不到它们。
                    //   面板放最前 ⇒ 优先占编号名额，避免被整页元素挤掉 max 上限。
                    if (pops.length) roots = pops.concat(roots);

                    const items = [], seen = new Set();
                    let offscreen = 0, overflow = 0;
                    for (const root of roots) {
                        for (const el of root.querySelectorAll(SEL)) {
                            if (seen.has(el) || el.hasAttribute('data-ts-idx')) continue;
                            // 祖先已标记 → 同一块可点区域，只留最外层，避免重复编号
                            let dup = false;
                            for (let a = el.parentElement; a; a = a.parentElement)
                                if (a.hasAttribute && a.hasAttribute('data-ts-idx')) { dup = true; break; }
                            if (dup) continue;
                            if (!vis(el)) continue;
                            if (!inView(el)) { offscreen++; continue; }

                            const rawText = (el.innerText || el.value || '');
                            const text = (rawText || el.getAttribute('aria-label') || el.getAttribute('placeholder')
                                        || el.getAttribute('title') || '')
                                        .replace(/\s+/g, ' ').trim().slice(0, 28);
                            if (contains && text.toLowerCase().indexOf(contains) === -1) continue;
                            if (items.length >= max) { overflow++; continue; }

                            const idx = items.length + 1;
                            el.setAttribute('data-ts-idx', String(idx));
                            seen.add(el);

                            const flags = [];
                            const dlg = el.closest(DLG);
                            if (dlg && vis(dlg)) flags.push('dlg');
                            const row = el.closest('.el-table__row');
                            if (row && row.parentElement)
                                flags.push('row=' + Array.prototype.indexOf.call(row.parentElement.children, row));

                            const type = el.getAttribute('type');
                            items.push({
                                i: idx,
                                t: el.tagName.toLowerCase() + (type ? '/' + type : ''),
                                x: text,
                                f: flags.join(' ')
                            });
                        }
                    }
                    return JSON.stringify({ scope: scopeLabel, n: items.length, off: offscreen, ovf: overflow, pops: pops.length, items: items });
                }
                """, new { scope = scopeNorm, contains = containsNorm, max = maxNorm }),
                token);

            var jo = raw is null ? null : JsonConvert.DeserializeObject<JObject>(raw);
            if (jo == null) return "[SnapshotInteractive] [失败]: 浏览器未返回快照数据";

            if (jo.Value<string>("error") == "no-dialog")
                return "[作用域错误]: 指定了 scope=dialog 但当前没有可见弹窗（改 scope=auto 或 page 重试）";

            var items = jo["items"] as JArray ?? new JArray();
            int n = jo.Value<int>("n");
            int off = jo.Value<int>("off");
            int ovf = jo.Value<int>("ovf");
            string scopeLabel = jo.Value<string>("scope") == "dialog" ? "弹窗" : "整页";

            _snapshotContext = $"{ContextTagWithUrl}(作用域={scopeLabel})";

            if (n == 0 || items.Count == 0)
                return $"{ContextTagWithUrl} [SnapshotInteractive] [没有可交互元素]" +
                       (containsNorm.Length > 0 ? $"（已按「{containsNorm}」过滤，去掉 contains 再试）" : "") +
                       FrameFailureHint();

            var sb = new StringBuilder();
            sb.AppendLine($"{ContextTagWithUrl} [SnapshotInteractive] {n} 个可交互元素（作用域={scopeLabel}）：");
            foreach (var it in items)
            {
                string f = it.Value<string>("f") ?? "";
                sb.AppendLine($"{it.Value<int>("i")}|{it.Value<string>("t")}|{it.Value<string>("x")}" +
                              (f.Length > 0 ? $"|{f}" : ""));
            }
            if (ovf > 0) sb.AppendLine($"（另有 {ovf} 个超出条数上限：用 contains 过滤或调大 max）");
            if (off > 0) sb.AppendLine($"（另有 {off} 个在视口外未编号：先 scroll_into_view 再快照）");
            if (jo.Value<int>("pops") > 0)
                sb.AppendLine("（已包含展开的下拉/日期/级联面板内选项，可直接 ClickByIndex）");

            LogService.Instance.AddLog("PlaywrightTools",
                $"编号快照: {n} 个（作用域={scopeLabel}, contains={(containsNorm.Length == 0 ? "-" : containsNorm)}）",
                "info");

            return sb.ToString().TrimEnd();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SnapshotInteractive] [失败]: {ex.Message}{FrameFailureHint()}"; }
    }

    [Description("按编号点击元素（编号来自 snapshot_interactive）。选择器猜不出来时的兜底；编号失效会明确回报需重新快照")]
    public async Task<string> ClickByIndex(
        [Description("snapshot_interactive 返回的编号，如 7")] int idx,
        [Description("作用域：auto=有弹窗则只接受弹窗内目标（默认）/dialog=强制弹窗/page=强制整页")] string scope = "auto",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (idx <= 0) return "[ClickByIndex] [点击失败]: 编号从 1 开始（取自 snapshot_interactive 清单）";

            string sel = $"[data-ts-idx='{idx}']";
            var locator = ParseSelectorCore(sel);
            int count = await SafeCountAsync(locator, token);
            if (count <= 0)
                return $"[ClickByIndex] [编号失效]: 当前页面已没有编号 {idx}" +
                       $"（最近快照：{(_snapshotContext.Length == 0 ? "无" : _snapshotContext)}；" +
                       "页面重渲染/切帧/换页后编号作废）。请重新调用 snapshot_interactive 取新编号。" +
                       FrameFailureHint();

            // ── 作用域守卫：与 SmartClick 的 auto 语义保持一致（有可见弹窗时不得点背景）──
            bool forcePage = string.Equals(scope, "page", StringComparison.OrdinalIgnoreCase);
            bool forceDialog = string.Equals(scope, "dialog", StringComparison.OrdinalIgnoreCase);
            bool dialogVisible = !forcePage && await HasVisibleDialogAsync(token);
            if (forceDialog && !dialogVisible)
                return "[作用域错误]: 指定了 scope=dialog 但当前没有可见弹窗";

            var probe = await WithCancellationAsync(
                ContextEvaluateAsync("""
                (a) => {
                    const el = document.querySelector(a.sel);
                    if (!el) return '';
                    const DLG = '.el-dialog__wrapper,.el-dialog,[role=dialog],.ly-global-modal,.el-message-box';
                    const vis = (e) => {
                        const r = e.getBoundingClientRect();
                        const s = getComputedStyle(e);
                        return r.width > 0 && r.height > 0 && s.display !== 'none' && s.visibility !== 'hidden';
                    };
                    const dlg = el.closest(DLG);
                    const rawText = (el.innerText || el.value || '');
                    return JSON.stringify({
                        dlg: !!(dlg && vis(dlg)),
                        t: el.tagName.toLowerCase(),
                        x: (rawText || el.getAttribute('aria-label') || '').replace(/\s+/g, ' ').trim().slice(0, 28)
                    });
                }
                """, new { sel }),
                token);

            var pj = string.IsNullOrEmpty(probe) ? null : JsonConvert.DeserializeObject<JObject>(probe);
            bool inDialog = pj?.Value<bool>("dlg") ?? false;
            string tag = pj?.Value<string>("t") ?? "";
            string text = pj?.Value<string>("x") ?? "";
            string label = text.Length == 0 ? tag : $"{tag}「{text}」";

            if (dialogVisible && !inDialog)
                return $"[ClickByIndex] [已拦截]: 编号 {idx}（{label}）在弹窗外，当前有可见弹窗，" +
                       "auto 作用域下不点背景（确认要点背景请传 scope=page）";

            await WithFrameHealAsync(async () =>
            {
                await WithCancellationAsync(
                    ParseSelector(sel).ClickAsync(new() { Timeout = 8000 }),
                    token);
            }, token);

            await Task.Delay(500, token);

            string where = inDialog ? "弹窗内" : "页面上";
            LogService.Instance.AddLog("PlaywrightTools", $"按编号点击: #{idx} {label}（{where}）", "info");

            return $"{ContextTagWithUrl} [ClickByIndex] [点击成功]: #{idx} {label}" +
                   $"（{where}；编号已消费，继续操作请重新快照）";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"[ClickByIndex] [点击失败]: 编号 {idx} 点击被拒（{ex.Message}）。" +
                   $"目标被遮挡可改用 force_click / js_click，selector 传 [data-ts-idx='{idx}']。" +
                   FrameFailureHint();
        }
    }

    // ─────────────────────────────────────────────────────────────
    // ★ 2026-11-09 多页面接管 / 页面级滚动 / 等接口返回
    // 三条都来自工具层的实测缺口，不是照着 browser-use 抄：
    //   ① 工具层从没有 .Pages —— SUT 一旦 window.open（导出预览/报表打印），
    //      AI 还在旧页上点，选择器全对也点不动；
    //   ② 只有元素级 ScrollIntoViewIfNeeded —— el-table 虚拟滚动/无限加载时
    //      后续行根本没渲染，row=N 和编号都拿不到；
    //   ③ 全仓 0 处 WaitForResponse —— networkidle 兜不住「点了查询、结果还没回来」，
    //      这是用例最大的 flake 源（browser-use 自己也没有，属于反超点）。
    // ─────────────────────────────────────────────────────────────

    /// <summary>主页面（SetPage 注入的那一页）。切页只改 _page，不动它。</summary>
    private IPage? _mainPage;

    /// <summary>
    /// 当前是否停在主页面（供执行链收尾判断要不要切回；无 [Description] ⇒ 不导出为 AI 工具）。
    /// 注意：_page 为 null 时返回 true（无页面可切，"不需要收尾"语义）。
    /// </summary>
    public bool IsOnMainPage => _page == null || ReferenceEquals(_page, _mainPage);

    // ─────────────────────────────────────────────────────────────
    // ★ 2026-11-09 原生弹窗（alert / confirm / prompt）常驻处理
    // Playwright 在**没有注册 Dialog 处理器时会自动取消**所有原生弹窗。后果：
    //   点「删除」→ confirm「确定删除吗」→ 被自动取消 → 什么都没发生，
    //   但 SmartClick 返回"点击成功" ⇒ 假绿 + 后续断言全错，这类问题最难查。
    // 现在常驻处理器默认 accept，并把每次弹窗的 type/message 写日志（报告可回溯）；
    // 需要"点取消"的场景用 SetDialogPolicy("dismiss") 显式切换。
    // ─────────────────────────────────────────────────────────────
    private string _dialogPolicy = "accept";
    private string _dialogPromptText = "";
    private IPage? _dialogBoundPage;
    private int _dialogCount;

    private void BindDialogHandler()
    {
        if (_page == null) return;
        try
        {
            _page.Dialog += OnPageDialog;
            _dialogBoundPage = _page;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("PlaywrightTools", $"注册原生弹窗处理器失败：{ex.Message}", "warning");
        }
    }

    private void OnPageDialog(object? sender, IDialog dialog)
    {
        // 弹窗必须"当场"处理，否则页面会一直挂着不动（这才是真正的卡死来源）
        try
        {
            _dialogCount++;
            string type = dialog.Type;
            string message = dialog.Message ?? "";
            string policy = _dialogPolicy;

            LogService.Instance.AddLog("PlaywrightTools",
                $"[原生弹窗 #{_dialogCount}] type={type} message={message} → 策略={policy}", "warning");

            _ = Task.Run(async () =>
            {
                try
                {
                    if (string.Equals(policy, "dismiss", StringComparison.OrdinalIgnoreCase))
                        await dialog.DismissAsync();
                    else if (string.Equals(type, "prompt", StringComparison.OrdinalIgnoreCase)
                             && _dialogPromptText.Length > 0)
                        await dialog.AcceptAsync(_dialogPromptText);
                    else
                        await dialog.AcceptAsync();
                }
                catch { /* 弹窗可能已被页面自己关掉 */ }
            });
        }
        catch { }
    }

    [Description("设置原生浏览器弹窗（alert/confirm/prompt）的处理策略：默认 accept（点确定）。每次弹窗都会写日志")]
    public Task<string> SetDialogPolicy(
        [Description("accept=点确定（默认）/ dismiss=点取消")] string policy = "accept",
        [Description("prompt 弹窗要输入的文本，可留空")] string promptText = "")
    {
        _dialogPolicy = string.Equals(policy, "dismiss", StringComparison.OrdinalIgnoreCase) ? "dismiss" : "accept";
        _dialogPromptText = promptText ?? "";
        return Task.FromResult(
            $"[SetDialogPolicy] 已设为 {_dialogPolicy}" +
            (_dialogPromptText.Length > 0 ? $"（prompt 输入「{_dialogPromptText}」）" : "") +
            "。之后的原生弹窗按此处理，已发生的弹窗不受影响。");
    }

    [Description("列出所有页面/标签（含 window.open 弹出的新窗口），返回编号供 SwitchToPage 使用")]
    public async Task<string> ListPages(CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            // ★ 2026-12-06：聊天链没人推页 ⇒ 先要一次（否则永远报"没有可用的浏览器上下文"）
            var (listPage, listError) = await EnsurePageAsync(token);
            if (listPage is null) return $"[ListPages] [失败]: {listError}";

            var ctx = listPage.Context;
            if (ctx == null) return "[ListPages] [失败]: 当前没有可用的浏览器上下文";

            var pages = ctx.Pages;
            if (pages.Count == 0) return "[ListPages] 没有打开的页面";

            var sb = new StringBuilder();
            sb.AppendLine($"[ListPages] 共 {pages.Count} 个页面（0=主页面）：");
            for (int i = 0; i < pages.Count; i++)
            {
                var p = pages[i];
                string title = "";
                try { title = (await p.TitleAsync()).Trim(); } catch { }
                if (title.Length > 24) title = title[..24] + "…";

                string url = "";
                try { url = ShortUrl(p.Url); } catch { }

                string flag = ReferenceEquals(p, _page) ? "★当前" : "";
                if (ReferenceEquals(p, _mainPage)) flag += " 主页面";
                bool closed = false;
                try { closed = p.IsClosed; } catch { }
                if (closed) flag = "已关闭";

                sb.AppendLine($"{i}|{(title.Length == 0 ? "(无标题)" : title)}|{url}|{flag.Trim()}");
            }

            if (pages.Count == 1)
                sb.AppendLine("（只有一页：若刚点了会开新窗口的按钮，等 1~2 秒再列一次）");

            return sb.ToString().TrimEnd();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[ListPages] [失败]: {ex.Message}"; }
    }

    [Description("切换到指定页面/标签（编号来自 ListPages）。0=主页面。切换后所有工具都作用在新页面，直到切回")]
    public async Task<string> SwitchToPage(
        [Description("页面编号（ListPages 返回值），0=主页面")] int index,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            // ★ 2026-12-06：聊天链没人推页 ⇒ 先要一次
            var (switchPage, switchError) = await EnsurePageAsync(token);
            if (switchPage is null) return $"[SwitchToPage] [失败]: {switchError}";

            var ctx = switchPage.Context;
            if (ctx == null) return "[SwitchToPage] [失败]: 当前没有可用的浏览器上下文";

            var pages = ctx.Pages;
            if (pages.Count == 0) return "[SwitchToPage] 没有打开的页面";

            IPage target;
            if (index <= 0 && _mainPage != null) target = _mainPage;   // 0 恒回主页面
            else if (index >= 0 && index < pages.Count) target = pages[index];
            else return $"[SwitchToPage] [失败]: 页面编号 {index} 不存在（共 {pages.Count} 个，0 起；先 ListPages）";

            bool closed = false;
            try { closed = target.IsClosed; } catch { closed = true; }
            if (closed) return $"[SwitchToPage] [失败]: 页面 {index} 已关闭";

            bool changed = !ReferenceEquals(target, _page);
            if (changed)
            {
                _page = target;
                // ★ 换页面 ⇒ 帧上下文、编号快照全部作废。不清会拿着旧页的 iframe 和编号继续操作。
                _currentFrame = null;
                _currentFrameSelector = null;
                _currentFrameUrl = null;
                _snapshotContext = "";
            }

            try { await WithCancellationAsync(target.BringToFrontAsync(), token); } catch { }
            try { await WithCancellationAsync(target.WaitForLoadStateAsync(LoadState.DOMContentLoaded), token); }
            catch (OperationCanceledException) { throw; }
            catch { /* 加载态等不到不算失败：popup 常驻不完成 DOMContentLoaded */ }

            string title = "";
            try { title = (await target.TitleAsync()).Trim(); } catch { }
            string url = "";
            try { url = ShortUrl(target.Url); } catch { }

            LogService.Instance.AddLog("PlaywrightTools",
                $"切换页面: #{index}「{title}」{url}{(changed ? "" : "（本来就在这页）")}", "info");

            return $"[SwitchToPage] 已切换到 #{index}「{(title.Length == 0 ? "(无标题)" : title)}」{url}" +
                   (changed ? "；后续操作都作用在该页面" : "（未发生切换）");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[SwitchToPage] [失败]: {ex.Message}"; }
    }

    [Description("页面级滚动（滚最内层可滚动容器，不是单个元素）。虚拟表格/无限加载列表要取更多行时用")]
    public async Task<string> ScrollPage(
        [Description("方向：down/up/top/bottom，默认 down")] string direction = "down",
        [Description("滚动像素，默认 600（top/bottom 忽略此值）")] int pixels = 600,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            string dir = string.IsNullOrWhiteSpace(direction) ? "down" : direction.Trim().ToLowerInvariant();
            if (dir != "down" && dir != "up" && dir != "top" && dir != "bottom")
                return "[ScrollPage] [失败]: direction 只支持 down/up/top/bottom";
            int px = pixels == 0 ? 600 : Math.Abs(pixels);

            var raw = await WithCancellationAsync(
                ContextEvaluateAsync("""
                (a) => {
                    const doc = document.scrollingElement || document.documentElement;
                    const isScrollable = (el) => {
                        if (!el || el === doc || el.nodeType !== 1) return false;
                        const s = getComputedStyle(el);
                        if (!/(auto|scroll|overlay)/.test(s.overflowY)) return false;
                        return el.scrollHeight > el.clientHeight + 20;
                    };
                    // 从视口中心往上找最内层可滚动容器：Element/ly 后台常把滚动放在 .el-scrollbar__wrap
                    let target = null;
                    const hit = document.elementFromPoint((window.innerWidth || 0) / 2, (window.innerHeight || 0) / 2);
                    for (let el = hit; el && el !== document.body; el = el.parentElement) {
                        if (isScrollable(el)) { target = el; break; }
                    }
                    if (!target) target = doc;

                    const before = target.scrollTop;
                    if (a.dir === 'top') target.scrollTop = 0;
                    else if (a.dir === 'bottom') target.scrollTop = target.scrollHeight;
                    else target.scrollBy(0, a.dir === 'up' ? -a.px : a.px);
                    const after = target.scrollTop;
                    const max = target.scrollHeight - target.clientHeight;
                    // 容器描述要可复述：#id 优于 .class，都没有才退回标签名（"容器 div" 对 AI 没信息量）
                    const cls = target === doc ? 'window'
                              : (target.tagName.toLowerCase()
                                 + (target.id ? '#' + target.id
                                    : (target.className ? '.' + String(target.className).trim().split(/\s+/)[0] : '')));
                    return JSON.stringify({
                        d: cls,
                        before: Math.round(before),
                        after: Math.round(after),
                        max: Math.max(0, Math.round(max)),
                        moved: Math.round(after - before)
                    });
                }
                """, new { dir, px }),
                token);

            var jo = raw is null ? null : JsonConvert.DeserializeObject<JObject>(raw);
            if (jo == null) return "[ScrollPage] [失败]: 浏览器未返回滚动结果";

            string container = jo.Value<string>("d") ?? "window";
            int afterPos = jo.Value<int>("after");
            int maxPos = jo.Value<int>("max");
            int moved = jo.Value<int>("moved");
            int remain = Math.Max(0, maxPos - afterPos);

            if (moved == 0 && dir != "top" && dir != "bottom")
                return $"[ScrollPage] [未滚动]: 容器 {container} 已到{(dir == "up" ? "顶" : "底")}部" +
                       $"（{afterPos}/{maxPos}）。要更多数据请触发「加载更多」或换 target，别重复滚。";

            LogService.Instance.AddLog("PlaywrightTools",
                $"页面滚动: {dir} {px}px → 容器 {container} {afterPos}/{maxPos}", "info");

            return $"[ScrollPage] 已向{dir}滚动 {Math.Abs(moved)}px（容器 {container}：{afterPos}/{maxPos}，剩余 {remain}px）";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[ScrollPage] [失败]: {ex.Message}{FrameFailureHint()}"; }
    }

    [Description("等接口返回（断言前用）。推荐传 clickSelector：先挂监听再点击，避免响应早于监听的竞态")]
    public async Task<string> WaitForResponse(
        [Description("URL 匹配：子串或含 * 的通配符，如 /api/list 或 **/query*")] string urlPattern,
        [Description("先点击该选择器再等（推荐）。留空=不点击，只等已触发/即将触发的请求")] string clickSelector = "",
        [Description("超时毫秒，默认 15000")] int timeoutMs = 15000,
        [Description("只匹配该方法：GET/POST/PUT/DELETE，留空=不限")] string method = "",
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (_page == null) return "[WaitForResponse] [失败]: 页面未初始化";

            string pattern = (urlPattern ?? "").Trim();
            if (pattern.Length == 0) return "[WaitForResponse] [失败]: 需要 urlPattern（如 /api/list）";
            int ms = timeoutMs <= 0 ? 15000 : Math.Min(timeoutMs, 120000);
            string wantMethod = (method ?? "").Trim().ToUpperInvariant();

            // ★ 先挂监听再点击：反过来写必然漏掉「点完瞬间就返回」的接口（最常见的一种）
            var waitTask = _page.WaitForResponseAsync(resp =>
            {
                try
                {
                    if (wantMethod.Length > 0 &&
                        !string.Equals(resp.Request.Method, wantMethod, StringComparison.OrdinalIgnoreCase))
                        return false;
                    return MatchUrl(resp.Url, pattern);
                }
                catch { return false; }
            }, new PageWaitForResponseOptions { Timeout = ms });

            var sw = System.Diagnostics.Stopwatch.StartNew();

            if (!string.IsNullOrWhiteSpace(clickSelector))
            {
                string scoped = await ApplyActionScopeAsync(clickSelector.Trim(), null, null, "auto", token);
                if (scoped.StartsWith("[作用域错误]")) return scoped;

                await WithFrameHealAsync(async () =>
                {
                    await WithCancellationAsync(
                        ParseSelector(scoped).ClickAsync(new() { Timeout = 8000 }),
                        token);
                }, token);
            }

            var resp = await WithCancellationAsync((Task<IResponse>)waitTask, token);
            sw.Stop();

            string status = "";
            string method2 = "";
            string url2 = "";
            try
            {
                status = resp.Status.ToString();
                method2 = resp.Request.Method;
                url2 = ShortUrl(resp.Url);
            }
            catch { }

            string body;
            try
            {
                string txt = await WithCancellationAsync(resp.TextAsync(), token);
                body = txt.Length > 600 ? txt[..600] + "…（已截断）" : txt;
                if (body.Length == 0) body = "(空响应体)";
            }
            catch { body = "(响应体读取失败：重定向/二进制/流式接口)"; }

            LogService.Instance.AddLog("PlaywrightTools",
                $"等接口命中: {method2} {url2} {status}（{sw.ElapsedMilliseconds}ms）", "info");

            return $"[WaitForResponse] [命中] {status} {method2} {url2}（等待 {sw.ElapsedMilliseconds}ms）\n{body}";
        }
        catch (TimeoutException)
        {
            return $"[WaitForResponse] [超时]: {timeoutMs}ms 内没有匹配「{urlPattern}」的响应。" +
                   "可核对：① 接口是否真在点击后才发（先 ListPages 确认当前页）② URL 子串是否匹配" +
                   " ③ 需要通配符时写 * ④ 调大 timeoutMs";
        }
        catch (PlaywrightException pex) when (pex.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
        {
            return $"[WaitForResponse] [超时]: {timeoutMs}ms 内没有匹配「{urlPattern}」的响应（{pex.Message}）";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"[WaitForResponse] [失败]: {ex.Message}{FrameFailureHint()}"; }
    }

    /// <summary>URL 匹配：无 * 时按子串（忽略大小写），含 * 时转成 .* 正则（不锚定，便于 **/xxx* 写法）。</summary>
    private static bool MatchUrl(string? url, string pattern)
    {
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(pattern)) return false;
        if (!pattern.Contains('*')) return url.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        try
        {
            string rx = Regex.Escape(pattern).Replace("\\*", ".*");
            return Regex.IsMatch(url, rx, RegexOptions.IgnoreCase);
        }
        catch { return url.Contains(pattern.Replace("*", ""), StringComparison.OrdinalIgnoreCase); }
    }

    private static async Task<T> WithCancellationAsyncNew<T>(
        Task<T> task, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reg = token.Register(s =>
            ((TaskCompletionSource<bool>)s!).TrySetResult(true), tcs);

        if (await Task.WhenAny(task, tcs.Task) == tcs.Task)
        {
            token.ThrowIfCancellationRequested();
        }
        return await task;
    }

    private static async Task WithCancellationAsyncNew(
        Task task, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reg = token.Register(s =>
            ((TaskCompletionSource<bool>)s!).TrySetResult(true), tcs);

        if (await Task.WhenAny(task, tcs.Task) == tcs.Task)
        {
            token.ThrowIfCancellationRequested();
        }
        await task;
    }

    // ─────────────────────────────────────────────────────────────
    // ★ 2026-12-02：工具失败现场截图
    //
    //   旧实现（AgentMiddlewares.TryCaptureScreenshotAsync）建了目录、算了文件名，
    //   然后 `await Task.CompletedTask` —— **一张图都没截过**，还留着一行 TODO，异常全吞。
    //   于是"工具失败自动取证"从上线起就没生效，日志里也看不出来。
    //
    //   现在由这里真截：中间件是 static、拿不到实例，所以每次 SetPage 登记一个
    //   **弱引用**（不延长生命周期，浏览器换掉也不会吊着旧实例）。
    //   ★ 不能改成"只认 IPlaywrightTools 那个单例"：产品里有 5 处自己 new PlaywrightTools
    //     （TestRunViewModel / FlowBrowserAutomation / SutEvidenceCollector / BrowserCoDriveTools），
    //     DI 里那个单例根本不知道真实用例跑在哪一页上。
    // ─────────────────────────────────────────────────────────────

    private static readonly object _lastOwnerLock = new();
    private static WeakReference<PlaywrightTools>? _lastOwner;
    private static readonly Dictionary<string, DateTime> _failureShotAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>同一工具两次失败截图的最小间隔：批量失败时别刷出上百张同一页的图。</summary>
    private static readonly TimeSpan FailureShotInterval = TimeSpan.FromSeconds(60);

    private void RememberAsLastPageOwner()
    {
        lock (_lastOwnerLock) _lastOwner = new WeakReference<PlaywrightTools>(this);
    }

    /// <summary>
    /// 页面被摘掉（<c>SetPage(null)</c>）时撤销登记，但要**只撤自己的**：
    /// 两个实例并存时，A 关掉自己的页面不该让 B 失去取证能力。
    /// </summary>
    private void ForgetAsLastPageOwner()
    {
        lock (_lastOwnerLock)
        {
            if (_lastOwner is not null && _lastOwner.TryGetTarget(out var t) && ReferenceEquals(t, this))
                _lastOwner = null;
        }
    }

    /// <summary>
    /// 截一张"失败现场"，返回落盘路径；没有页面或截不出来返回 <c>null</c>。
    ///
    /// <para><b>什么时候不截</b>：① 从没 SetPage 过（纯文件 / 协议工具）；② 页面已关闭；
    /// ③ 用户已取消（停止后不需要现场，也不该再拖 5 秒）；④ 同名工具 60 秒内已截过。</para>
    ///
    /// <para><b>失败不静默</b>：截图失败记一条 warning。旧实现把异常吞光，结果是
    /// "以为有图、其实没有"——排障时两头空。</para>
    /// </summary>
    public static async Task<string?> TryCaptureFailureScreenshotAsync(
        string toolName, CancellationToken token = default)
    {
        if (token.IsCancellationRequested) return null;

        PlaywrightTools? owner;
        lock (_lastOwnerLock)
        {
            if (_lastOwner is null || !_lastOwner.TryGetTarget(out var target)) return null;
            owner = target;
        }

        return await CaptureFromOwnerAsync(owner, toolName, token);
    }

    /// <summary>
    /// 从<b>显式指定</b>的实例取证（不经进程级登记表）。
    ///
    /// <para><b>为什么要这个重载</b>：登记表是"最后一次 SetPage 的实例"，进程级静态。
    /// 测试里若用公共入口验"没有页面 ⇒ 返回 null"，结论取决于同一个类里别的用例
    /// 是否留下过活着的实例（弱引用未被 GC 回收就还查得到）⇒ 用例随执行顺序红绿。
    /// 显式 owner 把"取证的判定规则"与"找谁取证"拆开，规则可被确定性验证；
    /// 公共入口只剩一行解析，由 <c>WithOpenPage_WritesPngAndReturnsPath</c> 做端到端覆盖。</para>
    /// </summary>
    internal static async Task<string?> CaptureFromOwnerAsync(
        PlaywrightTools owner, string toolName, CancellationToken token = default)
    {
        if (token.IsCancellationRequested) return null;

        IPage? page;
        try
        {
            page = owner._page;
            if (page is null || page.IsClosed) return null;
        }
        catch
        {
            return null;   // 页面已被释放：当作"没有现场"，不建目录也不留空文件
        }

        var stem = SafeFileStem(toolName);
        lock (_lastOwnerLock)
        {
            var now = DateTime.UtcNow;
            if (_failureShotAt.TryGetValue(stem, out var last) && now - last < FailureShotInterval) return null;
            if (_failureShotAt.Count > 200) _failureShotAt.Clear();
            _failureShotAt[stem] = now;
        }

        try
        {
            // ★ 2026-12-02：同上，根级取证截图统一走 DataRoot.AgentScreenshots
            var dir = Core.Services.DataRoot.AgentScreenshots;
            Directory.CreateDirectory(dir);

            var file = Path.Combine(dir, $"fail_{stem}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");

            // 取证是尽力而为：给它自己的 5 秒，别把"失败返回"拖成第二个问题。
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await WithCancellationAsync(
                page.ScreenshotAsync(new PageScreenshotOptions { Path = file, FullPage = false, Timeout = 5000 }),
                cts.Token);

            return File.Exists(file) ? file : null;
        }
        catch (Exception ex)
        {
            try
            {
                LogService.Instance.AddLog("ToolCallMiddleware",
                    $"[失败截图] {toolName} 没截成功（{ex.GetType().Name}）: {ex.Message}", "warning");
            }
            catch { /* 日志本身失败就到此为止，绝不向上抛 */ }
            return null;
        }
    }

    /// <summary>工具名 → 安全文件名（只留字母数字，空则 tool，最长 40）。</summary>
    private static string SafeFileStem(string toolName)
    {
        var stem = new string((toolName ?? "").Where(char.IsLetterOrDigit).ToArray());
        if (stem.Length == 0) stem = "tool";
        return stem.Length > 40 ? stem[..40] : stem;
    }

}