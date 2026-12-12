using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Core.Models;

namespace Core.Services;

/// <summary>
/// 常驻答案（mental model）的提纯与读取（2026-12-05，调研报告 ⑤ 来源 ①）。
///
/// <para><b>判定规则</b>：一条工作记忆升级为常驻答案，必须同时满足</para>
/// <list type="number">
///   <item><description><b>跨会话</b>：在 ≥2 个不同会话里被确认过（一个会话里刷十次不算复用）；</description></item>
///   <item><description><b>确认次数</b>：累计 <c>Proof >= 3</c>；</description></item>
///   <item><description><b>答案收敛</b>：正文 &lt; 500 字（超了说明它是文档，该走 RAG）；</description></item>
///   <item><description><b>无时效性</b>：不含「这次 / 当前 / 本次 / 刚才」这类词。</description></item>
/// </list>
///
/// <para><b>为什么读的时候零成本</b>：这张表只在「会话结束 / 手动刷新」时重算，
/// 之后每次注入就是一次文件读。若每轮都去检索再回答"这个项目怎么构建"，
/// 那比问题本身还贵 —— 常驻答案的全部价值就在这里。</para>
/// </summary>
public static class MentalModelService
{
    public const string FileName = "mental-models.json";

    /// <summary>正文上限：超过它就不是"答案"，是"文档"。</summary>
    public const int MaxEntryChars = 500;

    /// <summary>收录条数上限：注入要省 token，只留最硬的。</summary>
    public const int MaxEntries = 20;

