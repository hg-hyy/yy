using Core.Enums;
using Core.Events;
using Core.Models;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Data;
using LogModule.Views;

namespace LogModule.ViewModels;

public class LogPanelViewModel : BindableBase
{
    private readonly IEventAggregator _ea;

    // 输出面板：带过滤的全量日志视图
    public ICollectionView OutputView { get; }

    // 错误列表面板：仅 Error + Warning
    public ObservableCollection<LogModel> Issues => LogService.Instance.Issues;

    // 统计（直接从 LogService 读）
    public LogService LogService => LogService.Instance;


    // 绑定到 ComboBox 的来源列表
    public IEnumerable<LogSource> LogSources => Enum.GetValues(typeof(LogSource)).Cast<LogSource>();

    // 过滤开关


    // 搜索文本
    private string _searchText;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
                OutputView.Refresh();
        }
    }

    // 选中的来源过滤
    private LogSource _selectedSource = LogSource.All;
    public LogSource SelectedSource
    {
        get => _selectedSource;
        set
        {
            if (SetProperty(ref _selectedSource, value))
                OutputView.Refresh();
        }
    }


    private bool _showErrors = true;
    public bool ShowErrors
    {
        get => _showErrors;
        set { SetProperty(ref _showErrors, value); OutputView.Refresh(); }
    }

    private bool _showWarnings = true;
    public bool ShowWarnings
    {
        get => _showWarnings;
        set { SetProperty(ref _showWarnings, value); OutputView.Refresh(); }
    }

    private bool _showInfo = true;
    public bool ShowInfo
    {
        get => _showInfo;
        set { SetProperty(ref _showInfo, value); OutputView.Refresh(); }
    }

    // Tab 选中
    private int _selectedTabIndex = 1;
    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (SetProperty(ref _selectedTabIndex, value))
            {
                // 当切换到第 3 个 Tab (索引为 2) 时
                if (value == 2)
                {
                    OnTerminalTabSelected();
                }
            }
        }
    }

    // 多选集合（由 code-behind 同步）
    private IReadOnlyList<LogModel> _selectedLogs = Array.Empty<LogModel>();
    public IReadOnlyList<LogModel> SelectedLogs
    {
        get => _selectedLogs;
        private set => SetProperty(ref _selectedLogs, value);
    }

    /// <summary>视图选中项变化时调用；按日志时间线排序，保证多选复制顺序与界面一致。</summary>
    public void SetSelectedLogs(IEnumerable<LogModel> selected)
    {
        var logs = selected?.Where(l => l != null).Distinct().ToList() ?? new List<LogModel>();

        if (logs.Count > 1)
        {
            var order = new Dictionary<LogModel, int>();
            var source = LogService.Instance.Logs;
            for (int i = 0; i < source.Count; i++) order[source[i]] = i;

            logs.Sort((a, b) =>
                (order.TryGetValue(a, out var ia) ? ia : int.MaxValue)
                .CompareTo(order.TryGetValue(b, out var ib) ? ib : int.MaxValue));
        }

        SelectedLogs = logs;
        CopyLogCommand.RaiseCanExecuteChanged();
        AskAiCommand.RaiseCanExecuteChanged();

        // ★ 2026-11-19：选中项同步给 Agent 侧（SelectedLogContextProvider），
        //   让"选中一条日志再问"真的带上这条日志，而不是只把文本粘进输入框。
        try { _ea?.GetEvent<Core.Events.LogSelectionChangedEvent>().Publish(logs); } catch { }
    }

    private bool CanOperateSelectedLogs() => SelectedLogs.Count > 0 || SelectedLog != null;

    private List<LogModel> GetTargetLogs()
    {
        if (SelectedLogs.Count > 0) return SelectedLogs.ToList();
        return SelectedLog != null ? new List<LogModel> { SelectedLog } : new List<LogModel>();
    }

    // 选中日志
    private LogModel _selectedLog;
    public LogModel SelectedLog
    {
        get => _selectedLog;
        set
        {
            SetProperty(ref _selectedLog, value);
            CopyLogCommand.RaiseCanExecuteChanged();
            AskAiCommand.RaiseCanExecuteChanged();
        }
    }

    private bool _autoScroll = true;
    public bool AutoScroll
    {
        get => _autoScroll;
        set => SetProperty(ref _autoScroll, value);
    }

    private LogPanelMode _logMode = LogPanelMode.Full;
    public LogPanelMode LogMode
    {
        get => _logMode;
        set => SetProperty(ref _logMode, value);
    }

    public DelegateCommand<string> SetLogModeCommand { get; }
    public DelegateCommand CycleLogModeCommand { get; }

    // 命令
    public DelegateCommand CopyLogCommand { get; }
    public DelegateCommand ClearLogCommand { get; }
    public DelegateCommand CloseLogCommand { get; }
    public DelegateCommand AskAiCommand { get; }

    private readonly IRegionManager _regionManager;

    #region ctor
    public LogPanelViewModel(IEventAggregator eventAggregator, IRegionManager regionManager)
    {
        _ea = eventAggregator;

        _regionManager = regionManager;

        _regionManager.RegisterViewWithRegion("TerminalRegion", typeof(TerminalView));
        // ★ 2026-11-29：独立 Agent 控制台页签
        _regionManager.RegisterViewWithRegion("AgentConsoleRegion", typeof(AgentConsoleView));

        // 构建带过滤的 CollectionView
        OutputView = CollectionViewSource.GetDefaultView(LogService.Instance.Logs);

        OutputView.Filter = FilterLog;


        SetLogModeCommand = new DelegateCommand<string>((mode) =>
        {
            if (string.IsNullOrEmpty(mode)) return;

            try
            {
                // 1. 使用 TryParse 避免解析失败导致的崩溃
                if (Enum.TryParse<LogPanelMode>(mode, out var result))
                {
                    LogMode = result;
                    _ea.GetEvent<LogModeChangedEvent>().Publish(LogMode);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"LogMode切换异常: {ex.Message}");
            }
        });

        CycleLogModeCommand = new DelegateCommand(() =>
        {
            // 2. 循环逻辑：无需传参，点击一次切换到下一个
            int nextMode = ((int)LogMode + 1) % Enum.GetValues(typeof(LogPanelMode)).Length;
            LogMode = (LogPanelMode)nextMode;
            _ea.GetEvent<LogModeChangedEvent>().Publish(LogMode);
        });


        //CopyLogCommand = new DelegateCommand(
        //    () => { if (SelectedLog != null) System.Windows.Clipboard.SetText(SelectedLog.Message); _ea.GetEvent<CopyLogItem_ClickedEvent>().Publish(SelectedLog.Message); },
        //    () => SelectedLog != null)
        //    .ObservesProperty(() => SelectedLog);


        CopyLogCommand = new DelegateCommand(
        () =>
        {
            var items = GetTargetLogs();
            if (items.Count == 0) return;

            var text = string.Join(Environment.NewLine, items.Select(l => l.Message));
            try
            {
                System.Windows.Clipboard.SetText(text);
            }
            catch (Exception ex)
            {
                // 剪贴板被其他进程占用时不要冒泡成未处理异常
                LogService.Instance.AddLog("LogPanel", $"复制日志失败: {ex.Message}", "error");
                return;
            }

            _ea.GetEvent<CopyLogItem_ClickedEvent>().Publish(text);
        },
        CanOperateSelectedLogs)
        .ObservesProperty(() => SelectedLog);


        ClearLogCommand = new DelegateCommand(() => LogService.Instance.Clear());

        CloseLogCommand = new DelegateCommand(
            () => _ea.GetEvent<ToggleLogPanelEvent>().Publish());

        //AskAiCommand = new DelegateCommand(
        //    () =>
        //    {
        //        if (SelectedLog == null) return;
        //        _ea.GetEvent<OpenAiChatPanelEvent>().Publish();
        //        _ea.GetEvent<AskAiEvent>().Publish(AskAiPayload.FromLog(SelectedLog));
        //    },
        //    () => SelectedLog != null)
        //    .ObservesProperty(() => SelectedLog);

        AskAiCommand = new DelegateCommand(
        () =>
        {
            var logs = GetTargetLogs();
            if (logs.Count == 0) return;
            _ea.GetEvent<OpenAiChatPanelEvent>().Publish();
            // 多条时合并 message
            var payload = logs.Count == 1
                ? AskAiPayload.FromLog(logs[0])
                : AskAiPayload.FromLog(new LogModel { Message = string.Join("\n", logs.Select(l => l.Message)) });
            _ea.GetEvent<AskAiEvent>().Publish(payload);
        },
        CanOperateSelectedLogs)
        .ObservesProperty(() => SelectedLog);   

        // 订阅从状态栏跳转过来的 Tab 切换
        _ea.GetEvent<SwitchLogTabEvent>().Subscribe(
            tabIndex => SelectedTabIndex = tabIndex,
            ThreadOption.UIThread);

    }

    #endregion

    private bool FilterLog111(object obj)
    {
        if (obj is not LogModel log) return false;

        return log.LogType switch
        {
            LogType.Error => ShowErrors,
            LogType.Warning => ShowWarnings,
            _ => ShowInfo  // Info / Success / Step 都归 Info 过滤
        };
    }


    private bool FilterLog(object obj)
    {
        if (obj is not LogModel log) return false;

        // 1. 级别过滤 (Error/Warning/Info)
        bool matchesType = log.LogType switch
        {
            LogType.Error => ShowErrors,
            LogType.Warning => ShowWarnings,
            _ => ShowInfo
        };
        if (!matchesType) return false;

        // 2. 来源过滤 (Build/Test/Debug/etc)
        if (SelectedSource != LogSource.All && log.Source != SelectedSource)
            return false;

        // 3. 搜索文本过滤
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            return log.Message.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                   (log.StepName?.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ?? false);
        }

        return true;
    }

    private void OnTerminalTabSelected()
    {
        _regionManager.RequestNavigate("TerminalRegion", "TerminalView", r =>
        {
            if (r.Exception != null)
            {
                System.Windows.MessageBox.Show(r.Exception.ToString());
            }
            else
            {
                //MessageBox.Show("导航成功");
            }
        });
    }

}

