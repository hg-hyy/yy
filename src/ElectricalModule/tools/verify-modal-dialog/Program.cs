// ─────────────────────────────────────────────────────────────────────────────
// verify-modal-dialog —— 「WebView2 保命非模态弹窗」契约回归
//
// 为什么需要它：模态 ShowDialog() 的嵌套消息循环会阻断 WebView2 内部通信，
// 约 1~2 分钟后 EmbeddedBrowserWebView.dll 看门狗 __debugbreak()（0x80000003）
// 静默杀进程 —— 不抛托管异常、ProcessFailed 不触发，只能靠事件日志事后发现。
// （WebView2Feedback #2542 / #4734 实锤；本机事件日志亦实证）
//
// 修复形态：ModalDialogHelper（禁 Owner + 非模态 Show + IModalDialogResult 回传）。
// 本工具把三件事钉死：
//   A 真窗口行为（STA + Application）：开窗/禁用/恢复/结果回传/嵌套链
//   B 真 Prism 非模态 Show：DryIoc + DialogService + RequestClose（放置弹窗链路）
//   C 源码契约：用户报崩的各入口全部非模态化；WebMessage 回调内禁同步弹窗
// ─────────────────────────────────────────────────────────────────────────────

using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using ElectricalModule.Infrastructure;
using Prism;
using Prism.Dialogs;
using Prism.DryIoc;
using Prism.Ioc;
using Prism.Mvvm;

Console.OutputEncoding = Encoding.UTF8;

int pass = 0, fail = 0;
void Check(string name, bool ok, string? detail = null)
{
    if (ok) { pass++; Console.WriteLine($"  PASS  {name}"); }
    else { fail++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  → " + detail)}"); }
}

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
string vmPath = Path.Combine(repoRoot, "src", "ElectricalModule", "ViewModels", "ElectricalDesignViewModel.cs");
string helperPath = Path.Combine(repoRoot, "src", "ElectricalModule", "Infrastructure", "ModalDialogHelper.cs");

