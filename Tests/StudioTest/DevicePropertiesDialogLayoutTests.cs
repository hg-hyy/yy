// ─────────────────────────────────────────────────────────────────────────────
// 「元件属性」弹窗布局回归（离屏渲染，铁律11 最小复现台范式）
//
// 背景（2026-10-23 用户报障截图：弹窗只剩一个 Tab、内容空白）：
//   根因是加顶部标题行后，底部确认条仍挂 Grid.Row="1"（与 TabControl 同格），
//   不透明背景把 TabControl 盖住，TabPanel 只从 Padding 边缘露出一个头。
//   本测试固化该场景：全部 Tab 必须可见、TabControl 不许被压扁、底部条在下半部。
//   Tab 数随属性表合并调整过（d7c57879 删掉「元件(画布)」），所以断言按 XAML 实际数量取。
// ─────────────────────────────────────────────────────────────────────────────
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Core.Models;
using ElectricalModule.ViewModels;
using ElectricalModule.Views;
using FluentAssertions;
using Moq;
using Prism.Dialogs;
using Xunit;

namespace StudioTest;

// ★ Application.Current 是进程级单例，创建后无法官方注销；多个 WPF 测试类并行
//   加载 Shared 资源字典 / 切换 Dispatcher 时会互相踩踏（实测 3 条偶发
//   ThemeManager.LastIndexOfFluentThemeDictionary NRE）。统一纳入本 Collection
//   并禁用并行，保证这些类与全测试集的其它类串行执行。
[CollectionDefinition("WpfApplication", DisableParallelization = true)]
public class WpfApplicationCollectionDefinition { }

/// <summary>
/// WPF 测试的**进程内唯一宿主**（2026-12-07 重写）。
///
/// <para><b>为什么必须唯一</b>：<c>Application</c> 一个 AppDomain 只能创建一次，而且
/// WPF 内部的"已创建"标志**不会**因为 <c>Application.Current</c> 被反射置空而复位 ——
/// 之后再 <c>new Application()</c> 一律抛「不能在同一 AppDomain 中创建多个 System.Windows.Application 实例」。
/// 这正是仓库内跑全量时 21 条 MainWindow 用例 + 2 条 QuestionNavigator 用例一起红的根因
/// （`ElectricalBridgeThreadingTests` 过去用反射清静态 + 自建 Application）。</para>
///
/// <para><b>现在的模型</b>：一条常驻 STA 线程创建 Application 并 <c>Dispatcher.Run()</c> 常驻泵消息；
/// 谁需要 WPF 就 <see cref="EnsureStarted"/> / <see cref="RunOnUi(Action)"/>，**谁都不许再 new**。
/// 泵常驻还顺带解决了"Application 所在线程已结束 ⇒ <c>Dispatcher.InvokeAsync</c> 打空"的老问题。</para>
/// </summary>
internal static class WpfTestApp
{
    /// <summary>与产品 App.xaml 合并顺序一致的全量共享字典。</summary>
    internal static readonly string[] SharedDictionaries =
    {
        "codicon.xaml", "Converters.xaml", "DarkTheme.xaml", "MenuItemStyle.xaml",
        "ButtonStyle.xaml", "TreeViewStyle.xaml", "SosTreeViewStyle.xaml",
        "LocalTreeViewStyle.xaml", "GridSplitterStyle.xaml", "ScrollBarStyle.xaml",
        "ControlStyles.xaml", "RibbonStyle.xaml",
    };

    private static readonly object HostGate = new();
    private static Application? _app;
    private static System.Windows.Threading.Dispatcher? _ui;

    /// <summary>唯一的 Application（已加载共享字典）。</summary>
    internal static Application App
    {
        get { EnsureStarted(); return _app!; }
    }

    /// <summary>唯一 WPF 宿主线程的 Dispatcher（常驻消息泵，可直接 Invoke）。</summary>
    internal static System.Windows.Threading.Dispatcher Ui
    {
        get { EnsureStarted(); return _ui!; }
    }

    internal static void RunOnUi(Action action) => Ui.Invoke(action);

    internal static T RunOnUi<T>(Func<T> func) => Ui.Invoke(func);

