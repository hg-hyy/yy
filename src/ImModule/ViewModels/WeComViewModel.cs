using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Services;
using Prism.Commands;
using Prism.Mvvm;
using WeComBot.Guard;
using WeComBot.Observability;

namespace ImModule.ViewModels;

/// <summary>最近一次问答的一行（表格绑定用）。</summary>
public sealed class TurnRow
{
    public string Time { get; init; } = "";
    public string Chat { get; init; } = "";
    public string User { get; init; } = "";
    public string Chars { get; init; } = "";
    public string Seconds { get; init; } = "";
    public string Result { get; init; } = "";
}

/// <summary>
/// 企微机器人面板（2026-12-10，P4b）：只读展示"今天干了多少活"。
///
/// <para><b>为什么全是读文件</b>：机器人跑在另一个进程（AgentHost 的 wecom 模式），
/// 面板拿不到它的内存。读它落盘的 <c>turns.jsonl</c> / <c>quota.json</c> 既简单又不会
/// 因为"面板没开"而丢数据 —— 面板关着的时候机器人照样在干活。</para>
///
/// <para><b>为什么不显示"在线/离线"</b>：跨进程没有可靠的在离线信号。用"最近一条活动距今多久"
/// 更诚实 —— 它至少不会骗人。真要在线状态，得让机器人写心跳文件，那是下一步的事。</para>
/// </summary>
public class WeComViewModel : BindableBase
{
    private readonly string _dir;

    private string _botId = "(未配置)";
    private string _endpoint = "-";
    private string _allowed = "-";
    private string _todayTurns = "0";
    private string _todayAvg = "-";
    private string _todayFailures = "0";
    private string _lastActivity = "（今天还没有记录）";
    private string _groupQuota = "-";

    public WeComViewModel()
    {
        _dir = Path.Combine(DataRoot.Resolve(), "wecom");

        RefreshCommand = new DelegateCommand(Refresh);
        OpenConfigCommand = new DelegateCommand(OpenConfig);
        OpenDataFolderCommand = new DelegateCommand(OpenDataFolder);

        Refresh();
    }

    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand OpenConfigCommand { get; }
    public DelegateCommand OpenDataFolderCommand { get; }

    public ObservableCollection<TurnRow> Recent { get; } = new();

    public string BotId { get => _botId; private set => SetProperty(ref _botId, value); }
    public string Endpoint { get => _endpoint; private set => SetProperty(ref _endpoint, value); }
    public string Allowed { get => _allowed; private set => SetProperty(ref _allowed, value); }
    public string TodayTurns { get => _todayTurns; private set => SetProperty(ref _todayTurns, value); }
    public string TodayAvg { get => _todayAvg; private set => SetProperty(ref _todayAvg, value); }
    public string TodayFailures { get => _todayFailures; private set => SetProperty(ref _todayFailures, value); }
    public string LastActivity { get => _lastActivity; private set => SetProperty(ref _lastActivity, value); }
    public string GroupQuota { get => _groupQuota; private set => SetProperty(ref _groupQuota, value); }

    public string ConfigPath => Path.Combine(DataRoot.Resolve(), "wecom.json");

    private void Refresh()
    {
        LoadConfig();
        LoadStats();
        LoadQuota();
    }

    /// <summary>配置摘要：只显示 botId 前后各 4 位，Secret 一律不显示。</summary>
    private void LoadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                BotId = "(未配置)";
                Endpoint = "-";
                Allowed = "-";
                return;
            }

            var root = JsonNode.Parse(File.ReadAllText(ConfigPath));
            var botId = root?["botId"]?.GetValue<string>() ?? "";
            var users = root?["allowedUsers"]?.AsArray();

            BotId = Mask(botId);
            Endpoint = root?["endpoint"]?.GetValue<string>() ?? "wss://openws.work.weixin.qq.com";
            Allowed = users is null || users.Count == 0 ? "不限（联调期）" : $"{users.Count} 人";
        }
        catch (Exception ex)
        {
            BotId = $"(配置读不出：{ex.Message})";
        }
    }

    private void LoadStats()
    {
        try
        {
            var metrics = new WeComMetrics(Path.Combine(_dir, "turns.jsonl"));
            metrics.LoadToday();

            var today = metrics.Today();
            TodayTurns = today.Turns.ToString();
            TodayAvg = today.Turns == 0 ? "-" : $"{today.AvgSeconds:0.0}s";
            TodayFailures = today.Failures == 0 ? "0" : $"{today.Failures}（成功率 {today.SuccessRate:P0}）";

            Recent.Clear();
            foreach (var r in metrics.Recent(30))
            {
                Recent.Add(new TurnRow
                {
                    Time = r.At.LocalDateTime.ToString("HH:mm:ss"),
                    Chat = r.ChatType == "group" ? "群" : "单聊",
                    User = Short(r.UserId),
                    Chars = $"{r.InputChars} → {r.OutputChars}",
                    Seconds = $"{r.Seconds:0.0}s",
                    Result = r.Ok ? "✓" : $"✗ {Short(r.Error ?? "失败")}",
                });
            }

            var latest = metrics.Recent(1).FirstOrDefault();
            LastActivity = latest is null
                ? "（今天还没有记录）"
                : $"最近一条：{latest.At.LocalDateTime:HH:mm:ss}（{Ago(latest.At)}）";
        }
        catch (Exception ex)
        {
            LastActivity = $"（统计读不出：{ex.Message}）";
        }
    }

    private void LoadQuota()
    {
        try
        {
            var quota = new QuotaGuard(Path.Combine(_dir, "quota.json"));
            var snapshot = quota.Snapshot(DateTimeOffset.Now);

            if (snapshot.Count == 0)
            {
                GroupQuota = "今天还没用";
                return;
            }

            var groups = snapshot.Where(kv => kv.Key.StartsWith("group:", StringComparison.Ordinal)).ToList();
            var total = snapshot.Values.Sum();
            GroupQuota = groups.Count == 0
                ? $"共 {total} 次（都是单聊）"
                : $"{groups.Count} 个群 / 共 {total} 次 · 最高 {groups.Max(kv => kv.Value)} 次";
        }
        catch
        {
            GroupQuota = "-";
        }
    }

    private void OpenConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
                File.WriteAllText(ConfigPath, """
                    {
                      "botId": "",
                      "secret": "",
                      "tenant": "default"
                    }
                    """);
            }
            Process.Start(new ProcessStartInfo(ConfigPath) { UseShellExecute = true });
        }
        catch { /* 没有默认编辑器就算了 */ }
    }

    private void OpenDataFolder()
    {
        try
        {
            Directory.CreateDirectory(_dir);
            Process.Start(new ProcessStartInfo(_dir) { UseShellExecute = true });
        }
        catch { }
    }

    private static string Mask(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "(空)";
        return value.Length <= 8 ? new string('*', value.Length) : $"{value[..4]}…{value[^4..]}";
    }

    private static string Short(string value)
        => value.Length <= 12 ? value : value[..6] + "…" + value[^4..];

    private static string Ago(DateTimeOffset at)
    {
        var span = DateTimeOffset.Now - at;
        if (span.TotalSeconds < 60) return $"{span.TotalSeconds:0} 秒前";
        if (span.TotalMinutes < 60) return $"{span.TotalMinutes:0} 分钟前";
        return $"{span.TotalHours:0.0} 小时前";
    }
}
