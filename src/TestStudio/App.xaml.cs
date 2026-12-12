using Agent.Interfaces;
using Core.Helpers;
using Agent.Providers;
using Agent.Services;
using Agent.Tools;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LogModule.ViewModels;
using Newtonsoft.Json;
using Shared.Extensions;
using Shared.Services;
using Core.Services;
using System.IO;
using System.Windows;
using TestStudio.ViewModels;
using TestStudio.Views;
using Tools.Services;

namespace TestStudio;

public partial class App : PrismApplication
{
    protected override Window CreateShell()
    {
        return Container.Resolve<MainWindow>();
    }

        /// <summary>★ 2026-10-20：图片查看链路诊断日志（TestStudio\logs\teststudio-agent-debug.log）。</summary>
    private static readonly object _dbgLock = new();
    private static void DebugLog(string line)
    {
        Core.Helpers.AgentDebugLog.Write("App", line);
    }

    /// <summary>
    /// ★ 2026-10-20：把图片路由到 HtmlView 的内置 WebView2 打开（用户指定入口）。
    /// 两步走，顺序不能反：
    /// ① ContentRegion 导航到 HtmlView——保证视图实例已创建、构造函数里已订阅
    ///    <see cref="WebViewHtmlPdfEvent"/>；
    /// ② 在导航完成回调里发布文件路径事件——PubSubEvent 是一次性广播，
    ///    先于消费方发布即被静默丢弃（本仓铁律：请求方可能早于消费方）。
    /// 已弃用独立 ImageViewerDialog 弹窗：它自建 WebView2，且 vm.LoadPath() 早于
    /// 视图 Loaded 触发 PathLoaded（无订阅者即丢）→ 窗口打开但图片永远不渲染。
    /// </summary>
    private void OpenImageInHtmlView(string path)
    {
        var rm = Container.Resolve<IRegionManager>();
        if (!rm.Regions.ContainsRegionWithName("ContentRegion"))
            throw new InvalidOperationException("主窗口 ContentRegion 尚未就绪（EditorModule 未加载？）");

        rm.RequestNavigate("ContentRegion", "HtmlView", r =>
        {
            if (r.Exception != null || r.Success != true)
            {
                DebugLog($"[App] HtmlView 导航失败: {r.Exception?.Message ?? "Success=false"}");
                OpenWithSystemViewer(path);
                return;
            }
            Container.Resolve<IEventAggregator>().GetEvent<WebViewHtmlPdfEvent>().Publish(path);
            DebugLog("[App] 已发布 WebViewHtmlPdfEvent（HtmlView 渲染图片）");
        });
    }

