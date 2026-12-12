// ─────────────────────────────────────────────────────────────────────────────
// verify-git-statusbar —— 状态栏 Git 项回归
//
// 需求（2026-10-22）：
//   1. 状态栏"项目信息"前面显示 git 更改数 + 分支名；
//   2. 点击更改数 → 切换到 git 更改面板（GitOpenChangesPanelEvent → Shell 导航）；
//   3. 点击分支名 → 弹出面板快速切换/新建分支，UI 复用 GitControlView 的分支下拉
//      （抽成共享控件 GitBranchPickerView，两处同一单例数据源）。
//
// 本工具在真 STA 线程 + Application 上构造两个宿主视图，钉死：
//   A 接线：GitStatusBarView 的 DataContext/分支选择器数据源/更改数命令；
//   B 事件：执行更改数命令确实发布 GitOpenChangesPanelEvent（Shell 订阅即导航）；
//   C 复用：GitControlView 与状态栏的分支选择器指向同一个 GitViewModel 单例；
//   D 弹层参数：状态栏用 Top/300/偏移-20（靠窗口底部向上弹、收窄、贴右缘往左拉），面板用 Bottom/280；
//   E 真实仓库：开一个临时 git 仓库，更改数/分支/筛选列表正确（与面板同源）；
//   G 弹层状态隔离：弹层的一次性状态（开合/筛选/页签/新建行）在每实例的
//     GitBranchPickerViewModel 上，不在 GitViewModel 单例上——状态栏展开弹层
//     不得联动左侧面板的弹窗（2026-10-22 缺陷：两边筛选/新建草稿也不得互串）。
//
// 注意：GitViewModel 必须用 Post 到 STA 的 IUiDispatcher（与生产 WpfUiDispatcher 一致）。
// 用测试那套 InlineDispatcher 会让快照事件在线程池线程上同步改集合，
// 撞上已绑定控件直接抛异常、把事件调用链打断（状态栏 VM 收不到快照）——本工具踩过。
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Core.Events;
using GitModule.Events;
using GitModule.Infrastructure;
using GitModule.Models;
using GitModule.Services;
using GitModule.ViewModels;
using GitModule.Views;
using LibGit2Sharp;
using Prism.Events;

Console.OutputEncoding = System.Text.Encoding.UTF8;

int pass = 0, fail = 0;
void Check(string name, bool ok, string? detail = null)
{
    if (ok) { pass++; Console.WriteLine($"  PASS  {name}"); }
    else { fail++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  → " + detail)}"); }
}

// ── 无仓库时也能构造的 Git 服务栈（与 StudioTest 的 GitViewModelTests 同款） ──
var events = new EventAggregator();
var log = new TraceGitLog();
var manager = new GitRepositoryManager(log);
var coordinator = new GitOperationCoordinator();
var runner = new GitOperationRunner(manager, coordinator, log);
var status = new GitStatusService();
var git = new GitService(manager, status, runner);

