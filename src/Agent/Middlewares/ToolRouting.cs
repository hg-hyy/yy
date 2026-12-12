using Core.Services;
using Core.Helpers;
using Agent.Tools;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MEAI = Microsoft.Extensions.AI;

namespace Agent.Middlewares;

/// <summary>
/// 每次模型请求发出前，把 ChatOptions.Tools 收敛成「常驻核心 + 本轮命中的意图组」（2026-11-14）。
///
/// ★ 为什么放在 chat client 中间件而不是 AgentFactory 装配时：
///   Agent 是**按会话构建一次**的，装配时根本不知道这一轮用户要干什么；
///   而 FunctionInvokingChatClient 的每一轮工具循环都会重新走一遍内层 chat client，
///   这里正好是「每次模型请求」的粒度。
///
/// ★ 为什么不 Clone options：RequestTools 改的是 FunctionInvokingChatClient.CurrentContext
///   .Options.Tools（同一个 ChatOptions 实例）。若中间件传一个克隆给 innerClient，
///   RequestTools 会以为工具「早就挂上了」（它看的是原对象里的全量清单），
///   于是「按需加载」彻底失效。这里直接在原对象上换 Tools 列表。
///
/// ★ 兜底三重：
///   ① 目录里不认识的工具（MCP / A2A / 动态技能 / 以后新增的内置工具）一律保留；
///   ② RequestTools 每次成功加载的工具记进 _activated，本会话后续请求不再摘掉；
///   ③ logs/tool-routing.txt 里写 off 即关闭整套路由，秒回旧行为。
/// </summary>
public sealed class ToolRoutingState
{
    private readonly object _sync = new();
    private readonly HashSet<string> _activated = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// ★★★ 2026-11-15（前缀缓存）：本会话**按需挂载过**的工具 → 最近一次被选中的序号。
    /// <para>为什么需要它：<see cref="Select"/> 只按"本轮意图命中的组"取工具，用户换个话题
    /// 就会摘掉上一轮的组 —— 工具数组一变，**整段前缀缓存作废**，每轮都按全价重算输入。
    /// 这是比任何截断都贵的一笔账（工具 schema 动辄数千 token）。</para>
    /// <para>修法：挂过的就不再摘（单调递增），且顺序固定取装配时的 <c>_allTools</c> 序
    /// ⇒ 请求里的 tools 数组只会在**尾部追加**，缓存前缀得以存活。</para>
    /// <para>★★ 只记「已收录且非常驻」的按需工具：常驻核心与「目录不认识 ⇒ 一律常挂」
    /// 的工具本来就每轮都在，记进来只会白占 <see cref="MaxMounted"/> 名额，
    /// 把真正按需的组工具挤出 allowed（2026-11-15 实测：32 个漏收录工具吃满 28 个名额）。</para>
    /// </summary>
    private readonly Dictionary<string, long> _mounted = new(StringComparer.OrdinalIgnoreCase);
    private long _mountSeq;
    private string _lastMountedKey = "";

    private IReadOnlyList<AITool> _allTools = Array.Empty<AITool>();
    private HashSet<string> _allNames = new(StringComparer.OrdinalIgnoreCase);
    private string _lastSignature = "";

    /// <summary>false = 完全不路由（等价于改造前的 41 个常挂工具）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 单调挂载开关（默认开）。<c>logs/tool-routing.txt</c> 写 <c>monotonic=off</c> 可关掉，
    /// 退回"每轮只挂当前意图组"的旧行为。
    /// <para><b>这是一笔交易，不是纯赚</b>：单调挂载用"每轮多带几个工具 schema"换"前缀缓存不失效"。
    /// 只有当端点**确实在做前缀缓存**时才划算（DeepSeek/GLM 都有自动上下文缓存）。
    /// 若 <see cref="CacheChurnDetector"/> 持续告警说明缓存根本没命中，那就该
    /// <c>monotonic=off</c> 并把 <c>cap</c> 调小——那才是省钱的方向。</para>
    /// </summary>
    public bool Monotonic { get; set; } = true;

