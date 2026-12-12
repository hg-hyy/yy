// Web Vitals 采集脚本的口径校验（2026-11-17 第 2 步）
//
// 为什么用 Node 而不是单测:采集逻辑写在 Playwright 的 EvaluateAsync 字符串里,
// 主体是「PerformanceObserver + buffered 条目 + 基线过滤 + CLS 窗口化 + TBT 扣 50ms」.
// 把它整个搬进 C# 反而会分叉成两套口径,所以这里用假的 PerformanceObserver 直接跑那段 JS.
//
// 用法: node check.js   (退出码 0 = 全过)
const fs = require('fs');
const path = require('path');

const collectorPath = path.join(__dirname, '..', '..', '..', 'Agent', 'Services', 'PerfVitalsCollector.cs');

function extract(src, name) {
    const m = src.match(new RegExp(name + ' = """([\\s\\S]*?)"""'));
    if (!m) throw new Error('源码里找不到 ' + name);
    return m[1];
}

const cs = fs.readFileSync(collectorPath, 'utf8');
const installSrc = extract(cs, 'InstallScript').replace('CAP', '200');
const readSrc = extract(cs, 'ReadScript');
const baselineSrc = extract(cs, 'BaselineScript');

function stub(spec) {
    global.window = {};
    global.performance = {
        timeOrigin: spec.timeOrigin,
        now: () => spec.now,
        getEntriesByType: (t) => spec[t] || [],
    };
    global.PerformanceObserver = class {
        constructor(cb) { this.cb = cb; }
        observe(o) { this.cb({ getEntries: () => (spec[o.type] || []) }); }
        disconnect() { }
    };
}

// 安装观察器（一个文档一次），再读取（可传基线）
async function run(spec, baselineJson) {
    stub(spec);
    // eslint-disable-next-line no-eval
    const install = eval('(' + installSrc.trim() + ')');
    await install();
    // eslint-disable-next-line no-eval
    const read = eval('(' + readSrc.trim() + ')');
    return JSON.parse(await read([baselineJson]));
}

// 同文档增量：基线 now=4500，早于它的条目必须被丢掉
const sameDoc = {
    timeOrigin: 1000, now: 5000,
    paint: [
        { name: 'first-contentful-paint', startTime: 4800 },
        { name: 'first-paint', startTime: 4400 },
    ],
    'largest-contentful-paint': [
        { startTime: 4900, element: { tagName: 'IMG' } },
        { startTime: 4300, element: { tagName: 'DIV' } },
    ],
    'layout-shift': [
        { startTime: 4600, value: 0.1, hadRecentInput: false },
        { startTime: 4700, value: 0.05, hadRecentInput: false },
        { startTime: 4900, value: 0.5, hadRecentInput: true },
    ],
    longtask: [
        { startTime: 4600, duration: 120 },
        { startTime: 4700, duration: 40 },
    ],
    resource: [{ name: 'https://x/a.js?v=1', startTime: 4500, duration: 300 }],
    navigation: [{ domContentLoadedEventEnd: 400, loadEventEnd: 900 }],
};

// 新文档：timeOrigin 变了 ⇒ 取全篇（iframe 导航后就是这种）
const freshDoc = {
    timeOrigin: 2000, now: 3000,
    paint: [{ name: 'first-contentful-paint', startTime: 500 }],
    'largest-contentful-paint': [{ startTime: 900, element: { tagName: 'H1' } }],
    'layout-shift': [{ startTime: 1000, value: 0.02, hadRecentInput: false }],
    longtask: [],
    resource: [],
    navigation: [{ domContentLoadedEventEnd: 800, loadEventEnd: 1500 }],
};

(async () => {
    const checks = [];
    const check = (name, ok) => checks.push([name, !!ok]);

    const a = await run(sameDoc, JSON.stringify({ timeOrigin: 1000, now: 4500 }));
    check('同文档：FCP 只取基线之后的条目', a.fcp === 4800);
    check('同文档：LCP 只取基线之后的条目', a.lcp === 4900);
    check('同文档：LCP 带元素标签', a.lcpTag === 'IMG');
    check('CLS 忽略 hadRecentInput 且同窗累加', Math.abs(a.cls - 0.15) < 1e-9);
    check('TBT 扣掉 50ms 阈值', a.tbt === 70);
    check('慢资源去 query 且保留耗时', a.slowest.length === 1
        && a.slowest[0].ms === 300 && !a.slowest[0].name.includes('?'));
    check('增量场景不填导航时间（0 而不是假的 0ms 结论）', a.dcl === 0 && a.load === 0);

    const b = await run(freshDoc, JSON.stringify({ timeOrigin: 1000, now: 4500 }));
    check('新文档：取全篇 FCP', b.fcp === 500);
    check('新文档：取全篇 LCP', b.lcp === 900);
    check('新文档：填 DCL / load', b.dcl === 800 && b.load === 1500);

    const c = await run(freshDoc, null);
    check('无基线：退化为全篇', c.fcp === 500 && c.dcl === 800);

    const d = await run(freshDoc, '{坏');
    check('坏基线不抛、退化为全篇', d.fcp === 500);

    // 状态有界：让观察器真收 1000 条长任务，state 里必须只剩 CAP 条
    //（这正是不再随文档寿命无限增长、也不再拖死浏览器的原因）
    const flood = { timeOrigin: 3000, now: 9000, 'layout-shift': [], resource: [], longtask: [] };
    for (let i = 0; i < 1000; i++) flood.longtask.push({ startTime: i, duration: 60 });
    stub(flood);
    // eslint-disable-next-line no-eval
    const install2 = eval('(' + installSrc.trim() + ')');
    await install2();
    const st = global.window.__tsVitals;
    check('长任务状态被观察器截到 CAP 条（不再随文档寿命增长）', st.tasks.length === 200);
    check('资源状态只留最慢 8 条', st.res.length === 0);

    // 基线脚本本身：必须回 timeOrigin + now（缺 timeOrigin 就没法区分同文档/新文档）
    stub({ timeOrigin: 1234, now: 99 });
    const baseline = eval('(' + baselineSrc.trim() + ')');
    const parsed = JSON.parse(await baseline());
    check('基线脚本回 timeOrigin 与 now', parsed.timeOrigin === 1234 && parsed.now === 99);

    let fail = 0;
    for (const [name, ok] of checks) {
        if (!ok) fail++;
        console.log((ok ? 'PASS ' : 'FAIL ') + name);
    }
    console.log(`\n${checks.length - fail} PASS / ${fail} FAIL`);
    process.exit(fail === 0 ? 0 : 1);
})();
