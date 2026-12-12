using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「选择导出图纸」View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 项目切换联动/预选页均在 SelectCadPageDialogViewModel。
/// </summary>
public partial class SelectCadPageDialog : UserControl
{
    public SelectCadPageDialog()
    {
        InitializeComponent();
    }
}
