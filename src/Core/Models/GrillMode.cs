using System.Collections.Concurrent;
using System.Text;

namespace Core.Models;

/// <summary>
/// Grill 模式（2026-12-11）：动手前的苏格拉底式需求锁定门控。
///
/// <para><b>融合两套方法论</b>：grill-me（Matt Pocock）的「一次只问一题 / 每题带推荐答案 /
/// 能从代码库查到的就自己查 / 追问到设计树每支穷尽」+ dev-expert 需求锁定门控的
/// 「Q0–Q3 档位 / 六槽位 / 苏格拉底四式 / 收敛条件 / 退出协议 / Q3 硬卡 / 锁定卡落盘」。</para>
///
/// <para><b>与 AgentPlanMode 同架构</b>：会话级 ConcurrentDictionary 开关 + 提示词 provider 每轮注入，
/// 按会话隔离（共用同一个 sessionIdProvider），不进模型 transcript。区别是 GrillMode 还要
/// 维护「六槽位进度 / 轮次 / 锁定状态」——这些是纯内存状态，落盘只在锁定/退出时发生。</para>
///
/// <para><b>为什么是软指引 + 可选硬闸</b>：默认只注入提示词（像 plan mode），不拦写文件；
/// 需要强制时由外部 hook 检查当日锁定卡是否存在（类似 dev-expert 的 SOCRATIC_GATE）。</para>
/// </summary>
public static class GrillMode
{
    /// <summary>无会话 id 时的槽位（与 AgentPlanMode 一致）。</summary>
    public const string GlobalSessionKey = "__global__";

    /// <summary>质询档位。</summary>
    public enum Tier
    {
        Q0Info,       // 信息查询，免问
        Q1Simple,     // 单轮确认
        Q2Complex,    // 多轮质询
        Q3Critical,   // 深度质询，硬卡不可跳
    }

    /// <summary>锁定状态。</summary>
    public enum LockState
    {
        Grilling,     // 质询中
        Locked,       // 六槽位已锁定
        Degraded,     // 显式降级（带假设清单）
        Blocked,      // Q3 硬卡缺信息
    }

    /// <summary>一次质询的会话状态（纯内存）。</summary>
    public sealed class Session
    {
        public Tier Tier { get; set; } = Tier.Q2Complex;
        public LockState State { get; set; } = LockState.Grilling;
        public int Round { get; set; }
        public int MaxRounds { get; set; } = 3;
        /// <summary>已锁定的槽位 id（S1–S6）。</summary>
        public HashSet<string> LockedSlots { get; } = new(StringComparer.Ordinal);
        /// <summary>
        /// 槽位 id → 内容（2026-12-11）。<see cref="LockedSlots"/> 只说"填了"，
        /// 落盘卡片要的是**填了什么** —— 没有值就没法生成可审计的锁定卡，
        /// 也没法在重启后把六个槽位恢复回来。
        /// </summary>
        public Dictionary<string, string> SlotValues { get; } = new(StringComparer.Ordinal);
        /// <summary>当前任务的简短标题（用于锁定卡文件名/进度显示）。</summary>
        public string Topic { get; set; } = "";
        /// <summary>降级时的未确认假设（进入退出协议时填）。</summary>
        public List<string> Assumptions { get; } = [];
        /// <summary>Q3 硬卡缺的信息（Blocked 时填）。</summary>
        public string BlockReason { get; set; } = "";
        /// <summary>最近一次落盘的卡片路径（空＝还没落过；status 直接显示它）。</summary>
        public string CardPath { get; set; } = "";
    }

