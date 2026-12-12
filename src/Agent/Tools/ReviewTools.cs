using System.ComponentModel;
using Agent.Services;
using Core.Models;
using Microsoft.Extensions.AI;

namespace Agent.Tools;

/// <summary>
/// 零上下文评审的推进工具：<c>ReviewRound</c>（2026-12-11）。
///
/// <para><b>它不做评审，它只做三件事</b>：① 给出"该派谁、怎么派"的任务全文（<c>begin</c>）；
/// ② 收下评审结果并核对"确实换过上下文"（<c>record</c>）；③ 机械地回答"能不能算完"（<c>status</c>）。</para>
///
/// <para><b>为什么核对要读派发台账</b>：模型最容易做的自我合理化是"我已经在心里评过了"。
/// 所以每一轮必须挂一个 <c>RunSubAgent</c> 返回的真实 <c>taskId</c>，且台账里该任务的 child
/// 必须就是这次登记的评审者 —— 这是"确实换了个上下文"的唯一客观证据。查不到就拒，
/// 拒绝理由直接回给模型（它看得懂，能去真派一次）。</para>
///
/// <para><b>为什么改完要单独登记</b>：<c>applied</c> 会把连续 clean 计数清零。
/// 不这么做，"我改完了"就会继承上一轮的 clean —— 而改动本身完全可能引入新问题。
/// 这条是 EGM 的 <c>applied fix ≠ settled</c>，也是本协议里最容易被跳过的一步。</para>
/// </summary>
public sealed class ReviewTools
{
    private readonly Func<string?> _sessionIdProvider;
    private readonly Func<string, AgentDescriptor?> _findAgent;
    private readonly DelegationLedger _ledger;
    private readonly Func<IReadOnlyCollection<string>?> _parentVisible;

    /// <param name="parentVisible">
    /// 父 Agent 当前的工具白名单（null = 全量模式）。
    /// 用来在 <c>begin</c> 时判"评审者派出去能不能真读到东西" —— 子代理的工具集是
    /// "父白名单 ∩ 定义"，用户没勾 <c>ReadFile</c> 时派了也是空手。
    /// </param>
    public ReviewTools(
        Func<string?>? sessionIdProvider = null,
        Func<string, AgentDescriptor?>? findAgent = null,
        DelegationLedger? ledger = null,
        Func<IReadOnlyCollection<string>?>? parentVisible = null)
    {
        _sessionIdProvider = sessionIdProvider ?? (static () => null);
        _findAgent = findAgent ?? (static _ => null);
        _ledger = ledger ?? DelegationLedger.Shared;
        _parentVisible = parentVisible ?? (static () => null);
    }

    public IEnumerable<AIFunction> AsFunctions()
    {
        yield return AIFunctionFactory.Create(ReviewRound);
    }

    [Description(
        "零上下文评审的推进器（EGM Goldfish 协议）。"
        + "action=begin：开一轮评审，返回可直接贴给 RunSubAgent 的任务全文（要求评审者先逐字转写、只给三档严重度、必须带证据、不许改文件）；"
        + "action=record：收下评审结果（必须给 RunSubAgent 返回的 taskId，且台账里该任务的子代理就是登记的评审者，否则视为同上下文自评、拒收）；"
        + "action=applied：你按 finding 改完之后登记一次（会把连续 clean 清零 —— 改过就要重新评审）；"
        + "action=status：看进度与下一步。连续两轮 clean 才算收敛，最多 5 轮。")]
    public string ReviewRound(
        [Description("begin / record / applied / status")] string action,
        [Description("begin 必填：评审对象（改了什么、哪几个文件、要验证什么）")] string target = "",
        [Description("begin 必填：评审者子 Agent 的 key（必须只读，见 ListSubAgents）")] string reviewer = "",
        [Description("record 必填：RunSubAgent 返回的任务号")] string taskId = "",
        [Description("record 必填：clean / issues / not-run")] string verdict = "",
        [Description("record 必填：评审者对被评审内容的逐字转写（≥80 字）。写不出就说明没读懂，这一轮不可信")]
        string transcript = "",
        [Description("record 可选：每行一条 `严重度|标题|证据`，严重度只能是 Blocker/Major/Nit；没有就留空")]
        string findings = "")
    {
        var sessionId = SafeSessionId();
        var act = (action ?? "").Trim().ToLowerInvariant();

        switch (act)
        {
            case "begin":
            case "start":
                return Begin(sessionId, target, reviewer);

            case "record":
            case "submit":
                return Record(sessionId, taskId, verdict, transcript, findings);

            case "applied":
            case "fix":
            {
                var session = ReviewProtocol.Get(sessionId);
                if (session is null) return "✗ 还没有开始评审。先用 action=begin 开一轮。";
                ReviewProtocol.NoteFix(session);
                return "✓ 已登记「改完了」。连续 clean 已清零 —— 改过就要重新评一轮。\n"
                       + ReviewProtocol.RenderStatus(session);
            }

            case "status":
            case "s":
            {
                var session = ReviewProtocol.Get(sessionId);
                return session is null
                    ? "当前会话没有进行中的评审。用 action=begin 开一轮。"
                    : ReviewProtocol.RenderStatus(session);
            }

            default:
                return "✗ action 只能是 begin / record / applied / status。";
        }
    }

