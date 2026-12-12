using System.Windows;
using System.Windows.Controls;
using ElectricalModule.ViewModels;

namespace ElectricalModule.Views;

/// <summary>
/// PLC 通讯面板（运行时）：连接参数 / 仿真 / 信号映射 / 诊断。
/// 逻辑全部在 PlcCommDialogViewModel；本文件只做 XAML 装配 + 左侧导航事件转发
/// （禁 MessageBox，状态一律走 VM.StatusMessage）。
/// </summary>
public partial class PlcCommDialog : UserControl
{
    public PlcCommDialog()
    {
        InitializeComponent();
    }

    /// <summary>左侧图标导航 → VM.SelectedSection（0 在线访问 / 1 仿真 / 2 映射 / 3 诊断）。</summary>
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb) return;
        if (rb.Tag is not string tag || !int.TryParse(tag, out var section)) return;
        if (DataContext is PlcCommDialogViewModel vm) vm.SelectedSection = section;
    }
}
