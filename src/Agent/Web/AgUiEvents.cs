using System.Text.Encodings.Web;
using System.Text.Json;
using AGUI.Abstractions;
using Core.Models;

namespace Agent.Web;

/// <summary>AG-UI 1.0 事件类型名（SSE 的 <c>event:</c> 与 <c>data.type</c> 用同一个值）。</summary>
public static class AgUiEventType
{
    public const string RunStarted = "RUN_STARTED";
    public const string RunFinished = "RUN_FINISHED";
    public const string RunError = "RUN_ERROR";

    public const string TextMessageStart = "TEXT_MESSAGE_START";
    public const string TextMessageContent = "TEXT_MESSAGE_CONTENT";
    public const string TextMessageEnd = "TEXT_MESSAGE_END";

    public const string ToolCallStart = "TOOL_CALL_START";
    public const string ToolCallArgs = "TOOL_CALL_ARGS";
    public const string ToolCallEnd = "TOOL_CALL_END";
    public const string ToolCallResult = "TOOL_CALL_RESULT";

    /// <summary>推理（思维链）事件族：START/MESSAGE_START/CONTENT/MESSAGE_END/END（2026-12-01）。</summary>
    public const string ReasoningStart = "REASONING_START";
    public const string ReasoningMessageStart = "REASONING_MESSAGE_START";
    public const string ReasoningMessageContent = "REASONING_MESSAGE_CONTENT";
    public const string ReasoningMessageEnd = "REASONING_MESSAGE_END";
    public const string ReasoningEnd = "REASONING_END";

    /// <summary>共享状态（2026-12-01）：整份快照 / RFC 6902 增量。</summary>
    public const string StateSnapshot = "STATE_SNAPSHOT";
    public const string StateDelta = "STATE_DELTA";

    /// <summary>子 Agent 事件族（2026-12-01）：开始 / 结束 / 失败。</summary>
    public const string SubAgentStarted = "SUBAGENT_STARTED";
    public const string SubAgentFinished = "SUBAGENT_FINISHED";
    public const string SubAgentError = "SUBAGENT_ERROR";

    /// <summary>步骤事件（2026-12-01）：多步流程里的一步开始/结束。</summary>
    public const string StepStarted = "STEP_STARTED";
    public const string StepFinished = "STEP_FINISHED";

    /// <summary>扩展事件（AG-UI 官方留的口子）：审批请求/结算走这里，不发明新事件名。</summary>
    public const string Custom = "CUSTOM";
}

