using Core.Interfaces;
using Core.Models;
using Prism.Commands;
using Prism.Mvvm;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;

namespace TestStudio.ViewModels;

/// <summary>
/// 任务中心（2026-12-07，G5）。
///
/// <para><b>它补的是什么</b>：桌面此前只有状态栏角标弹出的浮层（<c>BackgroundTaskButton</c>），
/// 而且只显示 <see cref="IBackgroundTaskService"/> 里的**界面任务**。产品里其实有**两套**任务：</para>
///
/// <list type="table">
///   <item>
///     <term>界面任务（<see cref="IBackgroundTaskService"/>）</term>
///     <description>任务体在 UI 上下文里 async 跑，管"可见性"：能看、能取消。
///     随窗口/会话结束就没了。</description>
///   </item>
///   <item>
///     <term>持久作业（<c>BackgroundJobService</c>）</term>
///     <description>执行体也搬走（<c>Task.Run</c>），管"存活"：本轮结束它还在跑，
///     结果落 <c>&lt;logs&gt;/bgjobs/&lt;会话&gt;/index.json</c> 与结果文件。</description>
///   </item>
/// </list>
///
/// <para>后者在**桌面上完全不可见** —— 用户只能在 Web 端 <c>/v1/runs</c> 或手动翻文件
/// 才知道"派出去的搜索跑完了、结果在哪个路径"。本页把两者摆在一张表里。</para>
///
/// <para><b>为什么不直接引用 <c>BackgroundJob</c> 类型</b>：它在 <c>Agent</c> 项目里，
/// 而本页只需要读一份 JSON。用本地 DTO 解析有两个好处：① 不引入编译期依赖
/// （Agent 的模型改字段不会让主工程编译失败）；② 老版本留下的 <c>index.json</c>
/// 缺字段时按默认值降级，不会因为一个反序列化异常整页空白。</para>
/// </summary>
public class TasksViewModel : BindableBase, IDisposable
{
    /// <summary>一次最多展示多少条历史作业（防止目录里攒了上千条时卡住 UI）。</summary>
    private const int MaxJobs = 200;

    private static readonly JsonSerializerOptions JobJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly IBackgroundTaskService _tasks;
    private readonly DispatcherTimer _tick;

    public TasksViewModel(IBackgroundTaskService tasks)
    {
        _tasks = tasks;

        RefreshCommand = new DelegateCommand(Refresh);
        CancelCommand = new DelegateCommand<TaskRow>(OnCancel);
        OpenResultCommand = new DelegateCommand<TaskRow>(OnOpenResult);
        ClearFinishedCommand = new DelegateCommand(OnClearFinished);
        RevealJobsFolderCommand = new DelegateCommand(OnRevealJobsFolder);

        // 界面任务的耗时/状态一直在变，2 秒重建一次列表足够（几十行，代价可忽略）。
        // ★ 不用 1 秒：那是状态栏角标的刷新节奏，这里不是仪表盘。
        // ★ 用方法组而不是 lambda：lambda 每次是新委托实例，Dispose 里退订不掉（定时器会一直跑）。
        _tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _tick.Tick += OnTick;
        _tick.Start();

        Refresh();
    }

    public ObservableCollection<TaskRow> Rows { get; } = new();

    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand<TaskRow> CancelCommand { get; }
    public DelegateCommand<TaskRow> OpenResultCommand { get; }
    public DelegateCommand ClearFinishedCommand { get; }
    public DelegateCommand RevealJobsFolderCommand { get; }

    private string _summary = "";
    /// <summary>一句话概览（空列表时它就是唯一的提示）。</summary>
    public string Summary
    {
        get => _summary;
        private set => SetProperty(ref _summary, value);
    }

    private bool _isEmpty = true;
    public bool IsEmpty
    {
        get => _isEmpty;
        private set
        {
            if (!SetProperty(ref _isEmpty, value)) return;
            // 列表与空状态互斥，绑的是同一个事实的两面
            RaisePropertyChanged(nameof(HasItems));
        }
    }