string? repoRoot = null;
var sta = new Thread(() =>
{
    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
    // 本线程没有 Application.Run，不会自动安装 DispatcherSynchronizationContext。
    // GitViewModel 全程 ConfigureAwait(true)，不装上下文 Continuation 会掉到线程池，
    // 进而跨线程摸 WPF 按钮（RaiseCanExecuteChanged → ButtonBase.UpdateCanExecute）直接抛。
    SynchronizationContext.SetSynchronizationContext(
        new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

    // GitModule 的视图用 {StaticResource Codicon}（定义在 Shared/codicon.xaml），
    // 工具没有 App.xaml，这里按 App.xaml 的顺序手动合并，保持与生产一致的资源查找链。
    app.Resources.MergedDictionaries.Add(new ResourceDictionary
    {
        Source = new Uri("pack://application:,,,/Shared;component/Resources/codicon.xaml", UriKind.Absolute)
    });
    app.Resources.MergedDictionaries.Add(new ResourceDictionary
    {
        Source = new Uri("pack://application:,,,/Shared;component/Resources/Converters.xaml", UriKind.Absolute)
    });

    var ui = new StaDispatcher(Dispatcher.CurrentDispatcher);
    var gitVm = new GitViewModel(
        git,
        new GitBranchService(runner, status),
        new GitRemoteService(manager, coordinator, status, runner, new NullGitCredentialProvider(), log),
        new GitHistoryService(runner),
        ui,
        new StubGitDialogService(),
        events);
    var statusVm = new GitStatusIndicatorViewModel(git, ui, events);

    // ── A：状态栏视图接线 ────────────────────────────────────────────────
    // 先不放进窗口：A2/A3/B/C/D 只查逻辑树与 ViewModel，无仓库时内容还是 Collapsed，
    // 这时候进窗口会量成 0 高、之后转可见也不会重新测量（视觉渲染放到最后做）。
    var statusBar = new GitStatusBarView(statusVm, gitVm);
    Check("A1 状态栏 DataContext = GitStatusIndicatorViewModel",
        ReferenceEquals(statusBar.DataContext, statusVm));

    // x:Name 生成的字段是 internal，跨程序集不可见 → 走逻辑树取共享控件
    var statusPicker = FindChild<GitBranchPickerView>(statusBar);
    Check("A2 状态栏内嵌分支选择器（GitBranchPickerView）", statusPicker != null);
    Check("A3 状态栏分支选择器数据源 = GitViewModel 单例",
        statusPicker != null && ReferenceEquals(statusPicker.Git, gitVm));

    // ── B：点击更改数 → 发布 GitOpenChangesPanelEvent ───────────────────
    int eventCount = 0;
    events.GetEvent<GitOpenChangesPanelEvent>()
        .Subscribe(() => eventCount++, ThreadOption.PublisherThread);
    statusVm.OpenChangesPanelCommand.Execute(null);
    Check("B1 执行更改数命令发布 GitOpenChangesPanelEvent", eventCount == 1,
        $"eventCount={eventCount}");

    // ── C：GitControlView 复用同一控件、同一数据源 ──────────────────────
    var control = new GitControlView(gitVm);
    var controlPicker = FindChild<GitBranchPickerView>(control);
    Check("C1 面板内嵌同一个分支选择器控件类型",
        controlPicker != null && controlPicker.GetType() == statusPicker?.GetType());
    Check("C2 面板分支选择器数据源 = 同一个 GitViewModel 单例",
        controlPicker != null && ReferenceEquals(controlPicker.Git, gitVm));

    // 弹层的一次性状态实例（每处视图一个，互不共享）
    var statusPickerVm = statusPicker?.DataContext as GitBranchPickerViewModel;
    var controlPickerVm = controlPicker?.DataContext as GitBranchPickerViewModel;
    Check("C3 两处弹层各自持有独立的状态实例（不是同一个对象）",
        statusPickerVm != null && controlPickerVm != null
        && !ReferenceEquals(statusPickerVm, controlPickerVm));

    // ── D：弹层参数（状态栏靠底部向上弹、收窄、贴右缘左移；面板向下弹） ──────
    Check("D1 状态栏弹层 Placement=Top（窗口底部向上弹出）",
        statusPicker != null && statusPicker.PopupPlacement == PlacementMode.Top);
    Check("D2 状态栏弹层宽度=300（靠右收窄，防超出屏幕右缘）",
        statusPicker != null && Math.Abs(statusPicker.PopupWidth - 300) < 0.01);
    Check("D3 面板弹层 Placement=Bottom（默认，保持原行为）",
        controlPicker != null && controlPicker.PopupPlacement == PlacementMode.Bottom);
    Check("D4 面板弹层宽度=280（窄于面板默认宽度 300，防超出面板右缘）",
        controlPicker != null && Math.Abs(controlPicker.PopupWidth - 280) < 0.01);
    Check("D5 状态栏弹层水平偏移=-20（贴屏幕右缘，HorizontalOffset 往左拉）",
        statusPicker != null && Math.Abs(statusPicker.PopupHorizontalOffset - (-20)) < 0.01,
        $"offset={statusPicker?.PopupHorizontalOffset}");
    Check("D6 面板弹层水平偏移=0（不受状态栏偏移影响）",
        controlPicker != null && Math.Abs(controlPicker.PopupHorizontalOffset) < 0.01);

    // ── E：真实仓库的文案（与面板同源快照） ─────────────────────────────
    repoRoot = Path.Combine(Path.GetTempPath(), "verify-git-statusbar-" + Guid.NewGuid().ToString("N")[..8]);
    Repository.Init(repoRoot);   // 注意：LibGit2Sharp 的 Init 返回 string（路径），不是 Repository
    using (var repo = new Repository(repoRoot))
    {
        File.WriteAllText(Path.Combine(repoRoot, "a.txt"), "hello\n");
        Commands.Stage(repo, "a.txt");
        var sig = new Signature("t", "t@t", DateTimeOffset.Now);
        repo.Commit("init", sig, sig, new CommitOptions { PrettifyMessage = false });
    }
    File.WriteAllText(Path.Combine(repoRoot, "a.txt"), "changed\n");   // 制造 1 个更改

    PumpUntil(ui, gitVm.OpenRepositoryAsync(repoRoot));

    // ApplySnapshot 里 RefreshBranchesAsync 是 fire-and-forget，且要跨多个 dispatcher 回合，
    // 单次抽干队列可能赶上中间空档——有界地等到分支列表就绪（与面板下拉框同源）。
    WaitFor(() => gitVm.LocalBranches.Count > 0, 3000);

    Check("E1 打开仓库后 HasRepository=true", statusVm.HasRepository);
    Check("E2 更改数=1（与 Git 面板同源快照）", statusVm.ChangeCount == 1,
        $"ChangeCount={statusVm.ChangeCount}");
    Check("E3 HasChanges=true（数字显隐）", statusVm.HasChanges);
    Check("E4 更改数 ToolTip 含'点击打开更改面板'",
        statusVm.ChangeCountToolTip.Contains("点击打开更改面板"),
        statusVm.ChangeCountToolTip);
    Check("E5 分支文案 = 当前分支（面板/状态栏同源）",
        !string.IsNullOrWhiteSpace(gitVm.CurrentBranchDisplay)
        && gitVm.CurrentBranchDisplay == statusVm.BranchText,
        $"branch='{gitVm.CurrentBranchDisplay}' status='{statusVm.BranchText}'");
    Check("E6 分支弹层列表已填充（弹层有内容可选）",
        statusPickerVm!.FilteredBranches.Count > 0 || gitVm.LocalBranches.Count > 0,
        $"FilteredBranches={statusPickerVm!.FilteredBranches.Count} LocalBranches={gitVm.LocalBranches.Count}");

    // 弹层筛选框的数据链：BranchFilter → FilteredBranches/HasFilteredBranches（每实例）
    statusPickerVm!.BranchFilter = "不存在的分支名";
    Check("E7 弹层筛选生效（无匹配时列表为空）",
        statusPickerVm!.FilteredBranches.Count == 0 && !statusPickerVm!.HasFilteredBranches);
    statusPickerVm!.BranchFilter = "";

    // 没有打开仓库的指示器 → 状态栏整体隐藏（Visibility 绑 HasRepository）
    var idleGit = new GitService(manager, new GitStatusService(), runner);
    var idleVm = new GitStatusIndicatorViewModel(idleGit, ui, events);
    Check("E8 无仓库时 HasRepository=false（状态栏整体隐藏）", !idleVm.HasRepository);

    // ── G：弹层状态隔离（2026-10-22 缺陷回归） ──────────────────────────
    // 缺陷：弹层开合/筛选/页签/新建行放在 GitViewModel 单例上，Popup.IsOpen TwoWay 绑同一个
    // 属性 → 状态栏一点开分支弹层，左侧面板的弹层跟着展开；一边的筛选词、新建草稿也互串。
    statusPickerVm!.IsOpen = true;
    Check("G1 状态栏展开弹层，面板弹层不联动",
        statusPickerVm!.IsOpen && !controlPickerVm!.IsOpen);

    statusPickerVm!.BranchFilter = "不存在的分支名";
    Check("G2 一边的筛选词不串到另一边",
        controlPickerVm!.FilteredBranches.Count > 0,
        $"controlFiltered={controlPickerVm!.FilteredBranches.Count}");
    statusPickerVm!.BranchFilter = "";

    statusPickerVm!.IsCreatingBranch = true;
    statusPickerVm!.NewBranchName = "草稿";
    Check("G3 一边的新建分支输入行/草稿不串到另一边",
        statusPickerVm!.IsCreatingBranch && !controlPickerVm!.IsCreatingBranch
        && controlPickerVm!.NewBranchName.Length == 0);
    statusPickerVm!.IsCreatingBranch = false;
    statusPickerVm!.NewBranchName = "";

    // 选中分支：单例广播收起请求，两处弹层都收起（各自监听 BranchPopupCloseRequested）
    controlPickerVm!.IsOpen = true;
    var currentEntry = gitVm.LocalBranches.FirstOrDefault(b => b.IsCurrent);
    Check("G4 仓库里有当前分支可选中（广播有触发源）", currentEntry != null);
    gitVm.SelectBranchCommand.Execute(currentEntry);
    Check("G5 选中分支后两处弹层都收起（单例广播、各自收起）",
        !statusPickerVm!.IsOpen && !controlPickerVm!.IsOpen);

    // ── A4 + 视觉核查：仓库已打开，内容可见了再进窗口 ────────────────────
    // 绑定只在进入可视化树后才求值（否则 Button.Command 还是 null）。
    // 底色用主窗口状态栏的 statusBar.background（#492d22），否则浅色文字在白底上看不见。
    var statusBarHost = new Border
    {
        Background = new SolidColorBrush(Color.FromRgb(0x49, 0x2D, 0x22)),
        Padding = new Thickness(8, 2, 8, 2),
        Child = statusBar
    };
    var host = new Window
    {
        Content = statusBarHost,
        SizeToContent = SizeToContent.WidthAndHeight,
        WindowStyle = WindowStyle.ToolWindow,
        ShowInTaskbar = false,
        Left = 60,
        Top = 60
    };
    host.Show();
    host.UpdateLayout();

    var changeButton = FindButton(statusBar, b => b.Command == statusVm.OpenChangesPanelCommand);
    Check("A4 更改数按钮命令已接到 OpenChangesPanelCommand", changeButton != null);

    // 弹层偏移的运行时绑定链：Popup.HorizontalOffset ← PopupHorizontalOffset（ElementName=PickerRoot）。
    // DP 值对不代表绑定生效（绑定静默失败时 DP 照常有值），必须落到 Popup 元素上才算数。
    var statusPopup = FindChild<Popup>(statusBar);
    Check("A5 状态栏 Popup.HorizontalOffset 绑定生效=-20",
        statusPopup != null && Math.Abs(statusPopup.HorizontalOffset - (-20)) < 0.01,
        $"actual={statusPopup?.HorizontalOffset.ToString() ?? "Popup 未找到"}");
    Check("A6 状态栏 Popup.Placement 绑定生效=Top（同链路既有绑定，佐证 ElementName 解析正常）",
        statusPopup != null && statusPopup.Placement == PlacementMode.Top);

    // 渲染成 PNG（4x），人工确认"更改数 + 分支"排版与文案
    statusBarHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
    statusBarHost.Arrange(new Rect(new Point(0, 0), statusBarHost.DesiredSize));
    statusBarHost.UpdateLayout();
    var size = statusBarHost.DesiredSize;
    Console.WriteLine($"  [shot-size] {size.Width}x{size.Height}");
    var rtb = new RenderTargetBitmap(
        Math.Max(1, (int)(size.Width * 4)),
        Math.Max(1, (int)(size.Height * 4)),
        384, 384, PixelFormats.Pbgra32);
    rtb.Render(statusBarHost);
    var enc = new PngBitmapEncoder();
    enc.Frames.Add(BitmapFrame.Create(rtb));
    string shotPath = Path.Combine(Path.GetTempPath(), "verify-git-statusbar.png");
    using (var fs = File.Create(shotPath)) enc.Save(fs);
    Console.WriteLine($"  [shot] {shotPath}");

    // ── F：工作空间默认 git 管理 ────────────────────────────────────────
    // 启动/切换工作空间时 Shell 发 WorkspaceGitInitRequestedEvent（幂等 init + 打开），
    // 状态栏才有仓库可显示——用户报"重启后状态栏 git 项不出现"就是缺这一步。
    string wsRoot = Path.Combine(Path.GetTempPath(), "verify-git-ws-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(wsRoot);
    File.WriteAllText(Path.Combine(wsRoot, "a.txt"), "x\n");
    events.GetEvent<WorkspaceGitInitRequestedEvent>().Publish(wsRoot);
    WaitFor(() => Directory.Exists(Path.Combine(wsRoot, ".git")) && statusVm.HasRepository
                  && statusVm.ToolTip.Contains(wsRoot), 6000);
    Check("F1 发布工作空间接管事件后自动建仓（.git 已生成）",
        Directory.Exists(Path.Combine(wsRoot, ".git")));
    Check("F2 状态栏指示器切到该工作空间仓库（更改数/分支可见）", statusVm.HasRepository);
    Check("F3 该仓库未跟踪文件计入更改数（a.txt）", statusVm.ChangeCount >= 1,
        $"ChangeCount={statusVm.ChangeCount}");
    try { Directory.Delete(wsRoot, recursive: true); } catch { }

    host.Close();
    app.Shutdown();
});
sta.SetApartmentState(ApartmentState.STA);
sta.Start();
sta.Join();

Console.WriteLine();
Console.WriteLine($"========== 汇总: {pass} PASS / {fail} FAIL ==========");
if (repoRoot != null && Directory.Exists(repoRoot))
{
    try { Directory.Delete(repoRoot, recursive: true); } catch { /* 句柄未释放完也不影响结论 */ }
}
return fail == 0 ? 0 : 1;

// ── 辅助 ──────────────────────────────────────────────────────────────────

static void PumpUntil(StaDispatcher ui, Task task)
{
    var frame = new DispatcherFrame();
    task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
    Dispatcher.PushFrame(frame);   // 静态方法：驱动 STA 消息循环，把 Post 过来的工作跑完
    task.GetAwaiter().GetResult();
    // ContinueWith 跑在线程池上，可能早于排队的 Post（如 SnapshotChanged → Apply）执行，
    // 这里再把 dispatcher 队列抽干到 idle，保证快照已应用到状态栏 VM。
    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
}

/// <summary>有界等待：边抽干 dispatcher 队列边轮询，给跨多回合的异步链完成时间。</summary>
static void WaitFor(Func<bool> done, int timeoutMs)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (sw.ElapsedMilliseconds < timeoutMs)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        if (done()) return;
        Thread.Sleep(20);
    }
}

static T? FindChild<T>(DependencyObject root) where T : class
{
    // UserControl 的 Content 走模板，未加载时视觉树为空；逻辑树在 InitializeComponent 后即可用
    foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
    {
        if (child is T t) return t;
        var hit = FindChild<T>(child);
        if (hit != null) return hit;
    }
    return null;
}

static Button? FindButton(DependencyObject root, Func<Button, bool> pred)
{
    foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
    {
        if (child is Button b && pred(b)) return b;
        var hit = FindButton(child, pred);
        if (hit != null) return hit;
    }
    return null;
}

sealed class StaDispatcher : IUiDispatcher
{
    private readonly Dispatcher _d;
    public StaDispatcher(Dispatcher d) => _d = d;
    public void Post(Action action) => _d.BeginInvoke(action);
}

sealed class StubGitDialogService : IGitDialogService
{
    public bool Confirm(string message, string title) => false;
    public string? PickFolder(string title) => null;
    public (string Url, string TargetPath)? RequestClone(string? initialTargetFolder) => null;
}