/// <summary>
/// MAF 运行 → AG-UI 标准事件的映射。
///
/// <para><b>定位</b>：AG-UI 是对外标准接口，<c>/v1/chat</c> 的自定义 SSE 继续服务
/// TestStudio 自己的 React UI。两条通道**共用同一个运行**（审批 Broker / 单流保护 /
/// 会话隔离 / RunRegistry 全复用），只是事件形态不同。</para>
///
/// <para><b>★ 2026-12-01 迁官方 SDK</b>：这里不再自己拼匿名对象，改用官方的
/// <c>AGUI.Abstractions</c>（<see cref="BaseEvent"/> 家族）。收益不是"少写几行"，是
/// <b>把两类反复踩的坑消灭掉</b>：</para>
/// <list type="bullet">
/// <item>optional 字段：官方客户端（zod）把 <c>toolCallId?: string</c> 校验成 string，
/// 收到 <c>"toolCallId": null</c> 直接抛 ZodError 把整条流读崩。手拼时只能靠
/// <c>Dictionary</c> + 手写"非空才放键"绕开（真机踩过两次）。SDK 的
/// <c>AGUIJsonUtilities.OmitPropertiesWithoutAValue</c> 在元数据层统一处理。</item>
/// <item>字段名拼错/漏字段：类型化之后编译期就能发现（原来靠 verify-ag-ui 手工核对字符串）。</item>
/// </list>
/// <para><b>代价（必须知道）</b>：类型化不支持"规范外的自定义键"。原来
/// <c>TOOL_CALL_RESULT</c> 上带的 <c>extra:{isError}</c> 没有对应属性 —— 规范里也没有，
/// 所以照着规范放弃（错误信息本身就在结果正文里）。要加私有数据只能用
/// <c>CUSTOM</c>，这也是规范留给扩展的唯一口子。</para>
///
/// <para><b>发送口径</b>：<c>STATE_SNAPSHOT</c> 在每轮开始发一份"当前选择"
/// （工作区/产品/版本/文档/方案），运行中用户改了选择再发 <c>STATE_DELTA</c>（RFC 6902）。
/// 仍不发 <c>MESSAGES_SNAPSHOT</c>——历史走 <c>GET /v1/sessions/{key}/events</c>。
/// <c>TOOL_CALL_ARGS</c> 的 <c>delta</c> 是**已脱敏且已截断**的参数摘要，不是原文。</para>
/// </summary>
public static class AgUi
{
    /// <summary>
    /// 事件序列化选项：<b>必须用这一份</b>。
    /// <para>不加 <c>AGUIJsonUtilities.DefaultTypeInfoResolver</c> 就会把
    /// <c>subagentRunId:null</c> 一起写出去（实测），正好踩回上面说的 zod 坑；
    /// <c>UnsafeRelaxedJsonEscaping</c> 是为了不把中文转成转义序列
    /// （仍是合法 JSON，但日志/抓包里没法读，也白白涨流量）。</para>
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        TypeInfoResolver = AGUIJsonUtilities.DefaultTypeInfoResolver,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 把事件序列化成 SSE 的 <c>data:</c> 载荷。
    /// <para>非 <see cref="BaseEvent"/>（自定义通道的匿名对象）走默认序列化，
    /// 保持 <c>/v1/chat</c> 通道一个字节都没变。</para>
    /// </summary>
    public static string Serialize(object data)
        => data is BaseEvent evt
            ? JsonSerializer.Serialize(evt, evt.GetType(), JsonOptions)
            : JsonSerializer.Serialize(data);

    public static RunStartedEvent RunStarted(string threadId, string runId) => new()
    {
        ThreadId = threadId,
        RunId = runId,
    };

    public static RunFinishedEvent RunFinished(string threadId, string runId) => new()
    {
        ThreadId = threadId,
        RunId = runId,
    };

    /// <summary>
    /// 带结局的 <c>RUN_FINISHED</c>（规范 1.0：<c>outcome</c> 可为 success / interrupt / cancelled）。
    /// <para>★ 挂起时必须带 <c>{type:"interrupt"}</c>：否则客户端会把它当成"正常跑完了"，
    /// 既不知道要 resume，也不会保留 thread 上的待回答项。</para>
    /// </summary>
    public static RunFinishedEvent RunFinished(string threadId, string runId, RunFinishedOutcome outcome) => new()
    {
        ThreadId = threadId,
        RunId = runId,
        Outcome = outcome,
    };

    /// <summary>
    /// 整份共享状态（规范：<c>{type:"STATE_SNAPSHOT", snapshot}</c>）。
    /// <para>★ 不要往这里塞 threadId/runId —— STATE 事件只继承 <c>BaseEvent</c> + <c>Attributable</c>，
    /// 后者只有可选的 <c>subagentRunId</c>，且 schema 是 <c>unevaluatedProperties:false</c>。
    /// 类型化之后这条约束由**类型本身**保证，不用再靠注释提醒。</para>
    /// </summary>
    public static StateSnapshotEvent StateSnapshot(object snapshot) => new()
    {
        Snapshot = JsonSerializer.SerializeToElement(snapshot),
    };

    /// <summary>增量状态（RFC 6902 操作数组：<c>[{op:"replace", path:"/product", value:"X"}]</c>）。</summary>
    public static StateDeltaEvent StateDelta(IReadOnlyList<object> ops) => new()
    {
        Delta = JsonSerializer.SerializeToElement(ops),
    };

    /// <summary>
    /// 生成式 UI 卡片（<c>CUSTOM{name:"ui.card"}</c>）。
    /// <para>规范把"扩展 UI"留给 <c>CUSTOM</c>，我们只发**声明式**数据（kind + JSON），
    /// 不发代码 —— 前端按 kind 选渲染器，不认识的 kind 直接忽略，不会白屏。</para>
    /// </summary>
    public static CustomEvent UiCardEvent(UiCard card) => new()
    {
        Name = "ui.card",
        Value = JsonSerializer.SerializeToElement(new
        {
            kind = card.Kind,
            title = card.Title,
            data = card.Json,
        }),
    };

