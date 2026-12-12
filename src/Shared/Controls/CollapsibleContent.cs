using System;
using System.Windows;
using System.Windows.Controls;

namespace Shared.Controls;

/// <summary>
/// 长内容折叠容器（2026-11-16）。
///
/// <para>取代消息气泡原来的 <c>&lt;ScrollViewer MaxHeight="360"&gt;</c>。旧做法有两个副作用：
/// ①内层滚动区抢走滚轮（<c>FindScrollableInner</c> 一旦命中就把 Delta 吃掉，鼠标停在长回复上
/// 只能滚这条消息内部，要滚很多下才出得去）；②内容被静默裁掉一截却没有"还有内容"的提示
/// （实测长回复被裁 21%、超长回复被裁 38%）。</para>
///
/// <para>本容器改成"默认收起到 <see cref="CollapsedHeight"/>，点按钮展开"，内容始终按自然高度布局
/// （Arrange 给子元素完整高度，父级 <c>ClipToBounds</c> 裁切），所以：
/// 没有内层滚动 —&gt; 滚轮永远归消息列表；有 <see cref="HasOverflow"/> 信号 —&gt; 能显示"展开全文"。</para>
///
/// <para><b>为什么不按 Measure 约束去压子元素</b>：FlowDocument 收到受限高度会重新分页/裁行，
/// 展开后再设回去会触发一次完整重排（长回复几百 ms）。只裁显示、不压布局，展开是纯视觉切换。</para>
/// </summary>
public class CollapsibleContent : Decorator
{
    /// <summary>收起时的高度（px）。260 比旧的 360 低约 28%，正好是"一屏能看到小半条回复"的量。</summary>
    public static readonly DependencyProperty CollapsedHeightProperty = DependencyProperty.Register(
        nameof(CollapsedHeight),
        typeof(double),
        typeof(CollapsibleContent),
        new FrameworkPropertyMetadata(260.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>
    /// 是否展开。双向绑定到 <c>ChatItem.IsContentExpanded</c>——状态必须存在模型上，
    /// 否则虚拟化复用（Recycling）会把展开态丢掉（同 IsReasoningExpanded 的理由）。
    /// </summary>
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded),
        typeof(bool),
        typeof(CollapsibleContent),
        new FrameworkPropertyMetadata(
            true,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>
    /// 是否允许折叠。流式生成期间必须为 false：内容每 150ms 变长，折叠会导致
    /// 用户看不到最新输出（此时应整段展开并跟随贴底）。
    /// </summary>
    public static readonly DependencyProperty EnableCollapseProperty = DependencyProperty.Register(
        nameof(EnableCollapse),
        typeof(bool),
        typeof(CollapsibleContent),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private static readonly DependencyPropertyKey HasOverflowPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HasOverflow),
        typeof(bool),
        typeof(CollapsibleContent),
        new PropertyMetadata(false));

    /// <summary>内容超过 <see cref="CollapsedHeight"/> 且允许折叠。驱动"展开全文"按钮显隐。</summary>
    public static readonly DependencyProperty HasOverflowProperty = HasOverflowPropertyKey.DependencyProperty;

    public CollapsibleContent()
    {
        // 关键：子元素按自然高度排列，超出部分靠这里裁掉（而不是压它的布局）。
        ClipToBounds = true;
    }

    public double CollapsedHeight
    {
        get => (double)GetValue(CollapsedHeightProperty);
        set => SetValue(CollapsedHeightProperty, value);
    }

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public bool EnableCollapse
    {
        get => (bool)GetValue(EnableCollapseProperty);
        set => SetValue(EnableCollapseProperty, value);
    }

    public bool HasOverflow => (bool)GetValue(HasOverflowProperty);

    protected override Size MeasureOverride(Size constraint)
    {
        var child = Child;
        if (child is null)
        {
            SetHasOverflow(false);
            return default;
        }

        // 只测一次：以无限高拿自然高度。再以受限高度复测会让 FlowDocument 重排，
        // 展开/收起各付一次长回复的排版代价。
        var width = double.IsInfinity(constraint.Width) ? double.PositiveInfinity : constraint.Width;
        child.Measure(new Size(width, double.PositiveInfinity));
        var natural = child.DesiredSize;

        var limit = Math.Max(0, CollapsedHeight);
        var overflow = natural.Height > limit + 0.5;
        SetHasOverflow(overflow && EnableCollapse);

        var height = (EnableCollapse && overflow && !IsExpanded) ? limit : natural.Height;
        return new Size(natural.Width, height);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        // 给子元素完整自然高度：折叠只是裁显示，不改布局。
        Child?.Arrange(new Rect(0, 0, arrangeSize.Width, Math.Max(arrangeSize.Height, Child.DesiredSize.Height)));
        return arrangeSize;
    }

    private void SetHasOverflow(bool value)
    {
        // 布局期间改只读 DP：值不变就不写，避免每帧触发一次无意义的绑定通知。
        if (HasOverflow == value) return;
        SetValue(HasOverflowPropertyKey, value);
    }
}
