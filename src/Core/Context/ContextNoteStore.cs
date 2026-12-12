using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Core.Context;

/// <summary>一条轮换出去的上下文笔记(索引里的一行).</summary>
public sealed class ContextNote
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("at")] public DateTime At { get; set; } = DateTime.Now;
    [JsonPropertyName("chars")] public int Chars { get; set; }
    [JsonPropertyName("messages")] public int Messages { get; set; }
    [JsonPropertyName("head")] public string Head { get; set; } = "";
    [JsonPropertyName("file")] public string File { get; set; } = "";
}

/// <summary>一次分页读取的结果.</summary>
/// <param name="Text">本次返回的片段.</param>
/// <param name="Total">这条笔记的总字数(用于告诉调用方还有多少没读).</param>
/// <param name="Offset">本次起点.</param>
/// <param name="HasMore">后面还有内容.</param>
/// <param name="NextOffset">下一次该传的 offset(没有更多时为 -1).</param>
public sealed record NoteSlice(string Text, int Total, int Offset, bool HasMore, int NextOffset);

/// <summary>一次关键词检索的命中.</summary>
/// <param name="Note">命中的笔记元数据(拿 Id 去 ReadSlice 取原文).</param>
/// <param name="Snippet">命中处前后的一段原文(已折叠换行).</param>
/// <param name="Offset">命中位置在笔记里的字符下标(直接当 ReadSlice 的 offset 用).</param>
/// <param name="HitTerms">命中的关键词个数.</param>
/// <param name="Score">排序分(命中词数优先,其次出现次数).</param>
public sealed record NoteHit(ContextNote Note, string Snippet, int Offset, int HitTerms, int Score);

/// <summary>
/// **外部笔记索引**(2026-11-18,审计阶段三第 9 条:窗口轮换的第二解).
///
/// <para><b>它解决的具体问题</b>:上下文超限时现在只有一条路——压缩(摘要).
/// 压缩是有损的:模型再也拿不回原话.第二解是"把旧段落转存出去,只留一个索引桩":
/// 窗口腾出来了,但信息**没有消失**,需要时可以用 <c>ReadContextNote</c> 按 id 取回原样内容.</para>
///
/// <para><b>为什么一个笔记一个文件 + 一行索引</b>:索引要能被一次性读出来(进上下文),
/// 笔记体要能按需整段读回.塞进一个 jsonl 会让"读一条"变成"扫全文件".</para>
///
/// <para><b>id 必须确定</b>:同一段内容轮换两次(重启,重试)要落到同一个 id ——
/// 否则索引里会出现两份一样的笔记,而模型无法判断哪份是新格式.</para>
///
/// <para><b>2026-11-30 补的三件事</b>(原来只解决了"存得下",没解决"取得到 / 取得准"):</para>
/// <list type="number">
/// <item><b>分页读</b>:一条笔记上限 20 万字,而窗口预算默认 1.2 万字 —— 整份读回等于把
/// 刚腾出来的预算一次性烧光(还超限).<see cref="ReadSlice"/> 给 offset/maxChars 并回报
/// "还有多少字没读",让模型自己决定要不要继续;</item>
/// <item><b>关键词检索</b>:只有"列最近 N 条"时,会话长了就是让模型逐条翻.
/// <see cref="Search"/> 直接定位到"哪条笔记的哪一段",返回定位 offset;</item>
/// <item><b>回收</b>:<see cref="RetentionDays"/> 原来只是个常量(没人执行),会话删除也不清笔记
/// ⇒ 磁盘只增不减.现在 <see cref="Purge"/> + 过期清理.</item>
/// </list>
/// </summary>
public static class ContextNoteStore
{
    /// <summary>保留天数.</summary>
    public const int RetentionDays = 30;

    /// <summary>单会话最多保留多少条笔记(超了删最旧的:索引本身也不能无限长).</summary>
    public const int MaxNotesPerSession = 200;

    /// <summary>单条笔记正文上限.</summary>
    public const int MaxNoteChars = 200_000;

