// ─────────────────────────────────────────────────────────────────────────────
// verify-dialog-ui —— 弹窗（工具审批 / 通用确认框）的「接线与资源可解析性」契约测试
//
// 为什么需要它：WPF 的 `{StaticResource X}` 若在运行期解析不到，会在**弹窗第一次打开时**
// 才抛异常（编译期不报）。UI 改动没法靠肉眼回归，所以在这里把两件事钉死：
//   ① 真实加载 App.xaml 合并的整套资源字典（STA + WPF），
//      把两个弹窗 XAML 里所有 StaticResource 引用逐个解析一遍；
//   ② 校验「视图 ↔ ViewModel」命名约定、Prism 对话框注册、审批调用链是否接对。
//
// ★ 自带自检（T7）：用不存在的 key 喂给扫描器，必须报缺失 —— 防止测试本身空转。
// ─────────────────────────────────────────────────────────────────────────────

using Shared.Services;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;

Console.OutputEncoding = Encoding.UTF8;

int pass = 0, fail = 0;

void Check(string name, bool ok, string? detail = null)
{
    if (ok) { pass++; Console.WriteLine($"  PASS  {name}"); }
    else { fail++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  → " + detail)}"); }
}

// ── 仓库根定位（从 bin 往上找 TestStudio.slnx）──────────────────────────────
static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir != null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx"))) return dir.FullName;
        dir = dir.Parent;
    }
    throw new InvalidOperationException("找不到仓库根目录（未找到 TestStudio.slnx）");
}

string repoRoot = FindRepoRoot();
string appXamlPath = Path.Combine(repoRoot, "src", "TestStudio", "App.xaml");
string appCsPath = Path.Combine(repoRoot, "src", "TestStudio", "App.xaml.cs");

if (!File.Exists(appXamlPath)) { Console.WriteLine($"找不到 {appXamlPath}"); return 2; }

string appXaml = File.ReadAllText(appXamlPath);

// App.xaml 里合并的资源字典（harness 用同一份来还原运行期环境）
var mergedSources = Regex.Matches(appXaml, @"Source=""(pack://application:,,,[^""]+)""")
                         .Select(m => m.Groups[1].Value)
                         .ToList();

// ── XAML 扫描原语 ──────────────────────────────────────────────────────────
static (List<string> referenced, List<string> localKeys) ScanXaml(string xaml)
{
    // {StaticResource Key} / {StaticResource Key, ...}（参数不参与断言）
    var referenced = Regex.Matches(xaml, @"\{\s*StaticResource\s+([A-Za-z0-9_.]+)")
                          .Select(m => m.Groups[1].Value)
                          .Distinct()
                          .ToList();

    // 本文件内自定义的 x:Key（本地资源，不需在 App 级字典里找）
    var localKeys = Regex.Matches(xaml, @"x:Key=""([^""]+)""")
                         .Select(m => m.Groups[1].Value)
                         .ToList();

    return (referenced, localKeys);
}

static List<string> MissingKeys(IEnumerable<string> referenced, IEnumerable<string> localKeys,
                                Func<string, object?> resolve)
{
    var local = new HashSet<string>(localKeys, StringComparer.Ordinal);
    return referenced.Where(k => !local.Contains(k) && resolve(k) is null)
                     .Distinct()
                     .ToList();
}

Console.WriteLine("===== verify-dialog-ui：弹窗接线与资源可解析性 =====");

