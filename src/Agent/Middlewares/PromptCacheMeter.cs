using Core.Helpers;
using System.Collections.Concurrent;
using System.Text;

namespace Agent.Middlewares;

/// <summary>某一轮 system 前缀的快照（2026-12-04，P2-15）。</summary>
/// <param name="Chars">Instructions 总字符数（identity + 所有 Provider 贡献）。</param>
/// <param name="Hash">Instructions 的 8 位指纹。相同 ⇒ 服务端 prompt cache 能整段命中。</param>
/// <param name="ToolsCount">本轮挂载的工具数。</param>
/// <param name="ToolsHash">工具名序列（有序）的 8 位指纹。</param>
public sealed record PromptSnapshot(
    string SessionKey, string? Model, DateTime At,
    int Chars, string Hash,
    int ToolsCount, string ToolsHash);

/// <summary>一轮观测结果。</summary>
/// <param name="Changed">与上一轮相比是否有任何变化（Instructions 或工具序列）。</param>
/// <param name="InstLcp">Instructions 与上一轮的公共前缀字符数 —— 这就是"缓存还能复用多少"。</param>
/// <param name="PrevChars">上一轮 Instructions 字符数；首轮为 0。</param>
/// <param name="ToolsLcp">工具名序列与上一轮的公共前缀个数。</param>
/// <param name="BreakAt">分叉点附近的原文片段（定位"是哪句话变了"）。</param>
public readonly record struct PromptTurn(
    bool Changed, bool Cold,
    int InstLcp, int Chars, int PrevChars, string Hash,
    int ToolsLcp, int ToolsCount, string ToolsHash,
    string? Model, string BreakAt)
{
    /// <summary>缓存可复用比例：公共前缀 / 上一轮长度。首轮或上一轮为空按 1.0 计。</summary>
    public double ReuseRatio => PrevChars <= 0 ? 1d : (double)InstLcp / PrevChars;
}

/// <summary>
/// system 前缀的**缓存稳定性计量器**（2026-12-04，P2-15）。
///
/// <para><b>解决什么问题</b>：模型服务端按"逐字公共前缀"命中 prompt cache，命中价通常只有
/// 未命中的 1/10。本仓的 system 前缀由 20+ 个 <c>AIContextProvider</c> 拼成（identity + SOP +
/// 技能清单 + AGENTS.md + 按问检索的 SOP 段落 …），任何一段插入一个时间戳、一个随机顺序的
/// 工具列表，都会让**整段前缀**从那一刻起全部按未命中计价 —— 而界面上看不出任何异常，
/// 只表现为"账单变贵"。</para>
///
/// <para><b>为什么是"计量"而不是"冻结复用"</b>：业界做法（ZCode 的 prompt-snapshot）是把
/// 已发出的 system blocks 按会话冻结，只在压缩/换模型时重建。那是 CLI 的取舍 —— 它的提示词
/// 随二进制发布，一个进程内不会变。本仓相反：用户改 <c>role.md</c> / <c>AGENTS.md</c>
/// 期望**下一轮就生效**，冻结等于让编辑功能看起来坏掉。所以这里只做观测：
/// 把"变了多少 / 从哪变"记下来，让"每轮都变"这类真 bug 无处藏身。</para>
///
/// <para><b>为什么同时看工具序列</b>：本仓的工具路由是"单调挂载"（只增不减，保前缀缓存），
/// 这条设计只有在**工具顺序稳定**时才有意义。工具名序列的公共前缀个数直接验证它：
/// <c>toolsLcp == prevCount</c> ⇒ 纯追加，前缀缓存有效；<c>toolsLcp &lt; prevCount - 1</c>
/// ⇒ 顺序被打乱，前面所有工具定义全部作废。</para>
///
/// <para><b>开销</b>：每轮一次 O(字符数) 的遍历 + 一次 FNV 哈希，30KB 量级可忽略；
/// 落盘每轮一行（~130 字节），按会话分文件并裁剪到 <see cref="MaxLogLines"/> 行。</para>
/// </summary>
public static class PromptCacheMeter
{
    /// <summary>每个会话保留的日志行数。一轮一行，400 行足够回溯一整天。</summary>
    public const int MaxLogLines = 400;

    private sealed class Prev
    {
        public string Text = "";
        public string[] Tools = [];
        public string ToolsHash = "";
        public string Hash = "";
        public int Chars;
        public string? Model;
    }

    private static readonly ConcurrentDictionary<string, Prev> State = new(StringComparer.Ordinal);

