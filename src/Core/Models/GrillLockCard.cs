using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Services;

namespace Core.Models;

/// <summary>
/// 需求锁定卡落盘（2026-12-11，补上 grill-me 融合方案里的两条诚实边界之一）。
///
/// <para><b>为什么必须落盘</b>：<see cref="GrillMode"/> 的槽位进度原本只在内存里，
/// 进程一退就没了。dev-expert 那套门控之所以能"跨会话"生效，靠的就是
/// <c>.ai-memory/{YYYYMMDD}/requirement_lock_*.md</c> 这个**磁盘事实**——
/// 门禁脚本读的是文件，不是某个进程的内存。软指引可以只活在内存里，
/// 技术约束必须有一个进程外的凭据，否则 <c>GRILL_GATE</c> 无从判断"这轮到底锁没锁"。</para>
///
/// <para><b>为什么卡片要带机器可读段</b>：人要读的是六槽位表格，机器要读的是
/// 状态/会话/槽位值。用表格反解析既脆又慢（中文列名、单元格里还有 <c>|</c>），
/// 所以在文件末尾放一行 <c>&lt;!-- grill-meta {json} --&gt;</c>：
/// 人读上面，C# 与 hook 脚本读下面，两边互不干扰。JSON 是单行注释，
/// Markdown 渲染时不可见，也不会把表格撑坏。</para>
///
/// <para><b>落点</b>：<c>{数据根}/ai-memory/{yyyyMMdd}/grill-lock-{hash}-{HHmmss}.md</c>。
/// 数据根由 <see cref="DataRoot.Resolve"/> 决定（测试靠 <c>DataRoot.Override</c> 指到临时目录，
/// 绝不污染用户真实目录）。文件名带会话哈希而不是会话 id：会话 key 可能是很长的
/// 库键（含 <c>:</c> / 中文），直接进文件名在 Windows 上会炸，而发现卡片靠 meta 里的
/// <c>session</c> 字段，不靠文件名。</para>
/// </summary>
public static class GrillLockCard
{
    /// <summary>数据根下的目录名（与 dev-expert 的 <c>.ai-memory</c> 同义，这里不带点以便跟随数据根迁移）。</summary>
    public const string DirName = "ai-memory";

    /// <summary>锁定卡文件名前缀（硬闸脚本按它 glob）。</summary>
    public const string FilePrefix = "grill-lock-";

    /// <summary>
    /// 显式豁免标记文件名。用户已明确授权"别问了直接改"时由 Agent 落盘，
    /// 硬闸见到它当天放行——这是把"越权跳过"从自我合理化变成**可审计的动作**。
    /// </summary>
    public const string BypassFileName = "grill-bypass.md";

    /// <summary>
    /// 卡片有效期（天）。超过这个天数的卡片不授权今天的改动 —— 三天前的需求共识
    /// 不能拿来给今天的源码修改背书（与 dev-expert 的 3 天同口径）。
    /// </summary>
    public const int DefaultMaxAgeDays = 3;

    /// <summary>数据根下的 ai-memory 目录。</summary>
    public static string RootDir => Path.Combine(DataRoot.Resolve(), DirName);

    /// <summary>某一天的子目录（yyyyMMdd）。</summary>
    public static string DirFor(DateTime when)
        => Path.Combine(RootDir, when.ToString("yyyyMMdd", CultureInfo.InvariantCulture));

    /// <summary>
    /// 卡片里被硬闸认可的"已完成门控"状态。
    ///
    /// <para><b>为什么 <c>阻塞</c> 不算</b>：阻塞 = Q3 缺关键信息、明确不允许开工。
    /// 把它当成放行凭据，等于"问不出答案就随便改"，正好是门控要防的那件事。</para>
    /// </summary>
    public static bool IsAcceptedState(string? state)
        => state is "LOCKED" or "已降级";

