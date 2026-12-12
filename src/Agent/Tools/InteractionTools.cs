using Core.Models;
using Microsoft.Extensions.AI;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace Agent.Tools;

/// <summary>
/// Agent 向用户提问的工具（user-questions 通道，借鉴 DeepSeek Harness）。
///
/// <para>解决的失败模式：**缺关键信息时瞎猜**——模型往往编一个「大概率是」的答案
/// 直接跑完，错的；正确动作是问一句。与审批（布尔门控）互补：审批问「能不能做」，
/// 这里问「该做什么」。</para>
///
/// <para>护栏：
/// ① 单实例上限 <see cref="MaxAsksPerRun"/> 次（防模型把提问当逃生舱循环问）；
/// ② 用户取消翻译成「未回答，基于现有信息继续」——**不许**让模型觉得提问失败要重试，
///    这是防死循环的关键；③ 免审批（提问本身无副作用，否则弹两次窗没法用）。</para>
/// </summary>
public sealed class InteractionTools
{
    /// <summary>单次 Agent 生命周期内的提问上限。</summary>
    public const int MaxAsksPerRun = 8;

    private readonly string _owner;
    private readonly Func<AgentAskUserPrompt, int, CancellationToken, Task<AskUserReply?>> _prompt;
    private int _askCount;

    /// <param name="owner">署名（主 Agent = "Agent"；子 Agent 传自己的名字）。</param>
    /// <param name="prompt">
    /// 提问出口。产品注入 WPF 弹窗（<c>MessageBoxEx.ShowAskUserAsync</c>）；
    /// 未注入一律按"未回答"处理（fail-closed），不会挂住工具线程。
    /// </param>
    public InteractionTools(
        string owner = "Agent",
        Func<AgentAskUserPrompt, int, CancellationToken, Task<AskUserReply?>>? prompt = null)
    {
        _owner = string.IsNullOrWhiteSpace(owner) ? "Agent" : owner!;
        _prompt = prompt ?? DefaultPrompt;
    }

    private static Task<AskUserReply?> DefaultPrompt(AgentAskUserPrompt prompt, int timeoutSec, CancellationToken ct)
    {
        Core.Services.Log.Error($"[提问] 未注入提问通道，按未回答处理：{prompt.Question}");
        return Task.FromResult<AskUserReply?>(null);
    }

    /// <summary>导出为可注册到 Agent 的函数集合。</summary>
    public IEnumerable<AIFunction> AsFunctions()
    {
        yield return AIFunctionFactory.Create(AskUser);
    }

    [Description(
        "向用户提问并等待回答。需要用户拍板（方案选择/缺关键信息/操作不可逆需确认）时调用，" +
        "不要瞎猜。问题要说清背景与为什么需要这个信息。choices 可选，用 | 分隔选项（如 \"方案 A|方案 B\"），" +
        "提供后用户点一下即作答。同一问题最多问一次；用户不回答就基于现有信息继续。")]
    public async Task<string> AskUser(
        [Description("要问用户的问题（说清背景与为什么需要）")] string question,
        [Description("可选：用 | 分隔的选项，例如 方案 A|方案 B|都不行；不需要选项就留空")] string? choices = null)
    {
        if (_askCount >= MaxAsksPerRun)
        {
            return "（提问次数已达上限（" + MaxAsksPerRun + " 次）。请基于现有信息继续，" +
                   "确实需要用户输入时请在回复正文中直接提出，等用户下一条消息。）";
        }

        var q = (question ?? "").Trim();
        if (q.Length == 0) return "✗ 问题为空。要问就说明背景与需要什么；不需要问就不要调用。";
        _askCount++;

        var prompt = new AgentAskUserPrompt
        {
            Question = q,
            Choices = ParseChoices(choices),
            Owner = _owner,
        };

        // ★★★ 2026-11-18（无人值守 L2 第 2 项）：**问，但必须有上限**。
        //   旧实现是同步 MessageBoxEx.ShowAskUser（内部 Dispatcher.Invoke）⇒ 人不在场时
        //   工具线程被钉在弹窗上，整轮永久停住；而"需求澄清"恰好是链路最前面最容易停的一步。
        var (reply, source) = await AskUserPolicy.WaitAsync(
            timeoutSec => _prompt(prompt, timeoutSec, CancellationToken.None));

        return DescribeAnswer(reply?.Answer, source, AskUserPolicy.TimeoutSeconds);
    }

    /// <summary>
    /// 把用户的回答（或取消）翻译成给模型的结果。
    ///
    /// ★ 取消的文案是**防死循环**的核心：绝不能写「失败/未获取」——
    ///   那会让模型以为提问失败、原样重试同一个问题。
    ///   「用户没答 + 基于现有信息继续」给出的是出路而不是错误。
    /// </summary>
    public static string DescribeAnswer(string? answer)
        => DescribeAnswer(answer, AskUserReplySource.Human, 0);

    /// <summary>
    /// 把「回答 / 没回答 / 没人可答」翻译成给模型的结果。
    ///
    /// <para><b>措辞是判据</b>：四种"没有答案"如果都写同一句，模型分不清"用户拒绝"与"没人应答"——
    /// 前者该换个问法或停下，后者该自己拿主意。而任何一句里出现"失败/错误/重试"，
    /// 模型都会原样再问一遍，形成死循环。</para>
    /// </summary>
    public static string DescribeAnswer(string? answer, AskUserReplySource source, int timeoutSec)
    {
        var text = (answer ?? "").Trim();

        if (source == AskUserReplySource.Human)
        {
            return text.Length == 0
                ? "（用户没有回答这次提问。请基于现有信息继续，不要重复问同一个问题；" +
                  "确实绕不开时，在回复正文里向用户说明你做出的假设。）"
                : "用户的回答：" + text;
        }

        if (source == AskUserReplySource.Auto)
        {
            return "（无人值守：本次运行不提问。请基于现有信息继续，并在回复里说明你做了哪些假设；" +
                   "确实需要用户确认时，在最终回复中说明卡点，不要重复调用提问。）";
        }

        if (source == AskUserReplySource.NoChannel)
        {
            return "（没有可用的提问通道（无人界面或弹窗未就绪）。请基于现有信息继续，" +
                   "并在回复里说明你的假设与不确定之处。）";
        }

        // Timeout
        var wait = timeoutSec > 0 ? $"{timeoutSec}s" : "设定时长";
        return $"（无人值守：提问超时（{wait}）未获回答。请基于现有信息继续，" +
               "并在回复里说明你做了哪些假设；不要重复问同一个问题，也不要据此停下整轮。）";
    }

    /// <summary>
    /// 解析 choices：按 | 分隔，去空白、去空项、去重、最多 6 项。
    /// 返回空列表 = 不提供选项（自由文本）。
    /// </summary>
    public static IReadOnlyList<string> ParseChoices(string? choices)
    {
        if (string.IsNullOrWhiteSpace(choices)) return Array.Empty<string>();

        return choices.Split('|')
            .Select(c => c.Trim())
            .Where(c => c.Length > 0)
            .Distinct()
            .Take(6)
            .ToList();
    }
}
