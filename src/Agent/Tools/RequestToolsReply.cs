using System.Text;

namespace Agent.Tools;

/// <summary>RequestTools 回执的四种互斥结果（纯判据用）。</summary>
internal enum ToolsReplyKind
{
    /// <summary>类别/工具名都不认识。</summary>
    Unknown,

    /// <summary>本次真的把新工具加进了挂载集。</summary>
    Loaded,

    /// <summary>目标工具本来就已经挂载可用 —— 必须明确回"直接调用"，否则模型反复请求。</summary>
    AlreadyReady,

    /// <summary>类别对，但该类别里一个工具本轮都没构建（面板没勾 / 依赖未就绪）。</summary>
    NotEnabled,
}

/// <summary>
/// <c>RequestTools</c> 的类别解析与回执判据（2026-12-10）。
///
/// <para><b>为什么要抽纯函数</b>：事故（用户实测，agent 卡在 RequestTools 死循环 34 次）里，
/// 回执把"文件写入"错误归类成"通用执行"，又只看 "本次新加载数" 忽略 "已挂载可用数"，
/// 报出"这些工具本次没有启用" —— 而 CreateFile 明明已在挂载中。模型收到自相矛盾的
/// 信号后反复请求，直到 run-budget 耗尽。这段判据此前埋在 lambda 里、无日志、测不到。</para>
///
/// <para><b>两条不变量</b>：
/// ① 精确类别名（如"文件写入"）必须独占匹配，不能被词表的子串（"文件"）拉进别的组；
/// ② 只要目标工具已挂载可用，回执就是“可直接调用”，绝不报“没启用”。</para>
/// </summary>
internal static class RequestToolsReply
{
    /// <summary>
    /// 解析请求要加载哪些类别。<b>精确类别名独占</b>：description 去空白后完整等于某类别名时
    /// 只返回该类别，不再做子串/词表模糊匹配 —— 否则"文件写入"会同时命中通用执行组
    /// （词表含"文件"），把回执标题带偏成"通用执行"。
    /// </summary>
    /// <param name="description">模型传入的能力类别或工具名。</param>
    /// <param name="catalog">类别 → 工具名目录（与 ToolRoutingCatalog.Groups 同源）。</param>
    /// <param name="matchGroups">词表匹配委托；默认 ToolRoutingCatalog.MatchGroups，测试可注入。</param>
    internal static IReadOnlyList<string> ResolveCategories(
        string? description,
        IReadOnlyDictionary<string, string[]> catalog,
        Func<string, IReadOnlyList<string>>? matchGroups = null)
    {
        var text = (description ?? "").Trim();
        if (text.Length == 0) return [];

        // ① 精确类别名（忽略大小写）→ 独占，杜绝"文件写入"被"文件"子串带跑
        var exact = catalog.Keys.FirstOrDefault(
            k => string.Equals(k, text, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return [exact];

        // ② 退化到模糊匹配：类别名子串 / 组里工具名子串 / 词表命中
        var hits = matchGroups?.Invoke(text) ?? ToolRoutingCatalog.MatchGroups(text);
        return catalog
            .Where(kvp =>
                text.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase)
                || kvp.Value.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase))
                || hits.Contains(kvp.Key, StringComparer.OrdinalIgnoreCase))
            .Select(kvp => kvp.Key)
            .ToList();
    }

    /// <summary>
    /// 回执结果判据。优先级：<see cref="ToolsReplyKind.Loaded"/> &gt;
    /// <see cref="ToolsReplyKind.AlreadyReady"/> &gt; <see cref="ToolsReplyKind.NotEnabled"/>;
    /// 不认识类别时一律 <see cref="ToolsReplyKind.Unknown"/>。
    /// </summary>
    /// <param name="hasCategory">是否解析到了已知类别。</param>
    /// <param name="addedCount">本次新加载进挂载集的工具数。</param>
    /// <param name="alreadyCount">目标类别里本来就已挂载可用的工具数。</param>
    /// <param name="missingCount">目标类别里本轮没构建的工具数。</param>
    internal static ToolsReplyKind Classify(
        bool hasCategory, int addedCount, int alreadyCount, int missingCount)
    {
        if (!hasCategory) return ToolsReplyKind.Unknown;
        if (addedCount > 0) return ToolsReplyKind.Loaded;
        if (alreadyCount > 0) return ToolsReplyKind.AlreadyReady;
        return ToolsReplyKind.NotEnabled;
    }

    /// <summary>
    /// 生成回执文本。<b>AlreadyReady 分支必须列出工具名并说"直接调用"</b> ——
    /// 这是解开"回执说没启用 / 单工具查询又说已挂载"矛盾的关键。
    /// </summary>
    internal static string Build(
        ToolsReplyKind kind,
        string category,
        IReadOnlyList<string> added,
        IReadOnlyList<string> alreadyMounted,
        IReadOnlyList<string> missing,
        string categoryList)
    {
        var addedNames = added.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var readyNames = alreadyMounted.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var missingNames = missing.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        switch (kind)
        {
            case ToolsReplyKind.Loaded:
                var note = missingNames.Count > 0
                    ? $"\n（另有 {string.Join("、", missingNames)} 本次没有启用：需要它们请让用户在工具面板勾选。）"
                    : "";
                return $"已加载：{string.Join("、", addedNames)}{note}";

            case ToolsReplyKind.AlreadyReady:
                // ★ 核心修复：明确告诉模型"这些工具已在挂载中、直接按名字调用"，
                //   不要再绕回 RequestTools。同时把没启用的一并说清，杜绝自相矛盾。
                var readyNote = missingNames.Count > 0
                    ? $"\n（另有 {string.Join("、", missingNames)} 本次没有启用，需要它们请让用户在工具面板勾选；"
                      + $"但下面这些已可用，先用它们继续，不要卡住。）"
                    : "。不需要再请求一次。";
                return $"「{category}」里这些工具已经在挂载中，可直接按名字调用：{string.Join("、", readyNames)}{readyNote}";

            case ToolsReplyKind.NotEnabled:
                return $"「{category}」里这些工具本次没有启用：{string.Join("、", missingNames)}。\n"
                     + "它们不是不存在，而是构建这一轮 Agent 时没被勾选（右侧「工具」面板）或依赖未就绪。"
                     + "请把这个情况如实告诉用户、请他在面板里勾选后重试——不要回答说「没有这个功能」，也不要改用手写脚本硬凑。";

            default:
                return $"没有「{category}」这个类别，也不是已知工具名。可用类别：{categoryList}。\n"
                     + "如果只知道要做什么、不知道属于哪一类：用 FindTools(关键词) 先查名字，再 RequestTools(名字) 加载。";
        }
    }
}
