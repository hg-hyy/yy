using System.Security.Cryptography;
using System.Text;
using Core.Models;
using Newtonsoft.Json;

namespace Core.Reporting;

/// <summary>
/// ★ AI 自愈**固化路径的跨轮持久化**（2026-10-29）。
///
/// 背景：固化的价值在于"下次不用再踩同一个坑"，但旧实现只存在 `TestProvider.RepairCache`
///   这一轮的对象里 → 进程一退出就丢，每轮都要重新让 AI 自愈一遍（实测一轮里 AI 自愈
///   还要等模型响应，代价很高）。
///
/// 关键约束：**按站点分键**。同一套工具在 A 系统上的修复路径（例如某个下拉要"点开再点"）
///   未必适用于 B 系统；不隔离就会把错误的固化路径套到另一个系统上。
/// </summary>
public static class RepairCacheStore
{
    public const string FolderName = "repair-cache";

    /// <summary>
    /// ★ A5：同一条固化路径**连续失败**到这个次数就作废。
    /// 背景：站点改版后旧路径会一直失效，但旧实现只要命中就无限重放 →
    /// 每轮都白跑 3 次重试，错误还会被"固化"的假象掩盖。取 3 与 SuccessCount 的固化门槛对称。
    /// </summary>
    public const int MaxConsecutiveFailures = 3;

    /// <summary>站点键：scheme+host+port（同一套系统的不同页面共用一份固化）。</summary>
    public static string SiteKeyOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "default";
        try
        {
            var u = new Uri(url);
            return $"{u.Scheme}://{u.Host}:{u.Port}".ToLowerInvariant();
        }
        catch
        {
            return url.Trim().ToLowerInvariant();
        }
    }

    private static string FileOf(string dir, string siteKey)
        => Path.Combine(dir, FolderName, SafeFileName(siteKey) + ".json");

    private static string SafeFileName(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s) sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        return sb.ToString();
    }

    /// <summary>读取某站点的固化缓存（不存在返回空）。</summary>
    public static Dictionary<string, RepairCacheEntry> Load(string dir, string siteKey)
    {
        var result = new Dictionary<string, RepairCacheEntry>();
        try
        {
            string file = FileOf(dir, siteKey);
            if (!File.Exists(file)) return result;

            var json = File.ReadAllText(file);
            var map = JsonConvert.DeserializeObject<Dictionary<string, RepairCacheEntry>>(json);
            if (map == null) return result;

            foreach (var kv in map)
            {
                // 固化的前提是"真实动作调用"，占位符一律丢弃
                if (string.IsNullOrEmpty(kv.Value?.RepairedToolName)) continue;
                if (kv.Value.RepairedToolName.StartsWith("[") || kv.Value.RepairedToolArgs == "{}")
                    continue;
                // ★ A5：连续失败到阈值的不再加载（已作废，等下次 AI 重新学一条）
                if (kv.Value.FailureCount >= MaxConsecutiveFailures) continue;
                result[kv.Key] = kv.Value;
            }
            return result;
        }
        catch { return result; }
    }

    /// <summary>保存某站点的固化缓存（原子写：先写临时文件再替换）。</summary>
    public static void Save(string dir, string siteKey, Dictionary<string, RepairCacheEntry> cache)
    {
        if (cache == null || cache.Count == 0) return;
        try
        {
            var file = FileOf(dir, siteKey);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);

            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(cache, Formatting.Indented), new UTF8Encoding(false));
            File.Copy(tmp, file, true);
            File.Delete(tmp);
        }
        catch { /* 持久化失败不影响本轮执行 */ }
    }

    /// <summary>
    /// ★ A5：记一次"重放固化路径失败"。返回 true 表示**已作废**（调用方应告警/清理）。
    /// </summary>
    public static bool NoteFailure(Dictionary<string, RepairCacheEntry> cache, string key)
    {
        if (cache == null || string.IsNullOrEmpty(key)) return false;
        if (!cache.TryGetValue(key, out var entry) || entry == null) return false;

        entry.FailureCount++;
        entry.LastFailedAt = DateTime.Now;

        if (entry.FailureCount < MaxConsecutiveFailures) return false;

        cache.Remove(key);
        return true;
    }

    /// <summary>★ A5：重放成功 → 清零失败计数（连续失败才作废，偶发失败不算）。</summary>
    public static void NoteSuccess(Dictionary<string, RepairCacheEntry> cache, string key)
    {
        if (cache == null || string.IsNullOrEmpty(key)) return;
        if (cache.TryGetValue(key, out var entry) && entry != null && entry.FailureCount > 0)
            entry.FailureCount = 0;
    }

    /// <summary>把持久化缓存合并进本轮缓存（已存在的本轮条目优先）。</summary>
    public static int MergeInto(Dictionary<string, RepairCacheEntry> target,
                                 Dictionary<string, RepairCacheEntry> persisted)
    {
        int added = 0;
        foreach (var kv in persisted)
        {
            if (target.ContainsKey(kv.Key)) continue;
            target[kv.Key] = kv.Value;
            added++;
        }
        return added;
    }
}
