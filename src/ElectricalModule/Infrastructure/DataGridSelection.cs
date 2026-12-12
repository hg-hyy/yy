using System.Collections;
using System.Windows;
using System.Windows.Controls;

namespace ElectricalModule.Infrastructure;

/// <summary>
/// DataGrid.SelectedItems 双向桥接（MVVM）：DataGrid 原生支持 SelectedItem 双向绑定，
/// 但 Extended 多选模式下的 SelectedItems 只能代码读 —— 用本附加属性桥到 VM。
/// 用法：&lt;DataGrid infra:DataGridSelection.SelectedItems="{Binding SelectedRows}" ... /&gt;
/// （VM 侧用 ObservableCollection&lt;T&gt; / IList；VM→View 同步会整体替换选中）
/// </summary>
public static class DataGridSelection
{
    /// <summary>已挂接事件监听的 DataGrid（防重复挂载 + Unloaded 清理）。</summary>
    private static readonly HashSet<DataGrid> _hooked = new();

    public static readonly DependencyProperty SelectedItemsProperty =
        DependencyProperty.RegisterAttached(
            "SelectedItems",
            typeof(IList),
            typeof(DataGridSelection),
            new PropertyMetadata(null, OnSelectedItemsChanged));

    public static IList? GetSelectedItems(DependencyObject obj) => (IList?)obj.GetValue(SelectedItemsProperty);

    public static void SetSelectedItems(DependencyObject obj, IList? value) => obj.SetValue(SelectedItemsProperty, value);

    private static void OnSelectedItemsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DataGrid grid) return;

        if (!_hooked.Contains(grid))
        {
            _hooked.Add(grid);
            grid.SelectionChanged += Grid_SelectionChanged;
            // 元素卸载时摘除监听，防内存泄漏
            grid.Unloaded += (s, _) =>
            {
                if (s is DataGrid g)
                {
                    g.SelectionChanged -= Grid_SelectionChanged;
                    _hooked.Remove(g);
                }
            };
        }

        // VM → View 同步选中（临时摘事件防回声）
        if (e.NewValue is IList newSel)
        {
            grid.SelectionChanged -= Grid_SelectionChanged;
            grid.SelectedItems.Clear();
            foreach (var item in newSel)
            {
                if (!grid.SelectedItems.Contains(item)) grid.SelectedItems.Add(item);
            }
            grid.SelectionChanged += Grid_SelectionChanged;
        }
    }

    /// <summary>View → VM：用户框选/点选变化时回写附加属性（整体 Clear+Add）。</summary>
    private static void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is DataGrid grid && GetSelectedItems(grid) is IList target)
        {
            target.Clear();
            foreach (var item in grid.SelectedItems) target.Add(item);
        }
    }
}
