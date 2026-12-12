using Core.Helpers;
using Core.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Core.Services;

/// <summary>目标的阶段.`blocked` 是唯一"因问题停止"的持久态,必须带原因.</summary>
public static class GoalPhase
{
    public const string Active = "active";
    public const string Paused = "paused";
    public const string Blocked = "blocked";
    public const string Complete = "complete";

    public static bool IsValid(string? phase) =>
        phase is Active or Paused or Blocked or Complete;
}

/// <summary>一个待完成的目标(含轮次预算).</summary>
public sealed class AgentGoal
{
    [JsonPropertyName("objective")] public string Objective { get; set; } = "";
    [JsonPropertyName("phase")] public string Phase { get; set; } = GoalPhase.Active;
    /// <summary>预算:最多允许多少次模型请求轮次.达到即熔断,防无界自循环烧 token.</summary>
    [JsonPropertyName("maxRounds")] public int MaxRounds { get; set; } = 5;
    [JsonPropertyName("roundsStarted")] public int RoundsStarted { get; set; }
    /// <summary>
    /// 乐观锁版本号(2026-11-14,P2-1).每次成功写入 +1.
    /// 跨进程/跨线程同时改一个 goal 时,拿旧版本来写会被拒绝,避免"读-改-写"互相覆盖
    /// 把轮次预算吃掉或复位.旧文件没有该字段 ⇒ 反序列化为 0,向后兼容.
    /// </summary>
    [JsonPropertyName("revision")] public int Revision { get; set; }
    /// <summary>blocked 时的人话原因(给用户与模型看).</summary>
    [JsonPropertyName("blockReason")] public string? BlockReason { get; set; }

    /// <summary>
    /// 验收条件（2026-12-07，G10）。一段文本清单，模型自检用；续跑时原样重述。
    /// <para>为什么不结构化：机检（文件存在/命令退出码）只覆盖极小一部分目标，
    /// 而"这个测试方案是否覆盖了所有需求点"这种判断只能由模型做。文本清单 + 强制收尾调用，
    /// 比一个只能判三种条件的机检器更通用。</para>
    /// </summary>
    [JsonPropertyName("acceptance")] public string? Acceptance { get; set; }

    /// <summary>
    /// 已经自动续跑过几次（2026-12-07，G10）。**落盘**累计。
    /// <para>★ 必须持久化：goal 跨 RunAsync 存活，如果只在单次调用内计数，
    /// 用户每说一句话都会重新获得 N 次续跑额度 —— 那就成了"每次聊天都被强行续跑"。</para>
    /// </summary>
    [JsonPropertyName("continuationsUsed")] public int ContinuationsUsed { get; set; }

    /// <summary>最多自动续跑几次（<c>GoalBegin</c> 参数，默认 3；0 = 关掉自动续跑）。</summary>
    [JsonPropertyName("maxContinuations")] public int MaxContinuations { get; set; } = 3;
    [JsonPropertyName("createdAt")] public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>
/// 目标(goal)状态:内存 + 按会话落盘.
///
/// ★★★ 2026-11-14:借鉴 DeepSeek Harness 的 goal 子系统,取最小内核:
///   `Objective + Phase + MaxRounds + RoundsStarted` + 乐观计数.
///
/// 解决的失败模式:
///   ① 长任务跨多轮后丢锚点——"还在追同一个目标吗"没有任何记录;
///   ② **无界自循环**——模型反复"继续"烧 token.旧的 <c>MaxApprovalRounds=60</c>
///      是审批维度的**事后**熔断;goal 预算是任务维度的**事前**预算.
///   ③ 重启归零——落盘后目标与已耗轮次还在.
///
/// 刻意的取舍:**不自动续跑**.预算耗尽只产生结局通知(goal-budget-exhausted),
/// 由用户决定"提高预算重来"还是"收工"——自动续跑在无人在场的桌面产品里
/// 就是失控的定时炸弹.dsh 的 activation/disarm 机制(进程内续跑权)按需再抄.
/// </summary>
public static class AgentGoalStore
{
    private static readonly object Gate = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>预算上限夹取:太小的预算没有意义(1 轮 = 普通问答),太大的等于没有.</summary>
    public const int MinRounds = 2;
    public const int MaxRoundsCap = 50;

    public static string PathOf(string? sessionId, string? rootDir = null)
    {
        var root = rootDir ?? Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "goals");
        var raw = (sessionId ?? "").Trim();
        var key = raw.Length == 0
            ? "default"
            : new string(raw.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
        if (key.Length > 64) key = key[..64];
        return Path.Combine(root, $"{key}.json");
    }

    /// <summary>读当前目标.无 / 损坏 → null(坏数据不杀进程).</summary>
    public static AgentGoal? Load(string? sessionId, string? rootDir = null)
    {
        try
        {
            var path = PathOf(sessionId, rootDir);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<AgentGoal>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
        }
        catch { return null; }
    }

