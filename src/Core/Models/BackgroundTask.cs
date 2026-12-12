namespace Core.Models;

/// <summary>后台任务状态。</summary>
public enum BackgroundTaskState
{
    /// <summary>已入队，尚未开始。</summary>
    Pending,
    /// <summary>执行中。</summary>
    Running,
    /// <summary>正常完成。</summary>
    Succeeded,
    /// <summary>异常结束（Error 有值）。</summary>
    Failed,
    /// <summary>被用户取消。</summary>
    Cancelled,
}

/// <summary>
/// 后台任务（AI 生成、批量执行等不阻塞 UI 的长任务）。
///
/// 设计约束：
/// 1) 继承 BindableBase —— 状态栏角标与任务面板都直接绑定它的属性，状态变化要能实时刷新；
/// 2) 不持有 CancellationTokenSource：取消句柄由 IBackgroundTaskService 内部字典管理，
///    避免模型层出现运行时对象、也避免把 CTS 泄漏到序列化里；
/// 3) 所有属性写入都由服务在 UI 线程上完成（服务内部 Dispatch），
///    因此这里不做线程判断。
/// </summary>
public class BackgroundTask : BindableBase
{
    public BackgroundTask(string title, string category)
    {
        Title = title;
        Category = category;
    }

    public string Id { get; } = Guid.NewGuid().ToString();

    /// <summary>任务标题，例如"生成测试用例"。</summary>
    public string Title { get; }

    /// <summary>任务分类，例如"生成" / "执行" / "同步"。</summary>
    public string Category { get; }

    private string _detail = "等待开始";
    /// <summary>当前阶段说明（最近一条进度文本）。</summary>
    public string Detail
    {
        get => _detail;
        set => SetProperty(ref _detail, value);
    }

    private BackgroundTaskState _state = BackgroundTaskState.Pending;
    public BackgroundTaskState State
    {
        get => _state;
        set
        {
            if (!SetProperty(ref _state, value)) return;

            // 状态派生的只读属性要一起通知，否则状态栏/面板上的文字与按钮不会刷新
            RaisePropertyChanged(nameof(StateText));
            RaisePropertyChanged(nameof(IsRunning));
            RaisePropertyChanged(nameof(IsFinished));
            RaisePropertyChanged(nameof(CanCancel));
            RaisePropertyChanged(nameof(StateColor));
            RaisePropertyChanged(nameof(StateIcon));
        }
    }

    private double _progress = -1;
    /// <summary>进度 0-100；-1 表示"不确定"（不显示进度条）。</summary>
    public double Progress
    {
        get => _progress;
        set
        {
            if (!SetProperty(ref _progress, value)) return;
            RaisePropertyChanged(nameof(HasProgress));
        }
    }

    public bool HasProgress => Progress >= 0;

    private string? _error;
    public string? Error
    {
        get => _error;
        set => SetProperty(ref _error, value);
    }

    public DateTime CreatedAt { get; } = DateTime.Now;

    private DateTime? _startedAt;
    public DateTime? StartedAt
    {
        get => _startedAt;
        set { if (SetProperty(ref _startedAt, value)) RaisePropertyChanged(nameof(DurationText)); }
    }

    private DateTime? _completedAt;
    public DateTime? CompletedAt
    {
        get => _completedAt;
        set { if (SetProperty(ref _completedAt, value)) RaisePropertyChanged(nameof(DurationText)); }
    }

    public bool IsRunning => State == BackgroundTaskState.Running;
    public bool IsFinished => State is BackgroundTaskState.Succeeded or BackgroundTaskState.Failed or BackgroundTaskState.Cancelled;
    public bool CanCancel => State is BackgroundTaskState.Pending or BackgroundTaskState.Running;

    public string StateText => State switch
    {
        BackgroundTaskState.Pending => "排队中",
        BackgroundTaskState.Running => "运行中",
        BackgroundTaskState.Succeeded => "已完成",
        BackgroundTaskState.Failed => "失败",
        BackgroundTaskState.Cancelled => "已取消",
        _ => string.Empty,
    };

    /// <summary>状态色（深色主题下可读）。</summary>
    public string StateColor => State switch
    {
        BackgroundTaskState.Running => "#4FC1FF",
        BackgroundTaskState.Succeeded => "#6A9955",
        BackgroundTaskState.Failed => "#F44747",
        BackgroundTaskState.Cancelled => "#CCA700",
        _ => "#9CA3AF",
    };

    /// <summary>Codicon 码点（&#xE...;）。</summary>
    public string StateIcon => State switch
    {
        BackgroundTaskState.Running => "\uEB37",   // refresh
        BackgroundTaskState.Succeeded => "\uEABA", // pass
        BackgroundTaskState.Failed => "\uEA87",    // error
        BackgroundTaskState.Cancelled => "\uEA85", // circle-slash
        _ => "\uEA82",                             // history
    };

    /// <summary>供 UI 计时器刷新耗时文本（DurationText 是计算属性，不会自己通知）。</summary>
    public void RefreshDuration() => RaisePropertyChanged(nameof(DurationText));

    /// <summary>耗时文本："12s" / "1m 05s"。</summary>
    public string DurationText
    {
        get
        {
            var end = CompletedAt ?? DateTime.Now;
            var start = StartedAt ?? CreatedAt;
            var span = end - start;
            if (span.TotalSeconds < 0) span = TimeSpan.Zero;

            return span.TotalMinutes >= 1
                ? $"{(int)span.TotalMinutes}m {span.Seconds:00}s"
                : $"{(int)span.TotalSeconds}s";
        }
    }
}
