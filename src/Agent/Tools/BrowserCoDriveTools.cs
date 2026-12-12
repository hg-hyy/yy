using System.ComponentModel;
using System.Reflection;
using Agent.Tools;
using Core.Models;
using Microsoft.Extensions.AI;

namespace Agent.Services;

/// <summary>
/// 「浏览器协同」工具（2026-11-19）：让聊天 Agent 直接操作**内置浏览器里的待测系统**，
/// 与用户协作 —— 用户说"点击右上角的新建按钮"，它就去点。
///
/// <para><b>为什么只给这几个、而且读/写分开</b>：内置浏览器是**用户正在看的那个窗口**，
/// 一次误点就是一次真实副作用。所以：</para>
/// <list type="bullet">
/// <item>读（列页/快照/读文本/截图）免审批 —— 它们不改变系统状态，问一句就能看；</item>
/// <item>写（打开菜单/点击/输入）走 <c>ApprovalRequiredAIFunction</c>，由审批策略决定要不要人点一下；</item>
/// <item>功能测试正在跑时**写操作直接拒绝**：两个客户端抢同一个页面会产出极难复现的假失败。</item>
/// </list>
///
/// <para><b>为什么不复用全套 Playwright 工具</b>：那 40+ 个 schema 会挤掉路由名额（上限 28），
/// 而协同场景真正需要的是"看一看、点一下、填一下"。需要精细操作时，用户可以让我切到功能测试。</para>
/// </summary>
public sealed class BrowserCoDriveTools
{
    private readonly BrowserCoDriveSession _session;
    private readonly Func<bool>? _isTestRunning;

    /// <summary>串行闸：两次点击同时进来会互相抢页面焦点。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    private PlaywrightTools? _tools;
    private BoundPage? _boundPage;

    /// <summary>包一层只是为了在换页时判断"是不是同一页"，不引入 Playwright 到签名里。</summary>
    private sealed record BoundPage(object Page);

    public BrowserCoDriveTools(BrowserCoDriveSession session, Func<bool>? isTestRunning = null)
    {
        _session = session;
        _isTestRunning = isTestRunning;
    }

    // ── 绑定 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 取一个可用的 <see cref="PlaywrightTools"/>（内部复用成熟实现：SmartClick/SnapshotInteractive 等）。
    /// <paramref name="write"/> = true 时先挡掉"测试正在跑"。
    /// </summary>
    private async Task<(PlaywrightTools? Tools, string? Error)> BindAsync(bool write)
    {
        if (write && _isTestRunning?.Invoke() == true)
        {
            return (null,
                "现在不能操作：功能测试正在占用同一个浏览器（两个客户端抢页面会互相打断）。"
                + "等它跑完，或先在「功能测试」页停止，再让我点。\n"
                + "（只读的查看不受影响：我仍然可以截图和读文本。）");
        }

        var (page, error) = await _session.GetPageAsync().ConfigureAwait(false);
        if (page is null) return (null, error);

        // ★★★ 2026-12-06：page 可能已经**关闭**（整页跳转 / 用户关页签），但对象引用没变
        //   ⇒ 下面那句 ReferenceEquals 不会触发重绑，结果是"每个操作都失败一次再靠 catch 自愈"。
        //   实测富岛平台：点一级菜单会整页跳转（/index/appframe?dt=239 → dt=244），
        //   iframe 同时被重建（radpFrame239 → radpFrame244，name/id 都变）。
        //   这里**自动重取一次**，把"跳转后的第一次操作"从失败变成成功；
        //   只重试一次，避免死循环。
        bool closed;
        try { closed = page.IsClosed; } catch { closed = true; }
        if (closed)
        {
            _session.Invalidate();
            _boundPage = null;
            _tools = null;   // 旧 page 上的工具实例作废，下面会重新 SetPage
            var (retry, retryErr) = await _session.GetPageAsync().ConfigureAwait(false);
            if (retry is null) return (null, retryErr);
            page = retry;
            try { if (page.IsClosed) return (null, "页面已关闭且无法重新获取，请确认浏览器里还有打开的页签。"); }
            catch { }
        }

        // 换页/重连后 frame 状态必须重置：留着旧 frame 等于对着已经消失的文档点击
        if (_boundPage is null || !ReferenceEquals(_boundPage.Page, page))
        {
            _tools ??= new PlaywrightTools(new PerfTestService(new PerformanceTestConfig()));
            _tools.SetPage(page);
            _boundPage = new BoundPage(page);
        }
        else
        {
            // 同一页也要刷新：页面可能整页重载过（SetPage 幂等，且会重挂弹窗处理器）
            _tools!.SetPage(page);
        }

        return (_tools, null);
    }

