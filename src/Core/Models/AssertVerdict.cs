using System;

namespace Core.Models;

/// <summary>
/// 断言结果的成/败判读（2026-11-19）。
///
/// <para><b>为什么单独抽出来</b>：执行链原来是
/// <c>result.StartsWith("✓") || IsFinishSignal(result)</c>。而 <c>SmartAssert</c> 的返回
/// 根本不以 <c>✓</c> 开头（是 <c>[IFrame] [断言成功]: …</c>），实际是靠
/// <c>IsFinishSignal</c> 里"括号组内含『成功』二字"这条规则命中的。
/// 也就是说：**把 <c>[断言成功]</c> 改成 <c>[断言通过]</c>，所有断言会判失败**，
/// 而且症状是"全批用例突然全红"，看起来像被测系统崩了。判据不该建立在措辞上。</para>
///
/// <para><b>这里定的规则</b>：成功与失败各有一个固定标签，判定只认标签（和明确的前缀符号），
/// 认不出来就返回 <c>null</c> 交由调用方决定 —— **不再用"猜文案"的兜底**。</para>
/// </summary>
public static class AssertVerdict
{
    /// <summary><c>SmartAssert</c> 成功时的固定标签。</summary>
    public const string PassTag = "[断言成功]";

    /// <summary><c>SmartAssert</c> 失败时的固定标签。</summary>
    public const string FailTag = "[断言失败]";

    /// <summary>
    /// 判读一条工具结果。
    /// <list type="bullet">
    /// <item><c>true</c> = 断言通过</item>
    /// <item><c>false</c> = 断言失败</item>
    /// <item><c>null</c> = 不是断言结果（调用方按原逻辑判定）</item>
    /// </list>
    ///
    /// <para><b>失败优先</b>：两条标签同时出现（嵌套断言、结果被拼接）时按失败算 ——
    /// 宁可假红让人去查，也不要假绿把真缺陷放过去。</para>
    /// </summary>
    public static bool? Of(string? result)
    {
        var t = (result ?? "").Trim();
        if (t.Length == 0) return null;

        if (t.Contains(FailTag, StringComparison.Ordinal)) return false;
        if (t.Contains(PassTag, StringComparison.Ordinal)) return true;

        // 兼容带前缀符号的其它工具结果（不是 assert，但语义相同）
        if (t.StartsWith("✗", StringComparison.Ordinal)) return false;
        if (t.StartsWith("✓", StringComparison.Ordinal)) return true;

        return null;
    }

    /// <summary>把判读转成日志/报告里的一句话（null 表示不适用）。</summary>
    public static string Describe(bool? verdict) => verdict switch
    {
        true => "断言通过",
        false => "断言失败",
        _ => "非断言结果",
    };
}
