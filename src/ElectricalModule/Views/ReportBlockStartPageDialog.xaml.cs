using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「报表块的起始页」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 结构标识符选择/页导航器联动/起始页拼接均在 ReportBlockStartPageDialogViewModel
/// （prism:ViewModelLocator 自动装配）。PageNavNode 已迁至 ViewModels。
/// </summary>
public partial class ReportBlockStartPageDialog : UserControl
{
    public ReportBlockStartPageDialog()
    {
        InitializeComponent();
    }
}
