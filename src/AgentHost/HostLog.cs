namespace AgentHost;

/// <summary>
/// 宿主日志（2026-11-21）：**同时**写控制台与文件。
///
/// <para>为什么必须有文件：注册成 Windows 服务后，<c>Console.WriteLine</c> 的输出没人接，
/// 出问题只能靠猜。日志落在 <c>&lt;exe&gt;/TestStudio/logs/agent-host-YYYYMMDD.log</c>，
/// 与产品日志同目录不同前缀，互不干扰。</para>
/// </summary>
internal static class HostLog
{
    private static readonly object Sync = new();
    private static string? _dir;
    private static string? _file;

    /// <summary>当前日志文件对应的日期（用于跨午夜换文件）。</summary>
    private static DateTime _fileDate;

    /// <summary>服务模式：不写控制台（没有控制台可写）。</summary>
    public static bool Silent { get; set; }

    /// <summary>
    /// 把控制台输出改到 stderr（2026-12-05）。
    /// <para>批处理 <c>--cli</c> 用：stdout 必须只剩结果（纯文本或单行 JSON），
    /// 否则调用方拿到的"汇报"里混着 20 秒初始化日志，人得先跳过去才看到答案。</para>
    /// </summary>
    public static bool ConsoleToError { get; set; }

    /// <summary>
    /// 超过 32MB 只提示一次；原实现每条日志都追加一行提示，文件照样无限增长。
    /// <para>★ 2026-11-29(P2-22)：改成**实例级**（随 Init / 跨天重置）。旧实现是静态字段，
    /// 同进程重新 Init 后仍为 true —— 新日志文件一条"已达上限"都不提示，用户以为日志坏了。</para>
    /// </summary>
    private static bool _overflowNotified;

    /// <summary>
    /// 初始化日志。参数是**数据根**（`--data-root` 指定的目录，默认 `&lt;exe&gt;\TestStudio`），
    /// 日志写 `&lt;数据根&gt;\logs\` —— 跟着数据走，别让用户按文档去数据根下找不到日志。
    /// </summary>
    public static void Init(string dataRoot)
    {
        lock (Sync)
        {
            _file = null;
            _dir = null;
            _overflowNotified = false;

            try
            {
                _dir = Path.Combine(dataRoot, "logs");
                Directory.CreateDirectory(_dir);
                _fileDate = DateTime.Today;
                _file = FileFor(DateTime.Now);
            }
            catch
            {
                // 日志目录建不出来也不该拦住宿主启动
                _file = null;
                _dir = null;
            }
        }
    }

    private static string FileFor(DateTime now) => Path.Combine(_dir!, $"agent-host-{now:yyyyMMdd}.log");

    public static void Write(string line)
    {
        var now = DateTime.Now;
        var text = $"{now:HH:mm:ss} {line}";
        if (!Silent)
        {
            if (ConsoleToError) Console.Error.WriteLine(text);
            else Console.WriteLine(text);
        }

        if (_dir is null) return;

        lock (Sync)
        {
            try
            {
                // ★★★ 2026-11-29(P2-22)：**跨午夜换文件**。
                //   旧实现只在 Init 时算一次文件名 ⇒ 服务连续跑几天，日志全写进第一天那个文件，
                //   "今天出的事"要在几天前的时间段里翻；overflow 标记也一直挂着。
                if (now.Date != _fileDate || _file is null)
                {
                    _fileDate = now.Date;
                    _file = FileFor(now);
                    _overflowNotified = false;
                }

                // 单文件超过 32MB 就不再写内容只写标记，避免把盘写满（服务长期跑）
                var info = new FileInfo(_file);
                if (info.Exists && info.Length > 32L * 1024 * 1024)
                {
                    if (!_overflowNotified)
                    {
                        _overflowNotified = true;
                        File.AppendAllText(_file,
                            $"{now:HH:mm:ss} [日志已达 32MB，本条起不再记录内容]{Environment.NewLine}");
                    }
                    return;
                }
                File.AppendAllText(_file, text + Environment.NewLine);
            }
            catch
            {
                // 写日志失败不能影响服务
            }
        }
    }
}
