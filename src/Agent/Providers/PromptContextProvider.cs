using Agent.Services;
using Agent.Tools;
using Core.Enums;
using Core.Interfaces;
using Microsoft.Agents.AI;
using System.Text;
using System.Text.RegularExpressions;

namespace Agent.Providers;

public sealed class PromptContextProvider : OnDemandContextProvider
{
    private readonly IPromptService _promptService;
    private readonly IStudioInterface _defaultAppContext;
    private readonly IStorageService _storage;
    private readonly List<string> _enabledTools;
    private readonly string _promptType;

    /// <summary>
    /// 会话级上下文（2026-11-22）。提示词里的 <c>{productName}</c> / <c>{versionNumber}</c>
    /// 必须反映"这个会话选的产品"，写成进程级字段时永远是 <c>Unknown/v1</c> ——
    /// 实测后果：方案其实生成到了正确目录，模型看着提示词里的 Unknown/v1 反而怀疑
    /// "产物被路由到别的工作区"，然后花两三轮去核对路径。
    /// </summary>
    private IStudioInterface _appContext => Core.Services.ScopedAppContext.Current ?? _defaultAppContext;

    public PromptContextProvider(
        IPromptService promptService,
        IStudioInterface appContext,
        IStorageService storage,
        List<string> enabledTools,
        string promptType = "role")
    {
        _promptService = promptService;
        _defaultAppContext = appContext;
        _storage = storage;
        _enabledTools = enabledTools ?? new List<string>();
        _promptType = promptType;
    }

    protected override string[][] TriggerGroups => [];
    protected override bool AlwaysInject => false;

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var (header, _) = BuildSections();

        // ★★★ 2026-11-15(P1,K1):本类只输出**稳定部分**(角色定义 + 环境上下文 + 工具挂载声明).
        //
        //   旧实现把"按用户问题筛出来的 SOP 段落"也拼进这里,而本类排在 Provider 链**第一位**
        //   (AgentFactory 的"① 稳定块")⇒ Instructions 是 a+"\n"+b 顺序拼接,缓存是**前缀**匹配,
        //   第一段每问都变 = 每问从第一个 token 开始失效,后面十几个 Provider 的稳定前缀全白攒.
        //
        //   现在按变化频率拆开:
        //     · 这里(链首)→ 角色定义 / 占位符填充结果 / 工具挂载声明(不变)
        //     · SopSectionContextProvider(链尾)→ 匹配到的 ### 段落(每问变,只牺牲自己这一段)
        var sb = new StringBuilder(header);

        // 工具按需挂载声明
        // ★★ 2026-11-14:删掉"允许使用的工具: [41 个名字]".
        //   这份名单是 ChatOptions.Tools 里那批函数的**名字复述**——函数定义自带
        //   name/description/schema,模型本来就能看到;再列一遍等于每轮为同一份信息
        //   付两次 token(AgentFactory 早在 2026-10-31 就因同样理由删过 AppContextProvider
        //   那一处,这里漏了).更糟的是:现在工具按意图动态挂载,静态名单会把
        //   "本轮没挂的工具"也列出来,诱导模型直接调用一个不存在的函数.
        //   _enabledTools 仍然保留给 ScrubDisabledToolInstructions 用(那是白名单,
        //   不是本轮挂载集),但绝不再进 Instructions.
        sb.AppendLine("\n## 【重要：工具按需挂载】");
        sb.AppendLine("本轮只挂载了与当前任务相关的工具；请以请求中实际给出的函数定义为唯一能力清单，不要凭记忆假设某个工具存在。");
        // ★ 措辞与 RequestTools 的真实能力对齐(它按类别加载,类别清单见该工具的描述).
        //   动态挂载后这一步是唯一兜底:意图没匹配上时,模型必须能自己把缺的能力要回来.
        sb.AppendLine(" If the tool you need is not available in this turn, call RequestTools first with its capability category (e.g. 通用执行 / 文件读取 / 命令执行 / 浏览器 / 联网搜索 / GitHub / 子Agent / 性能测试), then use the newly loaded tools to complete the task.");

