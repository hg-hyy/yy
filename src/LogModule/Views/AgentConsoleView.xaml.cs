using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using LogModule.ViewModels;

namespace LogModule.Views;

/// <summary>
/// Agent 控制台视图（2026-11-29）。纯 WPF TUI：输入框 + 会话流，不经 shell。
/// 代码后置只做三件事：Enter 发送 / Shift+Enter 换行；消息变化时滚到底；滚轮按像素转发。
/// </summary>
public partial class AgentConsoleView : UserControl
{
    /// <summary>
    /// 滚轮每行像素步进。系统 WheelScrollLines（默认 3）× 32 ≈ 96px ≈ 6 行，接近浏览器体感。
    /// 与聊天面板同一取值，保持两个界面手感一致。
    /// </summary>
    private const double WheelPixelPerLine = 32;

    public AgentConsoleView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is not AgentConsoleViewModel vm) return;

        // 订阅滚到底请求 + 会话流变化自动滚动（避免漏挂/重复挂）
        vm.ScrollToEndRequested -= ScrollToEnd;
        vm.ScrollToEndRequested += ScrollToEnd;
        vm.Messages.CollectionChanged -= OnMessagesChanged;
        vm.Messages.CollectionChanged += OnMessagesChanged;

        InputBox.Focus();
        ScrollToEnd();

        // ★ 2026-11-29：打开页签就恢复上次会话（不发消息也要看到历史，否则切回来是白板）
        _ = vm.RestoreOnLoadAsync();
    }

    private void OnUnloaded(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is not AgentConsoleViewModel vm) return;
        vm.ScrollToEndRequested -= ScrollToEnd;
        vm.Messages.CollectionChanged -= OnMessagesChanged;
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScrollToEnd();

    private void ScrollToEnd()
    {
        // 等布局完成再滚，否则 ScrollableHeight 还是旧值
        Dispatcher.BeginInvoke(new Action(() => ChatScroll.ScrollToEnd()),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>
    /// ★ 2026-11-29 修复「滚轮滚不动、必须拖滚动条」。
    ///
    /// <para>根因：AI 正文用的是 <c>Markdig.Wpf.MarkdownViewer</c>，它内部装了一个
    /// <c>FlowDocumentScrollViewer</c>。鼠标停在正文上时，滚轮先命中它——它只要
    /// <c>ScrollInfo</c> 非空就 <c>e.Handled = true</c>，**哪怕自己 ScrollableHeight=0
    /// （高度被外层放开、内容一次排完）一点也滚不动**。滚轮就这样被吃掉，外层
    /// <c>ChatScroll</c> 永远收不到，表现为「悬在正文上滚不动、只有把指针挪到滚动条上才行」。</para>
    ///
    /// <para>修法与聊天面板一致：在 ScrollViewer 的 <b>隧道阶段</b>抢先处理（祖先的 Preview
    /// 先于内层），先看有没有真能滚的内层（代码块横向/滚动区），有就驱动它；没有就把
    /// 滚轮折算成像素自己滚。</para>
    /// </summary>
    private void ChatScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var sv = (ScrollViewer)sender;
        if (e.Handled) return;

        try
        {
            // 1. 命中「真能滚」的内层（ScrollableHeight>0）就驱动它，滚到头再交还外层。
            if (e.OriginalSource is DependencyObject src)
            {
                var inner = FindScrollableInner(src, sv);
                if (inner != null && TryScrollInner(inner, e.Delta))
                {
                    e.Handled = true;
                    return;
                }
            }

            e.Handled = true;

            // 2. 外层按像素滚：系统设「整页滚动」（负值）时按视口高翻页。
            var notches = Math.Max(1, Math.Abs(e.Delta) / 120);
            var linesPerNotch = SystemParameters.WheelScrollLines;
            var px = linesPerNotch < 0
                ? sv.ViewportHeight * notches
                : WheelPixelPerLine * Math.Max(1, linesPerNotch) * notches;

            var max = Math.Max(0, sv.ScrollableHeight);
            var target = sv.VerticalOffset + (e.Delta < 0 ? px : -px);
            sv.ScrollToVerticalOffset(Math.Max(0, Math.Min(max, target)));
        }
        catch
        {
            // ★ 输入事件里抛异常会直接崩应用（聊天面板线上崩过：Markdown 表格单元格上滚轮
            //   → OriginalSource 是 TableCell，不是 Visual）。最坏结果只是"这次没滚"。
        }
    }

    /// <summary>
    /// 从事件源向上找最近「真能滚」的内部 ScrollViewer。
    /// 判定必须用 <c>ScrollableHeight &gt; 0</c>：MarkdownViewer 内部那个
    /// FlowDocumentScrollViewer 恒为 0，命中它等于把滚轮丢进黑洞。
    /// 内容元素（FlowDocument 的 Run/Paragraph/TableCell）不在可视树里，只能走逻辑树。
    /// </summary>
    private static ScrollViewer? FindScrollableInner(DependencyObject source, ScrollViewer outer)
    {
        var current = source;
        while (current != null && !ReferenceEquals(current, outer))
        {
            if (current is ScrollViewer sv && !ReferenceEquals(sv, outer)
                && sv.IsVisible && sv.ScrollableHeight > 0)
                return sv;
            current = GetParentSafe(current);
        }
        return null;
    }

    /// <summary>
    /// 按系统滚轮行数驱动内层滚动。返回 false = 这一格已到头（offset 没变），
    /// 调用方据此把滚轮交还消息列表——否则长内容滚到底后鼠标停在那儿就再也翻不动会话。
    /// </summary>
    private static bool TryScrollInner(ScrollViewer inner, int delta)
    {
        var before = inner.VerticalOffset;
        var notches = Math.Max(1, Math.Abs(delta) / 120);
        var lines = SystemParameters.WheelScrollLines;

        for (var n = 0; n < notches; n++)
        {
            if (lines < 0)
            {
                if (delta < 0) inner.PageDown();
                else inner.PageUp();
                continue;
            }

            for (var i = 0; i < Math.Max(1, lines); i++)
            {
                if (delta < 0) inner.LineDown();
                else inner.LineUp();
            }
        }

        return Math.Abs(inner.VerticalOffset - before) > 0.5;
    }

    /// <summary>
    /// 安全取父级。<c>VisualTreeHelper.GetParent</c> 遇到内容元素（FlowDocument 的
    /// Run/Paragraph/TableCell）会抛 <c>InvalidOperationException</c>，输入事件里抛出即崩应用。
    /// </summary>
    private static DependencyObject? GetParentSafe(DependencyObject current)
        => current is Visual or Visual3D
            ? VisualTreeHelper.GetParent(current)
            : LogicalTreeHelper.GetParent(current);

    /// <summary>上一次单独按 Esc 的时间（双击分叉用；忙时的那次不参与）。</summary>
    private DateTime _lastEscAt = DateTime.MinValue;

    private async void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not AgentConsoleViewModel vm) return;

        // ★ Ctrl+R：打开历史输入搜索（先于其他候选处理）
        if (e.Key == Key.R && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            vm.CloseFilePicker();
            vm.CloseCommandPicker();
            vm.OpenHistorySearch();
            HistoryQueryBox.Focus();
            return;
        }

        // ★ Tab：回答中把当前输入排到下一轮（后面 Task 43 实现）
        if (e.Key == Key.Tab && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && vm.IsBusy)
        {
            e.Handled = true;
            vm.QueueCurrentInput();
            return;
        }

        // ★ 命令候选展开时，键盘先交给候选列表 —— 否则 Enter 会把"/"当提问发出去
        if (vm.IsCommandPickerOpen)
        {
            switch (e.Key)
            {
                case Key.Down: e.Handled = true; vm.MoveCommandSelection(1); return;
                case Key.Up: e.Handled = true; vm.MoveCommandSelection(-1); return;
                case Key.Enter:
                case Key.Tab:
                    e.Handled = true;
                    vm.ApplySelectedCommand();
                    return;
                case Key.Escape: e.Handled = true; vm.CloseCommandPicker(); return;
            }
        }

        // ★ @ 文件候选展开时，键盘先交给候选列表 —— 否则 Enter 会把"@半截路径"当提问发出去
        if (vm.IsFilePickerOpen)
        {
            switch (e.Key)
            {
                case Key.Down:
                    e.Handled = true;
                    vm.MoveFileSelection(1);
                    return;
                case Key.Up:
                    e.Handled = true;
                    vm.MoveFileSelection(-1);
                    return;
                case Key.Enter:
                case Key.Tab:
                    e.Handled = true;
                    vm.ApplySelectedFileSuggestion();
                    return;
                case Key.Escape:
                    e.Handled = true;
                    vm.CloseFilePicker();
                    return;
            }
        }

        // Esc：中断正在回答的 Agent；**空闲时连按两次** = 分叉当前对话（2026-11-29）
        if (e.Key == Key.Escape)
        {
            e.Handled = true;

            if (vm.IsBusy)
            {
                vm.Stop();
                _lastEscAt = DateTime.MinValue;   // 忙时的那次 Esc 不参与双击判定
                return;
            }

            // 双击判定放在视图层：这是**交互时序**，不是会话状态，塞进 VM 只会让它多一个
            // 与业务无关的字段。输入框有草稿时不触发 —— 防止误按把正在写的问题弄丢。
            var now = DateTime.UtcNow;
            var doubled = (now - _lastEscAt).TotalMilliseconds <= 600;
            _lastEscAt = doubled ? DateTime.MinValue : now;

            if (doubled && string.IsNullOrWhiteSpace(vm.InputText))
            {
                _ = vm.ForkConversationAsync();
            }
            return;
        }

        // Enter 发送；Shift+Enter 换行（放行给 TextBox 默认插入换行）
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            await vm.SendAsync();
        }
    }

    /// <summary>历史搜索框键盘：↑↓ 移动、Enter 填入、Esc 关闭并回到输入框。</summary>
    private void HistoryQuery_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not AgentConsoleViewModel vm) return;
        switch (e.Key)
        {
            case Key.Down: e.Handled = true; vm.MoveHistorySelection(1); return;
            case Key.Up: e.Handled = true; vm.MoveHistorySelection(-1); return;
            case Key.Enter:
                e.Handled = true;
                vm.ApplySelectedHistory();
                InputBox.Focus();
                return;
            case Key.Escape:
                e.Handled = true;
                vm.CloseHistorySearch();
                InputBox.Focus();
                return;
        }
    }

    /// <summary>双击历史项＝填入输入框（不发送）。</summary>
    private void HistoryPicker_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not AgentConsoleViewModel vm) return;
        vm.ApplySelectedHistory();
        InputBox.Focus();
        e.Handled = true;
    }

    /// <summary>双击命令候选＝补全到输入框（不执行，用户可继续加参数）。</summary>
    private void CommandPicker_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not AgentConsoleViewModel vm) return;
        vm.ApplySelectedCommand();
        e.Handled = true;
    }

    /// <summary>
    /// 双击候选用内置编辑器打开。
    /// 单击只做「选中」（不插入、不关列表），Enter/Tab 才插入路径 ——
    /// 否则第一下就已经插入并关掉列表，双击永远触发不到第二次。
    /// </summary>
    private void FilePicker_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not AgentConsoleViewModel vm) return;

        var idx = vm.SelectedFileIndex;
        if (idx < 0 || idx >= vm.FileSuggestions.Count) return;

        vm.OpenFileInEditor(vm.FileSuggestions[idx]);
        e.Handled = true;
    }
}
