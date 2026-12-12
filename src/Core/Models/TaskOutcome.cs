using System;
using System.Linq;

namespace Core.Models;

/// <summary>
/// 定时任务（TaskAgent）执行结论的判读（2026-11-19）。
///
/// <para><b>为什么必须有这一层</b>：定时任务原来是"<c>SendAsync</c> 没抛异常就算 Completed"。
/// 而 <c>SendAsync</c> 返回的是**模型的一句自然语言**，不是工具结果 —— 工具明明返回
/// "错误：浏览器未就绪"、或者"通过 11 / 失败 1"，任务照样记 <c>Completed</c>。
/// 无人值守场景下这是最坏的假绿：用户每天看任务状态是绿的，而报告里根本没有数据。</para>
///
/// <para><b>为什么用标记而不是解析自然语言</b>：判"回复里有没有'失败'二字"必然误判 ——
/// 模型会说"本次执行没有失败"、"失败原因已修复"。所以在 prompt 里要求它以固定标记结尾，
/// 解析标记是确定的；标记缺失时才退回关键字判据，并把"没有标记"本身当成可疑信号记进结果。</para>
/// </summary>
public static class TaskOutcome
{
    public const string OkMarker = "[TASK_OK]";
    public const string FailMarker = "[TASK_FAIL]";

    /// <summary>提示词里要求模型遵守的结尾格式（单一维护点，改这里就够）。</summary>
    public const string FormatInstruction =
        "执行完成后，**最后一行**必须是下面两种之一（标记原样写，不要加反引号或其它字符）：\n"
        + "  [TASK_OK] <一句话结果，带上关键数字，如：通过 51 / 失败 4>\n"
        + "  [TASK_FAIL] <一句话失败原因>\n"
        + "工具报错、被拒绝、或结果里存在失败项时，一律用 [TASK_FAIL]。";

    /// <summary>
    /// 解析模型回复。返回 <c>Ok=false</c> 表示这一轮应当记为失败。
    ///
    /// <para>判据顺序（先信标记，再信关键字）：标记 → 工具失败前缀 → 明显失败符号 → 默认成功。</para>
    /// </summary>
    public static (bool Ok, string Detail) Parse(string? reply)
    {
        var text = (reply ?? "").Trim();
        if (text.Length == 0)
            return (false, "TaskAgent 没有返回任何内容（可能模型调用失败或超时）");

        // ① 显式标记优先：模型自己声明了结论，不用猜
        var failIdx = text.LastIndexOf(FailMarker, StringComparison.OrdinalIgnoreCase);
        if (failIdx >= 0)
            return (false, Clean(text[(failIdx + FailMarker.Length)..]));

        var okIdx = text.LastIndexOf(OkMarker, StringComparison.OrdinalIgnoreCase);
        if (okIdx >= 0)
            return (true, Clean(text[(okIdx + OkMarker.Length)..]));

        // ② 没有标记：退回关键字判据（说明模型没遵守格式，但结论仍可用）
        var note = "（模型未按格式给出标记，结论由关键字推断）";

        if (ToolError.IsFailureText(text))
            return (false, Clean(text) + note);

        // ❌ / [BLOCKED] 是本项目里既有的失败信号（见 StepWorkflow 的提示词约定）
        if (text.Contains('❌') || text.Contains("[BLOCKED]", StringComparison.OrdinalIgnoreCase))
            return (false, Clean(text) + note);

        return (true, Clean(text) + note);
    }

    /// <summary>取标记后的正文：去掉格式标记、压成一行、限长。</summary>
    private static string Clean(string? s)
    {
        var t = (s ?? "").Trim().Trim('"', '\'', ' ', '\r', '\n', '\t', '。');
        // 反引号是模型给的格式装饰（`通过 12 / 失败 0`），不属于内容；
        // 只 Trim 首尾会留下中间那一半，显示出来像坏了
        t = t.Replace("`", "");
        t = t.Replace("\r", " ").Replace("\n", " ");
        while (t.Contains("  ")) t = t.Replace("  ", " ");
        t = t.Trim();
        if (t.Length == 0) return "(无附加说明)";
        return t.Length > 500 ? t[..500] + "…" : t;
    }
}
