using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「PLC 地址与 I/O 分配列表管理器」View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 自动编址 / TIA 变量表导出 / 应用均在 PlcAssignmentDialogViewModel。
/// </summary>
public partial class PlcAssignmentDialog : UserControl
{
    public PlcAssignmentDialog()
    {
        InitializeComponent();
    }
}