// ════════════════════════════════════════════════════════════════════════════
// A + B 部分：真窗口 / 真 Prism（同一 STA 线程、同一 Application）
//   注：同一 AppDomain 只能有一个 Application 实例，B 部分不引 PrismApplicationBase，
//   改为手动装配 DryIoc + DialogService —— 与生产代码走同一个 DialogService 类。
// ════════════════════════════════════════════════════════════════════════════
var sta = new Thread(() =>
{
    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
    var main = new Window { Title = "verify-main", Width = 200, Height = 150 };
    main.Show();

    // ── A1：开窗即禁 Owner、调用方不被阻塞、Owner 关系保留 ─────────────────
    var dlg2 = new ResultWindow { Title = "t2", Width = 120, Height = 90 };
    var showTask = ModalDialogHelper.ShowModalAsync(dlg2, main);
    Check("T1 开窗后 Owner.IsEnabled==false（模态体验：主窗口不收输入）", main.IsEnabled == false);
    Check("T2 调用线程不被阻塞（同步代码在开窗后立即继续执行）", true); // 走到这里即证明
    Check("T3 对话框 Owner 关系保留（Z 序/最小化跟随）", ReferenceEquals(dlg2.Owner, main));

    // ── A2：消息泵存活冒烟（开窗期间派发任务能被执行）──────────────────────
    var pumpAlive = false;
    main.Dispatcher.BeginInvoke(new Action(() => pumpAlive = true), DispatcherPriority.Background);
    var pumpWait = Environment.TickCount;
    while (!pumpAlive && Environment.TickCount - pumpWait < 2000)
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    Check("T4 弹窗显示期间消息泵存活（Background 派发达达）", pumpAlive);

    // 关闭（不设 ModalResult → 取消路径）
    dlg2.Close();
    var pumpWait2 = Environment.TickCount;
    while (!showTask.IsCompleted && Environment.TickCount - pumpWait2 < 2000)
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

    Check("T5 关闭后 Owner.IsEnabled 恢复 true", main.IsEnabled);
    Check("T6 取消路径：未设 ModalResult → ShowModalAsync 返回 null",
        showTask.IsCompleted && showTask.Result == null,
        showTask.IsCompleted ? showTask.Result?.ToString() ?? "null" : "未完成");

    // ── A3：对话框内 `ModalResult=true; Close()`（复刻 Ok 按钮写法）────────
    var dlg5 = new ResultWindow { Title = "t5", Width = 120, Height = 90 };
    bool dlg5Threw = false;
    dlg5.Loaded += (_, _) =>
    {
        try
        {
            dlg5.ModalResult = true;
            dlg5.Close();
        }
        catch (Exception ex)
        {
            dlg5Threw = true;
            Console.WriteLine("    (T7 捕获异常: " + ex.GetType().Name + ")");
        }
    };
    var task5 = ModalDialogHelper.ShowModalAsync(dlg5, main);
    var w5 = Environment.TickCount;
    while (!task5.IsCompleted && Environment.TickCount - w5 < 3000)
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    Check("T7 对话框内 ModalResult=true+Close 不抛异常且 helper 收到 true",
        !dlg5Threw && task5.IsCompleted && task5.Result == true,
        dlg5Threw ? "抛了异常" : (task5.IsCompleted ? task5.Result?.ToString() ?? "null" : "未完成"));

    // ── A4：嵌套链（外层禁主窗 → 内层禁外层 → 逐层恢复）──────────────────
    //   语义（模态栈正确行为）：内层显示期间外层禁用；内层关闭后外层恢复；
    //   外层关闭后主窗口恢复。每层只禁/恢复自己的直接 Owner，天然成栈。
    var outer = new ResultWindow { Title = "outer", Width = 140, Height = 100 };
    var outerTask = ModalDialogHelper.ShowModalAsync(outer, main);
    Check("T8a 外层开窗后主窗口禁用", !main.IsEnabled);

    // 内层不自动关闭：完整验证「开着时禁外层 → 关闭后恢复外层」
    var inner = new ResultWindow { Title = "inner", Width = 100, Height = 80 };
    var innerTask = ModalDialogHelper.ShowModalAsync(inner, outer);
    Check("T8b 内层开窗后外层被禁用（嵌套模态栈：内层显示期间外层不收输入）", !outer.IsEnabled);
    Check("T8c 内层窗口自身可用且 Owner 指向外层（层间关系正确）",
        inner.IsEnabled && ReferenceEquals(inner.Owner, outer));

    inner.ModalResult = true;
    inner.Close();
    var w8 = Environment.TickCount;
    while (!innerTask.IsCompleted && Environment.TickCount - w8 < 3000)
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    Check("T8d 内层关闭后外层恢复可用（只恢复直接 Owner，不级联误伤）", outer.IsEnabled,
        "outer.IsEnabled=" + outer.IsEnabled);
    Check("T8e 内层结果回传 true（嵌套层 IModalDialogResult 仍生效）",
        innerTask.IsCompleted && innerTask.Result == true,
        innerTask.IsCompleted ? innerTask.Result?.ToString() ?? "null" : "未完成");

    outer.ModalResult = false;
    outer.Close();
    var w8b = Environment.TickCount;
    while (!outerTask.IsCompleted && Environment.TickCount - w8b < 3000)
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    Check("T8f 外层关闭后主窗口恢复可用", main.IsEnabled);
    Check("T8g 外层取消路径回传 false", outerTask.IsCompleted && outerTask.Result == false,
        outerTask.IsCompleted ? outerTask.Result?.ToString() ?? "null" : "未完成");

    // ════════════════════════════════════════════════════════════════════════
    // B 部分：真 Prism 非模态 Show（DryIoc + DialogService + RequestClose）
    //   直接验证放置弹窗路径：_dialogService.Show("DevicePropertiesDialog", …)
    //   + VM RequestClose(OK) 在非模态窗口上是否安全（Prism 内部会碰 DialogResult）
    // ════════════════════════════════════════════════════════════════════════
    var containerExt = new DryIocContainerExtension();
    containerExt.RegisterSingleton<IDialogWindow, DialogWindow>();
    containerExt.RegisterDialog<VerifyDlgView, VerifyDlgVM>("VerifyDlg");
    var dialogService = new DialogService(containerExt);

    var closeOk = false;
    var closeEvt = new ManualResetEventSlim(false);
    string prismErr = "";
    try
    {
        dialogService.Show("VerifyDlg", new DialogParameters { { "AutoClose", true } }, r =>
        {
            closeOk = r.Result == ButtonResult.OK;
            closeEvt.Set();
        });
    }
    catch (Exception ex)
    {
        prismErr = ex.GetType().Name + ": " + ex.Message;
    }
    Check("T9a Prism Show 非模态开窗成功（不抛异常）", prismErr.Length == 0, prismErr);

    var prismPumpAlive = false;
    main.Dispatcher.BeginInvoke(new Action(() => prismPumpAlive = true), DispatcherPriority.Background);
    var w9 = Environment.TickCount;
    while (!prismPumpAlive && Environment.TickCount - w9 < 2000)
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    Check("T9b Prism 非模态弹窗期间消息泵存活", prismPumpAlive);

    // T9c：等 VM RequestClose(OK) —— 非模态窗口上 Prism 关闭链路是否抛异常
    var w9c = Environment.TickCount;
    while (!closeEvt.IsSet && Environment.TickCount - w9c < 5000)
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    Check("T9c Prism 非模态 Show + RequestClose(OK) 未抛 DialogResult 异常且回调收到 OK",
        closeEvt.IsSet && closeOk, closeEvt.IsSet ? "" : "RequestClose 回调 5s 内未触发");

    // ════════════════════════════════════════════════════════════════════════
    // T10：WindowStartupLocation 的 Setter 写法 —— 运行时真实复现用户报错
    //   Window.WindowStartupLocation 是**普通 CLR 属性**（Window 上没有同名 DP），
    //   Style.Setter.Property 只认 DependencyProperty → 裸写必抛 XamlParseException：
    //     "属性"WindowStartupLocation"不是 DependencyProperty…"
    //   正确写法 = Prism 附加属性 prism:Dialog.WindowStartupLocation
    //   （RegisterAttached + UIPropertyMetadata 回调里 if (sender is Window w) w.WindowStartupLocation = …）。
    // ════════════════════════════════════════════════════════════════════════
    var badXaml = """
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
               xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
               TargetType="{x:Type Window}">
          <Setter Property="WindowStartupLocation" Value="CenterOwner" />
        </Style>
        """;
    var goodXaml = """
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
               xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
               xmlns:prism="http://prismlibrary.com/"
               TargetType="{x:Type Window}">
          <Setter Property="prism:Dialog.WindowStartupLocation" Value="CenterOwner" />
        </Style>
        """;

    bool badThrew = false;
    string badMsg = "";
    try
    {
        var badStyle = (Style)XamlReader.Parse(badXaml);
        var badProbe = new Window { Width = 100, Height = 80 };
        badProbe.Style = badStyle;   // 应用时才校验的路径也覆盖
    }
    catch (Exception ex) { badThrew = true; badMsg = ex.GetType().Name + ": " + ex.Message; }
    Check("T10a 裸 Setter Property=\"WindowStartupLocation\" 确实抛错（复现用户报错，证明断言有意义）",
        badThrew, badThrew ? "" : "竟然没抛！");

    bool goodThrew = false;
    string goodMsg = "";
    var probeLoc = WindowStartupLocation.Manual;
    try
    {
        var goodStyle = (Style)XamlReader.Parse(goodXaml);
        var goodProbe = new Window { Width = 100, Height = 80 };
        goodProbe.Style = goodStyle;
        probeLoc = goodProbe.WindowStartupLocation;
    }
    catch (Exception ex) { goodThrew = true; goodMsg = ex.GetType().Name + ": " + ex.Message; }
    Check("T10b prism:Dialog.WindowStartupLocation 附加属性写法解析+应用均不抛，且真正生效",
        !goodThrew && probeLoc == WindowStartupLocation.CenterOwner,
        goodThrew ? goodMsg : ("WindowStartupLocation=" + probeLoc));

    // ════════════════════════════════════════════════════════════════════════
    // T11：TreeViewSelection 只读 DP 桥 —— 运行时实证「VM → View 选中」
    //   用户报错：ElectricalModule.Infrastructure.TreeViewSelection.OnSelectedItemChanged
    //   第 53 行 SetValue(TreeView.SelectedItemProperty, …) →
    //   InvalidOperationException「"SelectedItem"属性已注册为只读；必须具有授权密钥…」
    //   （触发路径：设备右键「新建...」→ FunctionDefinitionDialog.OnDialogOpened 预置选中）
    //   修复后必须保证：① 不再碰只读 DP；② 目标位于**折叠分支**里也能选中；
    //   ③ 窗口刚构造、容器还没生成时也只登记待补，稍后补同步成功。
    // ════════════════════════════════════════════════════════════════════════
    var t11Roots = new List<SelNode>
    {
        new("ROOT", new List<SelNode>
        {
            new("FOLDER-1", new List<SelNode> { new("LEAF-1") }),   // 折叠分支（容器懒生成）
            new("FOLDER-2", new List<SelNode> { new("LEAF-2") }),
        }),
    };
    var t11Leaf1 = t11Roots[0].Children[0].Children[0];
    var t11Leaf2 = t11Roots[0].Children[1].Children[0];

    var tvHost = new Window { Title = "t11", Width = 320, Height = 240 };
    var tvProbe = new TreeView
    {
        ItemsSource = t11Roots,
        ItemTemplate = (HierarchicalDataTemplate)XamlReader.Parse(
            """
            <HierarchicalDataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                      ItemsSource="{Binding Children}">
              <TextBlock Text="{Binding Name}" />
            </HierarchicalDataTemplate>
            """),
    };
    tvHost.Content = tvProbe;

    // ① 复现根因：只读 DP 直接赋值必抛（证明 T11 断言不是空转）
    bool readOnlyThrew = false;
    string readOnlyMsg = "";
    try { tvProbe.SetValue(TreeView.SelectedItemProperty, t11Leaf1); }
    catch (Exception ex) { readOnlyThrew = true; readOnlyMsg = ex.GetType().Name; }
    Check("T11a 复现根因：SetValue(TreeView.SelectedItemProperty) 抛 InvalidOperationException（只读 DP）",
        readOnlyThrew && readOnlyMsg == "InvalidOperationException", readOnlyMsg);

    // ② 容器尚未生成（窗口未 Show）就下发选中：修复后只登记待补，不许抛
    string t11Err = "";
    try { TreeViewSelection.SetSelectedItem(tvProbe, t11Leaf1); }
    catch (Exception ex) { t11Err = ex.GetType().Name + ": " + ex.Message; }
    Check("T11b 容器未生成时 VM→View 同步不抛异常（旧实现即此处炸进程）", t11Err.Length == 0, t11Err);

    tvHost.Show();
    var w11 = Environment.TickCount;
    while (!ReferenceEquals(tvProbe.SelectedItem, t11Leaf1) && Environment.TickCount - w11 < 3000)
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    Check("T11c 显示后延迟补同步命中折叠分支里的叶子（TreeView.SelectedItem == 目标）",
        ReferenceEquals(tvProbe.SelectedItem, t11Leaf1),
        "SelectedItem=" + (tvProbe.SelectedItem as SelNode)?.Name);

    // ③ 已加载后切换选中（另一条折叠分支）：逐级展开 → 命中 → 无关分支还原折叠
    bool t11SwitchThrew = false;
    try { TreeViewSelection.SetSelectedItem(tvProbe, t11Leaf2); }
    catch (Exception ex) { t11SwitchThrew = true; t11Err = ex.GetType().Name + ": " + ex.Message; }
    var w11b = Environment.TickCount;
    while (!ReferenceEquals(tvProbe.SelectedItem, t11Leaf2) && Environment.TickCount - w11b < 2000)
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    Check("T11d 已加载后切换选中（另一折叠分支）成功且不抛",
        !t11SwitchThrew && ReferenceEquals(tvProbe.SelectedItem, t11Leaf2),
        t11SwitchThrew ? t11Err : "SelectedItem=" + (tvProbe.SelectedItem as SelNode)?.Name);

    tvHost.Close();

    app.Shutdown();   // ShutdownMode=OnExplicitShutdown，显机关
});
sta.SetApartmentState(ApartmentState.STA);
sta.Start();
sta.Join();

