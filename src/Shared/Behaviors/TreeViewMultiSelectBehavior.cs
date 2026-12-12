using Core.Models;
using Microsoft.Xaml.Behaviors;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;


namespace Shared.Behaviors;

public class VsTreeMultiSelectBehavior : Behavior<TreeView>
{

    private Point _startPoint; // 记录鼠标按下位置
    public ObservableCollection<object> SelectedItems
    {
        get => (ObservableCollection<object>)GetValue(SelectedItemsProperty);
        set => SetValue(SelectedItemsProperty, value);
    }

    public static readonly DependencyProperty SelectedItemsProperty =
        DependencyProperty.Register(
            nameof(SelectedItems),
            typeof(ObservableCollection<object>),
            typeof(VsTreeMultiSelectBehavior),
            new PropertyMetadata(null));

    private TreeViewItem _last;

    // ✅ 新增：双击命令
    public ICommand OpenCommand
    {
        get => (ICommand)GetValue(OpenCommandProperty);
        set => SetValue(OpenCommandProperty, value);
    }

    public static readonly DependencyProperty OpenCommandProperty =
        DependencyProperty.Register(nameof(OpenCommand), typeof(ICommand),
            typeof(VsTreeMultiSelectBehavior), new PropertyMetadata(null));

    protected override void OnAttached()
    {
        AssociatedObject.AddHandler(
            UIElement.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnMouseDown), true);

        // ✅ 直接在 Behavior 内订阅双击
        AssociatedObject.MouseDoubleClick += OnMouseDoubleClick;
        AssociatedObject.PreviewMouseMove += OnMouseMove;
    }

    protected override void OnDetaching()
    {
        AssociatedObject.RemoveHandler(
            UIElement.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnMouseDown));

        AssociatedObject.MouseDoubleClick -= OnMouseDoubleClick;
        AssociatedObject.PreviewMouseMove -= OnMouseMove;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;

        Point mousePos = e.GetPosition(null);
        Vector diff = _startPoint - mousePos;

        if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            var item = Find<TreeViewItem>(e.OriginalSource as DependencyObject);
            if (item?.DataContext is not ExplorerItemModel model) return;

            // ✅ 多选拖拽：如果当前项在选区内，拖整个选区；否则只拖当前项
            var dragModels = SelectedItems?.OfType<ExplorerItemModel>().ToList()
                             ?? new List<ExplorerItemModel>();

            if (!dragModels.Contains(model))
                dragModels = new List<ExplorerItemModel> { model };

            var dragData = new DataObject("ExplorerModel", dragModels);
            DragDrop.DoDragDrop(AssociatedObject, dragData, DragDropEffects.Move);
        }
    }

    private void OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var item = Find<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext == null) return;

        OpenCommand?.Execute(item.DataContext);
        e.Handled = true;
    }


    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) return;

        _startPoint = e.GetPosition(null); // 记录起点

        // ✅ 双击不拦截，让 MouseDoubleClick 正常冒泡触发 OpenCommand
        if (e.ClickCount == 2) return;



        var originalSource = e.OriginalSource as DependencyObject;

        // ✅ 核心修复：复用你写好的 Find 方法
        // 如果用户点击的是折叠箭头（ToggleButton）或其内部的图形，不拦截事件，让箭头自己去处理切换展开状态
        if (Find<ToggleButton>(originalSource) != null) return;



        //var item = Find<TreeViewItem>(originalSource);
        //if (item == null) return;


        var item = Find<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (item == null) return;

        e.Handled = true;
        item.Focus();

        EnsureCollection();
        var data = item.DataContext;

        // ✅ 右键：如果点的项已在选区内，保持选区不变（让右键菜单作用于整个选区）
        //         如果点的项不在选区内，重新单选该项
        if (e.ChangedButton == MouseButton.Right)
        {
            if (!SelectedItems.Contains(data))
            {
                SelectedItems.Clear();
                SelectedItems.Add(data);
                _last = item;
                SyncUI();
            }
            // 已在选区内：什么都不做，直接弹出右键菜单
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            Toggle(data);
            _last = item;
        }
        else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            SelectRange(item);
        }
        else
        {
            SelectedItems.Clear();
            SelectedItems.Add(data);
            _last = item;
        }

        SyncUI();
    }

    private void EnsureCollection()
    {
        if (SelectedItems == null)
            SelectedItems = new ObservableCollection<object>();
    }

    private void Toggle(object item)
    {
        if (SelectedItems.Contains(item))
            SelectedItems.Remove(item);
        else
            SelectedItems.Add(item);
    }

    private void SelectRange(TreeViewItem current)
    {
        if (_last == null)
        {
            SelectedItems.Clear();
            SelectedItems.Add(current.DataContext);
            return;
        }

        var all = GetAll(AssociatedObject).ToList();
        int a = all.IndexOf(_last);
        int b = all.IndexOf(current);
        if (a < 0 || b < 0) return;
        if (a > b) (a, b) = (b, a);

        SelectedItems.Clear();
        for (int i = a; i <= b; i++)
            SelectedItems.Add(all[i].DataContext);
    }

    // ✅ 修复3：改用 IsMultiSelected，完全绕开 TreeView 的内置 IsSelected 管理
    private void SyncUI()
    {
        foreach (var item in GetAll(AssociatedObject))
        {
            if (item.DataContext is ExplorerItemModel vm)
                vm.IsMultiSelected = SelectedItems.Contains(vm);
        }
    }

    private IEnumerable<TreeViewItem> GetAll(ItemsControl parent)
    {
        foreach (var obj in parent.Items)
        {
            var container = parent.ItemContainerGenerator.ContainerFromItem(obj) as TreeViewItem;
            if (container == null) continue;
            yield return container;
            foreach (var child in GetAll(container))
                yield return child;
        }
    }

    private T Find<T>(DependencyObject d) where T : DependencyObject
    {
        while (d != null && d is not T)
            d = VisualTreeHelper.GetParent(d);
        return d as T;
    }
}