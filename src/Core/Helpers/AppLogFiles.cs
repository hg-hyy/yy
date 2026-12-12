using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace Core.Helpers;

/// <summary>
/// 所有文件日志的统一落盘入口：<程序目录>\TestStudio\logs。
/// 活动文件名保持不变；跨天或单文件超过 <see cref="MaxFileBytes"/> 时，
/// 旧内容归档到 logs\archive\yyyyMMdd\ 下，随后继续写同名活动文件。
/// </summary>
public static class AppLogFiles
{
    public const long MaxFileBytes = 10L * 1024 * 1024;

    /// <summary>
    /// 日志保留天数（2026-11-29，借鉴 scribe 的 LogRetentionPolicy）：<c>archive</c> 下
    /// 日期目录超过这个天数整体删除。
    ///
    /// <para>旧实现只有"单文件 10MB 就归档"，<b>归档本身永不清理</b>——一个跑几个月的服务
    /// 能把 <c>logs/archive</c> 攒到几 GB，而且用户完全看不到（不是错误，只是磁盘慢慢没了）。
    /// "有上限才有可持续的审计"：留着无限历史等于哪天被迫一次性全删。</para>
    /// </summary>
    public const int RetentionDays = 7;

    /// <summary>
    /// logs 总量软预算（含 archive）。超了从**最旧的归档**开始删，活动文件永不动。
    ///
    /// <para>为什么要双阈值（天数 + 总量）：天数挡不住"一天内疯狂刷日志"，
    /// 总量挡不住"低频率长期累积"。两个都要。</para>
    /// </summary>
    public const long MaxTotalBytes = 64L * 1024 * 1024;

    /// <summary>超预算时删到总量的这个比例，避免"删一点又超、每次写都删"。</summary>
    private const double TrimTargetRatio = 0.8;

    /// <summary>队列上限：日志风暴时保护内存；超限降级为同步写而不是丢日志。</summary>
    private const int MaxQueuedBatches = 20_000;

    private static readonly object Gate = new();

    private sealed record LogBatch(string? FileName, string[] Lines, ManualResetEventSlim? FlushSignal = null);

    // ★ 2026-11-15（P0）：所有诊断日志统一走**单一后台写线程**。
    //   旧实现 AppendLines 在调用线程同步开 FileStream + Flush；而 Agent 主链
    //   （含 UI 线程）每个工具事件/请求都要写一次，UI 线程被磁盘 IO 反复钉住。
    //   现在调用方只做一次入队，文件打开/归档/flush 全在后台线程串行完成。
    private static readonly BlockingCollection<LogBatch> Queue =
        new(new ConcurrentQueue<LogBatch>(), MaxQueuedBatches);

    private static readonly Thread WriterThread = new(WriterLoop)
    {
        IsBackground = true,                 // 不阻止进程退出
        Name = "AppLogFiles.Writer"
    };

    static AppLogFiles() => WriterThread.Start();

