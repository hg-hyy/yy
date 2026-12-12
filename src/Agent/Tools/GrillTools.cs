using System.ComponentModel;
using Core.Models;
using Microsoft.Extensions.AI;

namespace Agent.Tools;

/// <summary>
/// 需求锁定卡的落盘入口（2026-12-11）：<c>GrillLock</c>。
///
/// <para><b>为什么需要一个工具</b>：槽位进度只活在内存里时，"已锁定"永远只是模型的一句
/// 自我声明 —— 没有任何进程外凭据，硬闸无从判断这轮到底锁没锁。dev-expert 那套门控能
/// 跨会话生效，靠的就是把锁定卡写成文件。这个工具就是"写文件"的唯一入口。</para>
///
/// <para><b>为什么校验放在工具里而不是提示词里</b>：模型最擅长的自我合理化就是
/// "先填上，等会儿再问"。所以 LOCKED 前必须过 <see cref="GrillMode.CanLock"/> ——
/// 六槽位都得有实质内容，空洞值（TBD / 你决定 / 随便 / 都行）不算，缺一个就拒绝，
/// 并把缺哪几个原样回给模型（它看得见，能去补问，而不是换个措辞再声明一次）。</para>
///
/// <para><b>为什么 Q3 不许降级</b>：Q3 是"不可逆 / 生产配置 / 数据库 / 权限 / 凭证 / 隐私"。
/// 允许它走 degraded，等于"用户说快点做"就能越过安全闸门 —— 那正是门控存在的理由。
/// 缺信息只能 blocked（明确不开工），不能"带着假设改生产配置"。</para>
///
/// <para>实例类（与 <see cref="GoalTools"/> 同模式）：会话 id 由委托延迟取，
/// 与 plan / todo / 工作记忆共用同一个 provider，切会话不会串台。</para>
/// </summary>
public sealed class GrillTools
{
    private readonly Func<string?> _sessionIdProvider;

    public GrillTools(Func<string?>? sessionIdProvider = null)
        => _sessionIdProvider = sessionIdProvider ?? (static () => null);

    /// <summary>导出为可注册到 Agent 的函数集合。</summary>
    public IEnumerable<AIFunction> AsFunctions()
    {
        yield return AIFunctionFactory.Create(GrillLock);
    }