// ════════════════════════════════════════════════════════════════════════════
// C 部分：源码契约（不需要 WPF）
// ════════════════════════════════════════════════════════════════════════════
Console.WriteLine();
Console.WriteLine("── C 部分：源码契约 ──────────────────────────────────────────");

string helper = File.ReadAllText(helperPath);
string vm = File.ReadAllText(vmPath);

// 剥注释后再做契约断言（注释/XML doc 里出现 "ShowDialog()" 字样会造成误判）
static string StripComments(string src)
{
    src = Regex.Replace(src, @"/\*.*?\*/", "", RegexOptions.Singleline);
    var sb = new StringBuilder();
    foreach (var line in src.Replace("\r\n", "\n").Split('\n'))
    {
        var idx = line.IndexOf("//", StringComparison.Ordinal);
        sb.AppendLine(idx >= 0 ? line.Substring(0, idx) : line);
    }
    return sb.ToString();
}

string helperCode = StripComments(helper);
string vmCode = StripComments(vm);
// 属性对话框 VM（需求2/3：显示真实图形参数 + 部件订货号/汇总表）
string devVmCode = StripComments(File.ReadAllText(
    Path.Combine(repoRoot, "src", "ElectricalModule", "ViewModels", "DevicePropertiesDialogViewModel.cs")));

