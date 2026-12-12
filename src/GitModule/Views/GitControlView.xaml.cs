using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GitModule.ViewModels;

namespace GitModule.Views;

public partial class GitControlView : UserControl
{
    // GitViewModel 注册为单例：状态栏、角标和面板共享同一份状态，也保证模块初始化时就开始监听事件。
    public GitControlView(GitViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        // 分支下拉抽成了共享控件 GitBranchPickerView（状态栏复用），这里把单例数据源交给它
        BranchPicker.Git = viewModel;
    }

    /// <summary>「全部提交」右侧的 ▼ 按钮：左键打开下拉菜单（ContextMenu 默认只响应右键）。</summary>
    private void OnCommitMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button || button.ContextMenu is null) return;

        // ContextMenu 是独立视觉树：显式带上 DataContext，保证菜单项的命令绑定生效
        button.ContextMenu.DataContext = DataContext;

        // 对齐到"整组按钮"（全部提交 + ▼）的左边缘，而不是只对齐 ▼ 自己（否则菜单偏右）
        button.ContextMenu.PlacementTarget = CommitButtonGroup;
        button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        button.ContextMenu.HorizontalOffset = 0;
        button.ContextMenu.VerticalOffset = 0;
        button.ContextMenu.IsOpen = true;
    }

    /// <summary>
    /// 列表嵌在外层 ScrollViewer 里，ListBox 会吞掉鼠标滚轮，这里把滚轮事件转交给外层。
    /// </summary>
    private void List_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not Control control || control.Parent is not UIElement parent) return;

        e.Handled = true;
        parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        });
    }
}
