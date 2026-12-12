using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「完整页名」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 结构标识符选择/页名拼接均在 FullPageNameDialogViewModel（prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class FullPageNameDialog : UserControl
{
    public FullPageNameDialog()
    {
        InitializeComponent();
    }
}
