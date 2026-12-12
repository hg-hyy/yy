using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「功能定义」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 目录树/特性面板/确定校验均在 FunctionDefinitionDialogViewModel（prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class FunctionDefinitionDialog : UserControl
{
    public FunctionDefinitionDialog()
    {
        InitializeComponent();
    }
}