    private static readonly Regex Timeliness = new(@"这次|本次|当前|刚才|刚刚", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string PathOf(string? root = null)
        => Path.Combine(root ?? WorkingMemoryService.DefaultRoot, FileName);

    /// <summary>读常驻答案；不存在返回空（调用方按"没有"处理，不报错）。</summary>
    public static List<MentalModelEntry> Load(string? root = null)
    {
        try
        {
            var path = PathOf(root);
            if (!File.Exists(path)) return new();

            var doc = JsonSerializer.Deserialize<MentalModelDocument>(
                File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            return doc?.Entries ?? new List<MentalModelEntry>();
        }
        catch
        {
            return new List<MentalModelEntry>();
        }
    }

    /// <summary>
    /// 从所有会话的工作记忆里提纯常驻答案。返回新列表并落盘。
    /// <para>调用时机：会话结束 / 手动刷新。**不要每轮调** —— 它要扫全部会话。</para>
    /// </summary>
    public static List<MentalModelEntry> Refresh(WorkingMemoryService memory, string? root = null)
    {
        var entries = Extract(memory.LoadAllEntries());
        Save(entries, root);
        return entries;
    }

    /// <summary>纯函数版提纯（便于单测，不碰磁盘）。</summary>
    public static List<MentalModelEntry> Extract(
        IEnumerable<(string SessionId, WorkingMemoryEntry Entry)> all)
    {
        var groups = new Dictionary<string, List<(string SessionId, WorkingMemoryEntry Entry)>>(
            StringComparer.Ordinal);

        foreach (var item in all)
        {
            // 轮次存档（「问：X → 答：Y」）不是结论 —— 2026-12-05 之前它们和结论混在一起，
            // 导致提纯扫到的 95% 是问答日志
            if (WorkingMemoryService.IsTurnLog(item.Entry.Text)) continue;

            // ★ 2026-12-11：被取代/已结束的旧结论不进常驻答案 —— 否则
            //   "登录已修复"与"登录仍超时"会同时提纯，模型拿到互相矛盾的两条。
            if (item.Entry.Status != "active") continue;

            string key = Normalize(item.Entry.Text);
            if (key.Length == 0) continue;

            if (!groups.TryGetValue(key, out var list))
                groups[key] = list = new List<(string, WorkingMemoryEntry)>();
            list.Add(item);
        }

        var result = new List<MentalModelEntry>();

        foreach (var (_, list) in groups)
        {
            string text = list[0].Entry.Text.Trim();

            // ① 答案收敛：超长的不是答案，是文档
            if (text.Length == 0 || text.Length > MaxEntryChars) continue;

            // ② 无时效性
            if (Timeliness.IsMatch(text)) continue;

            int proof = list.Sum(x => x.Entry.Proof);
            int sessions = list.Select(x => x.SessionId).Distinct(StringComparer.OrdinalIgnoreCase).Count();

            // ③ 跨会话复用 + ④ 累计确认次数
            if (proof < 3 || sessions < 2) continue;

            result.Add(new MentalModelEntry
            {
                Text = text,
                Proof = proof,
                Sessions = sessions,
                Evidence = list.SelectMany(x => x.Entry.Evidence)
                               .Where(e => !string.IsNullOrWhiteSpace(e))
                               .Distinct(StringComparer.OrdinalIgnoreCase)
                               .Take(5)
                               .ToList(),
                UpdatedAt = list.Max(x => x.Entry.LastConfirmed),
            });
        }

        return result
            .OrderByDescending(e => e.Sessions)
            .ThenByDescending(e => e.Proof)
            .ThenByDescending(e => e.UpdatedAt)
            .Take(MaxEntries)
            .ToList();
    }

    public static void Save(List<MentalModelEntry> entries, string? root = null)
    {
        try
        {
            var path = PathOf(root);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            if (entries.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }

            File.WriteAllText(path,
                JsonSerializer.Serialize(new MentalModelDocument { Entries = entries }, JsonOptions),
                Encoding.UTF8);
        }
        catch
        {
            // 落盘失败不阻断对话
        }
    }

    /// <summary>
    /// 来源 ②：从「问：X → 答：Y」形态的记忆里挖反复出现的提问（2026-12-05）。
    ///
    /// <para><b>产出的是候选，不是常驻答案</b>：现有记忆里的"答"多是模型当轮的回复，
    /// 混着「❌ 服务异常 400」「你好！有什么可以帮你」。自动升级成每轮注入的事实，
    /// 比没有更糟 —— 所以这里只给清单，由人决定要不要变成真正的常驻答案。</para>
    ///
    /// <para><b>质量过滤</b>：答案以 ❌ 开头（失败日志）、问题过短（寒暄）、
    /// 问题含"你好/谢谢/在吗"的一律剔掉。</para>
    /// </summary>
    public static List<MentalModelCandidate> ExtractRepeatedQuestions(
        IEnumerable<(string SessionId, WorkingMemoryEntry Entry)> all,
        int minSessions = 2, int minTimes = 2, int take = 20)
    {
        // ★ bucket 必须是**引用类型**：`Dictionary<string, ValueTuple<...>>` 里
        //   `TryGetValue(out var b)` 拿到的是副本，`b.Times++` 改的是副本，字典里永远是 0
        //   —— 上一版就是这么写的，结果跨会话的候选一条都出不来。
        var buckets = new Dictionary<string, QuestionBucket>(StringComparer.Ordinal);

        foreach (var (sessionId, entry) in all)
        {
            var qa = ParseQa(entry.Text);
            if (qa is null) continue;

            var (question, answer) = qa.Value;
            if (question.Length < 4) continue;
            if (Greetings.IsMatch(question)) continue;
            if (answer.StartsWith('❌') || answer.StartsWith("**服务异常")) continue;

            string key = NormalizeQuestion(question);
            if (key.Length < 3) continue;

            if (!buckets.TryGetValue(key, out var bucket))
                buckets[key] = bucket = new QuestionBucket { Question = question };

            bucket.Sessions.Add(sessionId);
            bucket.Times++;
            if (answer.Length > 0) bucket.Answers.Add(answer);
        }

        return buckets.Values
            .Where(b => b.Sessions.Count >= minSessions && b.Times >= minTimes)
            .Select(b => new MentalModelCandidate
            {
                Question = b.Question,
                Sessions = b.Sessions.Count,
                Times = b.Times,
                // 最短的非空答案：长答案往往是模型啰嗦绕圈，短的通常是实话
                BestAnswer = b.Answers.OrderBy(a => a.Length).FirstOrDefault() ?? "",
            })
            .OrderByDescending(c => c.Sessions)
            .ThenByDescending(c => c.Times)
            .Take(take)
            .ToList();
    }

    /// <summary>候选聚合桶（引用类型，见上面的注释）。</summary>
    private sealed class QuestionBucket
    {
        public string Question = "";
        public readonly HashSet<string> Sessions = new(StringComparer.OrdinalIgnoreCase);
        public int Times;
        public readonly List<string> Answers = new();
    }

    /// <summary>把候选渲染成人审清单（markdown）。</summary>
    public static string RenderCandidates(List<MentalModelCandidate> candidates)
    {
        if (candidates.Count == 0) return "";

        var sb = new StringBuilder();
        sb.AppendLine("# 常驻答案候选（待人工确认）");
        sb.AppendLine();
        sb.AppendLine("> 这些提问在多个会话里反复出现。确认答案仍然成立后，"
                    + "可以用 AppendWorkingMemory 把它记为结论（带 evidence）；"
                    + "几次确认之后会自动升进常驻答案。");
        sb.AppendLine();

        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            sb.AppendLine($"## {i + 1}. {c.Question}");
            sb.AppendLine();
            sb.AppendLine($"- 出现：{c.Sessions} 个会话 · {c.Times} 次");
            sb.AppendLine($"- 当时最短的回答：{(c.BestAnswer.Length > 0 ? c.BestAnswer : "（无）")}");
            sb.AppendLine($"- 建议写成：`{c.Question} → <一句话结论>`");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static readonly Regex Greetings = new(@"^(你好|您好|谢谢|在吗|hi|hello|测试)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>解析「问：X → 答：Y」；不是这个形态返回 null。</summary>
    private static (string Question, string Answer)? ParseQa(string? text)
    {
        const string qMark = "问：";
        const string aMark = " → 答：";

        if (string.IsNullOrWhiteSpace(text) || !text.StartsWith(qMark, StringComparison.Ordinal))
            return null;

        int sep = text.IndexOf(aMark, StringComparison.Ordinal);
        return sep < 0
            ? (text[qMark.Length..].Trim(), "")
            : (text[qMark.Length..sep].Trim(), text[(sep + aMark.Length)..].Trim());
    }

    /// <summary>
    /// 问题归一化：去标点 → 去客套词 → **按字排序**。
    ///
    /// <para>最后一步是关键：「帮我查一下登录超时」和「登录超时怎么查」去掉客套词后是
    /// 「查登录超时」与「登录超时查」—— 只做替换的话它们仍是两个键，永远碰不到一起。
    /// 按字排序成词袋后两者相同。会误合并语序影响语义的短语（「登录失败」vs「失败登录」），
    /// 但候选清单是**人审**的，宁可多给几条。</para>
    /// </summary>
    private static string NormalizeQuestion(string q)
    {
        var t = Regex.Replace(q, @"[？?。！!，,、：:；;\s]+", "");

        foreach (var filler in new[] { "请", "帮我", "帮忙", "一下", "能否", "可以", "怎么", "如何", "什么" })
            t = t.Replace(filler, "", StringComparison.Ordinal);

        if (t.Length == 0) return "";

        var chars = t.ToCharArray();
        Array.Sort(chars);
        return new string(chars);
    }

    /// <summary>渲染给模型看（注入用）。空列表返回空串。</summary>
    public static string Render(List<MentalModelEntry> entries)
    {
        if (entries.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("## 常驻答案（这个项目里一直成立的事实）");
        sb.AppendLine();
        sb.AppendLine("> 这些不是「这次聊出来的」，而是跨会话被反复确认过的。"
                    + "与你当前看到的内容冲突时，以当前内容为准，并在回答里指出这个变化。");
        sb.AppendLine();

        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            sb.Append(i + 1).Append(". ").Append(e.Text);
            sb.Append("（").Append(e.Sessions).Append(" 个会话确认 ").Append(e.Proof).AppendLine(" 次）");
        }

        return sb.ToString();
    }

    /// <summary>归一化：去空白、压空格（与 <c>WorkingMemoryService</c> 同口径，用于跨会话合并）。</summary>
    private static string Normalize(string? s)
        => string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
}
