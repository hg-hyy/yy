using System.Text.Json;
using Core.Models;
using Microsoft.Playwright;

namespace Agent.Services;

/// <summary>
/// 从被测页面采 Web Vitals（FCP / LCP / CLS / TBT / 最慢资源）。
///
/// <para><b>为什么不用 performance.getEntriesByType</b>：Chrome 里
/// <c>largest-contentful-paint</c>、<c>layout-shift</c>、<c>longtask</c> 都**没有** entries 表，
/// 只能拿 <c>PerformanceObserver</c>；加 <c>buffered: true</c> 才能补到"观察器建立之前"的记录。</para>
///
/// <para><b>为什么是"安装一次、之后只读取"</b>（2026-11-17 二次修正）：第一版每页都新建观察器、
/// 用 <c>buffered: true</c> 重放一遍全部历史条目，还调 <c>getEntriesByType('resource')</c> 把整份
/// 资源表物化成 JS 对象。SPA 主文档活几十分钟后这一步是 O(全部条目)，30 页重复 30 次 ——
/// 实测在 11.8G 内存的机器上跑到第 14 页就把浏览器进程熬死了（13 秒后本进程 OOM 崩溃）。
/// 现在观察器**一个文档只装一次**，状态有界（位移/长任务各留最近 200 条、资源只留最慢 8 条），
/// 每页读取是 O(200) 且不再重复物化历史。</para>
///
/// <para><b>为什么需要 baseline</b>：SPA 里同一个 document 会连测几十个菜单，
/// 状态是"应用启动以来"的累计值 —— 不设下界就会把启动时的 LCP 算到最后一个菜单头上。
/// 基线记 <c>performance.timeOrigin</c>：同文档 ⇒ 只取 <c>t &gt;= 基线 now</c>；
/// 换了文档（iframe 导航）⇒ timeOrigin 变了 ⇒ 取全篇。</para>
///
/// <para><b>失败不抛</b>：采集失败只能让"指标缺失"，绝不能让一次页面测量变成出错。</para>
/// </summary>
public static class PerfVitalsCollector
{
    /// <summary>单页状态上限：够覆盖一次页面加载，又不会随文档寿命无限增长。</summary>
    private const int StateCap = 200;

    private const string BaselineScript = """
        () => JSON.stringify({ timeOrigin: performance.timeOrigin, now: performance.now() })
        """;

