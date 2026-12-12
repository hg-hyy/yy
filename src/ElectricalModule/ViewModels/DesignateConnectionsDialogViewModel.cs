using System.Collections.ObjectModel;
using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「对连接进行说明」对话框 VM（连接编号方案选择 + 起始值/增量表 + 嵌套配置中心）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断
/// WebView2 通信会触发看门狗杀进程，0x80000003，用户实锤）。
/// </summary>
public class DesignateConnectionsDialogViewModel : BindableBase, IDialogAware
{
    private readonly IDialogService _dialogService;

    public DesignateConnectionsDialogViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;
        OpenConfigCommand = new DelegateCommand(OnOpenConfig);
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    public ConnectionNumberingConfigManager ConfigManager { get; private set; } = new();

    private ConnectionNumberingScheme? _currentScheme;
    public ConnectionNumberingScheme? CurrentScheme
    {
        get => _currentScheme;
        set
        {
            if (!SetProperty(ref _currentScheme, value)) return;
            // 切换方案 → 起始值/增量表格换绑（原 CboSchemes 联动）
            RaisePropertyChanged(nameof(CurrentRules));
        }
    }

    /// <summary>当前方案的规则行集合（GridRules.ItemsSource）。</summary>
    public ObservableCollection<ConnectionGroupRuleRow>? CurrentRules => _currentScheme?.Rules;

    public DelegateCommand OpenConfigCommand { get; }
    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    /// <summary>点击「...」：呼出连接编号方案配置中心（非模态嵌套，禁模态 ShowDialog）。</summary>
    private void OnOpenConfig()
    {
        var p = new DialogParameters
        {
            { "Manager", ConfigManager },
            { "CurrentSchemeName", CurrentScheme?.Name ?? "默认" }
        };
        _dialogService.Show("ConnectionNumberingConfigDialog", p, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.GetValue<ConnectionNumberingScheme?>("SelectedScheme") is { } picked)
            {
                CurrentScheme = picked;
            }
        });
    }

    private void OnOk()
    {
        RequestClose.Invoke(new DialogParameters { { "Scheme", CurrentScheme } }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────

    public string Title => "对连接进行说明";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        var manager = parameters?.GetValue<ConnectionNumberingConfigManager>("Manager");
        if (manager != null) ConfigManager = manager;

        CurrentScheme = ConfigManager.Schemes.FirstOrDefault(s => s.Name == "默认") ?? ConfigManager.Schemes.FirstOrDefault();
    }
}