    /// <summary>最后的兜底：用系统默认看图程序打开（Shell 关联）。</summary>
    private static void OpenWithSystemViewer(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
            { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ImageViewer", $"系统看图打开失败: {ex.Message}", "error");
        }
    }

protected override async void OnInitialized()
    {
        // 获取核心服务
        var storage = Container.Resolve<IStorageService>();
        var appContext = Container.Resolve<IStudioInterface>();

        var _ea = Container.Resolve<IEventAggregator>();

        // 1.隐藏主窗口
        if (MainWindow != null) MainWindow.Hide();

        // 只建 Workspaces 容器目录，不建任何具体工作空间的东西
        storage.EnsureAppRootDirectories(); 

        // 2. 显示启动页
        var startupWindow = new Startup();

        var startupVM = Container.Resolve<StartupViewModel>();

        startupWindow.DataContext = startupVM;

        // 3.订阅项目选择事件
        startupVM.ProductSelected += (recentProduct) =>
        {
            if (recentProduct != null)
            {
                // 核心：同步到系统的 ConfigModel
                AsyncAppConfig(_ea, storage, recentProduct);
            }
            else
            {
                // 如果没选产品，确保系统处于“未选中”状态
                appContext.SetActiveProduct(null, null);

                // 状态栏同步显示"未选择产品"
                _ea.GetEvent<ProductChangedEvent>().Publish("");
            }

            // 关闭启动页，显示主界面
            startupWindow.DialogResult = true;

            startupWindow.Close();
        };

        bool startupConfirmed;
        try
        {
            startupConfirmed = startupWindow.ShowDialog() == true;
        }
        catch (Exception ex)
        {
            // 走到这里说明字体/渲染在窗口创建阶段失败（自检与真正排版之间仍有空隙）。
            // 旧实现：异常冒到 DispatcherUnhandledException 被吞（e.Handled = true），
            // ShowDialog 不返回 ⇒ 主窗口永不显示、进程还活着 = 「双击没反应」。现在明确失败。
            WriteCrashLog("Startup.ShowDialog", ex);

            var detail = (ex as UnauthorizedAccessException) is not null
                ? Environment.NewLine + Environment.NewLine + "这是字体服务拒绝访问（DirectWrite 0x80070005），不是数据或项目问题。"
                : "";

            MessageBox.Show(
                "启动窗口无法创建，程序即将退出。" + detail +
                Environment.NewLine + Environment.NewLine +
                "请先启动 Windows Font Cache Service (FontCache)，再试一次。" +
                Environment.NewLine + Environment.NewLine +
                "证据已写入：" + Core.Helpers.AppLogFiles.PathOf("teststudio-crash.log"),
                "TestStudio 启动失败",
                MessageBoxButton.OK, MessageBoxImage.Error);

            Shutdown(1);
            return;
        }

        if (startupConfirmed)
        {
            // 用户选择了项目，显示主窗口
            if (MainWindow is MainWindow main)
            {
                // 1. 设置主窗口状态为最大化
                main.WindowState = WindowState.Maximized;

                main.Show();

                // 3. 激活窗口并置顶
                main.Activate();

                // 【关键修复】根据是否有产品来发布不同的初始化事件
                var currentProduct = appContext.CurrentProductModel;
                if (currentProduct != null)
                {
                    _ea.GetEvent<MessageEvent>().Publish("ProjectSelected");
                }
                else
                {
                    // 发布一个特定的“空项目”事件，或者干脆不发布，让 UI 保持初始状态
                    //_ea.GetEvent<MessageEvent>().Publish("NoProjectSelected");
                }
            }
        }
        else
        {
            // 用户直接关闭了启动页且没选项目，退出程序
            Current.Shutdown();
        }

        base.OnInitialized();

        // 主题
        var themeService = Container.Resolve<ThemeService>();

        var settingConfig = Path.Combine(storage.AppDataRoot, "settings.json");
        themeService.LoadTheme(settingConfig);

        // 托盘图标（< 10 ms）
        Container.Resolve<ITrayService>().Initialize();

        // 对话框辅助
        MessageBoxEx.Initialize(Container.Resolve<IDialogServiceEx>());
        // 2026-12-06：把 WPF 的提问弹窗注入 Agent（Agent 自身不再引用 Shared）
        Agent.Services.AgentFactory.DefaultAskPrompt ??= MessageBoxEx.ShowAskUserAsync;

        // ★ 2026-10-20：Agent（无头浏览器截图等产物）请求打开图片 →
        //   按产品要求统一走「HtmlView 内置的 webview」显示，不跳出到外部看图程序。
        Container.Resolve<IEventAggregator>().GetEvent<ShowImageEvent>()
            .Subscribe(path =>
            {
                DebugLog($"[App] 收到 ShowImageEvent: {path}");
                try
                {
                    OpenImageInHtmlView(path);
                }
                catch (Exception ex)
                {
                    DebugLog($"[App] ShowImage 异常: {ex.GetType().Name}: {ex.Message}");
                    LogService.Instance.AddLog("ImageViewer", $"HtmlView 打开图片失败，退化系统看图: {ex.Message}", "error");
                    OpenWithSystemViewer(path);
                }
            }, ThreadOption.UIThread, keepSubscriberReferenceAlive: true);

        // 先把主窗口显示出来——用户此时已能看到 UI
        (MainWindow as MainWindow)?.Show();

        var scheduler = Container.Resolve<ITaskSchedulerService>();
        scheduler.Start();

        // ★ 2026-12-03：产品内嵌 WebHost 已删——Web 入口统一由独立 TestStudio.AgentHost 提供
        //   （身份/配额/告警/诊断齐全、崩了不带走桌面、不与桌面抢 5280 端口）。
        //   产品仍作为「执行后端」监听命名管道：独立宿主没有执行器，网页「跑用例」转到这里执行。
        try { TestModule.Execution.ExecutionPipeServer.Start(); }
        catch (Exception ex) { LogService.Instance.AddLog("ExecServer", $"启动协同执行后端失败：{ex.Message}", "warning"); }

        // AgentFactory 通常涉及网络/磁盘 IO，放入后台线程
        _ = Task.Run(async () =>
        {
            try
            {
                await Container.Resolve<IAgentFactory>()
                               .InitializeAsync()
                               .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentFactory] {ex.Message}");
            }
        });

