using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Core.Models;
using ExplorerModule.ViewModels;

namespace ExplorerModule.Views;

public partial class ExplorerPanel : UserControl
{

    public ExplorerPanel()
    {
        InitializeComponent();

        // ★ 展开状态记忆:两处"展开"来源都要接住——
        //   · 顶层分区是 Expander(ItemTemplate 里),
        //   · 子目录是 TreeViewItem.
        //   只认 DataContext 是 ExplorerItemModel 的事件,避免把模板内部控件的
        //   Expanded 也当成用户操作.
        AddHandler(TreeViewItem.ExpandedEvent, new RoutedEventHandler(OnNodeExpansionChanged));
        AddHandler(TreeViewItem.CollapsedEvent, new RoutedEventHandler(OnNodeExpansionChanged));
        AddHandler(Expander.ExpandedEvent, new RoutedEventHandler(OnNodeExpansionChanged));
        AddHandler(Expander.CollapsedEvent, new RoutedEventHandler(OnNodeExpansionChanged));

        // 关窗时 OnNavigatedFrom 不一定会被 Prism 调用,Unloaded 兜住最后一次落盘.
        Unloaded += (_, _) => (DataContext as ExplorerPanelViewModel)?.SaveExpansionStateNow();

        // ★ 2026-11-17:AI 打开文件后,把资源树滚动到该节点(IsSelected 不会自动滚动).
        //   View 才能拿到 TreeViewItem 容器,所以订阅放在这里而不是 VM.
        try
        {
            var ea = Prism.Ioc.ContainerLocator.Container.Resolve<Prism.Events.IEventAggregator>();
            ea.GetEvent<Core.Events.RevealTreeItemEvent>().Subscribe(OnRevealTreeItem, ThreadOption.UIThread);
        }
        catch
        {
            // 设计器 / 无容器环境:忽略,不影响界面
        }
    }

    /// <summary>
    /// 滚动到指定节点.TreeView 是虚拟化的:祖先刚展开时容器可能还没生成,
    /// 所以按 100ms 重试几次,找到就滚一次.
    /// </summary>
    private void OnRevealTreeItem(ExplorerItemModel node)
    {
        if (node == null) return;

        Dispatcher.BeginInvoke(new Action(async () =>
        {
            for (var i = 0; i < 10; i++)
            {
                UpdateLayout();
                var container = FindContainer(this, node);
                if (container != null)
                {
                    container.BringIntoView();
                    // 键盘焦点也给它:否则方向键还在原地,用户以为没选中
                    container.Focus();
                    return;
                }
                await Task.Delay(100);
            }
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static TreeViewItem? FindContainer(DependencyObject root, object dataContext)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TreeViewItem item && ReferenceEquals(item.DataContext, dataContext)) return item;

            var found = FindContainer(child, dataContext);
            if (found != null) return found;
        }
        return null;
    }

    private void OnNodeExpansionChanged(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: ExplorerItemModel })
            (DataContext as ExplorerPanelViewModel)?.ScheduleExpansionSave();
    }

    /// <summary>
    /// ★ 2026-10-25 修复"双击图纸后项目树左移,左侧被裁":
    ///   WPF 的 TreeViewItem 选中/聚焦时会发 RequestBringIntoView,ScrollViewer 会尝试把节点
    ///   **水平**滚入视野(本面板 HorizontalScrollBarVisibility=Disabled 时仍会滚动,只是不显示滚动条),
    ///   深层节点一旦被选中,整棵树就往左跑,左侧内容被裁且无法滚回.
    ///   这里拦截带水平分量的请求,只补一次垂直滚动.
    /// </summary>
    private void TreeView_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        // ★ RequestBringIntoViewEventArgs 没有 HorizontalDelta 属性 ⇒ 一律接管,
        //   再手动只做垂直滚动(水平方向彻底放弃,杜绝整棵树左移)
        e.Handled = true;

        try
        {
            var target = e.TargetObject as DependencyObject;
            if (target == null) return;
            var item = FindAncestor<TreeViewItem>(target);
            var sv = FindAncestor<ScrollViewer>(item as DependencyObject ?? target);
            if (item == null || sv == null) return;

            double top = item.TranslatePoint(new Point(), sv).Y;
            double bottom = top + item.ActualHeight;
            if (top < 4) sv.ScrollToVerticalOffset(sv.VerticalOffset + top - 8);
            else if (bottom > sv.ViewportHeight - 4)
                sv.ScrollToVerticalOffset(sv.VerticalOffset + (bottom - sv.ViewportHeight) + 8);
        }
        catch { /* 滚动失败不影响打开 */ }
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = VisualTreeHelper.GetParent(d);
        }
        return null;
    }

}