    private static readonly ConcurrentDictionary<string, Session> Sessions = new(StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static volatile Func<string?>? _sessionIdProvider;

    /// <summary>注册「当前会话 id」读取委托（与 AgentPlanMode 共用同一个）。</summary>
    public static void SetSessionIdProvider(Func<string?>? provider) => _sessionIdProvider = provider;

    private static string KeyOf(string? sessionId)
    {
        var raw = (sessionId ?? "").Trim();
        return raw.Length == 0 ? GlobalSessionKey : raw;
    }

    public static string? CurrentSessionId => _sessionIdProvider?.Invoke();

    /// <summary>会话是否处于 grill 模式（活跃未结束）。</summary>
    public static bool IsActiveFor(string? sessionId)
        => Sessions.TryGetValue(KeyOf(sessionId), out var s)
           && s.State is LockState.Grilling;

    public static bool IsActive => IsActiveFor(_sessionIdProvider?.Invoke());

    /// <summary>取当前会话状态（不存在则返回 null，不自动创建）。</summary>
    public static Session? Get(string? sessionId)
        => Sessions.TryGetValue(KeyOf(sessionId), out var s) ? s : null;

    public static Session? Current => Get(_sessionIdProvider?.Invoke());

    /// <summary>开启/重开一轮质询（清掉旧状态）。</summary>
    public static Session Start(string? sessionId, string topic = "")
    {
        var key = KeyOf(sessionId);
        var s = new Session { Topic = topic.Trim() };
        Sessions[key] = s;
        return s;
    }

    /// <summary>会话是否已进入结束态（Locked/Degraded/Blocked）——结束时开关自动失效。</summary>
    public static bool IsFinishedFor(string? sessionId)
        => Sessions.TryGetValue(KeyOf(sessionId), out var s)
           && s.State is not LockState.Grilling;

    /// <summary>结束并移除状态（/grill-me off 或新任务重开）。</summary>
    public static void Stop(string? sessionId) => Sessions.TryRemove(KeyOf(sessionId), out _);

    public static void Stop() => Stop(_sessionIdProvider?.Invoke());

    public static int ActiveSessionCount => Sessions.Count;

    public static void ResetAll() => Sessions.Clear();

    /// <summary>把从磁盘恢复出来的会话装回内存槽（跨会话恢复，2026-12-11）。</summary>
    public static void Adopt(string? sessionId, Session session) => Sessions[KeyOf(sessionId)] = session;

    // ── 落盘 / 恢复（2026-12-11）────────────────────────────────────────────

    /// <summary>
    /// 把当前会话的锁定卡写盘（<see cref="GrillLockCard"/>）。返回路径，没写返回 null。
    /// <para>调用点：<c>/grill-me skip</c>（降级）、<c>GrillLock</c> 工具（锁定/降级/阻塞）。
    /// 质询中与 Q0 不落盘——见 <see cref="GrillLockCard.Write"/> 的理由。</para>
    /// </summary>
    public static string? Persist(string? sessionId) => GrillLockCard.Write(Get(sessionId), sessionId);

    /// <summary>磁盘上与本会话相关的最新卡片（status 显示 / 门控自查用）。</summary>
    public static GrillLockCard.CardInfo? DiskCard(string? sessionId)
        => GrillLockCard.FindLatest(sessionId);

    /// <summary>
    /// 从磁盘恢复本会话的质询状态（重启 / 换进程后继续用）。
    ///
    /// <para><b>只在明确要"继续这个会话的质询"时调</b>（如 <c>/grill-me status</c>），
    /// 不在 Agent 构建时自动恢复：一张三天前的 LOCKED 卡自动复活成"当前质询状态"
    /// 会让模型以为用户刚刚确认过，而实际上那是另一轮的事。</para>
    ///
    /// <para>恢复后状态可能是 Locked / Degraded（已结束），此时不注入策略，只用于展示与审计。</para>
    /// </summary>
    public static Session? Restore(string? sessionId)
    {
        var card = GrillLockCard.FindLatest(sessionId);
        if (card is null) return null;

        var wanted = KeyOf(sessionId);
        // 只有"本会话"的卡能恢复成状态；别的会话的卡只当参考（否则 A 的槽位会串到 B）。
        if (!string.Equals(card.SessionId, wanted, StringComparison.OrdinalIgnoreCase)) return null;

        var s = new Session
        {
            Topic = card.Topic,
            Round = card.Round,
            MaxRounds = card.MaxRounds > 0 ? card.MaxRounds : 3,
            CardPath = card.Path,
            BlockReason = card.State == GrillLockCard.StateText(LockState.Blocked) ? "（见锁定卡）" : "",
        };

        if (Enum.TryParse<Tier>(card.Tier, ignoreCase: true, out var tier)) s.Tier = tier;
        s.State = card.State switch
        {
            "LOCKED" => LockState.Locked,
            "已降级" => LockState.Degraded,
            "阻塞" => LockState.Blocked,
            _ => LockState.Grilling,
        };

        foreach (var (id, value) in card.Slots)
            if (!string.IsNullOrWhiteSpace(value)) SetSlot(s, id, value);
        foreach (var a in card.Assumptions) s.Assumptions.Add(a);

        Sessions[wanted] = s;
        return s;
    }

    // ── 判据（纯函数，供 provider 与测试共用）──────────────────────────────

    /// <summary>六槽位定义（id + 名称 + 合格判据提示）。</summary>
    public static readonly (string Id, string Name, string Criterion)[] Slots =
    [
        ("S1", "目标", "交付物 + 成功判据（做成什么样算成了）"),
        ("S2", "边界", "In scope / Out of scope 各至少 1 条，不能是「都行」"),
        ("S3", "验收", "≥1 条可执行判据（命令/断言/可观测指标），「要好用」不算"),
        ("S4", "约束", "技术栈/兼容/性能/合规/风格基线，每条可验证或指名基线文件"),
        ("S5", "数据与状态", "实体/状态机/持久化/迁移/缓存/并发；无影响须显式声明「无」"),
        ("S6", "风险与回滚", "≥1 个不可逆点及处置 + 回滚路径；无须显式声明「无」"),
    ];

    /// <summary>
    /// Q3 硬卡关键词：命中即不可跳过、不可降级（用户说"直接做"也要阻塞）。
    /// </summary>
    private static readonly string[] CriticalMarkers =
        ["不可逆", "删除", "生产配置", "数据库", "写入数据库", "权限", "凭证", "密钥", "隐私", "个人信息", "支付", "转账"];

    /// <summary>判断一段需求文本是否命中 Q3 硬卡（纯函数）。</summary>
    public static bool HasCriticalMarker(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return CriticalMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 档位判定：Q3 → Q2 → Q1 → Q0，命中即停（与 dev-expert 一致）。
    /// isQuery=true 直接 Q0；hasCritical 直接 Q3。
    /// </summary>
    public static Tier DecideTier(string? text, bool isQuery = false, int touchedFiles = 0,
        bool boundaryUndefined = false, bool dataModelChange = false, bool acceptanceUnclear = false)
    {
        if (isQuery) return Tier.Q0Info;
        if (HasCriticalMarker(text)) return Tier.Q3Critical;
        if (boundaryUndefined || dataModelChange || acceptanceUnclear || touchedFiles >= 2)
            return Tier.Q2Complex;
        if (touchedFiles <= 3) return Tier.Q1Simple;
        return Tier.Q2Complex;
    }

    /// <summary>各档位的轮次上限与每轮问数（与 dev-expert 一致）。</summary>
    public static (int MaxRounds, int QuestionsPerRound, bool Blocking) Limits(Tier tier) => tier switch
    {
        Tier.Q0Info => (0, 0, false),
        Tier.Q1Simple => (1, 3, false),
        Tier.Q2Complex => (3, 3, true),
        Tier.Q3Critical => (5, 3, true),
        _ => (3, 3, true),
    };

    /// <summary>收敛判据：六槽位全锁 + 无空洞值 + S3 有可执行判据（调用方保证 S3 值合法）。</summary>
    public static bool IsLocked(Session s)
        => s.LockedSlots.Count == Slots.Length
           && s.LockedSlots.Contains("S3")
           && s.State == LockState.Locked;

    /// <summary>是否命中强制收敛（空转 2 轮 / 轮次耗尽）。</summary>
    public static bool ShouldForceConverge(Session s)
        => s.Round >= s.MaxRounds;

    // ── 槽位读写（2026-12-11：落盘与"伪锁定"校验都靠它）──────────────────────

    /// <summary>
    /// 空洞值：出现这些字样（或为空）的槽位**不算锁定**。
    /// <para>对应 dev-expert 收敛条件第 2 条。没有这道校验，"LOCKED"就只是一句自我声明——
    /// 模型填六个"你决定"也能锁，硬闸于是给一次空壳共识放行。</para>
    /// <para>注意：S5/S6 的显式"无"是**合格值**（表示确认过没有影响），不在空洞表里。</para>
    /// </summary>
    private static readonly string[] HollowValues =
        ["TBD", "待定", "你决定", "随便", "都行", "待补充", "未知", "不确定", "看情况"];

    /// <summary>值是否为空洞（空 / 占位词）。</summary>
    public static bool IsHollowValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var v = value.Trim();
        return HollowValues.Any(h => v.Contains(h, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 写一个槽位。值合法则记入 <see cref="Session.SlotValues"/> 并标记已锁定；
    /// 空洞值会**清掉**该槽位（防"先填 TBD 后忘改"留下假锁定）。
    /// 槽位 id 不认识返回 false。
    /// </summary>
    public static bool SetSlot(Session s, string slotId, string? value)
    {
        var id = (slotId ?? "").Trim().ToUpperInvariant();
        if (!Slots.Any(x => x.Id == id)) return false;

        if (IsHollowValue(value))
        {
            s.SlotValues.Remove(id);
            s.LockedSlots.Remove(id);
            return false;
        }

        s.SlotValues[id] = value!.Trim();
        s.LockedSlots.Add(id);
        return true;
    }

    /// <summary>仍缺内容的槽位 id（按 S1–S6 顺序）。</summary>
    public static IReadOnlyList<string> MissingSlots(Session s)
        => Slots.Where(x => !s.SlotValues.TryGetValue(x.Id, out var v) || IsHollowValue(v))
                .Select(x => x.Id).ToList();

    /// <summary>
    /// 能否判 LOCKED：六槽位都有非空洞内容。
    /// <para>比 <see cref="IsLocked"/> 严格——那个只看 id 集合与状态，
    /// 用于"状态机是否收敛"；这个用于"内容是否够格落盘"，工具入口走它。</para>
    /// </summary>
    public static bool CanLock(Session s) => MissingSlots(s).Count == 0;

    // ── 提示词 ─────────────────────────────────────────────────────────────

    /// <summary>策略文本上限（防误把整份文档塞进 Instructions）。</summary>
    public const int MaxPolicyChars = 6000;

    private static string _policyText = DefaultPolicyText;

    public static string PolicyText
    {
        get { lock (Gate) return _policyText; }
    }

    public static void SetPolicy(string? text)
    {
        var trimmed = (text ?? "").Trim();
        lock (Gate)
            _policyText = trimmed.Length == 0 || trimmed.Length > MaxPolicyChars
                ? DefaultPolicyText
                : trimmed;
    }

    public static void ResetPolicy() => SetPolicy(null);

    /// <summary>
    /// 融合 grill-me + dev-expert 的默认策略：一次一问、带推荐答案、能查就别问、
    /// Q0–Q3 档位、六槽位、四式、收敛、退出协议、Q3 硬卡、锁定卡。
    /// </summary>
    public const string DefaultPolicyText = """
        [Grill 模式 · 动手前把需求问清楚]

        你现在处于「苏格拉底式需求锁定」状态。用户已主动要求被拷问——**不要急着动手**，
        先把下面每个含糊处问到穷尽，达成可验收的共识后再实施。

        【提问铁律 · grill-me】
        - 一次只问一个问题，等用户答完再问下一个；不要一次抛一串问题。
        - 每个问题都给你的推荐答案 + 理由（"我建议 X，因为 Y；你同意吗？"），
          用户只需点头/给理由，不用从零组织答案。
        - 能从代码库/文档/工具查到的答案，**自己去查**，不要拿来问用户。
        - 沿着决策树一条分支走到底：先问前置条件，再问依赖它的下一层，
          直到每个分支都被解决（边界情况、错误路径、数据量十倍、兼容性都要想到）。

        【六槽位 · 必须全部锁定】
        S1 目标（交付物+成功判据）／S2 边界（In/Out 各≥1，不许"都行"）／
        S3 验收（≥1 条可执行判据：命令/断言/指标，"要好用"不算）／
        S4 约束（技术栈/兼容/性能/合规/风格基线，可验证）／
        S5 数据与状态（实体/状态机/持久化/迁移/缓存/并发，无则显式说"无"）／
        S6 风险与回滚（≥1 不可逆点+处置+回滚路径，无则显式说"无"）。
        槽位值只能来自用户陈述或其选定项，不许你自己填假设再标"已确认"。

        【苏格拉底四式 · 每轮至少 2 式，Q2/Q3 必用沉默点式】
        ① 定义式：把"快/稳定/安全/好用"转成可量化口径（P95< ?ms、错误率<?%…）。
        ② 沉默点式：主动指出需求里"没说"的部分（并发/空值/权限/幂等/存量数据/兼容），逐条确认。
        ③ 反例式：给一个用户方案会失效的具体场景，问"必须处理还是接受不支持"。
        ④ 反选式：问"为什么不用常见方案 B"，逼出隐藏约束。

        【档位与硬卡】
        Q0 信息查询免问；Q1 简单任务单轮确认（≤3 问）；Q2 复杂任务 2–3 轮；
        Q3 高后果（不可逆/生产配置/数据库/权限/凭证/隐私）3–5 轮且**硬卡不可跳过**。
        Q3 已被命中时，即使说"直接做/别问了"也必须输出「阻塞」并列出缺失信息，不得开工。

        【收敛与退出】
        - 每轮结束先输出三段小结：本轮已锁定 / 仍空缺 / 下一轮问什么。
        - 六槽位全满且无 TBD/你决定、S3 含可执行判据 ⇒ 输出「需求锁定卡」请用户一次性确认。
        - 用户说"直接做/按你判断" ⇒ 立即停问，但必须输出「假设清单+风险声明」
          （逐条标【未确认】+ 误判后果），并降低执行自主度（更小提交粒度、更多 checkpoint）。
        - 连续 2 轮无新信息 ⇒ 强制收敛，转降级，不要耗完轮次。

        【落盘 · 门控的凭据】
        收敛后**立刻调用 GrillLock 工具**把锁定卡写盘 —— 只在对话里说"已锁定"不算，
        硬闸（若启用）只认磁盘上的卡片：
        - state=LOCKED：六个槽位参数都必须有实质内容；工具会校验空洞值
          （TBD/待定/你决定/随便/都行），缺一个就拒绝，不许自己填假设凑数。
        - state=degraded：用户说"直接做/别问了"时用，assumptions 逐条列未确认项与误判后果。
        - state=blocked：Q3 缺关键信息时用，note 写清缺什么、为什么不能开工。
        落盘成功后把返回的卡片路径告诉用户；用户随时可用 /grill-me status 查看。

        【交付要求】
        结束质询（锁定或降级）后，重写一版清晰的需求/计划，再进入实施。
        把「Grill 状态：Q{n}/LOCKED 或 已降级(未确认 N 条)」写进交付物。
        """;

    /// <summary>把当前会话进度渲染成一段短文本（provider 拼在策略后）。</summary>
    public static string RenderProgress(Session s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[Grill 进度] 档位={s.Tier} 状态={s.State} 轮次={s.Round}/{s.MaxRounds} 主题={s.Topic}");
        var locked = string.Join("、", Slots.Where(x => s.LockedSlots.Contains(x.Id)).Select(x => x.Id))
                     ?? "无";
        var remaining = string.Join("、", Slots.Where(x => !s.LockedSlots.Contains(x.Id)).Select(x => x.Id));
        sb.AppendLine($"已锁定：{locked}" + (string.IsNullOrEmpty(remaining) ? "" : $"；仍缺：{remaining}"));
        if (s.Assumptions.Count > 0)
            sb.AppendLine($"未确认假设 {s.Assumptions.Count} 条（退出协议已触发，执行时降自主度）");
        if (!string.IsNullOrEmpty(s.BlockReason))
            sb.AppendLine($"阻塞：{s.BlockReason}");
        if (!string.IsNullOrEmpty(s.CardPath))
            sb.AppendLine($"锁定卡：{s.CardPath}");
        return sb.ToString();
    }
}