    /// <summary>索引文件允许的行数上限(重复追加会留冗余行,超过就压实一次).</summary>
    private const int MaxIndexLines = MaxNotesPerSession * 4;

    /// <summary>进程内已经追加过的 (目录|id):同一段内容每次读历史都会重算一遍,不能每次都写一行.</summary>
    private static readonly ConcurrentDictionary<string, byte> Appended = new(StringComparer.Ordinal);

    /// <summary>进程内只扫一次过期目录(每次 Add 都扫一遍会把写入路径拖慢).</summary>
    private static int _swept;

    /// <summary>测试用:换根目录.</summary>
    public static string? RootOverride { get; set; }

    public static string Root => RootOverride ?? Path.Combine(Core.Services.DataRoot.Resolve(), "logs", "notes");

    public static string DirOf(string sessionKey) => Path.Combine(Root, Safe(sessionKey));

    public static string IndexPath(string sessionKey) => Path.Combine(DirOf(sessionKey), "index.jsonl");

    /// <summary>
    /// 存一段被轮换出去的上下文.返回笔记元数据(id 由内容决定,重复归档幂等).
    /// </summary>
    public static ContextNote? Add(string sessionKey, string title, string text, int messages = 0)
    {
        if (string.IsNullOrWhiteSpace(sessionKey) || string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            var body = text.Length > MaxNoteChars ? text[..MaxNoteChars] + "\n…（超长已截断）" : text;
            var id = "note-" + StableId(body);
            var dir = DirOf(sessionKey);
            Directory.CreateDirectory(dir);

            var note = new ContextNote
            {
                Id = id,
                Title = Trim(title, 120),
                At = DateTime.Now,
                Chars = body.Length,
                Messages = messages,
                Head = Trim(body.Replace('\n', ' '), 160),
                File = id + ".md",
            };

            var path = Path.Combine(dir, note.File);
            if (!File.Exists(path))
            {
                var tmp = path + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
                File.WriteAllText(tmp, $"# {note.Title}\n\n{body}", new UTF8Encoding(false));
                File.Move(tmp, path, overwrite: true);
            }

            // 索引也是追加写:同 id 出现两次由读者折叠(读时按 id 去重).
            // ★ 但"写"这侧必须去重:一轮工具循环会读 N 次历史,每次都算出同一段被裁内容;
            //   每轮写 N 行冗余索引 ⇒ 索引无界增长,而 TrimOldNotes 只按**去重后**的条数判断.
            if (Appended.TryAdd(dir + "|" + id, 0))
                AppendIndex(sessionKey, note);

            TrimOldNotes(sessionKey);
            SweepExpiredOnce();
            return note;
        }
        catch
        {
            // 归档失败不能影响这一轮请求:宁可少一份笔记,也不能让对话发不出去
            return null;
        }
    }

    /// <summary>该会话的笔记索引(新的在前).</summary>
    public static List<ContextNote> Index(string sessionKey, int max = 20)
    {
        var list = new List<ContextNote>();
        if (string.IsNullOrWhiteSpace(sessionKey)) return list;

        try
        {
            var path = IndexPath(sessionKey);
            if (!File.Exists(path)) return list;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (Parse(line) is not { } note || !seen.Add(note.Id)) continue;
                list.Add(note);
            }
        }
        catch
        {
            return [];
        }