// C1：helper 本体不用 ShowDialog，且禁 Owner + Show()
Check("C1 ModalDialogHelper 用 Show()+Owner.IsEnabled=false，全文无 ShowDialog()",
    helperCode.Contains("dialog.Show()") && helperCode.Contains("own.IsEnabled = false")
    && !helperCode.Contains("ShowDialog()"));

// C2：WebMessageReceived 方法体内禁止同步 ShowDialog（重入铁律）
static string ExtractMethodBody(string src, string signature)
{
    var i = src.IndexOf(signature, StringComparison.Ordinal);
    if (i < 0) return "";
    var braceStart = src.IndexOf('{', i);
    if (braceStart < 0) return "";
    int depth = 0, j = braceStart;
    for (; j < src.Length; j++)
    {
        if (src[j] == '{') depth++;
        else if (src[j] == '}') { depth--; if (depth == 0) break; }
    }
    return src.Substring(braceStart, j - braceStart + 1);
}
string webMsgBody = ExtractMethodBody(vmCode, "private void CoreWebView2_WebMessageReceived");
Check("C2 WebMessageReceived 方法体内无 ShowDialog()（禁消息泵内同步弹窗）",
    webMsgBody.Length > 0 && !webMsgBody.Contains("ShowDialog()"));

// C3：用户报崩的入口全部非模态化（Prism Show 或 ModalDialogHelper 二选一，禁 ShowDialog）
Check("C3a 双击元件属性弹窗走 _dialogService.Show(\"DevicePropertiesDialog\")（非模态）",
    vmCode.Contains("_dialogService.Show(\"DevicePropertiesDialog\", parameters, r =>"));
