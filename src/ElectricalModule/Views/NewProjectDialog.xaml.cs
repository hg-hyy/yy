using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「创建项目」对话框 View（文件 NewProjectDialog.xaml，类名 CreateProjectDialog）——
/// 纯 MVVM 标杆形态：零交互逻辑，表单/浏览/工程模型构建均在 CreateProjectDialogViewModel
/// （prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class CreateProjectDialog : UserControl
{
    public CreateProjectDialog()
    {
        InitializeComponent();
    }
}