        return list.OrderByDescending(n => n.At).Take(Math.Max(1, max)).ToList();
    }

    /// <summary>按 id 读回**完整**正文(包含标题行).找不到返回 null.</summary>
    public static string? Read(string sessionKey, string noteId)
        => ReadSlice(sessionKey, noteId, 0, 0)?.Text;

    /// <summary>
    /// 分页读回正文(2026-11-30).
    ///
    /// <para><b>为什么必须有分页</b>:笔记上限 20 万字,窗口预算默认 1.2 万字.整份读回
    /// 不是"多花点 token",而是**把刚腾出来的窗口一次烧光并超限** —— 轮换的全部收益
    /// 在读回这一步作废.所以工具默认只给 1.2 万字,并把"还有 N 字 / 下次 offset=X"
    /// 明确写进返回值(不写,模型只会以为笔记就这么多).</para>
    /// </summary>
    /// <param name="maxChars">0 或负数 = 读到底(只有测试/门禁会这么用).</param>
    public static NoteSlice? ReadSlice(string sessionKey, string noteId, int offset, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(sessionKey) || string.IsNullOrWhiteSpace(noteId)) return null;

        try
        {
            var path = Path.Combine(DirOf(sessionKey), Safe(noteId) + ".md");
            if (!File.Exists(path)) return null;

            var body = File.ReadAllText(path);
            var total = body.Length;

            // offset 越界按"从末尾前一段"处理:模型手算 offset 容易偏,别让它拿到空字符串
            var start = Math.Clamp(offset, 0, Math.Max(0, total - 1));
            var remaining = total - start;
            var take = maxChars > 0 ? Math.Min(maxChars, remaining) : remaining;
            if (take <= 0) take = remaining;

            var text = body.Substring(start, Math.Max(0, take));
            var end = start + text.Length;
            var hasMore = end < total;

            return new NoteSlice(text, total, start, hasMore, hasMore ? end : -1);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 在笔记正文里按关键词检索(2026-11-30).
    ///
    /// <para><b>为什么"列最近 N 条"不够</b>:会话一长,笔记会有几十条,让模型逐条读
    /// 就是在用上下文做线性扫描 —— 正好抵消轮换省下来的预算.检索直接给"哪条 / 哪一段 /
    /// offset",模型只读那一小段.</para>
    ///
    /// <para><b>口径</b>:空白与常见分隔符切词,长度 &lt; 2 的词丢掉(单个汉字命中率太低,
    /// 只会把噪声排在前面);命中词数优先,其次出现次数.扫最近 <paramref name="scanNotes"/> 条.</para>
    /// </summary>
    public static List<NoteHit> Search(string sessionKey, string query, int take = 5, int scanNotes = 40)
    {
        var hits = new List<NoteHit>();
        if (string.IsNullOrWhiteSpace(sessionKey) || string.IsNullOrWhiteSpace(query)) return hits;

        var terms = query.Split(TermSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
        if (terms.Length == 0) return hits;

        foreach (var note in Index(sessionKey, Math.Clamp(scanNotes, 1, MaxNotesPerSession)))
        {
            var body = Read(sessionKey, note.Id);
            if (string.IsNullOrEmpty(body)) continue;

            int matchedTerms = 0, occurrences = 0, firstIndex = -1;

            foreach (var term in terms)
            {
                var idx = body.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;

                matchedTerms++;
                var count = 0;
                for (var at = idx; at >= 0 && count < 20;
                     at = body.IndexOf(term, at + term.Length, StringComparison.OrdinalIgnoreCase))
                    count++;
                occurrences += count;

                if (firstIndex < 0 || idx < firstIndex) firstIndex = idx;
            }

            if (matchedTerms == 0 || firstIndex < 0) continue;

            var from = Math.Max(0, firstIndex - 60);
            var len = Math.Min(180, body.Length - from);
            var snippet = Trim(body.Substring(from, len).Replace('\n', ' ').Replace("\r", ""), 200);

            hits.Add(new NoteHit(note,
                (from > 0 ? "…" : "") + snippet + (from + len < body.Length ? "…" : ""),
                firstIndex, matchedTerms, matchedTerms * 100 + occurrences));
        }

        return hits.OrderByDescending(h => h.Score).ThenByDescending(h => h.Note.At).Take(Math.Max(1, take)).ToList();
    }

    /// <summary>删掉某会话的全部笔记(会话被删时调:会话没了,它留在磁盘上的副本也不该留).</summary>
    public static void Purge(string sessionKey)
    {
        if (string.IsNullOrWhiteSpace(sessionKey)) return;

        try
        {
            var dir = DirOf(sessionKey);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { /* 删不掉只是磁盘多占一点,不能影响删会话本身 */ }
    }

    /// <summary>测试用.</summary>
    public static void ResetForTests()
    {
        Appended.Clear();
        _swept = 0;
    }

    // ── 内部 ─────────────────────────────────────────────────────

    private static readonly char[] TermSeparators =
        [' ', '\t', '\r', '\n', ',', '，', '。', '、', ';', '；', ':', '：', '/', '\\', '|', '"', '\'', '(', ')', '（', '）', '[', ']'];

    private static void AppendIndex(string sessionKey, ContextNote note)
    {
        var path = IndexPath(sessionKey);

        using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        using (var writer = new StreamWriter(fs, new UTF8Encoding(false)))
        {
            writer.WriteLine(JsonSerializer.Serialize(note));
            writer.Flush();
            fs.Flush(flushToDisk: true);
        }

        // 冗余行(重启后又追加一次同一 id)攒多了就压实:否则"读索引"会随会话时长变慢
        try
        {
            if (CountLines(path) > MaxIndexLines) CompactIndex(sessionKey);
        }
        catch { }
    }

    private static long CountLines(string path)
    {
        long lines = 0;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        while (reader.ReadLine() is not null) lines++;
        return lines;
    }

    /// <summary>把索引重写成去重后的形态(原子替换:读者永远看不到半个文件).</summary>
    private static void CompactIndex(string sessionKey)
    {
        var all = Index(sessionKey, int.MaxValue);
        var path = IndexPath(sessionKey);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";

        File.WriteAllLines(tmp, all.AsEnumerable().Reverse().Select(n => JsonSerializer.Serialize(n)), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>索引超上限时删最旧的(笔记体一起删,否则目录只增不减);顺带执行保留期.</summary>
    private static void TrimOldNotes(string sessionKey)
    {
        var all = Index(sessionKey, int.MaxValue);

        if (all.Count > MaxNotesPerSession)
        {
            foreach (var stale in all.Skip(MaxNotesPerSession))
            {
                try { File.Delete(Path.Combine(DirOf(sessionKey), stale.File)); } catch { }
            }

            try
            {
                var keep = all.Take(MaxNotesPerSession).Reverse().Select(n => JsonSerializer.Serialize(n)).ToList();
                File.WriteAllLines(IndexPath(sessionKey), keep, new UTF8Encoding(false));
            }
            catch { }
        }

        // ★ RetentionDays 原来只是常量、没人执行:30 天后笔记仍留在磁盘上(模型也还能读到,
        //   等于"保留期"是假的).这里按时效删 —— 索引里对应的行留着(读时文件已不在,
        //   ReadSlice 返回 null,模型会得到"找不到",而不是读到过期内容).
        var deadline = DateTime.Now.AddDays(-RetentionDays);
        foreach (var stale in all.Where(n => n.At < deadline))
        {
            try { File.Delete(Path.Combine(DirOf(sessionKey), stale.File)); } catch { }
        }
    }

    /// <summary>进程内扫一次过期会话目录(按索引最后修改时间判断;过期整目录删).</summary>
    private static void SweepExpiredOnce()
    {
        if (Interlocked.Exchange(ref _swept, 1) == 1) return;

        try
        {
            if (!Directory.Exists(Root)) return;

            var deadline = DateTime.Now.AddDays(-RetentionDays);
            foreach (var dir in Directory.EnumerateDirectories(Root))
            {
                try
                {
                    var index = Path.Combine(dir, "index.jsonl");
                    var newest = File.Exists(index) ? File.GetLastWriteTime(index) : Directory.GetLastWriteTime(dir);
                    if (newest < deadline) Directory.Delete(dir, recursive: true);
                }
                catch { }
            }
        }
        catch { /* 清理是旁路:扫不动就算了,不能影响归档 */ }
    }

    private static ContextNote? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<ContextNote>(line);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>内容指纹(FNV-1a):同一段内容恒得同一个 id.</summary>
    private static string StableId(string text)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char c in text)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }
        return hash.ToString("x16");
    }

    private static string Trim(string? text, int max)
    {
        var value = (text ?? "").Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }

    private static string Safe(string key)
    {
        var chars = (key ?? "").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray();
        var name = new string(chars);
        return name.Length == 0 ? "__default__" : name;
    }
}