// 设计时 ViewModel（提供假数据）
public class DesignTimeViewModel
{
    public ObservableCollection<LogModel> OutputView { get; set; } = new ObservableCollection<LogModel>();


    // 🚩 🚀 🛩 🛸 🎨 🏆 🎖 🎮 🔊 ⚙ 📽 📺 📌 ⏰ 🤖
    public DesignTimeViewModel()
    {
        var logTypes = new List<string> { "debug", "error", "warning", "success", "step", "ai", "notice", "alert", "info", "fatal", "notrun", "running", "blocked", "finish", "pass", "fail" };

        foreach (var item in logTypes)
        {
            string logIcon = item switch
            {
                "info" => " 🚩 ",
                "warning" => " ⚠ ",
                "success" => " ✅ ",
                "error" => " ❎ ",
                "debug" => " 🎮 ",
                "step" => " 🎦 ",
                "ai" => " 🤖 ",
                "notice" => " 🔔 ",
                "alert" => " ⏰ ",
                "fatal" => " 🔊 ",
                "notrun" => " 🎖 ",
                "running" => " 🚀 ",
                "blocked" => " 📌 ",
                "finish" => " 🛸 ",
                "pass" => " 🎨 ",
                "fail" => " 🏆 ",
                _ => " 📌 "
            };

            var logType = item switch
            {
                "debug" => LogType.Debug,
                "error" => LogType.Error,
                "warning" => LogType.Warning,
                "success" => LogType.Success,
                "step" => LogType.Step,
                "ai" => LogType.Ai,
                "notice" => LogType.Notice,
                "alert" => LogType.Alert,
                "notrun" => LogType.NotRun,
                "running" => LogType.Running,
                "blocked" => LogType.Blocked,
                "human" => LogType.Human,
                "count" => LogType.Count,
                "save" => LogType.Save,
                _ => LogType.Info
            };

            var entry = new LogModel
            {
                StepName = item,
                Message = logIcon + "一直银色的狐狸跳过了黑色的狗\n" + item,
                LogType = logType,
                LogColor = item.ToLower() switch
                {
                    "debug" => "#68b88e",
                    "error" => "#F44747",
                    "warning" => "#CCA700",
                    "success" => "#41b349",
                    "step" => "#569CD6",
                    "ai" => "#e06c75",
                    "notice" => "#eb13bc",
                    "alert" => "#fbd26a",
                    "notrun" => "#f1939c",
                    "running" => "#f1939c",
                    "blocked" => "#ef82a0",
                    "human" => "#ec7696",
                    "count" => "#ce5777",
                    "save" => "#ea517f",
                    _ => "#229453"
                }
            };

            OutputView.Add(entry);
        }
    }
}