        // ★ 2026-10-31:**删掉"会话内指纹去重"**.
        //
        // 旧实现:内容与上一轮相同就 return new AIContext() 跳过注入.
        // 问题:这里返回的是 AIContext.**Instructions** —— 它只作用于本次请求,
        // 不进对话历史(AgentFactory 自己写着"Instructions 每轮随请求发送,
        // 不落历史").所以"跳过"不是省掉重复内容,而是**从第 2 轮起把 SOP
        // 和"工具声明 / 能力清单"整个从请求里删掉**:模型不再知道自己该按什么
        // SOP 干活,也不知道哪些工具可用,只能凭历史猜.
        // 用户侧的表现就是"提示词优化没效果 / 越聊越不听话",而 token 表上的
        // 数字确实降了 —— 降的是必要的系统提示.
        // 现在每轮都带.
        return ValueTask.FromResult(new AIContext { Instructions = sb.ToString() });
    }

    /// <summary>
    /// 取当前提示词解析出来的"头部 + 段落".供 <see cref="SopSectionContextProvider"/> 复用,
    /// 避免同一个请求里把文件读 + 占位符替换 + 正则切分做两遍.
    /// </summary>
    internal (string Header, List<PromptSection> Sections) BuildSections()
    {
        string raw = _promptService.GetPrompt(_promptType);
        string filled = ApplyPlaceholders(raw);
        string scrubbed = ScrubDisabledToolInstructions(filled, _enabledTools);
        return ParseSections(scrubbed);
    }

    // --- 核心逻辑 A: 占位符替换 ---
    private string ApplyPlaceholders(string prompt)
    {
        var prod = _appContext.CurrentProductModel;
        var productName = prod?.ProductName ?? "Unknown";
        // 版本同样按"实例上的活动版本 → 会话作用域"取：远程会话没有 UI 去设 ActiveVersionModel
        var versionNumber = prod?.ActiveVersionModel?.VersionNumber;
        if (string.IsNullOrWhiteSpace(versionNumber))
            versionNumber = Core.Services.ScopedProduct.Current?.Version;
        if (string.IsNullOrWhiteSpace(versionNumber)) versionNumber = "v1";

        // ★ 2026-12-09（麒麟部署实测）：没有选工作区时 `IStorageService.WorkspaceRoot` 是 **null**，
        //   直接 Path.Combine 会抛 "Value cannot be null. (Parameter 'path1')" ——
        //   全新数据根的宿主（服务端/CLI 首次启动）连第一句话都发不出去，而报错完全看不出是"没工作区"。
        //   这里退回数据根下的默认 Workspaces，占位符至少是一个**可读**路径。
        var workspaceRoot = _storage.WorkspaceRoot;
        var projectBase = string.IsNullOrWhiteSpace(workspaceRoot)
            ? Path.Combine(Core.Services.DataRoot.Resolve(), "Workspaces", productName, versionNumber)
            : Path.Combine(workspaceRoot, productName, versionNumber);

        // 同理：模板目录也依赖工作区，没有工作区时 GetFolder 直接抛。
        // 提示词里的 {skillsDirectory} 是给模型看的路径，退化成项目内的 Skills 比让整轮失败好。
        string skillsDirectory;
        try { skillsDirectory = _storage.GetFolder("", "", FolderCategory.SkillTemplates); }
        catch { skillsDirectory = Path.Combine(projectBase, "Skills"); }

        return prompt
           .Replace("{productName}", productName)
           .Replace("{versionNumber}", versionNumber)
           .Replace("{productId}", prod?.ProductId.ToString() ?? "0")
           .Replace("{projectBasePath}", projectBase)
           .Replace("{skillsDirectory}", skillsDirectory)
           .Replace("{terminalPath}", Path.Combine(projectBase, "TestScripts"))
           .Replace("{categories}", string.Join(" | ", BuiltinTools.AllCategoryNames));
    }

    // --- 核心逻辑 B: 工具清洗 (Scrubbing) ---
    /// <summary>
    /// ★★★ 2026-11-15(P1):把"点名了禁用工具"的 SOP 行**改成占位文本**,而不是整行删掉.
    ///
    /// <para><b>为什么不能删行</b>:SOP 是有序列表.删掉第 2 步会留下"1 → 3 → 4",
    /// 模型要么自己编一个第 2 步,要么把整段流程理解成两步 —— 这正是"删出语义断裂".
    /// 替换成 <see cref="ToolGapPolicy.DisabledStepPlaceholder"/> 后:行还在,序号还连续,
    /// 模型能明确读到"这一步现在做不了",也知道自己不该硬凑.</para>
    ///
    /// <para><b>★★ 2026-11-15(P1 补刀):为什么不再按"调用 / 使用 / 执行"筛行</b>.
    /// 旧实现只处理含这三个动作词的行 —— 于是 SOP 里写成"用 ConnectHost 连主机"
    /// ("用"不是"使用"),"ConnectHost 连接主机"这类行**整行漏过**:工具已经被禁用,
    /// 提示词照旧把它当可用能力推荐.判据改成"整行里出现了核心工具名就替换":
    /// 这些名字是唯一的 CamelCase 标识符,误伤概率极低;而**标题行(# 开头)跳过**,
    /// 免得把 "### GenerateTestPlan 说明" 这种结构标题改成一个占位短语(标题不是"步骤").</para>
    /// </summary>
    internal string ScrubDisabledToolInstructions(string text, List<string> enabledTools)
    {
        var lines = text.Split('\n');
        var result = new List<string>();

        foreach (var line in lines)
        {
            // 标题行是结构,不是可执行步骤:改了会把章节名变成占位文本
            if (line.TrimStart().StartsWith('#'))
            {
                result.Add(line);
                continue;
            }

            result.Add(ReplaceDisabledTools(line, enabledTools));
        }
        return string.Join("\n", result);
    }

    /// <summary>
    /// 把行内**已禁用**的核心工具名逐个替换成占位文本;没命中就原样返回同一个字符串.
    /// 拆出来是为了可测(判据与替换都在这里,<see cref="ScrubDisabledToolInstructions"/> 只管分行).
    /// </summary>
    internal static string ReplaceDisabledTools(string line, IReadOnlyCollection<string> enabledTools)
    {
        var rewritten = line;

        foreach (var tool in ToolGapPolicy.CriticalTools)
        {
            if (!rewritten.Contains(tool, StringComparison.OrdinalIgnoreCase)) continue;
            if (enabledTools.Any(t => string.Equals(t, tool, StringComparison.OrdinalIgnoreCase))) continue;

            // 大小写不敏感替换:SOP 里可能写成 runselectedtestcases
            rewritten = ReplaceIgnoreCase(rewritten, tool, ToolGapPolicy.DisabledStepPlaceholder);
        }

        return rewritten;
    }

    private static string ReplaceIgnoreCase(string source, string token, string replacement)
    {
        var sb = new StringBuilder(source.Length);
        var start = 0;

        while (true)
        {
            var idx = source.IndexOf(token, start, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                sb.Append(source, start, source.Length - start);
                break;
            }

            sb.Append(source, start, idx - start);
            sb.Append(replacement);
            start = idx + token.Length;
        }

        return sb.ToString();
    }

    // --- 核心逻辑 C: 段落解析与匹配 ---
    private (string Header, List<PromptSection> Sections) ParseSections(string text)
    {
        var sections = new List<PromptSection>();
        var parts = Regex.Split(text, @"(?=### )");
        string header = parts[0].Trim();

        for (int i = 1; i < parts.Length; i++)
        {
            var content = parts[i].Trim();
            var title = content.Split('\n')[0].Replace("###", "").Trim();
            sections.Add(new PromptSection { Title = title, Content = content });
        }
        return (header, sections);
    }

    /// <summary>
    /// 段落相关性判据(**唯一真源**).
    /// <para>★ 2026-11-15(K1):原先它是本类的私有方法,段落筛选搬去
    /// <see cref="SopSectionContextProvider"/> 后改成 <c>internal static</c> 复用——
    /// 判据只留一份,避免"两处各写一套,改一处必漂移"(P1 的 criticalTools 就是这么坏的).</para>
    /// </summary>
    internal static bool IsSectionRelevant(string userText, PromptSection section)
    {
        // ★ 2026-11-14:标题锚点 + 用户词的 9 条规则搬到 IntentLexicon.SectionRules,
        //   用户词由词库的 Matches 统一判定.原来这里 9 条硬编码 if 与另外 4 套词表
        //   各自维护"ssh / 生成 / 性能"等词,改一处必漂移.
        foreach (var (titleTerm, intent) in IntentLexicon.SectionRules)
        {
            if (section.Title.Contains(titleTerm, StringComparison.OrdinalIgnoreCase)
                && IntentLexicon.Matches(userText, intent))
                return true;
        }

        return userText.Contains(section.Title, StringComparison.OrdinalIgnoreCase);
    }

    // ════════════════════════════════════════════════════════════════════════════
    // ★★★ 2026-11-17:段落匹配的**两级兜底**(原来只有"精确命中"一级)
    //
    // 现在的失败模式:用户换个说法("帮我把下单那条链路的脚本跑一遍"而不是"接口测试"),
    // 关键词规则一条都不中 ⇒ 整份 SOP 一句都不注入 ⇒ 模型只收到"未匹配到特定 SOP",
    // 于是**凭通用常识自由发挥**.用户看到的是"同一个任务,昨天按 SOP 走,今天不按了".
    //
    // 兜底分两级,且都**偏向"宁可少注入,也不注入错的"**:
    //   ① 语义相近(字符二元组重合度):只取最高分那 1~2 段,且分数要过 FuzzyMinScore;
    //   ② 实在没有:只给一份"段落索引"(标题 + 首行摘要),让模型知道**存在哪些 SOP**,
    //      而不是以为自己手上没有 SOP.
    //
    // 为什么不直接把全部段落都注进去:那等于取消"按需",每问多付几万 token,
    // 而且无关 SOP 会盖掉真正相关的通用原则(模型会照着不相干的步骤硬走).
    // ════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// 模糊兜底的最低分:低于它宁可只给索引,也不硬塞一段错的 SOP.
    /// <para>0.15 的含义(分母见 <see cref="ScoreSection"/>)= "至少有 2 个像词的二元组重合".
    /// 单个重合词不算——"接口"这种词几乎每段都有,一段只共用一个词就等于没共用什么.</para>
    /// </summary>
    internal const double FuzzyMinScore = 0.15;

    /// <summary>模糊兜底最多注入几段(两段已经够用;三段起就是"全发"的另一种写法).</summary>
    internal const int FuzzyMaxSections = 2;

    /// <summary>算相似度时只看段落开头这么长——段落后半段是细则,与"这段讲什么"关系弱.</summary>
    private const int FuzzyProbeChars = 240;

    /// <summary>
    /// 先精确,再模糊.返回 <c>Fuzzy=true</c> 表示这批段落是**推测**出来的,
    /// 调用方必须在提示里标明,否则模型会把推测当权威.
    /// </summary>
    internal static (List<PromptSection> Sections, bool Fuzzy) SelectSections(
        string userText, List<PromptSection> sections)
    {
        var strict = new List<PromptSection>();
        foreach (var section in sections)
            if (IsSectionRelevant(userText, section)) strict.Add(section);

        if (strict.Count > 0) return (strict, false);
        if (string.IsNullOrWhiteSpace(userText) || sections.Count == 0) return ([], false);

        var scored = new List<(PromptSection Section, double Score)>();
        foreach (var section in sections)
        {
            var score = ScoreSection(userText, section);
            if (score >= FuzzyMinScore) scored.Add((section, score));
        }

        if (scored.Count == 0) return ([], false);

        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        var best = scored[0].Score;
        var picked = new List<PromptSection>();
        foreach (var (section, score) in scored)
        {
            if (picked.Count >= FuzzyMaxSections) break;
            // 明显弱于最佳的那几段不跟进来:一次注入两段无关 SOP 比只给一段更伤
            if (score < best * 0.7) break;
            picked.Add(section);
        }

        return (picked, picked.Count > 0);
    }

    /// <summary>
    /// 段落与问题的相似度(0~1):用户文本与"标题 + 段落开头 + 关键词"的
    /// **字符二元组/英文词**重合率,按用户侧 token 数归一.
    ///
    /// <para>不用编辑距离,不上向量:这里要的是"一段话大概在讲什么",
    /// 二元组重合足以抓住"下单/订单""登录/鉴权"这类近义场景,
    /// 而纯函数,零依赖,可断言——不会因为一次 embedding 服务抖动就静默不注入.</para>
    /// </summary>
    internal static double ScoreSection(string userText, PromptSection section)
    {
        var probe = section.Title + "\n"
                  + Head(section.Content, FuzzyProbeChars) + "\n"
                  + string.Join(' ', section.Keywords ?? []);

        var user = Bigrams(userText);
        var target = Bigrams(probe);
        if (user.Count == 0 || target.Count == 0) return 0;

        var hit = 0;
        foreach (var gram in user)
            if (target.Contains(gram)) hit++;

        // 归一化用"用户侧 token 数"而不是并集:长问题不该天然更容易命中,
        // 但也不该被自己那堆细节词稀释到永远过不了阈值.
        // 归一化用"用户侧 token 数",并封顶 12:不封顶时一句 60 个二元组的长需求
        // 要撞够 9 个词才过阈值(几乎不可能),封顶后"2 个词重合"的判据对长短问题一致.
        return hit / (double)Math.Min(user.Count, 12);
    }

    /// <summary>
    /// 抽"像词的东西":中文按二字滑动窗口,英文/数字按整词(小写).
    /// 单字不进集合——"的/了/是"这类会制造大量假重合.
    /// </summary>
    internal static HashSet<string> Bigrams(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text)) return set;

        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];

            if (IsCjk(c))
            {
                if (i + 1 < text.Length && IsCjk(text[i + 1]))
                {
                    set.Add(text.Substring(i, 2));
                    i++;
                }
                else i++;
                continue;
            }

            if (char.IsLetterOrDigit(c) && c < 128)
            {
                var start = i;
                while (i < text.Length && text[i] < 128 && char.IsLetterOrDigit(text[i])) i++;
                if (i - start >= 3) set.Add(text[start..i].ToLowerInvariant());
                continue;
            }

            i++;
        }

        return set;
    }

    /// <summary>
    /// 没有匹配时的"段落索引":标题 + 首行摘要.
    /// 比一句"未匹配"多花两三百 token,但能让模型知道**自己该按什么走**,
    /// 而不是把"没匹配"读成"这里不需要规矩".
    /// </summary>
    internal static string BuildSectionIndex(List<PromptSection> sections, int maxSections = 12)
    {
        var sb = new StringBuilder();
        sb.AppendLine("\n> [SOP 索引] 本轮没匹配到特定段落。当前可用的 SOP 段落如下（标题 + 首行）：");

        var count = 0;
        foreach (var section in sections)
        {
            if (count++ >= maxSections) break;
            var firstLine = FirstMeaningfulLine(section.Content);
            sb.AppendLine(firstLine.Length == 0
                ? $"> · {section.Title}"
                : $"> · {section.Title} —— {firstLine}");
        }

        sb.AppendLine("> 若其中一段明显适用于当前任务，按它的步骤执行；都不适用才按通用测试原则操作。");
        return sb.ToString();
    }

    private static string FirstMeaningfulLine(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "";

        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("###", StringComparison.Ordinal)) continue;
            return line.Length <= 60 ? line : line[..60] + "…";
        }
        return "";
    }

    private static string Head(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..max];
    }

    private static bool IsCjk(char c)
        => (c >= 0x2E80 && c <= 0x9FFF) || (c >= 0xF900 && c <= 0xFAFF)
        || (c >= 0x3040 && c <= 0x30FF) || (c >= 0xAC00 && c <= 0xD7AF);
}

