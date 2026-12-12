using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using GitModule.ViewModels;

namespace GitModule.Views;

/// <summary>
/// 分支快速切换/新建控件（从 GitControlView 的分支下拉原样抽取，面板与状态栏复用同一份 UI）。
/// 数据源是 GitViewModel 单例：两处显示与操作始终一致。
/// 弹层的一次性界面状态（开合/筛选/页签/新建行）则在每实例的 GitBranchPickerViewModel 上——
/// 放在单例上会让面板与状态栏两处弹层互相联动（状态栏一点开，左侧面板的弹层跟着展开）。
/// </summary>
public partial class GitBranchPickerView : UserControl
{
    private GitBranchPickerViewModel? _picker;

    public GitBranchPickerView()
    {
        InitializeComponent();

        // 单例事件是强引用：视图卸载时退订，重新加载时再附加（幂等）。
        Loaded += (_, _) => _picker?.Attach();
        Unloaded += (_, _) => _picker?.Detach();
    }

    /// <summary>分支数据源（GitViewModel 单例）。设置时包一层每实例的弹层状态作为 DataContext。</summary>
    public GitViewModel Git
    {
        get => (GitViewModel)GetValue(GitProperty);
        set => SetValue(GitProperty, value);
    }

    public static readonly DependencyProperty GitProperty =
        DependencyProperty.Register(
            nameof(Git), typeof(GitViewModel), typeof(GitBranchPickerView),
            new PropertyMetadata(null, OnGitChanged));

    private static void OnGitChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (GitBranchPickerView)d;
        view._picker = e.NewValue is GitViewModel git ? new GitBranchPickerViewModel(git) : null;
        view.DataContext = view._picker;
    }

    /// <summary>
    /// 弹层出现方向。面板里用 Bottom（默认）；状态栏在窗口底部，必须用 Top 向上弹出。
    /// </summary>
    public PlacementMode PopupPlacement
    {
        get => (PlacementMode)GetValue(PopupPlacementProperty);
        set => SetValue(PopupPlacementProperty, value);
    }

    public static readonly DependencyProperty PopupPlacementProperty =
        DependencyProperty.Register(
            nameof(PopupPlacement), typeof(PlacementMode), typeof(GitBranchPickerView),
            new PropertyMetadata(PlacementMode.Bottom));

    /// <summary>弹层宽度。状态栏靠右，收窄一点避免超出屏幕右缘。</summary>
    public double PopupWidth
    {
        get => (double)GetValue(PopupWidthProperty);
        set => SetValue(PopupWidthProperty, value);
    }

    public static readonly DependencyProperty PopupWidthProperty =
        DependencyProperty.Register(
            nameof(PopupWidth), typeof(double), typeof(GitBranchPickerView),
            new PropertyMetadata(340.0));


    /// <summary>弹层水平偏移（负值向左）。状态栏弹层贴右缘时用它往左拉；不需要时为 0。</summary>
    public double PopupHorizontalOffset
    {
        get => (double)GetValue(PopupHorizontalOffsetProperty);
        set => SetValue(PopupHorizontalOffsetProperty, value);
    }

    public static readonly DependencyProperty PopupHorizontalOffsetProperty =
        DependencyProperty.Register(
            nameof(PopupHorizontalOffset), typeof(double), typeof(GitBranchPickerView),
            new PropertyMetadata(0.0));




    /// <summary>分支弹层展开时把焦点放到筛选框，直接输入即可过滤。</summary>
    private void OnBranchPopupOpened(object sender, EventArgs e)
    {
        BranchFilterBox.Focus();
        BranchFilterBox.SelectAll();
    }
}