    /// <summary>
    /// 日志根目录：跟随 <see cref="Core.Services.DataRoot.Resolve"/>（2026-11-29，P1 修复）。
    ///
    /// <para>旧实现固定写 <c>BaseDirectory/TestStudio/logs</c>，而 <c>quota.db</c> 等跟随
    /// <c>--data-root</c> ⇒ 指定数据根部署时，日志/工具输出/死信仍落程序目录，造成备份不完整、
    /// 权限失败、审计割裂。默认情况下 <c>DataRoot.Resolve()</c> 就是
    /// <c>BaseDirectory/TestStudio</c>，故不指定 <c>--data-root</c> 时行为逐字不变。</para>
    /// </summary>
    public static string LogsDirectory =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "logs");

    /// <summary>支持子目录，fileName 传相对路径即可（如 "ToolCallLogs\20261101.log"）。</summary>
    public static string PathOf(string fileName) => Path.Combine(LogsDirectory, fileName);

    public static void AppendLine(string fileName, string line) =>
        AppendLines(fileName, new[] { line });

    public static void AppendLines(string fileName, IEnumerable<string> lines)
    {
        // 立刻物化：调用方给的可能是延迟序列，留到写线程再枚举会读到已变的状态。
        var batch = lines.ToArray();
        if (batch.Length == 0) return;

        // 队列满（极端日志风暴）时降级为同步写：宁可这一次慢，也不丢诊断日志。
        // WriteBatch 自带 Gate，与后台写线程并发也安全。
        if (!Queue.TryAdd(new LogBatch(fileName, batch)))
            WriteBatch(fileName, batch);
    }

    /// <summary>
    /// 退出钩子 / 排障取证：排空队列。sentinel 被写线程消费时，FIFO 保证它前面的
    /// 所有批次都已落盘；超时 5s 只兜底异常，不无限卡住退出流程。
    /// </summary>
    public static void FlushAll()
    {
        using var signal = new ManualResetEventSlim(false);
        try
        {
            Queue.Add(new LogBatch(null, Array.Empty<string>(), signal));
            signal.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // 队列已关闭 / 写线程异常：退出阶段忽略，绝不让日志拖死进程
        }
    }

    private static void WriterLoop()
    {
        foreach (var batch in Queue.GetConsumingEnumerable())
        {
            if (batch.FileName is null)
            {
                batch.FlushSignal?.Set();
                continue;
            }
            WriteBatch(batch.FileName, batch.Lines);
        }
    }

    private static void WriteBatch(string fileName, string[] lines)
    {
        try
        {
            lock (Gate)
            {
                var path = PathOf(fileName);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                if (File.Exists(path))
                {
                    var lastWrite = File.GetLastWriteTime(path);
                    var today = DateTime.Now.Date;

                    if (lastWrite.Date < today)
                        Archive(path, lastWrite.Date);
                    else if (new FileInfo(path).Length >= MaxFileBytes)
                        Archive(path, today);
                }

                // FileShare.ReadWrite 保证运行中仍可用记事本/编辑器查看
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                foreach (var line in lines)
                    writer.WriteLine(line);
                writer.Flush();
            }
        }
        catch
        {
            // 日志失败绝不影响主流程
        }
    }

    private static void Archive(string path, DateTime day)
    {
        try
        {
            var name = Path.GetFileName(path);
            var archiveDir = Path.Combine(LogsDirectory, "archive", day.ToString("yyyyMMdd"));
            Directory.CreateDirectory(archiveDir);

            var target = Path.Combine(archiveDir, name);
            if (File.Exists(target))
            {
                target = Path.Combine(archiveDir,
                    $"{Path.GetFileNameWithoutExtension(name)}_{DateTime.Now:HHmmss}{Path.GetExtension(name)}");
            }

            File.Move(path, target, overwrite: true);
        }
        catch
        {
            // 归档失败时继续往原文件追加，避免日志断档
        }

        // 归档是低频事件（跨天 / 单文件 10MB），顺手做保留策略：
        // 不放在 WriteBatch 的开头，否则每写一行都要扫一次目录。
        EnforceRetention();
    }

    /// <summary>
    /// 执行保留策略：先按天数删 <c>archive/yyyyMMdd</c> 整目录，再按总量删最旧的归档文件。
    ///
    /// <para><b>只动 archive，不动活动文件</b>：活动文件是"当前正在写"的，
    /// 删它等于日志断档；而且 <c>FileStream</c> 还开着（FileShare.ReadWrite），
    /// 删除会失败或留下幽灵句柄。</para>
    ///
    /// <para>全程 try/catch 逐个吞：清理是旁路，绝不能因为某个文件被占用就把日志写挂。</para>
    /// </summary>
    public static void EnforceRetention()
    {
        try
        {
            var logsDir = LogsDirectory;
            var archiveDir = Path.Combine(logsDir, "archive");
            if (!Directory.Exists(archiveDir)) return;

            // ① 天数：目录名是 yyyyMMdd，解析不出来的一律不删（宁可不删，不要误删）
            var cutoff = DateTime.Now.Date.AddDays(-RetentionDays);
            foreach (var dir in Directory.GetDirectories(archiveDir))
            {
                try
                {
                    if (!DateTime.TryParseExact(Path.GetFileName(dir), "yyyyMMdd",
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None, out var day))
                        continue;

                    if (day < cutoff) Directory.Delete(dir, recursive: true);
                }
                catch { /* 被占用/没权限：跳过，下次再试 */ }
            }

            // ② 总量：把 archive 下所有文件按最后写入时间从旧到新删，直到降到目标比例
            var files = new List<FileInfo>();
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(logsDir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var info = new FileInfo(file);
                    total += info.Length;
                    if (IsUnderArchive(info.FullName, archiveDir)) files.Add(info);
                }
                catch { }
            }

            if (total <= MaxTotalBytes) return;

            var target = (long)(MaxTotalBytes * TrimTargetRatio);
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total <= target) break;
                try
                {
                    var length = file.Length;
                    file.Delete();
                    total -= length;
                }
                catch { /* 同上 */ }
            }
        }
        catch
        {
            // 保留策略失败不影响日志主路径
        }
    }

    private static bool IsUnderArchive(string filePath, string archiveDir)
    {
        var full = Path.GetFullPath(filePath);
        var root = Path.GetFullPath(archiveDir).TrimEnd(Path.DirectorySeparatorChar)
                   + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }
}