    private static string DescribePage(string url)
        => string.IsNullOrWhiteSpace(url) ? "（地址未知）" : url;

    // ── 读（免审批） ────────────────────────────────────────────────────────

    [Description("列出内置浏览器里打开的页面（地址 + 标题）。用户问「你现在看的是哪个页面」时用它。")]
    public async Task<string> BrowserPages()
    {
        var (page, error) = await _session.GetPageAsync();
        if (page is null) return error!;

        string title = "";
        try { title = await page.TitleAsync(); } catch { }

        _session.Invalidate();   // 下次重新挑页（用户可能刚切了页签）
        return $"当前操作页：{DescribePage(page.Url)}\n标题：{(string.IsNullOrWhiteSpace(title) ? "（无）" : title)}";
    }

    [Description("看当前页面上**可交互的元素**（按钮/输入框/链接），返回带编号的清单。" +
                 "点击前先调它拿编号，再用 BrowserClickIndex；用户说「右上角那个新建按钮」时也用它确认到底有几个候选。")]
    public async Task<string> BrowserSnapshot(
        [Description("范围：auto=有弹窗则只看弹窗（默认）/dialog=强制弹窗/page=强制整页")] string scope = "auto",
        [Description("只列文本包含该关键字的元素（如「新建」），留空=全部")] string contains = "",
        [Description("最多返回多少条，默认 60")] int max = 60)
    {
        await _gate.WaitAsync();
        try
        {
            var (tools, error) = await BindAsync(write: false);
            if (tools is null) return error!;

            return await tools.SnapshotInteractive(scope, contains, max);
        }
        catch (Exception ex)
        {
            _session.Invalidate();
            return $"读取页面结构失败：{ex.Message}（页面可能刚跳转，再试一次）";
        }
        finally { _gate.Release(); }
    }

    [Description("读页面上的文本（默认整页）。用于回答「这页显示了什么」「表格里第一行是什么」。" +
                 "注意：图表/canvas 里的数字读不到，那种情况用 BrowserScreenshot。")]
    public async Task<string> BrowserReadText(
        [Description("CSS 选择器，留空或 body = 整页文本")] string selector = "body",
        [Description("行号（0 起）：限定 .el-table__row 的第 N 行")] int? row = null,
        [Description("元素序号（0 起）")] int? index = null,
        [Description("范围：auto=有弹窗则限定弹窗（默认）/dialog/page")] string scope = "auto")
    {
        await _gate.WaitAsync();
        try
        {
            var (tools, error) = await BindAsync(write: false);
            if (tools is null) return error!;

            return await tools.SmartGetText(selector, row, index, scope);
        }
        catch (Exception ex)
        {
            _session.Invalidate();
            return $"读文本失败：{ex.Message}";
        }
        finally { _gate.Release(); }
    }

    [Description("给当前页面截图（用户说「截个图我看看」）。图片会存到产品目录下的 Screenshots，并返回路径。")]
    public async Task<string> BrowserScreenshot(
        [Description("文件名，如 页面.png；留空自动按时间命名")] string filename = "")
    {
        await _gate.WaitAsync();
        try
        {
            var (tools, error) = await BindAsync(write: false);
            if (tools is null) return error!;

            if (string.IsNullOrWhiteSpace(filename))
                filename = $"codrive_{DateTime.Now:HHmmss}.png";

            return await tools.SmartScreenshot(filename);
        }
        catch (Exception ex)
        {
            _session.Invalidate();
            return $"截图失败：{ex.Message}";
        }
        finally { _gate.Release(); }
    }

    // ── 写（需审批） ────────────────────────────────────────────────────────

    [Description("打开菜单/页面（按菜单名导航，和功能测试里的 quick_navigate 同一套实现）。" +
                 "用户说「打开设备管理」「进到报警页」时用它。")]
    public async Task<string> BrowserOpen(
        [Description("菜单名称或完整路径，如：设备管理→设备配置")] string menuName)
    {
        await _gate.WaitAsync();
        try
        {
            var (tools, error) = await BindAsync(write: true);
            if (tools is null) return error!;

            return await tools.QuickNavigate(menuName);
        }
        catch (Exception ex)
        {
            _session.Invalidate();
            return $"打开菜单失败：{ex.Message}";
        }
        finally { _gate.Release(); }
    }

