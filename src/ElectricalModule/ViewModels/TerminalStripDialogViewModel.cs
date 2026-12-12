using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「端子排与跳线集中编辑器」对话框 VM。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断
/// WebView2 通信会触发看门狗杀进程，0x80000003，用户实锤）。
/// 多选行经 Infrastructure.DataGridSelection 桥接（DataGrid.SelectedItems 只读集合）。
/// </summary>
public class TerminalStripDialogViewModel : BindableBase, IDialogAware
{
    public TerminalStripDialogViewModel()
    {
        SelectedTerminals = new ObservableCollection<TerminalRowModel>();

        AutoSaddleJumperCommand = new DelegateCommand(OnAutoSaddleJumper);
        MakeMultiLevelCommand = new DelegateCommand(OnMakeMultiLevel);
        RenumberCommand = new DelegateCommand(OnRenumber);
        ApplyCommand = new DelegateCommand(OnApply);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    /// <summary>全量端子（调用方传入的同一实例，就地修改）。</summary>
    public List<TerminalRowModel> AllTerminals { get; private set; } = new();

    /// <summary>当前端子排过滤后的展示集合。</summary>
    public ObservableCollection<TerminalRowModel> DisplayTerminals { get; } = new();

    /// <summary>DataGrid 多选行（桥接 SelectedItems）。</summary>
    public ObservableCollection<TerminalRowModel> SelectedTerminals { get; }

    private readonly List<string> _allStripFilters = new() { "全部端子排" };
    public ObservableCollection<string> StripFilters { get; } = new();

    private string _selectedStrip = "全部端子排";
    public string SelectedStrip
    {
        get => _selectedStrip;
        set
        {
            if (!SetProperty(ref _selectedStrip, value)) return;
            ApplyStripFilter();
        }
    }

    private void ApplyStripFilter()
    {
        DisplayTerminals.Clear();
        var matched = _selectedStrip == "全部端子排"
            ? AllTerminals
            : AllTerminals.Where(t => t.Strip == _selectedStrip);

        foreach (var item in matched) DisplayTerminals.Add(item);
    }

    public DelegateCommand AutoSaddleJumperCommand { get; }
    public DelegateCommand MakeMultiLevelCommand { get; }
    public DelegateCommand RenumberCommand { get; }
    public DelegateCommand ApplyCommand { get; }
    public DelegateCommand CancelCommand { get; }

    // ★ 智能生成鞍形跳线 (按排内连续相同电位自动分组)
    private void OnAutoSaddleJumper()
    {
        var stripGroups = AllTerminals.GroupBy(t => t.Strip);
        int jumperCounter = 1;

        foreach (var sGrp in stripGroups)
        {
            // 按电位聚合
            var potGroups = sGrp
                .Where(t => !string.IsNullOrWhiteSpace(t.Potential))
                .GroupBy(t => t.Potential.Trim().ToUpperInvariant());

            foreach (var pGrp in potGroups)
            {
                if (pGrp.Count() > 1)
                {
                    var sName = $"S{jumperCounter++}";
                    foreach (var item in pGrp) item.SaddleJumper = sName;
                }
            }
        }
    }

    // ★ 一键构建多层端子 (如同时选中三行，自动设为同一个主端子的 L1, L2, PE)
    private void OnMakeMultiLevel()
    {
        var selected = SelectedTerminals.ToList();
        if (selected.Count < 2)
        {
            MessageBox.Show("请在表格中按住 Ctrl 多选至少 2 个端子来建立多层端子关联！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 第一个设为主端子 (Level 1)，其余设为辅助端子 (Level 2, 3...)
        for (int i = 0; i < selected.Count; i++)
        {
            selected[i].Number = selected[0].Number; // 继承相同的端子号
            selected[i].Level = i + 1;
            selected[i].IsMainTerminal = (i == 0); // 只有第一个计入 BOM
            selected[i].Category = (i == selected.Count - 1) ? "多层接地端子" : "多层贯通端子";
        }
    }

    // 重新从 1 到 N 连续标号
    private void OnRenumber()
    {
        int idx = 1;
        foreach (var t in DisplayTerminals)
        {
            t.Number = (idx++).ToString();
        }
    }

    // 点击应用
    private void OnApply()
    {
        // 单元格均绑定 UpdateSourceTrigger=PropertyChanged，编辑即落模型，无需 CommitEdit
        RequestClose.Invoke(new DialogParameters { { "Terminals", AllTerminals } }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────

    public string Title => "端子排与跳线集中编辑器";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        AllTerminals = parameters?.GetValue<List<TerminalRowModel>>("Terminals") ?? new List<TerminalRowModel>();

        // 初始化端子排下拉过滤器
        var strips = AllTerminals.Select(t => t.Strip).Distinct().ToList();
        _allStripFilters.Clear();
        _allStripFilters.Add("全部端子排");
        _allStripFilters.AddRange(strips);
        StripFilters.Clear();
        foreach (var s in _allStripFilters) StripFilters.Add(s);

        SelectedStrip = "全部端子排"; // setter 内部完成 DisplayTerminals 填充
    }
}