        //http服务
        _ = Task.Run(() =>
        {
            try
            {
                // 1. 从容器获取实例
                // Container.Resolve<HttpServerService>().Start();

                //Container.Resolve<WeChatCallbackServer>().Start();

                System.Diagnostics.Debug.WriteLine($"[HttpServer] 服务已启动");
            }
            catch (System.Net.HttpListenerException ex)
            {
                // 常见错误：权限不足。需要以管理员权限运行，或执行 netsh http add urlacl
                System.Diagnostics.Debug.WriteLine($"[HttpServer] 权限错误: {ex.Message}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[HttpServer] 启动失败: {ex.Message}");
            }
        });

        // 文件监听器（后台 FileSystemWatcher，非阻塞）
        themeService.WatchThemeFile(settingConfig);

        await Current.Dispatcher.InvokeAsync(() =>
        {
            var terminalVM = Container.Resolve<TerminalViewModel>();
            BuiltinTools.TerminalRunner = terminalVM.RunCommandForAgentAsync;

            // MindModule：把 Agent 生成的测试方案脑图接到脑图工作台
            if (Container.IsRegistered<global::MindModule.Services.ITestMindService>())
            {
                var testMind = Container.Resolve<global::MindModule.Services.ITestMindService>();
                BuiltinTools.TestMindGenerator = testMind.GenerateAndOpenAsync;
            }

            // MindModule：脑图工作台工具栏的「AI 生成」按钮 —— 复用生成服务里现成的
            // 「测试方案 → 思维导图」链路（读当前选中的测试方案文档）。
            if (Container.IsRegistered<Core.Interfaces.IGenerateService>() &&
                Container.IsRegistered<Core.Interfaces.IStudioInterface>())
            {
                var generator = Container.Resolve<Core.Interfaces.IGenerateService>();
                var studio = Container.Resolve<Core.Interfaces.IStudioInterface>();

                global::MindModule.Services.MindMapAiBridge.Runner = async () =>
                {
                    var context = studio.Selection.Clone();
                    if (context.TestPlan == null)
                        return "请先在左边资源管理器里选中一份「测试方案」，再点『AI 生成』。";

                    var result = await generator.GenerateMindmap(studio.CurrentProductModel, context);
                    return result.Message;
                };
            }

            // MindFlow：流程图 AI 生成 —— 用 AgentFactory 建一个流程图设计专用 Agent，
            // 输出 mermaid flowchart 语法，由前端 js/4.ai.js 解析渲染。
            if (Container.IsRegistered<Core.Interfaces.IAgentFactory>())
            {
                var agentFactory = Container.Resolve<Core.Interfaces.IAgentFactory>();

                global::MindModule.Services.MindFlowAiBridge.FlowchartRunner = async (contextText) =>
                {
                    var agent = agentFactory.CreateGeneralAgent(
                        "FlowchartDesigner", global::MindModule.Services.MindFlowAiBridge.FlowchartSystemPrompt);
                    return await agent.SendAsync(contextText);
                };

                // MindFlow：思维导图 AI 生成 —— 与流程图同一条路子，
                // 让 AI 弹窗能把结果**直接渲染到当前画布**（Markdown 大纲 → 前端 aiBuildMindMap）。
                global::MindModule.Services.MindFlowAiBridge.MindMapRunner = async (contextText) =>
                {
                    var agent = agentFactory.CreateGeneralAgent(
                        "MindMapDesigner", global::MindModule.Services.MindFlowAiBridge.MindMapSystemPrompt);
                    return await agent.SendAsync(contextText);
                };
            }
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

    }

    private void AsyncAppConfig(IEventAggregator _ea, IStorageService storage, RecentProductModel recentProduct)
    {

        var _appContext = Container.Resolve<IStudioInterface>();
        var product = storage.ActivateProduct(recentProduct);

        if (product != null)
        {
            // 成功激活
            _appContext.SetActiveProduct(product, product.ActiveVersionModel);

            string displayInfo = $"{product.ProductName} {product.ActiveVersionModel.VersionNumber}";
            _ea.GetEvent<ProductChangedEvent>().Publish(displayInfo);
            _ea.GetEvent<ProductEvent>().Publish();
        }
        else
        {
            // 激活失败的处理：清除当前上下文
            _appContext.SetActiveProduct(null, null);

            // 通知状态栏复位（与主窗口的 AsyncAppConfig 保持一致）
            _ea.GetEvent<ProductChangedEvent>().Publish("");

            MessageBox.Show("无法激活该项目，配置可能已被手动更改或删除。请尝试重新扫描工作空间。", "提示");
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // ★★★ 2026-12-07：`TestStudio.exe mcp add ...`（对齐 `claude mcp add`）。
        //   必须在**任何初始化之前**拦：装一个 MCP 服务器不需要 Prism 容器/工作区/字体自检，
        //   拦晚了要么弹主界面，要么因为没选工作区先报一堆错。
        //   产品是 WinExe，控制台不自动附加 —— 先 AttachConsole(父进程)，否则用户看不到任何输出。
        if (e.Args.Length > 0 && string.Equals(e.Args[0], "mcp", StringComparison.OrdinalIgnoreCase))
        {
            var attached = Core.Helpers.CliConsole.TryAttachToParent();
            var exit = Core.Services.McpCli.Run(e.Args[1..],
                Core.Helpers.CliConsole.Out, Core.Helpers.CliConsole.Error);

            // 没有父控制台时把结果落到日志，避免"双击/IDE 启动等于什么都没发生"
            if (!attached)
                Core.Helpers.CliConsole.WriteFallbackLog(
                    $"TestStudio.exe mcp {string.Join(' ', e.Args[1..])} → exit={exit}");

            // ★ 这里不能只 Shutdown：Prism 尚未初始化（base.OnStartup 没跑），
            //   默认 ShutdownMode=OnLastWindowClose 且一个窗口都没有时进程会挂着不退。
            //   CLI 子命令必须立刻带退出码结束，脚本才判得出成败。
            Environment.Exit(exit);
            return;
        }

        // ★★★ 2026-12-06：把 UI 线程的同步上下文交给日志服务。
        //   日志大量来自后台线程，而后台线程的 SynchronizationContext.Current 是 null ——
        //   必须在这里**捕获一次**存起来，后台线程才能投递回 UI 线程。
        //   （这是 Application.Current.Dispatcher 原本在做的事，换成通用上下文后要显式交接。）
        //   不设 = 无 UI 线程（单元测试 / 服务端 / 未来的 TUI），日志直接执行。
        //   ★ fallback：OnStartup 阶段 Current 理论上已由 Dispatcher 设好；万一为 null，
        //     用 DispatcherSynchronizationContext 兜底 —— 否则后台线程会直接改 ObservableCollection 而抛跨线程异常。
        Core.Services.LogService.UiContext =
            System.Threading.SynchronizationContext.Current
            ?? new System.Windows.Threading.DispatcherSynchronizationContext(
                   System.Windows.Threading.Dispatcher.CurrentDispatcher);

        // ★★★ 2026-11-30：数据根必须在**所有存储服务构造之前**定下来
        //   （StorageService / AgentService 在构造函数里就把路径算进字段了）。
        //   Prism 的 base.OnStartup 会走 Initialize → CreateShell，那时容器已经解析过
        //   StorageService，所以这一步必须放在最前面，连字体自检之前。
        InitializeDataRoot();

        // ★★★ 2026-11-14：字体子系统自检必须跑在 base.OnStartup 之前。
        //   Prism 的 base 会走 Initialize() → CreateShell()，那一步就会给 MainWindow
        //   建 HWND 并排版文本；字体不可用时会在那里抛
        //   UnauthorizedAccessException(0x80070005)（DirectWrite → GetFirstMatchingFont）。
        //   报障栈虽然停在 startupWindow.ShowDialog()，但本质上「首个窗口排版」就会炸，
        //   所以判定点要尽可能早：一次自检换掉一条 MS.Internal 的栈。
        var fontProbe = Shared.Services.FontEnvironmentProbe.Probe();
        if (!fontProbe.Ok)
        {
            Shared.Services.FontEnvironmentProbe.WriteToLog(fontProbe);

            // MessageBox 走 User32/GDI，不依赖 DirectWrite，此刻仍能显示
            MessageBox.Show(
                Shared.Services.FontEnvironmentProbe.BuildUserMessage(fontProbe),
                "TestStudio 启动失败：字体服务不可用",
                MessageBoxButton.OK, MessageBoxImage.Error);

            // 退出路径本身也要兜：此处 Prism 尚未初始化，Shutdown 万一再抛就真的没提示了
            try { Shutdown(1); } catch { Environment.Exit(1); }
            return;
        }

        base.OnStartup(e);

        // 初始化 LiveCharts 设置
        LiveCharts.Configure(config => config
            .AddSkiaSharp()
            .AddDefaultMappers()
            .UseDefaults()
        );

        // 序列化全局配置（保持不变）
        JsonConvert.DefaultSettings = () => new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
            StringEscapeHandling = StringEscapeHandling.Default,
            ObjectCreationHandling = ObjectCreationHandling.Replace,
            ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
            DateFormatString = "yyyy-MM-dd HH:mm:ss",
            Converters = { new Newtonsoft.Json.Converters.StringEnumConverter() }
        };

        // 注册崩溃兜底：确保托盘图标不残留
        RegisterCrashHandlers();
    }

    /// <summary>
    /// 解析数据根并把旧位置的用户数据一次性搬过来（2026-11-30，见 <c>docs/data-root-2026-11-30.md</c>）。
    ///
    /// <para><b>默认位置</b>：<c>%USERPROFILE%\TestStudio</c>（本机即 <c>C:\Users\Administrator\TestStudio</c>）。
    /// 以前默认是 <c>&lt;exe&gt;\TestStudio</c>，也就是埋在
    /// <c>src\TestStudio\bin\Debug\net10.0-windows…\TestStudio</c> 里 —— 用户找不到，
    /// 重建不保护，产品运行时还锁住输出目录（MSB3027）。</para>
    ///
    /// <para><b>覆盖顺序</b>：命令行 <c>--data-root &lt;dir&gt;</c> → 环境变量
    /// <c>TESTSTUDIO_DATA_ROOT</c> → 便携标记 <c>portable.txt</c>（放 exe 旁，数据仍跟随程序目录）
    /// → 用户目录。</para>
    ///
    /// <para><b>迁移只做一次且只复制</b>：目标已存在 <c>config.json</c> 或 <c>chat_history.db</c> 就整体跳过；
    /// 旧目录原样保留，随时可回退（删掉新目录即可）。失败不阻断启动 —— 产品照常起，
    /// 明细写在 <c>&lt;数据根&gt;\logs\data-root-migration.log</c>。</para>
    /// </summary>
    private static void InitializeDataRoot()
    {
        Core.Services.DataRootMigrationReport report;
        try
        {
            var args = Environment.GetCommandLineArgs();
            for (var i = 1; i < args.Length; i++)
            {
                var arg = args[i];
                if (arg.Equals("--data-root", StringComparison.OrdinalIgnoreCase)
                    && i + 1 < args.Length && !args[i + 1].StartsWith("-", StringComparison.Ordinal))
                {
                    Core.Services.DataRoot.Override = args[i + 1];
                    break;
                }

                if (arg.StartsWith("--data-root=", StringComparison.OrdinalIgnoreCase))
                {
                    Core.Services.DataRoot.Override = arg["--data-root=".Length..];
                    break;
                }
            }

            // 判定 + 建目录 + 迁移：这一段失败才回退（回退＝旧行为，至少能打开产品）
            var target = Core.Services.DataRoot.Resolve();
            Directory.CreateDirectory(target);
            report = Core.Services.DataRootMigration.TryMigrate();
        }
        catch (Exception ex)
        {
            Core.Services.DataRoot.Override = Core.Services.DataRoot.InstallRoot;
            LogDataRootIssue($"初始化失败，已退回程序目录：{ex.Message}", "error");
            return;
        }

        // ★ 迁移结果必须留痕：用户按文档去新目录看，第一眼能看到"搬没搬、搬了多少、哪几项失败"。
        //   单独立出来做 try/catch —— 日志服务本身出问题绝不能把已经确定的数据根再改回去。
        LogDataRootIssue(report.Summary, report.Failures.Count > 0 ? "warning" : "info");

        // ★ 2026-12-08（G9 强化）：启动时清理文件历史（每个文件只留最近 10 个版本）。
        //   Prune 绝不抛，但还是单独 try/catch —— 启动路径上任何新东西都不能把产品带崩。
        //   只在真的删了东西时记一行，避免每次启动都刷日志。
        try
        {
            var removed = Core.Helpers.FileHistory.Prune();
            if (removed > 0)
                LogDataRootIssue($"文件历史清理：删除 {removed} 个过期版本（每个文件保留 10 个）。", "info");
        }
        catch { /* 清理失败不影响启动 */ }
    }

    /// <summary>写"数据根"日志；日志通道自身异常一律吞掉（不能影响启动路径的判定结果）。</summary>
    private static void LogDataRootIssue(string message, string level)
    {
        try { Core.Services.LogService.Instance.AddLog("数据根", message, level); }
        catch { /* 日志写不进去也要让产品起来 */ }
    }

    /// <summary>
    /// 无论何种原因退出，都强制清理托盘图标（防幽灵图标）
    /// </summary>
    private void RegisterCrashHandlers()
    {
        // ★ 2026-10-29：UI 线程未处理异常 —— 原来只 CleanupTray() 而**不设 e.Handled**，
        //   等于任何一处坏数据（例如盘上 `testCaseItemList: null` 引发的 NRE）都会
        //   直接带走整个进程。用户侧表现就是「点一下功能测试，窗口没了」。
        //   现在的策略：先落到崩溃日志（可追溯），再把异常标记为已处理，
        //   让页面停在原地（最坏是这块数据不显示），不再因为单条坏数据杀进程。
        DispatcherUnhandledException += (_, e) =>
        {
            WriteCrashLog("DispatcherUnhandledException", e.Exception);

            // 致命级别（OOM / StackOverflow 类）不吞，吞了也跑不动
            if (e.Exception is OutOfMemoryException or InsufficientExecutionStackException)
            {
                CleanupTray();
                return;
            }

            e.Handled = true;
        };

        // 非 UI 线程未处理异常：CLR 会立刻终止进程，兜不住，只能留证据
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            WriteCrashLog("AppDomain.UnhandledException", e.ExceptionObject as Exception);
            CleanupTray();
        };

        // 未观察的 Task 异常：不杀进程，但必须留痕（否则静默丢火）
        // ★ 2026-11-14：区分「预期的取消/中止」与真 bug。前者（SocketException 995）来自
        //   被提前放弃的连接/流 Task，是后台收尾，落盘留证但按 debug 记、不刷 ❎ 错误面板；
        //   其余一律照旧按 error 上报 —— 降噪绝不掩盖真实异常。
        //   根因已在 SosWireClient.ConnectTcp 用 ObserveFault 修掉，这里是第二层兜底。
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            var benign = Core.Services.UnobservedTaskPolicy.IsBenignCancellation(e.Exception);
            WriteCrashLog("UnobservedTaskException", e.Exception,
                benign ? "debug" : "error",
                benign ? "后台任务已取消（I/O 中止，非故障）" : null);
            e.SetObserved();
        };

