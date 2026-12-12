using Core.Interfaces;
using Core.Models;
using Core.Services;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System.Text;
using System.Text.RegularExpressions;

namespace Agent.Providers;

/// <summary>
/// 知识型技能注入（Markdown 知识 → 提示词）。
///
/// <para><b>2026-11-20 修的四条（都是"看起来能跑、实际不对"的静默故障）</b>：</para>
/// <list type="number">
/// <item><b>把技能包当成知识注入</b>：<c>DefaultSkills/&lt;name&gt;/SKILL.md</c> 与工作区技能包
///   都经 <c>ParseMarkdownSkill</c> 变成 <c>ImplementationType=MARKDOWN</c> ⇒ <c>IsKnowledgeSkill</c> 为真。
///   于是"画电气原理图"可能把 electrical-schematic-gen 的前 500 字当知识塞进提示词——
///   而它真正的正文该由 <c>load_skill</c> 加载。判据：文件名是 SKILL.md 的一律是技能包，不注入。</item>
/// <item><b>中文根本命中不了</b>：描述按空格/中文标点切词，中文描述切出来是整句，
///   退化成"整段包含"；反过来英文取前 3 个词又会被 the/for/document 带偏。
///   改成 <c>keywords:</c>（显式触发词，与 SOP 段落同一套）+ 描述 bigram 合取兜底。</item>
/// <item><b>截断提示指向读不到的入口</b>：旧文案"完整内容可用 ReadFile 获取"没给 category/path，
///   而 ReadFile 只认工作区分类目录 ⇒ 模型照做必然失败，然后反复换路径。
///   现在按文件真实位置给可执行的那一条（工作区内 read_file / 发行库 ReadExternalFile）。</item>
/// <item><b>没有总预算</b>：N 条知识 × 500 字符不封顶，技能一多每轮都在为无关知识付费。</item>
/// </list>
/// </summary>
public class KnowledgeSkillContextProvider : AIContextProvider
{
    private readonly IStorageService _storage;

    /// <summary>单条知识注入上限（字符）。知识型技能是"要点索引"，细节该走 SearchDocs。</summary>
    private const int MaxContentChars = 1000;

    /// <summary>一次注入的总预算（字符）。超了按顺序截断并明确告知还有几条没注入。</summary>
    private const int TotalBudgetChars = 3000;

    public KnowledgeSkillContextProvider(IStorageService storage)
    {
        _storage = storage;
    }

    public override IReadOnlyList<string> StateKeys => ["knowledge_skills"];

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        // 取出当前用户消息文本（过滤掉工具调用等系统消息）
        var userText = context.AIContext.Messages?
            .LastOrDefault(m =>
                m.Role == ChatRole.User &&
                !m.Contents.OfType<FunctionCallContent>().Any() &&
                !m.Contents.OfType<FunctionResultContent>().Any())
            ?.Text ?? string.Empty;

        // 有用户文本时按相关性过滤，无文本时默认不注入（避免首轮无关注入）
        if (string.IsNullOrWhiteSpace(userText))
            return ValueTask.FromResult(new AIContext());

        var relevant = _storage.GetSkills()
            .Where(s => s.IsEnabled && s.IsKnowledgeSkill)
            .Where(s => !IsPackageSkill(s))              // ① 技能包归 load_skill，不当知识
            .Where(s => !string.IsNullOrWhiteSpace(s.Content))
            .Where(s => IsSkillRelevant(userText, s))
            .ToList();

        if (relevant.Count == 0)
            return ValueTask.FromResult(new AIContext());

        var sb = new StringBuilder();
        var omitted = 0;

        foreach (var skill in relevant)
        {
            var header = $"[知识:{skill.Name}]";
            var room = TotalBudgetChars - sb.Length - header.Length - 64;   // 64 ≈ 换行与截断提示的余量
            if (room < 200) { omitted++; continue; }                        // 剩下的塞进来也只是残句

            var content = skill.Content!.Trim();
            if (content.Length > Math.Min(MaxContentChars, room))
            {
                var keep = Math.Min(MaxContentChars, room);
                content = content[..keep] + "\n…（已截断，" + ReadFullHint(skill) + "）";
            }

            sb.AppendLine(header);
            sb.AppendLine(content);
            sb.AppendLine();
        }

        if (omitted > 0)
            sb.AppendLine($"[知识] 另有 {omitted} 条相关知识因预算未注入；需要时用 `ListSkills` 查看，或用 `SearchDocs` 直接检索原文。");

