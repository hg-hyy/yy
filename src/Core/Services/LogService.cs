using Core.Interfaces;
using Core.Models;
using Core.Helpers;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Core.Services;

public class LogService : BindableBase, ILogService
{
    private static readonly Lazy<LogService> _instance = new(() => new LogService());
    public static LogService Instance => _instance.Value;

    private const int MaxLogCount = 5000;
    private const string LogFileName = "TestStudio.log";

    private readonly object _syncLock = new();

    public ObservableCollection<LogModel> Logs { get; } = new();
    public ObservableCollection<LogModel> Issues { get; } = new();


    // 根据编译配置自动设置
#if DEBUG
    public bool IsDevelopmentMode => true;
#else
    public bool IsDevelopmentMode => false;
#endif

    private readonly List<LogModel> _pendingLogs = new();
    private readonly List<LogModel> _pendingIssues = new();
    private bool _flushScheduled;

    private static readonly Regex UnicodeEscapePattern = new(@"\\u([0-9a-fA-F]{4})", RegexOptions.Compiled);

    /// <summary>
    /// 服务端(如禅道)返回的 JSON 常把中文写成 \uXXXX,直接落日志会变成乱码般的转义串.
    /// </summary>
    private static string DecodeUnicodeEscapes(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf("\\u", StringComparison.Ordinal) < 0)
            return text;

        return UnicodeEscapePattern.Replace(text, m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
    }

    #region 统计属性

    private int _errorCount;
    public int ErrorCount => _errorCount;

    private int _warningCount;
    public int WarningCount => _warningCount;

    private int _infoCount;
    public int InfoCount => _infoCount;

    #endregion

    #region 日志样式配置

    private static readonly Dictionary<string, (LogType Type, string Icon, string Color)> LogStyles = new(StringComparer.OrdinalIgnoreCase)
    {
        { "debug",   (LogType.Debug,   " 🎮 ", "#68b88e") },
        { "error",   (LogType.Error,   " ❎ ", "#F44747") },
        { "warning", (LogType.Warning, " ⚠ ", "#CCA700") },
        { "success", (LogType.Success, " ✅ ", "#41b349") },
        { "step",    (LogType.Step,    " 🎦 ", "#569CD6") },
        { "ai",      (LogType.Ai,      " 🤖 ", "#e06c75") },
        { "notice",  (LogType.Notice,  " 🔔 ", "#eb13bc") },
        { "alert",   (LogType.Alert,   " ⏰ ", "#fbd26a") },
        { "human",   (LogType.Human,   " ⚡ ", "#ec7696") },
        { "running", (LogType.Running, " 🚀 ", "#f1939c") },
        { "blocked", (LogType.Blocked, " 📌 ", "#ef82a0") },
        { "fail",    (LogType.Fail,    " 🛸 ", "#ef82a0") },
        { "count",   (LogType.Count,   " 📊 ", "#ce5777") },
        { "save",    (LogType.Save,    " 💾 ", "#ea517f") },
        { "info",    (LogType.Info,    " 🚩 ", "#f9f4dc") },
        { "cmd",    (LogType.Info,    "", "#f9f4dc") }
    };

    #endregion

    public void AddLog(string step, string message, string type = "info",
        LogSource source = LogSource.System, // 新增参数
        [CallerMemberName] string memberName = "",
        [CallerFilePath] string sourceFilePath = "",
        [CallerLineNumber] int sourceLineNumber = 0)
    {
        var entry = CreateLogModel(step, message, type, source, memberName, sourceFilePath, sourceLineNumber);

        bool scheduleFlush;

        lock (_syncLock)
        {
            _pendingLogs.Add(entry);
            if (entry.IsIssue) _pendingIssues.Add(entry);

            // 更新计数器
            switch (entry.LogType)
            {
                case LogType.Error: Interlocked.Increment(ref _errorCount); break;
                case LogType.Warning: Interlocked.Increment(ref _warningCount); break;
                default: Interlocked.Increment(ref _infoCount); break;
            }

            scheduleFlush = !_flushScheduled;
            if (scheduleFlush) _flushScheduled = true;
        }

        // ★★★ 2026-11-17:**必须在锁外调度**.
        //   旧写法在 `lock (_syncLock)` 里调 ExecuteOnUI:后台线程持锁去 `Dispatcher.BeginInvoke`,
        //   而 UI 线程此时若正在处理派发队列,随后进 FlushPendingLogs 取同一把锁 ⇒ 经典 ABBA.
        //   窗口很窄(所以一直没爆),但一旦撞上是整个界面卡死,且现场只有日志线程的栈.
        //   调度失败(Dispatcher 已停 / 无 Application)要把标记复位,否则日志永远不再刷.
        if (!scheduleFlush) return;

        try
        {
            ExecuteOnUI(FlushPendingLogs);
        }
        catch
        {
            lock (_syncLock) _flushScheduled = false;
        }
    }

