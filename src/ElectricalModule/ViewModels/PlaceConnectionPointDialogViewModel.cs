using System.Collections.ObjectModel;
using System.Windows;
using Core.Models;
using ElectricalModule.Infrastructure;
using ElectricalModule.Views;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「放置连接定义点」对话框 VM（连接编号方案下拉 + 「...」嵌套配置中心）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：会阻断 WebView2 通信触发看门狗杀进程）。
/// </summary>
public class PlaceConnectionPointDialogViewModel : BindableBase, IDialogAware
{
    private readonly ConnectionNumberingConfigManager _configManager;
    private readonly IDialogService _dialogService;

    public PlaceConnectionPointDialogViewModel(ConnectionNumberingConfigManager configManager, IDialogService dialogService)
    {
        _configManager = configManager;
        _dialogService = dialogService;
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
        OpenConfigCommand = new DelegateCommand(OnOpenConfig);
    }

    public ObservableCollection<ConnectionNumberingScheme> Schemes => _configManager.Schemes;

    private ConnectionNumberingScheme _currentScheme = new();
    public ConnectionNumberingScheme CurrentScheme
    {
        get => _currentScheme;
        set => SetProperty(ref _currentScheme, value);
    }

    private bool _applyToEntireProject = true;
    public bool ApplyToEntireProject
    {
        get => _applyToEntireProject;
        set => SetProperty(ref _applyToEntireProject, value);
    }

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand OpenConfigCommand { get; }

    private void OnOk()
    {
        RequestClose.Invoke(new DialogParameters
        {
            { "Scheme", CurrentScheme },
            { "ApplyToEntireProject", ApplyToEntireProject }
        }, ButtonResult.OK);
    }

    /// <summary>点击「...」：打开连接编号方案配置中心（非模态嵌套，禁模态 ShowDialog）。</summary>
    private void OnOpenConfig()
    {
        var p = new DialogParameters
        {
            { "Manager", _configManager },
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

    // ── IDialogAware ────────────────────────────────────────────────────────
    public string Title => "放置连接定义点";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        var defaultName = "默认";
        if (parameters != null && parameters.ContainsKey("DefaultSchemeName"))
            defaultName = parameters.GetValue<string>("DefaultSchemeName") ?? "默认";

        CurrentScheme = Schemes.FirstOrDefault(s => s.Name == defaultName) ?? Schemes.FirstOrDefault() ?? new ConnectionNumberingScheme();
    }
}