    [Description(
        "把「需求锁定卡」落盘（/grill-me 质询收敛后必须调用一次）。硬闸只认这张卡，" +
        "只在对话里说「已锁定」不算。state=LOCKED 时六个槽位参数必须都有实质内容，" +
        "空洞值（TBD/待定/你决定/随便/都行）会被拒绝并列出仍缺的槽位。" +
        "state=degraded 用于用户明确说「直接做/别问了」——必须逐条给 assumptions；Q3 高后果任务不允许降级。" +
        "state=blocked 用于 Q3 缺关键信息（note 写清缺什么）。")]
    public string GrillLock(
        [Description("LOCKED（六槽位齐备）／ degraded（显式降级，带假设清单）／ blocked（Q3 缺信息，不开工）")]
        string state,
        [Description("S1 目标：交付物 + 成功判据（做成什么样算成了）")] string goal = "",
        [Description("S2 边界：In scope / Out of scope 各至少 1 条，不能是「都行」")] string boundary = "",
        [Description("S3 验收：≥1 条可执行判据（命令 / 断言 / 可观测指标），「要好用」不算")] string acceptance = "",
        [Description("S4 约束：技术栈 / 兼容 / 性能 / 合规 / 风格基线，每条可验证")] string constraints = "",
        [Description("S5 数据与状态：实体 / 状态机 / 持久化 / 迁移 / 并发；无影响就写「无」")] string dataState = "",
        [Description("S6 风险与回滚：不可逆点 + 处置 + 回滚路径；没有就写「无」")] string risks = "",
        [Description("未确认假设（degraded 必填）：每条一行，写清「假设什么 + 误判后果」")] string assumptions = "",
        [Description("blocked 时必填：缺哪些关键信息、为什么不能开工")] string note = "")
    {
        var sessionId = SafeSessionId();
        var session = GrillMode.Get(sessionId);
        if (session is null)
            return "✗ 当前会话没有开启 Grill 模式（或已结束）。锁定卡只在 /grill-me 质询中落盘；"
                 + "若已结束，用 /grill-me status 查看既有卡片。";

        var want = NormalizeState(state);
        if (want is null)
            return "✗ state 只能是 LOCKED / degraded / blocked。";

        // 先把这次给的槽位内容写进去（合法值才收，空洞值会被清掉）
        GrillMode.SetSlot(session, "S1", goal);
        GrillMode.SetSlot(session, "S2", boundary);
        GrillMode.SetSlot(session, "S3", acceptance);
        GrillMode.SetSlot(session, "S4", constraints);
        GrillMode.SetSlot(session, "S5", dataState);
        GrillMode.SetSlot(session, "S6", risks);

        switch (want.Value)
        {
            case GrillMode.LockState.Locked:
            {
                if (!GrillMode.CanLock(session))
                {
                    var missing = string.Join("、", GrillMode.MissingSlots(session));
                    return $"✗ 不能判 LOCKED：仍缺 {missing}（或填的是 TBD/你决定/随便/都行 这类空洞值）。\n"
                         + "请先回去问用户补齐再落盘；不许自行填假设凑数（假设只能进 degraded 的清单）。";
                }
                session.State = GrillMode.LockState.Locked;
                break;
            }

            case GrillMode.LockState.Degraded:
            {
                // Q3 不允许降级：缺信息只能 blocked
                if (session.Tier == GrillMode.Tier.Q3Critical || GrillMode.HasCriticalMarker(session.Topic))
                    return "✗ Q3 高后果任务（不可逆/生产配置/数据库/权限/凭证/隐私）不允许降级。\n"
                         + "缺关键信息请用 state=blocked 并写明缺什么；信息齐了再 LOCKED。";

                var list = SplitAssumptions(assumptions);
                if (list.Count == 0)
                    return "✗ degraded 必须逐条给 assumptions（未确认假设 + 误判后果）。"
                         + "若其实六槽位已齐，请改用 state=LOCKED。";

                session.Assumptions.Clear();
                session.Assumptions.AddRange(list);
                session.State = GrillMode.LockState.Degraded;
                break;
            }

            case GrillMode.LockState.Blocked:
            {
                var reason = (note ?? "").Trim();
                if (reason.Length == 0)
                    return "✗ blocked 必须在 note 里写清缺什么信息、为什么不能开工。";
                session.BlockReason = reason;
                session.State = GrillMode.LockState.Blocked;
                break;
            }
        }

        var path = GrillMode.Persist(sessionId);
        if (path is null)
        {
            // 唯一会走到这里的情形：Q0（信息查询不落盘）或磁盘写失败
            if (session.Tier == GrillMode.Tier.Q0Info)
            {
                session.State = GrillMode.LockState.Grilling;   // 回滚状态，别留一个没凭据的"已锁定"
                return "✗ Q0 信息查询不生成锁定卡（不改文件就不需要门控凭据）。";
            }
            session.State = GrillMode.LockState.Grilling;
            return "✗ 锁定卡写盘失败（磁盘/权限）。状态已回滚为质询中；请检查数据根是否可写。";
        }

        var stateText = GrillLockCard.StateText(session.State);
        return $"✓ 锁定卡已落盘（{stateText}）：{path}\n"
             + $"槽位：{string.Join("、", GrillMode.Slots.Select(x => x.Id))}；"
             + (session.Assumptions.Count > 0 ? $"未确认假设 {session.Assumptions.Count} 条。" : "无未确认假设。")
             + "\n接下来按锁定内容实施；结束时把「Grill 状态：" + stateText + "」写进交付物。";
    }

    // ── 内部 ───────────────────────────────────────────────────────────────

    private string? SafeSessionId()
    {
        try { return _sessionIdProvider(); } catch { return null; }
    }

    private static GrillMode.LockState? NormalizeState(string? state)
    {
        var s = (state ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "locked" or "lock" or "锁定" or "已锁定" => GrillMode.LockState.Locked,
            "degraded" or "degrade" or "降级" or "已降级" => GrillMode.LockState.Degraded,
            "blocked" or "block" or "阻塞" => GrillMode.LockState.Blocked,
            _ => null,
        };
    }

    private static List<string> SplitAssumptions(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split(['\n', '\r', '；', ';'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.Length > 0)
            .ToList();
    }
}
