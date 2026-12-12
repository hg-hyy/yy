using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using Core.Models;
using Microsoft.Win32;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「PLC 地址与 I/O 分配列表管理器」对话框 VM（含 TIA Portal 变量表导出）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断
/// WebView2 通信会触发看门狗杀进程，0x80000003，用户实锤）。
/// </summary>
public class PlcAssignmentDialogViewModel : BindableBase, IDialogAware
{
    public PlcAssignmentDialogViewModel()
    {
        AutoReaddressCommand = new DelegateCommand(OnAutoReaddress);
        ExportTiaPortalCsvCommand = new DelegateCommand(OnExportTiaPortalCsv);
        ApplyCommand = new DelegateCommand(OnApply);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    /// <summary>全量通道（调用方传入的同一实例，就地修改）。</summary>
    public List<PlcChannelModel> Channels { get; private set; } = new();

    /// <summary>展示集合。</summary>
    public ObservableCollection<PlcChannelModel> DisplayChannels { get; } = new();

    public DelegateCommand AutoReaddressCommand { get; }
    public DelegateCommand ExportTiaPortalCsvCommand { get; }
    public DelegateCommand ApplyCommand { get; }
    public DelegateCommand CancelCommand { get; }

    // 自动按顺序重新编址 (DI 编为 I0.0..N, DO 编为 Q0.0..N)
    private void OnAutoReaddress()
    {
        int diByte = 0, diBit = 0;
        int dqByte = 0, dqBit = 0;

        foreach (var ch in Channels)
        {
            if (ch.Type == "DI")
            {
                ch.Address = $"I{diByte}.{diBit++}";
                if (diBit > 7) { diByte++; diBit = 0; }
            }
            else
            {
                ch.Address = $"Q{dqByte}.{dqBit++}";
                if (dqBit > 7) { dqByte++; dqBit = 0; }
            }
        }
    }

    // ★ 核心能力：导出可直接在西门子 TIA Portal (博途) 导入的 PLC 变量表 (CSV)
    private void OnExportTiaPortalCsv()
    {
        var sfd = new SaveFileDialog
        {
            Filter = "西门子博途变量表 (*.xlsx;*.csv)|*.csv",
            FileName = $"PLC_Tags_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };

        if (sfd.ShowDialog() != true) return;

        var sb = new StringBuilder();
        // 西门子博途标准表头格式
        sb.AppendLine("Name,Path,Data Type,Logical Address,Comment");

        foreach (var ch in Channels)
        {
            var tagName = string.IsNullOrWhiteSpace(ch.SymbolicAddress) ? $"Tag_{ch.Address.Replace(".", "_")}" : ch.SymbolicAddress;
            var comment = string.IsNullOrWhiteSpace(ch.FunctionText) ? $"{ch.ConnectedTarget} 连接通道" : ch.FunctionText;
            var address = $"%{ch.Address}"; // TIA 格式必须加 % (如 %I0.0, %Q0.0)

            sb.AppendLine($"\"{tagName}\",\"默认变量表\",\"{ch.DataType}\",\"{address}\",\"{comment}\"");
        }

        File.WriteAllText(sfd.FileName, sb.ToString(), new UTF8Encoding(true));
        MessageBox.Show($"博途变量分配表导出成功！\n文件路径: {sfd.FileName}\n可在 TIA Portal 的【PLC 变量】中直接导入。", "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // 点击应用
    private void OnApply()
    {
        // 单元格均绑定 UpdateSourceTrigger=PropertyChanged，编辑即落模型，无需 CommitEdit
        RequestClose.Invoke(new DialogParameters { { "Channels", Channels } }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────

    public string Title => "PLC 地址与 I/O 分配列表管理器";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        Channels = parameters?.GetValue<List<PlcChannelModel>>("Channels") ?? new List<PlcChannelModel>();
        DisplayChannels.Clear();
        foreach (var ch in Channels) DisplayChannels.Add(ch);
    }
}
