using Core.Models;
using Shared.Services;
using Core.Services;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LogModule.ViewModels;

namespace LogModule.Views;

public partial class LogPanel : UserControl
{
    private LogPanelViewModel? _vm;
    private ScrollViewer? _logScrollViewer;
    private bool _subscribed;

    // 子元素可能先于 UserControl 触发 Loaded，这里兜底取一次 DataContext
    private LogPanelViewModel? Vm => _vm ??= DataContext as LogPanelViewModel;

    // 用户是否停在底部：只有用户自己滚回去才重新吸附，避免新日志把正在看的历史记录顶走
    private bool _stickToBottom = true;
    private bool _scrollPending;

    public LogPanel()
    {
        InitializeComponent();
        Loaded += LogPanel_Loaded;
        Unloaded += LogPanel_Unloaded;
    }

    private void LogPanel_Loaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed) return;
        _subscribed = true;

        _vm = DataContext as LogPanelViewModel;
        if (_vm != null)
            _vm.PropertyChanged += ViewModel_PropertyChanged;

        LogService.Instance.Logs.CollectionChanged += Logs_CollectionChanged;
    }

    private void LogPanel_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed) return;
        _subscribed = false;

        LogService.Instance.Logs.CollectionChanged -= Logs_CollectionChanged;

        if (_vm != null)
        {
            _vm.PropertyChanged -= ViewModel_PropertyChanged;
            _vm = null;
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LogPanelViewModel.AutoScroll)) return;
        if (_vm?.AutoScroll != true) return;

        _stickToBottom = true;
        GetLogScrollViewer()?.ScrollToEnd();
    }

    private void Logs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add) return;
        if (Vm?.AutoScroll != true || !_stickToBottom) return;

        // 一批日志只滚一次，滚动放在后台优先级，不阻塞布局
        if (_scrollPending) return;
        _scrollPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _scrollPending = false;
            GetLogScrollViewer()?.ScrollToEnd();
        }));
    }

    private void LogScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 内容高度变化（新增/裁剪日志）不算用户滚动，保持原来的吸附状态
        if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0) return;

        var sv = (ScrollViewer)sender;
        _stickToBottom = sv.ScrollableHeight - sv.VerticalOffset <= 2;
    }

    private ScrollViewer? GetLogScrollViewer()
    {
        if (_logScrollViewer != null) return _logScrollViewer;

        _logScrollViewer = FindDescendant<ScrollViewer>(LogListBox);
        if (_logScrollViewer != null)
            _logScrollViewer.ScrollChanged += LogScrollViewer_ScrollChanged;

        return _logScrollViewer;
    }

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root == null) return null;

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;

            var nested = FindDescendant<T>(child);
            if (nested != null) return nested;
        }

        return null;
    }

    private void LogListBox_Loaded(object sender, RoutedEventArgs e)
    {
        // 问题列表也挂了同一个 Loaded，只有输出列表需要定位到底部
        if (!ReferenceEquals(sender, LogListBox)) return;
        if (Vm?.AutoScroll != true) return;

        // 切回输出页时定位到最新日志
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _stickToBottom = true;
            GetLogScrollViewer()?.ScrollToEnd();
        }));
    }

    private void LogListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var vm = Vm;
        if (vm == null || sender is not ListBox listBox) return;

        vm.SetSelectedLogs(listBox.SelectedItems.OfType<LogModel>());
    }

    private void LogListBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var vm = Vm;
        if (vm == null || sender is not ListBox listBox) return;
        // 展开的多行日志里选文本时，Ctrl+C 交给 TextBox 自己处理
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
        if (Keyboard.Modifiers != ModifierKeys.Control) return;

        if (e.Key == Key.C)
        {
            if (!vm.CopyLogCommand.CanExecute()) return;
            vm.CopyLogCommand.Execute();
            e.Handled = true;
        }
        else if (e.Key == Key.A && listBox.SelectionMode == SelectionMode.Extended)
        {
            listBox.SelectAll();
            e.Handled = true;
        }
    }

    private void LogListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox listBox) return;
        if (e.OriginalSource is not DependencyObject source) return;

        var container = ItemsControl.ContainerFromElement(listBox, source) as ListBoxItem;
        if (container == null) return;
        if (listBox.ItemContainerGenerator.ItemFromContainer(container) is not LogModel item) return;

        // 右键点在已选中的行上保持多选，否则把当前行设为唯一选中
        if (!listBox.SelectedItems.Contains(item))
        {
            listBox.SelectedItems.Clear();
            listBox.SelectedItems.Add(item);
        }
    }

    private void TextBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not TextBox tb) return;
        if (tb.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled) return;

        bool canScroll = tb.ExtentHeight > tb.ViewportHeight;
        if (!canScroll
            || (e.Delta > 0 && tb.VerticalOffset <= 0)
            || (e.Delta < 0 && tb.VerticalOffset >= tb.ExtentHeight - tb.ViewportHeight))
        {
            // 内部滚不动了就把滚轮交给外层列表，避免滚轮卡在展开的文本里
            var sv = FindAncestorScrollViewer(tb);
            if (sv == null) return;

            sv.ScrollToVerticalOffset(sv.VerticalOffset - e.Delta / 120.0 * 48);
            e.Handled = true;
            return;
        }

        if (e.Delta > 0) tb.LineUp(); else tb.LineDown();
        e.Handled = true;
    }

    private static ScrollViewer? FindAncestorScrollViewer(DependencyObject? node)
    {
        while (node != null)
        {
            if (node is ScrollViewer sv) return sv;
            node = VisualTreeHelper.GetParent(node);
        }

        return null;
    }
}