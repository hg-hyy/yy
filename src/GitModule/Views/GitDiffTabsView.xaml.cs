using GitModule.ViewModels;
using System.Windows.Controls;

namespace GitModule.Views;

/// <summary>
/// 差异视图（多标签页）。标签条与工具栏在这里，Monaco 由内部的 <see cref="GitDiffView"/> 承载；
/// ViewModel 通过 IGitDiffView 桥接推内容，不直接接触 WebView2。
/// </summary>
public partial class GitDiffTabsView : UserControl
{
    public GitDiffTabsView(GitDiffTabsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.AttachView(DiffHost);
    }
}
