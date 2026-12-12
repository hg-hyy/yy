using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「设置: 连接编号」配置中心 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 方案增删/筛选器与放置参数均在 ConnectionNumberingConfigDialogViewModel。
/// </summary>
public partial class ConnectionNumberingConfigDialog : UserControl
{
    public ConnectionNumberingConfigDialog()
    {
        InitializeComponent();
    }
}
