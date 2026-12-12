using Core.Models;
using System.Windows;
using System.Windows.Controls;

namespace TestStudio.Views
{
    /// <summary>
    /// HelloView.xaml 的交互逻辑
    /// </summary>
    public partial class HelloView : UserControl
    {
        public HelloView()
        {
            InitializeComponent();
        }

        /// <summary>点击「最近活动」任意一条 → 弹出该活动的日志详情。</summary>
        private void Activities_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is not ListBox listBox) return;
            if (listBox.SelectedItem is not ActivityModel activity) return;

            var window = new ActivityDetailWindow(activity)
            {
                Owner = Window.GetWindow(this)
            };
            window.ShowDialog();

            // 清掉选中态，否则同一条活动再次点击不会触发 SelectionChanged
            listBox.SelectedItem = null;
        }
    }
}
