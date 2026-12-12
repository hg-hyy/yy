using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「设置 - [报表类型]」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 表格模板清单/浏览/确定取消均在 ReportSettingsDialogViewModel
/// （prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class ReportSettingsDialog : UserControl
{
    public ReportSettingsDialog()
    {
        InitializeComponent();
    }
}