var sta = new Thread(() =>
{
    // ── 在 STA 线程上还原 Application 级资源（与 App.xaml 一致）────────────
    var app = new Application();
    // ★ 关键：默认 ShutdownMode=OnLastWindowClose 会在第一个弹窗 Close() 后
    //   触发 Application 关机，之后就再也没有窗口能完成布局（表现为 0×0）。
    //   harness 里必须显式关掉这个行为，否则 T16/T17 的第二个探测永远假 FAIL。
    app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
    var loadErrors = new List<string>();
    foreach (var src in mergedSources)
    {
        try
        {
            app.Resources.MergedDictionaries.Add(
                new ResourceDictionary { Source = new Uri(src, UriKind.Absolute) });
        }
        catch (Exception ex)
        {
            loadErrors.Add($"{src} → {ex.GetType().Name}: {ex.Message}");
        }
    }

    Check($"T1 App.xaml 合并的 {mergedSources.Count} 个资源字典全部可加载",
        loadErrors.Count == 0, string.Join(" | ", loadErrors));

    object? Resolve(string key) => app.TryFindResource(key);

    // ── T2/T3 两个弹窗 XAML 的 StaticResource 引用全部可解析 ────────────────
    (string file, string label)[] dialogs =
    {
        (Path.Combine(repoRoot, "src", "TestStudio", "Views", "ToolApprovalDialog.xaml"), "T2 工具审批弹窗"),
        (Path.Combine(repoRoot, "src", "TestStudio", "Views", "CustomDialog.xaml"),       "T3 通用确认框"),
    };

    foreach (var (file, label) in dialogs)
    {
        if (!File.Exists(file)) { Check($"{label}：XAML 存在", false, file); continue; }

        var xaml = File.ReadAllText(file);
        var (referenced, localKeys) = ScanXaml(xaml);
        var missing = MissingKeys(referenced, localKeys, Resolve);

        Check($"{label}：{referenced.Count} 个 StaticResource 引用全部可解析（含 {mergedSources.Count} 个 App 级字典）",
            missing.Count == 0, $"缺失: {string.Join(", ", missing)}");

        // 弹窗必须走统一的窗口样式 + ViewModel 自动装配，否则外观/装配会不一致
        Check($"{label}：使用 DialogStyle 与 AutoWireViewModel",
            xaml.Contains("DialogStyle") && xaml.Contains("AutoWireViewModel=\"True\""));
    }

    // ── T4 视图 ↔ ViewModel 命名约定（Prism AutoWireViewModel 依赖它）───────
    foreach (var name in new[] { "ToolApprovalDialog", "CustomDialog" })
    {
        var viewPath = Path.Combine(repoRoot, "src", "TestStudio", "Views", name + ".xaml");
        var vmName = name + "ViewModel";
        var vmPath = Path.Combine(repoRoot, "src", "TestStudio", "ViewModels", vmName + ".cs");

        bool viewOk = File.Exists(viewPath) && File.ReadAllText(viewPath).Contains($"x:Class=\"TestStudio.Views.{name}\"");
        bool vmOk = File.Exists(vmPath) && File.ReadAllText(vmPath).Contains($"class {vmName}");

        Check($"T4[{name}] {name} ↔ {vmName} 命名约定成立（AutoWireViewModel 才不会落空）",
            viewOk && vmOk, $"view={viewOk} vm={vmOk}");
    }

    // ── T5 对话框注册 ─────────────────────────────────────────────────────
    if (File.Exists(appCsPath))
    {
        var appCs = File.ReadAllText(appCsPath);
        Check("T5 App.xaml.cs 注册了 ToolApprovalDialog（Prism 按类型名解析）",
            appCs.Contains("RegisterDialog<ToolApprovalDialog, ToolApprovalDialogViewModel>"));
    }
    else Check("T5 App.xaml.cs 存在", false);

    // ── T6 自检：扫描器必须能发现不存在的 key（否则测试可能空转）──────────
    var probe = ScanXaml("<Border Background=\"{StaticResource ThisKeyDoesNotExistXyz}\" />");
    var probeMissing = MissingKeys(probe.referenced, probe.localKeys, Resolve);
    Check("T6 自检：扫描器对不存在的 key 会报缺失（证明 T2/T3 非空跑）",
        probeMissing.Count == 1 && probeMissing[0] == "ThisKeyDoesNotExistXyz",
        string.Join(",", probeMissing));

    // ═══════════════════════════════════════════════════════════════════════
    // T12+ 真实实例化：把「文本扫描」升级为「加载编译产物并 new 出来」。
    //
    // 为什么必须走这一步：T2/T3 只扫 {StaticResource}，扫不出
    //   ① 自定义类型引用（xmlns:xxx / clr-namespace / 转换器/行为类名）；
    //   ② 模板内的 TargetName / Setter 目标属性是否存在；
    //   ③ BAML 与后台代码的一致性。
    // 而这些错误和 StaticResource 一样，都只在**弹窗第一次被打开**时抛，
    // 编译期不报。所以这里真正 AppDomain 加载 TestStudio.dll + Activator.CreateInstance。
    // ═══════════════════════════════════════════════════════════════════════
    string tsBin = Path.Combine(repoRoot, "src", "TestStudio", "bin", "Debug", "net10.0-windows10.0.19041.0");
    string tsDll = Path.Combine(tsBin, "TestStudio.dll");

    if (!File.Exists(tsDll))
    {
        Console.WriteLine($"  SKIP  T12+ 真实实例化（先构建 TestStudio：{tsDll} 不存在）");
    }
    else
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            var simple = new AssemblyName(e.Name).Name + ".dll";
            var probePath = Path.Combine(tsBin, simple);
            return File.Exists(probePath) ? Assembly.LoadFrom(probePath) : null;
        };

        Assembly tsAsm = Assembly.LoadFrom(tsDll);

        string? TryInstantiate(string typeName)
        {
            var t = tsAsm.GetType(typeName, throwOnError: false);
            if (t == null) return $"{typeName} 类型不存在";
            try
            {
                var obj = Activator.CreateInstance(t);
                return obj == null ? $"{typeName} 构造返回 null" : null;
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                return $"{inner.GetType().Name}: {inner.Message}";
            }
        }

        // T12 对照组：CustomDialog（生产环境已在用，必须能实例化）
        var e2 = TryInstantiate("TestStudio.Views.CustomDialog");
        Check("T12 对照组 CustomDialog 能真实实例化（XAML/BAML/类型引用全部成立）", e2 is null, e2);

        // T13 被测：工具审批弹窗
        var e3 = TryInstantiate("TestStudio.Views.ToolApprovalDialog");
        Check("T13 ToolApprovalDialog 能真实实例化（打开弹窗不会再抛异常）", e3 is null, e3);

        // T14 审批 ViewModel 的数据通路：喂一个 prompt 进去，派生属性必须全部落地
        var vmType = tsAsm.GetType("TestStudio.ViewModels.ToolApprovalDialogViewModel", false);
        if (vmType is null) Check("T14 ToolApprovalDialogViewModel 类型存在", false);
        else
        {
            try
            {
                var vm = Activator.CreateInstance(vmType)!;

                var dpType = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(a => { try { return a.GetType("Prism.Dialogs.DialogParameters", false); } catch { return null; } })
                    .FirstOrDefault(t => t != null);
                if (dpType is null) throw new InvalidOperationException("未找到 Prism.Dialogs.DialogParameters（Prism 程序集未加载）");

                var dp = Activator.CreateInstance(dpType)!;

                var promptObj = new Core.Models.ToolApprovalPrompt
                {
                    ToolName = "RunScript",
                    Headline = "Agent 申请在本地执行命令",
                    Content = "python hello.py",
                    IsCommand = true,
                    Language = "command",
                    Warning = "该命令将以当前用户身份在本机运行。"
                };
                dpType.GetMethod("Add", [typeof(string), typeof(object)])!.Invoke(dp, ["prompt", promptObj]);

                vmType.GetMethod("OnDialogOpened")!.Invoke(vm, [dp]);

                string Get(string p) => vmType.GetProperty(p)!.GetValue(vm)?.ToString() ?? "";
                bool ok = Get("ToolName") == "RunScript"
                          && Get("Headline").Contains("本地执行")
                          && Get("Content") == "python hello.py"
                          && Get("Language") == "command"
                          && Get("Warning").Length > 0
                          && vmType.GetProperty("AccentBrush")!.GetValue(vm) != null
                          && vmType.GetProperty("AccentSoftBrush")!.GetValue(vm) != null
                          && vmType.GetProperty("WarningBrush")!.GetValue(vm) != null;
                Check("T14 OnDialogOpened 后 ToolName/Headline/Content/警示与三种画刷全部就绪（否则弹窗空白）",
                    ok, $"ToolName={Get("ToolName")} Content={Get("Content")}");
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                Check("T14 OnDialogOpened 后审批展示数据全部就绪", false, $"{inner.GetType().Name}: {inner.Message}");
            }
        }
        // ── T15/T16 真实渲染尺寸：SizeToContent + AllowsTransparency 下，
        //    「能 new 出来」不等于「看得见」。若内容测不出高度（例如 Grid 用了
        //    Height="*" 而宿主是 SizeToContent），窗口会以 0 高度弹出 → 用户视角
        //    就是「弹窗没出来 / 审批没实现」。这里把窗户真 Show 出来量尺寸。
        var dialogStyle = app.TryFindResource("DialogStyle") as Style;
        Check("T15 DialogStyle 可解析（否则弹窗会套不到样式）", dialogStyle != null);

        (string typeName, string label)[] probes =
        {
            ("TestStudio.Views.CustomDialog",       "T16 对照组 CustomDialog"),
            ("TestStudio.Views.ToolApprovalDialog", "T17 被测 ToolApprovalDialog"),
        };

        foreach (var (typeName, label) in probes)
        {
            var vt = tsAsm.GetType(typeName, false);
            if (vt is null) { Check($"{label} 类型存在", false, typeName); continue; }

            var loadedErrors = new List<string>();
            DispatcherUnhandledExceptionEventHandler hook = (_, ev) =>
            {
                loadedErrors.Add($"{ev.Exception.GetType().Name}: {ev.Exception.Message}");
            };
            Dispatcher.CurrentDispatcher.UnhandledException += hook;

            try
            {
                var view = (FrameworkElement)Activator.CreateInstance(vt)!;

                // ① 显式测量（不依赖窗口/泵）：分离「内容测得出尺寸吗」与「窗口有没有布局」
                view.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var infinite = view.DesiredSize;
                view.InvalidateMeasure();
                view.Measure(new Size(480, double.PositiveInfinity));
                var finite = view.DesiredSize;

                // ② 真窗口（套 DialogStyle）再量一次
                var host = new Window
                {
                    Content = view,
                    Style = dialogStyle,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ShowInTaskbar = false,
                };
                host.Show();

                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle,
                    new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);

                double w = host.ActualWidth, h = host.ActualHeight;
                host.Close();

                string diag = $"窗口={w:F0}×{h:F0} 无限测={infinite.Width:F0}×{infinite.Height:F0}"
                              + $" 有限测={finite.Width:F0}×{finite.Height:F0} view.Width={view.Width}"
                              + (loadedErrors.Count > 0 ? " | Loaded 异常: " + string.Join(" ; ", loadedErrors) : "");

                Check($"{label} 真实弹出后有可见尺寸", w >= 200 && h >= 60, diag);
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                Check($"{label} 真实弹出", false, $"{inner.GetType().Name}: {inner.Message}");
            }
            finally
            {
                Dispatcher.CurrentDispatcher.UnhandledException -= hook;
            }
        }
    }
});

