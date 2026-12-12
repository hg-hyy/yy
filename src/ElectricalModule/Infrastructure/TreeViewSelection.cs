using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ElectricalModule.Infrastructure;

/// <summary>
/// TreeView.SelectedItem 是只读依赖属性（WPF 原生，无法直接双向绑定）——
/// 用本附加属性桥接到 VM，实现 MVVM 树选中。
/// 用法：&lt;TreeView infra:TreeViewSelection.SelectedItem="{Binding SelectedNode, Mode=TwoWay}" /&gt;
///
/// ★ 崩溃教训（System.InvalidOperationException：SelectedItem 已注册为只读）：
///   TreeView.SelectedItem 用 RegisterReadOnly 注册，外部 <c>SetValue(SelectedItemProperty, …)</c>
///   必抛异常 —— VM → View 方向**只能**通过给对应 TreeViewItem 置 IsSelected=true 实现
///   （WPF 会沿路由事件回填 TreeView.SelectedItem）。
///   TreeViewItem 容器是懒生成的（对话框刚打开时连根容器都没有，折叠分支里更没有），
///   因此这里做「立即尝试 → 失败登记 pending → Dispatcher(Loaded) 有限次补同步」，
///   并在补同步时逐级展开父节点后再定位，选中后把无关分支还原折叠状态。
/// </summary>
public static class TreeViewSelection
{
    /// <summary>已挂接事件监听的 TreeView（防重复挂载 + Unloaded 清理）。</summary>
    private static readonly HashSet<TreeView> _hooked = new();

    /// <summary>VM 要求选中、但容器尚未生成的目标项 → 等布局/生成完成后补同步。</summary>
    private static readonly Dictionary<TreeView, object> _pending = new();

    /// <summary>每个 TreeView 的补同步重试计数（成功或放弃后清零）。</summary>
    private static readonly Dictionary<TreeView, int> _retries = new();

    /// <summary>重试上限：容器生成属布局周期，Loaded 优先级几帧内必然完成。</summary>
    private const int MaxRetries = 5;

    /// <summary>自身同步引发的选中变化不再回流（递归防护）。</summary>
    private static bool _applying;

    public static readonly DependencyProperty SelectedItemProperty =
        DependencyProperty.RegisterAttached(
            "SelectedItem",
            typeof(object),
            typeof(TreeViewSelection),
            new PropertyMetadata(null, OnSelectedItemChanged));

    public static object? GetSelectedItem(DependencyObject obj) => obj.GetValue(SelectedItemProperty);

    public static void SetSelectedItem(DependencyObject obj, object? value) => obj.SetValue(SelectedItemProperty, value);