    [Description("点击页面元素。**统一入口**：按 target 自动判断定位方式 —— " +
                 "纯数字 = 用 BrowserSnapshot 的编号；以 # . [ > 开头或 css: 前缀 = CSS 选择器；" +
                 "其余 = 按可见文字点。定位不准时先 BrowserSnapshot 看候选。")]
    public async Task<string> BrowserClick(
        [Description("目标：可见文字（如「新建」）、快照编号（如 7）、或选择器（css:#submit / #submit / .btn）")] string target,
        [Description("可选标签提示：button / a；不确定留空")] string tagHint = "",
        [Description("表格行号（0 起），用于行内按钮")] int? row = null,
        [Description("同范围内第 N 个（0 起）")] int? index = null,
        [Description("范围：auto=有弹窗则限定弹窗（默认）/dialog/page")] string scope = "auto")
    {
        await _gate.WaitAsync();
        try
        {
            var (tools, error) = await BindAsync(write: true);
            if (tools is null) return error!;

            var t = (target ?? "").Trim();
            if (t.Length == 0) return "错误：target 不能为空（文字 / 编号 / css:选择器）。";

            // ① 纯数字 → 快照编号（页面文字重复、按文字点不准时最可靠）
            if (int.TryParse(t, out var idx) && idx >= 0)
                return await tools.ClickByIndex(idx, scope);

            // ② 选择器 → CSS 直点。
            //    ★ 判据里排除中文：用户说"点击确定。"句末带句号，不能因为含 '.' 就当选择器。
            bool hasCjk = t.Any(c => c >= 0x4E00 && c <= 0x9FFF);
            var selector = t.StartsWith("css:", StringComparison.OrdinalIgnoreCase) ? t[4..].Trim() : t;
            bool looksLikeSelector = !hasCjk
                && (t.StartsWith("css:", StringComparison.OrdinalIgnoreCase)
                    || t.StartsWith("#") || t.StartsWith(".")
                    || t.Contains('[') || t.Contains('>'));

            if (looksLikeSelector)
                return await tools.SmartClick(selector, row, index, scope);

            // ③ 其余按可见文字
            var result = await tools.ClickByText(t, tagHint, row, index, scope);

            // ★★★ 2026-12-06：**自动穿透兜底**。
            //   实测富岛平台：一级菜单在主 frame、内容在 iframe，且点一级后 iframe 被重建
            //   （radpFrame239 → radpFrame244，name/id 都变）。模型不知道目标在哪一层，
            //   按当前绑定页找不到就以为"没有这个按钮"。
            //   这里不改 PlaywrightTools 的定位核心，只在"当前页找不到"时遍历所有 frame 再试一次 ——
            //   失败才穿透，成功路径的开销为零。
            if (LooksNotFound(result))
            {
                var hit = await ClickAcrossFramesAsync(tools, t, tagHint);
                if (hit is not null) return hit;
            }

            return result;
        }
        catch (Exception ex)
        {
            _session.Invalidate();
            return $"点击失败：{ex.Message}（先 BrowserSnapshot 确认元素还在）";
        }
        finally { _gate.Release(); }
    }

    /// <summary>结果是"没找到/超时/失败"这类可重试语义（穿透兜底的触发判据）。</summary>
    private static bool LooksNotFound(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("未找到", StringComparison.Ordinal)
            || text.Contains("找不到", StringComparison.Ordinal)
            || text.Contains("没有找到", StringComparison.Ordinal)
            || text.Contains("超时", StringComparison.Ordinal)
            || text.Contains("失败", StringComparison.Ordinal);
    }

    /// <summary>
    /// 遍历所有 frame（含嵌套）找目标并点击。返回 null = 全都没找到。
    /// <para>tagHint 给了就按标签约束（`button:has-text("查询")`），否则用 text= 引擎 ——
    /// 后者会在菜单和按钮之间选第一个可见的，正是"点错层"的来源，所以**能带 tag 就带**。</para>
    /// </summary>
    private static async Task<string?> ClickAcrossFramesAsync(PlaywrightTools tools, string target, string tagHint)
    {
        var page = tools._page;
        if (page is null) return null;

        var selector = string.IsNullOrWhiteSpace(tagHint)
            ? $"text={target}"
            : $"{tagHint.Trim()}:has-text(\"{target}\")";

        foreach (var frame in page.Frames)
        {
            try
            {
                var loc = frame.Locator(selector).First;
                if (await loc.CountAsync() == 0) continue;
                if (!await loc.IsVisibleAsync()) continue;
                await loc.ClickAsync(new() { Timeout = 5000 });
                return $"已点击「{target}」（穿透到 frame：{frame.Url}）";
            }
            catch
            {
                // 这一帧不行就试下一帧；帧可能在遍历过程中被 SUT 重建（detached）
            }
        }
        return null;
    }