sta.SetApartmentState(ApartmentState.STA);
sta.Start();
sta.Join();

// ── T7~T9 纯文本接线断言（不需要 WPF）────────────────────────────────────
string sharedExt = Path.Combine(repoRoot, "src", "Shared", "Extensions", "EventAggregatorExtensions.cs");
string dialogSvc = Path.Combine(repoRoot, "src", "Tools", "Services", "DialogServiceEx.cs");
string ifacePath = Path.Combine(repoRoot, "src", "Core", "Interfaces", "IDialogServiceEx.cs");
string agentSvc = Path.Combine(repoRoot, "src", "Agent", "Services", "AgentService.cs");

string ReadIfExists(string p) => File.Exists(p) ? File.ReadAllText(p) : "";

string ext = ReadIfExists(sharedExt);
string dlg = ReadIfExists(dialogSvc);
string iface = ReadIfExists(ifacePath);
string agent = ReadIfExists(agentSvc);

Check("T7 IDialogServiceEx 声明 ShowToolApproval",
    iface.Contains("ShowToolApproval"));
Check("T8 MessageBoxEx 暴露 ShowToolApproval 且 DialogServiceEx 落点是 ToolApprovalDialog",
    ext.Contains("ShowToolApproval") && dlg.Contains("\"ToolApprovalDialog\""));
