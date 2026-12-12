using System.IO;
using System.Text;

namespace Core.Helpers;

/// <summary>
/// 原子写文本文件（2026-11-29，离线故障场景回归的产物）。
///
/// <para><b>解决什么</b>：配置文件用裸 <c>File.WriteAllText</c> 写，进程在写入中途被杀
/// （断电 / 任务管理器结束 / 部署时替换 exe）会留下**半截 JSON**。下次启动解析失败，
/// 多数代码路径会 catch 后回默认值——表现为"我配的东西全没了"，而且没有任何报错。</para>
///
/// <para><b>为什么要按路径加锁</b>：同一进程里 UI 自动保存、命令保存、后台任务保存可能同时发生。
/// 共用同一个 <c>.tmp</c> 文件时，两个线程的内容会交错写进同一文件，最后 Move 出来的
/// 是一份"合法但内容混合"的 JSON——比截断更隐蔽。</para>
///
/// <para><b>为什么用 <c>File.Move(overwrite: true)</c> 而不是 Delete + Move</b>：
/// 这两步之间有个窗口，进程正好在那里死掉时**目标文件已经没了、新文件还没就位**，
/// 配置直接消失。<c>Move(overwrite)</c> 在 Windows 上是单次原子替换。</para>
/// </summary>
public static class AtomicFile
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Gates
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 原子写：先写 <c>&lt;path&gt;.tmp</c>，再一次性替换目标。
    /// 目录不存在会自动创建。失败会抛（由调用方决定是否吞——配置保存不该静默失败）。
    /// </summary>
    public static void WriteAllText(string path, string content)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path 不能为空", nameof(path));

        var full = Path.GetFullPath(path);
        var gate = Gates.GetOrAdd(full, _ => new object());

        lock (gate)
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var temp = full + ".tmp";

            // UTF8 无 BOM：与项目其它配置/日志一致（带 BOM 的 JSON 会被部分解析器当非法字符）
            File.WriteAllText(temp, content, new UTF8Encoding(false));

            // 单次原子替换；不用 Delete + Move（中间窗口会让目标文件凭空消失）
            ReplaceWithRetry(temp, full);
        }
    }

    /// <summary>
    /// <c>File.Move(overwrite:true)</c> + 短重试。
    ///
    /// <para>★ 2026-11-29 实测：Windows 上目标文件**正被另一个线程/进程读取**时，
    /// <c>MoveFileEx</c> 会抛 <see cref="UnauthorizedAccessException"/>（"Access to the path is denied"），
    /// 而且只在冲突那一瞬间发生——所以它不是"无条件原子替换"。不重试的话表现为
    /// **偶发的"保存失败"**（日志里只有一句 access denied，用户看到的是"我改了没保存"）。</para>
    ///
    /// <para>重试只针对这两类 IO 冲突，其它异常直接抛：不把真正的路径/权限错误也吞成"多试几次"。</para>
    /// </summary>
    private static void ReplaceWithRetry(string temp, string destination)
    {
        const int maxAttempts = 8;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       && attempt < maxAttempts - 1)
            {
                // 50/100/150/200ms：**读者不共享 Delete 时退避多久都没用**（那要看 ReadAllTextOrNull 的
                // FileShare 设置），这里只兜"刚好正在关闭"的那一瞬间。
                System.Threading.Thread.Sleep(50 * (attempt + 1));
            }
        }
    }

    /// <summary>
    /// 读文本；文件不存在或读取失败返回 null（调用方按"没有配置"处理）。
    ///
    /// <para><b>为什么不用 <c>File.ReadAllText</c></b>：它默认只共享 <c>FileShare.Read</c>，
    /// 而 <see cref="WriteAllText"/> 的替换需要 <c>DELETE</c> 权限 —— 只要有一个读者开着文件，
    /// 写入方的 <c>File.Move(overwrite)</c> 就会报 "Access to the path is denied"。
    /// 把读者改成 <c>ReadWrite | Delete</c> 后，读写可以真正并存（这是 Windows 的共享语义，
    /// 不是"绕过锁"）。</para>
    /// </summary>
    public static string? ReadAllTextOrNull(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }
}