    [Description("按**文字**点击按钮/链接（用户说「点击右上角的新建按钮」→ text=新建）。" +
                 "不确定页面长什么样时先调 BrowserSnapshot 看候选，再决定用文字还是编号点。")]
    public async Task<string> BrowserClickText(
        [Description("按钮上的文字，如「新建」「查询」「确定」")] string text,
        [Description("可选标签提示：button / a，不确定留空")] string tagHint = "",
        [Description("表格行号（0 起），用于行内按钮")] int? row = null,
        [Description("同范围内第 N 个（0 起）")] int? index = null,
        [Description("范围：auto=有弹窗则限定弹窗（默认）/dialog/page")] string scope = "auto")
    {
        await _gate.WaitAsync();
        try
        {
            var (tools, error) = await BindAsync(write: true);
            if (tools is null) return error!;

            return await tools.ClickByText(text, tagHint, row, index, scope);
        }
        catch (Exception ex)
        {
            _session.Invalidate();
            return $"点击失败：{ex.Message}（先 BrowserSnapshot 确认元素还在）";
        }
        finally { _gate.Release(); }
    }

    [Description("按 BrowserSnapshot 返回的**编号**点击元素（页面文字重复、按文字点不准时用它）。")]
    public async Task<string> BrowserClickIndex(
        [Description("snapshot 返回的编号，如 7")] int idx,
        [Description("范围：auto=有弹窗则只接受弹窗内目标（默认）/dialog/page")] string scope = "auto")
    {
        await _gate.WaitAsync();
        try
        {
            var (tools, error) = await BindAsync(write: true);
            if (tools is null) return error!;

            return await tools.ClickByIndex(idx, scope);
        }
        catch (Exception ex)
        {
            _session.Invalidate();
            return $"点击失败：{ex.Message}（编号可能已失效，重新 BrowserSnapshot）";
        }
        finally { _gate.Release(); }
    }

    [Description("在输入框里填内容（用户说「账号填 admin」）。" +
                 "target **优先用字段名/label**（如「名称」「客户端id」「登录名」），" +
                 "其次 placeholder:关键字 / label:标签 / CSS 选择器。" +
                 "匹配到多个输入框时会返回候选列表，不会盲选第一个。")]
    public async Task<string> BrowserType(
        [Description("输入框定位：placeholder:关键字 / label:标签 / CSS 选择器")] string selector,
        [Description("要输入的文本")] string text,
        [Description("表格行号（0 起），用于弹窗/表格内同构输入框")] int? row = null,
        [Description("同范围内第 N 个（0 起）")] int? index = null,
        [Description("范围：auto=有弹窗则限定弹窗（默认）/dialog/page")] string scope = "auto")
    {
        await _gate.WaitAsync();
        try
        {
            var (tools, error) = await BindAsync(write: true);
            if (tools is null) return error!;
            var page = tools._page;
            if (page is null) return "错误：没有可用的浏览器页面。";

            // ★★★ 2026-12-06：**先按 label 解析到唯一输入框**。
            //   实测"新建连接配置"弹窗：两个 input 都是 type=text、y 坐标相同，
            //   第一个的 placeholder 还是**格式提示**（"支持数字、字母、下划线、横杠、#"）而非字段名 ——
            //   模型按 placeholder 找必然落到"名称"那个框，于是两次输入都进了同一个框。
            //   而它们的 label 是"客户端id" / "名称"，**只有 label 能区分**。
            //   解析到多个候选时**返回候选列表**，让模型换更完整的字段名，绝不盲选第一个。
            var resolved = await ResolveInputAsync(page, selector);
            if (resolved.Ambiguous is not null) return resolved.Ambiguous;
            var css = resolved.Css ?? selector;

            var result = await tools.SmartType(css, text, row, index, scope);

            // ★ 2026-12-06：与 BrowserClick 同一条兜底 —— 当前页找不到输入框就穿透所有 frame。
            //   实测富岛平台的内容区在 iframe 里（「请输入标签点」「请选择采集源」都在那层）。
            if (LooksNotFound(result))
            {
                var hit = await TypeAcrossFramesAsync(tools, selector, text);
                if (hit is not null) return hit;
            }

            return result;
        }
        catch (Exception ex)
        {
            _session.Invalidate();
            return $"输入失败：{ex.Message}";
        }
        finally { _gate.Release(); }
    }

