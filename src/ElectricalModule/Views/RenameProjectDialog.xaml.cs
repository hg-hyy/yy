using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「重命名项目/页」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 空名校验与结果回传均在 RenameProjectDialogViewModel（prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class RenameProjectDialog : UserControl
{
    public RenameProjectDialog()
    {
        InitializeComponent();
    }
}
