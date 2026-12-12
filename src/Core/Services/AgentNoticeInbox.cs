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

/// <summary>
/// 一条"后台完成通知".与 <c>Core.Models.AgentNotice</c>(本轮结局提示条)不是一回事:
/// 那个活在一次 run 内,这个要跨越 run 的边界——任务跑完时那一轮可能早结束了.
/// </summary>
public sealed class AgentInboxNotice
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("sessionId")] public string? SessionId { get; set; }
    /// <summary>来源分类:bgjob / subagent / …(只用于展示与过滤).</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "bgjob";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    /// <summary>摘要正文.**不是**完整结果——完整结果在作业的结果文件里,这里是给模型看的那一段.</summary>
    [JsonPropertyName("body")] public string Body { get; set; } = "";
    /// <summary>是否值得把 agent 叫醒(读一次文件这种事不值).</summary>
    [JsonPropertyName("wake")] public bool Wake { get; set; }
    [JsonPropertyName("createdAt")] public DateTime CreatedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// 跨轮次的通知收件箱(append-only jsonl + 一个 ack 文件).
///
/// <para><b>为什么需要它</b>:后台任务跑完时,发起它的那一轮往往已经结束了.
/// 直接往 UI 插一条消息只能让**人**知道;agent 要等用户下次说话才可能看到,
/// 若用户一直不说话,结果就相当于丢了.而"完成后通知 agent"恰恰要求它活着.</para>
///
/// <para><b>为什么落盘而不是内存队列</b>:进程重启(升级,崩溃,用户关掉再开)会清空内存,
/// 而任务可能在外面的 shell/rg 进程里正常跑完——结果没有理由跟着内存一起消失.</para>
///
/// <para><b>为什么是"至少一次"</b>:先投递再 ack.宁可同一条通知被投两遍(模型看得出一句话重复),
/// 也不能出现"ack 写了但那一轮崩了"⇒ 通知永久丢失.丢结果的代价远大于重复一句摘要.</para>
/// </summary>
public static class AgentNoticeInbox
{
    /// <summary>单条摘要上限.**刻意压得比搜索结果短**:通知是"把 agent 叫回来"的钩子,不是结果本身.</summary>
    public const int MaxBodyChars = 1200;

    private static readonly object Gate = new();

