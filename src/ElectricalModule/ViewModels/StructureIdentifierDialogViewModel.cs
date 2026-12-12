using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「结构标识符管理」对话框 VM（IEC 81346 三种结构模式切换 + 明细增删）。
/// 标杆形态：View 零逻辑（左侧导航树用 TreeViewItem.IsSelected 双向绑定到 VM 模式标志位，
/// 替代码-behind 的 Selected 事件）；★ 非模态 Prism Show（禁 ShowDialog）。
/// </summary>
public class StructureIdentifierDialogViewModel : BindableBase, IDialogAware
{
    // 定义三种结构模式
    private enum StructureViewMode
    {
        HigherLevel, // 高层代号 =
        Location,    // 位置代号 +
        DocType      // 文档类型 &
    }

    // ★ 与旧 Window 版一致：直接持有调用方传入的 manager 实例（就地修改）
    private ProjectStructureManager _manager = new();

    /// <summary>
    /// 打开时的「原代号」快照 —— 关闭时据此算出**改名清单**。
    /// ★ 2026-10-27 用户报障「修改后保存无效」：结构库只是字典，图纸各存自己的 `=代号`；
    ///   只改字典不级联引用 ⇒ 图上还是旧代号、下次汇总又把旧代号加回库。改名必须落到引用点。
    /// </summary>
    private readonly List<(string Kind, StructureIdentifierItem Item, string Code)> _snapshot = new();

    /// <summary>
    /// 宿主传入的"改名清单接收器"（同一个 List 实例）。
    /// ★ 2026-10-27：用户报「级联改名无效」——Prism 的对话框参数回传在部分版本/路径上会丢，
    ///   这里再走一条**共享实例**通道（宿主 Show 时创建，关闭后直接读），双保险。
    /// </summary>
    private List<StructureRename>? _sink;
    private StructureViewMode _currentMode = StructureViewMode.HigherLevel;

    public StructureIdentifierDialogViewModel()
    {
        AddIdentifierCommand = new DelegateCommand(OnAddIdentifier);
        DeleteIdentifierCommand = new DelegateCommand(OnDeleteIdentifier);
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    /// <summary>当前模式对应的明细集合（DataGrid.ItemsSource）。</summary>
    public IEnumerable? IdentifierItems => _currentMode switch
    {
        StructureViewMode.HigherLevel => _manager.HigherLevelFunctions,
        StructureViewMode.Location => _manager.MountingLocations,
        StructureViewMode.DocType => _manager.DocumentTypes,
        _ => null
    };

    private string _tableTitle = "📋 高层代号明细清单 (= 功能/系统)";
    public string TableTitle
    {
        get => _tableTitle;
        private set => SetProperty(ref _tableTitle, value);
    }

    private StructureIdentifierItem? _selectedIdentifier;
    public StructureIdentifierItem? SelectedIdentifier
    {
        get => _selectedIdentifier;
        set => SetProperty(ref _selectedIdentifier, value);
    }

    // ── 左侧导航树：IsSelected 双向绑定（只响应「变为 true」，天然互斥） ──────

    public bool IsHigherLevelMode
    {
        get => _currentMode == StructureViewMode.HigherLevel;
        set { if (value) SwitchMode(StructureViewMode.HigherLevel); }
    }

    public bool IsLocationMode
    {
        get => _currentMode == StructureViewMode.Location;
        set { if (value) SwitchMode(StructureViewMode.Location); }
    }

    public bool IsDocTypeMode
    {
        get => _currentMode == StructureViewMode.DocType;
        set { if (value) SwitchMode(StructureViewMode.DocType); }
    }

    private void SwitchMode(StructureViewMode mode)
    {
        if (_currentMode == mode) return;
        _currentMode = mode;
        RefreshTable();
    }

    private void RefreshTable()
    {
        TableTitle = _currentMode switch
        {
            StructureViewMode.HigherLevel => "📋 高层代号明细清单 (= 功能/系统)",
            StructureViewMode.Location => "📋 位置代号明细清单 (+ 安装地点/机柜)",
            StructureViewMode.DocType => "📋 文档类型明细清单 (& 图样技术种类/IEC 61355)",
            _ => TableTitle
        };
        RaisePropertyChanged(nameof(IdentifierItems));
        RaisePropertyChanged(nameof(IsHigherLevelMode));
        RaisePropertyChanged(nameof(IsLocationMode));
        RaisePropertyChanged(nameof(IsDocTypeMode));
        SelectedIdentifier = null;
    }

    public DelegateCommand AddIdentifierCommand { get; }
    public DelegateCommand DeleteIdentifierCommand { get; }
    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    // 新建对应模式的条目
    private void OnAddIdentifier()
    {
        switch (_currentMode)
        {
            case StructureViewMode.HigherLevel:
                _manager.HigherLevelFunctions.Add(new StructureIdentifierItem { Code = NextUniqueCode(_manager.HigherLevelFunctions, "SYS"), Description = "功能描述" });
                break;
            case StructureViewMode.Location:
                _manager.MountingLocations.Add(new StructureIdentifierItem { Code = NextUniqueCode(_manager.MountingLocations, "LOC"), Description = "安装地点" });
                break;
            case StructureViewMode.DocType:
                // 新增文档类型 (如 EFA2)
                _manager.DocumentTypes.Add(new StructureIdentifierItem { Code = NextUniqueCode(_manager.DocumentTypes, "DOC"), Description = "图纸种类" });
                break;
        }
    }

    // ★ 生成不重复的标识符代码：前缀 + 递增序号，避免多次点击产生同 Code 重名项
    //   （RefreshProjectTree 按 Code 分组，重名会导致节点被合并、无法区分）
    private static string NextUniqueCode(IEnumerable items, string prefix)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items)
        {
            if (it is StructureIdentifierItem s && !string.IsNullOrWhiteSpace(s.Code))
                existing.Add(s.Code);
        }

