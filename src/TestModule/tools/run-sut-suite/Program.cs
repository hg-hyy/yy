using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Agent.Providers;
using Agent.Services;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Core.Reporting;
using Newtonsoft.Json;
using Shared.Services;
using Core.Services;
using TestModule.ViewModels;
using Tools.Services;

namespace RunSutSuite;

// ════════════════════════════════════════════════════════════════════════════
// run-sut-suite — 用 TestStudio 自己的 Web 自动化测试链跑活体 SUT
//
//   走的是产品 TestRunView 的同一条执行链：
//     TestRunViewModel.RunAllCommand
//       → LoginService（登录 + 菜单扫描）
//       → PlaywrightTools.ExecuteToolAsync（真实工具分发）
//       → TestScriptWorkflow（ScriptRunner → ReviewGate → AiRepair → 人工端口）
//   浏览器 = TestStudio 自带的 WebView2（CDP 9222，由产品「功能测试」页启动），
//   本进程只负责把用例喂进去并回收结果，不另写任何 Playwright/CDP 脚本。
//
//   用法：
//     dotnet run --project src/TestModule/tools/run-sut-suite -- \
//        --url https://192.168.18.149/login --user <账号> --pass <口令> \
//        --cases cases --out report/sut-report.md
//
//   账号口令从环境变量 SUT_USER / SUT_PASS 读（**不入库**，铁律：录制产物不得含明文口令）。
//   退出码：0=全部通过  1=存在失败  2=环境问题（CDP 未就绪等）
// ════════════════════════════════════════════════════════════════════════════

internal static class Program
{
    private static int _exitCode;

