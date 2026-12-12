using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「报表」主对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 双 Tab 树/属性网格/右键菜单/嵌套弹窗（确定报表→设置→页分类）全部在
/// GenerateReportDialogViewModel（prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class GenerateReportDialog : UserControl
{
    public GenerateReportDialog()
    {
        InitializeComponent();
    }
}