Check("C3b 设备树新建链路双弹窗都走 Prism Show（FunctionDefinitionDialog + DevicePropertiesDialog）",
    vmCode.Contains("_dialogService.Show(\"FunctionDefinitionDialog\", fnParams, r1 =>")
    && vmCode.Contains("_dialogService.Show(\"DevicePropertiesDialog\", new DialogParameters")
    && vmCode.Contains("{ \"DefinitionMode\", true }")   // 建档场景标记（多行初始化器）
    && vmCode.Contains("}, r2 =>"));
Check("C3b2 设备树新建 → 真正建档入设备库（DeviceDefinitions.Add + 落盘 + 刷树）",
    vmCode.Contains("proj.DeviceDefinitions.Add(entry)")
    && vmCode.Contains("SaveCurrentWorkspaceToDisk();")
    && vmCode.Contains("RefreshProjectTree();"));
Check("C3c 端子排编辑器 / PLC 管理 / 结构标识符管理 走 Prism 非模态 Show",
    vmCode.Contains("_dialogService.Show(\"TerminalStripDialog\"")
    && vmCode.Contains("_dialogService.Show(\"PlcAssignmentDialog\"")
    && vmCode.Contains("_dialogService.Show(\"StructureIdentifierDialog\""));
Check("C3d 生成报表 / 更新报表 走 _dialogService.Show(\"GenerateReportDialog\")（非模态）",
    vmCode.Contains("_dialogService.Show(\"GenerateReportDialog\""));
Check("C3e 放置连接定义点走 _dialogService.Show(\"PlaceConnectionPointDialog\")",
    vmCode.Contains("_dialogService.Show(\"PlaceConnectionPointDialog\", parameters, r =>"));
Check("C3f DWG 导出选页 / 指定连接 / 重新编号 走 Prism 非模态 Show（批次5）",
    vmCode.Contains("_dialogService.Show(\"SelectCadPageDialog\", pickerParams, r =>")
    && vmCode.Contains("_dialogService.Show(\"DesignateConnectionsDialog\", designateParams, r =>")
    && vmCode.Contains("_dialogService.Show(\"RenumberPagesDialog\", new DialogParameters(), r =>"));

// C4：放置弹窗走 Prism 非模态 Show（不是 ShowDialog）
//   ★ 需求2：放置元件的属性弹窗已从 ComponentPropertiesDialog 升级为
//     DevicePropertiesDialog（EPLAN 全功能属性对话框，含「元件(画布)」Tab）。
//   ★ 需求1：放置与双击**共用同一个窗口**——Show 语句已收敛到统一入口
//     ShowDevicePropertiesCoreAsync；放置方法只负责构造画布实例 + placementMode:true。
string placementBody = ExtractMethodBody(vmCode, "private async Task ShowPlacedComponentDialogAsync");
string coreDialogBody = ExtractMethodBody(vmCode, "private Task ShowDevicePropertiesCoreAsync");
Check("C4 放置元件弹窗走统一入口 ShowDevicePropertiesCoreAsync（非模态 Show，非 ShowDialog）",
    placementBody.Contains("ShowDevicePropertiesCoreAsync(canvasInfo, displayName, placementMode: true)")
    && !placementBody.Contains("_dialogService.ShowDialog(")
    && coreDialogBody.Contains("_dialogService.Show(\"DevicePropertiesDialog\", parameters, r =>")
    && coreDialogBody.Contains("parameters.Add(\"PlacementMode\", true)"));
Check("C4b 放置与双击共用同一个窗口/同一套回写通道（需求1）",
    vmCode.Contains("private Task ShowDevicePropertiesCoreAsync(SelectedComponentInfo canvasInfo, string symbolName, bool placementMode)")
    && vmCode.Contains("await ShowDevicePropertiesCoreAsync(canvasInfo, canvasInfo.SymbolName ?? \"\", placementMode: false)"));
Check("C4c 「显示」Tab 用真实图形属性回写画布（updateCellDisplayProps + setCellRotation）",
    vmCode.Contains("window.updateCellDisplayProps(")
    && vmCode.Contains("window.setCellRotation(")
    && vmCode.Contains("if (info.HasDisplayInfo)"));
Check("C4d 「部件」Tab 可新增订货号并生成部件汇总表（GeneratePartsSummaryCommand）",
    devVmCode.Contains("public DelegateCommand GeneratePartsSummaryCommand")
    && devVmCode.Contains("private void OnGeneratePartsSummary()")
    && devVmCode.Contains("序号,部件编号,订货号,数量"));
