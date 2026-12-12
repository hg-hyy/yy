using System.Windows.Controls;
using GitModule.ViewModels;

namespace GitModule.Views;

/// <summary>
/// 提交历史视图。GitHistoryViewModel 是单例：模块初始化时就创建，
/// 保证 Git 面板的"查看历史"事件总有订阅方（一次性广播，订阅方必须先于发布方存在）。
/// </summary>
public partial class GitHistoryView : UserControl
{
    public GitHistoryView(GitHistoryViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