    [Description("选择下拉框（Element UI 的 el-select / 原生 select）：先点开下拉，再点选项。" +
                 "target 给下拉框的占位文字（如「请选择采集源」）、label:标签 或 CSS。")]
    public async Task<string> BrowserSelect(
        [Description("下拉框定位：占位文字 / label:标签 / CSS 选择器")] string target,
        [Description("要选的选项文字（包含匹配）")] string option,
        [Description("范围：auto=有弹窗则限定弹窗（默认）/dialog/page")] string scope = "auto")
    {
        await _gate.WaitAsync();
        try
        {
            var (tools, error) = await BindAsync(write: true);
            if (tools is null) return error!;
            var page = tools._page;
            if (page is null) return "错误：没有可用的浏览器页面。";

            var css = BuildInputSelector(target);
            if (css is null) return "错误：target 不能为空（占位文字 / label:标签 / CSS）。";

            // ★ 2026-12-06：下拉框可能在 iframe 里（实测富岛平台「请选择采集源」在 radpFrame244）。
            //   而且 Element UI 的弹层挂在**下拉框所在 frame 的 body 下**，
            //   所以"点开"和"点选项"必须在同一个 frame 里做，不能跨帧。
            foreach (var frame in page.Frames)
            {
                try
                {
                    // ★★★ 2026-12-06：**优先走 Vue 组件直设**（Element UI / Vue2 站点）。
                    //   实测：模拟点击在"连续操作两个下拉框"时必然串 —— 上一个弹层没关、
                    //   Escape 对 iframe 无效、容器内是 teleport 后的空模板、位置匹配也不稳。
                    //   而直接调 el-select 的 handleOptionSelect 不走 UI，三个问题一起消失：
                    //   实测连续设「质量 → 采集源 → 质量」，三个值各自保持、互不干扰。
                    //   非 Vue 站点拿不到实例时返回 null，自动回退到下面的模拟点击。
                    var byVue = await SelectByVueAsync(frame, target, option);
                    if (byVue is not null) return byVue;

                    var input = frame.Locator(css).First;
                    if (await input.CountAsync() == 0) continue;
                    if (!await input.IsVisibleAsync()) continue;

                    // ★ 2026-12-06 实测教训：el-select 的 input 点击是**切换**语义 ——
                    //   弹层已经展开时再点会收起。连续调用（先看选项再选）就会踩到，
                    //   表现为第二次"找不到弹层"。所以先看 aria-expanded，已展开就不点。
                    var expanded = await input.GetAttributeAsync("aria-expanded");
                    if (!string.Equals(expanded, "true", StringComparison.OrdinalIgnoreCase))
                        await input.ClickAsync(new() { Timeout = 5000 });
                    // 弹层是异步渲染的；等一小段比 networkidle 稳（后者在有长轮询的页面永不 idle）
                    await Task.Delay(400);

                    // ★★★ 2026-12-06 实测教训：Element UI 的**每个** el-select 都有自己的弹层，
                    //   全部挂在 body 下（未展开的是 display:none）。只按文字找 .el-select-dropdown__item
                    //   会命中**别的下拉框**的选项 —— 实测"请选择采集源"页面上同时存在
                    //   质量下拉的 All/Bad/Not_Exist 与分页的 50条/页，点错就改错了字段。
                    //   所以必须限定到**当前可见的那个弹层**。
                    var dropdown = frame.Locator(".el-select-dropdown:visible").First;
                    if (await dropdown.CountAsync() == 0)
                        dropdown = frame.Locator(".el-popper:visible").First;
                    if (await dropdown.CountAsync() == 0)
                        return $"已点开下拉框，但没看到弹层（frame: {frame.Url}）。可能不是 el-select，或弹层还没渲染。";

                    var opt = dropdown.Locator($".el-select-dropdown__item:has-text(\"{option}\")").First;
                    if (await opt.CountAsync() == 0)
                        opt = dropdown.Locator($"li:has-text(\"{option}\")").First;

                    if (await opt.CountAsync() == 0)
                    {
                        var all = await dropdown.Locator(".el-select-dropdown__item").AllTextContentsAsync();
                        return $"弹层里没有选项「{option}」。当前可选：{string.Join(" / ", all.Take(15))}";
                    }

                    await opt.ClickAsync(new() { Timeout = 5000 });
                    return $"已选择「{option}」（frame: {frame.Url}）";
                }
                catch
                {
                    // 这一帧不行就试下一帧；帧可能在遍历过程中被 SUT 重建
                }
            }

            return $"没找到下拉框（target: {target}）。先 BrowserSnapshot 看页面结构，或确认它在哪个 iframe 里。";
        }
        catch (Exception ex)
        {
            _session.Invalidate();
            return $"选择失败：{ex.Message}";
        }
        finally
        {
            // ★★★ 2026-12-06 实测教训：el-select 的弹层会**留在页面上**（选完/放弃都不自动收起）。
            //   下一个下拉框操作时，"全局可见弹层"就会命中上一个的选项 ——
            //   实测：先操作"请选择质量"，再操作"请选择采集源"，返回的却是质量的 All/Bad/…。
            //   所以这里统一按 Escape 收起，保证每次操作都从干净状态开始。
            try
            {
                var p = _tools?._page;
                if (p is not null) await p.Keyboard.PressAsync("Escape");
            }
            catch { }
            _gate.Release();
        }
    }