// C4d2：Model 实例整体更换（OnDialogOpened 替换调用方实例）后，必须向转发集合
//   Parts / ExtendedProperties 补发 PropertyChanged。Prism DialogService 先装配
//   DataContext + window.Content（绑定此刻求值，捕获默认 Model 的集合），之后才调
//   OnDialogOpened。缺通知 → DataGrid ItemsSource 永久指向旧集合，
//   「新增部件」只写进新 Model.Parts，界面无反应（用户实锤"部件添加无效"）。
Check("C4d2 Model setter 换实例后补发 Parts/ExtendedProperties 通知（防 ItemsSource 绑定陈旧）",
    devVmCode.Contains("RaisePropertyChanged(nameof(Parts))")
    && devVmCode.Contains("RaisePropertyChanged(nameof(ExtendedProperties))"));

// C10：「符号数据/功能数据」与「显示」Tab 不得再有硬编码假数据
//     （用户实锤"符号与数据 tab，除了变量，其他全是假数据" /
//      "显示 tab，全是假数据，点击无效，关联真实数据"）。
//     旧版六个假值（IEC_symbol / 20 / K / 机电驱动装置,常规继电器线圈 /
//      "电气工程: 线圈" / 2 / IsChecked=True）+ 假线圈图例（任何元件都画线圈+1/2 引脚）
//     + 假「属性排列方案」下拉（选了不生效）+ 无反应左侧列表，全部清除：
//     · 符号数据 Tab 改绑 Model.SymbolLibrary/SymbolNumber/SymbolDesc/
//       FunctionCategory/ConnectionCount + 主功能 IsMainFunction，图例换真实连接点；
//     · 显示 Tab 左侧列表 = 分段导航（点哪段编辑哪段），新增 设备标识符/
//       技术参数功能文本/装配地点 三个真实分段；
//     · 宿主开窗按画布实况（SymbolType/端口/属性表）填充上述字段。
string devXamlCode = StripComments(File.ReadAllText(
    Path.Combine(repoRoot, "src", "ElectricalModule", "Views", "DevicePropertiesDialog.xaml")));
Check("C10a 「符号数据」Tab 六字段全绑真实数据（无硬编码假值、无假线圈图例，连接点图示用真实端口）",
    devXamlCode.Contains("Text=\"{Binding Model.SymbolLibrary}\"")
    && devXamlCode.Contains("Text=\"{Binding Model.SymbolNumber}\"")
    && devXamlCode.Contains("Text=\"{Binding Model.SymbolDesc}\"")
    && devXamlCode.Contains("Text=\"{Binding Model.FunctionCategory}\"")
    && devXamlCode.Contains("Text=\"{Binding Model.ConnectionCount}\"")
    && devXamlCode.Contains("IsChecked=\"{Binding IsMainFunction, Mode=TwoWay}\"")
    && devXamlCode.Contains("ItemsSource=\"{Binding SymbolPortGroups}\"")
    && !devXamlCode.Contains("Text=\"IEC_symbol\"")
    && !devXamlCode.Contains("Text=\"20 / K\"")
    && !devXamlCode.Contains("Text=\"机电驱动装置,常规继电器线圈\"")
    && !devXamlCode.Contains("Text=\"电气工程: 线圈\"")
    && !devXamlCode.Contains("IsChecked=\"True\"")
    && !devXamlCode.Contains("<Canvas Width=\"120\" Height=\"90\">"));
Check("C10b 「显示」Tab 左侧属性排列=分段导航（点击切换编辑器），假「属性排列方案」下拉已删",
    devXamlCode.Contains("ItemsSource=\"{Binding DisplaySectionItems}\"")
    && devXamlCode.Contains("SelectedItem=\"{Binding ActiveDisplaySection, Mode=TwoWay}\"")
    && devXamlCode.Contains("Visibility=\"{Binding IsSectionLabel, Converter={StaticResource BoolToVisibilityConverter}}\"")
    && devXamlCode.Contains("Text=\"{Binding MountingLocation, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}\"")
    && !devXamlCode.Contains("DisplayArrangements")
    && !devXamlCode.Contains("SelectedDisplayArrangement"));
Check("C10c 宿主开窗按画布实况填充符号/连接点字段（不再吃模型假默认值），TryFill 回填真实端口",
    coreDialogBody.Contains("devModel.SymbolLibrary = symKind switch")
    && coreDialogBody.Contains("devModel.ConnectionCount = canvasInfo.Ports.Count;")
    && coreDialogBody.Contains("devModel.ConnectionPoints = !string.IsNullOrWhiteSpace(customConnPoints)")
    && vmCode.Contains("if (r.TryGetProperty(\"ports\", out var portsEl) && portsEl.ValueKind == JsonValueKind.Array)"));
Check("C10d 对话框 VM 提供分段导航与真实连接点图示（RebuildDisplaySections / RebuildSymbolPorts / MountingLocation）",
    devVmCode.Contains("private void RebuildDisplaySections()")
    && devVmCode.Contains("private void RebuildSymbolPorts()")
    && devVmCode.Contains("public ObservableCollection<SymbolPortGroupRow> SymbolPortGroups")
    && devVmCode.Contains("public bool HasSymbolPorts => SymbolPortGroups.Count > 0;")
    && devVmCode.Contains("public string MountingLocation"));