    private static void OnSelectedItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TreeView tv) return;

        HookTreeView(tv);

        var target = e.NewValue;

        // 目标为 null（清空选中）：TreeView 无「无选中」态，保持原状即可
        if (target is null)
        {
            _pending.Remove(tv);
            _retries.Remove(tv);
            return;
        }

        // View → VM 回流时二者已一致，无需反向同步
        if (ReferenceEquals(tv.SelectedItem, target)) return;

        if (TrySelect(tv, target)) return;

        // 容器未生成（窗口刚 Show、或目标位于折叠分支）→ 登记待补
        _pending[tv] = target;
        ScheduleRetry(tv, 0);
    }

    private static void HookTreeView(TreeView tv)
    {
        if (!_hooked.Add(tv)) return;
        tv.SelectedItemChanged += Tv_SelectedItemChanged;
        tv.Loaded += Tv_Loaded;
        // 元素卸载时摘除监听，防内存泄漏
        tv.Unloaded += Tv_Unloaded;
    }

    private static void Tv_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TreeView tv) RetryPending(tv);
    }

    private static void Tv_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeView tv) return;
        tv.SelectedItemChanged -= Tv_SelectedItemChanged;
        tv.Loaded -= Tv_Loaded;
        tv.Unloaded -= Tv_Unloaded;
        _hooked.Remove(tv);
        _pending.Remove(tv);
        _retries.Remove(tv);
    }

    /// <summary>View → VM：用户选中变化时回写附加属性。</summary>
    private static void Tv_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (sender is TreeView tv)
            tv.SetValue(SelectedItemProperty, e.NewValue);
    }

    // ── VM → View 同步 ──────────────────────────────────────────────────────

    /// <summary>把 target 落成视图选中项（成功返回 true）。</summary>
    private static bool TrySelect(TreeView tv, object target)
    {
        if (ReferenceEquals(tv.SelectedItem, target))
        {
            _pending.Remove(tv);
            _retries.Remove(tv);
            return true;
        }

        if (_applying) return false;
        try
        {
            _applying = true;
            if (!SelectInTree(tv, target)) return false;
        }
        finally
        {
            _applying = false;
        }

        _pending.Remove(tv);
        _retries.Remove(tv);
        return true;
    }

    private static void ScheduleRetry(TreeView tv, int attempt)
    {
        if (attempt >= MaxRetries) return;
        tv.Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (!_pending.TryGetValue(tv, out var target)) return;
                if (TrySelect(tv, target)) return;
                _retries[tv] = attempt + 1;
                ScheduleRetry(tv, attempt + 1);
            }),
            DispatcherPriority.Loaded);
    }

    private static void RetryPending(TreeView tv)
    {
        if (!_pending.TryGetValue(tv, out var target)) return;
        if (TrySelect(tv, target)) return;
        if (_retries.TryGetValue(tv, out var n)) ScheduleRetry(tv, n);
    }

    /// <summary>
    /// 深度优先定位数据项 target 的容器：逐级展开父节点逼出子容器（非虚拟化时
    /// 折叠分支的子容器不会被创建），命中后置 IsSelected=true + 滚入视野。
    /// 未命中的分支还原原展开态，避免"为找一项把整棵树展开"。
    /// </summary>
    private static bool SelectInTree(ItemsControl parent, object target)
    {
        var generator = parent.ItemContainerGenerator;
        for (var i = 0; i < parent.Items.Count; i++)
        {
            if (generator.ContainerFromIndex(i) is not TreeViewItem item) continue;

            if (ReferenceEquals(parent.Items[i], target) || ReferenceEquals(item.DataContext, target))
            {
                item.IsSelected = true;
                item.BringIntoView();
                return true;
            }

            var wasExpanded = item.IsExpanded;
            if (!wasExpanded)
            {
                item.IsExpanded = true;
                item.UpdateLayout();   // 展开后子容器才会生成
            }

            if (SelectInTree(item, target)) return true;

            if (!wasExpanded) item.IsExpanded = false;
        }
        return false;
    }

    // ════════════════════════════════════════════════════════════════════════════
    // 右键选中行为（MVVM 替代码-behind 的 PreviewMouseRightButtonDown）：
    // ★ WPF 默认右击不选中树节点 —— 弹 ContextMenu 前必须先高亮选中，
    //   否则右键菜单命令读到的 VM 选中项还是上一个节点。
    // 用法：&lt;TreeView infra:TreeViewSelection.SelectOnRightClick="True" ... /&gt;
    // ════════════════════════════════════════════════════════════════════════════
    private static readonly HashSet<TreeView> _rightHooked = new();

    public static readonly DependencyProperty SelectOnRightClickProperty =
        DependencyProperty.RegisterAttached(
            "SelectOnRightClick",
            typeof(bool),
            typeof(TreeViewSelection),
            new PropertyMetadata(false, OnSelectOnRightClickChanged));

    public static bool GetSelectOnRightClick(DependencyObject obj) => (bool)obj.GetValue(SelectOnRightClickProperty);

    public static void SetSelectOnRightClick(DependencyObject obj, bool value) => obj.SetValue(SelectOnRightClickProperty, value);

    private static void OnSelectOnRightClickChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TreeView tv) return;

        if (e.NewValue is true)
        {
            if (_rightHooked.Contains(tv)) return;
            _rightHooked.Add(tv);
            tv.PreviewMouseRightButtonDown += Tv_PreviewMouseRightButtonDown;
            tv.Unloaded += Tv_RightClickUnloaded;
        }
        else
        {
            DetachRightClick(tv);
        }
    }

    private static void Tv_RightClickUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is TreeView tv) DetachRightClick(tv);
    }

    private static void DetachRightClick(TreeView tv)
    {
        tv.PreviewMouseRightButtonDown -= Tv_PreviewMouseRightButtonDown;
        tv.Unloaded -= Tv_RightClickUnloaded;
        _rightHooked.Remove(tv);
    }

    private static void Tv_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TreeView) return;
        // 注意：不要设置 e.Handled = true，否则 ContextMenu 无法弹出
        if (e.OriginalSource is DependencyObject src)
        {
            var item = FindAncestor<TreeViewItem>(src);
            if (item != null) item.IsSelected = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T match) return match;
            d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d);
        }
        return null;
    }
}
