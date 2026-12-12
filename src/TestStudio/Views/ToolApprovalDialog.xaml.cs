using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TestStudio.ViewModels;

namespace TestStudio.Views
{
    /// <summary>
    /// 工具审批弹窗（专用样式，替代原来的通用确认框）。
    /// 视图只负责键盘交互，其余全走 ViewModel 绑定。
    /// </summary>
    public partial class ToolApprovalDialog : UserControl
    {
        public ToolApprovalDialog()
        {
            InitializeComponent();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // 宿主是 Prism 动态创建的 Window，Esc 只能挂在窗口级才稳定生效
            var host = Window.GetWindow(this);
            if (host != null) host.PreviewKeyDown += OnHostPreviewKeyDown;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            var host = Window.GetWindow(this);
            if (host != null) host.PreviewKeyDown -= OnHostPreviewKeyDown;
        }

        /// <summary>Esc = 拒绝（安全默认值）；不设 Enter 默认键，避免误批准危险命令。</summary>
        private void OnHostPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;

            // Prism 的 DelegateCommand 只暴露无参 Execute()（Execute(object) 是显式接口实现）
            (DataContext as ToolApprovalDialogViewModel)?.DenyCommand.Execute();
            e.Handled = true;
        }
    }
}