    [STAThread]
    private static int Main(string[] args)
    {
        var opts = Options.Parse(args);

        Console.OutputEncoding = Encoding.UTF8;
        var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(stdout);

        Say($"目标：{opts.Url}");
        Say($"用例目录：{opts.CasesDir}");

        // ① 端点由谁提供：交给 BrowserEngineManager（配置成 moli 时这里会自动拉起进程）
        //    ★ 2026-11-18：旧实现只"等"不"起"，所以无人值守必须先有人手动打开「功能测试」页。
        //    --cdp-port 指向别的端口时跳过（尊重调用方的显式选择，不硬塞 9222）。
        if (opts.CdpPort == Core.Services.BrowserEngineManager.Port)
        {
            var engine = Core.Services.BrowserEngineManager.EnsureReadyAsync().GetAwaiter().GetResult();
            Say(engine.Ok ? $"✓ {engine.Message}" : $"✗ {engine.Message}");

            if (!engine.Ok) return 2;
        }

        // ② 再等端口真的应答（内置浏览器需要人先在界面上把它开起来）
        if (!WaitForCdpAsync(opts.CdpPort, opts.CdpTimeoutSec).GetAwaiter().GetResult())
        {
            Say($"✗ CDP {opts.CdpPort} 未就绪。");
            Say("  内置浏览器：请在 TestStudio 主界面左侧点击「功能测试」把调试端口开起来；");
            Say("  无头执行：把 TestStudio/logs/browser-engine.txt 的 engine 改成 moli 并填好 moliPath。");
            return 2;
        }
        Say($"✓ 浏览器已就绪（CDP {opts.CdpPort}）");
        opts.EngineLabel = DetectEngineLabel(opts.CdpPort);
        Say($"  执行引擎：{opts.EngineLabel}");

        // ② WPF Application + UI 线程（Prism ThreadOption.UIThread / WebView2 需要）
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                _exitCode = await RunAsync(opts);
            }
            catch (Exception ex)
            {
                Say("✗ 执行异常：" + ex);
                _exitCode = 1;
            }
            finally
            {
                // 收掉 3.4 为采集/探测按需拉起的引擎
                // （TestRunView 自己起的那个，它已在 OnRunAll 结束时回收过）
                ShutdownOwnedEngine();
                app.Dispatcher.InvokeShutdown();
            }
        });

        Dispatcher.Run();
        return _exitCode;
    }

    private static void Say(string msg) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");

    /// <summary>
    /// ★ A6：把 --by/--group 翻成产品的运行范围 + 对应过滤器。
    /// 用产品自己的 ApplyRunScope，保证"命令行怎么跑"与"UI 怎么跑"完全一致。
    /// </summary>
    private static void ApplyShardOptions(TestRunViewModel vm, Options opts)
    {
        if (string.IsNullOrWhiteSpace(opts.ShardBy)) return;

        switch (opts.ShardBy.Trim().ToLowerInvariant())
        {
            case "module":
            case "模块":
                vm.RunScope = "按功能模块（分片）";
                if (!string.IsNullOrWhiteSpace(opts.ShardGroup)) vm.ModuleFilter = opts.ShardGroup;
                break;

            case "priority":
            case "优先级":
                vm.RunScope = "按优先级（分片）";
                if (!string.IsNullOrWhiteSpace(opts.ShardGroup)) vm.PriorityFilter = opts.ShardGroup;
                break;

            case "tag":
            case "标签":
                vm.RunScope = "按标签（分片）";
                if (!string.IsNullOrWhiteSpace(opts.ShardGroup)) vm.TagFilter = opts.ShardGroup;
                break;

            default:
                Say($"⚠ 未知分片维度 --by {opts.ShardBy}（可用 module / priority / tag），按全部执行");
                return;
        }

        Say($"✓ 分片：{opts.ShardBy} = {opts.ShardGroup}");
    }

    /// <summary>读取需求条目清单（一行一条，# 开头为注释）；没有文件时返回空集合。</summary>
    private static List<string> LoadRequirements(string path)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return list;

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            list.Add(line);
        }
        Say($"✓ 需求清单 {list.Count} 条：{path}");
        return list;
    }

    private static async Task<bool> WaitForCdpAsync(int port, int timeoutSec)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var c = new TcpClient();
                await c.ConnectAsync("127.0.0.1", port);
                return true;
            }
            catch { }
            await Task.Delay(500);
        }
        return false;
    }

    /// <summary>
    /// 从「系统概览」页抓 SUT 版本串。**尽力而为**：任何一步失败都返回空串，绝不阻塞报告。
    ///
    /// <para>为什么单独探一次而不是复用执行结果：用例未必覆盖概览页，而版本串是每批报告的必填项。
    /// 概览页是唯一同时给出「产品名称 + 版本」的地方（网关与平台都是）。</para>
    /// </summary>
    private static async Task<string> ProbeSutVersionAsync(Options opts, TestBridgeProvider bridge)
    {
        try
        {
            using var pw = await Microsoft.Playwright.Playwright.CreateAsync();
            var browser = await pw.Chromium.ConnectOverCDPAsync($"http://127.0.0.1:{opts.CdpPort}");

            var page = browser.Contexts.SelectMany(c => c.Pages)
                            .FirstOrDefault(p => !p.Url.StartsWith("extension://") && !p.Url.Contains("background"));
            if (page is null) return "";

            var tools = new Agent.Tools.PlaywrightTools(
                new Agent.Services.PerfTestService(new Core.Models.PerformanceTestConfig()));
            tools.SetPage(page);
            await tools.GetMenuItemAsync(bridge, CancellationToken.None);

            var nav = await tools.QuickNavigate("系统概览", CancellationToken.None);
            if (nav.StartsWith("[快速导航失败]", StringComparison.Ordinal))
            {
                // 菜单名因站点而异：退回"当前页直接读"，能读到就赚到（不额外导航）
                var here = await tools.SmartGetText("body", token: CancellationToken.None);
                return ExtractVersion(here);
            }

            await Task.Delay(1_200);
            var text = await tools.SmartGetText("body", token: CancellationToken.None);
            return ExtractVersion(text);
        }
        catch (Exception ex)
        {
            Say($"  环境指纹探测失败（忽略）：{ex.Message}");
            return "";
        }
    }

    /// <summary>
    /// 取证基线落点。传 <c>auto</c> 时按 <c>report/evidence-&lt;host&gt;-&lt;版本&gt;</c> 生成。
    /// <para>为什么规则化：人工起名必然散落（实测已有 <c>evidence-gw136</c>、<c>v1</c>、临时目录三种），
    /// 而"哪份基线对应哪台机器哪个版本"恰恰是最需要一眼看出的信息。</para>
    /// </summary>
    internal static string ResolveEvidenceTarget(Options opts)
    {
        if (!opts.CollectEvidencePath.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return opts.CollectEvidencePath;

        string host = "sut";
        try { host = new Uri(opts.Url).Host.Replace('.', '-'); } catch { }

        var ver = string.IsNullOrWhiteSpace(opts.SutVersion)
            ? "ver-unknown"
            : opts.SutVersion.TrimStart('V', 'v');

        return Path.Combine("report", $"evidence-{host}-{ver}");
    }

    /// <summary>
    /// 找本机已有的、与被测站点匹配的取证基线（只读 <c>current.json</c>，不改动任何东西）。
    /// <para>匹配用 host 的<b>点换横线</b>形式（目录名 <c>evidence-192-168-18-136-V3.0.260612</c>），
    /// 找不到就返回空串，报告照实写"未绑定"。</para>
    /// </summary>
    internal static string FindExistingEvidence(Options opts)
    {
        try
        {
            // 两个基点都找：工作目录（跑批一般在工程目录）与产物目录（便携分发时基线跟着 exe）。
            var roots = new[]
            {
                Path.Combine(Environment.CurrentDirectory, "report"),
                Path.Combine(AppContext.BaseDirectory, "report"),
            }.Where(Directory.Exists).ToArray();
            if (roots.Length == 0) return "";

            string host = "";
            string hostTail = "";
            try
            {
                var h = new Uri(opts.Url).Host;
                host = h.Replace('.', '-');
                hostTail = h.Split('.').LastOrDefault() ?? "";
            }
            catch { }

            // 匹配两级：① 完整 host（evidence-192-168-18-136-…）② host 尾段（evidence-gw136）。
            // 尾段是为了兼容历史人工命名（实测已有 evidence-gw136 / evidence-platform 两种风格），
            // 否则老基线永远匹配不上，报告会一直写"未绑定"。
            var dirs = roots.SelectMany(r => Directory.GetDirectories(r, "evidence-*"))
                .Where(d =>
                {
                    var n = Path.GetFileName(d);
                    if (!string.IsNullOrEmpty(host) && n.Contains(host, StringComparison.Ordinal)) return true;
                    return !string.IsNullOrEmpty(hostTail) && n.Contains(hostTail, StringComparison.Ordinal);
                })
                .OrderByDescending(Directory.GetLastWriteTime)
                .ToList();
            if (dirs.Count == 0) return "";

            var dir = dirs[0];
            var curPath = Path.Combine(dir, "current.json");
            if (File.Exists(curPath))
            {
                var cur = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(curPath));
                int ver = (int?)cur["version"] ?? 0;
                string at = (string?)cur["collectedAt"] ?? "";
                // 基线里存的是 ISO 串，直接拼进报告会变成 10/29/2026 19:47:03（美式、难扫）
                if (DateTime.TryParse(at, out var dtAt)) at = dtAt.ToString("yyyy-MM-dd HH:mm");
                if (ver > 0)
                    return $"沿用 `{Path.GetFileName(dir)}` **v{ver}**"
                         + (string.IsNullOrEmpty(at) ? "" : $"（采集于 {at}）")
                         + " — 本次未重新取证";
            }
            return $"沿用 `{Path.GetFileName(dir)}` — 本次未重新取证";
        }
        catch { return ""; }
    }

    /// <summary>
    /// 从**已执行步骤的结果文本**里抽版本串（零成本、无需再连浏览器）。
    /// <para>依据：只要本批含「系统概览」类用例（如 OV-01），其 <c>get_text(body)</c> 的返回里
    /// 就带着「產品名稱 / 系統版本」，直接用即可 —— 不必为了一个版本号再登录一次。</para>
    /// </summary>
    internal static string ExtractVersionFromResults(IEnumerable<TestCaseItem> items)
    {
        foreach (var it in items)
        {
            foreach (var st in it.TestCaseSteps)
            {
                var v = ExtractVersion(st.ActualResult);
                if (!string.IsNullOrEmpty(v)) return v;
            }
        }
        return "";
    }

    /// <summary>
    /// 从页面正文抓版本串。优先取「版本」字样附近的值，其次取第一个 <c>Vx.y.z</c>。
    /// <para>实测该页写的是繁体「系統版本：」（SUT 是国产化/繁体混合文案），
    /// 所以只锚「版本」两字、不锚「系统」。</para>
    /// </summary>
    internal static string ExtractVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var near = System.Text.RegularExpressions.Regex.Match(
            text, @"(?:版本|Version)[^\dA-Za-z]{0,8}[Vv]?(\d+\.\d+\.\d+)");
        if (near.Success) return "V" + near.Groups[1].Value;

        var any = System.Text.RegularExpressions.Regex.Match(text, @"[Vv](\d+\.\d+\.\d+)");
        return any.Success ? "V" + any.Groups[1].Value : "";
    }

    /// <summary>实际引擎（探 <c>/json/version</c> 的 <c>Moli-Version</c>，不信配置声明）。</summary>
    internal static string DetectEngineLabel(int port)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var body = http.GetStringAsync($"http://127.0.0.1:{port}/json/version").GetAwaiter().GetResult();
            return body.Contains("Moli-Version", StringComparison.Ordinal)
                ? $"moli（无头，CDP {port}）"
                : $"Chromium 系内置浏览器（CDP {port}）";
        }
        catch { return $"未探测到（CDP {port}）"; }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 主流程
    // ════════════════════════════════════════════════════════════════════════
    private static async Task<int> RunAsync(Options opts)
    {
        // ── 1. 装配产品服务（全部用产品真实实现，只有 AI 与人工介入被替换） ──
        var ea = new EventAggregator();

        // 把产品自己的运行日志（含登录过程、菜单扫描表、每步执行结论）实时打到控制台
        LogService.Instance.Logs.CollectionChanged += (_, e) =>
        {
            if (e.NewItems == null) return;
            foreach (var item in e.NewItems)
            {
                if (item is Core.Models.LogModel lm)
                    Console.WriteLine($"  {lm.Timestamp} [{lm.LogType}] {lm.StepName} {lm.Message}");
            }
        };

        var documentService = new DocumentService(ea);
        var storage = new StorageService(new Lazy<IDocumentService>(() => documentService), ea);

        var bridge = new TestBridgeProvider();

        // ★ 无人值守：产物里没有 ChatAgent，失败步骤会先在指令桥上等满 60s 才回退人工面板。
        //   这里主动当"ChatAgent"：一旦有人工请求就立刻下发 SkipStep，失败即刻可见、零等待。
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    if (bridge.PendingHumanReview != null)
                    {
                        Console.WriteLine($"  [自动跳过] 步骤 {bridge.PendingHumanReview.Value.StepNumber} 失败，转人工");
                        await bridge.SendCommandAsync(new BridgeCommand
                        {
                            Type = BridgeCommandType.SkipStep,
                            Payload = "无人值守运行：自动跳过该步骤",
                        });

                        // ★ 命令是"排队"的：下一��步的 WaitForClearanceAsync 会消费到它，
                        //   把**下一步**也跳掉（实测：导航步被跳过 → 后续断言跑在错误页面）。
                        //   这里立刻把队列排空，避免溢出到下一步。
                        await bridge.ConsumeCommandsAsync(CancellationToken.None);
                        await Task.Delay(300);
                    }
                    else
                    {
                        await Task.Delay(150);
                    }
                }
                catch { await Task.Delay(500); }
            }
        });

        var vm = new TestRunViewModel(
            StudioContext.Instance,
            new NoAiAgentFactory(),        // 无 LLM 环境：AI 自愈不可用（失败如实上报）
            ea,
            storage,
            bridge,
            new PromptService(storage),
            new PerfTestService(new PerformanceTestConfig()),
            new LoginService());

        // ★ 站点适配配置（接新系统不用改代码）：登录选择器 / 菜单跳转方式 / 页面承载 / 菜单缓存键
        //
        // ★ 2026-11-18：**没指定 --site-profile 时也要加载工程自带的那份**。
        //   实测事故：漏传这个参数 ⇒ 回退到产品默认选择器 `input[placeholder='请输入登录名']`，
        //   而 moli 上该页面渲染英文（Please enter your username）⇒ 找不到登录表单 ⇒
        //   整批 5 条用例"全部步骤未执行"，报告只说"登录/前置阶段终止"，看不出是选择器问题。
        //   站点选择器必须与语言无关，这份 profile 就该跟着工程走。
        string profilePath = opts.SiteProfilePath;
        if (string.IsNullOrWhiteSpace(profilePath))
        {
            foreach (var cand in new[] { "sut136.json", Path.Combine(AppContext.BaseDirectory, "sut136.json") })
                if (File.Exists(cand)) { profilePath = cand; break; }
        }

        if (!string.IsNullOrWhiteSpace(profilePath) && File.Exists(profilePath))
        {
            var profile = Newtonsoft.Json.JsonConvert.DeserializeObject<Core.Models.SiteProfile>(
                File.ReadAllText(profilePath));
            if (profile != null)
            {
                Core.Models.SiteProfile.Current = profile;
                Say($"✓ 已加载站点配置：{profile.Name}（跳转={profile.JumpMode}，承载={profile.Carrier}）");
            }
        }

        // ★ 运行范围：断点续跑 / 分片（与运行视图同一套逻辑）
        if (!string.IsNullOrWhiteSpace(opts.RunScope)) vm.RunScope = opts.RunScope;
        if (!string.IsNullOrWhiteSpace(opts.ModuleFilter)) vm.ModuleFilter = opts.ModuleFilter;

        // ★ A6：--by module|priority|tag + --group <值> → 映射到同一套分片逻辑
        ApplyShardOptions(vm, opts);

        vm.Url = opts.Url;
        vm.UserName = opts.User;
        vm.PassWord = opts.Pass;

        // ★ 必须有一个"激活产品"：TestRunViewModel.OnRunAll 第一行就取 CurrentProductModel
        //   并写 RunCount，产品为空会 NRE（async void 吞掉 → 表现为"点了没反应"）。
        var product = new ProductModel
        {
            ProductName = opts.ProductName,
            ProductDescription = $"SUT {opts.Url}",
        };
        var version = new VersionModel { VersionNumber = opts.Version };
        product.ProductVersions.Add(version);
        StudioContext.Instance.SetActiveProduct(product, version);

        // ── 2. 装载用例（--cases 既可以是目录，也可以是单个文件） ──
        var files = Directory.Exists(opts.CasesDir)
            ? Directory.GetFiles(opts.CasesDir, "*.json").OrderBy(f => f).ToList()
            : (File.Exists(opts.CasesDir) ? new List<string> { opts.CasesDir } : new List<string>());

        if (files.Count == 0)
        {
            Say($"✗ 用例目录没有 *.json：{opts.CasesDir}");
            return 2;
        }

        var loaded = SuiteLoader.Load(files, out var skipped);
        foreach (var s in skipped) Say($"  跳过：{s}");

        Say($"✓ 装载用例 {loaded.Count} 条");

        foreach (var item in loaded)
        {
            vm.TestCaseItemQueue.Add(item);
            item.IsSelected = true;
        }

        // ── 3. 跑（TestRunView 的同一个命令） ──
        Say("▶ 开始执行（TestRunView 执行链：登录 → 菜单扫描 → 逐用例逐步骤）");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        vm.RunAllCommand.Execute();

        // OnRunAll 是 async void：轮询 IsRunning 等待结束
        while (vm.IsRunning)
        {
            await Task.Delay(300);
            if (sw.Elapsed > TimeSpan.FromSeconds(opts.CaseTimeoutSec))
            {
                Say("✗ 超过用例总超时，停止等待");
                vm.StopCommand.Execute();
                break;
            }
        }
        sw.Stop();

        Say($"■ 执行结束，耗时 {sw.Elapsed.TotalSeconds:F1}s");

        // ── 3.4 引擎可能已被回收：采集/探测前先确保端点可用 ──
        //   ★ moli 场景下 TestRunView 在 OnRunAll 结束时 Shutdown 掉自己起的引擎，
        //   此后 9222 必然不通（实测 `connect ECONNREFUSED 127.0.0.1:9222`），
        //   于是取证采集和版本探测全部失败，而日志只会说"采集失败"，看不出是引擎没了。
        //   这里按配置重新拉起；`engine=webview2` 时 EnsureReady 直接返回 true，行为不变。
        bool engineRestarted = false;
        if (!string.IsNullOrWhiteSpace(opts.CollectEvidencePath) || string.IsNullOrEmpty(opts.SutVersion))
        {
            var (engineOk, engineMsg) = await Core.Services.BrowserEngineManager
                .EnsureReadyAsync(CancellationToken.None).ConfigureAwait(false);
            engineRestarted = engineOk;
            if (!engineOk) Say($"  引擎重启失败，跳过采集/探测：{engineMsg}");
            else if (engineMsg.Contains("启动", StringComparison.Ordinal)) Say($"  {engineMsg}");
        }

        // ── 3.45 环境指纹：版本串 ──
        //   ★ 2026-11-18：报告必须能回答"这批结论对应哪台机器、哪个版本"。
        //   实测：文档基线是 192.168.18.149/V3.4.250124，用例实际跑在
        //   192.168.18.136/V3.0.260612 上，而基线机后来直接下线 —— 那批"实机校订"再也复现不了。
        //
        //   ★★ 取数顺序（踩过坑）：**先从执行结果里找**，再考虑连浏览器探测。
        //   因为 moli 由 TestRunView 在跑批结束时 Shutdown 掉，此时 9222 已经没了
        //   （实测：`connect ECONNREFUSED 127.0.0.1:9222`）⇒ 探测必然失败。
        //   而 OV-01「系统概览-设备信息区块」本来就读取了概览页正文，版本号就在里面，零成本。
        opts.SutVersion = ExtractVersionFromResults(loaded);
        if (string.IsNullOrEmpty(opts.SutVersion))
            opts.SutVersion = await ProbeSutVersionAsync(opts, bridge).ConfigureAwait(false);

        Say(string.IsNullOrEmpty(opts.SutVersion)
            ? "  环境指纹：版本串未采到（本批无用例读过概览页，且浏览器已回收），报告将标注「未采集」"
            : $"  环境指纹：SUT 版本 {opts.SutVersion}");

        // ★ 2026-12-02：**执行引擎版本也是判据**。docs/sut-gap-report 的 94.1% 是按 moli 1.1.26
        //   测的；版本不对，那组数字就不适用，而现象只是"用例莫名其妙失败"。
        if (Core.Services.BrowserEngineManager.Kind == Core.Services.BrowserEngineKind.Moli)
        {
            var moli = Core.Services.BrowserEngineManager.LastMoliVersion;
            Say(moli is null
                ? $"  环境指纹：moli 版本未探到（实测基准 {Core.Services.BrowserEngineManager.TestedMoliVersion}）"
                : $"  环境指纹：moli {moli}（实测基准 {Core.Services.BrowserEngineManager.TestedMoliVersion}）");
        }

        // ── 3.5 实机取证基线采集（用产品自己的 PlaywrightTools 走一遍菜单）──
        if (!string.IsNullOrWhiteSpace(opts.CollectEvidencePath))
        {
            try
            {
                using var pw = await Microsoft.Playwright.Playwright.CreateAsync();
                var browser = await pw.Chromium.ConnectOverCDPAsync($"http://127.0.0.1:{opts.CdpPort}");
                var page = browser.Contexts.SelectMany(c => c.Pages)
                              .FirstOrDefault(p => !p.Url.StartsWith("extension://") && !p.Url.Contains("background"))
                          ?? browser.Contexts[0].NewPageAsync().Result;

                var tools = new Agent.Tools.PlaywrightTools(new Agent.Services.PerfTestService(new Core.Models.PerformanceTestConfig()));
                tools.SetPage(page);

                var menus = await tools.GetMenuItemAsync(bridge, CancellationToken.None);
                Say($"  菜单 {bridge.NavigationMenu?.Count ?? 0} 项，开始取证…");

                var collector = new Agent.Services.SutEvidenceCollector(tools);
                var baseline = await collector.CollectAsync(
                    bridge.NavigationMenu ?? new List<Core.Models.MenuItem>(),
                    opts.Url, CancellationToken.None, 40,
                    p => Console.WriteLine($"    [取证] {p}"));

                // ★ 与 UserProfile UI 同一条路径：版本化存储（v1、v2… + current 指针）
                //   ★ 2026-11-18：路径支持 `auto` —— 按 `evidence-<host>-<版本>` 规则命名，
                //   否则每次都要人工想目录名，跨批次必然散落成 evidence-gw136 / evidence1 / tmp 三种。
                string evidenceTarget = ResolveEvidenceTarget(opts);
                string evidenceDir = evidenceTarget.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(Path.GetFullPath(evidenceTarget)) ?? evidenceTarget
                    : evidenceTarget;
                var (saved, baselineVersion) = Core.Reporting.EvidenceBaselineStore.SaveVersioned(evidenceDir, baseline);
                opts.EvidenceNote = $"本次新建 `{Path.GetFileName(evidenceDir)}` **v{baselineVersion}**（{baseline.Pages.Count} 页，指纹 {baseline.Hash}）";
                Say($"✓ 取证基线已保存：v{baselineVersion} → {saved}（{baseline.Pages.Count} 个页面，指纹 {baseline.Hash}）");
            }
            catch (Exception ex)
            {
                Say("✗ 取证基线采集失败：" + ex.Message);
            }
        }

        // ── 3.55 基线引用：让报告能回答「这批结论依据的是哪份基线」 ──
        //   没打算采集时也要写：目录里已有的基线就是判定依据，不写等于结论不可回溯。
        if (string.IsNullOrEmpty(opts.EvidenceNote))
            opts.EvidenceNote = FindExistingEvidence(opts);

        // ── 4. 收集结果 ──
        var report = SuiteReporter.Build(loaded, opts, vm.LastRunExecutedCount);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(opts.OutFile))!);
        File.WriteAllText(opts.OutFile, report.Markdown, new UTF8Encoding(false));
        File.WriteAllText(Path.ChangeExtension(opts.OutFile, ".json"), report.Json, new UTF8Encoding(false));

        // ── 4.5 标准报告（CI 消费面）：JUnit XML + HTML 摘要，含「需求↔用例」覆盖矩阵 ──
        try
        {
            var requirements = LoadRequirements(opts.RequirementsFile);
            var coverage = CoverageMatrix.Build(requirements, loaded);

            var junitPath = TestReportExporter.ExportJUnit(loaded, Path.ChangeExtension(opts.OutFile, ".junit.xml"),
                                                           $"{opts.ProductName} {opts.Version}".Trim(), opts.Url, coverage);
            var htmlPath = TestReportExporter.ExportHtml(loaded, Path.ChangeExtension(opts.OutFile, ".html"),
                                                         $"{opts.ProductName} {opts.Version}".Trim(), opts.Url,
                                                         opts.ProductName, opts.Version, coverage);

            Say($"✓ JUnit：{junitPath}");
            Say($"✓ HTML ：{htmlPath}");
            Say(coverage.Rows.Count == 0
                ? "  （用例未声明 covers，覆盖矩阵为空）"
                : $"  需求覆盖：{coverage.CoveredRequirements}/{coverage.TotalRequirements} 项"
                  + $"（{coverage.CoverageRate:P0}），未覆盖 {coverage.Uncovered.Count} 项");
        }
        catch (Exception ex)
        {
            Say("✗ 标准报告导出失败：" + ex.Message);
        }

        Console.WriteLine();
        Console.WriteLine(report.Markdown);

        Say($"报告已写入：{Path.GetFullPath(opts.OutFile)}");

        // ★ 全部步骤都没执行 = 环境/登录问题，绝不能按"通过/失败"报（退出码 2 单独区分）
        if (report.Steps > 0 && report.StepsNotRun == report.Steps)
        {
            Say("✗ 全部步骤未执行：执行链在登录/前置阶段终止（站点不可达 / 口令失效 / 浏览器未就绪）。");
            return 2;
        }

        return report.Failed == 0 && report.Total > 0 ? 0 : 1;
    }

    /// <summary>收掉本进程按需拉起的引擎（只收自己起的，别人起的复用不碰）。</summary>
    private static void ShutdownOwnedEngine()
    {
        try { Core.Services.BrowserEngineManager.Shutdown(); } catch { /* 回收失败不影响退出码 */ }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 替换件：AI 工厂（无 LLM）与人工介入（无人值守）
    // ════════════════════════════════════════════════════════════════════════
    private sealed class NoAiAgentFactory : IAgentFactory
    {
        public Task InitializeAsync() => Task.CompletedTask;
        public bool IsInitialized => false;

        private static IAgentService Unavailable() => throw new InvalidOperationException("本运行器未接入 LLM，AI 自愈不可用");

        public IAgentService CreateChatAgent(string name, string instructions, bool IsSkillsEnabled, bool IsMcpEnabled,
            List<string> filterTools = null, Func<string?> sessionIdProvider = null,
            bool autoApproveAllTools = false, ChatMode chatMode = ChatMode.Test,
            bool excludeApprovalRequiredTools = false, IToolApprovalBroker approvalBroker = null,
            string stableHistoryDbKey = null,
            // ★ 2026-12-09：接口新增 extraTools（AG-UI 前端工具）。桩必须跟着实现，
            //   否则这个跑批工具会一直编译不过 —— 它不在 slnx 里，-strict 门禁照不到。
            IEnumerable<object>? extraTools = null) => Unavailable();

        public IAgentService CreateTestAgent(string name, string instructions, IPlaywrightTools playwrightTools,
            ITestAgentContext? testContext = null) => Unavailable();

        public IAgentService CreateGeneralAgent(string name, string instructions, AiTaskType taskType = AiTaskType.General)
            => Unavailable();
    }

}