        return ValueTask.FromResult(
            sb.Length > 0
                ? new AIContext { Instructions = sb.ToString().TrimEnd() }
                : new AIContext());
    }

    /// <summary>
    /// 技能包（目录形式，正文是工作流而非知识）判定。
    /// 判据刻意只认文件名：<c>GetSkills</c> 只在"技能包目录"分支会读到 <c>SKILL.md</c>，
    /// 顶层知识文件不可能叫这个名字——加子目录嗅探反而会在用户把包拆开时误判。
    /// </summary>
    internal static bool IsPackageSkill(SkillModel skill)
        => !string.IsNullOrEmpty(skill.FilePath)
           && Path.GetFileName(skill.FilePath).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase);

    /// <summary>截断后给"读全文"的可执行入口。给错入口比不给更糟：模型会照着反复重试。</summary>
    private static string ReadFullHint(SkillModel skill)
    {
        var file = skill.FilePath;
        if (string.IsNullOrEmpty(file)) return "知识正文已截断，可调大注入预算或改用 SearchDocs 检索";

        var name = Path.GetFileName(file);

        if (SkillPaths.IsInReleaseRoot(file))
            return $"全文用 ReadExternalFile(\"{file}\") 读取（每次需审批）";

        // 工作区技能分类目录里的文件（.md 知识 / .json 技能），read_file 按 category+文件名能读；
        // 技能包目录里的文件 path 要带子目录（<包名>/SKILL.md），这里只处理顶层文件。
        return $"全文用 read_file(category=\"SkillTemplates\", path=\"{name}\") 读取";
    }

    /// <summary>
    /// 相关性判定。顺序即优先级：显式 keywords → 名称 → 描述合取。
    /// <para>刻意**不**用"描述里随便一个词命中"：实测那样几乎每句中文都能命中一两条知识，
    /// 而每条都是钱（常驻 token）和噪声（与真实任务无关的指令）。</para>
    /// </summary>
    internal static bool IsSkillRelevant(string userText, SkillModel skill)
    {
        if (string.IsNullOrWhiteSpace(userText) || skill == null) return false;

        // ① 显式触发词（frontmatter keywords:）
        var keywords = SplitKeywords(skill.Keywords);
        if (keywords.Count > 0)
            return keywords.Any(k => userText.Contains(k, StringComparison.OrdinalIgnoreCase));

        // ② 名称全名（中文知识技能最常见的用法：名字就是主题）
        if (skill.Name is { Length: >= 2 } &&
            userText.Contains(skill.Name, StringComparison.OrdinalIgnoreCase))
            return true;

        // ③ 名称里的英文/数字词（长度 ≥3，避免 "test"/"md" 这类噪声）
        foreach (var token in skill.Name.Split([' ', '_', '-', '.', '/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length >= 3 && !IsAsciiStopWord(token) &&
                userText.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // ④ 描述兜底：要求"多个片段同时命中"，单个词不够（挡掉 "用于/支持/文档"）
        return DescriptionMatches(userText, skill.Description);
    }

    private static List<string> SplitKeywords(string? keywords)
        => string.IsNullOrWhiteSpace(keywords)
            ? []
            : keywords.Split([',', '，', ';', '；', '|', ' ', '\t', '\r', '\n'],
                    StringSplitOptions.RemoveEmptyEntries)
                .Select(k => k.Trim())
                .Where(k => k.Length >= 2)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    /// <summary>中文按 2-gram 覆盖率、英文按"≥2 个实词"判定；两条都不做单字/单词语义猜测。</summary>
    internal static bool DescriptionMatches(string userText, string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return false;
        var text = userText.ToLowerInvariant();
        var desc = description.ToLowerInvariant();

        // 英文：≥2 个实词同时出现（单词命中太泛：document / test / report 到处都是）
        var enWords = Regex.Matches(desc, "[a-z][a-z0-9_]{3,}")
            .Select(m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .Where(w => !IsAsciiStopWord(w))
            .Take(12)
            .ToList();
        if (enWords.Count >= 2 && enWords.Count(w => text.Contains(w, StringComparison.Ordinal)) >= 2)
            return true;

        // 中文：连续汉字段的 2-gram，去停用词后要求命中 ≥3 且覆盖率 ≥25%
        var grams = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(desc, @"[\u4e00-\u9fa5]{2,}"))
        {
            var seg = m.Value;
            for (var i = 0; i + 2 <= seg.Length; i++)
            {
                var g = seg.Substring(i, 2);
                if (!ChineseStopGrams.Contains(g)) grams.Add(g);
            }
        }

        if (grams.Count == 0) return false;
        var hit = grams.Count(g => text.Contains(g, StringComparison.Ordinal));
        return hit >= 3 && hit * 4 >= Math.Min(grams.Count, 40);
    }

    /// <summary>英文虚词/元词：它们出现在任何描述里，不携带"这条知识讲什么"的信息。</summary>
    private static readonly HashSet<string> AsciiStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "that", "this", "from", "when", "your", "you",
        "use", "used", "uses", "using", "into", "about", "will", "can", "may", "should",
        "document", "documents", "documentation", "skill", "skills", "file", "files",
        "test", "tests", "testing", "report", "reports", "content", "example",
    };

    private static bool IsAsciiStopWord(string w) => AsciiStopWords.Contains(w);

    /// <summary>中文停用 bigram：出现在任何描述里都不代表主题（"用于/支持/可以…"）。</summary>
    private static readonly HashSet<string> ChineseStopGrams = new(StringComparer.Ordinal)
    {
        "用于", "支持", "可以", "进行", "通过", "以及", "或者", "如果", "需要", "相关",
        "我们", "一个", "这个", "其中", "包括", "基于", "能够", "适用", "帮助", "用来",
        "时候", "使用", "处理", "提供", "完成", "已经", "还是", "就是", "不能", "不会",
    };
}
