using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Shared.Controls;

/// <summary>
/// VS Code 风格分区面板：
/// - 折叠分区 → 只占标题行高度（25px）
/// - 展开分区 → 平均分配剩余高度，各自独立滚动
/// </summary>
public class SectionSplitPanel : Panel
{
    private const double HeaderHeight = 25.0;

    // ── 子元素加入视觉树时，挂钩 Expander 展开/折叠事件 ──────────────────
    protected override void OnVisualChildrenChanged(
        DependencyObject visualAdded, DependencyObject visualRemoved)
    {
        base.OnVisualChildrenChanged(visualAdded, visualRemoved);

        if (visualAdded is FrameworkElement fe)
            fe.Loaded += OnChildLoaded;
    }

    private void OnChildLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;

        // ContentPresenter 渲染内容是异步的，延迟一帧再查找 Expander
        fe.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            var expander = FindExpander(fe);
            if (expander == null) return;

            expander.Expanded += (_, _) => InvalidateMeasure();
            expander.Collapsed += (_, _) => InvalidateMeasure();
            InvalidateMeasure(); // 挂钩后立即重新测量
        }));
    }

    // ── 测量 ─────────────────────────────────────────────────────────────
    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count == 0) return availableSize;

        double totalH = double.IsInfinity(availableSize.Height) ? 500 : availableSize.Height;
        double totalW = double.IsInfinity(availableSize.Width) ? 300 : availableSize.Width;

        GetHeights(totalH, out double eachExpandedH);

        foreach (UIElement child in InternalChildren)
        {
            var exp = FindExpander(child);
            double h = IsCollapsed(exp) ? HeaderHeight : eachExpandedH;
            child.Measure(new Size(totalW, h));
        }

        return new Size(totalW, totalH);
    }

    // ── 排列 ─────────────────────────────────────────────────────────────
    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count == 0) return finalSize;

        GetHeights(finalSize.Height, out double eachExpandedH);

        double y = 0;
        foreach (UIElement child in InternalChildren)
        {
            var exp = FindExpander(child);
            double h = IsCollapsed(exp) ? HeaderHeight : eachExpandedH;
            child.Arrange(new Rect(0, y, finalSize.Width, h));
            y += h;
        }

        return finalSize;
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────
    private void GetHeights(double totalHeight, out double eachExpandedHeight)
    {
        int expandedCount = 0;
        double collapsedTotal = 0;

        foreach (UIElement child in InternalChildren)
        {
            var exp = FindExpander(child);
            if (IsCollapsed(exp))
                collapsedTotal += HeaderHeight;
            else
                expandedCount++;
        }

        eachExpandedHeight = expandedCount > 0
            ? Math.Max(HeaderHeight, (totalHeight - collapsedTotal) / expandedCount)
            : 0;
    }

    private static bool IsCollapsed(Expander exp) => exp != null && !exp.IsExpanded;

    /// <summary>在视觉子树中递归查找第一个 Expander</summary>
    private static Expander FindExpander(DependencyObject parent)
    {
        if (parent is Expander e) return e;

        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var result = FindExpander(VisualTreeHelper.GetChild(parent, i));
            if (result != null) return result;
        }
        return null;
    }
}