    /// <summary>枚举 → 卡片里的状态字面量（与硬闸脚本约定的字符串，改这里必须同步脚本）。</summary>
    public static string StateText(GrillMode.LockState state) => state switch
    {
        GrillMode.LockState.Locked => "LOCKED",
        GrillMode.LockState.Degraded => "已降级",
        GrillMode.LockState.Blocked => "阻塞",
        _ => "质询中",
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        // 中文槽位值不要被转成 \uXXXX：卡片是给人看的，转义后 hook 脚本排错也费劲
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    /// <summary>
    /// 落盘一张锁定卡。返回文件路径；<b>不该落盘或写失败都返回 null</b>。
    ///
    /// <para><b>不落盘的两种情形</b>：① 还在质询中（没结论可落）；
    /// ② Q0 信息查询（0 轮、不改文件，给它发一张"已锁定"凭据会让硬闸对一次
    /// 纯问答放行源码写入——那是伪造门控）。</para>
    ///
    /// <para><b>失败不抛</b>：落盘是增强，磁盘满 / 目录只读时最多是"这次没凭据"，
    /// 不能把一轮正常对话炸掉（与 hook 引擎的 fail-safe 同一条纪律）。</para>
    /// </summary>
    public static string? Write(GrillMode.Session? session, string? sessionId, DateTime? now = null)
    {
        try
        {
            if (session is null) return null;
            if (session.State == GrillMode.LockState.Grilling) return null;
            if (session.Tier == GrillMode.Tier.Q0Info) return null;

            var when = now ?? DateTime.Now;
            var dir = DirFor(when);
            Directory.CreateDirectory(dir);

            var path = Path.Combine(dir, $"{FilePrefix}{SessionTag(sessionId)}-{when:HHmmss}.md");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, Render(session, sessionId, when), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);

            session.CardPath = path;
            return path;
        }
        catch { return null; }
    }

    /// <summary>渲染卡片全文（含末尾的 grill-meta 注释）。</summary>
    public static string Render(GrillMode.Session session, string? sessionId, DateTime? now = null)
    {
        var when = now ?? DateTime.Now;
        var sb = new StringBuilder();

        var title = string.IsNullOrWhiteSpace(session.Topic) ? "(未命名任务)" : session.Topic.Trim();
        sb.AppendLine($"# 需求锁定卡 · {title}");
        sb.AppendLine();
        sb.AppendLine("> 由 `/grill-me` 苏格拉底质询生成。人读上表，机器读文件末尾的 `grill-meta` 注释。");
        sb.AppendLine("> 硬闸（`tools/grill-gate/grill_gate.py`，需 `GRILL_GATE=1`）只认 **LOCKED / 已降级**。");
        sb.AppendLine();
        sb.AppendLine("| 项 | 值 |");
        sb.AppendLine("| --- | --- |");
        sb.AppendLine($"| 会话 | {Cell(string.IsNullOrWhiteSpace(sessionId) ? GrillMode.GlobalSessionKey : sessionId)} |");
        sb.AppendLine($"| 档位 | {session.Tier}（上限 {session.MaxRounds} 轮） |");
        sb.AppendLine($"| 状态 | **{StateText(session.State)}** |");
        sb.AppendLine($"| 轮次 | {session.Round}/{session.MaxRounds} |");
        sb.AppendLine($"| 落盘 | {when:yyyy-MM-dd HH:mm:ss} |");
        sb.AppendLine();

        sb.AppendLine("## 六槽位");
        sb.AppendLine();
        sb.AppendLine("| 槽位 | 内容 |");
        sb.AppendLine("| --- | --- |");
        foreach (var slot in GrillMode.Slots)
        {
            var value = session.SlotValues.TryGetValue(slot.Id, out var v) && !string.IsNullOrWhiteSpace(v)
                ? v
                : "（未锁定）";
            sb.AppendLine($"| {slot.Id} {slot.Name} | {Cell(value)} |");
        }
        sb.AppendLine();

        if (session.Assumptions.Count > 0)
        {
            sb.AppendLine("## 未确认假设（退出协议 · 执行时降自主度）");
            sb.AppendLine();
            foreach (var a in session.Assumptions)
                sb.AppendLine($"- {a}");
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(session.BlockReason))
        {
            sb.AppendLine("## 阻塞原因");
            sb.AppendLine();
            sb.AppendLine(session.BlockReason);
            sb.AppendLine();
        }

        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine("<!-- grill-meta " + JsonSerializer.Serialize(ToMeta(session, sessionId, when), JsonOpts) + " -->");
        return sb.ToString();
    }