    private void FlushPendingLogs()
    {
        List<LogModel> logsToAdd;
        List<LogModel> issuesToAdd;

        lock (_syncLock)
        {
            if (!_pendingLogs.Any())
            {
                _flushScheduled = false;
                return;
            }

            logsToAdd = new List<LogModel>(_pendingLogs);
            issuesToAdd = new List<LogModel>(_pendingIssues);
            _pendingLogs.Clear();
            _pendingIssues.Clear();
            _flushScheduled = false;
        }

        // UI 批量更新
        UpdateCollection(Logs, logsToAdd, MaxLogCount);
        UpdateCollection(Issues, issuesToAdd, MaxLogCount / 2);

        WriteLogsToDisk(logsToAdd);

        RaisePropertyChanged(nameof(ErrorCount));
        RaisePropertyChanged(nameof(WarningCount));
        RaisePropertyChanged(nameof(InfoCount));
    }

    /// <summary>退出时把尚未刷到 UI 的日志直接落盘,避免调度器先停导致丢尾.</summary>
    public void FlushPendingToDisk()
    {
        List<LogModel> pending;
        lock (_syncLock)
        {
            if (_pendingLogs.Count == 0) return;

            pending = new List<LogModel>(_pendingLogs);
            _pendingLogs.Clear();
            _pendingIssues.Clear();
            _flushScheduled = false;
        }

        WriteLogsToDisk(pending);
    }

    private static void WriteLogsToDisk(IEnumerable<LogModel> logs)
    {
        AppLogFiles.AppendLines(LogFileName, logs.Select(FormatForFile));
    }

    private static string FormatForFile(LogModel log)
    {
        string caller = string.IsNullOrEmpty(log.FileName)
            ? string.Empty
            : $" ({log.FileName}:{log.LineNumber})";

        return $"[{log.CreatedAt:yyyy-MM-dd HH:mm:ss.fff}] [{log.LogType}] [{log.Source}] [{log.StepName}] {log.Message}{caller}";
    }

    private void UpdateCollection(ObservableCollection<LogModel> collection, List<LogModel> newItems, int max)
    {
        // 单批就超过上限时只保留最新的 max 条,避免一次性往 UI 集合塞上万条把界面拖死
        if (newItems.Count > max)
            newItems = newItems.GetRange(newItems.Count - max, max);

        // 先移除超出的部分
        int totalCount = collection.Count + newItems.Count;
        if (totalCount > max)
        {
            int toRemove = Math.Min(totalCount - max, collection.Count);
            for (int i = 0; i < toRemove; i++) collection.RemoveAt(0);
        }

        foreach (var item in newItems) collection.Add(item);
    }

