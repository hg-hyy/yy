using System.Windows.Controls;

namespace ChatModule.Views
{
    /// <summary>
    /// AiManagerView.xaml 的交互逻辑
    /// </summary>
    public partial class AiManagerView : UserControl
    {
        public AiManagerView()
        {
            InitializeComponent();
        }

        // ★ 2026-11-28：粘贴仅填入文本框；解析/导入只由按钮显式触发，
        //   避免粘贴过程中（Binding 尚未更新完）被提前解析并把 JSON 清掉。
    }
}
