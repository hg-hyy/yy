using Core.Models;
using Shared.Services;
using Core.Services;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace TestStudio.Views;

/// <summary>点击「最近活动」后弹出的日志详情窗口（模态）。</summary>
public partial class ActivityDetailWindow : Window
{
    public ActivityDetailWindow(ActivityModel activity)
    {
        InitializeComponent();

        DataContext = new ActivityLogInfo(activity);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}

/// <summary>窗口数据：活动本身 + 按时间/对象匹配到的运行日志。</summary>
public sealed class ActivityLogInfo
{
    private const int MaxLogLines = 500;

    public ActivityLogInfo(ActivityModel activity)
    {
        TimeText = activity.Timestamp.ToString("yyyy-MM-dd HH:mm:ss");
        UserText = string.IsNullOrWhiteSpace(activity.User) ? "—" : activity.User;
        ActionText = string.IsNullOrWhiteSpace(activity.Action) ? "—" : activity.Action;
        TargetText = string.IsNullOrWhiteSpace(activity.Target) ? "—" : activity.Target;
        ScopeText = string.IsNullOrWhiteSpace(activity.ScopeText) ? "—" : activity.ScopeText;
        StatusText = ToStatusText(activity.Status);
        StatusBrush = ToBrush(activity.StatusColor);

        Header = $"{UserText} {ActionText} {TargetText}".Trim();

        var logs = CollectRelatedLogs(activity);
        LogCountText = logs.Count > 0 ? $"共 {logs.Count} 条" : "无关联日志";
        LogText = BuildLogText(activity, logs);
    }

    public string Header { get; }
    public string TimeText { get; }
    public string UserText { get; }
    public string ActionText { get; }
    public string TargetText { get; }
    public string ScopeText { get; }
    public string StatusText { get; }
    public Brush StatusBrush { get; }
    public string LogCountText { get; }
    public string LogText { get; }

    private static string ToStatusText(string status) => status switch
    {
        "Success" => "成功",
        "Error" => "失败",
        "Warning" => "警告",
        _ => "信息"
    };

    private static Brush ToBrush(string color)
    {
        try
        {
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(color ?? "#60A5FA"));
        }
        catch
        {
            return new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));
        }
    }

    /// <summary>
    /// 活动记录本身不带日志正文，这里按「活动时间前后一段窗口」从运行日志里关联：
    /// 优先取 Step/Message 里包含活动对象的条目，没有命中则回退到时间窗口内的全部日志。
    /// </summary>
    private static List<LogModel> CollectRelatedLogs(ActivityModel activity)
    {
        var all = LogService.Instance.Logs;
        if (all == null || all.Count == 0) return new List<LogModel>();

        var target = activity.Target?.Trim() ?? string.Empty;
        bool MatchesTarget(LogModel log) =>
            target.Length > 0 &&
            ((log.StepName?.Contains(target, StringComparison.OrdinalIgnoreCase) ?? false) ||
             (log.Message?.Contains(target, StringComparison.OrdinalIgnoreCase) ?? false));

        var from = activity.Timestamp.AddMinutes(-15);
        var to = activity.Timestamp.AddMinutes(3);

        var inWindow = all
            .Where(l => l.CreatedAt >= from && l.CreatedAt <= to)
            .OrderBy(l => l.CreatedAt)
            .ToList();

        if (inWindow.Count > 0)
        {
            var hit = inWindow.Where(MatchesTarget).ToList();
            return hit.Count > 0 ? hit : inWindow;
        }

        // 活动较早、内存日志已滚出时间窗口时，按对象名再找一次
        return all
            .Where(MatchesTarget)
            .OrderBy(l => l.CreatedAt)
            .ToList();
    }

    private static string BuildLogText(ActivityModel activity, List<LogModel> logs)
    {
        if (logs.Count == 0)
        {
            return $"未找到与本次活动关联的运行日志。\r\n\r\n" +
                   $"活动时间：{activity.Timestamp:yyyy-MM-dd HH:mm:ss}\r\n" +
                   $"可能原因：\r\n" +
                   $"  1. 该操作是文件/配置类操作，本身不产生运行日志；\r\n" +
                   $"  2. 日志已超过内存保留上限（5000 条）被滚动丢弃；\r\n" +
                   $"  3. 日志已按日期归档，可在日志面板中查看历史文件。";
        }

        var shown = logs.Count > MaxLogLines
            ? logs.Skip(logs.Count - MaxLogLines).ToList()
            : logs;

        var sb = new StringBuilder();
        if (logs.Count > MaxLogLines)
            sb.AppendLine($"（仅显示最近 {MaxLogLines} 条，共 {logs.Count} 条）");

        foreach (var log in shown)
        {
            sb.Append('[').Append(log.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("] ")
              .Append('[').Append(log.LogType).Append("] ")
              .Append('[').Append(log.StepName).Append("] ")
              .AppendLine(log.Message);
        }

        return sb.ToString().TrimEnd();
    }
}
