using System;
using System.Collections.Generic;
using System.Linq;
using Agent.Services;
using Core.Models;

namespace Agent.Tools;

/// <summary>
/// 「这一轮该派给谁」的**确定性**判据（2026-11-15 P1）。
///
/// ★ 为什么不用 LLM 路由：让主 Agent 先花一次调用判断派谁，等于给每个任务加一轮
///   完整推理 + 一次工具循环；而工具和意图本来就有一份现成的确定性词表
///   （<see cref="ToolRoutingCatalog.MatchGroups"/>）。这里直接复用它，零额外调用。
///
/// ★ 边界：只产出**建议**，不强制、不拦截、不改工具池、不改授权判定。
///   P2 起 <see cref="HasUsableTools"/> 收到的 availableTools 是**子 Agent 自己的工具池**
///   （由 SubAgentToolGrant 按「定义即授权」算出），不再拿父白名单代替；
///   策略本身仍与授权解耦，主 Agent 也可用 ListSubAgents 查详情或判断「一步能做完」而自己干。
///
/// ★ 纯函数：<see cref="Recommend"/> / <see cref="BuildHint"/> / <see cref="HasUsableTools"/>
///   都不碰磁盘、UI、注册表状态，便于单测与契约钉住。
/// </summary>
public static class SubAgentRoutePolicy
{
    public const string TestExecutor = "test-executor";
    public const string ArtifactBuilder = "artifact-builder";
    public const string RequirementsAnalyst = "requirements-analyst";
    public const string ArchitectureReader = "architecture-reader";
    public const string ElectricalDrafting = "electrical-drafting";
    public const string SecurityScanner = "security-scanner";
    public const string OpsRunner = "ops-runner";
    public const string ControlEngineer = "control-engineer";

    /// <summary>
    /// 全部产品自带子 Agent 的 key，**顺序固定**。
    /// <para>推荐结果按这个顺序输出：HashSet 的枚举顺序不稳定，而提示词是逐字进前缀缓存的，
    /// 同一句话每轮给出不同顺序会把缓存打散。</para>
    /// </summary>
    public static readonly string[] AllAgentKeys =
    [
        TestExecutor, ArtifactBuilder, RequirementsAnalyst, ArchitectureReader,
        ElectricalDrafting, SecurityScanner, OpsRunner, ControlEngineer,
    ];

