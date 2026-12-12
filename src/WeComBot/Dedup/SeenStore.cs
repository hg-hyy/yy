using System.Text.Json;
using Core.Helpers;

namespace WeComBot.Dedup;

/// <summary>
/// 消息幂等：<c>msgid</c> 只处理一次。
///
/// <para><b>为什么必须做</b>：官方文档明确写 <c>body.msgid</c> "用于事件排重"，
/// 且企微在超时/网络抖动时会**重投**。没有幂等时，一条"删除文件"的指令可能被执行三次。</para>
///
/// <para><b>为什么用 JSON 而不是 SQLite</b>：窗口只有 7 天，一个群每天几百条 ⇒ 几千到几万条，
/// 一个 JSON 文件（几百 KB）完全够。项目里 SQLite 走的是 raw <c>SQLitePCLRaw</c>（要处理
/// 原生库 glibc 版本），为一张临时表引这套依赖不划算。**量级上去再换**（接口不变）。</para>
///
/// <para><b>为什么每次插入都落盘</b>：进程崩了丢幂等记录 = 重启后重投的消息被二次执行。
/// 一条消息一次 AtomicFile 写（几十 KB）在这个量级可以接受；真成瓶颈再改批量。</para>
/// </summary>
public sealed class SeenStore
{
    /// <summary>保留窗口。官方重投一般发生在分钟级，7 天是宽松上限。</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private readonly object _gate = new();
    private readonly Dictionary<string, long> _seen = new(StringComparer.Ordinal);
    private readonly string? _path;

    /// <param name="path">落盘路径；null = 纯内存（单测用）。</param>
    public SeenStore(string? path)
    {
        _path = path;
        Load();
    }

    /// <summary>当前记录数（诊断用）。</summary>
    public int Count { get { lock (_gate) return _seen.Count; } }

    /// <summary>
    /// 首次见到返回 true（调用方继续处理）；重复返回 false（**直接丢弃，不要回话**）。
    /// <para>重复消息连"收到"都不该回：用户会看到两条一样的回答。</para>
    /// </summary>
    public bool TryRemember(string msgId, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(msgId)) return false;   // 没有幂等键 ⇒ 不敢处理

        lock (_gate)
        {
            if (_seen.ContainsKey(msgId)) return false;

            _seen[msgId] = now.ToUnixTimeMilliseconds();
            Prune(now);
            Save();
            return true;
        }
    }

    /// <summary>清掉过期记录（按保留窗口）。</summary>
    private void Prune(DateTimeOffset now)
    {
        var cutoff = now.Subtract(Retention).ToUnixTimeMilliseconds();
        if (_seen.Count < 64) return;   // 少的时候不值得每次全扫

        var dead = _seen.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList();
        foreach (var key in dead) _seen.Remove(key);
    }

    private void Load()
    {
        if (_path is null) return;
        try
        {
            var json = AtomicFile.ReadAllTextOrNull(_path);
            if (string.IsNullOrWhiteSpace(json)) return;

            var doc = JsonSerializer.Deserialize<Dictionary<string, long>>(json);
            if (doc is null) return;

            var cutoff = DateTimeOffset.UtcNow.Subtract(Retention).ToUnixTimeMilliseconds();
            foreach (var (key, at) in doc)
                if (at >= cutoff) _seen[key] = at;
        }
        catch
        {
            // 坏文件就当空的：丢幂等记录只会导致"可能重复回复一次"，不该让网关起不来
        }
    }

    private void Save()
    {
        if (_path is null) return;
        try
        {
            var json = JsonSerializer.Serialize(_seen);
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            AtomicFile.WriteAllText(_path, json);
        }
        catch
        {
            // 落盘失败不阻断处理：内存里仍有效，只是重启后会丢窗口
        }
    }
}