    /// <summary>
    /// 从**调用点**推断日志来源(2026-11-19).
    ///
    /// <para><b>为什么必须有这一步</b>:<see cref="AddLog"/> 的 <c>source</c> 参数默认
    /// <see cref="LogSource.System"/>,而全仓 300 多处调用**没有一个传它** —— 于是日志面板的
    /// 「来源」永远是 System,按来源筛选等于没筛选。逐个改调用点既不现实(会漏,且新代码继续漏),
    /// 也会把"来源"变成一份手写清单。</para>
    ///
    /// <para><b>判据顺序</b>:先看编译期注入的调用文件路径(<c>[CallerFilePath]</c>,Release 下同样可用),
    /// 再看 <c>step</c> 名。两者都不认才落到 System —— 宁可落到"系统",也不猜成"测试"。</para>
    ///
    /// <para>显式传了非 System 的调用方优先,不受本方法影响(参数优先于推断)。</para>
    /// </summary>
    public static LogSource InferSource(string? step, string? filePath)
    {
        // ① 文件路径:模块目录是最稳的信号(同一句 AddLog 可能被多处复用)
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            string p = filePath!.Replace('\\', '/');

            // 测试域:执行链、用例、性能、安全、协议、回放
            if (Contains(p, "/TestModule/") || Contains(p, "/TestMind/")
                || Contains(p, "/SecurityModule/") || Contains(p, "/SoSModule/") || Contains(p, "/ProtocolKit/"))
                return LogSource.Test;

            // Agent 执行链(工具/自愈/子 Agent)本质也是"在跑测试"
            if (Contains(p, "/Agent/")) return LogSource.Test;

            // 生成域:代码生成、电气绘图、编辑器、部署
            if (Contains(p, "/ElectricalModule/") || Contains(p, "/EditorModule/")
                || Contains(p, "/DeployModule/") || Contains(p, "/MindModule/"))
                return LogSource.Build;

            // 配置域:资源管理器、仓储、工具服务
            if (Contains(p, "/ExplorerModule/") || Contains(p, "/GitModule/") || Contains(p, "/Tools/"))
                return LogSource.Config;

            // 聊天/调试助手
            if (Contains(p, "/ChatModule/")) return LogSource.Debug;
        }

