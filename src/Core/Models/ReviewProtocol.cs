using System.Collections.Concurrent;
using System.Text;

namespace Core.Models;

/// <summary>
/// 零上下文评审协议（2026-12-11，EGM "Goldfish" 那套）。
///
/// <para><b>要解决的不是"发现更多问题"，是"自我评审必然通过"</b>：同一个上下文里评自己刚写的东西，
/// 结论只会越评越对 —— 那是 LLM 的结构性缺陷，不是态度问题。唯一有效的解法是
/// <b>换一个没有这段对话的评审者</b>。所以本协议的每一条判据，本质都在防"用同上下文自评冒充评审"。</para>
///
/// <para><b>为什么要有机械状态机而不是写在提示词里</b>：EGM 自己的评测说强模型裸跑已能找到
/// 97–100% 的真问题 —— 评审的价值不在检出率，而在<b>决策纪律</b>：什么时候算完、
/// 改完之后要不要再看一遍、评审没跑成能不能算通过。这些只要留在提示词里，模型一定会给自己放行。</para>
///
/// <para><b>与派发台账的关系</b>：每一轮评审必须挂一个真实存在的 <c>taskId</c>（<c>RunSubAgent</c> 返回的），
/// 且台账里该任务的 <c>child</c> 必须就是这次登记的评审者 —— 这是"确实换了个上下文"的唯一证据。
/// 没有台账记录 = 没派过 = 不算评审，直接拒。</para>
/// </summary>
public static class ReviewProtocol
{
    /// <summary>无会话 id 时的槽位（与 <see cref="GrillMode"/> 一致）。</summary>
    public const string GlobalSessionKey = "__global__";

    /// <summary>轮次上限：到顶仍未收敛就交回用户，不许无限自我循环。</summary>
    public const int MaxRounds = 5;

    /// <summary>连续多少轮 clean 才算收敛（一轮 clean 可能只是"这次没看仔细"）。</summary>
    public const int RequiredCleanRounds = 2;

    /// <summary>
    /// 逐字转写的最小长度。EGM 的判据是"写不出转写 = 没理解，直接 Blocker"。
    /// 这里落成"少于这个长度就不许记这一轮" —— 一句话的"我看了，没问题"不算转写。
    /// </summary>
    public const int MinTranscriptChars = 80;

