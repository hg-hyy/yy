using Core.Enums;

namespace Core.Models;

public class AiModel
{
    public string ProviderName { get; set; } = "OpenAI"; // 供应商名称（仅展示，不参与协议分发）

    /// <summary>
    /// ★★★ 2026-12-07：接口协议。**唯一**决定请求路径 / 鉴权头 / body 形态的字段。
    ///
    /// <para>旧配置里没有这一项 ⇒ 反序列化后是 <see cref="AiProtocol.OpenAI"/>（枚举 0），
    /// 行为与改前完全一致。序列化成字符串是为了让 config.json 可读可手改。</para>
    /// </summary>
    [Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public AiProtocol Protocol { get; set; } = AiProtocol.OpenAI;

    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "GLM-5";
    public string Endpoint { get; set; } = "https://api.edgefn.net/v1";

    /// <summary>
    /// 该模型是否**绕过系统代理**直连（默认 false）。
    ///
    /// <para><b>为什么需要按模型配</b>：同一个进程里，访问境外端点可能要经过系统代理，
    /// 而内网/中转端点（或代理把它劫走会返回 429/超时的那些）必须直连。
    /// 全局开关只能二选一，于是"给 A 配了代理，B 就废了"。</para>
    ///
    /// <para>★ 2026-12-08：实测本机系统代理（127.0.0.1:10808）会把某个中转端点的请求
    /// 劫成 429/取消；同一端点的另一个模型却正常。这类问题在配置里必须能逐条表达。</para>
    /// </summary>
    public bool BypassProxy { get; set; }

    public AiTaskType TaskType { get; set; } = AiTaskType.General;
    public bool IsActive { get; set; } = false;
    public string? Description { get; set; }

    // ── ★ 2026-11-14:预算可配(留空 = 默认值,见 AiModelLimits)────────────────

    /// <summary>
    /// 单次输出上限(token).null = 按模型名自动分档(GLM 32768 / 其他 8192).
    /// 调小的用途:验证"回复被截断 → 出现结局提示 → 点继续"这条链路.
    /// </summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>
    /// ★ 2026-11-17:该模型的上下文窗口(token).null = 按名字取默认(见
    /// <see cref="AiModelLimits.ContextWindowTokens"/>).
    ///
    /// <para>它只用于一件事:**输出预算联动**——输入快吃满窗口时把
    /// <c>max_tokens</c> 压下来,否则"输入 12 万 + 输出 3 万 &gt; 窗口 12.8 万"会被端点
    /// 直接 400(而报错原文完全指不到是本地的输出上限没跟着变).</para>
    /// </summary>
    public int? ContextWindowTokens { get; set; }

    /// <summary>
    /// 回放历史的条数上限(最多取最近 N 条).null = 60.
    /// 注意:这是**回放**上限,不是存储上限——向量库里是全量,调大只影响发给模型的历史.
    /// </summary>
    public int? HistoryMessageLimit { get; set; }

    /// <summary>
    /// 回放历史的字符预算(从最新往前累加,超了丢最旧的).null = 12000.
    /// 与条数上限是"与"关系:先按条数取,再按字符裁剪.
    ///
    /// <para>★ 2026-12-04（P1-6）：**判定已改用 token**（见 <see cref="HistoryTokenBudget"/>）。
    /// 这个字段保留为兼容配置：填了它、没填 token 预算时，按旧的保守比例（0.6 token/字符）换算。</para>
    /// </summary>
    public int? HistoryCharBudget { get; set; }

    /// <summary>
    /// ★★★ 2026-12-04（P1-6）：回放历史的 **token 预算**（从最新往前累加，超了丢最旧的）。
    ///
    /// <para><b>为什么要有它</b>：字符预算对"中文方案文档"和"日志/代码片段"差 2~3 倍 ——
    /// 同一个数字，一个还剩一半余量，一个早就爆了窗口。改成 token 后，
    /// 预算数字与实际占用是同一把尺子，压缩/轮换的阈值也才有可比性。</para>
    ///
    /// <para>null = 见 <see cref="AiModelLimits.HistoryTokenBudget"/>（有 char 配置按 0.6 换算，否则默认 8000）。
    /// 估算用 <see cref="TokenEstimator"/>（分段加权 + 按模型 EWMA 校准），不是真分词器。</para>
    /// </summary>
    public int? HistoryTokenBudget { get; set; }

    /// <summary>
    /// ★ 2026-12-02（C2）：**主动提前轮换**的触发比例（占历史字符预算的百分比）。
    ///
    /// <para>null = 75（<see cref="AiModelLimits.DefaultHistoryRotationTriggerPercent"/>）；
    /// 100 = 关闭（退回"撞上预算才裁"）。命中阈值时一次性把最旧的若干整轮转存成笔记，
    /// 留出 25% 余量 —— 这样 prompt 前缀在一段时间内逐字不变（前缀缓存可命中），
    /// 也不必每轮都裁一点、存一条碎片笔记。</para>
    ///
    /// <para>调参依据：<c>logs/ContextBudget/yyyyMMdd.log</c> 的 <c>ROTATE</c> 行
    /// （触发频率 / 省了多少字符 / 转存了几轮）。</para>
    /// </summary>
    public int? HistoryRotationTriggerPercent { get; set; }

    // ── ★ 2026-11-14:压缩管线四道闸(原硬编码在 AgentFactory,见 AiModelLimits)────
    //    顺序由轻到重:折叠旧工具组 → LLM 摘要 → 只留最近 N 轮 → 硬截断.

    /// <summary>工具结果折叠阈值(消息数).null = 7.</summary>
    public int? CompactionToolResultMessages { get; set; }

    /// <summary>LLM 摘要触发阈值(估算 token).null = 16384(0x4000).</summary>
    public int? CompactionSummarizeTokens { get; set; }

    /// <summary>滑动窗口保留轮数.null = 10.</summary>
    public int? CompactionSlidingTurns { get; set; }

    /// <summary>
    /// 紧急截断阈值(token).null = 32768(0x8000).
    /// 填得比"摘要阈值"还小会被自动抬到 摘要×2(否则摘要永远没机会跑).
    /// </summary>
    public int? CompactionTruncateTokens { get; set; }
}
