using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「属性(元件): 常规设备」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 全部命令/绑定在 DevicePropertiesDialogViewModel（prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class DevicePropertiesDialog : UserControl
{
    public DevicePropertiesDialog()
    {
        InitializeComponent();
    }
}
