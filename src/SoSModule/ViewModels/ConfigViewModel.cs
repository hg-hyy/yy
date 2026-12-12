using Core.Interfaces;
using Core.Models;
using Shared.Services;
using Core.Services;
using Core.Events;

namespace TestModule.ViewModels;

// 时长类定义
public record DurationOption(string Label, int Minutes);

public class ConfigViewModel : BindableBase, IDialogAware
{

    #region 通用

    public string Title => "SOS配置";

    private string _formTitle = "SOS配置";
    public string FormTitle
    {
        get => _formTitle;
        set => SetProperty(ref _formTitle, value);
    }


    private bool _isPasswordVisible = false;
    public bool IsPasswordVisible
    {
        get => _isPasswordVisible;
        set => SetProperty(ref _isPasswordVisible, value);
    }

    private string _currentNav = "SOS";
    public string CurrentNav
    {
        get => _currentNav;
        set => SetProperty(ref _currentNav, value);
    }

    private bool _isEnabled;
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    private bool _isAddVersion;
    public bool IsAddVersion
    {
        get => _isAddVersion;
        set => SetProperty(ref _isAddVersion, value);
    }

    private string _saveStatusText;
    public string SaveStatusText
    {
        get => _saveStatusText;
        set => SetProperty(ref _saveStatusText, value);
    }

    public Action<bool> CloseAction { get; set; }
    public DelegateCommand CancelCommand { get; }

    public DelegateCommand TogglePasswordCommand { get; }

    #endregion

    #region ctor

    private IStorageService _storageService;
    private readonly IEventAggregator _ea;
    private ISosCommandService _sosCommandService;
    public DelegateCommand AddToMultiDbCommand { get; }

    public ConfigViewModel(
        IEventAggregator eventAggregator,
        IStorageService localStorageService,
        ISosCommandService sosCommandService

        )
    {
        _ea = eventAggregator;

        _storageService = localStorageService;

        _sosCommandService = sosCommandService;

        CancelCommand = new DelegateCommand(OnCancel);
        AddToMultiDbCommand = new DelegateCommand(OnAddToMultiDb);
        TogglePasswordCommand = new DelegateCommand(() =>
            {
                IsPasswordVisible = !IsPasswordVisible;
            });


        //Sos
        LoadSosConfig();
        LoadConfigCommand = new DelegateCommand(LoadSosConfig);
        BrowseWorkDirCommand = new DelegateCommand(OnBrowsePath);
        TestConnectionCommand = new DelegateCommand(async () => await OnConnectionAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);
        RefreshDatabasesCommand = new DelegateCommand(async () => await OnRefreshDatabasesAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);
        SaveConfigCommand = new DelegateCommand(OnSaveSosConfig);
        BrowseSosHomeCommand = new DelegateCommand(OnBrowseSosHome);

    }

    #endregion

    #region sos
    public DelegateCommand TestConnectionCommand { get; }
    public DelegateCommand RefreshDatabasesCommand { get; }
    public DelegateCommand SaveConfigCommand { get; }
    public DelegateCommand LoadConfigCommand { get; }
    public DelegateCommand BrowseSosHomeCommand { get; }
    public DelegateCommand BrowseWorkDirCommand { get; }