    /// <summary>一张已落盘卡片的解析结果。</summary>
    public sealed class CardInfo
    {
        public string Path { get; init; } = "";
        public string SessionId { get; init; } = "";
        public string Topic { get; init; } = "";
        public string Tier { get; init; } = "";
        public string State { get; init; } = "";
        public int Round { get; init; }
        public int MaxRounds { get; init; }
        public DateTime WrittenAt { get; init; }
        public IReadOnlyDictionary<string, string> Slots { get; init; }
            = new Dictionary<string, string>(StringComparer.Ordinal);
        public IReadOnlyList<string> Assumptions { get; init; } = [];

        /// <summary>硬闸是否会因此放行。</summary>
        public bool Accepted => IsAcceptedState(State);
    }

    /// <summary>
    /// 找最近的一张卡。<paramref name="sessionId"/> 非空时**同会话优先**，
    /// 再按写入时间倒序；没有任何卡返回 null。
    ///
    /// <para>为什么不是"只要同会话"：硬闸问的是"这个项目今天有没有共识"，
    /// 换会话继续干活是常态（新开一轮就丢了凭据会让门禁变成噪声）。
    /// 但同一会话的卡必须优先——那是用户刚刚确认过的那张。</para>
    /// </summary>
    public static CardInfo? FindLatest(string? sessionId = null, int maxAgeDays = DefaultMaxAgeDays)
    {
        try
        {
            if (!Directory.Exists(RootDir)) return null;

            var now = DateTime.Now;
            var wanted = (sessionId ?? "").Trim();
            var cards = new List<CardInfo>();

            foreach (var dir in Directory.EnumerateDirectories(RootDir))
            {
                var name = System.IO.Path.GetFileName(dir);
                if (name.Length != 8) continue;
                if (!DateTime.TryParseExact(name, "yyyyMMdd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var day)) continue;
                if ((now.Date - day.Date).TotalDays > maxAgeDays) continue;

                foreach (var file in Directory.EnumerateFiles(dir, FilePrefix + "*.md"))
                {
                    var info = Parse(file);
                    if (info is not null) cards.Add(info);
                }
            }

            if (cards.Count == 0) return null;

            return cards
                .OrderByDescending(c => wanted.Length > 0
                    && string.Equals(c.SessionId, wanted, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(c => c.WrittenAt)
                .First();
        }
        catch { return null; }
    }

    /// <summary>解析单张卡片；不是本格式 / 读失败返回 null。</summary>
    public static CardInfo? Parse(string path)
    {
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            const string marker = "<!-- grill-meta ";
            var at = text.LastIndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return null;

            var start = at + marker.Length;
            var end = text.IndexOf("-->", start, StringComparison.Ordinal);
            if (end < 0) return null;

            var meta = JsonSerializer.Deserialize<Meta>(text[start..end].Trim(), JsonOpts);
            if (meta is null) return null;

            var written = DateTime.TryParse(meta.WrittenAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : SafeMtime(path);

            return new CardInfo
            {
                Path = path,
                SessionId = meta.Session ?? "",
                Topic = meta.Topic ?? "",
                Tier = meta.Tier ?? "",
                State = meta.State ?? "",
                Round = meta.Round,
                MaxRounds = meta.MaxRounds,
                WrittenAt = written,
                Slots = meta.Slots ?? new Dictionary<string, string>(StringComparer.Ordinal),
                Assumptions = meta.Assumptions ?? [],
            };
        }
        catch { return null; }
    }

    /// <summary>当天是否落了显式豁免标记（硬闸见到就放行）。</summary>
    public static bool HasBypass(DateTime? day = null)
    {
        try
        {
            var when = day ?? DateTime.Now;
            if (File.Exists(Path.Combine(DirFor(when), BypassFileName))) return true;

            // 也接受近几天目录下的豁免（跨零点 / 补写昨天的场景）
            if (!Directory.Exists(RootDir)) return false;
            foreach (var dir in Directory.EnumerateDirectories(RootDir))
                if (File.Exists(Path.Combine(dir, BypassFileName))) return true;
            return false;
        }
        catch { return false; }
    }

    /// <summary>
    /// 写一张豁免标记（用户明确授权跳过质询时用）。内容留授权原话与时间，便于事后审计。
    /// </summary>
    public static string? WriteBypass(string reason, DateTime? now = null)
    {
        try
        {
            var when = now ?? DateTime.Now;
            var dir = DirFor(when);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, BypassFileName);
            var text = $"""
                # Grill 门控豁免

                - 时间：{when:yyyy-MM-dd HH:mm:ss}
                - 授权原话 / 理由：{(string.IsNullOrWhiteSpace(reason) ? "(未记录)" : reason.Trim())}

                本文件由 Agent 在用户明确要求跳过质询时落盘。硬闸（`GRILL_GATE=1`）见到它当天放行；
                删除本文件即恢复门控。
                """;
            File.WriteAllText(path, text, new UTF8Encoding(false));
            return path;
        }
        catch { return null; }
    }

    // ── 内部 ───────────────────────────────────────────────────────────────

    private sealed class Meta
    {
        [JsonPropertyName("v")] public int V { get; set; } = 1;
        [JsonPropertyName("session")] public string? Session { get; set; }
        [JsonPropertyName("topic")] public string? Topic { get; set; }
        [JsonPropertyName("tier")] public string? Tier { get; set; }
        [JsonPropertyName("state")] public string? State { get; set; }
        [JsonPropertyName("round")] public int Round { get; set; }
        [JsonPropertyName("maxRounds")] public int MaxRounds { get; set; }
        [JsonPropertyName("writtenAt")] public string? WrittenAt { get; set; }
        [JsonPropertyName("slots")] public Dictionary<string, string>? Slots { get; set; }
        [JsonPropertyName("assumptions")] public List<string>? Assumptions { get; set; }
    }

    private static Meta ToMeta(GrillMode.Session s, string? sessionId, DateTime when) => new()
    {
        V = 1,
        Session = string.IsNullOrWhiteSpace(sessionId) ? GrillMode.GlobalSessionKey : sessionId,
        Topic = s.Topic,
        Tier = s.Tier.ToString(),
        State = StateText(s.State),
        Round = s.Round,
        MaxRounds = s.MaxRounds,
        WrittenAt = when.ToString("o", CultureInfo.InvariantCulture),
        Slots = new Dictionary<string, string>(s.SlotValues, StringComparer.Ordinal),
        Assumptions = [.. s.Assumptions],
    };

    /// <summary>会话 → 文件名片段（8 位十六进制）。会话 id 可能很长且含路径分隔符，不能直接进文件名。</summary>
    private static string SessionTag(string? sessionId)
    {
        var raw = string.IsNullOrWhiteSpace(sessionId) ? GrillMode.GlobalSessionKey : sessionId.Trim();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    /// <summary>表格单元格：竖线会拆列、换行会断行，都要转义。</summary>
    private static string Cell(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "（未锁定）";
        return value.Trim()
            .Replace("|", "\\|")
            .Replace("\r\n", "<br>")
            .Replace("\n", "<br>")
            .Replace("\r", "<br>");
    }

    private static DateTime SafeMtime(string path)
    {
        try { return File.GetLastWriteTime(path); } catch { return DateTime.MinValue; }
    }
}