        // ② step 名(路径拿不到时的兜底:门禁脚本、动态代理、反射调用)
        if (!string.IsNullOrWhiteSpace(step))
        {
            string s = step!;
            if (s.StartsWith("Test", StringComparison.OrdinalIgnoreCase)
                || s.Contains("测试", StringComparison.Ordinal)
                || s.StartsWith("Performance", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("Bridge", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("Security", StringComparison.OrdinalIgnoreCase))
                return LogSource.Test;

            if (s.StartsWith("Generate", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("Codegen", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("Electrical", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("Deploy", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("Mind", StringComparison.OrdinalIgnoreCase))
                return LogSource.Build;

            if (s.StartsWith("Config", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("UserProfile", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("Git", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("Explorer", StringComparison.OrdinalIgnoreCase))
                return LogSource.Config;

            if (s.StartsWith("Chat", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("Agent", StringComparison.OrdinalIgnoreCase))
                return LogSource.Debug;
        }

        return LogSource.System;

        static bool Contains(string haystack, string needle)
            => haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    private LogModel CreateLogModel(string step, string message, string type, LogSource source, string memberName, string sourceFilePath, int sourceLineNumber)
    {
        if (!LogStyles.TryGetValue(type, out var style))
            style = LogStyles["info"];

        // ★ 2026-11-19:显式来源优先;没传(默认 System)时按调用点推断。
        //   不推断的话,面板里的"来源"恒为 System —— 用户看到的就是"全是 system"。
        var effectiveSource = source != LogSource.System
            ? source
            : InferSource(step, sourceFilePath);

        // 直接在初始化器内通过条件编译赋值
        return new LogModel
        {
            StepName = step,
            Message = style.Icon + " " + DecodeUnicodeEscapes(message),
            LogType = style.Type,
            LogColor = style.Color,
            Source = effectiveSource, // 赋值来源(显式 > 推断)
            Timestamp = DateTime.Now.ToString("HH:mm:ss.fff"),

            // 注意:这里是解决 init 报错的关键
            MethodName =
#if DEBUG
                memberName,
#else
            string.Empty,
#endif

            LineNumber =
#if DEBUG
                sourceLineNumber,
#else
            0,
#endif

            FileName =
#if DEBUG
                Path.GetFileName(sourceFilePath)
#else
            string.Empty
#endif
        };
    }



    public LogModel AddProgressLog(string step, string message)
    {
        var entry = new LogModel
        {
            StepName = step,
            Message = " ⏳ " + DecodeUnicodeEscapes(message),
            LogType = LogType.Info,
            LogColor = "#569CD6",
            ShowProgress = true,
            ProgressValue = 0,
            // ★ 2026-11-19:进度条日志同样要带来源,否则"来源"筛选会把它们全漏掉
            //   (这里只有 step 可判 —— 接口签名不带 CallerFilePath,不加参数是为了不改接口)
            Source = InferSource(step, null)
        };

        ExecuteOnUI(() => Logs.Add(entry));
        WriteLogsToDisk(new[] { entry });
        return entry;
    }

    public void Clear()
    {
        lock (_syncLock)
        {
            _pendingLogs.Clear();
            _pendingIssues.Clear();
            _errorCount = 0;
            _warningCount = 0;
            _infoCount = 0;
        }

        ExecuteOnUI(() =>
        {
            Logs.Clear();
            Issues.Clear();
            RaisePropertyChanged(nameof(ErrorCount));
            RaisePropertyChanged(nameof(WarningCount));
            RaisePropertyChanged(nameof(InfoCount));
        });
    }

    public void SaveLogsToFile(IEnumerable<LogModel> logsToSave, string filePath)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            using var writer = new StreamWriter(filePath, false, System.Text.Encoding.UTF8);
            writer.WriteLine($"# Log Export - {DateTime.Now}");
            foreach (var log in logsToSave)
            {
                writer.WriteLine($"[{log.Timestamp}] [{log.LogType}] [{log.FileName}:{log.LineNumber}] {log.Message}");
            }
        }
        catch (Exception ex)
        {
            AddLog("System", $"保存日志失败: {ex.Message}", "error");
        }
    }

    /// <summary>
    /// UI 线程的同步上下文。WPF 启动时设置（<c>App.OnStartup</c>），null = 没有 UI 线程
    /// （单元测试 / 服务端 / 未来的 TUI）⇒ 日志直接在当前线程执行。
    ///
    /// <para><b>为什么不直接用 <c>SynchronizationContext.Current</c></b>：日志大量来自后台线程，
    /// 后台线程的 Current 是 null，拿不到 UI 上下文。必须**捕获**一次存起来，
    /// 后台线程才能投递到 UI 线程 —— 这是 `Application.Current.Dispatcher` 原本在做的事。</para>
    /// </summary>
    public static SynchronizationContext? UiContext { get; set; }

    private void ExecuteOnUI(Action action)
    {
        var ctx = UiContext;
        if (ctx is null)
        {
            // 没有 UI 线程（测试 / 服务端 / TUI）：直接执行
            action();
            return;
        }

        if (SynchronizationContext.Current == ctx)
        {
            // 已经在 UI 线程
            action();
            return;
        }

        // 后台线程 → 投递回 UI 线程。
        // ★ 原来用 DispatcherPriority.Background，用意是"让出 UI"；Post 本身就是异步排队，
        //   通用 SynchronizationContext 没有优先级概念，语义等价。
        ctx.Post(_ => action(), null);
    }
}


/// <summary>
/// 静态日志工具类,方便在静态类,静态方法或 ViewModel 中全局调用
/// </summary>
public static class Log
{
    // 获取单例引用的捷径
    private static ILogService Service => LogService.Instance;

    public static void Info(string message, string step = "System",
        [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        => Service.AddLog(step, message, "info",LogSource.System, member, file, line);

    public static void Error(string message, string step = "Error",
        [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        => Service.AddLog(step, message, "error", LogSource.System, member, file, line);

    public static void Warning(string message, string step = "Warning",
        [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        => Service.AddLog(step, message, "warning", LogSource.System, member, file, line);

    public static void Success(string message, string step = "Success",
        [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        => Service.AddLog(step, message, "success", LogSource.System, member, file, line);

    public static void Debug(string message, string step = "Debug",
        [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        => Service.AddLog(step, message, "debug", LogSource.System, member, file, line);

    public static void AI(string message, string step = "AI",
        [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        => Service.AddLog(step, message, "ai", LogSource.System, member, file, line);

    // 如果需要自定义类型
    public static void Custom(string message, string type, string step = "Custom",
        [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        => Service.AddLog(step, message, type, LogSource.System, member, file, line);
}