    /// <summary>测量开始前取基线（cost &lt; 1ms）。返回 null 表示该帧不可访问 —— 调用方按"取全篇"处理。</summary>
    public static async Task<string?> CaptureBaselineAsync(IPage page, string? iframeName)
    {
        try
        {
            var frame = ResolveFrame(page, iframeName);
            return await frame.EvaluateAsync<string>(BaselineScript).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 页面就绪后采一次：先确保观察器已装（一个文档只装一次），再只读有界状态。
    /// 拿不到就返回 null，不影响本次记录。
    /// </summary>
    public static async Task<WebVitals?> CollectAsync(IPage page, string? iframeName, string? baselineJson)
    {
        try
        {
            var frame = ResolveFrame(page, iframeName);

            await frame.EvaluateAsync<bool>(InstallScript.Replace("CAP", StateCap.ToString()))
                .ConfigureAwait(false);

            var json = await frame
                .EvaluateAsync<string>(ReadScript, new object?[] { baselineJson })
                .ConfigureAwait(false);

            return Parse(json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把采集脚本的 JSON 解析成模型（public 以便单测直接验口径，不必起浏览器）。</summary>
    public static WebVitals? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var vitals = new WebVitals
            {
                FcpMs = Num(root, "fcp"),
                LcpMs = Num(root, "lcp"),
                LcpElement = Str(root, "lcpTag"),
                Cls = Num(root, "cls"),
                TbtMs = Num(root, "tbt"),
                DomContentLoadedMs = Num(root, "dcl"),
                LoadEventMs = Num(root, "load"),
            };

            if (root.TryGetProperty("slowest", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    vitals.SlowestResources.Add(new WebVitalResource
                    {
                        Name = Str(item, "name"),
                        Ms = Num(item, "ms"),
                    });
                }
            }

            return vitals;
        }
        catch
        {
            return null;
        }
    }

    private static IFrame ResolveFrame(IPage page, string? iframeName)
    {
        if (page is null) throw new InvalidOperationException("page 为空");

        if (!string.IsNullOrWhiteSpace(iframeName))
        {
            var frame = page.Frames.FirstOrDefault(f =>
                string.Equals(f.Name, iframeName, StringComparison.Ordinal));
            if (frame is not null) return frame;
        }

        return page.MainFrame;
    }

    private static double Num(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String => double.TryParse(v.GetString(), out var d) ? d : 0,
            _ => 0,
        };
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    /// <summary>
    /// 安装观察器（幂等）。一个文档只装一次，之后所有页面共享这份有界状态。
    /// <para><c>CAP</c> 会在 C# 侧替换成 <see cref="StateCap"/>。</para>
    /// </summary>
    private static readonly string InstallScript = """
        () => {
            try {
                const cap = CAP;
                if (window.__tsVitals && Math.abs(window.__tsVitals.timeOrigin - performance.timeOrigin) < 1)
                    return true;

                const st = {
                    timeOrigin: performance.timeOrigin,
                    fcpT: 0, lcpT: 0, lcpTag: '',
                    tasks: [], shifts: [], res: [], resCount: 0
                };
                window.__tsVitals = st;

                const on = (type, fn) => {
                    try {
                        const o = new PerformanceObserver(list => { try { fn(list.getEntries()); } catch (e) { } });
                        o.observe({ type: type, buffered: true });
                    } catch (e) { }
                };

                const pushBounded = (arr, item) => {
                    arr.push(item);
                    if (arr.length > cap) arr.splice(0, arr.length - cap);
                };

                on('paint', es => es.forEach(e => {
                    if (e.name === 'first-contentful-paint' && !st.fcpT) st.fcpT = e.startTime;
                }));

                on('largest-contentful-paint', es => es.forEach(e => {
                    if (e.startTime >= st.lcpT) {
                        st.lcpT = e.startTime;
                        st.lcpTag = e.element ? (e.element.tagName || '') : '';
                    }
                }));

                on('layout-shift', es => es.forEach(e => {
                    if (e.hadRecentInput) return;
                    pushBounded(st.shifts, { t: e.startTime, v: e.value });
                }));

                on('longtask', es => es.forEach(e => {
                    pushBounded(st.tasks, { t: e.startTime, d: e.duration });
                }));

                on('resource', es => {
                    st.resCount += es.length;
                    es.forEach(e => {
                        if (!(e.duration > 0)) return;
                        pushBounded(st.res, {
                            t: e.startTime,
                            n: String(e.name || '').split('?')[0].slice(-80),
                            ms: Math.round(e.duration)
                        });
                    });
                    // 只保留最慢的 8 条：慢资源要的是榜单，不是全量清单
                    if (st.res.length > 8) {
                        st.res.sort((a, b) => b.ms - a.ms);
                        st.res.length = 8;
                    }
                });

                return true;
            } catch (e) {
                return false;
            }
        }
        """;

    /// <summary>读取（只看有界状态，O(CAP)）。基线约定与 <see cref="CaptureBaselineAsync"/> 一致。</summary>
    private const string ReadScript = """
        (args) => {
            const baselineJson = (args && args.length > 0) ? args[0] : null;
            const out = { timeOrigin: performance.timeOrigin, now: performance.now(), fcp: 0, lcp: 0, lcpTag: '', cls: 0, tbt: 0, slowest: [], dcl: 0, load: 0 };

            try {
                const st = window.__tsVitals;
                if (!st) return JSON.stringify(out);

                let since = -1;
                try {
                    const b = baselineJson ? JSON.parse(baselineJson) : null;
                    if (b && Math.abs(b.timeOrigin - out.timeOrigin) < 1) since = b.now;
                } catch (e) { }

                const keep = t => since < 0 || t >= since;

                if (keep(st.fcpT)) out.fcp = st.fcpT;
                if (keep(st.lcpT)) { out.lcp = st.lcpT; out.lcpTag = st.lcpTag; }

                // CLS：1 秒间隔 / 5 秒上限的窗口化最大值（与官方口径近似）
                const shifts = (st.shifts || []).filter(s => keep(s.t)).sort((a, b) => a.t - b.t);
                let cls = 0, cur = 0, first = -1, last = -1;
                shifts.forEach(s => {
                    if (first < 0) { first = s.t; last = s.t; cur = s.v; }
                    else if (s.t - last < 1000 && s.t - first < 5000) { cur += s.v; last = s.t; }
                    else { cls = Math.max(cls, cur); first = s.t; last = s.t; cur = s.v; }
                });
                out.cls = Math.round(Math.max(cls, cur) * 10000) / 10000;

                // TBT：长任务超过 50ms 的部分之和
                let tbt = 0;
                (st.tasks || []).forEach(t => { if (keep(t.t) && t.d > 50) tbt += t.d - 50; });
                out.tbt = Math.round(tbt);

                out.slowest = (st.res || [])
                    .filter(r => keep(r.t))
                    .sort((a, b) => b.ms - a.ms)
                    .slice(0, 3)
                    .map(r => ({ name: r.n, ms: r.ms }));

                if (since < 0) {
                    try {
                        const nav = performance.getEntriesByType('navigation')[0];
                        if (nav) { out.dcl = nav.domContentLoadedEventEnd || 0; out.load = nav.loadEventEnd || 0; }
                    } catch (e) { }
                }
            } catch (e) { }

            return JSON.stringify(out);
        }
        """;
}
