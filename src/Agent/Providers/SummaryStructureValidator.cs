namespace Agent.Providers;

/// <summary>结构化摘要的校验结果（2026-12-09）。</summary>
public sealed record SummaryValidation(bool Valid, IReadOnlyList<string> Missing)
{
    /// <summary>六段都齐。</summary>
    public static readonly SummaryValidation Ok = new(true, Array.Empty<string>());
}

/// <summary>
/// 摘要结构校验（2026-12-09，真跑验证后的补丁）。
///
/// <para><b>为什么需要</b>：真跑发现摘要模型（u2-flash）遵守度波动大 —— 有时完整输出六段，
/// 有时只写"添加到历史"或一个问号。提示词再怎么写也压不住模型本身的波动。
/// 这里在摘要调用外层做一次**可证伪的校验**：缺关键段就判 invalid，让装饰器重试一次。</para>
///
/// <para><b>为什么只校验"六段标题"而不是内容质量</b>：内容对不对无法机器判定（那是语义问题），
/// 但"有没有按约定结构输出"是可判定的。结构在 ⇒ 模型至少读了提示词；结构不在 ⇒ 明确重试。
/// 校验器只做低门槛检查，避免误判把本来合格的摘要打回。</para>
///
/// <para><b>中英文都认</b>：本地模型可能用中文标题（"①目标与用户原话"），
/// 国际模型用英文（"GOAL AND USER'S OWN WORDS"）。两种都算命中。</para>
/// </summary>
public static class SummaryStructureValidator
{
    /// <summary>六段的别名（任意一组命中即算该段存在）。</summary>
    private static readonly (string Key, string[] Aliases)[] Sections =
    [
        ("目标/用户原话", ["GOAL", "USER'S OWN WORDS", "用户原话", "目标与用户", "诉求"]),
        ("技术决策", ["TECHNICAL CONTEXT", "DECISIONS", "技术判断", "技术决策", "已定决策"]),
        ("文件与代码", ["FILES AND CODE", "文件与代码", "文件/代码"]),
        ("错误与修复", ["ERRORS AND FIXES", "错误与修复", "错误与修法", "错误："]),
        ("当前状态与待办", ["CURRENT STATE", "OPEN TODOS", "当前状态", "待办", "未完成"]),
        ("下一步", ["NEXT STEP", "下一步"]),
    ];

    /// <summary>
    /// 校验摘要文本。剥掉 Markdown 标记后匹配 ——
    /// 真跑里模型把"QaWorkspace 以外"写成 `` `QaWorkspace` 以外 ``，
    /// 字面 Contains 会假阴性（这是检查器缺陷，不是摘要质量问题）。
    /// </summary>
    public static SummaryValidation Validate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new SummaryValidation(false, Sections.Select(s => s.Key).ToArray());

        var plain = text.Replace("`", "").Replace("**", "").Replace("*", "");
        var missing = new List<string>();

        foreach (var (key, aliases) in Sections)
        {
            if (!aliases.Any(a => plain.Contains(a, StringComparison.OrdinalIgnoreCase)))
                missing.Add(key);
        }

        return missing.Count == 0
            ? SummaryValidation.Ok
            : new SummaryValidation(false, missing);
    }

    /// <summary>
    /// 重试时追加到提示词尾部的补强指令。只列缺失段，不重复整段提示词 ——
    /// 重复会让模型把长提示词当噪音，反而更容易忽略关键要求。
    /// </summary>
    public static string BuildRetryInstruction(IReadOnlyList<string> missing)
    {
        if (missing.Count == 0) return "";

        return "\n\n[RETRY] Your previous summary was missing these required sections: "
             + string.Join("、", missing)
             + ". Produce the complete six-section summary now, with the exact headings. "
             + "Do not narrate the retry; output the summary only.\n"
             + "上次摘要缺少以下段落，请重新输出完整六段（用明确标题），不要解释重试本身："
             + string.Join("、", missing) + "。";
    }
}