    /// <summary>运行暂停、等待外部回答（对应 <c>RunFinishedInterruptOutcome</c>）。</summary>
    public static RunFinishedInterruptOutcome InterruptOutcome(params AGUIInterrupt[] interrupts) => new()
    {
        Interrupts = interrupts.ToList(),
    };

    /// <summary>运行正常结束（规范 <c>RunFinishedSuccessOutcome</c>，可带 <c>pendingToolCallIds</c>）。</summary>
    public static RunFinishedSuccessOutcome SuccessOutcome(params string[] pendingToolCallIds) => new()
    {
        PendingToolCallIds = pendingToolCallIds.ToList(),
    };

    /// <summary>运行被取消。</summary>
    public static RunFinishedCancelledOutcome CancelledOutcome() => new();

    /// <summary>一次中断：<c>id/reason</c> 必填，<c>responseSchema</c> 告诉客户端回什么。</summary>
    public static AGUIInterrupt InterruptItem(
        string id, string reason, string message, string? toolCallId, DateTimeOffset? expiresAt)
    {
        // ★★★ 真机抓到的 bug：官方 @ag-ui/client 用 zod 校验事件，
        //   `outcome.interrupts[0].toolCallId` 期望 **string**，收到 null 直接抛 ZodError
        //   —— 客户端整条流读不下去（不是渲染错，是崩）。
        //   规范里 toolCallId / expiresAt 都是 **optional**，正确做法是**省略键**而不是写 null。
        //   （2026-12-01 迁 SDK 后这条由 OmitPropertiesWithoutAValue 兜住，这里不再手工判空。）
        return new AGUIInterrupt
        {
            Id = id,
            Reason = reason,
            Message = message,
            ToolCallId = toolCallId,
            ExpiresAt = expiresAt?.ToString("O"),
            // 我们要的答案就一个布尔：批准还是拒绝。声明出来客户端才知道 payload 放什么。
            ResponseSchema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new { approved = new { type = "boolean" } },
                required = new[] { "approved" },
            }),
        };
    }

    public static RunErrorEvent RunError(string message, string? code = null) => new()
    {
        Message = message,
        Code = code,
    };

    public static TextMessageStartEvent TextStart(string messageId, string role = "assistant") => new()
    {
        MessageId = messageId,
        Role = role,
    };

    public static TextMessageContentEvent TextContent(string messageId, string delta) => new()
    {
        MessageId = messageId,
        Delta = delta,
    };

    public static TextMessageEndEvent TextEnd(string messageId) => new()
    {
        MessageId = messageId,
    };

    /// <summary>
    /// 取事件的 <c>type</c> 值（SSE 的 <c>event:</c> 行用它）。
    ///
    /// <para><b>不能直接反射 <c>GetProperty("type")</c></b>：<see cref="BaseEvent.Type"/> 是
    /// <c>init</c> 只读属性且在**基类**上，取属性时容易漏掉继承层次（早先踩过 NRE：
    /// 返回 null 后 <c>!</c> 抑制）。非 <see cref="BaseEvent"/> 的匿名对象继续走反射兜底。</para>
    /// </summary>
    public static string EventType(object evt)
        => evt is BaseEvent b ? b.Type : (Field(evt, "type") ?? "");

    /// <summary>
    /// 读事件里的一个字段。
    /// <para>类型化事件是 PascalCase 属性 + <c>[JsonPropertyName]</c>，所以按
    /// "精确 → 忽略大小写 → JsonPropertyName" 三级匹配；匿名对象按原样。</para>
    /// </summary>
    public static string? Field(object evt, string name)
    {
        if (evt is null) return null;
        if (evt is IDictionary<string, object?> dict)
            return dict.TryGetValue(name, out var value) ? value?.ToString() : null;

        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;

        var props = evt.GetType().GetProperties(flags);
        var prop = props.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal))
                   ?? props.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                   ?? props.FirstOrDefault(p => string.Equals(
                       p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), false)
                           .OfType<System.Text.Json.Serialization.JsonPropertyNameAttribute>()
                           .FirstOrDefault()?.Name,
                       name, StringComparison.OrdinalIgnoreCase));

        return prop?.GetValue(evt)?.ToString();
    }

    // ── 子 Agent（规范：SUBAGENT_STARTED / FINISHED / ERROR）────────────────
    //
    // subagentRunId 是"一次调用"的句柄（不是子 Agent 的名字），我们用 SubAgent 的 TaskId。
    // 规范的 SUBAGENT_ERROR **没有 code 字段**，所以状态（Failed/TimedOut/Cancelled）只能
    // 拼进 message —— 原来手拼时塞了规范外的 code 键，严格客户端会整条丢。

    public static SubagentStartedEvent SubAgentStarted(string subagentRunId, string name) => new()
    {
        SubagentRunId = subagentRunId,
        Name = name,
    };

    /// <summary>
    /// 子 Agent 结束。规范里 <c>outcome</c> 缺省＝成功，所以成功时**不写这个键**；
    /// <c>result</c> 是它的返回值（我们放结论文本）。
    /// </summary>
    public static SubagentFinishedEvent SubAgentFinished(string subagentRunId, string? result = null) => new()
    {
        SubagentRunId = subagentRunId,
        Result = string.IsNullOrEmpty(result) ? null : JsonSerializer.SerializeToElement(result),
    };

    public static SubagentErrorEvent SubAgentError(string subagentRunId, string message, string? state = null) => new()
    {
        SubagentRunId = subagentRunId,
        Message = string.IsNullOrWhiteSpace(state) ? message : $"{message}（{state}）",
    };

    // ── 步骤（规范：STEP_STARTED / STEP_FINISHED）──────────────────────────
    //
    // 我们的"步骤"就是**一次工具执行**：Agent 走到工具节点＝走进流程的一步，
    // 名字用工具名。之所以不另造"阶段"概念，是因为工具轨迹本来就是这个语义，
    // 多一层映射只会让 stepName 变成猜出来的东西。

    public static StepStartedEvent StepStarted(string stepName) => new() { StepName = stepName };

    public static StepFinishedEvent StepFinished(string stepName) => new() { StepName = stepName };

    /// <summary>工具调用开始（<c>toolCallId</c> 与 Result 配对）。</summary>
    public static ToolCallStartEvent ToolStart(string toolCallId, string toolName, string? parentMessageId = null) => new()
    {
        ToolCallId = toolCallId,
        ToolCallName = toolName,
        ParentMessageId = parentMessageId,
    };

    /// <summary>工具参数增量。<b>值是脱敏+截断的摘要</b>（见类注释）。</summary>
    public static ToolCallArgsEvent ToolArgs(string toolCallId, string delta) => new()
    {
        ToolCallId = toolCallId,
        Delta = delta,
    };

    public static ToolCallEndEvent ToolEnd(string toolCallId) => new()
    {
        ToolCallId = toolCallId,
    };

    /// <summary>
    /// 工具结果。规范没有 <c>isError</c>，也不支持 <c>extra</c>：错误信息本身就是 content
    /// （工具把异常写进结果文本），不再额外标记。
    /// </summary>
    public static ToolCallResultEvent ToolResult(string messageId, string toolCallId, string content) => new()
    {
        MessageId = messageId,
        ToolCallId = toolCallId,
        Content = content ?? "",
        Role = "tool",
    };

    /// <summary>审批请求（<c>CUSTOM</c>）。</summary>
    public static CustomEvent ApprovalRequired(WebApprovalRequest request) => new()
    {
        Name = "approval_required",
        Value = JsonSerializer.SerializeToElement(new
        {
            id = request.Id,
            toolName = request.ToolName,
            headline = request.Headline,
            content = request.Content,
            isCommand = request.IsCommand,
            language = request.Language,
            warning = request.Warning,
            timeoutSeconds = request.TimeoutSeconds,
        }),
    };

    /// <summary>审批结算（<c>CUSTOM</c>）：多页面同时打开时，其它页面靠它知道"已经有人处理了"。</summary>
    public static CustomEvent ApprovalResolved(string id, bool approved) => new()
    {
        Name = "approval_resolved",
        Value = JsonSerializer.SerializeToElement(new { id, approved }),
    };

    /// <summary>
    /// 运行中的**降级/提示**（<c>CUSTOM{name:"notice"}</c>）。
    ///
    /// <para>2026-12-01：带附件的轮次失败了，服务端会"去掉附件再试一次"。这件事必须让调用方
    /// 看见 —— 否则它以为图片被模型看过了，实际只有文字到了。规范里没有"系统提示"事件，
    /// <c>CUSTOM</c> 是唯一合规的出口（标准客户端忽略未知 name，不会崩）。</para>
    /// </summary>
    public static CustomEvent Notice(string text) => new()
    {
        Name = "notice",
        Value = JsonSerializer.SerializeToElement(new { text }),
    };

    /// <summary>
    /// 兜底配对键的单调序号。
    /// <para>★ 2026-11-30 审计修复：原来用 <c>Math.Abs(ToolName.GetHashCode())</c> 当兜底 callId，
    /// 两个问题 —— ① 同名工具在一次运行里被调用两次会得到**完全相同**的 id，前端按
    /// <c>toolCallId</c> 归并 ⇒ 两次调用被合并成一条（参数/结果互相覆盖）；
    /// ② <c>Math.Abs(int.MinValue)</c> 直接抛 <see cref="OverflowException"/>。
    /// 换成进程内递增序号：同一 run 内必然唯一，且不依赖字符串哈希的实现细节。</para>
    /// </summary>
    private static int _fallbackCallSeq;

    /// <summary>推理 span 打开（一个 run 一个 span，<c>messageId</c> 是 span id）。</summary>
    public static ReasoningStartEvent ReasoningStart(string spanId) => new()
    {
        MessageId = spanId,
    };

    public static ReasoningMessageStartEvent ReasoningMessageStart(string messageId) => new()
    {
        MessageId = messageId,
        Role = "reasoning",
    };

    public static ReasoningMessageContentEvent ReasoningContent(string messageId, string delta) => new()
    {
        MessageId = messageId,
        Delta = delta,
    };

    public static ReasoningMessageEndEvent ReasoningMessageEnd(string messageId) => new()
    {
        MessageId = messageId,
    };

    public static ReasoningEndEvent ReasoningEnd(string spanId) => new()
    {
        MessageId = spanId,
    };

    /// <summary>
    /// 把一条工具轨迹映射成 AG-UI 事件（Call 阶段拆成 START + ARGS 两帧，Result 阶段拆成 END + RESULT）。
    /// 返回空表示这条轨迹不该出现在 AG-UI 通道上。
    /// </summary>
    public static IReadOnlyList<BaseEvent> FromToolTrace(AgentToolCallTrace trace)
    {
        if (trace is null || string.IsNullOrWhiteSpace(trace.ToolName)) return [];

        // callId 可能为空（少数工具没回填）：用工具名 + 进程内递增序号兜一个配对键，
        // 不让 START/RESULT 因为缺 id 而配不上，也不让同名工具两次调用被合并。
        var callId = string.IsNullOrWhiteSpace(trace.CallId)
            ? $"{trace.ToolName}-{Interlocked.Increment(ref _fallbackCallSeq):x}"
            : trace.CallId!;

        if (trace.Phase == AgentToolCallPhase.Call)
        {
            var frames = new List<BaseEvent> { ToolStart(callId, trace.ToolName) };

            // 参数摘要非空才发 Args：空帧在 AG-UI 里是合法的，但对调用方没有信息量
            if (!string.IsNullOrWhiteSpace(trace.ArgsSummary))
                frames.Add(ToolArgs(callId, trace.ArgsSummary!));

            return frames;
        }

        // Result 阶段：END 之后紧跟 RESULT（先关流再给结果，顺序反了调用方会当"无结果"）
        return
        [
            ToolEnd(callId),
            ToolResult("tool-" + callId, callId, trace.ResultSummary ?? ""),
        ];
    }
}
