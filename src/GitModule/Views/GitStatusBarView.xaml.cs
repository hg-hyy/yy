using System.Windows.Controls;
using GitModule.ViewModels;

namespace GitModule.Views;

public partial class GitStatusBarView : UserControl
{
    /// <summary>
    /// 状态栏 Git 项：更改数（点击打开更改面板）+ 分支（点击弹出切换/新建）。
    /// 两个 ViewModel 都是单例——更改数与 Git 面板共用快照，分支选择器与面板共用 GitViewModel。
    /// </summary>
    public GitStatusBarView(GitStatusIndicatorViewModel statusVm, GitViewModel gitVm)
    {
        InitializeComponent();
        DataContext = statusVm;

        // 分支选择器的数据源（GitControlView 的分支下拉是同一个控件、同一个单例）
        BranchPicker.Git = gitVm;
    }
}
