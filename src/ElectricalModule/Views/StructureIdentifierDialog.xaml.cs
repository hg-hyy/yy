using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「结构标识符管理」View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 三种结构模式切换（TreeViewItem.IsSelected 双向绑定）/ 明细增删均在
/// StructureIdentifierDialogViewModel。
/// </summary>
public partial class StructureIdentifierDialog : UserControl
{
    public StructureIdentifierDialog()
    {
        InitializeComponent();
    }
}
