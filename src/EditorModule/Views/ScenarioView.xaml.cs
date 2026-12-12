using EditorModule.ViewModels;
using System.Windows;
using System.Windows.Controls;

namespace EditorModule.Views
{
    public partial class ScenarioView : UserControl
    {
        public ScenarioView()
        {
            InitializeComponent();

            // ★ 兜底消费「对话创建文件 → 编辑器打开」的待处理请求。
            //   时机很关键：只有本视图进入可视树后，内部嵌套的 MonacoRegion 才注册完成，
            //   此时才能安全导航到 MonacoView 并推送文件内容。
            //   DataContextChanged 覆盖"Prism 刚注入 VM"的时刻；Loaded 覆盖"视图每次显示"
            //   （含区域重新激活）——两者都会触发幂等的兜底消费。
            DataContextChanged += (_, __) => DrainPendingOpen();
            Loaded += (_, __) =>
            {
                if (DataContext is ScenarioViewModel vm) vm.IsViewAttached = true;
                DrainPendingOpen();
            };
            Unloaded += (_, __) =>
            {
                if (DataContext is ScenarioViewModel vm) vm.IsViewAttached = false;
            };
        }

        private void DrainPendingOpen()
            => (DataContext as ScenarioViewModel)?.TryDrainPendingEditorFile();
    }
}