        // 进程退出（TaskKill 等情况）
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupTray();
    }

    /// <summary>
    /// ★ 2026-10-29：崩溃日志落盘。写到 %TEMP%\teststudio-crash.log（追加），
    /// 同时进应用内日志面板——用户反馈"崩了"时能直接给出证据链。
    /// 自身绝不能再抛异常（崩溃处理路径里抛＝进程直接死）。
    /// </summary>
    private static void WriteCrashLog(string source, Exception? ex, string logLevel = "error", string? label = null)
    {
        var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}{Environment.NewLine}{ex}{Environment.NewLine}";
        try { DebugLog($"[Crash] {source}: {ex?.GetType().Name}: {ex?.Message}"); } catch { }
        try
        {
            // 无论级别都落盘：降噪只影响 UI 呈现，证据链一条不少
            Core.Helpers.AppLogFiles.AppendLine("teststudio-crash.log", text.TrimEnd());
        }
        catch { }
        try
        {
            var prefix = label ?? "未处理异常（已拦截，程序继续运行）";
            Core.Services.LogService.Instance.AddLog("App", $"{prefix}：{ex?.GetType().Name}: {ex?.Message}", logLevel);
        }
        catch { }
    }

    private void CleanupTray()
    {
        try
        {
            if (Container.IsRegistered<ITrayService>())
                (Container.Resolve<ITrayService>() as IDisposable)?.Dispose();
        }
        catch { /* 崩溃清理阶段，忽略二次异常 */ }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupTray();

        // 先停协同执行后端：还在等宿主请求的循环要退出，否则退出时会被它拖着
        try { TestModule.Execution.ExecutionPipeServer.Stop(); } catch { }

        try
        {
            LogService.Instance.FlushPendingToDisk();
            Core.Helpers.AppLogFiles.FlushAll();
        }
        catch { /* 退出阶段忽略日志异常 */ }

        if (Container.IsRegistered<IMcpService>())
        {
            var mcpService = Container.Resolve<IMcpService>();
            if (mcpService is IAsyncDisposable disposable)
                disposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        // ★ 2026-11-21：把登记表里所有 Agent 实例释放掉（WPF 面板 + 所有 Web 会话）。
        //   不依赖"容器退出时顺便回收"——那要看容器实现，漏了就是一批没关的客户端连接。
        try { Container.Resolve<Core.Interfaces.IHostedAgentService>().DisposeAll(); } catch { }

        base.OnExit(e);
    }

    protected override void RegisterTypes(IContainerRegistry containerRegistry)
    {

        // 注册单例
        containerRegistry.RegisterInstance<IStudioInterface>(StudioContext.Instance);
        containerRegistry.RegisterInstance<ILogService>(LogService.Instance);

        // 注册对话框
        containerRegistry.RegisterDialog<CustomDialog, CustomDialogViewModel>();
        containerRegistry.RegisterDialog<ToolApprovalDialog, ToolApprovalDialogViewModel>();
        // ★ 2026-11-14：Agent 向用户提问（user-questions 通道）
        containerRegistry.RegisterDialog<Views.AskUserDialog, AskUserDialogViewModel>();
        containerRegistry.RegisterDialog<ProductView, ProductViewModel>();
        containerRegistry.RegisterDialog<ApprovalView, ApprovalViewModel>();

        // 注册视图
        containerRegistry.RegisterForNavigation<CommandView, CommandViewModel>();
        containerRegistry.RegisterForNavigation<SettingView>();
        containerRegistry.RegisterForNavigation<AboutView>();
        containerRegistry.RegisterForNavigation<HelloView>();
        // ★ 2026-12-07（G5）：任务中心。桌面此前只有状态栏角标浮层，
        //   看不到 BackgroundJobService 的持久作业（<logs>/bgjobs/*/index.json）。
        containerRegistry.RegisterForNavigation<TasksView, TasksViewModel>();
        // ★ 2026-12-08（G9）：文件历史中心 —— 把自动留底/回退能力从聊天命令搬上桌面。
        //   ViewModel 构造函数注入 IDialogServiceEx（回退前必须确认），容器里已注册为单例。
        containerRegistry.RegisterForNavigation<FileHistoryView, FileHistoryViewModel>();
        containerRegistry.RegisterForNavigation<RenamePanel>();
        containerRegistry.RegisterForNavigation<Webview>();
        containerRegistry.RegisterForNavigation<DebugToolbar>();

        // 注册服务
        containerRegistry.RegisterSingleton<IAgentFactory, AgentFactory>();
        // ★ 2026-11-21：Agent 实例的宿主登记表 —— WPF 面板 / Web 入口各占一个 key，互不串历史
        containerRegistry.RegisterSingleton<IHostedAgentService, HostedAgentService>();
        // ★ 2026-12-02：控制台 /eval 的评测执行者（实现在 Agent 层；LogModule 不引用 Agent）
        // ★ 2026-12-09：判定器（LLM as judge）也接上。旧注册只 new 一个 EvalService，
        //   判定器永远拿不到 ⇒ 判定类指标恒为 NeedsJudge、指纹里 judge 恒为 none。
        //   这里把"怎么造判定器"留在组合根：Core 的 IAgentFactory 上没有 CreateEvalJudge
        //   （它的返回类型属于 Agent 层）。
        containerRegistry.RegisterSingleton<Core.Interfaces.IEvalService>(container =>
            new Agent.Eval.EvalService(
                () => (container.Resolve<Core.Interfaces.IAgentFactory>() as Agent.Services.AgentFactory)
                    ?.CreateEvalJudge("eval")));
        // ★ 2026-12-11：回放服务（把派发台账里的失败变成可重跑的题）。
        //   与 IEvalService 同构：接口在 Core、实现在 Agent，组合根负责装配。
        containerRegistry.RegisterSingleton<Core.Interfaces.IReplayService>(
            container => new Agent.Eval.ReplayService());
        containerRegistry.RegisterSingleton<ISosCommandService, SosCommandService>();
        containerRegistry.RegisterSingleton<ISosDbService, SosDbService>();
        containerRegistry.RegisterSingleton<ITestCaseTracker, InMemoryTestCaseTracker>();
        containerRegistry.RegisterSingleton<IBugTrackerService, BugTrackerService>();
        containerRegistry.RegisterSingleton<TestBridgeProvider>();

        containerRegistry.Register<IEngineStatusInterface>(c =>
        new EngineStatusService(c.Resolve<TestBridgeProvider>()));

        containerRegistry.RegisterSingleton<IPromptService, PromptService>();
        containerRegistry.RegisterSingleton<ISkillService, SkillService>();
        containerRegistry.RegisterSingleton<AgentRegistry>();
        containerRegistry.RegisterSingleton<IMcpService, McpService>();
        containerRegistry.RegisterSingleton<IA2AService, A2AService>();
        containerRegistry.RegisterSingleton<ITaskSchedulerService, TaskSchedulerService>();
        containerRegistry.RegisterSingleton<AppContextProvider>();
        containerRegistry.RegisterSingleton<TestProvider>();
        containerRegistry.RegisterSingleton<IPlaywrightTools, PlaywrightTools>();
        containerRegistry.RegisterSingleton<IPerfTestService, PerfTestService>();
        containerRegistry.RegisterSingleton<IGenerateService, GenerateService>();

        // 后台任务调度：生成/执行类长任务的登记、状态展示与取消（状态栏入口 + 任务面板共用）
        containerRegistry.RegisterSingleton<IBackgroundTaskService, BackgroundTaskService>();
        containerRegistry.RegisterSingleton<BackgroundTaskIndicatorViewModel>();

        containerRegistry.RegisterSingleton<IAppScanService, AppScanService>();

        containerRegistry.RegisterSingleton<IDialogServiceEx, DialogServiceEx>();
        containerRegistry.RegisterSingleton<IStorageService, StorageService>();
        containerRegistry.RegisterSingleton<IDocumentService, DocumentService>();
        containerRegistry.RegisterSingleton<ITrayService, TrayService>();
        containerRegistry.RegisterSingleton<ThemeService>();

        containerRegistry.RegisterSingleton<WeChatCallbackServer>(container =>
        {
            var storage = container.Resolve<IStorageService>();
            return new WeChatCallbackServer(storage);
        });
        containerRegistry.RegisterSingleton<WeChatService>();
    }

    //注册模块
    protected override void ConfigureModuleCatalog(IModuleCatalog moduleCatalog)
    {
        moduleCatalog.AddModule<EditorModule.Editor>();
        moduleCatalog.AddModule<TestModule.Test>();
        moduleCatalog.AddModule<SecurityModule.Security>();
        moduleCatalog.AddModule<DeployModule.Deploy>();
        moduleCatalog.AddModule<SoSModule.SoS>();
        moduleCatalog.AddModule<ChatModule.Chat>();
        moduleCatalog.AddModule<ImModule.Im>();
        moduleCatalog.AddModule<LogModule.Log>();
        moduleCatalog.AddModule<ElectricalModule.Electrical>();
        moduleCatalog.AddModule<MindModule.Mind>();
        moduleCatalog.AddModule<GitModule.GitModuleRegistry>();
    }
}
