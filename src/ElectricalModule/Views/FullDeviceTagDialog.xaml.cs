using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「完整设备标识符」构建对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 联动计算与嵌套选择器均在 FullDeviceTagDialogViewModel（prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class FullDeviceTagDialog : UserControl
{
    public FullDeviceTagDialog()
    {
        InitializeComponent();
    }
}