    /// <summary>与 <see cref="IsEmpty"/> 互补（WPF 的 BooleanToVisibilityConverter 不支持取反参数）。</summary>
    public bool HasItems => !_isEmpty;

    /// <summary>重建列表：界面任务 + 持久作业，进行中在前、其余按时间倒序。</summary>
    private void Refresh()
    {
        try
        {
            var rows = new List<TaskRow>();

            // ① 界面任务（实时，可取消）
            foreach (var task in _tasks.Tasks)
            {
                rows.Add(new TaskRow
                {
                    Id = task.Id,
                    Title = task.Title,
                    Category = task.Category,
                    StateText = task.StateText,
                    StateColor = task.StateColor,
                    StateIcon = task.StateIcon,
                    Detail = BuildDetail(task.Detail, task.Error),
                    TimeText = task.DurationText,
                    SortKey = task.CreatedAt,
                    Running = task.CanCancel,
                    CanCancel = task.CanCancel,
                    Live = task,
                });
            }

            // ② 持久作业（跨会话、跨重启都在）
            var jobRows = ReadJobs().ToList();
            rows.AddRange(jobRows);

            var ordered = rows
                .OrderByDescending(r => r.Running)
                .ThenByDescending(r => r.SortKey)
                .ToList();

            Rows.Clear();
            foreach (var row in ordered) Rows.Add(row);

            var running = ordered.Count(r => r.Running);
            IsEmpty = ordered.Count == 0;
            Summary = ordered.Count == 0
                ? "没有任务。聊天里派给子 Agent 的活、生成类长任务、后台搜索都会出现在这里。"
                : $"共 {ordered.Count} 条（{running} 条进行中 · 界面任务 {_tasks.Tasks.Count} · 后台作业 {jobRows.Count}）";
        }
        catch (Exception ex)
        {
            // 这个页面是"看状态"的，它自己不能把界面搞崩
            Summary = $"刷新任务列表失败：{ex.Message}";
        }
    }

    private static string BuildDetail(string? detail, string? error)
    {
        var text = (detail ?? "").Trim();
        if (string.IsNullOrWhiteSpace(error)) return text;
        return string.IsNullOrWhiteSpace(text) ? error!.Trim() : $"{text} · {error!.Trim()}";
    }

    // ── 持久作业 ──────────────────────────────────────────────────────────

