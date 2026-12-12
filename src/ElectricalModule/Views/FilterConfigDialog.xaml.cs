using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「筛选器配置」View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 方案下拉切换 / 规则行增删移动均在 FilterConfigDialogViewModel。
/// </summary>
public partial class FilterConfigDialog : UserControl
{
    public FilterConfigDialog()
    {
        InitializeComponent();
    }
}
