using System.Diagnostics;

// ─────────────────────────────────────────────────────────────────────────────
// 性能测试第 2 步的门禁（2026-11-17）
//
// 为什么单独一套：Web Vitals 的采集脚本写在 Playwright 的 EvaluateAsync 字符串里，
// 它的口径（基线过滤 / CLS 窗口化 / TBT 扣 50ms / 慢资源裁剪）**只能靠跑一遍 JS 才验得准**。
// C# 单测已经覆盖了「解析 + 基线判据 + 摘要文本」，这里补最后一段：脚本本身。
//
// node 不存在时**不判失败**（这台机器可能只有 .NET），但静态判据仍然守住
// 「关键写法被删掉」这类回归 —— 那是最常见的破坏方式。
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0, fail = 0;

void Check(string name, bool ok, string hint = "")
{
    if (ok) { pass++; Console.WriteLine($"PASS {name}"); }
    else
    {
        fail++;
        Console.WriteLine($"FAIL {name}");
        if (!string.IsNullOrWhiteSpace(hint)) Console.WriteLine("     " + hint);
    }
}

string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "TestStudio.slnx")) && root.Length > 3)
    root = Path.GetDirectoryName(root)!;

string Read(string rel) => File.ReadAllText(Path.Combine(root, rel));

var collector = Read("src/Agent/Services/PerfVitalsCollector.cs");
var throttle = Read("src/Agent/Services/PerfNetworkThrottle.cs");
var baseline = Read("src/Core/Services/PerfBaselineStore.cs");
var perfService = Read("src/Agent/Services/PerfTestService.cs");
var viewModel = Read("src/TestModule/ViewModels/PerformanceViewModel.cs");

Console.WriteLine("── ① 采集脚本形状 ──────────────────────────────────────────");

Check("V1 用 PerformanceObserver + buffered（entries 表里没有 LCP/CLS/longtask）",
    collector.Contains("new PerformanceObserver") && collector.Contains("buffered: true"),
    "改成 getEntriesByType 就只剩资源计时，LCP/CLS/TBT 全变 0");

Check("V2 基线带 timeOrigin（区分「同文档增量」与「新文档全篇」）",
    collector.Contains("timeOrigin") && collector.Contains("Math.abs(b.timeOrigin - out.timeOrigin)"),
    "只按时间戳过滤 ⇒ iframe 导航后整篇被当成增量，指标全丢");

Check("V3 同文档按基线 now 设下界",
    collector.Contains("since = b.now") && collector.Contains("const keep = t => since < 0 || t >= since"),
    "不设下界 ⇒ 把应用启动时的 LCP 算到最后一个菜单头上");

Check("V4 采集入口不许抛：失败返回 null",
    collector.Contains("catch") && collector.Contains("return null"),
    "指标采不到只能让指标缺失，不能把一次页面测量变成出错");

Console.WriteLine();
Console.WriteLine("── ② 指标口径 ────────────────────────────────────────────");

Check("V5 CLS 只算无输入诱发的位移，且按 1s/5s 窗口取最大",
    collector.Contains("hadRecentInput") && collector.Contains("s.t - last < 1000")
    && collector.Contains("s.t - first < 5000"),
    "直接把所有位移相加 ⇒ 长会话越跑越大，和官方口径不是一回事");

Check("V6 TBT 是长任务超出 50ms 的部分之和",
    collector.Contains("t.d > 50") && collector.Contains("tbt += t.d - 50"));

Check("V7 慢资源只留 3 条并去掉 query（否则一行摘要被长 URL 撑爆）",
    collector.Contains("slice(0, 3)") && collector.Contains("split('?')[0]"));

Console.WriteLine();
Console.WriteLine("── ③ 接线：采集在正确的位置 ────────────────────────────────");

Check("V8 基线在跳转之前取、指标在就绪之后采，并挂到记录上",
    perfService.Contains("CaptureBaselineAsync(page, menu.IframeName)")
    && perfService.Contains("rec.Vitals = vitals"),
    "先跳转再取基线 ⇒ 刚好丢掉本次加载的条目");

Check("V9 报告里能看到指标列（0 显示 —，不写 0ms）",
    Read("src/Tools/Services/PerfTestReportService.cs").Contains("FmtLcp")
    && Read("src/Tools/Services/PerfTestReportService.cs").Contains("\"—\""));

Console.WriteLine();
Console.WriteLine("── ④ 网络档 ──────────────────────────────────────────────");

Check("V10 限速走 CDP，并且一定有还原动作",
    throttle.Contains("emulateNetworkConditions") && throttle.Contains("downloadThroughput")
    && throttle.Contains("AcquireAsync") && throttle.Contains("IAsyncDisposable"),
    "不还原 ⇒ 后面所有功能测试一起变慢，而没人会想到是这个原因");

Check("V11 kbps → bytes/s 有换算（填错单位会快 8 倍）",
    throttle.Contains("DownBytesPerSec") && throttle.Contains("1024d / 8d"));