    /// <summary>幂等启动宿主；首次调用会阻塞到 Application 与字典就绪。</summary>
    internal static void EnsureStarted()
    {
        lock (HostGate)
        {
            if (_ui is not null) return;

            using var ready = new ManualResetEventSlim();
            Exception? error = null;
            Application? app = null;
            System.Windows.Threading.Dispatcher? dispatcher = null;

            var thread = new Thread(() =>
            {
                try
                {
                    // 若别的测试已抢先创建（理论上不该有），直接复用 —— 绝不再 new 第二个
                    app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

                    foreach (var name in SharedDictionaries) EnsureDictionary(app, name);

                    // ChatPanel.xaml 带 AutoWireViewModel=True，测试环境没有 DryIoc 容器 ⇒ 用替身顶掉
                    Prism.Mvvm.ViewModelLocationProvider.Register(
                        typeof(ChatModule.Views.ChatPanel).ToString(), () => new object());

                    dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                }
                catch (Exception ex) { error = ex; }

                ready.Set();
                System.Windows.Threading.Dispatcher.Run();   // 常驻：Application 不被回收，Invoke 才有泵
            })
            {
                IsBackground = true,
                Name = "wpf-test-host",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            if (!ready.Wait(TimeSpan.FromSeconds(15)))
                throw new InvalidOperationException("WPF 测试宿主启动超时（15s）");
            if (error is not null)
                throw new InvalidOperationException("WPF 测试宿主初始化失败：" + error.Message, error);

            _app = app;
            _ui = dispatcher;
        }
    }

    internal static void EnsureDictionary(Application app, string name)
    {
        var uri = new Uri($"pack://application:,,,/Shared;component/Resources/{name}");
        if (app.Resources.MergedDictionaries.Any(d => d.Source == uri)) return;
        try
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = uri });
        }
        catch { /* 单个字典缺失不致命 */ }
    }
}

[Collection("WpfApplication")]
public class DevicePropertiesDialogLayoutTests
{
    private static DevicePropertiesDialog BuildDialog()
    {
        // 测试进程无 App.xaml：由共享宿主加载 Shared 资源字典（与产品 App.xaml 同一批），
        // 否则 XAML 的 StaticResource（VSCodeRunButton 等）在 parse 阶段即抛。
        // ★ 2026-12-07：不再自己 new Application —— 见 WpfTestApp 的说明。
        WpfTestApp.EnsureStarted();

        var vm = new DevicePropertiesDialogViewModel(Mock.Of<IDialogService>());
        vm.OnDialogOpened(new DialogParameters
        {
            {
                "SelectedComponent", new SelectedComponentInfo
                {
                    Id = "t1", Name = "箱", SymbolType = "Sys_Cabinet", SymbolName = "控制箱",
                    IsNodeSelected = true, IsSystemSymbol = true, Width = 300, Height = 76,
                    CabinetType = "GPDB", GlandTop = 2, GlandBottom = 10,
                }
            },
            { "CabinetMode", true },
        });
        // XAML 的 AutoWireViewModel=True 在构造时即触发；产品里由 DryIoc 工厂接管，
        // 测试里手动设默认工厂返回预构造 VM（与容器行为一致）
        ViewModelLocationProvider.SetDefaultViewModelFactory(_ => vm);
        return new DevicePropertiesDialog();
    }

    [Fact]
    public void DialogLayout_AllTabsVisible_ControlCabinetTabWorks()
    {
        Exception? err = null;
        string report = "";
        var t = new System.Threading.Thread(() =>
        {
            try
            {
                var dlg = BuildDialog();
                dlg.Measure(new Size(980, 680));
                dlg.Arrange(new Rect(0, 0, 980, 680));
                dlg.UpdateLayout();

                var tabs = new List<TabItem>();
                void Walk(DependencyObject o)
                {
                    for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
                    {
                        var c = VisualTreeHelper.GetChild(o, i);
                        if (c is TabItem ti) tabs.Add(ti);
                        Walk(c);
                    }
                }
                Walk(dlg);
                var visible = tabs.FindAll(x => x.Visibility == Visibility.Visible);

                // 底部确认条必须在窗口下半部（曾被 Grid.Row 错误盖住 TabControl）
                var okBtn = dlg.FindVisualChildren<Button>().First(b => b.Content?.ToString() == "确定");
                // 离屏控件无 PresentationSource，PointToScreen 不可用 → 用相对弹窗的视觉变换
                var okRel = okBtn.TransformToVisual(dlg).Transform(new Point(0, 0));

                report = $"visibleTabs={visible.Count}/{tabs.Count} okBtnY={(int)okRel.Y} tabH={(int)dlg.FindVisualChildren<TabControl>().First().ActualHeight}";
                tabs.Count.Should().BeGreaterThanOrEqualTo(5);
                visible.Count.Should().Be(tabs.Count);   // 判据是「一个都没被藏」，Tab 增减不用改测试
                dlg.FindVisualChildren<TabControl>().First().ActualHeight.Should().BeGreaterThan(300);
                okRel.Y.Should().BeGreaterThan(400);   // 底部确认条在窗口下半部
            }
            catch (Exception e) { err = e; }
        });
        t.SetApartmentState(System.Threading.ApartmentState.STA);
        t.Start();
        t.Join();
        if (err != null) throw err;
    }
}

/// <summary>视觉树查找扩展（测试用）。</summary>
internal static class VisualTreeTestExtensions
{
    public static IEnumerable<T> FindVisualChildren<T>(this DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) yield return t;
            foreach (var c in FindVisualChildren<T>(child)) yield return c;
        }
    }
}
