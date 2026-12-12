using System.Collections.ObjectModel;
using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「功能定义」对话框 VM（IEC 81346 功能定义目录树 + 特性面板）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：会阻断 WebView2 通信触发看门狗杀进程）。
/// </summary>
public class FunctionDefinitionDialogViewModel : BindableBase, IDialogAware
{
    public FunctionDefinitionDialogViewModel()
    {
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    /// <summary>
    /// 功能定义目录树（静态目录，每次打开取全量）。
    /// ★ 必须缓存同一实例：TreeViewSelection 桥按引用比对选中项，
    ///   若每次 getter 都重建树，预设选中/回填会因引用不等而失效。
    /// </summary>
    private ObservableCollection<FunctionDefinitionNode>? _nodes;
    public ObservableCollection<FunctionDefinitionNode> Nodes => _nodes ??= FunctionDefinitionCatalog.GetFullTree();

    private FunctionDefinitionNode? _selectedNode;
    /// <summary>树选中项：选中叶子时回填右侧特性面板（原 SelectedItemChanged 处理器）。</summary>
    public FunctionDefinitionNode? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (SetProperty(ref _selectedNode, value) && value != null && value.IsLeaf)
            {
                IdentifierLetter = value.IdentifierLetter;
                Description = value.Description;
                IsMainFunction = value.IsMainFunction;
            }
        }
    }

    private string _identifierLetter = "W";
    public string IdentifierLetter
    {
        get => _identifierLetter;
        set => SetProperty(ref _identifierLetter, value);
    }

    private string _description = "母线定义(无连接点)";
    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value);
    }

    private bool _isMainFunction = true;
    public bool IsMainFunction
    {
        get => _isMainFunction;
        set => SetProperty(ref _isMainFunction, value);
    }

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    private void OnOk()
    {
        if (SelectedNode == null || !SelectedNode.IsLeaf)
        {
            MessageBox.Show("请在左侧选择具体的有效功能定义项！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 保存可能修改过的字母与描述
        SelectedNode.IdentifierLetter = IdentifierLetter?.Trim() ?? "";
        SelectedNode.Description = Description?.Trim() ?? "";
        SelectedNode.IsMainFunction = IsMainFunction;

        RequestClose.Invoke(new DialogParameters { { "Definition", SelectedNode } }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────
    public string Title => "功能定义";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    /// <summary>
    /// 开窗预置：调用方带 PresetName 进来时直接定位并选中对应叶子节点
    /// （如 "TerminalStripDef" / "CableDef" / "BusbarDef"）。
    /// ★ 右键菜单已收敛为单一「新建...」（四类定义在对话框里选），本能力保留给
    ///   快捷键 / 外部调用使用，不影响默认的"自由选择"路径。
    /// </summary>
    public void OnDialogOpened(IDialogParameters parameters)
    {
        var preset = parameters != null && parameters.ContainsKey("PresetName")
            ? parameters.GetValue<string>("PresetName")
            : null;
        if (string.IsNullOrWhiteSpace(preset)) return;

        var hit = FindLeaf(Nodes, preset!);
        if (hit != null) SelectedNode = hit;
    }

    /// <summary>在功能定义目录树中按节点名递归查找叶子节点。</summary>
    private static FunctionDefinitionNode? FindLeaf(IEnumerable<FunctionDefinitionNode> nodes, string name)
    {
        foreach (var n in nodes)
        {
            if (n.IsLeaf && string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase)) return n;
            if (n.Children.Count > 0)
            {
                var hit = FindLeaf(n.Children, name);
                if (hit != null) return hit;
            }
        }
        return null;
    }
}