    /// <summary>最近一次观测（任意会话）。评测指纹用它回答"这次跑的是哪份 system 前缀"。</summary>
    private static PromptSnapshot? _lastAny;
    public static PromptSnapshot? LastAny => Volatile.Read(ref _lastAny);

    /// <summary>
    /// 是否落盘（默认 true）。单测置 false —— 计量器写到真实数据根的 <c>logs/PromptCache</c> 下，
    /// 测试不该在那里留文件。
    /// </summary>
    public static bool Persist { get; set; } = true;

    private static readonly object FileGate = new();

    // ── 纯函数（可单测）────────────────────────────────────────────────

    /// <summary>两个字符串的公共前缀长度。</summary>
    public static int CommonPrefix(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++)
            if (a[i] != b[i]) return i;
        return n;
    }

    /// <summary>字符串的 8 位 FNV-1a 指纹；null/空串返回固定值（不是随机值）。</summary>
    public static string Hash8(string? text)
    {
        ulong h = 14695981039346656037UL;
        if (!string.IsNullOrEmpty(text))
            foreach (var ch in text)
            {
                h ^= ch;
                h *= 1099511628211UL;
            }
        return h.ToString("x8");
    }

    /// <summary>工具名序列的指纹（有序，大小写敏感 —— 顺序变化必须反映出来）。</summary>
    public static string ToolSetHash(IEnumerable<string>? names)
        => Hash8(names is null ? "" : string.Join('\u001f', names));

    /// <summary>工具名序列的公共前缀个数。</summary>
    public static int CommonPrefixCount(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (a is null || b is null) return 0;
        var n = Math.Min(a.Count, b.Count);
        for (var i = 0; i < n; i++)
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return i;
        return n;
    }

    /// <summary>把分叉点附近的内容压成一行可读片段（换行 → ⏎，过长截断）。</summary>
    public static string BreakSnippet(string? text, int at, int radius = 24)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (at < 0) at = 0;
        if (at > text.Length) at = text.Length;

        var start = Math.Max(0, at - radius);
        var len = Math.Min(text.Length - start, radius * 2);
        if (len <= 0) return "";

        var raw = text.Substring(start, len)
            .Replace("\r", "")
            .Replace("\n", "⏎");

        return (start > 0 ? "…" : "") + raw + (start + len < text.Length ? "…" : "");
    }

    // ── 观测 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 记录一轮。**不抛异常**：计量失败绝不能影响对话。
    /// </summary>
    /// <param name="sessionKey">会话键（用于分文件与跨轮比较）。null ⇒ 归入 "default"。</param>
    /// <param name="model">模型名（换模型时前缀必然重建，要能看出来）。</param>
    /// <param name="identity">ChatOptions.Instructions 那部分（identity + 纪律策略）。</param>
    /// <param name="providerText">AIContext.Instructions 那部分（各 Provider 贡献）。</param>
    /// <param name="toolNames">本轮挂载的工具名，**按实际发送顺序**。</param>
    public static PromptTurn Observe(
        string? sessionKey, string? model, string? identity, string? providerText,
        IEnumerable<string>? toolNames)
    {
        var key = string.IsNullOrWhiteSpace(sessionKey) ? "default" : sessionKey!;

        try
        {
            var text = Compose(identity, providerText);
            var tools = toolNames?.ToArray() ?? [];
            var hash = Hash8(text);
            var toolsHash = ToolSetHash(tools);

            var prev = State.GetOrAdd(key, _ => new Prev());
            lock (prev)
            {
                var cold = prev.Hash.Length == 0;
                var lcp = cold ? 0 : CommonPrefix(prev.Text, text);
                var toolsLcp = cold ? 0 : CommonPrefixCount(prev.Tools, tools);
                var changed = cold
                              || !string.Equals(prev.Hash, hash, StringComparison.Ordinal)
                              || !string.Equals(prev.ToolsHash, toolsHash, StringComparison.Ordinal);

                var turn = new PromptTurn(
                    Changed: changed, Cold: cold,
                    InstLcp: lcp, Chars: text.Length, PrevChars: prev.Chars, Hash: hash,
                    ToolsLcp: toolsLcp, ToolsCount: tools.Length, ToolsHash: toolsHash,
                    Model: model,
                    BreakAt: changed && !cold ? BreakSnippet(text, lcp) : "");

                prev.Text = text;
                prev.Tools = tools;
                prev.ToolsHash = toolsHash;
                prev.Hash = hash;
                prev.Chars = text.Length;
                prev.Model = model;

                Volatile.Write(ref _lastAny,
                    new PromptSnapshot(key, model, DateTime.Now, text.Length, hash, tools.Length, toolsHash));

                // 首轮也记一行：它定义了"基线"，后续所有 STABLE 都是相对它而言
                if (changed) Append(key, turn);
                return turn;
            }
        }
        catch
        {
            // 计量是旁路：任何异常都不该冒泡到对话主链
            return new PromptTurn(false, true, 0, 0, 0, "", 0, 0, "", model, "");
        }
    }

    /// <summary>某个会话最近一次的快照；没有则 null。</summary>
    public static PromptSnapshot? Last(string? sessionKey)
    {
        var key = string.IsNullOrWhiteSpace(sessionKey) ? "default" : sessionKey!;
        if (!State.TryGetValue(key, out var p)) return null;
        lock (p)
            return p.Hash.Length == 0
                ? null
                : new PromptSnapshot(key, p.Model, DateTime.Now, p.Chars, p.Hash, p.Tools.Length, p.ToolsHash);
    }

    /// <summary>测试/换会话用：清空进程内状态（不影响已落盘的日志）。</summary>
    public static void Reset()
    {
        State.Clear();
        Volatile.Write(ref _lastAny, null);
    }

    /// <summary>可读的一行（日志与门禁共用同一口径）。</summary>
    public static string Describe(PromptTurn t)
    {
        var sb = new StringBuilder();
        sb.Append(t.Cold ? "COLD" : t.Changed ? "CHANGED" : "STABLE");
        sb.Append($" inst={t.Chars}@{t.Hash}");
        sb.Append($" tools={t.ToolsCount}@{t.ToolsHash}");

        if (!t.Cold && t.Changed)
        {
            sb.Append($" lcp={t.InstLcp}/{t.PrevChars}({t.ReuseRatio:P0})");
            sb.Append($" toolsLcp={t.ToolsLcp}/{t.ToolsCount}");
            if (t.BreakAt.Length > 0) sb.Append($" break=\"{t.BreakAt}\"");
        }

        if (!string.IsNullOrWhiteSpace(t.Model)) sb.Append($" model={t.Model}");
        return sb.ToString();
    }

    // ── 内部 ──────────────────────────────────────────────────────────

    private static string Compose(string? identity, string? providerText)
    {
        if (string.IsNullOrEmpty(identity)) return providerText ?? "";
        if (string.IsNullOrEmpty(providerText)) return identity;
        return identity + "\n\n" + providerText;
    }

    private static void Append(string key, PromptTurn turn)
    {
        if (!Persist) return;

        try
        {
            var safe = SafeName(key);
            var rel = Path.Combine("PromptCache", safe + ".log");
            var full = Core.Helpers.AppLogFiles.PathOf(rel);

            // 新会话文件出现时才扫目录：Web 多会话下会话数会涨，
            // 不设上限就会攒出成千上万个小文件（EnforceRetention 只清 archive，不管这里）。
            if (!File.Exists(full)) PruneDirectory();

            Core.Helpers.AppLogFiles.AppendLine(rel, $"{DateTime.Now:HH:mm:ss} {Describe(turn)}");
            Trim(full);
        }
        catch { /* 落盘失败不影响计量 */ }
    }

    /// <summary>只保留最近 <see cref="MaxFiles"/> 个会话文件。</summary>
    public const int MaxFiles = 80;

    private static void PruneDirectory()
    {
        try
        {
            var dir = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "PromptCache");
            if (!Directory.Exists(dir)) return;

            lock (FileGate)
            {
                var stale = new DirectoryInfo(dir).GetFiles("*.log")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Skip(MaxFiles)
                    .ToArray();

                foreach (var file in stale)
                    try { file.Delete(); } catch { }
            }
        }
        catch { }
    }

    private static void Trim(string full)
    {
        try
        {
            if (!File.Exists(full)) return;

            lock (FileGate)
            {
                var lines = File.ReadAllLines(full);
                if (lines.Length <= MaxLogLines) return;

                // 保留最后 MaxLogLines 行；写临时文件再替换，避免读到半截
                var tmp = full + ".tmp";
                File.WriteAllLines(tmp, lines[^MaxLogLines..]);
                File.Move(tmp, full, overwrite: true);
            }
        }
        catch { }
    }

    /// <summary>会话键里可能有 GUID / 路径分隔符，落成文件名前要洗一遍。</summary>
    internal static string SafeName(string key)
    {
        var sb = new StringBuilder(key.Length);
        foreach (var ch in key)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');

        var name = sb.ToString().Trim('_');
        if (name.Length == 0) name = "default";
        return name.Length <= 64 ? name : name[..64];
    }
}
