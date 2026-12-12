using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「给页编号」View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 选项全部 TwoWay 绑到 RenumberPagesDialogViewModel.Options。
/// </summary>
public partial class RenumberPagesDialog : UserControl
{
    public RenumberPagesDialog()
    {
        InitializeComponent();
    }
}
