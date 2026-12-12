using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「对连接进行说明」View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 方案下拉/规则表/嵌套配置中心均在 DesignateConnectionsDialogViewModel。
/// </summary>
public partial class DesignateConnectionsDialog : UserControl
{
    public DesignateConnectionsDialog()
    {
        InitializeComponent();
    }
}
