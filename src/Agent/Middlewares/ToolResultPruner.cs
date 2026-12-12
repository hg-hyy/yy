using Core.Helpers;
using System.IO;
using System.Text;

namespace Agent.Middlewares;

/// <summary>
/// 工具结果剪枝：超长输出「保留头尾 + 落盘 + 给可执行指引」，而不是一刀切掉尾部。
///
/// ★★★ 2026-11-14：统一原先散落两处的截断规则。
///
/// 背景（本仓踩过的两个坑）：
///   ① 只留头部会砍掉**结论行**——电气 build/probe 的「异常 0 页，铁律违规 0 条」在输出末尾，
///      中间件砍到 800 后 AI 永远看不到结论，于是反复重跑或误判失败；
///   ② 截断指引必须是**可执行动作**——旧文案「用更精确的选择器重取」用在 read_file 上
///      没有对应参数，AI 只能原样重试同一调用，形成死循环。
///
/// 借鉴 DeepSeek Harness 的 spill 子系统（docs/subsystems/spill.zh.md）：
/// 阈值判断 → 全文落盘 → 返回「首尾片段 + 不透明 locator」，且**落盘失败不能把成功调用变成失败**
/// （尽力而为，退回原样输出）。
/// </summary>
public static class ToolResultPruner
{
    /// <summary>
    /// 内联上限（字符）。超过即剪枝。
    ///
    /// 取值与 <c>BuiltinTools.MaxExecutionOutputChars</c> 对齐——两处不一致会出现
    /// 「工具内已剪到 8000、中间件又按 800 二次砍」的叠加伤害。
    /// </summary>
    public const int InlineLimit = 8000;

    /// <summary>
    /// 保留的头部字符数。覆盖「命令回显 / 参数 / 前几条结果」。
    /// <para>★ 2026-12-11：从 1500 降到 1200，让出预算给尾部（见 <see cref="TailChars"/>）。</para>
    /// </summary>
    public const int HeadChars = 1200;

    /// <summary>
    /// 保留的尾部字符数。覆盖「结论行 / 统计 / 报错栈末尾」——这是最容易被砍丢的部分。
    ///
    /// <para>★ 2026-12-11：从 1500 提到 1800（头尾 40/60）。依据：本类注释里记的两次事故
    /// （「异常 0 页」的结论行、build 失败的错误栈）**都在末尾**，而头部多半是命令回显与
    /// 前几条无关输出 —— 对称切是"看起来公平"，实际上把最贵的信号和噪声按 1:1 分配。</para>
    /// </summary>
    public const int TailChars = 1800;

    /// <summary>
    /// 剪枝。文本未超限时**原样返回同一个引用**（调用方可用 <c>ReferenceEquals</c> 判断是否真的剪了）。
    /// </summary>
    /// <param name="text">工具返回的原始文本。</param>
    /// <param name="toolName">工具名，只用于落盘文件名与提示文案。</param>
    /// <param name="persist">落盘委托：<c>(toolName, fullText) =&gt; locator</c>；失败返回 null。传 null 表示不落盘。</param>
    public static string Prune(string? text, string toolName, Func<string, string, string?>? persist = null)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= InlineLimit) return text!;

        var locator = TryPersist(persist, toolName, text);

        var head = text[..HeadChars];
        var tail = text[^TailChars..];

        var sb = new StringBuilder(head.Length + tail.Length + 400);
        sb.Append(head);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine($"…[输出过长：原长 {text.Length} 字符，此处保留头部 {HeadChars} / 尾部 {TailChars} 字符" +
                      (locator is null ? "；全文未能落盘，请看首尾判断是否需要重跑（可加筛选条件缩小输出）" : "；全文已落盘") + "]…");

        if (locator is not null)
        {
            // ★★ 2026-11-15（P1）：locator 必须渲染成**可执行调用**，不能只说"去读这个文件"。
            //   形如 "toolout/x.txt" ⇒ 拆成 category="toolout" + path="x.txt"。
            //   对应地，BuiltinTools.ExecuteReadFileAsync 增加了日志目录兜底（TryResolveLogsPath），
            //   两边合起来才是通的：旧写法给的 "toolout/x.txt" 被当 category 解析、必然失败，
            //   模型拿不到全文只能原样重跑（正是本类要消灭的死循环）。
            var sep = locator.IndexOf('/');
            var cat = sep > 0 ? locator[..sep] : "Logs";
            var file = sep > 0 ? locator[(sep + 1)..] : locator;
            sb.AppendLine($"[读全文：read_file(category=\"{cat}\", path=\"{file}\")；超 8000 字符用 offset 续读。" +
                          "确实需要重新执行时请先加筛选条件缩小范围，不要原样重试同一调用]");
        }
        else
        {
            sb.AppendLine("[读全文请按首尾判断；确实需要重新执行时请先加筛选条件缩小范围，不要原样重试同一调用]");
        }

        sb.AppendLine();
        sb.Append(tail);

        return sb.ToString();
    }

    /// <summary>
    /// 默认落盘：写到应用日志目录的 <c>toolout/</c> 下，返回相对于日志根目录的路径。
    /// 失败一律返回 null——**剪枝是优化，不是功能**，不能因为它让成功调用变失败。
    /// </summary>
    public static string? PersistToLogs(string toolName, string fullText)
    {
        try
        {
            var dir = Path.Combine(AppLogFiles.LogsDirectory, "toolout");
            Directory.CreateDirectory(dir);

            var safeTool = new string((toolName ?? "tool")
                .Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_')
                .ToArray());
            var fileName = $"{safeTool}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt";
            var path = Path.Combine(dir, fileName);

            File.WriteAllText(path, fullText, Encoding.UTF8);
            return "toolout/" + fileName;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryPersist(Func<string, string, string?>? persist, string toolName, string text)
    {
        if (persist is null) return null;
        try { return persist(toolName, text); }
        catch { return null; }
    }
}