    /// <summary>
    /// 评审者**只能**用这些工具（fail-closed 白名单）。
    ///
    /// <para>为什么是白名单而不是"写入类黑名单"：黑名单要跟着新工具走，漏一个就是
    /// "评审者顺手把文件改了"。白名单下新增工具默认不可用，改不坏东西。</para>
    /// </summary>
    public static readonly IReadOnlySet<string> ReadOnlyTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ReadFile", "ListDirectory", "SummarizeTree", "GlobalSearch", "SearchFiles",
        "OpenResource", "ReadUrl", "VerifyFileExists", "ReadWorkspace", "ListLogs",
        "ReadContextNote", "SearchContextNotes", "GetCurrentDateTime",
    };

    /// <summary>严重度只有三档。多出来的档位只会让"这个到底算不算问题"变成争论。</summary>
    public enum Severity
    {
        Blocker,
        Major,
        Nit,
    }

    /// <summary>一轮的结论。</summary>
    public enum Verdict
    {
        /// <summary>看过了，没有问题（必须有转写与"查了什么"）。</summary>
        Clean,
        /// <summary>有问题（每条必须带证据）。</summary>
        Issues,
        /// <summary>评审没跑成（超时/报错/没派出去）——**不算 clean，也不清零**。</summary>
        NotRun,
    }

    /// <summary>下一步该做什么（机械给出，不靠模型自觉）。</summary>
    public enum NextAction
    {
        RunReviewer,
        FixThenReview,
        Settle,
        EscalateToUser,
    }

    public sealed class Finding
    {
        public Severity Severity { get; init; }
        public string Title { get; init; } = "";
        public string Evidence { get; init; } = "";
    }

    public sealed class RoundResult
    {
        public int Index { get; init; }
        public Verdict Verdict { get; init; }
        public string TaskId { get; init; } = "";
        public IReadOnlyList<Finding> Findings { get; init; } = [];
        public DateTimeOffset At { get; init; }
    }

    public sealed class Session
    {
        public string Target { get; set; } = "";
        /// <summary>评审者 key（必须与台账里该任务的 child 一致）。</summary>
        public string ReviewerKey { get; set; } = "";
        public List<RoundResult> Rounds { get; } = [];
        /// <summary>连续 clean 轮数（Issues 清零、NotRun 不变）。</summary>
        public int CleanStreak { get; set; }
        /// <summary>收敛之后又改过几次（改过就要重新攒 clean）。</summary>
        public int FixCount { get; set; }
        public bool Settled { get; set; }
    }

    private static readonly ConcurrentDictionary<string, Session> Sessions = new(StringComparer.Ordinal);
    private static volatile Func<string?>? _sessionIdProvider;

    public static void SetSessionIdProvider(Func<string?>? provider) => _sessionIdProvider = provider;

    private static string KeyOf(string? sessionId)
    {
        var raw = (sessionId ?? "").Trim();
        return raw.Length == 0 ? GlobalSessionKey : raw;
    }

    public static Session? Current => Get(_sessionIdProvider?.Invoke());

    public static Session? Get(string? sessionId)
        => Sessions.TryGetValue(KeyOf(sessionId), out var s) ? s : null;

    public static Session Begin(string? sessionId, string target, string reviewerKey)
    {
        var s = new Session { Target = target.Trim(), ReviewerKey = reviewerKey.Trim() };
        Sessions[KeyOf(sessionId)] = s;
        return s;
    }

    public static void Stop(string? sessionId) => Sessions.TryRemove(KeyOf(sessionId), out _);

    public static void ResetAll() => Sessions.Clear();

    // ── 判据（纯函数）──────────────────────────────────────────────────────

    /// <summary>
    /// "真的能读到东西"的核心读取工具。与 <see cref="ReadOnlyTools"/> 的区别：
    /// 那个管"能不能写"，这个管"能不能看"——只有 <c>GetCurrentDateTime</c> 的评审者
    /// 技术上只读，实际上什么也评不了。
    /// </summary>
    public static readonly IReadOnlySet<string> CoreReadTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ReadFile", "SearchFiles", "GlobalSearch", "ListDirectory",
        "ReadWorkspace", "OpenResource", "ReadUrl", "VerifyFileExists",
    };

    /// <summary>
    /// 评审者的工具集是否全是只读。返回 null = 合格；否则是给人看的原因。
    /// </summary>
    public static string? ValidateReviewerTools(IEnumerable<string>? tools)
    {
        var list = (tools ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        if (list.Count == 0) return "评审者没有声明任何工具：读不到东西的评审只会凭印象说话。";

        var bad = list.Where(t => !ReadOnlyTools.Contains(t)).ToList();
        if (bad.Count > 0)
            return $"评审者必须是只读的，这些工具不在只读清单里：{string.Join("、", bad)}。"
                 + "评审者改文件 = 既当运动员又当裁判；要改请让主 Agent 改完再来一轮。";
        return null;
    }

    /// <summary>
    /// 评审者**实际**能拿到什么：定义里的只读工具 ∩ 父 Agent 的白名单。
    ///
    /// <para><b>为什么要在 begin 时就判</b>：子代理的工具集是"父白名单 ∩ 定义 − 全局禁用"。
    /// 用户面板里没勾 <c>ReadFile</c> 时，评审者派出去也是空手——它只会回一句
    /// "我读不到文件"，白烧一次委派（几分钟 + 一轮 token）。在派之前就拦住并说清
    /// "去勾哪几个"，比让模型自己发现要便宜得多。</para>
    ///
    /// <para><paramref name="parentVisible"/> 为 null = 全量模式（没有白名单），无需判。</para>
    /// </summary>
    public static string? ValidateReviewerReach(
        IEnumerable<string>? declaredTools, IReadOnlyCollection<string>? parentVisible)
    {
        if (parentVisible is null) return null;

        var declared = (declaredTools ?? []).Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim()).ToList();
        var visible = new HashSet<string>(parentVisible, StringComparer.OrdinalIgnoreCase);

        var reachableReaders = declared.Where(t => CoreReadTools.Contains(t) && visible.Contains(t)).ToList();
        if (reachableReaders.Count > 0) return null;

        var blocked = declared.Where(t => CoreReadTools.Contains(t) && !visible.Contains(t)).ToList();
        if (blocked.Count == 0)
            return "评审者定义里没有任何核心读取工具（ReadFile/SearchFiles/…），它读不到东西，评不了。";

        return $"评审者派出去也读不到东西：父白名单里缺 {string.Join("、", blocked)}。"
             + "请先在工具面板勾选这些工具（或在 Toolconfig 里启用），再重新 begin；"
             + "否则它只能凭印象评，结论不可信。";
    }

    /// <summary>
    /// 校验一轮记录。返回 null = 可以记；否则是给人看的原因（工具原样回给模型）。
    /// </summary>
    public static string? ValidateRecord(
        Session session, string? taskId, Verdict verdict, string? transcript, IReadOnlyList<Finding> findings)
    {
        if (session.Rounds.Count >= MaxRounds)
            return $"已达 {MaxRounds} 轮上限，不能再记。请把未收敛项交回用户决定（不要自己宣布通过）。";

        if (string.IsNullOrWhiteSpace(taskId))
            return "必须给 taskId（RunSubAgent 返回的任务号）：没有派发记录 = 没有换上下文 = 不算评审。";

        if (verdict == Verdict.NotRun)
            return null;   // 没跑成也要记：它既不算 clean，也不清零

        var text = (transcript ?? "").Trim();
        if (text.Length < MinTranscriptChars)
            return $"缺逐字转写（至少 {MinTranscriptChars} 字）。评审的第一条判据是"
                 + "「能复述被评审的东西」——写不出转写就说明没读懂，那一轮的结论不可信。"
                 + "请让评审者先转写要点再下结论。";

        if (verdict == Verdict.Clean && findings.Count > 0)
            return "verdict=clean 但带了 findings：要么记 issues，要么把这些删掉。";

        if (verdict == Verdict.Issues && findings.Count == 0)
            return "verdict=issues 但没给任何 finding：说有问题就要指出是哪一条。";

        foreach (var f in findings)
        {
            if (string.IsNullOrWhiteSpace(f.Title)) return "每条 finding 都要有标题。";
            if (string.IsNullOrWhiteSpace(f.Evidence))
                return $"finding「{f.Title}」缺证据。没有锚点（文件/行/原文）的问题等于意见，评审者不许提意见。";
        }
        return null;
    }

    /// <summary>记一轮（调用方已过 <see cref="ValidateRecord"/>）。</summary>
    public static RoundResult Apply(Session session, string taskId, Verdict verdict,
        IReadOnlyList<Finding> findings, DateTimeOffset? at = null)
    {
        var round = new RoundResult
        {
            Index = session.Rounds.Count + 1,
            Verdict = verdict,
            TaskId = taskId.Trim(),
            Findings = findings,
            At = at ?? DateTimeOffset.Now,
        };
        session.Rounds.Add(round);

        switch (verdict)
        {
            case Verdict.Clean: session.CleanStreak++; break;
            case Verdict.Issues: session.CleanStreak = 0; break;
            case Verdict.NotRun: break;   // 不清零也不算 clean
        }

        if (session.CleanStreak >= RequiredCleanRounds) session.Settled = true;
        return round;
    }

    /// <summary>
    /// 主 Agent 改完之后登记一次。<b>applied fix ≠ settled</b>：改过就要重新攒 clean，
    /// 否则"我改完了"会直接继承上一轮的 clean 计数 —— 而改动本身可能引入新问题。
    /// </summary>
    public static void NoteFix(Session session)
    {
        session.CleanStreak = 0;
        session.FixCount++;
        session.Settled = false;
    }

    /// <summary>能否宣布收敛：连续 clean 且最后一轮也是 clean。</summary>
    public static bool CanSettle(Session session)
        => session.CleanStreak >= RequiredCleanRounds
           && session.Rounds.Count > 0
           && session.Rounds[^1].Verdict == Verdict.Clean;

    /// <summary>下一步（机械判定，不看模型心情）。</summary>
    public static NextAction Next(Session session)
    {
        if (CanSettle(session)) return NextAction.Settle;
        if (session.Rounds.Count >= MaxRounds) return NextAction.EscalateToUser;

        var last = session.Rounds.Count == 0 ? (Verdict?)null : session.Rounds[^1].Verdict;
        return last == Verdict.Issues ? NextAction.FixThenReview : NextAction.RunReviewer;
    }

    /// <summary>渲染进度（喂给模型与用户看的是同一份）。</summary>
    public static string RenderStatus(Session session)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[评审进度] 目标={session.Target} 评审者={session.ReviewerKey} "
                      + $"轮次={session.Rounds.Count}/{MaxRounds} 连续clean={session.CleanStreak}/{RequiredCleanRounds}"
                      + (session.FixCount > 0 ? $" 改过={session.FixCount}次" : ""));
        if (session.Rounds.Count > 0)
        {
            var last = session.Rounds[^1];
            sb.AppendLine($"最后一轮：#{last.Index} {last.Verdict}"
                          + (last.Findings.Count > 0 ? $"（{Describe(last.Findings)}）" : ""));
        }
        sb.AppendLine($"下一步：{Describe(Next(session))}");
        return sb.ToString();
    }

    /// <summary>各严重度的条数（Blocker/Major/Nit）。</summary>
    public static string Describe(IReadOnlyList<Finding> findings)
    {
        if (findings.Count == 0) return "无";
        return $"Blocker {findings.Count(f => f.Severity == Severity.Blocker)}"
               + $" / Major {findings.Count(f => f.Severity == Severity.Major)}"
               + $" / Nit {findings.Count(f => f.Severity == Severity.Nit)}";
    }

    public static string Describe(NextAction action) => action switch
    {
        NextAction.RunReviewer => "派评审者看一轮（新上下文，只读）",
        NextAction.FixThenReview => "先按 finding 改，改完登记 applied 再评审一轮",
        NextAction.Settle => "已收敛：连续两轮 clean，可以交付",
        NextAction.EscalateToUser => $"已到 {MaxRounds} 轮仍未收敛：把未解决项交回用户决定",
        _ => action.ToString(),
    };

    /// <summary>
    /// 交给评审者的任务全文（主 Agent 原样贴进 <c>RunSubAgent</c>）。
    ///
    /// <para>把它做成模板而不是让模型自由发挥：转写要求、三档严重度、证据锚点、
    /// 不许改文件 —— 这四条只要少一条，评审就会退化成"感觉还行"。</para>
    /// </summary>
    public static string BuildBrief(Session session, string? extraContext = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("【任务】评审下面这个东西，只找问题，不要改任何文件。");
        sb.AppendLine();
        sb.AppendLine("【评审对象】" + session.Target);
        sb.AppendLine();
        sb.AppendLine("【必须先转写】先用自己的话逐段复述你读到的内容（≥" + MinTranscriptChars
                      + " 字）：改了什么、为什么这么改、边界在哪。转写不出就说明没读懂 —— 直接回报「无法转写」。");
        sb.AppendLine();
        sb.AppendLine("【只有三档严重度】Blocker（会导致错误/数据丢失/安全问题的）／"
                      + "Major（行为不符合需求或会误导使用者的）／Nit（措辞与风格）。");
        sb.AppendLine("每条必须带证据：文件路径 + 行号或原文短句。**没有锚点的问题不要提**。");
        sb.AppendLine();
        sb.AppendLine("【结论格式】");
        sb.AppendLine("第一段：转写。");
        sb.AppendLine("第二段：findings，每行 `严重度|标题|证据`；没有就写 `clean`。");
        sb.AppendLine("第三段：你实际检查了什么（列出来，便于判断这轮够不够）。");
        sb.AppendLine();
        sb.AppendLine("【边界】你不写文件、不改代码、不跑有副作用的命令；只输出评审意见。");
        if (!string.IsNullOrWhiteSpace(extraContext))
        {
            sb.AppendLine();
            sb.AppendLine("【补充上下文】" + extraContext.Trim());
        }
        return sb.ToString();
    }

    /// <summary>解析 `严重度|标题|证据` 三列（每行一条）。解析不了返回错误原因。</summary>
    public static string? TryParseFindings(string? raw, out List<Finding> findings)
    {
        findings = [];
        if (string.IsNullOrWhiteSpace(raw)) return null;

        foreach (var line in raw.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var text = line.Trim();
            if (text.Length == 0) continue;

            var parts = text.Split('|');
            if (parts.Length < 3)
                return $"finding 格式不对：「{Trim(text)}」。每行必须是 `严重度|标题|证据` 三列。";

            var severity = parts[0].Trim().ToLowerInvariant() switch
            {
                "blocker" or "阻塞" or "阻断" => Severity.Blocker,
                "major" or "重要" => Severity.Major,
                "nit" or "轻微" or "建议" => Severity.Nit,
                _ => (Severity?)null,
            };
            if (severity is null)
                return $"严重度只能是 Blocker / Major / Nit：「{parts[0].Trim()}」不认识。";

            findings.Add(new Finding
            {
                Severity = severity.Value,
                Title = parts[1].Trim(),
                Evidence = string.Join('|', parts.Skip(2)).Trim(),
            });
        }
        return null;
    }

    private static string Trim(string text) => text.Length <= 40 ? text : text[..40] + "…";
}