    /// <summary>
    /// 通过 Vue 组件实例直接设值（Element UI 的 el-select）。
    /// 返回 null = 该帧不是 Vue 下拉框 / 拿不到实例 ⇒ 调用方回退到模拟点击。
    ///
    /// <para><b>为什么优先走这条</b>：模拟点击有三个绕不开的坑（实测富岛平台）——
    /// 弹层 teleport 到 body、多个实例共用可见弹层、iframe 内 Escape 收不掉。
    /// 直接调 <c>handleOptionSelect</c> 不走 UI，连续操作互不干扰。</para>
    /// </summary>
    private static async Task<string?> SelectByVueAsync(Microsoft.Playwright.IFrame frame, string target, string option)
    {
        var ph = ExtractPlaceholder(target);
        if (ph is null) return null;   // 只有"按占位文字"才走这条（CSS 选择器无从对应 Vue 实例）

        try
        {
            var json = await frame.EvaluateAsync<System.Text.Json.JsonElement?>(
                @"([ph, label]) => {
                    // ★ 2026-12-06：placeholder 是**包含匹配**，而实测页面上有三个都含「请选择」的 input
                    //   （请选择采集源 / 请选择质量 / 请选择）。先按**精确相等**找，找不到再用包含，
                    //   这样 target=「请选择」命中泛 placeholder 那个，而不是第一个「请选择采集源」。
                    const all = Array.from(document.querySelectorAll('input'))
                        .filter(e => (e.placeholder || '').includes(ph));
                    if (!all.length) return null;
                    const el = all.find(e => (e.placeholder || '') === ph) || all[0];

                    // input 自身挂的是 el-input（没有 options），要向上找到 el-select。
                    // ★ Vue2 用 __vue__；Vue3 用 __vueParentComponent.proxy（没有 __vue__）。
                    let node = el, depth = 0, vm = null;
                    while (node && depth < 12) {
                        const v = node.__vue__ || (node.__vueParentComponent && node.__vueParentComponent.proxy);
                        if (v && Array.isArray(v.options)) { vm = v; break; }
                        node = node.parentElement; depth++;
                    }
                    if (!vm) return null;

                    const lbl = o => String(o.label ?? '').trim();
                    const opts = vm.options || [];
                    const opt = opts.find(o => lbl(o) === label) || opts.find(o => lbl(o).includes(label));
                    if (!opt) return { error: 'no-option', labels: opts.map(lbl).slice(0, 15) };

                    if (typeof vm.handleOptionSelect === 'function') vm.handleOptionSelect(opt);
                    else { vm.$emit('input', opt.value); vm.$emit('change', opt.value); }
                    return { ok: true, picked: lbl(opt) };
                }",
                new object[] { ph, option });

            if (json is null || json.Value.ValueKind == System.Text.Json.JsonValueKind.Null) return null;

            var root = json.Value;
            if (root.TryGetProperty("ok", out _))
            {
                var picked = root.TryGetProperty("picked", out var p) ? p.GetString() : option;
                return $"已选择「{picked}」（Vue 直设，frame: {frame.Url}）";
            }
            if (root.TryGetProperty("error", out _))
            {
                var labels = root.TryGetProperty("labels", out var l)
                    ? string.Join(" / ", l.EnumerateArray().Select(x => x.GetString()))
                    : "";
                return $"弹层里没有选项「{option}」。当前可选：{labels}";
            }
            return null;
        }
        catch
        {
            return null;   // 页面不是 Vue / 被 CSP 拦 / 实例已销毁 —— 都退回模拟点击
        }
    }

    /// <summary>从 target 里取出"占位文字"；CSS 选择器返回 null（不走 Vue 直设）。</summary>
    private static string? ExtractPlaceholder(string target)
    {
        var t = (target ?? "").Trim();
        if (t.Length == 0) return null;
        if (t.StartsWith("placeholder:", StringComparison.OrdinalIgnoreCase)) return t[12..].Trim();
        if (t.StartsWith("#") || t.StartsWith(".") || t.Contains('[') || t.Contains('>')) return null;
        return t;
    }

    /// <summary>
    /// 把裸文字（字段名）解析成**唯一输入框**的 CSS。
    ///
    /// <para><b>判据顺序</b>：label 精确 → label 包含 → placeholder 精确 → placeholder 包含（唯一）。
    /// label 优先是因为实测页面的 placeholder 经常是**格式提示**而不是字段名
    /// （"支持数字、字母、下划线、横杠、#"），按它找会落到隔壁字段。</para>
    ///
    /// <para>返回 <c>Ambiguous</c> 非空 = 匹配到多个候选，**不猜**，把候选交给模型选。
    /// 返回两者都为 null = 没解析到（或本来就是 CSS/带前缀语法），调用方走原逻辑。</para>
    /// </summary>
    private static async Task<(string? Css, string? Ambiguous)> ResolveInputAsync(Microsoft.Playwright.IPage page, string target)
    {
        var t = (target ?? "").Trim();
        if (t.Length == 0) return (null, "错误：target 不能为空。");

        // 已经是选择器或带前缀语法 → 交给 SmartType，不在这里解析
        if (t.StartsWith("#") || t.StartsWith(".") || t.Contains('[') || t.Contains('>')
            || t.StartsWith("placeholder:", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("label:", StringComparison.OrdinalIgnoreCase))
            return (null, null);

        foreach (var frame in page.Frames)
        {
            try
            {
                var json = await frame.EvaluateAsync<System.Text.Json.JsonElement?>(
                    @"([target]) => {
                        const vis = e => e.getClientRects().length > 0;
                        // 清掉上一次打的标记，避免累积
                        document.querySelectorAll('[data-ts-pick]').forEach(e => e.removeAttribute('data-ts-pick'));
                        const inputs = Array.from(document.querySelectorAll('input')).filter(vis);
                        const labelOf = e => {
                            const it = e.closest('.el-form-item');
                            const lb = it && it.querySelector('label');
                            return lb ? (lb.innerText || '').trim().replace(/\s+/g, ' ') : '';
                        };
                        const mark = el => { el.setAttribute('data-ts-pick', '1'); return 'input[data-ts-pick=""1""]'; };

                        let hit = inputs.find(e => labelOf(e) === target);
                        if (hit) return { css: mark(hit), by: 'label-exact', label: labelOf(hit) };
                        hit = inputs.find(e => labelOf(e).includes(target));
                        if (hit) return { css: mark(hit), by: 'label-contains', label: labelOf(hit) };
                        hit = inputs.find(e => (e.placeholder || '') === target);
                        if (hit) return { css: mark(hit), by: 'ph-exact', label: labelOf(hit) };
                        const cands = inputs.filter(e => (e.placeholder || '').includes(target));
                        if (cands.length === 1) return { css: mark(cands[0]), by: 'ph-contains', label: labelOf(cands[0]) };
                        if (cands.length > 1)
                            return { ambiguous: cands.map(e => ({ label: labelOf(e), ph: e.placeholder || '' })) };
                        return null;
                    }",
                    new object[] { t });

                if (json is null || json.Value.ValueKind == System.Text.Json.JsonValueKind.Null) continue;

                var root = json.Value;
                if (root.TryGetProperty("css", out var css))
                    return (css.GetString(), null);

                if (root.TryGetProperty("ambiguous", out var arr))
                {
                    var items = arr.EnumerateArray().Select(x =>
                        $"label「{x.GetProperty("label").GetString()}」/ placeholder「{x.GetProperty("ph").GetString()}」");
                    return (null,
                        $"「{t}」匹配到多个输入框：{string.Join("；", items)}。"
                        + "请用更完整的字段名（label），或直接给 CSS 选择器。");
                }
            }
            catch
            {
                // 这一帧不是输入框所在帧，继续
            }
        }

        return (null, null);
    }

    /// <summary>把"占位文字 / label:标签 / CSS"统一成 input 选择器；返回 null = 空输入。</summary>
    private static string? BuildInputSelector(string target)
    {
        var t = (target ?? "").Trim();
        if (t.Length == 0) return null;
        if (t.StartsWith("placeholder:", StringComparison.OrdinalIgnoreCase))
            return $"input[placeholder*=\"{t[12..].Trim()}\"]";
        if (t.StartsWith("label:", StringComparison.OrdinalIgnoreCase))
            return $"input[aria-label*=\"{t[6..].Trim()}\"]";
        if (t.StartsWith("#") || t.StartsWith(".") || t.Contains('[') || t.Contains('>'))
            return t;
        // 其余按占位文字（Element UI 的下拉框 input 一定带 placeholder）
        return $"input[placeholder*=\"{t}\"]";
    }

    /// <summary>遍历所有 frame 找输入框并填写；返回 null = 全都没找到。</summary>
    private static async Task<string?> TypeAcrossFramesAsync(PlaywrightTools tools, string selector, string text)
    {
        var page = tools._page;
        if (page is null) return null;

        var s = (selector ?? "").Trim();
        string css;
        if (s.StartsWith("placeholder:", StringComparison.OrdinalIgnoreCase))
            css = $"input[placeholder*=\"{s[12..].Trim()}\"]";
        else if (s.StartsWith("label:", StringComparison.OrdinalIgnoreCase))
            css = $"input[aria-label*=\"{s[6..].Trim()}\"]";
        else
            css = s;
        if (css.Length == 0) return null;

        foreach (var frame in page.Frames)
        {
            try
            {
                var loc = frame.Locator(css).First;
                if (await loc.CountAsync() == 0) continue;
                if (!await loc.IsVisibleAsync()) continue;
                await loc.FillAsync(text, new() { Timeout = 5000 });
                return $"已输入（穿透到 frame：{frame.Url}）";
            }
            catch
            {
                // 帧可能被 SUT 重建（detached），换下一帧
            }
        }
        return null;
    }

    // ── 定位上下文（免审批） ────────────────────────────────────────────────

    [Description("切换操作的目标框架：SUT 是三层 iframe（主页面 / 内容区），点错层会找不到元素。" +
                 "点击失败且提示「元素不在当前层」时用它。")]
    public async Task<string> BrowserSwitchFrame(
        [Description("iframe 定位：CSS 选择器 或 name=名称 / url=地址片段；留空则按 index")] string selector = "",
        [Description("可见 iframe 索引，从 0 开始")] int index = 0)
    {
        await _gate.WaitAsync();
        try
        {
            var (tools, error) = await BindAsync(write: false);
            if (tools is null) return error!;

            return await tools.SwitchToIframe(selector, index);
        }
        catch (Exception ex)
        {
            _session.Invalidate();
            return $"切换框架失败：{ex.Message}";
        }
        finally { _gate.Release(); }
    }

    /// <summary>装配用：读的免审批，写的由调用方包 <c>ApprovalRequiredAIFunction</c>。</summary>
    public IEnumerable<AIFunction> AsFunctions()
    {
        // ★ 用反射而不是逐条 AIFunctionFactory.Create(lambda)：
        //   这些方法都带**可选参数**，方法组转 Delegate 会歧义；MethodInfo 重载能正确
        //   生成"必填/可选"的 schema，和 Playwright 工具那套（DynamicToolProvider）一致。
        var exposed = GetType()
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(m => ExposedNames.Contains(m.Name, StringComparer.Ordinal))
            .Where(m => m.GetCustomAttribute<DescriptionAttribute>() is not null);

        foreach (var method in exposed)
            yield return AIFunctionFactory.Create(method, this);
    }

    /// <summary>对外暴露的方法名（反射的判据；新增工具必须同时加在这里与 <see cref="WriteToolNames"/>）。</summary>
    private static readonly string[] ExposedNames =
    [
        nameof(BrowserPages), nameof(BrowserSnapshot), nameof(BrowserReadText), nameof(BrowserScreenshot),
        nameof(BrowserSwitchFrame), nameof(BrowserOpen), nameof(BrowserClick), nameof(BrowserClickText),
        nameof(BrowserClickIndex), nameof(BrowserType), nameof(BrowserSelect),
    ];

    /// <summary>写操作的名字（装配期据此包审批）。判据与 <see cref="AsFunctions"/> 一一对应。</summary>
    public static IReadOnlySet<string> WriteToolNames { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(BrowserOpen), nameof(BrowserClick), nameof(BrowserClickText), nameof(BrowserClickIndex),
        nameof(BrowserType), nameof(BrowserSelect),
    };
}
