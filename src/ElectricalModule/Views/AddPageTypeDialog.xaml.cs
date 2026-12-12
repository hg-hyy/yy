using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「添加页类型」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 页类型全集与选择回传均在 AddPageTypeDialogViewModel（prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class AddPageTypeDialog : UserControl
{
    public AddPageTypeDialog()
    {
        InitializeComponent();
    }
}
