using System.Text;

namespace WeComBot.Protocol;

/// <summary>
/// 流式内容的硬约束：**≤ 20480 字节（UTF-8）**（官方文档原文）。
///
/// <para><b>为什么不能按字符截</b>：20480 是字节数，中文 1 字 3 字节。按字符截会把
/// 中文截到 6826 字，而 6827 字就已经超了 —— 超限的帧会被企微拒掉，表现为"最后一段
/// 没发出去、用户看到半句话"。反过来按字节硬切又会把 3 字节的汉字劈成两半，
/// 解出来是 U+FFFD 乱码。所以必须**按字节数、但只在字符边界切**。</para>
/// </summary>
public static class StreamText
{
    /// <summary>官方上限（字节，UTF-8）。</summary>
    public const int MaxBytes = 20480;

    /// <summary>截断后的提示语。要留出空间，别让提示语本身把内容顶超。</summary>
    private const string TruncatedSuffix = "\n\n…（内容过长，已截断）";

    /// <summary>
    /// 流式帧的内容准备（2026-12-11）：中间帧降级为纯文本，最终帧发原文。
    ///
    /// <para><b>为什么中间帧必须降级</b>：企微手机端对 Markdown 是**边收边渲染**的。
    /// 模型写到一半时，代码块围栏 <c>```</c> 还没闭合、加粗 <c>**x</c> 只有一半、
    /// 表格分隔线刚起头——手机端把这些"半截 Markdown"当结构渲染，后续文字全部错乱：
    /// 实测表现是代码块边框外的文字**叠在一起**（用户截图：命令块后"重点看内核报错"
    /// 压在块边框上）。而 <c>finish=true</c> 是终态，内容完整、围栏闭合，可以安全发 Markdown。</para>
    ///
    /// <para><b>为什么不去重前降级</b>：降级只改"发给企微的样子"，不改 <c>StreamAggregator</c>
    /// 里的累积文本和去重判断——否则两次降级结果不同会反复推帧。</para>
    ///
    /// <para><b>丢掉什么、保留什么</b>：去掉围栏/反引号/星号/表格分隔线/标题井号这些
    /// 会触发渲染的标记；保留换行、编号、项目符号和正文——用户流式过程中仍能读到结构，
    /// 只是没有加粗和代码块底色。</para>
    /// </summary>
    public static string ForStream(string? text, bool finish)
    {
        var safe = Truncate(text);
        if (finish || string.IsNullOrEmpty(safe)) return safe;
        // 降级会加行尾换行，可能把贴着上限的内容顶超几个字节 —— 再截一次保底。
        return Truncate(PlainText(safe));
    }

    /// <summary>把半截 Markdown 剥成纯文本：只去标记，不动文字与换行。</summary>
    private static string PlainText(string text)
    {
        var sb = new StringBuilder(text.Length);
        var inFence = false;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                // 围栏行整体丢掉（开和关都不显示），里面的正文照常输出
                inFence = !inFence;
                sb.AppendLine();
                continue;
            }
            // 表格分隔线（| --- | --- |）与分割线（---）：只由 |、-、空格组成。
            // ★ 必须连竖线一起判掉 —— 只判 '-' 会漏掉表格分隔线，手机端照样渲染错乱。
            if (!inFence && trimmed.Length > 0
                && trimmed.All(c => c is '-' or '|' or ' '))
            {
                sb.AppendLine();          // 留空行，不显示
                continue;
            }

            var clean = line
                .Replace("**", "")
                .Replace("`", "")
                .Replace("*", "");

            // 标题标记 "# " / "## " 去掉，保留标题文字
            var hash = 0;
            while (hash < clean.Length && clean[hash] == '#') hash++;
            if (hash > 0 && hash < clean.Length && clean[hash] == ' ')
                clean = clean[(hash + 1)..];

            sb.AppendLine(clean);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 截到 <see cref="MaxBytes"/> 以内，且不劈开多字节字符。
    /// <para>没超就原样返回（不做任何拷贝/规范化）。</para>
    /// </summary>
    public static string Truncate(string? text, int maxBytes = MaxBytes)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (maxBytes <= 0) return "";

        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes <= maxBytes) return text;

        // 预留后缀的空间；后缀本身也可能超（极端 maxBytes），那就退化成纯截断
        var suffixBytes = Encoding.UTF8.GetByteCount(TruncatedSuffix);
        var budget = maxBytes - suffixBytes;
        if (budget <= 0)
        {
            return CutAtCharBoundary(text, maxBytes);
        }

        return CutAtCharBoundary(text, budget) + TruncatedSuffix;
    }

    /// <summary>
    /// 按字节预算切，**只在字符边界落刀**（代理对也不劈）。
    /// <para>实现用 <see cref="Rune"/> 而不是 <c>char</c>：emoji 是代理对，按 char 切会留下半个。</para>
    /// </summary>
    private static string CutAtCharBoundary(string text, int byteBudget)
    {
        var used = 0;
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            if (used + size > byteBudget) break;
            used += size;
            sb.Append(rune.ToString());
        }
        return sb.ToString();
    }
}
