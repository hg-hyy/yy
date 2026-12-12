using Core.Interfaces;
using Core.Models;
using System.Collections.ObjectModel;
using System.Windows.Threading;

namespace TestStudio.ViewModels;

/// <summary>
/// 状态栏后台任务入口 + 任务面板的 ViewModel。
///
/// 数据全部来自单例 <see cref="IBackgroundTaskService"/>：状态栏角标、面板列表、取消按钮
/// 看的是同一份 Tasks，不存在"状态栏显示 2 个、面板显示 3 个"的错位。
/// 单例服务的事件是强引用（铁律 12 的反方向）→ 主窗口关闭时必须 Dispose 退订。
/// </summary>
public class BackgroundTaskIndicatorViewModel : BindableBase, IDisposable
{
    private readonly IBackgroundTaskService _service;
    private readonly DispatcherTimer _tick;

    public BackgroundTaskIndicatorViewModel(IBackgroundTaskService service)
    {
        _service = service;
        _service.TasksChanged += OnTasksChanged;

        ToggleCommand = new DelegateCommand(() => IsOpen = !IsOpen);
        CancelTaskCommand = new DelegateCommand<BackgroundTask>(OnCancelTask);
        RemoveTaskCommand = new DelegateCommand<BackgroundTask>(OnRemoveTask);
        CancelAllCommand = new DelegateCommand(OnCancelAll, () => HasRunning).ObservesProperty(() => HasRunning);
        ClearFinishedCommand = new DelegateCommand(OnClearFinished, () => HasFinished).ObservesProperty(() => HasFinished);

        // 运行中的耗时文本每秒刷新一次（DurationText 是计算属性，不会自己通知）
        _tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick += (_, _) =>
        {
            foreach (var task in _service.Tasks.Where(t => t.IsRunning))
                task.RefreshDuration();
        };
        _tick.Start();
    }

    public ObservableCollection<BackgroundTask> Tasks => _service.Tasks;

    public int RunningCount => _service.RunningCount;

    public bool HasRunning => _service.RunningCount > 0;

    public bool HasFinished => _service.Tasks.Any(t => t.IsFinished);

    public bool HasTasks => _service.Tasks.Count > 0;

    /// <summary>状态栏文字：运行中优先显示数量，否则显示任务总数，空闲时显示"后台任务"。</summary>
    public string SummaryText => RunningCount > 0
        ? $"{RunningCount} 个任务运行中"
        : HasTasks ? $"{Tasks.Count} 个后台任务" : "后台任务";

    public string ToolTip => HasTasks
        ? "点击查看后台任务，可取消运行中的任务"
        : "暂无后台任务";

    private bool _isOpen;
    public bool IsOpen
    {
        get => _isOpen;
        set => SetProperty(ref _isOpen, value);
    }

    public DelegateCommand ToggleCommand { get; }
    public DelegateCommand<BackgroundTask> CancelTaskCommand { get; }
    public DelegateCommand<BackgroundTask> RemoveTaskCommand { get; }
    public DelegateCommand CancelAllCommand { get; }
    public DelegateCommand ClearFinishedCommand { get; }

    private void OnCancelTask(BackgroundTask? task)
    {
        if (task is null) return;
        _service.Cancel(task.Id);
    }

    private void OnRemoveTask(BackgroundTask? task)
    {
        if (task is null) return;
        _service.Remove(task.Id);
    }

    private void OnCancelAll() => _service.CancelAll();

    private void OnClearFinished() => _service.ClearFinished();

    private void OnTasksChanged(object? sender, EventArgs e)
    {
        RaisePropertyChanged(nameof(RunningCount));
        RaisePropertyChanged(nameof(HasRunning));
        RaisePropertyChanged(nameof(HasFinished));
        RaisePropertyChanged(nameof(HasTasks));
        RaisePropertyChanged(nameof(SummaryText));
        RaisePropertyChanged(nameof(ToolTip));
    }

    public void Dispose()
    {
        _tick.Stop();
        _service.TasksChanged -= OnTasksChanged;
    }
}
