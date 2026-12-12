using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Helpers;

namespace Core.Services;

/// <summary>一条待发送消息的落盘形态（2026-11-29，durable inbox）。</summary>
/// <remarks>
/// ★ 2026-12-02：字段名统一成 camelCase（与任务账一致）。读的一侧开了
/// <c>PropertyNameCaseInsensitive</c>，所以老文件里的 <c>Id/Text/IsNotice/At</c> 照样读得出来。
/// </remarks>
public sealed record PendingMessage(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("isNotice")] bool IsNotice,
    [property: JsonPropertyName("at")] DateTimeOffset At);

/// <summary>
/// 待发送队列的持久化（<c>&lt;数据根&gt;/pending-queue/&lt;session&gt;.json</c>）。
///
/// <para><b>解决什么</b>：排队消息原先只活在内存 <c>ObservableCollection</c> 里，
/// 关一次程序（或切换会话、崩溃重启）就全丢。用户辛苦排了 5 条"等 AI 答完再发"的任务，
/// 重启后一条不剩，而且**没有任何提示**——他不会怀疑是程序丢的，只会以为自己没排上。</para>
///
/// <para><b>三条取舍</b>：</para>
/// <para>1. <b>空队列就删文件</b>：留一个 <c>[]</c> 只会让"有哪些会话还在排队"没法一眼看出。</para>
/// <para>2. <b>坏文件返回空、绝不抛</b>：队列是辅助状态，读坏了最多"这次没恢复"，</para>
/// <para>   不能把整个聊天面板的构造炸掉。</para>
/// <para>3. <b>走 AtomicFile</b>：队列变化很频繁（每条进出都写），裸写遇到并发/崩溃会留下半截 JSON。</para>
///
/// <para><b>★ 2026-12-02：从"整份快照"改成"按条目增量"</b>（交接文档 §四 的最后一条）。
/// 桌面端与 Web 宿主是两个进程、共用同一个数据根：两边各自"读一份 → 改内存 → 整份写回"，
/// 后写的把先写的**整份**覆盖掉——用户看到"我明明排了两条，怎么只剩一条"。
/// 现在：</para>
/// <para>· 文件带 <c>revision/observedAt/updatedAt</c>（与任务账同一套 <see cref="VersionStamp"/> 口径）；</para>
/// <para>· 读-改-写整段在 <c>&lt;file&gt;.lock</c>（<c>FileShare.None</c>）里做，跨进程互斥；
/// 只"原子替换"挡不住"两个进程同时读到 r3、都写 r4"这种看似成功的丢更新。</para>
/// <para>· <see cref="Sync"/> 只做**增量**：文件里没有的 id 才追加；只删"本进程上次写盘时知道、
/// 这次内存里没有"的 id —— 别的进程新排进来的条目不在我的已知集合里，删不到它。</para>
/// </summary>
public static class PendingQueueStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // 老文件是 PascalCase（Id/Text/…），新文件写 camelCase：读的时候两种都认
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// 本进程对每个会话队列的"已知集合"：上次成功读/写时那份文件的 id 集合。
    ///
    /// <para>为什么必须有它：<see cref="Sync"/> 拿到的是"本进程内存里的队列"，
    /// 单看这份列表分不清"这条是我删的"还是"这条是别的进程刚加的、我这份还没刷新"。
    /// 只有跟"我上次确实见过哪些 id"比对，才能既不丢别人的新增、也不复活自己删掉的。</para>
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> Known = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object KnownGate = new();

    /// <summary>队列目录（跟随 <c>--data-root</c>）。</summary>
    public static string DirectoryOf() => Path.Combine(DataRoot.Resolve(), "pending-queue");

    /// <summary>会话 key → 文件名（只留字母数字与 <c>-_</c>，其余替成 <c>_</c>；空 ⇒ <c>default</c>）。</summary>
    private static string NormalizeKey(string? sessionKey)
    {
        var raw = (sessionKey ?? "").Trim();
        if (raw.Length == 0) raw = "default";

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');

        var name = sb.ToString();
        if (name.Length > 64) name = name[..64];
        return name;
    }

    private static string PathOf(string key) => Path.Combine(DirectoryOf(), key + ".json");

    /// <summary>
    /// 保存队列（<b>兼容旧调用名，语义已改成增量同步</b>，见 <see cref="Sync"/>）。
    ///
    /// <para>旧语义是"整份替换"：调用方给什么就写什么。跨进程同时排队时那就是丢数据。
    /// 保留这个名字是为了调用点不用全改，但**不再整份覆盖**。</para>
    /// </summary>
    public static void Save(string? sessionKey, IEnumerable<PendingMessage> items)
        => Sync(sessionKey, items);

    /// <summary>
    /// 按条目增量同步本进程内存里的队列。失败静默（内存里那份仍然可用）。
    ///
    /// <para>只做两件事：① 文件里没有的 id 追加；② 本进程上次见过、这次没有的 id 删除。</para>
    /// </summary>
    public static void Sync(string? sessionKey, IEnumerable<PendingMessage> items)
    {
        var key = NormalizeKey(sessionKey);
        var mine = (items ?? []).Where(IsUsable).ToList();
        var mineIds = mine.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);

        HashSet<string> known;
        lock (KnownGate)
        {
            if (!Known.TryGetValue(key, out var found)) found = new HashSet<string>(StringComparer.Ordinal);
            known = found;
        }

        var written = Mutate(key, doc =>
        {
            var present = doc.Items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);

            // ① 只加"文件里还没有的"（重复调用不会长出第二条）
            foreach (var item in mine)
                if (present.Add(item.Id)) doc.Items.Add(item);

            // ② 只删"我上次确实见过、这次内存里没有的"
            var drop = doc.Items
                .Where(i => known.Contains(i.Id) && !mineIds.Contains(i.Id))
                .Select(i => i.Id)
                .ToHashSet(StringComparer.Ordinal);

            if (drop.Count > 0) doc.Items.RemoveAll(i => drop.Contains(i.Id));
        });

        // 写盘成功才更新"已知集合"：失败时保留旧集合，下一次 Sync 会重放这次的新增/删除
        if (written) lock (KnownGate) Known[key] = mineIds;
    }

    /// <summary>追加一条（已存在同 id 则不重复加）。返回是否真的落盘成功。</summary>
    public static bool Append(string? sessionKey, PendingMessage item)
    {
        if (!IsUsable(item)) return false;

        var key = NormalizeKey(sessionKey);
        var written = Mutate(key, doc =>
        {
            if (doc.Items.All(i => i.Id != item.Id)) doc.Items.Add(item);
        });

        if (written)
        {
            lock (KnownGate)
            {
                if (!Known.TryGetValue(key, out var set)) Known[key] = set = new(StringComparer.Ordinal);
                set.Add(item.Id);
            }
        }
        return written;
    }

    /// <summary>按 id 删除一条（消息已发出 / 用户点了删除）。返回是否真的落盘成功。</summary>
    public static bool Remove(string? sessionKey, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        var key = NormalizeKey(sessionKey);
        var written = Mutate(key, doc => doc.Items.RemoveAll(i => i.Id == id));

        if (written)
            lock (KnownGate)
                if (Known.TryGetValue(key, out var set)) set.Remove(id);

        return written;
    }

    /// <summary>读回队列。文件不存在/损坏都返回空——**绝不抛**。</summary>
    public static IReadOnlyList<PendingMessage> Load(string? sessionKey)
    {
        var key = NormalizeKey(sessionKey);
        try
        {
            var list = ReadDocument(PathOf(key)).Items.Where(IsUsable).ToList();

            // ★ 读到的就是"我现在见过哪些"：之后用户删其中一条，Sync 才知道该删
            lock (KnownGate) Known[key] = list.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            return list;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>清空（队列清空 / 会话删除）。</summary>
    public static void Clear(string? sessionKey)
    {
        var key = NormalizeKey(sessionKey);
        var path = PathOf(key);
        var lockPath = path + ".lock";
        FileStream? guard = null;
        try
        {
            guard = VersionedFile.Acquire(lockPath, VersionedFile.LockTimeout);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
        finally
        {
            guard?.Dispose();
            TryDeleteLock(lockPath);
            lock (KnownGate) Known.Remove(key);
        }
    }

    // ── 内部 ────────────────────────────────────────────────────────────────

    private static bool IsUsable(PendingMessage? m)
        => m is not null && !string.IsNullOrWhiteSpace(m.Id) && !string.IsNullOrWhiteSpace(m.Text);

    /// <summary>
    /// 一次"加锁 → 读 → 改 → 原子写"。
    ///
    /// <para>★ 为什么锁必须包住**读**：CAS 的读-比-写三步不互斥时，两个进程可以同时读到
    /// <c>r3</c>、各自写出 <c>r4</c> 的两份不同内容——两份都"写成功了"，后一份把前一份抹掉，
    /// 日志里一点异常都没有。这种丢更新比直接失败难查得多。</para>
    /// </summary>
    private static bool Mutate(string key, Action<QueueDocument> change)
    {
        var path = PathOf(key);
        var lockPath = path + ".lock";
        FileStream? guard = null;
        var removed = false;
        try
        {
            Directory.CreateDirectory(DirectoryOf());

            guard = VersionedFile.Acquire(lockPath, VersionedFile.LockTimeout);
            if (guard is null) return false;    // 等不到锁就放弃（不做"尽力而为"的裸写）

            var readAt = DateTime.Now;
            var doc = ReadDocument(path);
            change(doc);

            doc.Items = doc.Items.Where(IsUsable).ToList();

            if (doc.Items.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                removed = true;
                return true;
            }

            doc.Revision += 1;
            doc.ObservedAt = readAt;
            doc.UpdatedAt = DateTime.Now;
            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(doc, Json));
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            guard?.Dispose();
            // 空队列把锁文件一起收掉：留着 0 字节的 <session>.json.lock，
            // "哪些会话还在排队"就看不出来了（删不掉说明别人正持有，下次再收）
            if (removed) TryDeleteLock(lockPath);
        }
    }

    /// <summary>尽力删掉锁文件（别的进程正持有 ⇒ 删不掉，正常）。</summary>
    private static void TryDeleteLock(string lockPath)
    {
        try { if (File.Exists(lockPath)) File.Delete(lockPath); } catch { }
    }

    /// <summary>读一份队列文件，兼容老格式（裸数组，没有 revision）。坏文件当空，绝不抛。</summary>
    private static QueueDocument ReadDocument(string path)
    {
        var text = AtomicFile.ReadAllTextOrNull(path);
        if (string.IsNullOrWhiteSpace(text)) return new QueueDocument();

        try
        {
            if (text.TrimStart().StartsWith('['))
            {
                // 老格式：裸数组。没有计数器 ⇒ Revision=0，下次写自然升到 1。
                var legacy = JsonSerializer.Deserialize<List<PendingMessage>>(text, Json) ?? [];
                return new QueueDocument { Revision = 0, Items = legacy };
            }

            return JsonSerializer.Deserialize<QueueDocument>(text, Json) ?? new QueueDocument();
        }
        catch
        {
            // 读坏了当空：队列是辅助状态，不能把面板构造炸掉。下次写会把它换成合法内容。
            return new QueueDocument();
        }
    }

    /// <summary>落盘形态：<c>{ revision, observedAt, updatedAt, items[] }</c>。</summary>
    private sealed class QueueDocument : IVersionedDocument
    {
        [JsonPropertyName("revision")] public long Revision { get; set; }
        [JsonPropertyName("observedAt")] public DateTime? ObservedAt { get; set; }
        [JsonPropertyName("updatedAt")] public DateTime UpdatedAt { get; set; }
        [JsonPropertyName("items")] public List<PendingMessage> Items { get; set; } = [];
    }
}
