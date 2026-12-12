using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Core.Helpers;

/// <summary>
/// 一份数据的版本戳：**读的时候拿到，写回之前比对**（2026-12-02，审计 P1-2 的后半条）。
///
/// <para><b>解决什么</b>：同一份状态会被多个来源写——桌面端与 Web 宿主是两个进程，
/// 共用同一个数据根；同一进程里还可能有子 Agent、后台作业、多个会话。它们都是
/// "读一份 → 干活（可能几分钟）→ 整份写回"。中间的写入会被最后那个写回**静默抹掉**，
/// 用户看到的是"我刚才明明标了完成，怎么又变回待办了"。</para>
///
/// <para><b>为什么两个字段都要</b>（这也是审计原文写 <c>observedAt/version</c> 的原因）：</para>
/// <para>1. <see cref="Revision"/> 是**权威**判据：每次成功写 +1。计数器能分辨"同一毫秒里的两次写"，
///    这是时间戳做不到的。</para>
/// <para>2. <see cref="At"/> 是**退化**判据：老版本写的文件没有 <c>revision</c>，
///    被外部工具改过的文件也可能没有。这时只能比时间（磁盘上的那份是什么时候写的
///    vs 我是什么时候读的）。只有计数器没有时间，遇到"文件被整份替换/恢复备份"就再也对不上；
///    只有时间没有计数器，同一毫秒的两次写会被当成同一次。</para>
///
/// <para><b>不要用它做"谁更新"的业务判断</b>：它只回答"我读到的那份还是不是最新的"。</para>
/// </summary>
public readonly record struct VersionStamp(long Revision, DateTime At)
{
    /// <summary>没有基线（"我读的时候它还不存在"）。</summary>
    public static readonly VersionStamp None = new(0, default);

    /// <summary>没有计数器（老文件 / 外部写入）。</summary>
    public bool HasRevision => Revision > 0;

    public override string ToString() =>
        Revision > 0 ? $"r{Revision}@{At:HH:mm:ss.fff}" : $"r-legacy@{At:HH:mm:ss.fff}";
}

/// <summary>一次带版本比对的写回结果。</summary>
public enum WriteOutcome
{
    /// <summary>写进去了（磁盘上的版本已 +1）。</summary>
    Written,

    /// <summary>
    /// 磁盘上那一份已经被别人改过 / 格式不认识 ⇒ **一个字都没写**。
    /// 调用方的正确反应是"重读再决定"，而不是"再写一次"。
    /// </summary>
    Conflict,

    /// <summary>文件没了（任务被删、会话被清）⇒ 调用方按"目标已不存在"处理。</summary>
    Missing,

    /// <summary>IO 失败 / 锁等不到。调用方按"这次没写成"处理，可以重试。</summary>
    Failed,
}

/// <summary>能被 <see cref="VersionedFile"/> 版本化写回的数据形态。</summary>
public interface IVersionedDocument
{
    /// <summary>单调递增的修订号（写一次 +1）。</summary>
    long Revision { get; set; }

    /// <summary>这一版是基于"什么时候读到的那份快照"写出来的（排障用）。</summary>
    DateTime? ObservedAt { get; set; }

    /// <summary>这一版是什么时候写下的。</summary>
    DateTime UpdatedAt { get; }
}

/// <summary>
/// 带版本比对的整份写回（compare-and-swap）。
///
/// <para><b>为什么不能只"原子替换"</b>：原子只保证"不会读到半截 JSON"，
/// 完全不保证"不会覆盖别人刚写进去的东西"。两个写者各自原子地写，最后仍然是后写的赢。</para>
///
/// <para><b>为什么还要文件锁</b>：CAS 的"读当前版本 → 比 → 写"这三步必须互斥，
/// 否则两个进程可能同时读到 <c>revision=3</c>、同时写出 <c>revision=4</c> 的两份不同内容，
/// 之后谁也对不上——这种"看似成功的丢更新"比直接失败难查得多。锁用
/// <c>FileShare.None</c> 打开一个 <c>.lock</c> 文件：Windows 上是真正的互斥，
/// 持有者崩溃时句柄由系统关闭（不会留下死锁）。</para>
///
/// <para><b>拿不到锁时不做"尽力而为"</b>：等不到就返回 <see cref="WriteOutcome.Failed"/>，
/// 让调用方自己决定重试还是放弃。悄悄绕过版本检查写进去，等于这个机制不存在。</para>
/// </summary>
public static class VersionedFile
{
    /// <summary>读-比-写期间持锁的最长等待。</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(3);

    public static VersionStamp StampOf(IVersionedDocument doc) => new(doc.Revision, doc.UpdatedAt);

    /// <summary>
    /// 我读到的基线还能不能写回。<c>exists</c> ＝ 磁盘上现在有没有这份文件。
    ///
    /// <para>规则只有三条，按优先级：</para>
    /// <para>1. 磁盘上还没有这份文件 ⇒ 只有"新建"基线（<see cref="VersionStamp.None"/>）能写。</para>
    /// <para>2. 两边都有计数器 ⇒ **必须相等**（时间戳不参与：它分辨不了同一毫秒里的两次写）。</para>
    /// <para>3. 任一侧没有计数器（老文件 / 外部写入）⇒ 比时间：磁盘上那一版写下的时间晚于
    ///    我读到的时间，就说明中间有人写过。</para>
    /// </summary>
    public static bool Accepts(VersionStamp current, VersionStamp expected, bool exists)
    {
        if (!exists) return !expected.HasRevision;          // 新建：基线必须就是"它还不存在"

        if (current.HasRevision && expected.HasRevision)
            return current.Revision == expected.Revision;

        // 基线连"什么时候读的"都没有 ⇒ 无从判断，宁可不写（fail-closed）。
        // 这一步同时挡住了"拿 VersionStamp.None 去覆盖一个已经存在的文件"。
        if (expected.At == default) return false;

        return current.At <= expected.At;
    }