    /// <summary>展示名只用于提示文案，key 才是唯一标识。</summary>
    private static readonly Dictionary<string, string> DisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        [TestExecutor] = "测试执行",
        [ArtifactBuilder] = "产物生成",
        [RequirementsAnalyst] = "需求分析",
        [ArchitectureReader] = "架构阅读",
        [ElectricalDrafting] = "电气出图",
        [SecurityScanner] = "安全扫描",
        [OpsRunner] = "主机运维",
        [ControlEngineer] = "自控工程",
    };

    /// <summary>
    /// 意图组 → 推荐子 Agent。只挑**精准组**：RouteGeneral / RouteCommand 这类
    /// 「帮我 / python / 跑一下」几乎每句话都命中，把它们列进来等于每轮都劝主 Agent 派活，
    /// 反而制造委派开销与噪声。
    /// </summary>
    private static readonly (string Group, string Key)[] GroupRoutes =
    [
        (IntentLexicon.RouteGenerate, ArtifactBuilder),
        (IntentLexicon.RouteResourceSelect, ArtifactBuilder),
        (IntentLexicon.RouteTestRun, TestExecutor),
        (IntentLexicon.RouteStepControl, TestExecutor),
        (IntentLexicon.RouteSecurityScan, SecurityScanner),
        (IntentLexicon.RouteTerminal, OpsRunner),
        (IntentLexicon.RouteMcp, OpsRunner),
    ];

    /// <summary>
    /// 词库意图 → 推荐子 Agent。这些 intent 不挂工具（见 DispatchControl / DispatchDrafting），
    /// 或本来就是 SOP/动作词（ActProtocol / FlowRemote / SecOps），复用它们不新增第二份词表。
    /// </summary>
    private static readonly (string Intent, string Key)[] IntentRoutes =
    [
        (IntentLexicon.DispatchControl, ControlEngineer),
        (IntentLexicon.DispatchDrafting, ElectricalDrafting),
        (IntentLexicon.DispatchRequirements, RequirementsAnalyst),
        (IntentLexicon.DispatchArchitecture, ArchitectureReader),
        (IntentLexicon.ActProtocol, ControlEngineer),
        (IntentLexicon.FlowRemote, OpsRunner),
        (IntentLexicon.SecOps, OpsRunner),
    ];

    public const string HintMarker = "[委派路由]";

    /// <summary>
    /// 按用户文本算出推荐的子 Agent key（有序、去重、无副作用）。
    /// 命中来源只有两处：工具路由命中的组、词库里的委派/SOP 意图。
    /// </summary>
    public static IReadOnlyList<string> Recommend(string? userText)
    {
        if (string.IsNullOrWhiteSpace(userText)) return Array.Empty<string>();

        var hit = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in ToolRoutingCatalog.MatchGroups(userText))
            foreach (var (g, key) in GroupRoutes)
                if (string.Equals(group, g, StringComparison.OrdinalIgnoreCase)) hit.Add(key);

        foreach (var (intent, key) in IntentRoutes)
            if (IntentLexicon.Matches(userText, intent)) hit.Add(key);

        return AllAgentKeys.Where(hit.Contains).ToArray();
    }

    /// <summary>
    /// 每个 key 至少有一条确定性命中路径（看门人用）。
    /// 新增定义却忘了接路由 = 它永远只会出现在全量目录里，等于没接进派发体系。
    /// </summary>
    public static IReadOnlyList<string> KeysWithoutAnyProbe(IEnumerable<string>? sampleTexts = null)
    {
        var probes = (sampleTexts ?? DefaultProbes).ToArray();
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in probes)
            foreach (var key in Recommend(text)) covered.Add(key);
        return AllAgentKeys.Where(k => !covered.Contains(k)).ToArray();
    }

    /// <summary>覆盖自检用的样例句：一句话对应一个领域的典型说法。</summary>
    public static readonly string[] DefaultProbes =
    [
        "执行用例：把登录用例集跑一遍，回报失败清单",
        "生成一批测试用例并出测试报告",
        "分析这份 PRD 的需求，梳理测试点与疑问",
        "读一下系统架构与设计方案，理清模块和接口",
        "画一张电气原理图并校验",
        "起扫并看扫描报告里的漏洞",
        "ssh 连一下远程主机，看看磁盘",
        "写一段 PLC 梯形图，配置 IO 表",
    ];

    /// <summary>生成注入主 Agent 的短提示。空推荐返回空串 = 本轮零成本，不进 Instructions。</summary>
    public static string BuildHint(IReadOnlyList<string> keys)
    {
        if (keys == null || keys.Count == 0) return string.Empty;

        var list = string.Join("、", keys.Select(k =>
            DisplayNames.TryGetValue(k, out var label) ? $"{k}（{label}）" : k));

        return $"{HintMarker} 本轮命中专职子 Agent：{list}。"
             + "多步、需要独立上下文的活优先用 StartSubAgent 派给它们；一步能做完的自己做，别硬派。"
             + "派前看 ListSubAgents 的「本次不可用」标记，被停用或目录里没有的 key 不要派。";
    }

    /// <summary>
    /// 该子 Agent 在**自己的授权池**里是否至少还有一个真能用的**领域**工具。
    /// <para>为什么需要：某个定义声明的工具全被 DisabledTools 否决、或名字全拼错时，
    /// 主 Agent 收到「派给它」的提示只会派出去再拿一句「缺工具」回来 —— 白烧一整段委派。</para>
    /// <para>★ P2：传进来的不再是父白名单。聊天模式主 Agent 没勾扫描工具，但子 Agent
    /// 按定义独立授权拿得到，这时应当照常推荐（这正是 P2 要解的场景）。</para>
    /// <para>★★ 与 CatalogForPrompt 的「本次不可用」判据**方向不同**：目录里把黑板/委派框架
    /// 工具排除，是为了不误报它们「不可用」（它们确实一直可用）；这里把它们排除，是因为
    /// 一个只会读写黑板的子 Agent 干不了任何实际的活。两边共用同一份
    /// <see cref="AgentRegistry.SpecialTools"/> 名单，但一个算「不报错」、一个算「不算能力」。</para>
    /// </summary>
    public static bool HasUsableTools(AgentDescriptor descriptor, IReadOnlySet<string> availableTools)
    {
        var domain = descriptor.Tools
            .Where(t => !AgentRegistry.SpecialTools.Contains(t))
            .ToArray();
        if (domain.Length == 0) return false;   // 纯黑板/纯框架定义不该被推荐
        return domain.Any(t => availableTools.Contains(t));
    }
}
