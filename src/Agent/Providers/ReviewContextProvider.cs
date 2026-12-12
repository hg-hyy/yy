using Core.Models;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 零上下文评审的每轮推进指令（2026-12-11）。
///
/// <para>与 <see cref="GrillModeContextProvider"/> 同构：只在评审进行中注入，结束即消失
/// （<c>AIContext.Instructions</c> 只作用于本次请求，不进对话历史）。</para>
///
/// <para><b>为什么必须每轮注入</b>：评审最容易断在"派完之后忘了收结果"——
/// 模型派了 <c>RunSubAgent</c>，拿到一段评审文字就直接当成结论写进回复，
/// 既不调 <c>ReviewRound(record)</c>（于是没有台账、没有收敛判据），
/// 也不管这轮到底算不算通过。指令里把"下一步是哪个动作"摆在最前面，
/// 比让模型自己回忆协议便宜得多。</para>
///
/// <para><b>成本控制</b>：任务全文（brief）只在**还没派过任何一轮**时注入；
/// 之后每轮只带状态 + 下一步动作。brief 有几百字，每轮都发等于给每次请求加税。</para>
/// </summary>
public class ReviewContextProvider : AIContextProvider
{
    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var session = ReviewProtocol.Current;
        if (session is null || session.Settled) return ValueTask.FromResult(new AIContext());

        var next = ReviewProtocol.Next(session);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[零上下文评审进行中]");
        sb.Append(ReviewProtocol.RenderStatus(session));
        sb.AppendLine();
        sb.AppendLine("规则：评审必须派给独立上下文的子代理（自己评自己不算）；"
                      + "每轮结果都要用 ReviewRound(record) 登记；改完先 ReviewRound(applied) 再派下一轮。");

        switch (next)
        {
            case ReviewProtocol.NextAction.RunReviewer when session.Rounds.Count == 0:
                sb.AppendLine("现在：用 RunSubAgent 把下面这段任务全文派给评审者。");
                sb.AppendLine();
                sb.Append(ReviewProtocol.BuildBrief(session));
                break;

            case ReviewProtocol.NextAction.RunReviewer:
                sb.AppendLine("现在：再派一轮（任务全文同上，可只贴改动部分）。"
                              + "评审没跑成也要用 verdict=not-run 记一轮，别让它悄悄消失。");
                break;

            case ReviewProtocol.NextAction.FixThenReview:
                sb.AppendLine("现在：先按 finding 改，改完调 ReviewRound(applied)，再派下一轮复评。");
                break;

            case ReviewProtocol.NextAction.EscalateToUser:
                sb.AppendLine("现在：把未解决的 finding 原样列给用户，让他决定继续还是接受现状。"
                              + "不要自己宣布通过。");
                break;
        }

        return ValueTask.FromResult(new AIContext { Instructions = sb.ToString() });
    }
}
