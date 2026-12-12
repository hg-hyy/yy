using System.Windows.Controls;
using TestStudio.ViewModels;

namespace TestStudio.Views;

/// <summary>
/// 状态栏后台任务入口（点击展开任务面板）。由 MainWindow 从容器解析后放入状态栏，
/// 与 GitStatusBarView 同一套路：ViewModel 单例注入，DataContext 直接给 VM。
/// </summary>
public partial class BackgroundTaskButton : UserControl
{
    public BackgroundTaskButton(BackgroundTaskIndicatorViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