        for (int i = 1; ; i++)
        {
            var candidate = $"{prefix}{i}";
            if (!existing.Contains(candidate)) return candidate;
        }
    }

    // 删除条目
    private void OnDeleteIdentifier()
    {
        if (SelectedIdentifier is not StructureIdentifierItem item) return;

        switch (_currentMode)
        {
            case StructureViewMode.HigherLevel:
                _manager.HigherLevelFunctions.Remove(item);
                break;
            case StructureViewMode.Location:
                _manager.MountingLocations.Remove(item);
                break;
            case StructureViewMode.DocType:
                _manager.DocumentTypes.Remove(item);
                break;
        }
    }

    // ── IDialogAware ────────────────────────────────────────────────────────

    public string Title => "结构标识符管理";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        // ★ 核心防御：先接住 manager 实例再刷新表格（防 XAML 初始化期事件打到 null）
        var manager = parameters?.GetValue<ProjectStructureManager>("Manager");
        if (manager != null) _manager = manager;
        if (parameters != null && parameters.ContainsKey("RenameSink"))
            _sink = parameters.GetValue<List<StructureRename>>("RenameSink");

        TakeSnapshot();
        RefreshTable();
    }

    private void TakeSnapshot()
    {
        _snapshot.Clear();
        foreach (var it in _manager.HigherLevelFunctions) _snapshot.Add(("HigherLevel", it, it.Code ?? ""));
        foreach (var it in _manager.MountingLocations) _snapshot.Add(("Location", it, it.Code ?? ""));
        foreach (var it in _manager.DocumentTypes) _snapshot.Add(("DocType", it, it.Code ?? ""));
    }

    /// <summary>
    /// 关闭时产出改名/删除清单：由宿主级联到所有引用点（页级 =/+/& 、图元 data、设备库、当前画布）。
    /// NewCode 为空 = 用户删掉了该条目。
    /// </summary>
    private void OnOk()
    {
        var ops = new List<StructureRename>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (kind, item, oldCodeRaw) in _snapshot)
        {
            var oldCode = (oldCodeRaw ?? "").Trim();
            if (oldCode.Length == 0) continue;
            if (!seen.Add(kind + "\u0001" + oldCode.ToUpperInvariant())) continue;

            var stillThere = KindContains(kind, item);
            var newCode = stillThere ? (item.Code ?? "").Trim() : "";
            if (stillThere && string.Equals(oldCode, newCode, StringComparison.OrdinalIgnoreCase)) continue;

            ops.Add(new StructureRename { Kind = kind, OldCode = oldCode, NewCode = newCode });
        }

        try
        {
            if (_sink != null) { _sink.Clear(); _sink.AddRange(ops); }
        }
        catch { }
        RequestClose.Invoke(new DialogParameters { { "Renames", ops } }, ButtonResult.OK);
    }

    private bool KindContains(string kind, StructureIdentifierItem item)
    {
        var list = kind switch
        {
            "Location" => _manager.MountingLocations,
            "DocType" => _manager.DocumentTypes,
            _ => _manager.HigherLevelFunctions
        };
        return list.Contains(item);
    }
}
