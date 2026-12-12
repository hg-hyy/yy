// ============================================================
// TreeScrollRepro —— 电气工程树「双击图纸 → 树左移被裁」最小复现台
//
// 背景：两轮修复（RequestBringIntoView 处理器挂在 TreeView 上）都无效。
// 假设：ScrollViewer（TreeView 模板内部）的**类处理程序**在事件冒泡到
//   TreeView 之前就完成了 MakeVisible 水平滚动 —— 路由顺序是
//   TreeViewItem → ItemsPresenter → ScrollContentPresenter → ScrollViewer → TreeView，
//   挂在 TreeView 上的实例处理器“看到”事件时滚动早已发生，e.Handled=true 太迟。
// 本台对照三种挂法：
//   A. 处理器挂 TreeView（= 线上旧方案）
//   B. 处理器挂 TreeViewItem（ItemContainerStyle EventSetter，= 建议方案）
//   C. 完全不拦截（基线）
// 判据：选中深层节点后 scrollViewer.HorizontalOffset —— A/C > 0（ bug 复现 ），B = 0（修复）。
// ============================================================
using System.Windows;
using System.Windows.Controls;

namespace TreeScrollRepro;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var app = new Application();
        var win = new Window
        {
            Title = "TreeScrollRepro",
            Width = 900,
            Height = 420,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Topmost = true,
            Content = BuildUi(),
        };
        win.Show();
        win.Activate();

        // 等两帧布局稳定
        Pump(app);
        Pump(app);

        var results = new List<string>();
        foreach (var (name, sv) in Trees)
        {
            var tree = (TreeView)sv.Content;
            Console.WriteLine($"[{name}] ExtentWidth={sv.ExtentWidth:0.#} ViewportWidth={sv.ViewportWidth:0.#} 初始Offset={sv.HorizontalOffset:0.#}");
            // ① 选中第 3 层第 3 个节点（模拟双击图纸后的选中同步）
            var deep = FindDeep(tree, 3);
            Log.Entries.Clear();
            deep.IsSelected = true;
            deep.Focus();
            Pump(app);
            double afterSelect = sv.HorizontalOffset;
            // ② 折叠再展开根节点（对应用户补充的现象："折叠项目也会出现"）
            var root = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
            root.IsExpanded = false;
            Pump(app);
            double afterCollapse = sv.HorizontalOffset;
            root.IsExpanded = true;
            Pump(app);
            results.Add($"{name,-30} 选中后={afterSelect:0.##} 折叠后={afterCollapse:0.##} 最终={sv.HorizontalOffset:0.##} 触发={Log.Entries.Count}");
        }

        win.Close();
        Console.WriteLine("── 复现结果（offset > 0 = 树被水平滚动 = 左移截断） ──");
        foreach (var r in results) Console.WriteLine("  " + r);
        // 判定：基线必须复现（选中后 > 0）；三种拦截配置必须全部为 0
        var baseline = results[^1];
        var baselineBad = System.Text.RegularExpressions.Regex.Match(baseline, @"选中后=([\d.]+)").Groups[1].Value;
        var guarded = results.Take(results.Count - 1);
        var guardedAllZero = guarded.All(r => r.Contains("最终=0 "));
        var ok = double.Parse(baselineBad) > 0 && guardedAllZero;
        Console.WriteLine(ok
            ? "结论：基线复现左移（选中后 offset=" + baselineBad + "）；TreeView 级 / TreeViewItem 级 / 双保险三种拦截均为 0 —— 拦截有效。"
            : "结论：与预期不符，请看上面各行偏移量。");
        Environment.Exit(ok ? 0 : 2);
    }

    private static void Pump(Application app)
    {
        app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
    }

    private static TreeViewItem FindDeep(TreeView tree, int depth)
    {
        TreeViewItem cur = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
        for (int d = 1; d < depth; d++)
        {
            cur.IsExpanded = true;
            cur = (TreeViewItem)cur.ItemContainerGenerator.ContainerFromIndex(0);
        }
        return cur;
    }

    private static UIElement BuildUi()
    {
        Trees.Clear();
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10) };

        // ★ 关键：线上电气工程树**没有**设 ScrollViewer.HorizontalScrollBarVisibility（默认 Auto）
        //   ⇒ content 可以溢出、可以水平滚（复现台 D 已证实）。A/B 也必须用 Auto 才有可比性。
        Trees.Add(("A:处理器挂TreeView(旧方案)", MakeTree(handlerOnTree: true, faithful: true)));
        Trees.Add(("A2:旧方案+生产同款注册(无handledEventsToo)", MakeTree(handlerOnTreeNoHandledToo: true, faithful: true)));
        Trees.Add(("B:处理器挂TreeViewItem(新方案)", MakeTree(handlerOnItem: true, faithful: true)));
        Trees.Add(("E:双保险(生产最终配置)", MakeTree(handlerOnTreeNoHandledToo: true, handlerOnItem: true, faithful: true)));
        Trees.Add(("C:不拦截(基线)", MakeTree(faithful: true)));
        foreach (var (_, sv) in Trees) panel.Children.Add(sv);
        return panel;
    }

    private static readonly List<(string, ScrollViewer)> Trees = new();

    private static ScrollViewer MakeTree(bool handlerOnTree = false, bool handlerOnTreeNoHandledToo = false,
        bool handlerOnItem = false, bool faithful = false)
    {
        var sv = new ScrollViewer
        {
            Width = 250,
            Height = 300,
            // ★ TreeView 默认模板的内部 ScrollViewer 就是 CanContentScroll=True（按条目滚动），
            //   复现台必须同款，否则测的是另一套滚动语义。
            CanContentScroll = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, // 线上同款：未设该附加属性=默认 Auto
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var tv = new TreeView();
        if (handlerOnTree)
            tv.AddHandler(FrameworkElement.RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(OnTreeLevel), true);
        if (handlerOnTreeNoHandledToo)
            // ★ 生产同款：XAML RequestBringIntoView="..." 等价于 AddHandler(..., handledEventsToo: false)
            tv.AddHandler(FrameworkElement.RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(OnTreeLevel));
        tv.ItemContainerStyle = MakeItemStyle(handlerOnItem, faithful);

        // 造一棵三层树；faithful 模式复刻产品模板形状：
        //   Border(Padding 2,1) > Grid(Margin 5,0,0,0; 列 16px + *) > TextBlock(长中文, 不换行)
        var root = new TreeViewItem { Header = MakeHeader("📁 电机启保停控制工程项目（名称很长）"), IsExpanded = true };
        for (int i = 0; i < 3; i++)
        {
            var l2 = new TreeViewItem { Header = MakeHeader("📂 EFS1 原理图文档类型分组（名称很长）"), IsExpanded = true };
            for (int j = 0; j < 3; j++)
                l2.Items.Add(new TreeViewItem { Header = MakeHeader($"📄 PLC 控制电机启保停原理图 第{i}组第{j}张（标题很长很长）") });
            root.Items.Add(l2);
        }
        tv.Items.Add(root);
        sv.Content = tv;
        return sv;
    }

    /// <summary>复刻产品 ItemTemplate 的 header 形状（Border > Grid(16 + *) > TextBlock 长文本不换行）。</summary>
    private static UIElement MakeHeader(string text)
    {
        var grid = new Grid { Margin = new Thickness(5, 0, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new TextBlock { Text = "📄", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { Text = text, FontSize = 11, VerticalAlignment = CenterAlias() };
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(label, 1);
        grid.Children.Add(icon);
        grid.Children.Add(label);
        return new Border { Padding = new Thickness(2, 1, 2, 1), Child = grid };
    }

    private static VerticalAlignment CenterAlias() => VerticalAlignment.Center;

    private static Style MakeItemStyle(bool handlerOnItem, bool faithful = false)
    {
        var style = new Style(typeof(TreeViewItem));
        if (faithful)
        {
            // 产品同款：HorizontalContentAlignment=Stretch（长文本把 content 撑宽 → 溢出 → 可水平滚）
            style.Setters.Add(new Setter(TreeViewItem.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            style.Setters.Add(new Setter(FrameworkElement.CursorProperty, System.Windows.Input.Cursors.Hand));
        }
        if (handlerOnItem)
            style.Setters.Add(new EventSetter(FrameworkElement.RequestBringIntoViewEvent,
                new RequestBringIntoViewEventHandler(OnItemLevel)));
        return style;
    }

    // ===== 两种拦截挂法（除挂点外逻辑相同：接管 + 只做垂直滚动）=====
    private static void OnTreeLevel(object sender, RequestBringIntoViewEventArgs e)
    {
        Log.Add("TreeView级处理器触发");
        e.Handled = true;
        VerticalOnly(sender);
    }

    private static void OnItemLevel(object sender, RequestBringIntoViewEventArgs e)
    {
        Log.Add("TreeViewItem级处理器触发");
        e.Handled = true;
        VerticalOnly(sender);
    }

    private static void VerticalOnly(object sender)
    {
        if (sender is not FrameworkElement fe) return;
        var sv = FindAncestor<ScrollViewer>(fe);
        if (sv == null) return;
        double top = fe.TranslatePoint(new Point(), sv).Y;
        double bottom = top + fe.ActualHeight;
        if (top < 4) sv.ScrollToVerticalOffset(sv.VerticalOffset + top - 8);
        else if (bottom > sv.ViewportHeight - 4)
            sv.ScrollToVerticalOffset(sv.VerticalOffset + (bottom - sv.ViewportHeight) + 8);
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        }
        return null;
    }
}

// 事件触发顺序记录（验证路由理论用）
public static class Log
{
    public static readonly List<string> Entries = new();
    public static void Add(string s) => Entries.Add(s);
}