    private static string JobsRoot => Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "bgjobs");

    /// <summary>
    /// 扫 <c>&lt;logs&gt;/bgjobs/*/index.json</c>。
    /// <para>★ 只读索引，不碰结果文件（可能几百 KB）。读坏了就跳过那一份 ——
    /// 一个坏文件不该让整页空白。</para>
    /// </summary>
    private static IEnumerable<TaskRow> ReadJobs()
    {
        string[] dirs;
        try
        {
            if (!Directory.Exists(JobsRoot)) yield break;
            dirs = Directory.GetDirectories(JobsRoot);
        }
        catch { yield break; }

        var collected = new List<TaskRow>();

        foreach (var dir in dirs)
        {
            List<JobDto>? jobs;
            try
            {
                var index = Path.Combine(dir, "index.json");
                if (!File.Exists(index)) continue;
                jobs = JsonSerializer.Deserialize<List<JobDto>>(File.ReadAllText(index), JobJson);
            }
            catch { continue; }

            if (jobs is null) continue;

            foreach (var job in jobs)
            {
                if (string.IsNullOrWhiteSpace(job.Id)) continue;
                collected.Add(ToRow(job));
            }
        }

        // 新的在前；截断到 MaxJobs（排序后再截，避免"只留最早的那批"）
        foreach (var row in collected.OrderByDescending(r => r.SortKey).Take(MaxJobs))
            yield return row;
    }

    private static TaskRow ToRow(JobDto job)
    {
        var (stateText, color, running) = job.State switch
        {
            "Running" => ("运行中", "#4FC1FF", true),
            "Queued" => ("排队中", "#9CA3AF", true),
            "Succeeded" => ("已完成", "#6A9955", false),
            "Failed" => ("失败", "#F44747", false),
            "Cancelled" => ("已取消", "#CCA700", false),
            "Interrupted" => ("已中断（结果未知）", "#D18616", false),
            _ => (job.State ?? "", "#9CA3AF", false),
        };

        var started = job.StartedAt ?? DateTime.MinValue;
        var finished = job.FinishedAt;
        var seconds = ((finished ?? DateTime.Now) - started).TotalSeconds;
        var duration = seconds < 60 ? $"{seconds:F0}s" : $"{(int)(seconds / 60)}m {seconds % 60:F0}s";

        return new TaskRow
        {
            Id = job.Id!,
            Title = string.IsNullOrWhiteSpace(job.Title) ? job.Kind ?? "后台作业" : job.Title!,
            Category = $"后台作业·{job.Kind}".TrimEnd('·'),
            StateText = stateText,
            StateColor = color,
            StateIcon = running ? "\uEB37" : "\uEA82",
            Detail = BuildDetail(job.Summary, job.Error),
            TimeText = duration,
            SortKey = started,
            Running = running,
            // 作业跨进程跑，本进程取消不了；能做的只有打开结果文件
            CanCancel = false,
            ResultPath = job.ResultPath,
        };
    }

    /// <summary><c>BackgroundJob</c> 的 JSON 形状（只取本页要显示的字段）。</summary>
    private sealed class JobDto
    {
        public string? Id { get; set; }
        public string? Kind { get; set; }
        public string? Title { get; set; }
        public string? State { get; set; }
        public DateTime? StartedAt { get; set; }
        public DateTime? FinishedAt { get; set; }
        public string? Summary { get; set; }
        public string? Error { get; set; }
        public string? ResultPath { get; set; }
    }

    // ── 命令 ──────────────────────────────────────────────────────────────

    private void OnCancel(TaskRow? row)
    {
        if (row?.Live is null) return;
        _tasks.Cancel(row.Live.Id);
        Refresh();
    }

    private void OnOpenResult(TaskRow? row)
    {
        var path = row?.ResultPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        try
        {
            // UseShellExecute：交给系统的默认程序打开（.md/.txt/.json 都能用）
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
            // 打不开就只更新提示，不弹异常对话框 —— 这是"看状态"的页面
            Summary = $"打不开结果文件：{path}";
        }
    }

    private void OnClearFinished()
    {
        // 只清界面任务：持久作业是账，删了就没法追溯（用户要删可以去目录里删）
        _tasks.ClearFinished();
        Refresh();
    }

    private void OnRevealJobsFolder()
    {
        try
        {
            Directory.CreateDirectory(JobsRoot);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{JobsRoot}\"") { UseShellExecute = true });
        }
        catch { /* 打不开资源管理器不影响使用 */ }
    }

    public void Dispose()
    {
        try
        {
            _tick.Stop();
            _tick.Tick -= OnTick;
        }
        catch { }
    }

    private void OnTick(object? sender, EventArgs e) => Refresh();
}

/// <summary>任务中心的一行（界面任务与持久作业统一成这个形状给 UI 绑定）。</summary>
public sealed class TaskRow
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Category { get; init; } = "";
    public string StateText { get; init; } = "";
    public string StateColor { get; init; } = "#9CA3AF";
    public string StateIcon { get; init; } = "";
    public string Detail { get; init; } = "";
    public string TimeText { get; init; } = "";
    public bool Running { get; init; }
    public bool CanCancel { get; init; }
    public string? ResultPath { get; init; }
    public bool CanOpenResult => !string.IsNullOrWhiteSpace(ResultPath);

    /// <summary>排序用（界面任务=创建时间，作业=开始时间）。</summary>
    public DateTime SortKey { get; init; }

    /// <summary>界面任务的原对象（取消要用它；作业为空）。</summary>
    public BackgroundTask? Live { get; init; }
}