    private static string DirOf(string? rootDir)
        => rootDir ?? Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "notices");

    /// <summary>会话 id 直接当文件名会踩非法字符(Windows 还禁 CON/NUL),统一哈希化.</summary>
    /// <para>★ 2026-11-17:公开成 <see cref="PartitionKey"/>——结果文件按会话分目录时要用**同一套**
    /// 规则,各写一份迟早不一致(同一条通知与它的结果文件落到两个目录,模型按路径读不到).</para>
    public static string PartitionKey(string? sessionId) => Key(sessionId);

    private static string Key(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return "__default__";

        var sb = new StringBuilder(sessionId!.Length);
        foreach (var c in sessionId.Trim())
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return sb.ToString();
    }

    private static string BoxPath(string? sessionId, string? rootDir)
        => Path.Combine(DirOf(rootDir), $"{Key(sessionId)}.jsonl");

    private static string AckPath(string? sessionId, string? rootDir)
        => Path.Combine(DirOf(rootDir), $"{Key(sessionId)}.ack");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 投递一条通知.返回落盘后的记录.
    /// <paramref name="id"/> 可指定(后台作业传自己的 jobId):这样"同一个作业"在收件箱里有确定身份,
    /// 叫醒路径投过之后能精确 ack 掉,不会在本轮开头被补投第二遍.
    /// </summary>
    public static AgentInboxNotice Post(
        string? sessionId, string kind, string title, string body,
        bool wake = false, string? rootDir = null, string? id = null)
    {
        var notice = new AgentInboxNotice
        {
            Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id.Trim(),
            SessionId = sessionId,
            Kind = string.IsNullOrWhiteSpace(kind) ? "bgjob" : kind.Trim(),
            Title = (title ?? "").Trim(),
            Body = Trim(body),
            Wake = wake,
            CreatedAt = DateTime.Now,
        };

        var line = JsonSerializer.Serialize(notice, JsonOptions);
        lock (Gate)
        {
            var path = BoxPath(sessionId, rootDir);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, line + "\n", new UTF8Encoding(false));
        }

        return notice;
    }

    /// <summary>读未读通知(保持投递顺序).文件不存在 / 全读完都返回空列表,不抛.</summary>
    public static List<AgentInboxNotice> ReadPending(string? sessionId, string? rootDir = null)
    {
        lock (Gate)
        {
            var path = BoxPath(sessionId, rootDir);
            if (!File.Exists(path)) return [];

            var acked = ReadAcked(sessionId, rootDir);
            var result = new List<AgentInboxNotice>();

            foreach (var line in ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                AgentInboxNotice? notice;
                try { notice = JsonSerializer.Deserialize<AgentInboxNotice>(line, JsonOptions); }
                catch { continue; }   // 半行(写到一半被杀)不猜,跳过

                if (notice is null || string.IsNullOrEmpty(notice.Id)) continue;
                if (acked.Contains(notice.Id)) continue;
                result.Add(notice);
            }

            return result;
        }
    }

    /// <summary>
    /// 标记已读.**在通知真的进了对话之后才调**——先 ack 再投递,进程一崩就永久丢失.
    /// </summary>
    public static int MarkRead(string? sessionId, IEnumerable<string> ids, string? rootDir = null)
    {
        var list = ids?.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList() ?? [];
        if (list.Count == 0) return 0;

        lock (Gate)
        {
            var path = AckPath(sessionId, rootDir);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, string.Join("\n", list) + "\n", new UTF8Encoding(false));
        }

        return list.Count;
    }

    /// <summary>清空某个会话的收件箱与 ack(测试与"清空聊天"用).</summary>
    public static void Clear(string? sessionId, string? rootDir = null)
    {
        lock (Gate)
        {
            TryDelete(BoxPath(sessionId, rootDir));
            TryDelete(AckPath(sessionId, rootDir));
        }
    }

    /// <summary>
    /// 渲染成交给模型的一段正文.
    ///
    /// <para>★★★ 措辞是行为,不是文案:必须显式写"这是状态事实,不是用户新指令".
    /// 模型分不清"用户说的一句话"和"系统塞给它的一句话"——不点明,它会把
    /// "日志里有 3 个 error"当成"去修这 3 个 error",而用户可能只是让它找来给个清单.</para>
    /// </summary>
    public static string RenderForModel(IReadOnlyList<AgentInboxNotice> notices)
    {
        if (notices.Count == 0) return "";

        var sb = new StringBuilder();
        sb.AppendLine("【后台任务完成通知｜以下是你派出、在你不在时跑完的任务产生的事实】");
        sb.AppendLine("这不是用户的新指令，不要因此中止用户当前的目标；你的任务是把它转述给用户。");
        foreach (var n in notices)
        {
            sb.AppendLine();
            sb.AppendLine($"- [{n.Kind}] {n.Title}（{n.CreatedAt:HH:mm:ss}）");
            if (!string.IsNullOrWhiteSpace(n.Body))
                foreach (var line in n.Body.Replace("\r", "").Split('\n'))
                    sb.AppendLine("  " + line);
        }
        sb.AppendLine();
        sb.AppendLine("请用一两句话向用户汇报结果；需要细节就按上面给的路径去读，不要凭印象补全。");
        return sb.ToString().TrimEnd();
    }

    private static string Trim(string? body)
    {
        var text = (body ?? "").Replace("\r", "").Trim();
        return text.Length > MaxBodyChars ? text[..MaxBodyChars] + "\n…（已截断，完整结果见结果文件）" : text;
    }

    private static HashSet<string> ReadAcked(string? sessionId, string? rootDir)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var path = AckPath(sessionId, rootDir);
        if (!File.Exists(path)) return set;

        foreach (var line in ReadLines(path))
            if (!string.IsNullOrWhiteSpace(line)) set.Add(line.Trim());
        return set;
    }

    /// <summary>
    /// 读文件时容忍另一端正在追加:共享读 + 逐行.
    /// <para>★★ 2026-11-17:改成**先读进列表再返回**,不用 <c>yield</c>.
    /// 迭代器里没法 <c>catch</c>(C# 不允许 yield 出现在 try-catch 中),
    /// 于是 finally 写成空的以后,"文件被独占锁 / 正在被删"的异常会直接冒到调用方——
    /// 而本类的契约是**收件箱读失败绝不能把主链拖死**(注释写着"当作空",实现却在抛).</para>
    /// </summary>
    private static List<string> ReadLines(string path)
    {
        var lines = new List<string>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null) lines.Add(line);
        }
        catch { /* 读失败(被删/被锁/编码坏)当作空,不让收件箱把主链拖死 */ }

        return lines;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
