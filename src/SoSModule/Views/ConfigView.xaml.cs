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
                SwitchPanel("SOS");
            }
        };

    }


    // 统一导航点击事件
    private void NavSOS_Click(object sender, MouseButtonEventArgs e) => SwitchPanel("SOS");


    /// <summary>
    /// 核心导航切换逻辑
    /// </summary>
    private void SwitchPanel(string name)
    {
        if (DataContext is not ConfigViewModel vm) return;

        // 1. 仅修改 ViewModel 状态，UI 颜色和图标将通过 XAML 转换器自动更新
        vm.CurrentNav = name;

        // 2. 控制右侧面板显隐 (如果 XAML 没绑定 Visibility，可保留这两行)
        if (SosPanel != null) SosPanel.Visibility = (name == "SOS") ? Visibility.Visible : Visibility.Collapsed;
    }
}