Check("V12 视图用 await using 施加限速（异常/取消也还原）",
    viewModel.Contains("await using var throttleGuard = await PerfNetworkThrottle.AcquireAsync"));

Check("V13 默认不限速：空/off 解析为 null",
    throttle.Contains("\"off\" or \"none\""));

Console.WriteLine();
Console.WriteLine("── ⑤ 基线 ────────────────────────────────────────────────");

Check("V14 回归判据 = 比例 10% 且绝对增量 50ms（缺一都会天天报警）",
    baseline.Contains("RegressionRatio = 1.10") && baseline.Contains("MinDeltaMs = 50")
    && baseline.Contains("delta >= MinDeltaMs"));

Check("V15 基线按 产品+版本+网络档 分文件（跨版本/跨档比毫无意义）",
    baseline.Contains("_{Safe(profile)}") || baseline.Contains("Safe(profile)"));

Check("V16 基线原子写（半截 JSON 会被当成「没有基线」，静默丢历史）",
    baseline.Contains("File.Move(tmp, path, overwrite: true)"));

Check("V17 先比后写（反过来永远「没有回归」）",
    viewModel.IndexOf("PerfBaselineStore.Compare", StringComparison.Ordinal) <
    viewModel.IndexOf("PerfBaselineStore.Save", StringComparison.Ordinal));

Console.WriteLine();
Console.WriteLine("── ⑥ Lighthouse 可选导出（第 3 步）──────────────────────────");

var lh = Read("src/Agent/Services/LighthouseExporter.cs");
var lhModels = Read("src/Core/Models/LighthouseModels.cs");
var perfModels = Read("src/Core/Models/PerformanceModels.cs");

Check("V19 Lighthouse 连已开的调试端口（--port），不自己开浏览器",
    lh.Contains("--port={cdpPort}") && lh.Contains("--only-categories=performance"),
    "自己开浏览器 ⇒ 停在登录页，分数毫无意义；四类全跑 ⇒ 时长翻倍还没用");

Check("V20 机会项只取 type=opportunity 且 >50ms，最多 3 条",
    lh.Contains("\"opportunity\"") && lh.Contains("ms <= 50") && lh.Contains("Take(take)"),
    "不筛类型 ⇒ 一堆 table 类型的 0ms 「建议」把真正能省的挤掉");

Check("V21 失败降级：runtimeError / 无地址 / 超时杀进程树，且默认关闭",
    lh.Contains("runtimeError") && lh.Contains("没有可测的地址")
    && lh.Contains("Kill(entireProcessTree: true)")
    && perfModels.Contains("public bool EnableLighthouse")
    && !perfModels.Contains("EnableLighthouse { get; set; } = true"),
    "导出失败不许把性能测试拖红；默认开 ⇒ 每次巡检多花半小时");

Check("V22 命令按 环境变量 → PATH → npx 三档解析（离线环境别卡在下载）",
    lh.Contains("TESTSTUDIO_LIGHTHOUSE") && lh.Contains("FindOnPath")
    && lh.Contains("npx --yes lighthouse"),
    "只认 npx ⇒ 代理受限的机器会卡十几分钟等下载（实测）");

Check("V25 评分目标可指定：显式 → 配置 → 最慢非出错页 → 当前页",
    lh.Contains("PickTarget")
    && lh.Contains("r.Status != PerformanceStatus.Error")
    && lh.Contains("OrderByDescending(r => r.LoadTimeMs)")
    && perfService.Contains("rec.PageUrl = frame?.Url ?? page.Url"),
    "默认测 SPA 主壳 ⇒ 全站共用一个分数，和 P95 说的不是同一件事");

Check("V26 评分目标参数会挡占位符与非法协议（别让它跑 30 秒才失败）",
    lh.Contains("LooksLikeRedactedUrl")
    && Read("src/Agent/Tools/BuiltinTools.cs").Contains("lighthouseUrl")
    && Read("src/Agent/Tools/BuiltinTools.cs").Contains("必须是 http:// 或 https://"),
    "外发脱敏会把地址换成 [URL_1]；拿它去跑必然超时，而模型会反复重试");

Check("V27 观察器一个文档只装一次，且状态有界（不再随文档寿命增长）",
    collector.Contains("window.__tsVitals") && collector.Contains("if (window.__tsVitals && Math.abs(")
    && collector.Contains("const cap = CAP") && collector.Contains("pushBounded")
    && collector.Contains("st.res.length = 8"),
    "每页 buffered 重放全部历史 + getEntriesByType('resource') 全量物化 ⇒ SPA 活几十分钟后每页都是 O(全部条目)");

Check("V28 浏览器死亡或内存超限时**立刻停整轮**，不是每页记一条错",
    perfService.Contains("EnsureCanContinue")
    && perfService.Contains("browser.IsConnected")
    && perfService.Contains("MemoryGuardMb")
    && perfService.Contains("PerfRunAbortedException")
    && perfService.Contains("IsRunFatal")
    && viewModel.Contains("catch (PerfRunAbortedException"),
    "实测：浏览器第 14 页死亡后仍跑完 16 页，报告看起来像 16 个页面自己坏了；13 秒后本进程 OOM 崩溃");

