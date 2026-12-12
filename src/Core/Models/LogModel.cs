using System.ComponentModel;

namespace Core.Models;

public enum LogSource
{
    [Description("全部来源")] All,
    [Description("生成")] Build,
    [Description("测试")] Test,
    [Description("调试")] Debug,
    [Description("配置")] Config,
    [Description("系统")] System
}

public enum LogType
{
    Debug,
    Warning,
    Error,
    Success,
    Step,
    Notice,
    Alert,
    Ai,
    Human,
    Blocked,
    NotRun,
    Running,
    Count,
    Save,
    Fail,
    Info,
    Cmd
}

public class LogModel : BindableBase
{
    // 静态属性直接用自动属性，不用SetProperty
    public DateTime CreatedAt { get; init; } = DateTime.Now;
    public string Timestamp { get; init; } = DateTime.Now.ToString("HH:mm:ss.fff");
    public string StepName { get; init; } = string.Empty;
    public string LogColor { get; init; } = "#D4D4D4";
    public LogType LogType { get; init; } = LogType.Info;

    private LogSource _source = LogSource.Debug;
    public LogSource Source
    {
        get => _source;
        set => SetProperty(ref _source, value);
    }
    public string MethodName { get; init; } = string.Empty;
    public int LineNumber { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string CallInfo => $"{MethodName}:{LineNumber}";

    // Message 可能需要通知（多行判断）
    private string _message = string.Empty;
    public string Message
    {
        get => _message;
        set
        {
            if (_message == value) return;
            _message = value;
            // 缓存计算结果，避免重复计算
            _isMultiLine = null;
            _shouldExpand = null;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsMultiLine));
            RaisePropertyChanged(nameof(ShouldExpand));
        }
    }

    // 缓存计算结果
    private bool? _isMultiLine;
    private bool? _shouldExpand;

    public bool IsMultiLine => _isMultiLine ??=
        _message?.Contains('\n') == true || _message?.Contains('\r') == true;

    public bool ShouldExpand => _shouldExpand ??=
        IsMultiLine || (_message?.Length > 120);

    // 进度条属性（需要动态更新）
    private double _progressValue;
    public double ProgressValue
    {
        get => _progressValue;
        set => SetProperty(ref _progressValue, value);
    }

    private bool _showProgress;
    public bool ShowProgress
    {
        get => _showProgress;
        set => SetProperty(ref _showProgress, value);
    }

    public string TypeIcon => LogType switch
    {
        LogType.Error => "\uEA87",
        LogType.Warning => "\uEA6C",
        _ => "\uEA71"
    };

    public string TypeIconColor => LogType switch
    {
        LogType.Error => "#F44747",
        LogType.Warning => "#CCA700",
        _ => "#569CD6"
    };

    public bool IsIssue => LogType == LogType.Error || LogType == LogType.Warning;

    public string ToClipboardString() =>
        $"[{Timestamp}] [{LogType}] [{StepName}] {Message}";
}