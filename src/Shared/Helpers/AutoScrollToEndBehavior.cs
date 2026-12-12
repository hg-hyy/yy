using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;

namespace Shared.Helpers;

/// <summary>
/// ★ 2026-10-19：附加行为——内容增长时自动滚到底部（默认「粘底」，用户手动上滚后不再打扰）。
/// 用途：聊天里「思考过程」折叠面板的内部 ScrollViewer。推理内容流式追加时
/// ScrollViewer 不会自动跟随（WPF 默认保持 offset），用户看到的是永远停在顶部。
/// 粘底判定带 4px 容差；用户在流式过程中上滚查看历史时不会被强行拽回。
/// </summary>
public static class AutoScrollToEndBehavior
{
    private static readonly ConditionalWeakTable<ScrollViewer, StrongBox<bool>> Stick = new();

    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled", typeof(bool), typeof(AutoScrollToEndBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);
    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv) return;

        if ((bool)e.NewValue)
        {
            Stick.GetValue(sv, _ => new StrongBox<bool>(true));
            sv.ScrollChanged += OnScrollChanged;
        }
        else
        {
            sv.ScrollChanged -= OnScrollChanged;
            Stick.Remove(sv);
        }
    }

    private static void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        var stick = Stick.GetValue(sv, _ => new StrongBox<bool>(true));

        // 内容变高（流式追加）：此前停在底部就跟随到底
        if (e.ExtentHeightChange > 0)
        {
            if (stick.Value) sv.ScrollToEnd();
            return;
        }

        // 用户主动滚动 / 视口变化：更新粘底状态（4px 容差）
        if (e.VerticalChange != 0 || e.ViewportHeightChange != 0)
            stick.Value = sv.VerticalOffset >= sv.ScrollableHeight - 4;
    }
}
