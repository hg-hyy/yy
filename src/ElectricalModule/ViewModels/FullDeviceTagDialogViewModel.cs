using System.Text.RegularExpressions;
using System.Windows;
using Core.Models;
using ElectricalModule.Views;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「完整设备标识符」构建对话框 VM（IEC 81346）。
/// 结构标识符（=高层代号 / +位置代号）+ 设备标识符（前缀/字母/计数器/子计数器）实时联动。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：会阻断 WebView2 通信触发看门狗杀进程）。
/// </summary>
public class FullDeviceTagDialogViewModel : BindableBase, IDialogAware
{
    private readonly IDialogService _dialogService;
    private ProjectStructureManager _manager = new();

    public FullDeviceTagDialogViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
        PickHigherLevelCommand = new DelegateCommand(OnPickHigherLevel);
        PickLocationCommand = new DelegateCommand(OnPickLocation);
    }

    // ── 输入属性：setter 触发重算（替代原 TextChanged 联动） ──────────────────
    private string _prefix = "";
    public string Prefix
    {
        get => _prefix;
        set => SetProperty(ref _prefix, value, Recompute);
    }

    private string _letter = "K";
    public string Letter
    {
        get => _letter;
        set => SetProperty(ref _letter, value, Recompute);
    }

    private string _counter = "1";
    public string Counter
    {
        get => _counter;
        set => SetProperty(ref _counter, value, Recompute);
    }

    private string _subCounter = "";
    public string SubCounter
    {
        get => _subCounter;
        set => SetProperty(ref _subCounter, value, Recompute);
    }

    private string _visibleH = "";
    public string VisibleH
    {
        get => _visibleH;
        set => SetProperty(ref _visibleH, value, Recompute);
    }

    private string _visibleL = "";
    public string VisibleL
    {
        get => _visibleL;
        set => SetProperty(ref _visibleL, value, Recompute);
    }

    // ── 完整列（只读展示，由重算同步） ──────────────────────────────────────
    private string _completeH = "";
    public string CompleteH
    {
        get => _completeH;
        private set => SetProperty(ref _completeH, value);
    }

    private string _completeL = "";
    public string CompleteL
    {
        get => _completeL;
        private set => SetProperty(ref _completeL, value);
    }

    // ── 合成结果（只读展示） ────────────────────────────────────────────────
    private string _displayTag = "";
    public string DisplayTag
    {
        get => _displayTag;
        private set => SetProperty(ref _displayTag, value);
    }

    private string _fullTag = "";
    public string FullTag
    {
        get => _fullTag;
        private set => SetProperty(ref _fullTag, value);
    }

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand PickHigherLevelCommand { get; }
    public DelegateCommand PickLocationCommand { get; }

    /// <summary>核心联动计算：根据当前输入动态更新完整代号与显示代号。</summary>
    private void Recompute()
    {
        var prefix = Prefix?.Trim() ?? "";
        var letter = Letter?.Trim() ?? "K";
        var counter = Counter?.Trim() ?? "1";
        var subCounter = SubCounter?.Trim() ?? "";

        // 1. 合成显示设备标识符: -POW201
        var dt = $"-{prefix}{letter}{counter}{subCounter}";
        DisplayTag = dt;

        // 2. 动态同步：如果“可见”列填了新值，则完整代号采用新值，否则保持原有完整代号
        var visH = VisibleH?.Trim();
        if (!string.IsNullOrEmpty(visH))
            CompleteH = visH;

        var visL = VisibleL?.Trim();
        if (!string.IsNullOrEmpty(visL))
            CompleteL = visL;

        var h = CompleteH?.Trim();
        var l = CompleteL?.Trim();

        var hPart = string.IsNullOrEmpty(h) ? "" : $"={h}";
        var lPart = string.IsNullOrEmpty(l) ? "" : $"+{l}";

        // 3. 完整设备标识符: =DC+BCB-POW201
        FullTag = $"{hPart}{lPart}{dt}";
    }

    /// <summary>智能反解当前传入的代码（原 ParseInitialData）。</summary>
    private void ParseInitialData(string displayTag, string fullTag)
    {
        // 1. 提取高层代号 = 与位置代号 +
        var matchH = Regex.Match(fullTag, @"=([^+\-&/]+)");
        var hCode = matchH.Success ? matchH.Groups[1].Value : "DC";

        var matchL = Regex.Match(fullTag, @"\+([^+\-&/]+)");
        var lCode = matchL.Success ? matchL.Groups[1].Value : "BCB";

        // 可见列默认为空（继承完整代号），完整列显示真实代码
        VisibleH = "";
        CompleteH = hCode;

        VisibleL = "";
        CompleteL = lCode;

        // 2. 拆解设备名 (如 -POW201)
        var rawTag = displayTag.TrimStart('-');
        var matchDT = Regex.Match(rawTag, @"^([a-zA-Z]+)(\d+)(.*)$");
        if (matchDT.Success)
        {
            Letter = matchDT.Groups[1].Value;
            Counter = matchDT.Groups[2].Value;
            SubCounter = matchDT.Groups[3].Value;
        }
        else
        {
            Letter = rawTag;
            Counter = "1";
        }
    }

    // ── 命令 ────────────────────────────────────────────────────────────────
    private void OnOk()
    {
        RequestClose.Invoke(new DialogParameters
        {
            { "DisplayTag", DisplayTag },
            { "FullTag", FullTag },
            { "HigherLevel", CompleteH },
            { "Location", CompleteL }
        }, ButtonResult.OK);
    }

    /// <summary>点击可见列右侧 "..."：弹出高层代号选择器（Prism 非模态嵌套）。</summary>
    private void OnPickHigherLevel()
    {
        var current = string.IsNullOrEmpty(VisibleH) ? CompleteH : VisibleH;
        var p = new DialogParameters
        {
            { "PickerType", IdentifierPickerType.HigherLevel },
            { "Manager", _manager },
            { "Current", current }
        };
        _dialogService.Show("SelectStructureIdentifierDialog", p, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("Code"))
            {
                // 选中后，回填“可见”列，并自动同步到“完整”列
                var code = r.Parameters.GetValue<string>("Code");
                VisibleH = code;
                CompleteH = code;
                Recompute();
            }
        });
    }

    /// <summary>点击可见列右侧 "..."：弹出位置代号选择器（Prism 非模态嵌套）。</summary>
    private void OnPickLocation()
    {
        var current = string.IsNullOrEmpty(VisibleL) ? CompleteL : VisibleL;
        var p = new DialogParameters
        {
            { "PickerType", IdentifierPickerType.Location },
            { "Manager", _manager },
            { "Current", current }
        };
        _dialogService.Show("SelectStructureIdentifierDialog", p, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("Code"))
            {
                var code = r.Parameters.GetValue<string>("Code");
                VisibleL = code;
                CompleteL = code;
                Recompute();
            }
        });
    }

    // ── IDialogAware ────────────────────────────────────────────────────────
    public string Title => "完整设备标识符";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        if (parameters != null)
        {
            if (parameters.ContainsKey("Manager"))
                _manager = parameters.GetValue<ProjectStructureManager>("Manager") ?? new ProjectStructureManager();
            if (parameters.ContainsKey("DisplayTag") && parameters.ContainsKey("FullTag"))
                ParseInitialData(parameters.GetValue<string>("DisplayTag"), parameters.GetValue<string>("FullTag"));
        }
        Recompute();
    }
}