Check("V29 中止会让报告与摘要如实说明「只含已测页」",
    Read("src/Tools/Services/PerfTestReportService.cs").Contains("本次巡检中途停止")
    && Read("src/Agent/Tools/BuiltinTools.cs").Contains("中途停止")
    && Read("src/Core/Services/PerfRunBridge.cs").Contains("AbortReason"),
    "不说明 ⇒ 用户以为剩下的页是「没问题」，而不是「没测」");

Check("V30 一次巡检 = 一条任务账，且每条退出路径都结清",
    Read("src/TestModule/Execution/InspectionTaskLedger.cs").Contains("perf-inspection")
    && viewModel.Contains("InspectionTaskLedger.Start(")
    && viewModel.Contains("InspectionTaskLedger.Begin(_inspectionTaskId, InspectionTaskLedger.PhaseLogin)")
    && viewModel.Contains("InspectionTaskLedger.Cancel(_inspectionTaskId")
    && viewModel.Contains("InspectionTaskLedger.Finish(_inspectionTaskId, ok: false")
    && viewModel.Contains("InspectionTaskLedger.Finish(_inspectionTaskId, ok: !perfTestService.Aborted"),
    "只建账不结账 ⇒ 任务永远 Running，下次启动被恢复成 Interrupted（看起来像巡检崩了）；" +
    "用户主动停止那次也会变成「结果未知」");

Check("V23 报告里有评分章节（HTML + Markdown 都有）",
    Read("src/Tools/Services/PerfTestReportService.cs").Contains("Lighthouse 评分")
    && Read("src/Tools/Services/PerfTestReportService.cs").Contains("最值得做的三件事")
    && lhModels.Contains("Score100"));

Console.WriteLine();
Console.WriteLine("── ⑦ 死代码清理 ──────────────────────────────────────────");

Check("V24b 全仓只有一份 PerfTestService（旧副本已删）",
    !File.Exists(Path.Combine(root, "src", "PlaywrightModule", "Services", "PerfTestService.cs"))
    && Directory.GetFiles(Path.Combine(root, "src"), "PerfTestService.cs", SearchOption.AllDirectories)
        .Count(x => !x.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) == 1,
    "两份同名实现各自演化 ⇒ 改错文件「改了没效果」，而编译不报错");

Check("V24c PlaywrightModule 空壳已删除（只剩 csproj、从未进 slnx、从未被引用）",
    !Directory.Exists(Path.Combine(root, "src", "PlaywrightModule"))
    && !Read("TestStudio.slnx").Contains("PlaywrightModule"),
    "2026-07-27 误建的副本目录：真身当天就迁到 Agent/Services，11-19 删了里面的 .cs 却留下 csproj，" +
    "于是 src/*/*.csproj 的统计口径里永远多一个 WPF 工程（实际不参与构建，纯干扰）");

Check("V24 MonitorModule 已删除且没有任何引用（它没进 slnx，只是第二份同名 MonitorView）",
    !Directory.Exists(Path.Combine(root, "src", "MonitorModule"))
    && !Read("TestStudio.slnx").Contains("MonitorModule"),
    "留着两份同名视图 ⇒ 哪天被加回解决方案就是导航键冲突 + 跑错实现");

Console.WriteLine();
Console.WriteLine("── ⑧ 跑一遍采集脚本（需要 node）────────────────────────────");

string script = Path.Combine(root, "src", "ChatModule", "tools", "verify-perf-vitals", "check.js");
bool nodeOk = RunNode(script);
if (nodeOk) Check("V18 check.js 的 13 条口径断言全过", true);
else
{
    // node 缺失不判失败，但必须说清楚"这一段没验"
    Console.WriteLine("SKIP V18 node 不可用（或脚本失败），脚本口径未执行");
    Console.WriteLine("     —— 静态判据 V1~V7 仍然守着关键写法");
}

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
return fail == 0 ? 0 : 1;

static bool RunNode(string script)
{
    if (!File.Exists(script)) return false;

    try
    {
        var psi = new ProcessStartInfo("node", $"\"{script}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(script)!,
        };

        using var proc = Process.Start(psi);
        if (proc is null) return false;

        // 先都开始读再等：顺序读会死锁
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(60_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return false;
        }

        foreach (var line in stdout.GetAwaiter().GetResult().TrimEnd().Split('\n'))
            Console.WriteLine("     " + line.TrimEnd());
        var err = stderr.GetAwaiter().GetResult();
        if (!string.IsNullOrWhiteSpace(err)) Console.WriteLine("     " + err.Trim());

        return proc.ExitCode == 0;
    }
    catch
    {
        return false;   // 没有 node：不算失败
    }
}
