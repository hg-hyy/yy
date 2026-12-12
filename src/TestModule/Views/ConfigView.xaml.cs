using System.Windows;
using System.Windows.Input;
using TestModule.ViewModels;
using Core.Events;
using System.Windows.Controls;

namespace TestModule.Views;

public partial class ConfigView : UserControl
{

    private IEventAggregator _ea;
    public ConfigView(IEventAggregator eventAggregator)
    {
        InitializeComponent();

        _ea = eventAggregator;

        this.Loaded += (s, e) =>
        {
            if (this.DataContext is ConfigViewModel vm)
            {
                // 1. 设置默认页面为“工作空间”
                SwitchPanel("Activate");

                //// 2. 绑定关闭动作
                //vm.CloseAction = (result) =>
                //{
                //    this.DialogResult = result;
                //};
            }
        };


        _ea.GetEvent<SwitchPanel>().Subscribe(SwitchPanel);
    }

    // 窗口拖动
    //private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    //{
    //    if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    //}

    // 统一导航点击事件
    private void NavActivate_Click(object sender, MouseButtonEventArgs e) => SwitchPanel("Activate");
    private void NavWorkspace_Click(object sender, MouseButtonEventArgs e) => SwitchPanel("Workspace");
    private void NavProduct_Click(object sender, MouseButtonEventArgs e) => SwitchPanel("Product");
    private void NavCentao_Click(object sender, MouseButtonEventArgs e) => SwitchPanel("Centao");
    private void NavPerf_Click(object sender, MouseButtonEventArgs e) => SwitchPanel("Perf");
    private void NavSOS_Click(object sender, MouseButtonEventArgs e) => SwitchPanel("SOS");
    private void NavWeChat_Click(object sender, MouseButtonEventArgs e) => SwitchPanel("WeChat");

    //private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// 核心导航切换逻辑
    /// </summary>
    private void SwitchPanel(string name)
    {
        if (DataContext is not ConfigViewModel vm) return;

        // 1. 仅修改 ViewModel 状态，UI 颜色和图标将通过 XAML 转换器自动更新
        vm.CurrentNav = name;

        // 2. 控制右侧面板显隐 (如果 XAML 没绑定 Visibility，可保留这两行)
        if (ActivatePanel != null) ActivatePanel.Visibility = (name == "Activate") ? Visibility.Visible : Visibility.Collapsed;
        if (WorkspacePanel != null) WorkspacePanel.Visibility = (name == "Workspace") ? Visibility.Visible : Visibility.Collapsed;
        if (ProductPanel != null) ProductPanel.Visibility = (name == "Product") ? Visibility.Visible : Visibility.Collapsed;
        if (CentaoPanel != null) CentaoPanel.Visibility = (name == "Centao") ? Visibility.Visible : Visibility.Collapsed;
        if (PerfPanel != null) PerfPanel.Visibility = (name == "Perf") ? Visibility.Visible : Visibility.Collapsed;
        if (SosPanel != null) SosPanel.Visibility = (name == "SOS") ? Visibility.Visible : Visibility.Collapsed;
        if (WeChatPanel != null) WeChatPanel.Visibility = (name == "WeChat") ? Visibility.Visible : Visibility.Collapsed;
    }
}
