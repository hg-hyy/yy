using Core.Services;
using System.Text;
using System.Text.Json;
using Core.Interfaces;
using MEAI = Microsoft.Extensions.AI;

namespace Agent.Eval;

/// <summary>
/// 指标判定器（LLM as judge）的默认实现（2026-11-30）。
///
/// <para><b>只给摘要，不给原文</b>：<see cref="AgentMetricSuite.BuildPayload"/> 已经把提问、
/// 工具名/参数、最终回答逐字段截断到 6k 字符。把整段网页或完整工具输出塞进来，代价是钱，
/// 后果是判定器抓不住重点（长上下文里"哪句是结论"反而更难判）。</para>
///
/// <para><b>失败必须说失败</b>：超时、空输出、非 JSON、分数越界、二元指标给了 0.7 ——
/// 一律 <see cref="MetricJudgeVerdict.Fail"/>，由上层记成「需判定器」而**不是 0 分**。
/// 判定器把"我没判出来"说成"它做得差"，是最难发现的一类假数据。</para>
/// </summary>
public sealed class LlmMetricJudge : IAgentMetricJudge
{
    private readonly MEAI.IChatClient _client;
    private readonly ILogService? _log;
    private readonly string? _ownerTag;

    /// <summary>单次判定上限：判定器卡住不该把整轮评测拖死。</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>判定输出的上限（只有一句 JSON，不需要长输出）。</summary>
    public int MaxOutputTokens { get; set; } = 200;

    /// <summary>判定器模型名（进评测指纹；调用方不传时记 <c>unknown</c>）。</summary>
    public string ModelName { get; }

    public LlmMetricJudge(MEAI.IChatClient client, ILogService? log = null, string? ownerTag = null,
        string? modelName = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _log = log;
        _ownerTag = ownerTag;
        ModelName = string.IsNullOrWhiteSpace(modelName) ? "unknown" : modelName!;
    }

    private const string SystemPrompt =
        """
        你是 Agent 评测判定器。根据给定的任务、工具调用与最终回答，按 rubric 打分。
        只输出一行 JSON：{"score": <0..1 的数字>, "reason": "<不超过 40 字>"}。
        不要输出 Markdown、不要解释、不要前后缀。二元指标只允许 0 或 1。
        信息不足时也要给分，但在 reason 里说明"依据不足"。
        """;

    public async Task<MetricJudgeVerdict> JudgeAsync(MetricJudgeRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Timeout);

            var messages = new List<MEAI.ChatMessage>
            {
                new(MEAI.ChatRole.System, SystemPrompt),
                new(MEAI.ChatRole.User, request.Rubric + "\n\n数据：\n" + request.PayloadJson),
            };

            var options = new MEAI.ChatOptions { MaxOutputTokens = MaxOutputTokens, Temperature = 0f };

            var response = await _client.GetResponseAsync(messages, options, cancellationToken: cts.Token)
                .ConfigureAwait(false);

            var text = response?.Text ?? "";
            var verdict = Parse(request.Kind, text);

            _log?.AddLog("Eval",
                $"[judge] {request.Kind}: score={(verdict.Ok ? verdict.Score.ToString("F2") : "失败")} " +
                $"{Truncate(verdict.Reason, 60)}", verdict.Ok ? "step" : "warn");

            return verdict;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return MetricJudgeVerdict.Fail($"判定超时（上限 {Timeout.TotalSeconds:F0}s）");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MetricJudgeVerdict.Fail("判定异常：" + ex.Message);
        }
    }

    /// <summary>
    /// 严格解析：取**第一个** JSON 对象（模型常在前后加一句话），score 必须是 0..1 的数字；
    /// 二元指标（Goal Accuracy / Task Completion 的达成判定）只接受 0 或 1。
    /// </summary>
    public static MetricJudgeVerdict Parse(AgentMetricKind kind, string? text)
    {
        var json = ExtractJsonObject(text);
        if (json is null) return MetricJudgeVerdict.Fail("输出里没有 JSON 对象");

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return MetricJudgeVerdict.Fail("JSON 不是对象");
            if (!root.TryGetProperty("score", out var scoreElement))
                return MetricJudgeVerdict.Fail("缺少 score 字段");

            if (scoreElement.ValueKind != JsonValueKind.Number || !scoreElement.TryGetDouble(out var score))
                return MetricJudgeVerdict.Fail("score 不是数字");

            var binary = kind is AgentMetricKind.AgentGoalAccuracy;
            if (binary && score is not (0 or 1))
                return MetricJudgeVerdict.Fail($"二元指标给了 {score}（只接受 0 或 1）");

            if (score < 0 || score > 1) return MetricJudgeVerdict.Fail($"score 越界：{score}");

            var reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString()
                : null;

            return MetricJudgeVerdict.Pass(score, reason);
        }
        catch (JsonException ex)
        {
            return MetricJudgeVerdict.Fail("JSON 解析失败：" + ex.Message);
        }
    }

    private static string? ExtractJsonObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        int start = text.IndexOf('{');
        if (start < 0) return null;

        int depth = 0;
        for (int i = start; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}' && --depth == 0) return text[start..(i + 1)];
        }
        return null;
    }

    private static string Truncate(string? text, int max)
    {
        var value = (text ?? "").Replace('\n', ' ').Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }
}
