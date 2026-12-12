using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「页属性 / 新建页」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 聚合引擎/完整页名/页类型库/属性明细均在 PagePropertiesDialogViewModel
/// （prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class PagePropertiesDialog : UserControl
{
    public PagePropertiesDialog()
    {
        InitializeComponent();
    }
}
