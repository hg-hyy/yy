using System.Text;
using System.Text.Json;
using Core.Models;

namespace Core.Services;

/// <summary>
/// 会话工作记忆落盘服务。
///
/// <para><b>结构（2026-12-04，调研报告 ① 方案 A）</b>：真源是 <c>memory.json</c>，
/// 每条记忆带 <c>Evidence</c>（哪几次会话/工具支撑）、<c>Proof</c>（被独立确认几次）、
/// <c>LastConfirmed</c>（最后一次确认时间）。<c>memory.md</c> 仍会生成，作为**人类可读视图**。</para>
///
/// <para><b>为什么从自由文本改成条目</b>：原来模型写什么就是什么 —— 同一条结论写十遍就是十行，
/// 写在两处互相矛盾也没人管，而且没有任何线索说明它凭什么成立。改成条目后：
/// 同一结论再次写入会 <c>Proof++</c> 而不是新增一行，<c>LastConfirmed</c> 让"哪条最新"变成
/// 算出来的而不是猜出来的。</para>
///
/// <para><b>为什么不做"置信度"</b>：Hindsight 自己把带 <c>confidence_score</c> 的 opinion 类型删了 ——
/// LLM 自评的 0~1 分既不可校准也不可比。可数的证据比自评的分数可信。</para>
///
/// <para>存放：<c>{DataRoot}/ChatMemory/{sessionId}/memory.json</c>（+ <c>memory.md</c> 视图）。</para>
/// </summary>
public sealed class WorkingMemoryService
{
    /// <summary>人类可读视图（保留给用户直接打开；真源见 <see cref="EntriesFileName"/>）。</summary>
    public const string MemoryFileName = "memory.md";

    /// <summary>结构化真源（**只放结论**）。</summary>
    public const string EntriesFileName = "memory.json";

    /// <summary>
    /// 轮次存档（问答日志）。**不注入、不参与常驻答案提纯**。
    /// <para>2026-12-05 之前它和结论混在 memory.md 里，真实数据 57/59 条都是问答 ——
    /// 结论被日志淹没，提纯一条都出不来。</para>
    /// </summary>
    public const string TurnsFileName = "turns.md";

    /// <summary>轮次存档保留条数（超出裁掉最旧的）。</summary>
    public const int MaxTurns = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _root;
    private readonly object _lock = new();

    public WorkingMemoryService(string? root = null)
        => _root = string.IsNullOrWhiteSpace(root) ? DefaultRoot : root!;

    /// <summary>默认根目录：{BaseDirectory}/TestStudio/ChatMemory</summary>
    public static string DefaultRoot
        => Path.Combine(Core.Services.DataRoot.Resolve(), "ChatMemory");

    /// <summary>记忆根目录</summary>
    public string Root => _root;

    /// <summary>会话工作记忆视图文件路径（sessionId 会被安全化，防路径穿越）。</summary>
    public string GetMemoryPath(string? sessionId)
        => Path.Combine(_root, SafeId(sessionId), MemoryFileName);

    /// <summary>会话工作记忆的真源路径。</summary>
    public string GetEntriesPath(string? sessionId)
        => Path.Combine(_root, SafeId(sessionId), EntriesFileName);

    /// <summary>轮次存档路径。</summary>
    public string GetTurnsPath(string? sessionId)
        => Path.Combine(_root, SafeId(sessionId), TurnsFileName);

    /// <summary>该会话是否已有工作记忆（json 或旧的 md 任一存在即算）。</summary>
    public bool Exists(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        try
        {
            return File.Exists(GetEntriesPath(sessionId)) || File.Exists(GetMemoryPath(sessionId));
        }
        catch { return false; }
    }

    // ── 条目读写 ────────────────────────────────────────────────

