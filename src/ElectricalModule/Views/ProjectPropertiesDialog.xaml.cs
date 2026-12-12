using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「项目属性」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 4 视图导航/属性表格/统计/重命名嵌套均在 ProjectPropertiesDialogViewModel
/// （prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class ProjectPropertiesDialog : UserControl
{
    public ProjectPropertiesDialog()
    {
        InitializeComponent();
    }
}
