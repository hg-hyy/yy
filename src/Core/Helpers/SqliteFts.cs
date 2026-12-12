using System.Text;
using System.Text.RegularExpressions;

namespace Core.Helpers;

/// <summary>
/// SQLite FTS5 的中文预处理（2026-12-04，从 <c>Tools.Services.SosFts</c> 提升到 Core）。
///
/// <para><b>它解决什么问题</b>：FTS5 的 <c>unicode61</c> 分词器按「连续的字母/数字」切 token，
/// 而中文没有空格 —— 整段中文会被当成一个巨大 token，等于搜不到。所以入库前把中文按**单字**
/// 切成空格分隔、西文按词切；查询串同样处理后拼成「短语 AND 短语」，相邻才算命中
/// （「会议纪要」→ <c>"会 议 纪 要"</c>）。</para>
///
/// <para><b>为什么在 Core 而不是某个业务模块</b>：这套规则同时服务 SOS 正文搜索与 RAG 文档检索
/// （后者正在接入 BM25 一路）。放在业务模块里会导致「第二份实现」——而中文切分一旦两边不一致，
/// 索引就互相对不上，且**不报错**，只表现为"搜不到"。</para>
///
/// <para><b>为什么不用 <c>tokenize='trigram'</c></b>：trigram 支持子串匹配但**不支持前缀查询**，
/// 索引也更大（3~5×）。逐字预切的召回上限更高（任意子串都能命中），代价只是索引 2~3×，
/// 在小语料下无所谓。测试场景里搜的常常是半个词、一个错误码片段、一段日志原文 ——
/// 召回优先。</para>
///
/// <para><b>为什么不用外部分词（jieba 等）</b>：分词器一旦把「登录失败」切成「登录 / 失败」，
/// 用户搜「录失」就永远搜不到。分词错误是**永久性**的（索引层面就错了），无法靠调权重补救。</para>
///
/// <para>这套规则与 Python 版 pbc-tool 的 <c>fts_tokens</c> / <c>fts_query</c> 完全一致，
/// 两边的索引可以直接对照。</para>
/// </summary>
public static class SqliteFts
{
    /// <summary>CJK 统一表意文字 + 扩展 A + 兼容区。</summary>
    private static readonly Regex CjkRe =
        new(@"[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]", RegexOptions.Compiled);

    /// <summary>
    /// 中文逐字、西文逐词、其余作分隔符。
    /// <para>西文保留 <c>.</c> <c>_</c> <c>-</c> <c>+</c> <c>#</c>：让 <c>CS0246</c> /
    /// <c>v1.2.3</c> / <c>snake_case</c> / <c>C#</c> 保持完整，不被拆成碎片。</para>
    /// </summary>
    public static List<string> Tokens(string? s)
    {
        var tokens = new List<string>();
        var buf = new StringBuilder();

        void Flush()
        {
            if (buf.Length == 0) return;
            tokens.Add(buf.ToString().ToLowerInvariant());
            buf.Clear();
        }

        foreach (char ch in s ?? "")
        {
            if (CjkRe.IsMatch(ch.ToString()))
            {
                Flush();
                tokens.Add(ch.ToString());
            }
            else if (char.IsLetterOrDigit(ch) || ch == '.' || ch == '_' || ch == '-' || ch == '+' || ch == '#')
            {
                buf.Append(ch);
            }
            else
            {
                Flush();
            }
        }

        Flush();
        return tokens;
    }

    /// <summary>入库用的文本：token 之间一个空格。**存进 FTS5 表的就是它，不是原文。**</summary>
    public static string IndexText(string? s) => string.Join(" ", Tokens(s));

    /// <summary>
    /// 查询串 → FTS5 MATCH 表达式。每个输入词包成一段连续短语，词之间 AND。
    ///
    /// <para><b>为什么必须包短语</b>：不包的话 <c>MATCH '登 录'</c> 会命中"登"和"录"分别出现在
    /// 文档两端的结果 —— 单字索引下这是灾难性的假阳性。</para>
    ///
    /// <para><b>注入安全</b>：引号只可能出现在切好的 token 里（<see cref="Tokens"/> 已把
    /// 引号当分隔符丢掉），所以用户输入里的 <c>"</c> / <c>*</c> / <c>NEAR</c> 进不了表达式。</para>
    /// </summary>
    public static string Query(string? q)
    {
        var parts = new List<string>();
        foreach (var term in (q ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var toks = Tokens(term);
            if (toks.Count > 0) parts.Add("\"" + string.Join(" ", toks) + "\"");
        }
        return string.Join(" AND ", parts);
    }

    /// <summary>查询里的「人话」关键词（第一个词原样），用于从原文截片段。</summary>
    public static string FirstTerm(string? q)
    {
        foreach (var term in (q ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            return term;
        return "";
    }

    /// <summary>
    /// 从**原文**里截命中词前后各 <paramref name="context"/> 个字。
    ///
    /// <para><b>为什么不用 FTS5 的 <c>snippet()</c></b>：它作用在逐字切分后的文本上，
    /// 输出会是「会 议 纪 要」这种带空格的碎片，还得把空格还原回去 —— 而还原规则
    /// 一定会在某个边界出错（比如原文本来就有空格）。从原文截窗口没有这个问题。</para>
    /// </summary>
    public static string Snippet(string? body, string? query, int context = 60)
    {
        string text = (body ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (text.Length == 0) return "";

        string term = FirstTerm(query);
        int at = term.Length == 0 ? -1 : text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return text.Length <= context * 2 ? text : text[..(context * 2)] + "…";

        int start = Math.Max(0, at - context);
        int end = Math.Min(text.Length, at + term.Length + context);
        var sb = new StringBuilder();
        if (start > 0) sb.Append('…');
        sb.Append(text, start, end - start);
        if (end < text.Length) sb.Append('…');
        return sb.ToString();
    }
}