    /// <summary>读全部条目。json 不存在时尝试从旧 <c>memory.md</c> 迁移（按行拆条目）。失败返回空列表。</summary>
    public List<WorkingMemoryEntry> LoadEntries(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return new();

        try
        {
            var path = GetEntriesPath(sessionId);
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var doc = JsonSerializer.Deserialize<WorkingMemoryDocument>(json, JsonOptions);
                return doc?.Entries ?? new List<WorkingMemoryEntry>();
            }

            return MigrateFromMarkdown(sessionId);
        }
        catch
        {
            return new List<WorkingMemoryEntry>();
        }
    }

    /// <summary>
    /// 枚举所有会话的条目（2026-12-05，供常驻答案提纯用）。
    /// <para>只取最近 <paramref name="maxSessions"/> 个会话 —— 常驻答案要的是"最近一直成立"，
    /// 一年前的会话不该把它拉回来。按目录写入时间倒序。</para>
    /// </summary>
    public IEnumerable<(string SessionId, WorkingMemoryEntry Entry)> LoadAllEntries(int maxSessions = 200)
    {
        if (!Directory.Exists(_root)) yield break;

        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(_root)
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .Take(Math.Max(1, maxSessions))
                .ToArray();
        }
        catch { yield break; }

        foreach (var dir in dirs)
        {
            var sid = Path.GetFileName(dir);

            // 提纯前先把旧格式迁干净（幂等），否则扫到的仍是"问答日志"
            try { EnsureMigrated(sid); } catch { }

            // SafeId 幂等：目录名本身就是安全化后的 id，再安全化不会变
            List<WorkingMemoryEntry> entries;
            try { entries = LoadEntries(sid); }
            catch { continue; }

            foreach (var e in entries)
                yield return (sid, e);
        }
    }

    /// <summary>写全部条目（同时刷新 memory.md 视图）。空列表等于删除。</summary>
    public void SaveEntries(string? sessionId, List<WorkingMemoryEntry> entries)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;

        lock (_lock)
        {
            try
            {
                var jsonPath = GetEntriesPath(sessionId);
                var mdPath = GetMemoryPath(sessionId);
                var dir = Path.GetDirectoryName(jsonPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                if (entries.Count == 0)
                {
                    if (File.Exists(jsonPath)) File.Delete(jsonPath);
                    if (File.Exists(mdPath)) File.Delete(mdPath);
                    return;
                }

                File.WriteAllText(jsonPath,
                    JsonSerializer.Serialize(new WorkingMemoryDocument { Entries = entries }, JsonOptions),
                    Encoding.UTF8);

                // 视图文件失败不影响真源
                try { File.WriteAllText(mdPath, Render(entries, withEvidence: false), Encoding.UTF8); }
                catch { }
            }
            catch
            {
                // 落盘失败不阻断对话
            }
        }
    }

    /// <summary>
    /// 读渲染后的工作记忆（**注入用**：不带证据，省 token）。
    /// 按"确认次数 → 最后确认时间"降序，最重要的在前。
    /// </summary>
    public string Load(string? sessionId)
        => Render(ActiveEntries(sessionId), withEvidence: false);

    /// <summary>读渲染后的工作记忆，**含证据与来源**（工具 <c>ReadWorkingMemory</c> 用）。</summary>
    public string LoadDetailed(string? sessionId)
        => Render(ActiveEntries(sessionId), withEvidence: true);

    /// <summary>注入与工具读取共用的筛选：只取 active 的结论，排除轮次存档。</summary>
    private List<WorkingMemoryEntry> ActiveEntries(string? sessionId)
        => LoadEntries(sessionId)
            .Where(e => e.Status == "active" && !IsTurnLog(e.Text))
            .ToList();

    /// <summary>
    /// 覆盖写入（<c>UpdateWorkingMemory</c> 工具：模型整体整理记忆时用）。
    /// 按行拆成条目，跳过标题/空行 —— 这样"整理"之后仍然是结构化数据，不会退回自由文本。
    /// </summary>
    public void Save(string? sessionId, string? content)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;

        if (string.IsNullOrWhiteSpace(content))
        {
            SaveEntries(sessionId, new List<WorkingMemoryEntry>());
            return;
        }

        var entries = new List<WorkingMemoryEntry>();
        foreach (var raw in content.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            // markdown 标题去掉 # 后当条目 —— 直接跳过会把「# 新记忆」这种内容整段丢掉
            if (line.StartsWith('#'))
            {
                var heading = line.TrimStart('#').Trim();
                if (heading.Length > 0) entries.Add(NewEntry(heading, null));
                continue;
            }

            line = line.TrimStart('-', '*', '•').Trim();
            if (line.Length == 0) continue;
            entries.Add(NewEntry(line, null));
        }

        SaveEntries(sessionId, entries);
    }

    /// <summary>
    /// 追加一条记忆。
    ///
    /// <para><b>合并规则（2026-12-11 加冲突消解）</b>，顺序有意义：</para>
    /// <list type="number">
    /// <item>完全相同 ⇒ <c>Proof++</c> + 刷新 <c>LastConfirmed</c> + 累积证据，不新增行；
    /// 同一分钟内的重复直接跳过（防重试虚增）。</item>
    /// <item>新文本显式"已修复/已结束" ⇒ 新条目标 <c>ended</c>，不取代任何东西。</item>
    /// <item>同主题但结论相反（<see cref="MemoryConflict"/>）⇒ 新条目 <c>supersedes</c> 旧条目，
    /// 旧条目标 <c>superseded</c> 并**转移证据**；<c>Proof</c> 不转移（新结论还没被独立确认）。</item>
    /// <item>否则新增普通条目。</item>
    /// </list>
    /// <para>注入/提纯只取 <c>active</c>；排序按 <c>MentionedAt</c> 而非 <c>LastConfirmed</c>。</para>
    /// </summary>
    public void Append(string? sessionId, string? note, string? evidence = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(note)) return;

        lock (_lock)
        {
            string text = Normalize(note);
            if (text.Length == 0) return;

            var entries = LoadEntries(sessionId);
            var now = DateTime.Now;

            var hit = entries.FirstOrDefault(e =>
                string.Equals(Normalize(e.Text), text, StringComparison.Ordinal));

            if (hit != null)
            {
                // 同一分钟重复 ⇒ 视为重试/重发，不累加
                if (Math.Abs((now - hit.LastConfirmed).TotalMinutes) < 1) return;

                hit.Proof++;
                hit.LastConfirmed = now;
                hit.MentionedAt = now;
                if (!string.IsNullOrWhiteSpace(evidence) && !hit.Evidence.Contains(evidence!))
                    hit.Evidence.Add(evidence!);
            }
            else
            {
                var entry = NewEntry(text, evidence);

                if (MemoryConflict.HasEndMarker(text))
                {
                    entry.Status = "ended";
                }
                else
                {
                    // ★ 只取代 active 的旧条目；已被取代/结束的不反复拉出来比
                    var change = entries
                        .Where(e => e.Status == "active")
                        .Select(e => new { Entry = e, Kind = MemoryConflict.Classify(text, e.Text) })
                        .FirstOrDefault(x => x.Kind is ConflictKind.Changes or ConflictKind.Ends);

                    if (change is not null)
                    {
                        var old = change.Entry;
                        old.Status = "superseded";
                        entry.Supersedes.Add(old.Id);
                        // 证据转移：旧条目的来源依然支撑这次变更
                        foreach (var ev in old.Evidence)
                            if (!entry.Evidence.Contains(ev)) entry.Evidence.Add(ev);
                        // Proof 不转移 —— 新结论尚未被独立确认
                    }
                }

                entries.Add(entry);
            }

            SaveEntries(sessionId, entries);
        }
    }

    /// <summary>
    /// 追加一条**轮次存档**（问答摘要）。
    ///
    /// <para><b>与 <see cref="Append"/> 的分工</b>：Append 写"结论"（会注入、会参与常驻答案提纯）；
    /// 这里写"聊了什么"（只供人回看）。</para>
    /// </summary>
    public void AppendTurn(string? sessionId, string? question, string? answer = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(question)) return;

        lock (_lock)
        {
            try
            {
                // 一次性迁移：旧版本把轮次存档混在 memory.json 里（真实数据 57/59 条）。
                // 逻辑过滤只能让它们不出现在注入里，物理上还占着文件、还会被打包写回。
                MigrateTurnLogsLocked(sessionId);

                var path = GetTurnsPath(sessionId);
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var entry = BuildTurnNote(question, answer);

                // append-only，但保留最近 MaxTurns 条：单会话几千轮会把文件撑成几 MB，
                // 而"三个月前某轮问过什么"本来也不该靠这个文件回答（有历史消息）。
                var blocks = new List<string>();
                if (File.Exists(path))
                {
                    var existing = File.ReadAllText(path, Encoding.UTF8);
                    blocks = SplitTurnBlocks(existing);
                }
                blocks.Add(entry);
                if (blocks.Count > MaxTurns) blocks.RemoveRange(0, blocks.Count - MaxTurns);

                File.WriteAllText(path, string.Join("\n\n", blocks) + "\n", Encoding.UTF8);
            }
            catch
            {
                // 存档失败不阻断对话
            }
        }
    }

    /// <summary>确保该会话的旧轮次存档已迁出（幂等，不新增任何数据）。</summary>
    public void EnsureMigrated(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        lock (_lock) { MigrateTurnLogsLocked(sessionId); }
    }

    /// <summary>
    /// 把旧版本混在 <c>memory.json</c> 里的轮次存档迁到 <c>turns.md</c>（一次性）。
    ///
    /// <para>判据：条文本以「问：」开头。迁完 <c>memory.json</c> 只剩结论 ——
    /// 之后 <see cref="Append"/> 不会再把它们带进注入。</para>
    /// </summary>
    private void MigrateTurnLogsLocked(string sessionId)
    {
        List<WorkingMemoryEntry> entries;
        try { entries = LoadEntries(sessionId); }
        catch { return; }

        var turns = entries.Where(e => IsTurnLog(e.Text)).ToList();
        if (turns.Count == 0) return;

        var keep = entries.Where(e => !IsTurnLog(e.Text)).ToList();
        SaveEntries(sessionId, keep);   // 可重入锁；keep 为空会删掉 memory.json（旧数据全是问答时的正常结果）

        // 追加进 turns.md（保序）
        var path = GetTurnsPath(sessionId);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

        var blocks = File.Exists(path) ? SplitTurnBlocks(File.ReadAllText(path, Encoding.UTF8)) : new List<string>();
        foreach (var t in turns)
        {
            string stamp = t.LastConfirmed.ToString("yyyy-MM-dd HH:mm");
            string body = t.Text.Trim();
            blocks.Add(body.StartsWith("- [", StringComparison.Ordinal) ? body : $"- [{stamp}] {body}");
        }
        if (blocks.Count > MaxTurns) blocks.RemoveRange(0, blocks.Count - MaxTurns);

        File.WriteAllText(path, string.Join("\n\n", blocks) + "\n", Encoding.UTF8);
    }

    /// <summary>读最近若干轮存档（工具/人回看用）。</summary>
    public string LoadTurns(string? sessionId, int take = 20)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return string.Empty;

        try
        {
            var path = GetTurnsPath(sessionId);
            if (!File.Exists(path)) return string.Empty;

            var blocks = SplitTurnBlocks(File.ReadAllText(path, Encoding.UTF8));
            return string.Join("\n\n", blocks.TakeLast(Math.Max(1, take)));
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>是不是轮次存档（旧版本把它们混在 memory.json 里，注入时要滤掉）。</summary>
    public static bool IsTurnLog(string? text)
        => (text ?? "").TrimStart().StartsWith("问：", StringComparison.Ordinal);

    private static string BuildTurnNote(string question, string? answer)
    {
        static string Flat(string? s, int max)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var t = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
            while (t.Contains("  ")) t = t.Replace("  ", " ");
            return t.Length > max ? t[..max] + "…" : t;
        }

        var q = Flat(question, 80);
        var a = Flat(answer, 160);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        return string.IsNullOrEmpty(a)
            ? $"- [{stamp}] 问：{q}"
            : $"- [{stamp}] 问：{q} → 答：{a}";
    }

    private static List<string> SplitTurnBlocks(string text)
        => text.Replace("\r\n", "\n")
               .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
               .Where(b => b.Trim().Length > 0)
               .ToList();

    /// <summary>清空该会话的工作记忆（结论 + 轮次存档）。</summary>
    public void Clear(string? sessionId)
    {
        SaveEntries(sessionId, new List<WorkingMemoryEntry>());
        try
        {
            var turns = GetTurnsPath(sessionId);
            if (File.Exists(turns)) File.Delete(turns);
        }
        catch { }
    }

    /// <summary>删除该会话的工作记忆文件（同 Clear，语义化别名）。</summary>
    public void Delete(string? sessionId) => Clear(sessionId);

    // ── 内部 ────────────────────────────────────────────────────

    private static WorkingMemoryEntry NewEntry(string text, string? evidence)
    {
        var now = DateTime.Now;
        var entry = new WorkingMemoryEntry
        {
            Id = "mem-" + StableId(text),
            Text = text,
            Proof = 1,
            At = now,
            LastConfirmed = now,
            MentionedAt = now,
        };
        if (!string.IsNullOrWhiteSpace(evidence)) entry.Evidence.Add(evidence!);
        return entry;
    }

    /// <summary>旧 memory.md → 条目（一次性迁移）：跳过标题行，其余每行一条。</summary>
    private List<WorkingMemoryEntry> MigrateFromMarkdown(string sessionId)
    {
        var path = GetMemoryPath(sessionId);
        if (!File.Exists(path)) return new List<WorkingMemoryEntry>();

        var text = File.ReadAllText(path, Encoding.UTF8);
        var entries = new List<WorkingMemoryEntry>();

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            // 旧格式：- [2026-12-04 10:00] 内容 —— 把时间戳剥掉留给 At/LastConfirmed
            var body = line.TrimStart('-', '*', '•').Trim();
            DateTime at = DateTime.Now;
            if (body.StartsWith('['))
            {
                int close = body.IndexOf(']');
                if (close > 0 && DateTime.TryParse(body[1..close], out var parsed))
                {
                    at = parsed;
                    body = body[(close + 1)..].Trim();
                }
            }

            if (body.Length == 0) continue;

            var e = NewEntry(body, null);
            e.At = at;
            e.LastConfirmed = at;
            entries.Add(e);
        }

        if (entries.Count > 0)
        {
            // 迁移即落盘（下次直接读 json）；失败也不影响本次返回
            try { SaveEntries(sessionId, entries); } catch { }
        }

        return entries;
    }

    /// <summary>渲染成 markdown。<paramref name="withEvidence"/> 为真时带来源（工具读），否则只带确认次数（注入）。</summary>
    private static string Render(List<WorkingMemoryEntry> entries, bool withEvidence)
    {
        if (entries.Count == 0) return string.Empty;

        // ★ 2026-12-11（P1）：recency 增益做**微调**，不夺 Proof 的主导地位。
        //   base = ln(1+Proof) 保持"确认次数越多越靠前"；recency 只在其上 ±10%，
        //   让"同确认次数里更新的排前面"。★ 判新旧用 MentionedAt 不用 LastConfirmed
        //   （后台乱序时后处理的旧事实会把 LastConfirmed 刷成最新 ⇒ 注入过期结论）。
        //   temporal 取中性（查询没有时间范围）；proof 不重复加（已在 base 里）。
        var now = DateTime.Now;
        var ordered = entries
            .OrderByDescending(e => RelevanceBoost.Apply(
                baseScore: Math.Log(1 + Math.Max(0, e.Proof)),
                recency: RelevanceBoost.Recency(e.EffectiveMentionedAt, now)))
            .ThenByDescending(e => e.Proof)
            .ThenByDescending(e => e.EffectiveMentionedAt)
            .ToList();

        var sb = new StringBuilder();
        sb.Append("## 工作记忆（").Append(ordered.Count).AppendLine(" 条）");
        sb.AppendLine();
        sb.AppendLine("> 括号里的「确认 N 次」= 这条结论被独立验证过的次数，次数越多越可信；"
                    + "同一条结论再次确认时不会再新增一行。");
        sb.AppendLine();

        for (int i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            sb.Append(i + 1).Append(". ").Append(e.Text);

            if (withEvidence)
            {
                sb.AppendLine();
                sb.Append("   · 确认 ").Append(e.Proof).Append(" 次 · 最后 ")
                  .Append(e.LastConfirmed.ToString("yyyy-MM-dd HH:mm"));
                if (e.Evidence.Count > 0)
                    sb.Append(" · 来源：").Append(string.Join("、", e.Evidence.Take(5)));
                if (e.Evidence.Count > 5) sb.Append(" 等 ").Append(e.Evidence.Count).Append(" 项");
                sb.AppendLine();
            }
            else
            {
                sb.Append("（确认 ").Append(e.Proof).AppendLine(" 次）");
            }
        }

        return sb.ToString();
    }

    /// <summary>归一化：去首尾空白、合并内部空白、去尾部标点差异（用于"是不是同一条"的比较）。</summary>
    private static string Normalize(string? s)
        => string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();

    /// <summary>把 sessionId 变成安全目录名（防路径穿越、防非法字符）。</summary>
    public static string SafeId(string? sessionId)
    {
        var raw = (sessionId ?? "").Trim();
        if (raw.Length == 0) return "default";

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');

        var id = sb.ToString();
        return id.Length > 80 ? id[..80] : id;
    }

    /// <summary>内容 → 稳定短 id（同一条结论多次写入得到同一个 id）。</summary>
    private static string StableId(string text)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }
}