Check("T9 工具审批已改走专用弹窗（不再是纯文本拼接）",
    agent.Contains("MessageBoxEx.ShowToolApproval") && !agent.Contains("\"工具审批\","));

// ── T10 审批弹窗的键盘安全默认值：Esc = 拒绝 ──────────────────────────────
string approvalCs = ReadIfExists(Path.Combine(repoRoot, "src", "TestStudio", "Views", "ToolApprovalDialog.xaml.cs"));
string approvalVm = ReadIfExists(Path.Combine(repoRoot, "src", "TestStudio", "ViewModels", "ToolApprovalDialogViewModel.cs"));
Check("T10 审批弹窗 Esc = 拒绝（安全默认），且未设 Enter 默认批准",
    approvalCs.Contains("Key.Escape") && approvalCs.Contains("DenyCommand")
    && !approvalCs.Contains("Key.Enter"));
Check("T11 审批 ViewModel 实现 IDialogAware 且返回 Yes/No 结果",
    approvalVm.Contains("IDialogAware") && approvalVm.Contains("ButtonResult.Yes") && approvalVm.Contains("ButtonResult.No"));

Console.WriteLine();
Console.WriteLine($"========== 汇总: {pass} PASS / {fail} FAIL ==========");
return fail == 0 ? 0 : 1;
