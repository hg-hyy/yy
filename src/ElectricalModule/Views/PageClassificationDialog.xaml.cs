using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「页分类」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 排序依据联动/结构明细勾选/确定取消均在 PageClassificationDialogViewModel
/// （prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class PageClassificationDialog : UserControl
{
    public PageClassificationDialog()
    {
        InitializeComponent();
    }
}