    /// <summary>覆盖写(新建 / 清除用).**不修改 Revision**.
    /// <para>★ 2026-11-17:与 <see cref="TrySave"/> 共用同一把 <c>Gate</c> 并原子替换.
    /// 旧实现无锁直写:① 与 TrySave 并发时会把"带 Revision 的那份"冲掉(乐观锁失效);
    /// ② 写一半被杀 ⇒ 半截 JSON ⇒ <see cref="Load"/> 返回 null ⇒ 目标预算静默清零.</para>
    /// </summary>
    public static void Save(string? sessionId, AgentGoal? goal, string? rootDir = null)
    {
        try
        {
            lock (Gate)
            {
                var path = PathOf(sessionId, rootDir);
                if (goal is null)
                {
                    if (File.Exists(path)) File.Delete(path);
                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(goal, JsonOptions), Encoding.UTF8);
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch { }
    }

    /// <summary>
    /// ★ 2026-11-14(P2-1):**乐观锁写入**.只有磁盘上的 Revision 仍等于
    /// <paramref name="expectedRevision"/> 才写入,并把版本 +1;否则返回 false(调用方重读重试).
    /// 这是"读-改-写"不互相覆盖的唯一保证——进程内 lock 管不住另一个进程.
    /// </summary>
    public static bool TrySave(string? sessionId, AgentGoal? goal, int expectedRevision, string? rootDir = null)
    {
        lock (Gate)
        {
            var current = Load(sessionId, rootDir);
            var currentRevision = current?.Revision ?? -1;
            if (currentRevision != expectedRevision) return false;

            if (goal is not null) goal.Revision = expectedRevision + 1;
            Save(sessionId, goal, rootDir);
            return true;
        }
    }

    /// <summary>
    /// 消耗一轮预算.goal 激活时 <c>RoundsStarted++</c>;
    /// 返回 false 表示预算已耗尽(调用方应停止发起新请求并给出结局通知).
    ///
    /// ★ 2026-11-14:改成乐观锁循环——读版本 → 改计数 → 按版本写;被别的写入者抢先就重读重试.
    /// 冲突重试耗尽时**放行**而不是卡死:日志是旁路,不该因为两个进程抢写把用户的提问挂住.
    /// </summary>
    public static bool TryConsumeRound(string? sessionId, string? rootDir = null)
    {
        const int MaxAttempts = 4;

        lock (Gate)
        {
            for (int attempt = 0; attempt < MaxAttempts; attempt++)
            {
                var goal = Load(sessionId, rootDir);
                if (goal is null || goal.Phase != GoalPhase.Active) return true; // 无目标 = 不设限

                var expected = goal.Revision;
                goal.RoundsStarted++;

                if (!TrySave(sessionId, goal, expected, rootDir))
                    continue; // 版本被别人推进了,重读再试

                return goal.RoundsStarted <= goal.MaxRounds;
            }

            return true;
        }
    }

    /// <summary>自动续跑的次数上限夹取。</summary>
    public const int MaxContinuationsCap = 10;

    /// <summary>
    /// 尝试记一次**验收驱动的自动续跑**（2026-12-07，G10）。
    /// 返回**记账后**的目标快照；<c>null</c> = 不该续（额度用完 / 没目标 / 预算已尽）。
    ///
    /// <para><b>四个条件缺一不可</b>：</para>
    /// <list type="number">
    ///   <item>有 Active 目标（没设目标 = 普通对话，绝不自动续跑）；</item>
    ///   <item><see cref="AgentGoal.MaxContinuations"/> &gt; 0（用户没关掉）；</item>
    ///   <item><see cref="AgentGoal.ContinuationsUsed"/> 还没用完；</item>
    ///   <item>轮次预算没耗尽（否则续跑只会立刻撞预算，白跑一轮）。</item>
    /// </list>
    ///
    /// <para>★ 模型调了 <c>GoalComplete</c> 时 goal 已被删、<c>GoalBlocked</c> 时 Phase 已变 ——
    /// 两者都会让这里返回 false。所以"收尾"永远由模型显式表达，产品不替它判断。</para>
    /// </summary>
    public static AgentGoal? TryRecordContinuation(string? sessionId, string? rootDir = null)
    {
        const int MaxAttempts = 4;

        lock (Gate)
        {
            for (int attempt = 0; attempt < MaxAttempts; attempt++)
            {
                var goal = Load(sessionId, rootDir);
                if (goal is null || goal.Phase != GoalPhase.Active) return null;
                if (goal.MaxContinuations <= 0) return null;
                if (goal.ContinuationsUsed >= goal.MaxContinuations) return null;
                if (goal.RoundsStarted >= goal.MaxRounds) return null;

                var expected = goal.Revision;
                goal.ContinuationsUsed++;

                if (!TrySave(sessionId, goal, expected, rootDir))
                    continue;   // 版本被别人推进了，重读再试

                // 返回**记账后**的快照：调用方要拿 ContinuationsUsed 写日志与消息，
                // 再 Load 一次既多一次 IO，也可能读到别人刚改的版本。
                return goal;
            }

            return null;
        }
    }

    /// <summary>渲染成人/模型都能读的一行摘要.</summary>
    public static string Render(AgentGoal? goal)
    {
        if (goal is null) return "（当前没有设定目标）";

        var remaining = Math.Max(0, goal.MaxRounds - goal.RoundsStarted);
        var phase = goal.Phase switch
        {
            GoalPhase.Active => "进行中",
            GoalPhase.Paused => "已暂停",
            GoalPhase.Blocked => "受阻",
            GoalPhase.Complete => "已完成",
            _ => goal.Phase,
        };

        var line = $"目标：{goal.Objective}｜{phase}｜轮次 {goal.RoundsStarted}/{goal.MaxRounds}（剩 {remaining}）";

        // ★ 2026-12-07（G10）：续跑额度要可见 —— 模型得知道"还能自己续几次"，
        //   否则它不知道"现在停一下"和"必须现在收尾"的区别。
        if (goal.MaxContinuations > 0)
            line += $"｜自动续跑 {goal.ContinuationsUsed}/{goal.MaxContinuations}";

        if (!string.IsNullOrWhiteSpace(goal.Acceptance))
            line += $"\n验收条件：{goal.Acceptance.Trim()}";

        return goal.Phase == GoalPhase.Blocked && !string.IsNullOrWhiteSpace(goal.BlockReason)
            ? line + $"\n受阻原因：{goal.BlockReason}"
            : line;
    }
}