    private string Begin(string? sessionId, string target, string reviewer)
    {
        if (string.IsNullOrWhiteSpace(target))
            return "✗ begin 需要 target：说清评审对象（改了什么、哪几个文件、要验证什么）。";
        if (string.IsNullOrWhiteSpace(reviewer))
            return "✗ begin 需要 reviewer：给一个**只读**的子 Agent key（ListSubAgents 可看）。";

        var descriptor = _findAgent(reviewer.Trim());
        if (descriptor is null)
            return $"✗ 没有叫「{reviewer.Trim()}」的子 Agent。用 ListSubAgents 看可用清单；"
                 + "评审必须派给独立上下文，不能用主 Agent 自己评。";

        var toolsError = ReviewProtocol.ValidateReviewerTools(descriptor.Tools);
        if (toolsError is not null) return "✗ " + toolsError;

        // ★ 2026-12-11：派之前先看"它到底能不能读到东西"。用户没勾 ReadFile 时，
        //   评审者派出去只会回"我读不到文件"，白烧一次委派 —— 这里直接拦住并说清去勾哪几个。
        var reachError = ReviewProtocol.ValidateReviewerReach(descriptor.Tools, SafeParentVisible());
        if (reachError is not null) return "✗ " + reachError;

        var session = ReviewProtocol.Begin(sessionId, target, descriptor.Key);
        return "✓ 已开一轮评审（" + descriptor.Name + " · " + descriptor.Key + "）。\n\n"
               + "把下面这段**原样**交给 RunSubAgent：\n"
               + "──────────\n"
               + ReviewProtocol.BuildBrief(session)
               + "──────────\n"
               + "派完拿回 taskId，再用 action=record 登记结果（verdict + 转写 + findings）。";
    }

    private string Record(string? sessionId, string taskId, string verdict, string transcript, string findings)
    {
        var session = ReviewProtocol.Get(sessionId);
        if (session is null) return "✗ 还没有开始评审。先用 action=begin 开一轮。";

        var v = (verdict ?? "").Trim().ToLowerInvariant() switch
        {
            "clean" or "通过" or "无问题" => ReviewProtocol.Verdict.Clean,
            "issues" or "有问题" => ReviewProtocol.Verdict.Issues,
            "not-run" or "notrun" or "没跑成" or "未运行" => ReviewProtocol.Verdict.NotRun,
            _ => (ReviewProtocol.Verdict?)null,
        };
        if (v is null) return "✗ verdict 只能是 clean / issues / not-run。";

        // ★ 换上下文的唯一证据：台账里这个 taskId 的子代理必须是登记的评审者。
        var ledgerHit = _ledger.Read(500).FirstOrDefault(r =>
            string.Equals(r.TaskId, (taskId ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

        if (ledgerHit is null)
            return $"✗ 台账里没有 taskId「{(taskId ?? "").Trim()}」的派发记录。\n"
                 + "同上下文自评不算评审（自己评自己只会越评越对）。请真的用 RunSubAgent 派一次"
                 + "（任务全文用 action=begin 返回的那段），拿回 taskId 再来登记。";

        if (!string.Equals(ledgerHit.ChildKey, session.ReviewerKey, StringComparison.OrdinalIgnoreCase))
            return $"✗ 这次派发派给了「{ledgerHit.ChildKey}」，但本轮评审登记的是「{session.ReviewerKey}」。\n"
                 + "要么换回登记的评审者，要么重新 begin 一次（评审者换了，上一轮的 clean 不能顺延）。";

        var parseError = ReviewProtocol.TryParseFindings(findings, out var list);
        if (parseError is not null) return "✗ " + parseError;

        var error = ReviewProtocol.ValidateRecord(session, taskId, v.Value, transcript, list);
        if (error is not null) return "✗ " + error;

        var round = ReviewProtocol.Apply(session, taskId, v.Value, list);
        var tail = v.Value == ReviewProtocol.Verdict.NotRun
            ? "\n（评审没跑成不算通过。如果它回报的是「缺工具」，去工具面板勾上 ReadFile/SearchFiles 再派一轮。）"
            : "";
        return $"✓ 已记第 {round.Index} 轮：{round.Verdict}"
               + (list.Count > 0 ? $"（{ReviewProtocol.Describe(list)}）" : "") + "\n"
               + ReviewProtocol.RenderStatus(session) + tail;
    }

    private string? SafeSessionId()
    {
        try { return _sessionIdProvider(); } catch { return null; }
    }

    private IReadOnlyCollection<string>? SafeParentVisible()
    {
        try { return _parentVisible(); } catch { return null; }
    }
}