    /// <summary>
    /// 整份写回：比版本 → 盖修订号 → 原子替换。**不满足条件时磁盘上一个字节都不动。**
    /// </summary>
    public static WriteOutcome Write<T>(
        string path, T doc, VersionStamp expected, JsonSerializerOptions json)
        where T : class, IVersionedDocument
    {
        if (doc is null || string.IsNullOrWhiteSpace(path)) return WriteOutcome.Failed;

        FileStream? guard = null;
        try
        {
            var full = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            guard = Acquire(full + ".lock", LockTimeout);
            if (guard is null) return WriteOutcome.Failed;

            var text = AtomicFile.ReadAllTextOrNull(full);
            var current = new VersionStamp(0, default);

            if (text is not null)
            {
                var onDisk = TryDeserialize<T>(text, json);
                // 读不懂 ⇒ 不覆盖。可能是一份更新的格式，也可能是别人正在写的东西；
                // 无论哪种，"猜着写过去"都是在删数据。
                if (onDisk is null) return WriteOutcome.Conflict;
                current = StampOf(onDisk);
            }
            else if (expected.HasRevision)
            {
                // 我读到过这一版，现在文件没了 ⇒ 被删了（会话删除 / 过期清理）
                return WriteOutcome.Missing;
            }

            if (!Accepts(current, expected, exists: text is not null)) return WriteOutcome.Conflict;

            doc.Revision = current.Revision + 1;
            AtomicFile.WriteAllText(full, JsonSerializer.Serialize(doc, json));
            return WriteOutcome.Written;
        }
        catch
        {
            return WriteOutcome.Failed;
        }
        finally
        {
            guard?.Dispose();
        }
    }

    /// <summary>读一份带版本的 JSON；不存在或读不懂都返回 null（绝不抛）。</summary>
    public static T? TryRead<T>(string path, JsonSerializerOptions json) where T : class
    {
        var text = AtomicFile.ReadAllTextOrNull(path);
        return string.IsNullOrWhiteSpace(text) ? null : TryDeserialize<T>(text, json);
    }

    private static T? TryDeserialize<T>(string text, JsonSerializerOptions json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(text, json); }
        catch { return null; }
    }

    /// <summary>
    /// 用 <c>FileShare.None</c> 争一个"互斥文件"；等不到返回 null。
    ///
    /// <para>★ 2026-12-02：从 <c>private</c> 放成 <c>internal</c>，给需要"读-改-写"而不是
    /// "整份替换"的调用方用（<see cref="Core.Services.PendingQueueStore"/> 要按条目增删，
    /// 必须在锁里读到**当前**内容再改）。锁的语义不变：拿不到就返回 null，调用方放弃。</para>
    /// </summary>
    internal static FileStream? Acquire(string lockPath, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                // 被别的进程/线程占着：退 15ms 再试（临界区只有一次读 + 一次写，很短）
            }
            catch (UnauthorizedAccessException)
            {
                // 权限问题退避也没用，但可能是杀软短暂持有 ⇒ 与 IOException 同样处理，超时后放弃
            }

            if (DateTime.UtcNow >= deadline) return null;
            Thread.Sleep(15);
        }
    }
}

/// <summary>
/// 一个进程的身份：pid + 启动时间（2026-12-02）。
///
/// <para><b>为什么不能只看 pid</b>：pid 会被复用。崩溃后重启的新进程可能拿到同一个 pid，
/// 于是"上次那个写者还活着"这个判断就错了，任务账永远不会被判成 <c>Interrupted</c>。
/// 加上启动时间才能区分"同一个 pid 的另一个进程"。</para>
/// </summary>
public sealed record ProcessIdentity(
    [property: System.Text.Json.Serialization.JsonPropertyName("pid")] int Pid,
    [property: System.Text.Json.Serialization.JsonPropertyName("startedAt")] DateTime StartedAt)
{
    /// <summary>本进程（首次访问时抓取并缓存）。</summary>
    public static ProcessIdentity Current { get; } = CaptureSelf();

    /// <summary>这个身份对应的进程现在还在不在（同 pid 但启动时间不同 ⇒ 已经换人了）。</summary>
    public static bool IsAlive(ProcessIdentity? identity)
    {
        if (identity is null || identity.Pid <= 0) return false;

        var me = Current;
        if (identity.Pid == me.Pid)
            return Math.Abs((identity.StartedAt - me.StartedAt).TotalSeconds) < 2;

        try
        {
            using var process = Process.GetProcessById(identity.Pid);

            // ★ 两个"读不到"要分开处理：pid 存在但状态读不到（权限/跨会话）时**按活着算**，
            //   因为另一侧的代价是"把人家正在跑的任务判成中断"（模型会把副作用重做一遍）。
            try { if (process.HasExited) return false; }
            catch { return true; }

            try { return Math.Abs((process.StartTime - identity.StartedAt).TotalSeconds) < 2; }
            catch { return true; }
        }
        catch
        {
            return false;   // 没有这个 pid（或已退出）
        }
    }

    private static ProcessIdentity CaptureSelf()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return new ProcessIdentity(process.Id, process.StartTime);
        }
        catch
        {
            return new ProcessIdentity(Environment.ProcessId, DateTime.Now);
        }
    }
}
