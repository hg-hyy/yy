
using Core.Events;
using Core.Interfaces;
using Core.Models;
using System.Collections.ObjectModel;

namespace TestStudio.ViewModels;

public class CommandViewModel : BindableBase
{
    private readonly IEventAggregator _ea;
    private readonly IPromptService _promptService;

    private List<CommandModel> _allCommands;

    // --- 绑定属性 ---
    private string _searchText;
    public string SearchText
    {
        get => _searchText;
        set { if (SetProperty(ref _searchText, value)) FilterCommands(); }
    }

    private ObservableCollection<CommandModel> _filteredCommands = new();
    public ObservableCollection<CommandModel> FilteredCommands => _filteredCommands;

    private CommandModel _selectedCommand;
    public CommandModel SelectedCommand
    {
        get => _selectedCommand;
        set => SetProperty(ref _selectedCommand, value);
    }

    // --- 命令 ---
    public DelegateCommand ExecuteSelectedCommand { get; }
    public DelegateCommand CloseCommand { get; }

    public CommandViewModel(IEventAggregator ea, IPromptService promptService)
    {
        _ea = ea;
        _promptService = promptService;

        // 1. 初始化系统内置命令库
        InitCommandLibrary();

        // 2. 初始显示所有命令
        FilterCommands();

        ExecuteSelectedCommand = new DelegateCommand(OnExecute);

        CloseCommand = new DelegateCommand(() =>
        {
            // 发布事件，通知外界（MainWindowViewModel）隐藏面板
            _ea.GetEvent<ClosePaletteEvent>().Publish();
            // 清空搜索框，方便下次打开
            SearchText = string.Empty;
        });
    }
    private void InitCommandLibrary()
    {
        _allCommands = new List<CommandModel>();

        // 1. 定义提示词配置：Key (类型), Label (名称), Icon (图标编码)
        var promptConfigs = new[]
        {
        new { Key = "role",       Label = "角色定义 (Role)",       Icon = "\ueb99" },
        new { Key = "execution",  Label = "执行任务 (Execution)",  Icon = "\uec2c" },
        new { Key = "generation", Label = "内容生成 (Generation)", Icon = "\ueb5b" },
        new { Key = "enhance",    Label = "提示词增强 (Enhance)",  Icon = "\ueb5c" },
        new { Key = "postrule",   Label = "后置规则 (PostRule)",   Icon = "\uea8a" },
        new { Key = "systemarch", Label = "系统架构 (SystemArch)", Icon = "\uebba" }
    };

        foreach (var pt in promptConfigs)
        {
            _allCommands.Add(new CommandModel(
                $"Agent: 重置提示词 - {pt.Label}",
                () => _promptService.ResetToDefault(pt.Key),
                pt.Icon, // <--- 这里使用了不同的图标
                "",
                "Agent"));
        }

        // 全部重置
        _allCommands.Add(new CommandModel(
            "Agent: 重置所有提示词 (Reset All)",
            () =>
            {
                foreach (var pt in promptConfigs) _promptService.ResetToDefault(pt.Key);
            },
            "\ueb37", "Ctrl+Shift+Alt+R", "Agent"));


        // --- 2. 其他系统内置命令 ---
        _allCommands.AddRange(new List<CommandModel>
    {
        new CommandModel("设置: 打开设置面板 (Settings)",
            () => _ea.GetEvent<SettingEvent>().Publish(),
            "\ueb51", "Ctrl+Shift+S", "Settings"),

        new CommandModel("用户: 打开用户配置 (UserProfile)",
            () => _ea.GetEvent<UserProfileEvent>().Publish(),
            "\uea79", "Ctrl+Shift+U", "User"),

        // ... 视图切换和系统命令保持不变
        new CommandModel("视图: 切换聊天面板 (Show ChatPanel)",
            () => _ea.GetEvent<ToggleAiChatPanelEvent>().Publish(),
            "\ueb9f", "Ctrl+Shift+C", "View"),

        new CommandModel("系统: 退出程序 (Exit Application)",
            () => System.Windows.Application.Current.Shutdown(),
            "\uea6e", "Alt+F4", "System")
    });
    }



    private void FilterCommands()
    {
        var search = SearchText?.ToLower() ?? "";
        var filtered = _allCommands
            .Where(c => string.IsNullOrEmpty(search) || c.Label.ToLower().Contains(search))
            .ToList();

        FilteredCommands.Clear();
        foreach (var item in filtered) FilteredCommands.Add(item);

        // ✅ 关键修复：搜索后默认选中第一项，这样按回车才有目标
        if (FilteredCommands.Count > 0)
        {
            SelectedCommand = FilteredCommands[0];
        }
        else
        {
            SelectedCommand = null;
        }
    }


    private void OnExecute()
    {
        if (SelectedCommand != null)
        {
            SelectedCommand.ExecuteAction?.Invoke();
            CloseCommand.Execute(); // 执行后自动关闭面板
        }
    }
}

