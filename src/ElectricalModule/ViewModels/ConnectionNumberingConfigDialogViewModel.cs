using System.Collections.ObjectModel;
using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「设置: 连接编号」配置中心 VM（方案增删 + 筛选器/放置两 Tab 参数）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断
/// WebView2 通信会触发看门狗杀进程，0x80000003，用户实锤）。
/// </summary>
public class ConnectionNumberingConfigDialogViewModel : BindableBase, IDialogAware
{
    public ConnectionNumberingConfigDialogViewModel()
    {
        AddSchemeCommand = new DelegateCommand(OnAddScheme);
        SaveSchemeCommand = new DelegateCommand(OnSaveScheme);
        DelSchemeCommand = new DelegateCommand(OnDelScheme);
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    public ConnectionNumberingConfigManager ConfigManager { get; private set; } = new();

    /// <summary>方案下拉数据源。</summary>
    public ObservableCollection<ConnectionNumberingScheme> Schemes => ConfigManager.Schemes;

    private ConnectionNumberingScheme? _selectedScheme;
    public ConnectionNumberingScheme? SelectedScheme
    {
        get => _selectedScheme;
        set => SetProperty(ref _selectedScheme, value);
    }

    public DelegateCommand AddSchemeCommand { get; }
    public DelegateCommand SaveSchemeCommand { get; }
    public DelegateCommand DelSchemeCommand { get; }
    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    private void OnAddScheme()
    {
        var newScheme = new ConnectionNumberingScheme
        {
            Name = $"用户配置_{ConfigManager.Schemes.Count + 1}",
            Description = "自定义线号生成规则"
        };
        ConfigManager.Schemes.Add(newScheme);
        SelectedScheme = newScheme;
    }

    private void OnSaveScheme()
    {
        if (_selectedScheme == null) return;
        MessageBox.Show($"方案 [{_selectedScheme.Name}] 配置已保存！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnDelScheme()
    {
        if (_selectedScheme == null) return;
        if (ConfigManager.Schemes.Count <= 1) return;
        ConfigManager.Schemes.Remove(_selectedScheme);
        SelectedScheme = ConfigManager.Schemes.FirstOrDefault();
    }

    private void OnOk()
    {
        RequestClose.Invoke(new DialogParameters { { "SelectedScheme", SelectedScheme } }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────

    public string Title => "设置: 连接编号";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        var manager = parameters?.GetValue<ConnectionNumberingConfigManager>("Manager");
        if (manager != null) ConfigManager = manager;

        var currentSchemeName = parameters?.GetValue<string>("CurrentSchemeName") ?? "默认";

        SelectedScheme = ConfigManager.Schemes.FirstOrDefault(s => s.Name == currentSchemeName)
                         ?? ConfigManager.Schemes.FirstOrDefault();
    }
}
