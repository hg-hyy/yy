using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「端子排与跳线集中编辑器」View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 过滤/批量工具/多选行（DataGridSelection 桥）均在 TerminalStripDialogViewModel。
/// </summary>
public partial class TerminalStripDialog : UserControl
{
    public TerminalStripDialog()
    {
        InitializeComponent();
    }
}
