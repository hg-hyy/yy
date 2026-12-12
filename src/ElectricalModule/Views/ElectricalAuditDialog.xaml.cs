using System.Windows.Controls;
using ElectricalModule.ViewModels;

namespace ElectricalModule.Views;

/// <summary>
/// 电气审查对话框（Ribbon → 电气 → 电气审查）：
/// 上部规则勾选 + 开始检查；下部检查结果与整改建议。
/// 逻辑全部在 ElectricalAuditDialogViewModel；本文件只做 XAML 装配。
/// </summary>
public partial class ElectricalAuditDialog : UserControl
{
    public ElectricalAuditDialog()
    {
        InitializeComponent();
    }
}
