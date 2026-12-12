using Core.Helpers;
using Core.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Core.Services;

/// <summary>一条待办.刻意只有"内容 + 状态"——没有 id,优先级,负责人.</summary>
public sealed class TodoItem
{
    /// <summary>祈使句,一句话("生成登录用例"),不要写过程.</summary>
    [JsonPropertyName("content")]
    public string Content { get; set; } = "";

    /// <summary>pending | in_progress | completed,见 <see cref="TodoStatus"/>.</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = TodoStatus.Pending;
}

/// <summary>
/// 待办状态取值.
///
/// ★ 借鉴 DeepSeek Harness 的 <c>todo</c> 子系统(docs/subsystems/todo.zh.md):
/// 它刻意**只有三态,没有 id**,因为写入是"整表覆盖"(last-write-wins),
/// 条目不需要稳定身份.允许同时多条 <c>in_progress</c>(并行工作).
/// 这样做的收益是"模型不用维护 id 映射"——id 漂移是这类工具最常见的失败源.
/// </summary>
public static class TodoStatus
{
    public const string Pending = "pending";
    public const string InProgress = "in_progress";
    public const string Completed = "completed";

    public static bool IsValid(string? status) =>
        status is Pending or InProgress or Completed;
}

/// <summary>
/// 按会话持久化的待办表(一个会话一个 JSON 文件).
///
/// 为什么落盘而不是只放内存:待办的价值就是"跨轮,跨重启都还在".
/// 进程重启后模型还能读到上次没做完的步骤,用户也能看到进度.
/// </summary>
public sealed class AgentTodoStore
{
    /// <summary>单表上限.防模型一次塞几百条把上下文和 UI 都撑爆.</summary>
    public const int MaxItems = 50;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _rootDir;

    public AgentTodoStore(string? rootDir = null)
        => _rootDir = rootDir ?? System.IO.Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "todos");

    public string PathOf(string? sessionId)
    {
        var key = Sanitize(sessionId);
        return System.IO.Path.Combine(_rootDir, $"{key}.json");
    }

    /// <summary>读当前表.文件不存在或损坏一律返回空表(坏数据不杀进程).</summary>
    public List<TodoItem> Load(string? sessionId)
    {
        try
        {
            var path = PathOf(sessionId);
            if (!File.Exists(path)) return new List<TodoItem>();

            var json = File.ReadAllText(path, Encoding.UTF8);
            var items = JsonSerializer.Deserialize<List<TodoItem>>(json, JsonOptions);
            return items is null ? new List<TodoItem>() : Normalize(items);
        }
        catch
        {
            return new List<TodoItem>();
        }
    }

    /// <summary>落盘锁:同一进程里两处 Save(模型连续两次 UpdateTodo)会并发写同一个文件.</summary>
    private static readonly object Gate = new();

    public void Save(string? sessionId, IEnumerable<TodoItem> items)
    {
        var path = PathOf(sessionId);
        var json = JsonSerializer.Serialize(Normalize(items), JsonOptions);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);

        // ★★★ 2026-11-17:tmp + 原子替换.
        //   直接 File.WriteAllText 覆盖时,进程被杀会留下**半截 JSON**;
        //   而 Load 的约定是"坏数据不杀进程,返回空表"⇒ 用户的待办清单会**静默清空**
        //   (不是报错,是下次打开一条都没有).待办是模型跨轮次的目标载体,丢一次就白干.
        lock (Gate)
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
    }

    public void Clear(string? sessionId)
    {
        try
        {
            var path = PathOf(sessionId);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* 删不掉不影响使用:下次 Save 会覆盖 */ }
    }

    /// <summary>
    /// 解析模型给的 JSON 数组.**逐条校验**并返回可读错误——
    /// 一次性抛"格式错误"会让模型反复重试同一段 JSON,说清哪一条哪里不对才有用.
    /// </summary>
    public static bool TryParse(string? json, out List<TodoItem> items, out string error)
    {
        items = new List<TodoItem>();
        error = "";

        var text = (json ?? "").Trim();
        if (text.Length == 0)
        {
            error = "参数为空。传 [] 表示清空；传 JSON 数组表示整表覆盖。";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<TodoItem>>(text, JsonOptions);
            if (parsed is null)
            {
                error = "解析结果为空。需要形如 [{\"content\":\"…\",\"status\":\"pending\"}] 的 JSON 数组。";
                return false;
            }
            items = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"JSON 解析失败：{ex.Message}。需要形如 [{{\"content\":\"…\",\"status\":\"pending\"}}] 的数组。";
            return false;
        }
    }

    /// <summary>渲染成人/模型都能读的清单.状态用 ASCII 记号,避免方块字符在等宽字体里错位.</summary>
    public static string Render(IReadOnlyList<TodoItem> items)
    {
        if (items.Count == 0) return "（当前没有待办）";

        var done = items.Count(i => i.Status == TodoStatus.Completed);
        var doing = items.Count(i => i.Status == TodoStatus.InProgress);
        var sb = new StringBuilder();
        sb.AppendLine($"待办 {items.Count} 项：{doing} 进行中 / {items.Count - done - doing} 待办 / {done} 完成");

        for (int i = 0; i < items.Count; i++)
        {
            var mark = items[i].Status switch
            {
                TodoStatus.Completed => "[x]",
                TodoStatus.InProgress => "[~]",
                _ => "[ ]",
            };
            sb.AppendLine($"{i + 1}. {mark} {items[i].Content}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>规整:去空白,丢空条目,夹取数量,非法状态回落到 pending.</summary>
    private static List<TodoItem> Normalize(IEnumerable<TodoItem> items)
    {
        var list = new List<TodoItem>();
        foreach (var item in items)
        {
            var content = (item?.Content ?? "").Trim();
            if (content.Length == 0) continue;

            list.Add(new TodoItem
            {
                Content = content,
                Status = TodoStatus.IsValid(item!.Status) ? item.Status : TodoStatus.Pending,
            });

            if (list.Count >= MaxItems) break;
        }
        return list;
    }

    /// <summary>会话 id → 安全文件名.只留字母数字与 -_,其余替换,避免路径穿越.</summary>
    private static string Sanitize(string? sessionId)
    {
        var raw = (sessionId ?? "").Trim();
        if (raw.Length == 0) return "default";

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');

        var name = sb.ToString();
        return name.Length > 64 ? name[..64] : name;
    }
}