    private SosConfig _config;
    public SosConfig Config
    {
        get => _config;
        set => SetProperty(ref _config, value);
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    private string _testResult = "";
    public string TestResult
    {
        get => _testResult;
        set => SetProperty(ref _testResult, value);
    }

    private void LoadSosConfig()
    {
        Config = _storageService.ConfigModel.SosConfig;
    }

    private void OnSaveSosConfig()
    {
        _storageService.ConfigModel.SosConfig = Config;

        _storageService.SaveAppConfig("SOS");

        _ea.GetEvent<SosConfigChangedEvent>().Publish();
    }

    private async Task OnConnectionAsync()
    {
        IsBusy = true;

        TestResult = "正在连接...";

        var result = await _sosCommandService.GetDatabasesAsync();

        TestResult = result.Success
            ? $"连接成功！\n{result.Output}"
            : $"连接失败：{result.Error}";

        if (result.Success)
        {
            LogService.Instance.AddLog("ConnectionView", $"SOS 服务器 {TestResult}", "notice");

            _ea.GetEvent<ConnectionStatusChangedEvent>().Publish(true);
        }

        IsBusy = false;
    }

    private void OnBrowsePath()
    {
        var dialog = new System.Windows.Forms.FolderBrowserDialog();
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            Config.SosWorkDir = dialog.SelectedPath;
    }

    // 刷新数据库
    private async Task OnRefreshDatabasesAsync()
    {
        if (string.IsNullOrWhiteSpace(Config.Server)) return;

        IsBusy = true;
        try
        {
            var result = await _sosCommandService.GetDatabasesAsync();
            if (result.Success)
            {
                // 1. 直接取协议层解析好的别名/路径列表，不再拆文本
                var incomingDatabases = result.DataAs<List<string>>() ?? new List<string>();

                bool hasNew = false;
                foreach (var db in incomingDatabases)
                {
                    string trimmedDb = db.Trim();
                    if (string.IsNullOrEmpty(trimmedDb)) continue;

                    // 2. 核心逻辑：如果 Config.Databases 中不包含当前路径，则添加
                    // 使用 StringComparison.OrdinalIgnoreCase 忽略大小写差异
                    if (!Config.Databases.Any(x => x.Equals(trimmedDb, StringComparison.OrdinalIgnoreCase)))
                    {
                        Config.Databases.Add(trimmedDb);
                        hasNew = true;
                    }
                }

                // 3. 如果当前没有选中数据库，或者当前选中的不在列表中，默认选中第一个
                if (string.IsNullOrEmpty(Config.Database) && Config.Databases.Count > 0)
                {
                    Config.Database = Config.Databases[0];
                }

                // 4. 如果有新添加的内容，保存配置到文件
                if (hasNew)
                {
                    _storageService.SaveAppConfig("sos databases");
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Refresh", $"刷新数据库失败: {ex.Message}", "error");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnBrowseSosHome()
    {
        // 使用 WPF 自己的 OpenFolderDialog (.NET 8.0+)
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择 SOS Home 目录",
            //InitialDirectory = WorkDir // 可选：设置初始路径
        };

        // ShowDialog 返回的是 bool? (Nullable Boolean)
        if (dialog.ShowDialog() == true)
        {
            Config.SosHome = dialog.FolderName;
        }
    }


    // 3. 实现添加逻辑
    private void OnAddToMultiDb()
    {
        // 1. 根据单选框状态获取当前应该添加的项（路径 或 别名）
        string targetDb = Config.UsePath ? Config.Database : Config.Alias;

        if (string.IsNullOrWhiteSpace(targetDb)) return;

        // 2. 获取当前已经存在的库列表，防止重复添加
        var existingDbs = Config.GetMultiActiveDatabases();

        if (!existingDbs.Contains(targetDb, StringComparer.OrdinalIgnoreCase))
        {
            // 3. 追加到字符串中
            if (string.IsNullOrWhiteSpace(Config.MultiActiveDatabasesStr))
            {
                Config.MultiActiveDatabasesStr = targetDb;
            }
            else
            {
                // 保证换行拼接
                Config.MultiActiveDatabasesStr = Config.MultiActiveDatabasesStr.TrimEnd() + Environment.NewLine + targetDb;
            }

            // 4. 强制刷新 UI 显示 (如果 Config 实现了 INotifyPropertyChanged，这一步其实可以省略，但为了保险起见我们可以通知外层)
            RaisePropertyChanged(nameof(Config));
        }
    }

    #endregion


    #region dialog
    public DialogCloseListener RequestClose { get; }
    public bool CanCloseDialog() => true;
    public void OnDialogOpened(IDialogParameters parameters) { }
    public void OnDialogClosed() { }
    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.OK);
    }

    #endregion
}