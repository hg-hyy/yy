using ChatModule.ViewModels;
using System.Windows;
using System.Windows.Controls;

namespace ChatModule.Views
{
    public partial class TestPanel : UserControl
    {
        public TestPanel()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        // 面板每次导航都会新建 VM，订阅挂在视图生命周期上，切走即解绑，避免旧 VM 被集合长期持有。
        private void OnLoaded(object sender, RoutedEventArgs e)
            => (DataContext as TestPanelViewModel)?.StartWatchingCollection();

        private void OnUnloaded(object sender, RoutedEventArgs e)
            => (DataContext as TestPanelViewModel)?.StopWatchingCollection();
    }
}