// C5：全 VM 禁止再出现 _dialogService.ShowDialog（模态嵌套消息循环=WebView2 看门狗杀手）
Check("C5 VM 全文无 _dialogService.ShowDialog（Prism 对话框一律非模态 Show）",
    !vmCode.Contains("_dialogService.ShowDialog("));

// C6：已 MVVM 化的对话框 View 零逻辑（XAML 无 Click=，code-behind 只有 InitializeComponent）
string[] mvvmViews = {
    "DevicePropertiesDialog", "FullDeviceTagDialog", "SelectStructureIdentifierDialog",
    "FunctionDefinitionDialog", "PlaceConnectionPointDialog", "FullPageNameDialog", "ReportBlockStartPageDialog",
    "RenameProjectDialog", "NewProjectDialog", "ProjectPropertiesDialog", "AddPageTypeDialog", "PagePropertiesDialog",
    "SelectReportTypeDialog", "ReportSettingsDialog", "PageClassificationDialog", "GenerateReportDialog",
    "TerminalStripDialog", "PlcAssignmentDialog", "StructureIdentifierDialog", "FilterConfigDialog",
    "SelectCadPageDialog", "DesignateConnectionsDialog", "ConnectionNumberingConfigDialog", "RenumberPagesDialog"
};
foreach (var name in mvvmViews)
{
    var xamlPath = Path.Combine(repoRoot, "src", "ElectricalModule", "Views", name + ".xaml");
    var csPath = Path.Combine(repoRoot, "src", "ElectricalModule", "Views", name + ".xaml.cs");
    var xaml = StripComments(File.ReadAllText(xamlPath));
    var cs = StripComments(File.ReadAllText(csPath));
    // 只匹配「独立属性名 Click=」的事件处理器挂载；排除附加属性名尾部
    // （如 infra:TreeViewSelection.SelectOnRightClick="True" 不是事件处理器）
    var hasClickHandler = Regex.IsMatch(xaml, @"(?<![A-Za-z0-9_.])Click\s*=\s*""");
    Check($"C6 {name} 纯 MVVM 标杆（XAML 无 Click 事件，code-behind 仅 InitializeComponent + UserControl 根）",
        !hasClickHandler && cs.Contains("InitializeComponent();") && !cs.Contains("Click")
        && xaml.Contains("prism:ViewModelLocator.AutoWireViewModel=\"True\""));
}

// C7：Window.WindowStartupLocation 是**普通 CLR 属性**（Window 上没有对应的 DependencyProperty），
//     而 Style 的 Setter.Property 只能指向 DependencyProperty → 裸写会抛 XamlParseException：
//     "属性 WindowStartupLocation 不是 DependencyProperty..."（用户实锤）。
//     ★ 正确写法 = Prism 附加属性 prism:Dialog.WindowStartupLocation
//       （Prism.Dialogs.Dialog 用 RegisterAttached 注册，变更回调里 if (sender is Window w)
//        w.WindowStartupLocation = ...；DialogService 只读 WindowStyle，不读内容视图上的该值）。
var viewDir = Path.Combine(repoRoot, "src", "ElectricalModule", "Views");
var badStartupLoc = new List<string>();
var goodStartupLoc = 0;
foreach (var f in Directory.GetFiles(viewDir, "*.xaml"))
{
    var text = StripComments(File.ReadAllText(f));
    if (Regex.IsMatch(text, @"Setter\s+Property\s*=\s*""WindowStartupLocation"""))
        badStartupLoc.Add(Path.GetFileName(f));
    if (text.Contains("prism:Dialog.WindowStartupLocation")) goodStartupLoc++;
}
Check("C7 对话框 WindowStyle 内不得裸写 Setter Property=\"WindowStartupLocation\"（非 DP，必抛 XamlParseException）",
    badStartupLoc.Count == 0,
    badStartupLoc.Count == 0 ? "0 处" : string.Join(", ", badStartupLoc));
Check("C7b 对话框定位一律用附加属性 prism:Dialog.WindowStartupLocation",
    goodStartupLoc >= mvvmViews.Length, $"{goodStartupLoc} 个视图");

