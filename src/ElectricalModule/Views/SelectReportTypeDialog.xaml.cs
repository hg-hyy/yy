using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「确定报表」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 报表类型清单/选中项/确定取消均在 SelectReportTypeDialogViewModel
/// （prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class SelectReportTypeDialog : UserControl
{
    public SelectReportTypeDialog()
    {
        InitializeComponent();
    }
}
