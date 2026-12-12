using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Core.Models;

/// <summary>
/// 误报清单的落盘（2026-11-19）。
///
/// <para><b>为什么不用 ConfigModel</b>：这是安全模块的运行台账，条数会随现场积累增长，
/// 混进主配置会让"保存配置"变成一次误报清单的全量重写；也让配置文件更难手改。
/// 单独一个 JSON，坏了只影响这一块。</para>
///
/// <para><b>写入必须原子</b>：`tmp + File.Move(overwrite)`。直接覆盖写时若进程在写一半退出，
/// 留下的是半截 JSON —— 下次启动读失败，误报清单整体失效，而"失效"的表现是
/// **数字变多**（误报重新被计入），没人会想到是文件损坏。</para>
/// </summary>
public sealed class FalsePositiveStore
{
    /// <summary>测试用：改掉落盘目录。</summary>
    public static string? RootOverride { get; set; }

    private static string Root => RootOverride ?? Path.Combine(
        Core.Services.DataRoot.Resolve(), "logs", "security");

    private static string FilePath => Path.Combine(Root, "false-positives.json");

    private readonly object _sync = new();
    private List<string>? _cache;

    /// <summary>最近一次落盘失败的原因（成功则为空）。调用方负责写日志 —— Core 不认识 Shared 的 LogService。</summary>
    public string LastError { get; private set; } = "";

    /// <summary>当前清单（副本，调用方改动不会影响缓存）。</summary>
    public IReadOnlyList<string> All()
    {
        lock (_sync)
        {
            _cache ??= Load();
            return _cache.ToList();
        }
    }

    /// <summary>加入一条；返回 null 表示成功，否则返回拒绝原因。</summary>
    public string? Add(string? name)
    {
        lock (_sync)
        {
            _cache ??= Load();

            string? error = SecurityFalsePositives.ValidateForAdd(_cache, name);
            if (error is not null) return error;

            _cache.Add(SecurityFalsePositives.Normalize(name));
            Save(_cache);
            return null;
        }
    }

    /// <summary>移除一条（名称精确、忽略大小写）；返回是否真的删掉了。</summary>
    public bool Remove(string? name)
    {
        lock (_sync)
        {
            _cache ??= Load();
            string key = SecurityFalsePositives.Normalize(name);
            if (key.Length == 0) return false;

            int removed = _cache.RemoveAll(e =>
                string.Equals(e, key, StringComparison.OrdinalIgnoreCase));

            if (removed > 0) Save(_cache);
            return removed > 0;
        }
    }

    /// <summary>整表替换（导入用），自动去空去重。</summary>
    public int ReplaceAll(IEnumerable<string>? names)
    {
        lock (_sync)
        {
            var next = (names ?? [])
                .Select(SecurityFalsePositives.Normalize)
                .Where(n => n.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            _cache = next;
            Save(next);
            return next.Count;
        }
    }

    private static List<string> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];

            string json = File.ReadAllText(FilePath);
            var list = JsonSerializer.Deserialize<List<string>>(json);
            return (list ?? [])
                .Select(SecurityFalsePositives.Normalize)
                .Where(n => n.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            // 读坏不抛：少一层误报过滤比"安全页打不开"好。但把它挪走，别让下次写入覆盖证据。
            try
            {
                if (File.Exists(FilePath))
                    File.Move(FilePath, FilePath + ".bad-" + DateTime.Now.ToString("yyyyMMddHHmmss"), true);
            }
            catch { }
            return [];
        }
    }

    private void Save(List<string> names)
    {
        try
        {
            Directory.CreateDirectory(Root);

            string json = JsonSerializer.Serialize(names,
                new JsonSerializerOptions { WriteIndented = true });

            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
            LastError = "";
        }
        catch (Exception ex)
        {
            LastError = ex.Message;   // 由 Tools 层读出来写日志
        }
    }
}
