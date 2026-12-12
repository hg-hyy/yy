using Core.Models;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using ChatModule.Helpers;
using ChatModule.ViewModels;
using Shared.Services;
using Core.Services;

namespace ChatModule.Views;

public partial class ChatPanel : UserControl
{
    // 距底部多少像素内视为“用户停在底部”（流式刷新时才跟随滚动）
    private const double StickToBottomSlack = 24;

    /// <summary>
    /// 展开/折叠长消息时，别让列表把自己滚走（2026-11-18）。
    ///
    /// <para><b>现象</b>：点开一条长消息的「展开」，滚动条跳一下，正在读的位置直接丢。</para>
    ///
    /// <para><b>成因</b>：WPF 在元素获得焦点时发 <c>RequestBringIntoView</c>，要求把**整个元素**
    /// 滚进视野。消息折叠时几百像素、展开后两三千像素 —— 同一个元素必须上移才能全可见，
    /// 于是整段被推走。像素滚动（<c>ScrollUnit=Pixel</c>）只解决"项高变化导致 offset 漂移"，
    /// 管不住这一下**主动**滚动，所以要单独拦。</para>
    ///
    /// <para><b>放行范围</b>：ScrollViewer / ItemsControl / ScrollContentPresenter 自己的请求不动
    /// ——「跳到第 N 条」「滚到底部」走的是 ScrollToVerticalOffset，与这里无关，
    /// 但容器级的 BringIntoView 仍可能被用到，留着不会错。</para>
    /// </summary>
    private void OnMessagesRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (e.TargetObject is ScrollViewer or ItemsControl or ScrollContentPresenter) return;
        e.Handled = true;
    }

    // ★★ 2026-11-16：滚轮每行的像素步进。列表已改像素滚动（见 XAML ScrollUnit 注释），
    //   一次滚轮 = WheelScrollLines（默认 3）× 32 ≈ 96px，接近浏览器体感。
    //   旧的「按条目跳 1~3 条」在条目高度 260~3000px 不等的会话里等于随机跳过整屏。
    private const double WheelPixelPerLine = 32;

    // ★ 聊天滚动器现位于 ItemsControl 的 ControlTemplate 内（虚拟化必需，见 XAML 注释），
    //   模板应用后经 FindName 取用并缓存；字段名保持 _scrollViewer。
    private ScrollViewer? _scrollViewer;
    private ChatPanelViewModel? _vm;
    private bool _messagesBound;
    private bool _stickToBottom = true;

    // ★ 2026-11-14：跳转后气泡短暂高亮（1.5s）。计时器由本视图持有，
    //   Unloaded 必须 Stop —— DispatcherTimer 挂住 Dispatcher，不清理会拖住整个 ChatPanel。
    private ChatItem? _jumpHighlightedItem;
    private DispatcherTimer? _jumpHighlightTimer;

    // ★ 2026-11-14：悬浮提问列表「鼠标移开自动收起」看门狗。
    //   Popup 内容在独立 HWND / 可视树里，Popup.IsMouseOver 不会随鼠标离开复位，
    //   而旧实现只在刻度条上挂了 MouseLeave ⇒ 列表弹出后赖着不走。
    //   现在只要列表开着就按 120ms 采样指针位置，连续两次都在外面才收起。
    private const int QuestionListGraceTicks = 2;
    private DispatcherTimer? _questionListWatch;
    private int _questionOutsideTicks;

    // ★★ 2026-11-16：刻度条 ↔ 悬浮列表的同步高亮，**只认这一个持有者**。
    //   两侧绑的是同一批 ChatItem 实例（VM 只引用不复制），所以「哪一条亮着」全进程
    //   只能有一个答案；两侧各存一份状态就会出现「刻度条上悬浮 A、列表里悬浮 B，
    //   然后两条一起亮着谁也灭不掉」。
    private ChatItem? _navigatorHighlightedItem;

    // ★★ 2026-11-16：面板滚轮每行像素步进。面板是一次看十几条提问的窄列表，
    //   沿用聊天区的 32px/行（3 行 ≈ 96px）刚好是「一条多一点」，体感接近浏览器。
    private const double QuestionListWheelStep = 32;

    public ChatPanel()
    {
        InitializeComponent();

        // ★ 2026-10-19 修复「AI 输出不能自动滚动到底部」：
        //   旧实现在构造函数里判断 DataContext —— Prism 是视图构造完成后才注入
        //   DataContext，构造函数里永远是 null，CollectionChanged 订阅从未挂上，
        //   于是任何新消息都不会触发滚动。改为 Loaded / DataContextChanged 时绑定。
        Loaded += ChatPanel_Loaded;
        Unloaded += ChatPanel_Unloaded;
        DataContextChanged += ChatPanel_DataContextChanged;
    }

    /// <summary>
    /// 取模板内的聊天 ScrollViewer（ItemsControl 的 ControlTemplate 里 x:Name="ChatScrollViewer"）。
    /// 模板在 Loaded 时已应用；极端情况下回退到可视树查找。
    /// </summary>
    private ScrollViewer? ResolveScrollViewer()
    {
        if (_scrollViewer != null) return _scrollViewer;
        _scrollViewer = ChatMessagesPanel.Template?.FindName("ChatScrollViewer", ChatMessagesPanel) as ScrollViewer;
        _scrollViewer ??= FindVisualChild<ScrollViewer>(this);
        if (_scrollViewer != null)
        {
            // ★ 2026-10-19 修复「滚轮只能在滚动条位置滚动，内容区无效」：
            //   消息气泡里的 MarkdownViewer（FlowDocumentScrollViewer，其模板内含
            //   ScrollViewer）与只读 TextBox 会把 MouseWheel 标记为已处理但并不滚动，
            //   外层滚动器因此收不到滚轮——只有悬停滚动条/空白处才滚得动。
            //   这里在隧道阶段拦截：光标下没有「真正可滚动」的内部区域时，手动转给外层。
            _scrollViewer.PreviewMouseWheel += ScrollViewer_PreviewMouseWheel;
            _scrollViewer.ScrollChanged += ChatScrollViewer_ScrollChanged;
        }
        return _scrollViewer;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T hit) return hit;
            var found = FindVisualChild<T>(child);
            if (found != null) return found;
        }
        return null;
    }

    private void ChatPanel_Loaded(object sender, RoutedEventArgs e)
    {
        ResolveScrollViewer();
        Attach(DataContext as ChatPanelViewModel);
        AttachPasteHandler();
    }

    private void ChatPanel_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        => Attach(e.NewValue as ChatPanelViewModel);

    private void ChatPanel_Unloaded(object sender, RoutedEventArgs e)
        => Detach();

    private void Attach(ChatPanelViewModel? vm)
    {
        if (vm is null) return;
        if (_messagesBound && ReferenceEquals(_vm, vm)) return;

        if (!ReferenceEquals(_vm, vm)) Detach();

        _vm = vm;
        vm.Messages.CollectionChanged += Messages_CollectionChanged;
        vm.ScrollToBottomRequested += OnScrollToBottomRequested;
        _messagesBound = true;
    }

    private void Detach()
    {
        if (_vm is not null && _messagesBound)
        {
            _vm.Messages.CollectionChanged -= Messages_CollectionChanged;
            _vm.ScrollToBottomRequested -= OnScrollToBottomRequested;
        }
        _messagesBound = false;

        // 视图卸载 / 换 VM 时把两个计时器一并收掉，避免泄漏与残留悬浮层
        ClearJumpHighlight();
        CloseQuestionList();
    }

    /// <summary>
    /// 跳转命中后把目标用户气泡点亮 1.5 秒。重复点击重新计时；连续点不同提问时
    /// 先把上一条熄灭，不留两个亮着的气泡。
    /// </summary>
    private void HighlightJumpedBubble(ChatItem item)
    {
        if (_jumpHighlightedItem != null && !ReferenceEquals(_jumpHighlightedItem, item))
            _jumpHighlightedItem.IsJumpHighlighted = false;

        if (_jumpHighlightTimer == null)
        {
            _jumpHighlightTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(1500)
            };
            _jumpHighlightTimer.Tick += OnJumpHighlightTick;
        }
        else
        {
            _jumpHighlightTimer.Stop();
        }

        _jumpHighlightedItem = item;
        item.IsJumpHighlighted = true;   // 数据项状态：虚拟化容器复用后仍绑定正确
        _jumpHighlightTimer.Start();
    }

    private void OnJumpHighlightTick(object? sender, EventArgs e) => ClearJumpHighlight();

    private void ClearJumpHighlight()
    {
        _jumpHighlightTimer?.Stop();
        if (_jumpHighlightedItem != null)
        {
            _jumpHighlightedItem.IsJumpHighlighted = false;
            _jumpHighlightedItem = null;
        }
    }

    private void Messages_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 新消息（用户/AI/系统气泡）：无条件滚到底部
        if (e.Action == NotifyCollectionChangedAction.Add || e.Action == NotifyCollectionChangedAction.Reset)
            ScrollToBottom();
    }

    // ── ★ 2026-11-14：用户提问导航条（右侧刻度条 + 悬浮提问列表） ──────────────
    //
    // 长会话（几十上百条消息）里想回看某个提问只能一路滚——导航条给每个用户提问
    // 一个刻度，悬浮弹出全部提问列表，点击即跳。
    //
    // 跳转实现：CanContentScroll=True（虚拟化必需）时 ChatScrollViewer 的
    // VerticalOffset 单位就是**条目索引**（ChatScrollViewer_ScrollChanged 注释里
    // 实证过 extent=条目数），所以「跳到第 N 条」就是 ScrollToVerticalOffset(N)，
    // 与现有滚动模型完全同源，不需要 BringIntoView/容器生成。
    //
    // ★★ 2026-11-16 两条补充（线上反馈）：
    //   ① 悬浮面板自己滚不动 —— Popup 从不拿焦点，WM_MOUSEWHEEL 按焦点窗口投递，
    //      滚轮落到背后的聊天区；现在两条路都接进 ScrollQuestionListBy，并置 Handled
    //      掐掉「面板挡着、聊天却在动」。
    //   ② 悬浮时两侧同步高亮 —— 刻度条亮紫、列表行沿用既有悬停色，见 SetNavigatorHighlight。

    private void QuestionNavigator_MouseEnter(object sender, MouseEventArgs e)
    {
        // 没有提问时不弹空列表
        if ((_vm?.UserQuestionItems.Count ?? 0) == 0) return;

        QuestionListPopup.IsOpen = true;
        _questionOutsideTicks = 0;
        EnsureQuestionListWatch();
    }

    private void QuestionNavigator_MouseLeave(object? sender, MouseEventArgs e)
        => EnsureQuestionListWatch();   // 不立刻关：鼠标常常只是往左移进列表

    private void QuestionList_MouseEnter(object sender, MouseEventArgs e)
        => EnsureQuestionListWatch();

    private void QuestionList_MouseLeave(object sender, MouseEventArgs e)
        => EnsureQuestionListWatch();

    // ── ★★ 2026-11-16：刻度条 ↔ 悬浮列表 同步高亮 ────────────────────────────
    //
    // 颜色分工（按反馈定的，别自作主张统一）：刻度条 = 紫色 #A78BFA；
    // 列表行的同步高亮**保持现状** #2d2d44（与它自己的 IsMouseOver 完全同色，
    // 所以从视觉上看列表没有任何变化，只是「从刻度条悬浮过来也会亮」）。
    //
    // 判据不看「谁发的 Leave」：同一个 ChatItem 在两棵树里各有一个可视元素，
    // 鼠标从刻度条挪到它自己的列表行时会先 Leave 再 Enter（也可能反过来），
    // 认事件顺序就会把刚亮起来的那条又灭掉 —— 所以 Leave 只问「指针此刻停在哪一条」。

    private void QuestionAnchor_MouseEnter(object sender, MouseEventArgs e)
        => SetNavigatorHighlight((sender as FrameworkElement)?.Tag as ChatItem);

    private void QuestionAnchor_MouseLeave(object sender, MouseEventArgs e)
        => ClearNavigatorHighlightIfPointerLeft((sender as FrameworkElement)?.Tag as ChatItem);

    private void QuestionList_ItemMouseEnter(object sender, MouseEventArgs e)
        => SetNavigatorHighlight((sender as FrameworkElement)?.Tag as ChatItem);

    private void QuestionList_ItemMouseLeave(object sender, MouseEventArgs e)
        => ClearNavigatorHighlightIfPointerLeft((sender as FrameworkElement)?.Tag as ChatItem);

    /// <summary>把高亮挪到这一条（同时只亮一条）。</summary>
    private void SetNavigatorHighlight(ChatItem? item)
    {
        if (item is null) return;
        if (ReferenceEquals(_navigatorHighlightedItem, item)) return;

        ClearNavigatorHighlight(null);
        _navigatorHighlightedItem = item;
        item.IsNavigatorHighlighted = true;
    }

    /// <summary>
    /// 清掉高亮。传 <c>null</c> 表示无条件清；传具体条目表示「只清我这条」——
    /// 指针已经挪到另一条上时不许把新那条也灭了。
    /// </summary>
    private void ClearNavigatorHighlight(ChatItem? expecting)
    {
        if (_navigatorHighlightedItem is null) return;
        if (expecting is not null && !ReferenceEquals(_navigatorHighlightedItem, expecting)) return;

        _navigatorHighlightedItem.IsNavigatorHighlighted = false;
        _navigatorHighlightedItem = null;
    }

    private void ClearNavigatorHighlightIfPointerLeft(ChatItem? item)
    {
        if (item is null) return;
        if (ReferenceEquals(NavigatorItemUnderPointer(), item)) return;   // 只是挪到了同一提问的另一侧
        ClearNavigatorHighlight(item);
    }

    /// <summary>
    /// 指针当前压在**导航条/悬浮列表里的哪一条提问**上（两条都没压住返回 null）。
    /// 只在这两棵子树里认 <c>Tag</c>：聊天区其它地方也有 Tag=ChatItem 的元素，
    /// 不设边界会把「鼠标在聊天气泡上」误判成「悬浮了第 N 条提问」。
    /// </summary>
    private ChatItem? NavigatorItemUnderPointer()
    {
        var listRoot = QuestionListPopup.Child as DependencyObject;
        var over = Mouse.DirectlyOver as DependencyObject;
        var guard = 0;
        while (over is not null && guard++ < 64)
        {
            if (ReferenceEquals(over, QuestionNavigatorBorder) || ReferenceEquals(over, listRoot)) return null;
            if (over is FrameworkElement fe && fe.Tag is ChatItem item) return item;

            DependencyObject? parent = null;
            try { parent = VisualTreeHelper.GetParent(over); }
            catch { /* 跨可视树元素可能取不到父节点，忽略即可 */ }

            if (parent is null)
            {
                if (over is FrameworkElement f2) parent = f2.Parent;
                else if (over is FrameworkContentElement fce) parent = fce.Parent;
            }

            if (parent is null || ReferenceEquals(parent, over)) break;
            over = parent;
        }
        return null;
    }

    // ── ★★ 2026-11-16：悬浮列表的滚轮 ────────────────────────────────────────
    //
    // 为什么需要手写：Win32 的 WM_MOUSEWHEEL 投给**焦点窗口**，而 Popup 是独立
    // HWND 且从不拿焦点（也不该抢输入框的焦点）。于是滚轮消息落回主窗口，被指针
    // 下方那块聊天 ScrollViewer 接手 —— 线上看到的就是「面板纹丝不动，背后的聊天
    // 在动」。两条路都接到同一个落点：
    //   · ChatArea_PreviewMouseWheel —— 主窗口这条路（隧道阶段先于聊天区自己的处理）；
    //   · QuestionList_PreviewMouseWheel —— Popup 万一自己拿到了滚轮。

    private void ChatArea_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!QuestionListPopup.IsOpen) return;

        // 指针压在刻度条上：那是竖条自己的滚动区，交给它，别抢
        if (QuestionNavigatorBorder.IsMouseOver) return;
        if (!IsPointerOverQuestionUi()) return;

        ScrollQuestionListBy(e.Delta);
        e.Handled = true;   // 面板正盖着聊天区：绝不能让背后的列表跟着滚
    }

    private void QuestionList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!QuestionListPopup.IsOpen) return;

        ScrollQuestionListBy(e.Delta);
        e.Handled = true;
    }

    private void ScrollQuestionListBy(int wheelDelta)
    {
        var sv = QuestionListScroll;
        if (sv is null) return;

        sv.ScrollToVerticalOffset(ComputeQuestionListOffset(
            sv.VerticalOffset, wheelDelta, sv.ExtentHeight, sv.ViewportHeight,
            SystemParameters.WheelScrollLines));
    }

    /// <summary>
    /// 一次滚轮之后面板应该停在哪个偏移（纯函数，单测直接钉「不越顶/不越底/不能滚就不动」）。
    /// <paramref name="wheelScrollLines"/> 传 <see cref="SystemParameters.WheelScrollLines"/>：
    /// 负数＝系统设成「一次一页」，0＝系统关掉滚轮。0 也照样滚——面板是用户显式悬浮出来的，
    /// 此时「滚不动」只会让人以为面板卡死。
    /// </summary>
    public static double ComputeQuestionListOffset(
        double currentOffset, int wheelDelta, double extentHeight, double viewportHeight, int wheelScrollLines)
    {
        if (wheelDelta == 0) return currentOffset;

        var scrollable = extentHeight - viewportHeight;
        if (scrollable <= 0) return 0;   // 没有可滚内容：停在顶（也不吞事件由调用方决定）

        var step = wheelScrollLines < 0
            ? viewportHeight
            : wheelScrollLines == 0
                ? QuestionListWheelStep * 3
                : wheelScrollLines * QuestionListWheelStep;

        if (step <= 0) step = QuestionListWheelStep;

        var next = currentOffset - (wheelDelta > 0 ? step : -step);
        return Math.Clamp(next, 0, scrollable);
    }

    /// <summary>列表打开期间持续观察指针位置；关掉即停表，不留后台轮询。</summary>
    private void EnsureQuestionListWatch()
    {
        if (!QuestionListPopup.IsOpen) return;

        if (_questionListWatch == null)
        {
            _questionListWatch = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _questionListWatch.Tick += OnQuestionListWatchTick;
        }
        if (!_questionListWatch.IsEnabled) _questionListWatch.Start();
    }

    private void OnQuestionListWatchTick(object? sender, EventArgs e)
    {
        if (!QuestionListPopup.IsOpen) { CloseQuestionList(); return; }

        if (IsPointerOverQuestionUi())
        {
            _questionOutsideTicks = 0;
            return;
        }

        // 连续两次采样都在外面才关：给「刻度条 → 列表」之间那点空隙留缓冲，避免闪烁
        _questionOutsideTicks++;
        if (_questionOutsideTicks >= QuestionListGraceTicks)
            CloseQuestionList();
    }

    /// <summary>显式关闭出口：点击跳转 / 视图卸载都走这里，保证计时器不残留。</summary>
    private void CloseQuestionList()
    {
        _questionListWatch?.Stop();
        _questionOutsideTicks = 0;
        QuestionListPopup.IsOpen = false;

        // ★★ 2026-11-16：面板收起时同步熄灭高亮。Popup 关闭不会再发 MouseLeave，
        //   不清就会留一条紫色刻度在竖条上，直到下次悬浮才被顶掉。
        ClearNavigatorHighlight(null);
    }

    /// <summary>
    /// ★ 绝不能用 <c>QuestionListPopup.IsMouseOver</c> 判定：Popup 自带独立 HWND，
    /// 鼠标离开后该值不复位（正是「移开不消失」的根因）。改为查两棵可视树的根元素，
    /// 再用 Mouse.DirectlyOver 的祖先链兜底。
    /// </summary>
    private bool IsPointerOverQuestionUi()
    {
        var listRoot = QuestionListPopup.Child as FrameworkElement;
        var navigatorHovered = QuestionNavigatorBorder.IsMouseOver;
        var listRootHovered = listRoot?.IsMouseOver ?? false;
        var pointerInSubtree = IsPointerInQuestionSubtree(listRoot);

        // 纯判定抽成静态方法供单测覆盖，三个来源任一命中就保持打开
        return !ShouldCloseQuestionList(navigatorHovered, listRootHovered, pointerInSubtree);
    }

    public static bool ShouldCloseQuestionList(bool navigatorHovered, bool listRootHovered, bool pointerInSubtree)
        => !navigatorHovered && !listRootHovered && !pointerInSubtree;

    private bool IsPointerInQuestionSubtree(FrameworkElement? listRoot)
    {
        var over = Mouse.DirectlyOver as DependencyObject;
        var guard = 0;
        while (over is not null && guard++ < 64)
        {
            if (ReferenceEquals(over, QuestionNavigatorBorder)
                || (listRoot is not null && ReferenceEquals(over, listRoot)))
                return true;

            DependencyObject? parent = null;
            try { parent = VisualTreeHelper.GetParent(over); }
            catch { /* 跨可视树元素可能取不到父节点，忽略即可 */ }

            if (parent is null)
            {
                if (over is FrameworkElement fe) parent = fe.Parent;
                else if (over is FrameworkContentElement fce) parent = fce.Parent;
            }

            if (parent is null || ReferenceEquals(parent, over)) break;
            over = parent;
        }
        return false;
    }

    private void QuestionAnchor_Click(object sender, RoutedEventArgs e)
    {
        JumpToQuestion(sender);
        CloseQuestionList();
    }

    private void QuestionList_Click(object sender, RoutedEventArgs e)
    {
        JumpToQuestion(sender);
        CloseQuestionList();
    }

    private void JumpToQuestion(object sender)
    {
        if (_vm is null) return;
        if ((sender as FrameworkElement)?.Tag is not ChatItem item) return;

        var sv = ResolveScrollViewer();
        if (sv is null) return;

        var index = _vm.Messages.IndexOf(item);
        if (index < 0) return;

        // ★★ 2026-11-16：列表已是**像素**单位，index 不再是 offset（旧写法会把
        //   「第 37 条」当成「第 37 像素」，等于永远跳回顶部）。
        //   BringIndexIntoViewPublic 是虚拟化面板的公开入口：它按当前滚动单位换算，
        //   且能为尚未实例化的条目生成容器（虚拟化下该条可能还没有 ContentPresenter）。
        if (FindItemScrollPanel(sv) is VirtualizingPanel vp)
            vp.BringIndexIntoViewPublic(index);
        else
            sv.ScrollToVerticalOffset(0);

        // 跳走之后不要再被「贴底跟随」拽回去（ScrollChanged 会按当前位置重算，这里显式置掉）
        _stickToBottom = false;

        // 长会话里跳完常常「不知道跳到哪了」——目标气泡短暂点亮一下
        HighlightJumpedBubble(item);
    }

    private void OnScrollToBottomRequested()
    {
        // 流式刷新（同一条气泡内容增长）：仅当用户本就停在底部时才跟随，
        // 避免用户向上翻历史时被强行拽回底部。
        if (_stickToBottom) ScrollToBottom();
    }

    private void ChatScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        var sv = (ScrollViewer)sender;

        // ★★ 2026-11-16：改成像素单位后必须加这道闸门。
        //   条目单位时，内容增长（流式追加 / 展开气泡）不影响 ExtentHeight（它是条目数），
        //   所以下面这行不会误判。像素单位下内容一变长 ExtentHeight 立刻变大、而
        //   VerticalOffset 不变 ⇒「当前位置 >= 底部 - 24」瞬间为假 ⇒ _stickToBottom 变 false，
        //   流式第一帧就丢掉自动跟随，之后永远不再贴底。
        //   ScrollViewer 无法区分"用户拖动"与"程序滚动"（两者都是 VerticalChange != 0），
        //   但**内容增长导致的纯 extent 变化**（VerticalChange == 0）一定是非用户行为，直接不重算。
        if (e.ExtentHeightChange != 0 && e.VerticalChange == 0) return;

        _stickToBottom = sv.VerticalOffset
            >= sv.ExtentHeight - sv.ViewportHeight - StickToBottomSlack;
    }

    private void ScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var sv = (ScrollViewer)sender;
        if (e.Handled) return;

        try
        {
            // ★ 2026-11-04：光标在内部可滚区域时**必须自己驱动它**，不能只「放行」。
            //   放行的原意是让内层 ScrollViewer 自己处理，但 AI 正文的命中元素是
            //   FlowDocument 里的 Run/Paragraph（内容元素），冒泡链上先遇到
            //   MarkdownViewer 内部的 FlowDocumentScrollViewer：它只要 ScrollInfo 非空就
            //   `e.Handled = true`，哪怕自己 ScrollableHeight=0（高度被外层放开、内容一次排完）
            //   一点也滚不动 —— 滚轮被吃掉，外层 ContentScroll 永远收不到。
            //   现象正是「思考区能滚、回复区截断且滚不动」：思考区是纯 TextBlock，
            //   内层没有这个黑洞；正文有。所以这里主动滚最近的可滚内层，并已滚到边界时
            //   把滚轮交还给消息列表（否则滚到底后鼠标停在正文上就再也翻不动列表）。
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

            // ★★ 2026-11-16：列表已改为**像素**滚动（ScrollUnit=Pixel 挂在 ItemsControl 上，
            //   探针 tools/probe-scroll 实测 extent 由 20 条目 → 20680px，且条目高度变化时
            //   滚动范围实时更新）。原来那套"按条目步进"是条目单位的补丁，现已删除：
            //   它的存在理由（一次跳 N 条会整段越过 2000px 的长消息）随单位修正一起消失。
            //
            //   步进量：系统 WheelScrollLines（默认 3）× 每行像素。96px ≈ 6 行，接近
            //   浏览器体感；系统设为"整页滚动"（负数）时按视口高整页翻。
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
            // ★ 2026-10-19：滚轮转发失败绝不冒泡成未处理异常——输入事件里抛异常会直接
            //   崩掉整个应用（线上已崩过一次：Markdown 表格单元格上滚轮 → TableCell）。
            //   失败的最坏结果只是"这次滚轮没滚"，可接受。
        }
    }

    /// <summary>
    /// 找到「已与 ScrollViewer 委派挂接」的条目面板（VSP 等 IScrollInfo 实现）。
    /// ScrollOwner 非空 = 该面板接管滚动（虚拟化生效）；为空 = 虚拟化静默失败。
    /// 注意：滚动**单位**由 ItemsControl 上的 <c>VirtualizingPanel.ScrollUnit</c> 决定，
    /// 与是否委派无关——本方法只用于取面板做 BringIndexIntoViewPublic。
    /// （ScrollViewer.ScrollInfo 是 protected，只能从可视树取面板。）
    /// </summary>
    private static Panel? FindItemScrollPanel(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Panel p && p is IScrollInfo si && si.ScrollOwner != null) return p;
            var found = FindItemScrollPanel(child);
            if (found != null) return found;
        }
        return null;
    }


    /// <summary>
    /// 从事件源向上找最近「真能滚」的内部 ScrollViewer（思考折叠面板 / AI 正文的 ContentScroll）。
    ///
    /// <para>判定仍是 <c>ScrollableHeight &gt; 0</c>：MarkdownViewer 内部那个
    /// <c>FlowDocumentScrollViewer</c> 的 ScrollableHeight 恒为 0（外层把它当无限高测量，
    /// 内容一次排完），必须跳过；命中它的后果见 <see cref="ScrollViewer_PreviewMouseWheel"/>。</para>
    ///
    /// <para>内容元素（FlowDocument 的 Run/Paragraph/TableCell）不在可视树里，
    /// 只能走逻辑树向上——这也是本方法不用 <c>VisualTreeHelper</c> 硬爬的原因。</para>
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
    /// 按系统滚轮行数驱动内层滚动。返回 false = 这一格已经到头（offset 没变），
    /// 让调用方把滚轮交还给消息列表——否则长回复滚到底后，鼠标停在正文上就再也翻不动整段对话。
    /// </summary>
    private static bool TryScrollInner(ScrollViewer inner, int delta)
    {
        var before = inner.VerticalOffset;
        var notches = Math.Max(1, Math.Abs(delta) / 120);

        // WheelScrollLines < 0 = 系统设置「整页滚动」；= 0 表示禁用滚轮滚动，这里按 1 行兜底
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
    /// ★ 2026-10-19：安全取父级。<c>VisualTreeHelper.GetParent</c> 遇到**内容元素**
    /// （FlowDocument 的 TableCell / TableRow / Paragraph / Run——Markdown 表格与
    /// 普通文本被滚轮命中时 OriginalSource 就是它们）会抛
    /// <c>InvalidOperationException: 不是 Visual 或 Visual3D</c>，输入事件里抛出即应用崩溃。
    /// 内容元素不在可视树里，只能走逻辑树。
    /// </summary>
    private static DependencyObject? GetParentSafe(DependencyObject current)
        => current is Visual or Visual3D
            ? VisualTreeHelper.GetParent(current)
            : LogicalTreeHelper.GetParent(current);

    private void ScrollToBottom()
    {
        var sv = _scrollViewer;
        if (sv == null) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            // ★ 必须先 UpdateLayout：新增/增长的消息还没参与布局时 ExtentHeight 是旧值，
            //   ScrollToEnd() 只会停在“旧底部”，看起来就是“没有自动滚动”。
            sv.UpdateLayout();
            sv.ScrollToEnd();
        }));
    }



    private void ChatInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (DataContext is ChatPanelViewModel vm)
                vm.SendChatCommand.Execute();
            e.Handled = true;
            return;
        }

        // ★ 2026-10-20：粘贴图片**不在这里拦**。Ctrl+V 被 CommandManager 在
        //   PreProcessInput 阶段就翻译成 ApplicationCommands.Paste 并**先于** KeyDown
        //   执行——在 KeyDown 里拦为时已晚（旧实现如此，粘贴图片从未生效）。
        //   正确拦截点是命令层：见 AttachPasteHandler 的
        //   CommandManager.AddPreviewExecutedHandler（Ctrl+V 与右键菜单粘贴全覆盖）。
    }

    /// <summary>
    /// ★ 2026-10-20：粘贴图片的拦截点（两层，互斥不双挂）。
    /// ① <b>命令层（主）</b>：<see cref="CommandManager.AddPreviewExecutedHandler"/> 拦
    ///    ApplicationCommands.Paste——Ctrl+V 与右键菜单「粘贴」都走这个命令。
    ///    Preview 阶段先于 TextBox 自己的命令绑定执行，置 Handled 即阻止粘贴；
    /// ② <b>DataObject.Pasting（兜底）</b>：拦直接调用 TextBox.Paste() 的路径。
    /// 为何不在 KeyDown 拦 Ctrl+V：CommandManager 在 PreProcessInput（早于任何
    /// KeyDown）就把手势翻译成命令并执行——KeyDown 拦截永远慢一步（旧实现两连败）。
    /// 具体实现（含全格式剪贴板解码）在 <see cref="ClipboardImagePaste"/>，可被
    /// verify-paste-image 在 STA 环境直接验证。
    /// </summary>
    private bool _pasteHandlerAttached;

    private void AttachPasteHandler()
    {
        if (_pasteHandlerAttached) return;
        if (ChatInputTextBox == null) return;

        ClipboardImagePaste.AttachPasteInterceptor(ChatInputTextBox, imagePath =>
        {
            if (DataContext is ChatPanelViewModel vm)
                vm.AddFiles(new[] { imagePath });
        });
        _pasteHandlerAttached = true;
    }

    private void PhraseBtn_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        PhrasePopup.IsOpen = !PhrasePopup.IsOpen;
    }


    /// <summary>
    /// ★ 2026-10-20：拖拽悬停（**隧道**阶段，先于 TextBox/FlowDocument 的内置拖拽
    /// 类处理器，不会被吞）。只对「文件拖拽」显示复制光标；其他拖拽不处理（放行，
    /// 保留「拖文本进输入框」的原生行为）。
    /// </summary>
    private void ChatPanel_PreviewDragOver(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        catch
        {
            // 取拖拽数据失败：不设光标也不吞事件，保持默认行为
        }
    }

    /// <summary>
    /// ★ 2026-10-20：拖拽落点（**隧道**阶段）。文件拖拽 → VM.AddFiles（目录过滤/
    /// 去重/存在性检查都在 VM）；并置 Handled 阻止 TextBox 内置 drop 把文件路径
    /// 当文本插进输入框。非文件拖拽放行（文本拖进输入框仍可用）。
    /// 取 Data 可能因拖拽源异常抛 COM 异常——输入事件里抛异常 = 应用崩溃，必须兜住。
    /// </summary>
    private void ChatPanel_PreviewDrop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

            if (DataContext is ChatPanelViewModel vm)
                vm.AddFiles(files);
            e.Handled = true;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ChatPanel", $"拖拽添加附件失败: {ex.Message}", "error");
        }
    }

    private void ListBoxItem_MouseLeftButtonUp111(object sender, MouseButtonEventArgs e)
    {
        // 只有在没有 Shift/Ctrl 的情况下，才触发"切换当前会话"
        // Shift/Ctrl 多选时只更新 IsSelected，不 switch 会话
        if (Keyboard.Modifiers == ModifierKeys.None)
        {
            var item = sender as ListBoxItem;
            if (item?.DataContext is SessionHeader session)
            {
                var vm = DataContext as ChatPanelViewModel; // 或通过其他方式拿到 VM
                vm?.SwitchSessionCommand.Execute(session);
            }
        }
    }


    private void RightSessionListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 取消选中的项 → IsSelected = false
        foreach (SessionHeader item in e.RemovedItems.OfType<SessionHeader>())
            item.IsSelected = false;

        // 新选中的项 → IsSelected = true
        foreach (SessionHeader item in e.AddedItems.OfType<SessionHeader>())
            item.IsSelected = true;
    }

    private void ListBoxItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // ── 多选保护：Ctrl / Shift 按下时只做选中，不切换会话
        if (Keyboard.IsKeyDown(Key.LeftCtrl) ||
            Keyboard.IsKeyDown(Key.RightCtrl) ||
            Keyboard.IsKeyDown(Key.LeftShift) ||
            Keyboard.IsKeyDown(Key.RightShift))
        {
            return;
        }

        if (sender is ListBoxItem { DataContext: SessionHeader session })
        {
            var vm = DataContext as ChatPanelViewModel;
            vm?.SwitchSessionCommand.Execute(session);
        }
    }

    private void ChatInput_PreviewKeyDown_Paste(object sender, KeyEventArgs e)
    {
        bool isPaste = (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
                    || (e.Key == Key.Insert && Keyboard.Modifiers == ModifierKeys.Shift);
        if (!isPaste || DataContext is not ChatPanelViewModel vm) return;

        try
        {
            // 资源管理器里复制的文件
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList().Cast<string>();
                if (vm.AddFiles(files) > 0) e.Handled = true;
                return;
            }

            // 纯图片（截图工具、浏览器"复制图片"）；同时含文本时走默认文本粘贴
            if (Clipboard.ContainsImage() && !Clipboard.ContainsText())
            {
                var img = Clipboard.GetImage();
                if (img != null && vm.AddClipboardImage(img))
                    e.Handled = true;
            }
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // 剪贴板被占用：放行，按默认行为处理
        }
    }

    /// <summary>
    /// 面板宽度 &lt; 300 时自动折叠右侧会话历史（若已打开）。
    /// ★ 只关不自动开：宽度恢复后由用户手动重开，避免反复自动切换造成抖动。
    /// </summary>
    private void OnPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width >= 300) return;
        (DataContext as ChatPanelViewModel)?.AutoCloseSessionPanelIfNarrow();
    }
}