// C8：窗口尺寸与根 UserControl 尺寸**不得双写**。
//     Window 的 Width/Height 是「含标题栏与边框」的外框尺寸，客户区 = 外框 − 非客户区
//     （150% DPI 实测：980×680 的窗口客户区只有 965×643）。若根 UserControl 也写死同样的
//     980×680，它就会比客户区高 37px —— 布局按 680 排，最底下那一行（正是「确定/取消」
//     按钮条）只露出 9px，用户看到的就是「底部按钮区被截断」。
//     ★ 正确写法：尺寸只在 WindowStyle 里写一次，UserControl 不写 → 自动拉伸填满客户区。
var doubleSized = new List<string>();
var sizedDialogs = 0;
foreach (var f in Directory.GetFiles(viewDir, "*.xaml"))
{
    var text = StripComments(File.ReadAllText(f));
    if (!text.Contains("prism:Dialog.WindowStyle")) continue;
    var rootEnd = text.IndexOf('>');
    if (rootEnd < 0) continue;
    var root = text.Substring(0, rootEnd + 1);
    var styleIdx = text.IndexOf("prism:Dialog.WindowStyle", StringComparison.Ordinal);
    var styleBlock = text.Substring(styleIdx, Math.Min(2000, text.Length - styleIdx));

    bool ucW = Regex.IsMatch(root, @"(?<![\w:])Width\s*=\s*""");
    bool ucH = Regex.IsMatch(root, @"(?<![\w:])Height\s*=\s*""");
    bool winW = Regex.IsMatch(styleBlock, @"Setter\s+Property\s*=\s*""Width""");
    bool winH = Regex.IsMatch(styleBlock, @"Setter\s+Property\s*=\s*""Height""");
    if (winW || winH) sizedDialogs++;
    if ((ucW && winW) || (ucH && winH))
        doubleSized.Add(Path.GetFileName(f));
}
Check("C8 窗口尺寸与根 UserControl 尺寸不得双写（客户区比外框矮 37px，底部按钮条必被裁）",
    doubleSized.Count == 0,
    doubleSized.Count == 0 ? $"{sizedDialogs} 个自定尺寸对话框均只在 WindowStyle 里写一次"
                           : string.Join(", ", doubleSized));

// C9：底部操作条按钮统一引用 VSCodeRunButton（扁平圆角 + 明确的悬停/按下态）。
//     不引用就会退回系统默认 Button chrome：hover 时被系统色刷掉自定 Background，
//     深色主题下表现为"点一下按钮突然变白/变灰"，与其余模块的观感割裂。
var missingRunStyle = new List<string>();
foreach (var name in mvvmViews)
{
    var xaml = StripComments(File.ReadAllText(Path.Combine(viewDir, name + ".xaml")));
    foreach (Match m in Regex.Matches(xaml, @"<Button\b(?:[^>""']|""[^""]*""|'[^']*')*?/?>", RegexOptions.Singleline))
    {
        var tag = m.Value;
        var cm = Regex.Match(tag, @"Content\s*=\s*""([^""]*)""");
        if (!cm.Success) continue;
        var text = cm.Groups[1].Value.Trim();
        // 只认底部动作文案：确定* / 取消 / 关闭 / 应用 (A) / 应用配置…
        // （排除内容区的「应用到画布」这类同前缀按钮）
        if (!Regex.IsMatch(text, @"^(确定|取消|关闭)|^应用(\s*\(|配置|$)")) continue;
        if (!tag.Contains("Style=")) missingRunStyle.Add($"{name}:{text}");
    }
}
Check("C9 底部按钮（确定/取消/关闭/应用）统一引用 VSCodeRunButton 样式",
    missingRunStyle.Count == 0,
    missingRunStyle.Count == 0 ? "全部已引用" : string.Join(", ", missingRunStyle));

Console.WriteLine();
Console.WriteLine($"========== 汇总: {pass} PASS / {fail} FAIL ==========");
return fail == 0 ? 0 : 1;

// ════════════════════════════════════════════════════════════════════════════
// 测试辅助类型
// ════════════════════════════════════════════════════════════════════════════

/// <summary>A 部分的结果回传测试窗口（实现 IModalDialogResult）。</summary>
public class ResultWindow : Window, IModalDialogResult
{
    public bool? ModalResult { get; set; }
}

/// <summary>T11 用的最小树节点模型（复刻功能定义目录树：Name + Children）。</summary>
public class SelNode
{
    public SelNode(string name, List<SelNode>? children = null)
    {
        Name = name;
        Children = children ?? new List<SelNode>();
    }

    public string Name { get; }

    public List<SelNode> Children { get; }
}

/// <summary>B 部分的 Prism 测试对话框 View（零交互逻辑，纯 MVVM 标杆形态）。</summary>
public partial class VerifyDlgView : UserControl
{
    public VerifyDlgView() => Content = new TextBlock { Text = "verify dialog content", Margin = new Thickness(20) };
}

/// <summary>B 部分的 Prism 测试对话框 VM（IDialogAware + DialogCloseListener）。</summary>
public class VerifyDlgVM : BindableBase, IDialogAware
{
    public string Title => "验证对话框";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        // 模拟用户点「确定」：非模态窗口上 Prism 的关闭链路会碰 DialogResult，
        // 这里验证它不会抛 InvalidOperationException（.NET 10 非模态禁设 DialogResult）。
        if (parameters.GetValue<bool>("AutoClose"))
        {
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() =>
                RequestClose.Invoke(new DialogResult(ButtonResult.OK))),
                DispatcherPriority.Background);
        }
    }
}
