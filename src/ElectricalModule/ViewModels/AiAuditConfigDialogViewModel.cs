using System.Text;

namespace ElectricalModule.ViewModels;

public class AiAuditConfigDialogViewModel : BindableBase, IDialogAware
{
    // 标准勾选项
    public bool CheckGbt4728 { get; set; } = true;
    public bool CheckIec60204 { get; set; } = true;
    public bool CheckEplanStandard { get; set; } = true;

    // 重点审查项
    public bool CheckOverloadProtection { get; set; } = true;
    public bool CheckInterlockSafety { get; set; } = true;
    public bool CheckWireNumberDup { get; set; } = true;
    public bool CheckPhaseSequence { get; set; } = true;
    public bool CheckAcDcConflict { get; set; } = true;
    public bool CheckShortCircuit { get; set; } = true;

    // 补充自定义规则
    private string _customRules = "1. 正反转接触器主触点与控制线圈必须具备可靠的常闭触点电气互锁；\n2. 急停按钮必须能切断所有动力回路接触器的控制供电。";
    public string CustomRules
    {
        get => _customRules;
        set => SetProperty(ref _customRules, value);
    }

    public DelegateCommand ConfirmCommand { get; }
    public DelegateCommand CancelCommand { get; }

    public AiAuditConfigDialogViewModel()
    {
        ConfirmCommand = new DelegateCommand(OnConfirm);
        CancelCommand = new DelegateCommand(OnCancel);
    }

    private void OnConfirm()
    {
        // 组装格式化的审图规则字符串
        var sb = new StringBuilder();
        sb.AppendLine("### 审查标准与规范：");
        if (CheckGbt4728) sb.AppendLine("- GB/T 4728 电气图用图形符号与绘图习惯");
        if (CheckIec60204) sb.AppendLine("- GB/T 5226.1 / IEC 60204-1 机械电气设备安全标准");
        if (CheckEplanStandard) sb.AppendLine("- 工业级 EPLAN 标准接线与跨页逻辑");

        sb.AppendLine();
        sb.AppendLine("### 必须严格检查的关键点：");
        if (CheckOverloadProtection) sb.AppendLine("- 保护配合：电动机回路中断路器、热继电器与电机的级联配合是否完备，是否存在直接无保护接线");
        if (CheckInterlockSafety) sb.AppendLine("- 安全与互锁：正反转回路、双电源回路是否有机械或电气互锁，急停回路是否合规切断");
        if (CheckPhaseSequence) sb.AppendLine("- 相序匹配：三相动力进线与接触器/热继电器相序 (L1/L2/L3 -> U/V/W) 是否严格对齐，是否存在相序颠倒");
        if (CheckAcDcConflict) sb.AppendLine("- 电平隔离：AC 220V/380V 强电与 DC 24V PLC/传感器控制回路严禁混接短路");
        if (CheckWireNumberDup) sb.AppendLine("- 线号规则：同一等电位导线线号应一致，不同电位导线严禁使用相同线号");
        if (CheckShortCircuit) sb.AppendLine("- 短路诊断：电源正负极（L与N、+24V与0V）严禁通过触点直连形成死短路");

        if (!string.IsNullOrWhiteSpace(CustomRules))
        {
            sb.AppendLine();
            sb.AppendLine("### 项目补充自定义规则：");
            sb.AppendLine(CustomRules.Trim());
        }

        var parameters = new DialogParameters { { "AuditRules", sb.ToString() } };
        RequestClose.Invoke(parameters, ButtonResult.OK);
    }

    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.Cancel);
    }

    // IDialogAware 接口实现
    public string Title => "AI 审图配置与标准设定";
    public DialogCloseListener RequestClose { get; }
    public bool CanCloseDialog() => true;
    public void OnDialogOpened(IDialogParameters parameters) { }
    public void OnDialogClosed() { }
}