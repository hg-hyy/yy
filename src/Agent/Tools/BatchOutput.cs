using System.Text;

namespace Agent.Tools;

/// <summary>
/// 批量工具（<c>read_file</c> 多路径 / <c>read_url</c> 多链接）的**结果拼接**。
///
/// <para><b>为什么单独抽出来</b>：顺序、总额度、失败隔离这三件事是批量工具唯一容易做错的地方，
/// 而它们都不依赖真实 IO —— 抽成纯函数就能单测，不必为了验证"第 3 个失败会不会吞掉第 4 个"
/// 去构造一套文件系统或打真网络。</para>
///
/// <para><b>为什么必须有总额度</b>：单条工具的返回值本来有上限（read_file 8000 字符、
/// read_url 8000/24000），但 8 条叠起来就是 6 万字符 —— 一次调用就能把上下文窗口吃掉大半，
/// 比"没并行"更糟。超限时**不静默丢**：明确写出"还有几个没展开、怎么单独读"。</para>
/// </summary>
internal static class BatchOutput
{
    /// <summary>批量结果的默认总字符上限（与单条 read_file 的 8000 相比，约等于"3 个满额文件"）。</summary>
    public const int DefaultMaxTotalChars = 24_000;

    /// <summary>
    /// 按**输入顺序**拼接；累计超过 <paramref name="maxTotalChars"/> 后，剩余条目只计一条说明。
    ///
    /// <para>顺序保证来自调用方（<c>Task.WhenAll</c> 的返回数组与输入同序），这里只负责不重排。</para>
    /// </summary>
    /// <param name="items">(标签, 正文)。标签通常是文件名或 URL。</param>
    /// <param name="maxTotalChars">总字符上限；&lt;=0 表示不限制（仅测试用）。</param>
    public static string Combine(
        IReadOnlyList<(string Label, string Text)> items,
        int maxTotalChars = DefaultMaxTotalChars)
    {
        if (items is null || items.Count == 0) return "";

        var sb = new StringBuilder();
        var used = 0;
        var omitted = 0;

        for (var i = 0; i < items.Count; i++)
        {
            // 已经触发过上限：后面的全部只计数，不再展开
            if (omitted > 0) { omitted++; continue; }

            var label = string.IsNullOrWhiteSpace(items[i].Label) ? "(未命名)" : items[i].Label;
            var text = items[i].Text ?? "";
            var header = $"### [{i + 1}/{items.Count}] {label}\n";

            // 第一条永远展开（哪怕它自己就超限）——否则批量读一个超大文件会得到空结果
            if (used > 0 && used + header.Length + text.Length > maxTotalChars)
            {
                omitted = 1;
                continue;
            }

            sb.Append(header).Append(text).Append("\n\n");
            used += header.Length + text.Length + 2;
        }

        if (omitted > 0)
        {
            sb.Append($"…（还有 {omitted} 个未展开：本次批量输出已达 {maxTotalChars} 字符上限。")
              .Append("需要哪个就用单条方式再读一次，或缩小范围。）\n");
        }

        return sb.ToString().TrimEnd();
    }
}