    /// <summary>
    /// 单调挂载的上限（默认 28）。单调化的代价是"会话越长挂得越多"，
    /// 超过上限就按 LRU 摘掉**本轮本来就没选中**的工具（不动本轮请求，所以不破坏缓存）。
    /// ★ 2026-11-15：它同时约束 <see cref="Select"/> 里「历史注入」的个数，
    /// 不再只是清理记账表 —— 否则 28 这个数字对每轮实际请求没有任何约束力。
    /// </summary>
    public int MaxMounted { get; set; } = DefaultMaxMounted;

    public const int DefaultMaxMounted = 28;

    /// <summary>
    /// 单调挂载的**存活轮数**（2026-12-06）：超过这么多轮没被再选中，就从"随手携带"里摘掉。
    ///
    /// <para><b>为什么需要</b>：单调挂载只增不减，靠 <see cref="MaxMounted"/> 的 LRU 兜底。
    /// 但 28 是**上限**不是**预算**——会话中期只要没到 28，那些"问过一次就再也没用"的工具
    /// （安全扫描 18 个、SOS 22 个、浏览器 11 个这类大组）会一直跟着走，
    /// 每个都按全价计费。实测：一次"扫一下漏洞"之后，后面每一轮都多背 18 份 schema。</para>
    ///
    /// <para><b>为什么是轮数不是时间</b>：工具的使用周期由"对话轮次"决定，不是墙钟。
    /// 用户隔 10 分钟再问一句，仍然是紧接着的下一轮，不该因为时间到了就把工具摘掉。</para>
    ///
    /// <para>默认 6 轮：足够覆盖"读文件 → 改 → 验证 → 报告"这种连续动作，
    /// 又不至于让一次性的扫描工具跟一整场对话。配置见 <c>logs/tool-routing.txt</c> 的 <c>ttl=</c>。</para>
    /// </summary>
    public int MountTtlRounds { get; set; } = DefaultMountTtlRounds;

    public const int DefaultMountTtlRounds = 6;

    public int FullCount { get { lock (_sync) return _allTools.Count; } }

    /// <summary>本会话累计挂载过的**按需**工具数（常驻核心/未收录常挂不计入，见 RememberLocked）。</summary>
    public int MountedCount { get { lock (_sync) return _mounted.Count; } }

    public int LastMountedCount { get; private set; }
    public string LastGroups { get; private set; } = "";

