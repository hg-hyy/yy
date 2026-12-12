using System.Windows.Controls;
using System.Windows.Input;
using TestStudio.ViewModels;

namespace TestStudio.Views
{
    public partial class ProductView : UserControl
    {
        public ProductView()
        {
            InitializeComponent();
        }

        /// <summary>双击资源节点：交给 ViewModel 定位到左侧资源树并打开（2026-11-10）。</summary>
        private void OnTreeItemDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is TreeViewItem { DataContext: ResourceNode node }
                && DataContext is ProductViewModel vm)
            {
                vm.OpenInExplorerCommand.Execute(node);
                e.Handled = true;
            }
        }
    }
}
