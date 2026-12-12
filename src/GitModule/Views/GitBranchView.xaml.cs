using System.Windows.Controls;
using GitModule.ViewModels;

namespace GitModule.Views;

/// <summary>
/// 分支管理视图。GitBranchViewModel 是单例：模块初始化时即创建，
/// 保证 Git 面板的"分支"事件与快照变化总有订阅方（一次性广播，订阅方先于发布方存在）。
/// </summary>
public partial class GitBranchView : UserControl
{
    public GitBranchView(GitBranchViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