    /// <summary>
    /// 最近一次选择里**目录未收录、被兜底常挂**的工具名（2026-12-05）。
    ///
    /// <para><b>为什么必须可见</b>：实测挂载 45 个而常驻只有 32 —— 差额 13 个全是这条兜底路径
    /// （<c>!known.Contains(name)</c> ⇒ 挂）。它们既不受 <see cref="MaxMounted"/> 约束，
    /// 也不在任何评审清单里，比显性常驻更难发现。把名单写进路由日志后，
    /// "隐性常驻"就从不可见变成每次都能核对。</para>
    /// </summary>
    public IReadOnlyList<string> LastUncatalogued { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// 由**外部状态**驱动、必须挂载的工具（2026-11-19）。
    ///
    /// <para><b>为什么不能只靠关键词</b>：路由按用户措辞命中的意图组取工具。
    /// 测试正在跑、引擎停在某一步等放行时，用户说的是"继续""好""下一步" ——
    /// 这些词命中不了「测试步进编排」组（它的词表是"放行"+"步骤"这类组合），
    /// 于是本轮挂载里**没有 ProceedToNextStep**，模型只能干看着。
    /// 实测日志里用户因此连发两次才生效。</para>
    ///
    /// <para>与措辞无关的运行时事实（引擎在跑 / 有等待中的步骤）必须能强行挂载，
    /// 由 <c>AgentFactory</c> 接上 <c>TestBridgeProvider.RequiredToolNames</c>。</para>
    /// </summary>
    public Func<IReadOnlyCollection<string>>? StickyTools { get; set; }

    /// <summary>
    /// **条件常驻**（2026-12-05）：按**会话状态**求值的工具名（有 Goal / 有任务 / 有笔记 / 库存在）。
    ///
    /// <para>与 <see cref="StickyTools"/> 同一落点（并入 allowed），区别是判据来源：
    /// Sticky 来自"引擎正在跑"这类运行时事实，这里来自"这个会话有没有目标/任务/笔记"。
    /// 两者都不依赖用户措辞，所以不会出现"最需要它那轮恰好没命中关键词"。</para>
    ///
    /// <para><b>为什么要缓存</b>：工具循环里每一轮请求都会走一次 <see cref="Route"/>，
    /// 一次对话可能调用十几次；而求值要读 goal/task/notes 三类文件。
    /// 3 秒内复用同一份结果 —— 状态变化最多晚 3 秒生效，对"下一个工具边界能用上"足够。</para>
    /// </summary>
    public Func<IReadOnlyCollection<string>>? ConditionalTools
    {
        get => _conditionalTools;
        set
        {
            _conditionalTools = value;
            // ★ 换判据 ⇒ 旧缓存立刻失效。否则装配后重设（以及单测里连续改）会拿到上一份结果，
            //   表现为"改了条件但挂载没变"，且要等 3 秒才自愈 —— 这种延迟最难排查。
            lock (_sync) _conditionalAt = DateTime.MinValue;
        }
    }

    private Func<IReadOnlyCollection<string>>? _conditionalTools;

    private DateTime _conditionalAt;
    private HashSet<string> _conditionalCache = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyCollection<string> ConditionalSnapshot()
    {
        lock (_sync)
        {
            if (DateTime.UtcNow - _conditionalAt < TimeSpan.FromSeconds(3))
                return _conditionalCache;
        }

        IReadOnlyCollection<string> value;
        try { value = ConditionalTools?.Invoke() ?? Array.Empty<string>(); }
        catch { value = Array.Empty<string>(); }   // 状态读失败 ⇒ 本轮不挂，绝不阻断路由

        var set = new HashSet<string>(value, StringComparer.OrdinalIgnoreCase);
        lock (_sync) { _conditionalCache = set; _conditionalAt = DateTime.UtcNow; }
        return set;
    }

    /// <summary>诊断用：最近一次挂载签名（供缓存抖动告警附带现场）。</summary>
    public static string? LastStaticSignature { get; private set; }

    /// <summary>装配完成后（tools 列表最终定稿）调用一次。</summary>
    public void SetAllTools(IEnumerable<AITool> tools)
    {
        var snapshot = tools?.ToList() ?? new List<AITool>();
        lock (_sync)
        {
            _allTools = snapshot;
            _allNames = snapshot.OfType<AIFunction>()
                .Select(f => f.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>RequestTools 成功加载工具后回调：这些名字本会话一直保留。</summary>
    public void Activate(IEnumerable<string> names)
    {
        if (names == null) return;
        lock (_sync)
            foreach (var n in names)
                if (!string.IsNullOrWhiteSpace(n)) _activated.Add(n);
    }

    /// <summary>
    /// **显式卸载**（2026-11-19）：把工具从"本会话已挂载"的记账里摘掉。
    ///
    /// <para><b>它到底卸掉什么</b>：只清 <c>_activated</c>（模型 RequestTools 加载过的）
    /// 与 <c>_mounted</c>（单调挂载的历史）。**不清**"本轮意图命中"那条路 ——
    /// 如果下一轮用户又说到这一类事（比如又说"用 awvs 扫一下"），工具照常挂上。
    /// 这是有意的：按名字卸载是"别再随手带着了"，不是"以后都不许用"。</para>
    ///
    /// <para>为什么不干脆拉黑：能力被静默吞掉是最难排查的一类故障
    /// （历史教训：工具明明有、模型却说"没有这个功能"）。</para>
    /// </summary>
    public void Deactivate(IEnumerable<string> names)
    {
        if (names == null) return;

        lock (_sync)
        {
            foreach (var n in names)
            {
                if (string.IsNullOrWhiteSpace(n)) continue;
                _activated.Remove(n);
                _mounted.Remove(n);
            }

            // 记账变了，缓存抖动诊断的基准也要跟着变，否则下一轮会误报"新增/移除"
            _lastMountedKey = string.Join(",", _mounted.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>纯选择逻辑（给单测与 Route 共用）。</summary>
    internal List<AITool> Select(string? userText)
    {
        var groups = ToolRoutingCatalog.MatchGroups(userText).ToList();
        lock (_sync)
        {
            // ★ 2026-11-15：单调化 —— 把"本会话挂载过的工具"也算进 allowed。
            //   集合只增不减，且下面仍按 _allTools 的原序输出 ⇒ tools 数组只在尾部追加，
            //   前缀缓存不会因为"用户换了话题"而整段作废。
            // ★★ 历史注入必须真的受 MaxMounted 约束：旧实现把整个 _mounted 无条件灌进来，
            //   上限只在 RememberLocked 里清记账表，对下一轮请求的 allowed 毫无约束力。
            //   _activated 是用户/模型显式 RequestTools 加载的，优先级最高，先扣掉它的名额。
            // ★ 2026-12-06：TTL —— 最近 N 轮没被再选中的，不再"随手携带"。
            //   没有这条时，一次"扫一下漏洞"会让后面每一轮都背着 18 份安全工具 schema
            //   （实测：安全/SOS/浏览器三组各 18/22/11 个，命中一次就常驻到会话结束）。
            //   ★ RequestTools 显式加载的（_activated）**不受 TTL 约束** —— 那是用户明确要的。
            long floor = _mountSeq - Math.Max(1, MountTtlRounds);
            IEnumerable<string> history = Monotonic
                ? _mounted.Where(kv => kv.Value >= floor)
                    .OrderByDescending(kv => kv.Value)
                    .Take(Math.Max(0, MaxMounted - _activated.Count))
                    .Select(kv => kv.Key)
                : Array.Empty<string>();
            var allowed = ToolRoutingCatalog.AllowedNames(groups, _activated.Concat(history));

            // ★ 2026-11-19：运行时强制挂载（引擎在跑 / 等放行 ⇒ 状态与干预工具必须在手边）。
            //   放在允许集里而不是直接 append 到结果：输出的顺序仍是 _allTools 原序，
            //   前缀缓存不会因为"这一轮多了几个工具"而整段作废。
            try
            {
                if (StickyTools?.Invoke() is { Count: > 0 } sticky)
                    foreach (var name in sticky)
                        if (!string.IsNullOrWhiteSpace(name) && _allNames.Contains(name))
                            allowed.Add(name);
            }
            catch
            {
                // 外部状态读数失败不影响路由本身：这一轮按关键词走，下一轮再试
            }

            // ★ 2026-12-05：条件常驻（状态驱动）。放进 allowed 而不是直接 append，
            //   输出顺序仍按 _allTools 原序 ⇒ 前缀缓存不会因为"这轮多挂几个"整段作废。
            foreach (var name in ConditionalSnapshot())
                if (_allNames.Contains(name)) allowed.Add(name);

            // ★★★ 2026-12-06：**本轮真正需要**的集合（groups + 显式加载 + sticky + 条件常驻），
            //   不含"因单调挂载历史而带上的"。TTL 只能按这个集合刷新 ——
            //   否则 history 里的工具每轮都被自己刷新一次，序号永远是最新，永远不过期
            //   （实测：TTL 加了等于没加，挂载数一条都不降）。
            var fresh = ToolRoutingCatalog.AllowedNames(groups, _activated);
            try
            {
                if (StickyTools?.Invoke() is { Count: > 0 } stickyFresh)
                    foreach (var name in stickyFresh)
                        if (!string.IsNullOrWhiteSpace(name) && _allNames.Contains(name)) fresh.Add(name);
            }
            catch { }
            foreach (var name in ConditionalSnapshot())
                if (_allNames.Contains(name)) fresh.Add(name);
            _lastFresh = fresh;

            var known = ToolRoutingCatalog.AllKnownNames();
            var selected = new List<AITool>(_allTools.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var uncatalogued = new List<string>();

            foreach (var tool in _allTools)
            {
                // 非 AIFunction（MCP/A2A 等）与目录未收录的名字一律常挂
                if (tool is not AIFunction fn || !known.Contains(fn.Name) || allowed.Contains(fn.Name))
                {
                    if (tool is AIFunction f2)
                    {
                        if (!seen.Add(f2.Name)) continue;
                        // 只记"是 AIFunction 但目录没收录"的 —— MCP/A2A 本来就不在目录里，
                        // 记进来会把真正的漏收录淹没（它们的名字带 mcp__ 前缀，一眼可辨）。
                        if (!known.Contains(f2.Name)) uncatalogued.Add(f2.Name);
                    }
                    selected.Add(tool);
                }
            }

            LastUncatalogued = uncatalogued;
            return selected;
        }
    }

    /// <summary>
    /// 记下本轮挂载的**按需**工具（单调化的事实来源），并在超上限时按 LRU 摘掉
    /// **本轮没有选中**的工具。<para>只动 <see cref="_mounted"/>，不动本轮请求里的 tools 数组 ——
    /// 所以清理本身也不会触发缓存失效，代价延后到下一次真正少挂一个工具时。</para>
    /// <para>常驻核心与目录未收录的工具跳过：它们每轮必然出现，记进账只会吃掉
    /// <see cref="MaxMounted"/> 的名额，把按需组工具挤出去。</para>
    /// </summary>
    private HashSet<string> _lastFresh = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 记下本轮挂载的**按需**工具（单调化的事实来源），并在超上限时按 LRU 摘掉
    /// **本轮没有选中**的工具。
    /// <para><b>★ 2026-12-06：只按 <paramref name="freshNames"/> 刷新序号</b> ——
    /// 那是"本轮真正需要"（意图命中/显式加载/sticky/条件常驻）。
    /// 用最终 <paramref name="current"/> 刷新会让"因历史而带上"的工具自己续命，TTL 永不生效。</para>
    /// <para>常驻核心与目录未收录的工具跳过：它们每轮必然出现，记进账只会吃掉
    /// <see cref="MaxMounted"/> 的名额，把按需组工具挤出去。</para>
    /// </summary>
    private void RememberLocked(IReadOnlyCollection<string> freshNames, HashSet<string> current)
    {
        var seq = ++_mountSeq;

        // ★ 2026-12-06：TTL 过期条目直接从账里删掉 —— 否则字典只增不减，
        //   虽然不再注入（Select 里有 floor 过滤），但会一直占内存、也让诊断数字失真。
        long floor = seq - Math.Max(1, MountTtlRounds);
        if (_mounted.Count > 0)
        {
            var expired = _mounted.Where(kv => kv.Value < floor).Select(kv => kv.Key).ToList();
            foreach (var name in expired) _mounted.Remove(name);
        }

        var added = new List<string>();
        var alwaysOn = new HashSet<string>(ToolRoutingCatalog.AlwaysOn, StringComparer.OrdinalIgnoreCase);
        // ★ 2026-12-05：条件常驻同样不占 MaxMounted 名额 —— 它们由状态决定，
        //   记进单调账只会把真正按需的组工具挤出去。
        foreach (var name in ConditionalSnapshot()) alwaysOn.Add(name);
        var known = ToolRoutingCatalog.AllKnownNames();

        foreach (var name in freshNames)
        {
            // ★★ 2026-11-15：常驻核心 / 目录不认识的工具本来就每轮都在，
            //   不该占单调挂载的名额。否则 28 个名额被它们吃满，按需组工具
            //   反复被挤出 allowed，模型只能再花一轮 RequestTools 把它捞回来。
            // ★★ 2026-12-06：`freshNames` 是**名字集合**（可能含池里根本没注册的工具，
            //   例如组里写了但本模式没勾选的），必须再按 `_allNames` 过一遍 ——
            //   否则账里会记进一堆"从没挂上过"的名字，`MountedCount` 失真、还白占 MaxMounted。
            if (alwaysOn.Contains(name) || !known.Contains(name) || !_allNames.Contains(name)) continue;

            // ★★★ 2026-11-19：**任务级工具不进单调历史**。
            //   否则"问过一次安全扫描"之后每一轮都背着那几份 schema（用户实测反馈：
            //   "安全扫描工具占用 token 太多，不能每轮都挂"）。它们本轮仍会挂（这次调用
            //   的 allowed 已经包含），只是下一轮不再自动带。
            if (ToolRoutingCatalog.EphemeralNames.Contains(name)) continue;
            if (_mounted.TryAdd(name, seq)) added.Add(name);
            else _mounted[name] = seq;
        }

        // 缓存抖动诊断：挂载集合发生变化时记一条（这是"为什么这轮没命中缓存"的直接答案）
        var key = string.Join(",", _mounted.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        if (key != _lastMountedKey)
        {
            if (_lastMountedKey.Length > 0)
            {
                var before = _lastMountedKey.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var removed = before.Count(n => !_mounted.ContainsKey(n));
                Core.Helpers.AppLogFiles.AppendLine(
                    Path.Combine("TokenUsage", $"{DateTime.Now:yyyyMMdd}.log"),
                    $"{DateTime.Now:HH:mm:ss} [工具集变更] +{added.Count} / -{removed} | 累计挂载 {_mounted.Count}"
                    + (added.Count > 0 ? $" | 新增 {string.Join(",", added.Take(8))}" : ""));
            }
            _lastMountedKey = key;
        }

        if (_mounted.Count <= MaxMounted) return;

        var evict = _mounted
            .Where(kv => !current.Contains(kv.Key) && !alwaysOn.Contains(kv.Key))
            .OrderBy(kv => kv.Value)
            .Select(kv => kv.Key)
            .Take(_mounted.Count - MaxMounted)
            .ToList();

        foreach (var name in evict) _mounted.Remove(name);
        if (evict.Count > 0)
        {
            Core.Helpers.AppLogFiles.AppendLine(
                Path.Combine("TokenUsage", $"{DateTime.Now:yyyyMMdd}.log"),
                $"{DateTime.Now:HH:mm:ss} [工具集收缩] 累计挂载超过上限 {MaxMounted}，按 LRU 摘掉 {evict.Count} 个：{string.Join(",", evict.Take(8))}");
            _lastMountedKey = string.Join(",", _mounted.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// 本轮**实际会挂载**的工具名集合（2026-11-14）。给 WorkflowHintsProvider 这类
    /// 「提示词里承诺了具体工具名」的消费方做同源校验：工具按意图动态挂载后，
    /// 再拿 UI 白名单（全量清单）判断「工具可用」会注入指向未挂载函数的 SOP。
    /// ★ 纯读 + 纯意图函数，无副作用；路由关闭时返回全量，保持改造前行为。
    /// </summary>
    public IReadOnlySet<string> MountedNamesFor(string? userText)
    {
        if (!Enabled)
        {
            lock (_sync) return new HashSet<string>(_allNames, StringComparer.OrdinalIgnoreCase);
        }
        var names = Select(userText).OfType<AIFunction>().Select(f => f.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        names.Add("RequestTools");   // Route() 也保证这个唯一自救出口永远在
        return names;
    }

    /// <summary>供单测断言「命中了哪些组」。</summary>
    internal static IReadOnlyList<string> Match(string? userText)
        => ToolRoutingCatalog.MatchGroups(userText);

    internal void Route(IEnumerable<MEAI.ChatMessage> messages, ChatOptions? options)
    {
        try
        {
            if (!Enabled || options?.Tools is not { Count: > 0 } current) return;
            lock (_sync) { if (_allTools.Count == 0) return; }

            var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();
            string userText = LastUserText(list);
            var groups = ToolRoutingCatalog.MatchGroups(userText).ToList();
            var selected = Select(userText);

            // 本轮由 RequestTools 从工具池动态加入、且不在装配快照里的工具，必须保住。
            // （例如 RunPerformanceTest 从来不进 tools，只有按需加载才会出现）
            var selectedNames = selected.OfType<AIFunction>().Select(f => f.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var tool in current)
            {
                if (tool is not AIFunction fn) { selected.Add(tool); continue; }
                if (selectedNames.Contains(fn.Name)) continue;
                lock (_sync) { if (_allNames.Contains(fn.Name)) continue; }
                selected.Add(fn);
                selectedNames.Add(fn.Name);
            }

            // RequestTools 是唯一出口，必须永远在
            if (!selectedNames.Contains("RequestTools"))
            {
                var req = FindTool(current, "RequestTools") ?? FindTool(_allTools, "RequestTools");
                if (req != null) selected.Add(req);
            }

            HashSet<string> fresh;
            lock (_sync) fresh = _lastFresh;
            lock (_sync) RememberLocked(fresh, selectedNames);

            options.Tools = selected;
            LastMountedCount = selected.Count;
            LastGroups = groups.Count == 0 ? "(核心)" : string.Join("+", groups);
            LogOnce(selectedNames);
        }
        catch (Exception ex)
        {
            // 路由是优化，绝不能因为异常把一次对话打死：退回原清单
            Core.Services.LogService.Instance.AddLog("ToolRouting",
                $"工具路由失败，本次请求退回全量工具：{ex.Message}", "warning");
        }
    }

    private static AITool? FindTool(IEnumerable<AITool> tools, string name)
        => tools.OfType<AIFunction>().FirstOrDefault(f =>
            string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    private void LogOnce(IReadOnlyCollection<string> names)
    {
        int full;
        lock (_sync) full = _allTools.Count;
        var un = LastUncatalogued;
        string sig = $"{names.Count}/{full}:{LastGroups}:{un.Count}";
        if (sig == _lastSignature) return;
        _lastSignature = sig;
        LastStaticSignature = sig;

        // ★ 2026-12-05：把**实际挂载名单**写进日志。原来只有数量，
        //   "这轮为什么挂了 51 个 / 到底是哪些"只能靠猜 —— 而这是排障与成本复盘的第一手证据。
        var ordered = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        Core.Helpers.AppLogFiles.AppendLine(
            Path.Combine("TokenUsage", $"{DateTime.Now:yyyyMMdd}.log"),
            $"{DateTime.Now:HH:mm:ss} [工具路由] 挂载 {names.Count}/{full} 个工具 | 命中组 {LastGroups}"
            + (un.Count > 0
                ? $" | 未收录常挂 {un.Count} 个：{string.Join(",", un.Take(12))}"
                : "")
            + $" | 名单：{string.Join(",", ordered)}");
    }

    /// <summary>
    /// 读 <c>logs/tool-routing.txt</c> 的扩展键（2026-11-15）：
    /// <c>monotonic=off</c> 关掉单调挂载（退回每轮只挂当前意图组）；
    /// <c>cap=20</c> 调整累计挂载上限。<para>整份文件以 <c>off</c> 开头仍由
    /// <see cref="IsDisabledByFile"/> 处理（那是"关掉整套路由"，语义不同，别混）。</para>
    /// </summary>
    public void ApplyFileOptions()
    {
        try
        {
            var file = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "tool-routing.txt");
            if (!File.Exists(file)) return;

            foreach (var raw in File.ReadAllLines(file))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var idx = line.IndexOf('=');
                if (idx <= 0) continue;

                var key = line[..idx].Trim().ToLowerInvariant();
                var value = line[(idx + 1)..].Trim();

                if (key == "monotonic")
                {
                    Monotonic = !(value.Equals("off", StringComparison.OrdinalIgnoreCase)
                                  || value.Equals("false", StringComparison.OrdinalIgnoreCase)
                                  || value == "0");
                }
                else if (key == "cap" && int.TryParse(value, out var cap))
                {
                    MaxMounted = Math.Clamp(cap, 8, 200);
                }
                else if (key == "ttl" && int.TryParse(value, out var ttl))
                {
                    // ★ 2026-12-06：单调挂载存活轮数。调大 = 少摘（省缓存、多花 token）；
                    //   调小 = 多摘（省 token、可能让长任务在"没命中关键词"的那轮丢工具）。
                    MountTtlRounds = Math.Clamp(ttl, 1, 100);
                }
            }
        }
        catch { /* 配置读坏了退回默认：单调开、上限 28 */ }
    }

    /// <summary>
    /// 取最后一条真正的用户输入（跨工具循环保持稳定）。
    /// ★ 不能用「最后一条消息」：工具循环里最后一条是 FunctionResultContent（Tool 角色），
    ///   拿它去判意图会让同一轮的第 2 次请求突然换一组工具。
    /// </summary>
    private static string LastUserText(IReadOnlyList<MEAI.ChatMessage> messages)
    {
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var msg = messages[i];
            if (msg.Role != ChatRole.User) continue;
            if (msg.Contents.OfType<FunctionCallContent>().Any() ||
                msg.Contents.OfType<FunctionResultContent>().Any()) continue;
            var text = string.Concat(msg.Contents.OfType<TextContent>().Select(t => t.Text ?? ""));
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return "";
    }

    /// <summary>紧急开关：logs/tool-routing.txt 内容以 off/false/0/disable 开头即关闭。</summary>
    public static bool IsDisabledByFile()
    {
        try
        {
            var file = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "tool-routing.txt");
            if (!File.Exists(file)) return false;
            var text = File.ReadAllText(file).Trim();
            return text.StartsWith("off", StringComparison.OrdinalIgnoreCase)
                   || text.StartsWith("false", StringComparison.OrdinalIgnoreCase)
                   || text.StartsWith("disable", StringComparison.OrdinalIgnoreCase)
                   || text.StartsWith("0", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}

/// <summary>注册到 chatClient 最外层的一对中间件（流式 / 非流式同口径）。</summary>
public static class ToolRouting
{
    public static async Task<ChatResponse> Middleware(
        ToolRoutingState state,
        IEnumerable<MEAI.ChatMessage> messages,
        ChatOptions? options,
        IChatClient innerChatClient,
        CancellationToken cancellationToken)
    {
        var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();
        state.Route(list, options);
        return await innerChatClient.GetResponseAsync(list, options, cancellationToken);
    }

    public static IAsyncEnumerable<ChatResponseUpdate> StreamingMiddleware(
        ToolRoutingState state,
        IEnumerable<MEAI.ChatMessage> messages,
        ChatOptions? options,
        IChatClient innerChatClient,
        CancellationToken cancellationToken)
    {
        var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();
        state.Route(list, options);
        return innerChatClient.GetStreamingResponseAsync(list, options, cancellationToken);
    }

    /// <summary>生成可直接传给 ChatClientBuilder.Use 的委托（闭包捕获同一个 state）。</summary>
    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, Task<ChatResponse>>
        NonStreaming(ToolRoutingState state)
        => (m, o, c, ct) => Middleware(state, m, o, c, ct);

    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>
        Streaming(ToolRoutingState state)
        => (m, o, c, ct) => StreamingMiddleware(state, m, o, c, ct);
}
