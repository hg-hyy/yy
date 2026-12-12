using System;
using Core.Helpers;
using Core.Services;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Core.Services;

/// <summary>JSONL 事件类型.一次 run = 一条 start + N 条 tool 事件 + 一条 end.</summary>
public static class AgentLogKind
{
    public const string TurnStart = "turn/start";
    public const string ToolCall = "tool/call";
    public const string ToolResult = "tool/result";
    public const string TurnEnd = "turn/end";

    /// <summary>
    /// ★★★ 2026-11-15(P1):消息正文条目.**写在独立的 <c>&lt;sid&gt;.messages.jsonl</c> 里**,
    /// 不进结局日志——结局日志每轮都要整体读一遍给 UI 用,塞进正文会让它越读越慢.
    /// </summary>
    public const string Message = "message";

    /// <summary>
    /// 消息文件的**第一条**:声明本会话在向量库里的键(<c>dbKey</c>)与格式版本.
    /// 有它之后日志自描述,不再依赖 <c>sessions_index.json</c> 才能与库对上号.
    /// </summary>
    public const string SessionLink = "session/link";

    /// <summary>
    /// ★★★ 2026-11-16:**当前分支末端**(游标)声明.只追加的一条小事件.
    ///
    /// <para>为什么需要它:消息条已经用 <c>msgId/parentId</c> 长成了一棵树,但"现在在哪个分支上"
    /// 没有任何持久化——回放只能靠"按行序读"猜.分叉(把游标切到旧消息上继续写)之后,
    /// 行序与因果序就分家了:按行序读会把两条分支的消息拼成一条不存在的对话.
    /// 有了游标:读 = 从游标沿 <c>parentId</c> 回溯,行序只用来做"谁更新"的比较.</para>
    ///
    /// <para>为什么不写进 <c>session/link</c>(header):那是文件的**第一行**,改它就得重写文件,
    /// 而这份日志的铁律是只追加.追加一条事件同样能表达"游标改了",且历史可审计.</para>
    /// </summary>
    public const string Leaf = "session/leaf";

    /// <summary>
    /// ★★★ 2026-11-16(P0):一次模型请求的**输入构成快照**.
    ///
    /// <para>为什么必须记:前缀缓存按"请求前缀逐字节相同"命中,而是否相同只取决于
    /// instructions / tools / 历史三份的**内容与顺序**.这三份全是"今天被谁改了"
    /// 才能解释的账——不落盘就永远只能靠月底账单反推.有了 instrHash 的变化频率,
    /// 才能判断"先治不稳定段"还是"先做分段归因".</para>
    ///
    /// <para>一次 run 可以有多次模型请求(工具循环每转一圈一次),所以带 <c>seq</c>.
    /// 只记形状不记正文:正文已在 <c>&lt;sid&gt;.messages.jsonl</c>,这里要的是**可比的指纹**.</para>
    /// </summary>
    public const string Request = "turn/request";

    /// <summary>
    /// ★★★ 2026-11-16(借鉴 pi"压缩是一条事件"):一次**真正发生过**的语义压缩的结果快照.
    ///
    /// <para>为什么必须落盘:压缩住在历史读取侧以后是纯函数,好处是"决策全丢"的病理从根上
    /// 消失,代价是**它不记得上一次压过什么**.`CompactionMemoCache` 补了进程内记忆,
    /// 但进程一重启就空——同一份历史会再跑一次摘要,而那是一次完整的 LLM 调用.
    /// 落成事件之后:重启回灌一次,摘要调用数归零,且崩溃重放拿到的是**同一份**结果.</para>
    ///
    /// <para>为什么不存"摘要文本 + 边界 id":管线是四层叠加(折叠 → 摘要 → 滑窗 → 硬截断),
    /// 净效果不是"把某一段替换成一段摘要"能重放的.存完整结果的序列化才逐字节确定.</para>
    /// </summary>
    public const string Compacted = "compact/end";

    /// <summary>
    /// ★★★ 2026-11-16(借鉴 MAF DevUI):一次审批的**请求**或**决定**.
    ///
    /// <para>DevUI 的原话值得抄:"服务端保存原请求,决定才能对上用户在界面上看到的那个调用,
    /// 而不是相信调用方自己报的函数细节".我们的 `AgentApprovalChannel` 是进程内对象,
    /// 没有伪造风险,但**请求与决定都要落日志**这条仍然成立——否则事后无法回答
    /// "用户当时批的到底是哪个调用,理由是什么,他犹豫了多久".</para>
    ///
    /// <para>刻意分成两条记录(request / 决定):合成一条时决定是后写的,
    /// 决定记录一旦写坏,请求也一起丢了.</para>
    /// </summary>
    public const string Approval = "approval";

    /// <summary>
    /// ★★★ 2026-12-09(P0):一次请求的**字节级快照索引**.
    ///
    /// <para>与 <see cref="Request"/> 的分工:<c>turn/request</c> 回答"变没变"(三段 16 位指纹),
    /// 本事件回答"变成什么了"——只记内容寻址的 64 位 hash 与字节数,正文在
    /// <c>logs/sessions/calltrace/&lt;sid&gt;/</c> 下的 blob 里.
    /// 之所以不把正文塞进事件:事件日志每轮要整体读一遍给 UI,几十 KB 的请求会把它撑爆.</para>
    ///
    /// <para>为什么独立成事件而不是只挂在 <c>turn/request</c> 上:快照在**发请求前**就已落盘,
    /// 而 <c>turn/request</c> 要等响应回来才写(要带 usage).请求抛异常时后者不会写,
    /// 那正是最需要证据的时刻——索引必须不依赖响应.</para>
    /// </summary>
    public const string TraceRequest = "trace/request";
}

/// <summary>
/// 一条消息快照:正文与调用 id 给人看(对账/审计),<see cref="Serialized"/> 给回放用.
///
/// <para>为什么不直接存 <c>ChatMessage</c>:Shared 层不该依赖 <c>Microsoft.Extensions.AI</c>,
/// 而 <c>Shared</c> 是被所有模块引用的最底层;一个 DTO 换来零依赖,值.
/// 所以 <see cref="Serialized"/> 是**调用方(Agent 层)序列化好的完整消息 JSON**——
/// Shared 只负责落盘与读回,不解释内容.</para>
/// </summary>
/// <param name="Serialized">
/// 完整消息的序列化原文(schema 3 起).**回放真源的关键**:只靠 role/text 无法还原
/// 工具调用结构(FunctionCallContent 的参数,FunctionResultContent 的原文都不在),
/// 而端点要求 tool_calls 与 tool 消息成对——丢了结构,回放的 transcript 是非法的.
/// 旧记录(schema 1/2)此字段为 null,读取侧据此判定"这份日志不能当回放源".
/// </param>
public readonly record struct MessageSnapshot(string Role, string? Text, IReadOnlyList<string> CallIds, string? Serialized = null);


/// <summary>
/// 一条 JSONL 事件记录.
///
/// ★ 2026-11-14 扩展:原先只记 turn/end(一条"结局快照"),现在四类事件齐全.
/// 旧文件里的行没有 kind 字段 ⇒ 反序列化时取默认值 <c>turn/end</c>,向后兼容.
/// </summary>
public sealed class AgentTurnRecord
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = AgentLogKind.TurnEnd;
    /// <summary>同一次 run 的事件用它串起来(不是会话 id,也不是消息 id).</summary>
    [JsonPropertyName("runId")] public string? RunId { get; set; }
    [JsonPropertyName("at")] public DateTimeOffset At { get; set; }
    /// <summary>turn/end 专用:从 turn/start 到结束的耗时(毫秒),由日志派生而非另外计时.</summary>
    [JsonPropertyName("durationMs")] public long? DurationMs { get; set; }
    [JsonPropertyName("stopReason")] public string? StopReason { get; set; }
    /// <summary>turn/end 专用:工具调用数;优先取事件计数(见 ReadRecent 的派生逻辑).</summary>
    [JsonPropertyName("toolCalls")] public int ToolCalls { get; set; }
    [JsonPropertyName("toolName")] public string? ToolName { get; set; }
    [JsonPropertyName("callId")] public string? CallId { get; set; }
    [JsonPropertyName("noticeCode")] public string? NoticeCode { get; set; }
    [JsonPropertyName("noticeText")] public string? NoticeText { get; set; }
    [JsonPropertyName("noticeLevel")] public string? NoticeLevel { get; set; }
    [JsonPropertyName("noticeAction")] public string? NoticeAction { get; set; }
    [JsonPropertyName("noticeActionLabel")] public string? NoticeActionLabel { get; set; }
    /// <summary>本轮回复的归一化前缀,用于把日志事件对回 UI 消息(不依赖序号).</summary>
    [JsonPropertyName("textHead")] public string? TextHead { get; set; }

    // ── turn/request 专用(2026-11-16 P0)───────────────────────────────────
    // ★ 全部可空:非 request 记录一个字段都不写(WhenWritingNull),
    //   turn/start,tool/call 等既有行的形态**一个字节都不变**——老日志的解析器不受影响.

    /// <summary>同一次 run 内第几次模型请求(从 1 起).工具循环每转一圈 +1.</summary>
    [JsonPropertyName("seq")] public int? Seq { get; set; }

    [JsonPropertyName("model")] public string? Model { get; set; }

    /// <summary>instructions 全文字数(不是字节).</summary>
    [JsonPropertyName("instrChars")] public int? InstrChars { get; set; }

    /// <summary>instructions 全文 SHA256 前 8 字节(16 hex).**相等即前缀一致**.</summary>
    [JsonPropertyName("instrHash")] public string? InstrHash { get; set; }

    /// <summary>本次挂载的工具名(按装配顺序,顺序变了哈希也会变).</summary>
    [JsonPropertyName("toolNames")] public List<string>? ToolNames { get; set; }

    /// <summary>工具名 + 描述 + schema 的合并指纹.变了说明工具集/描述被动过.</summary>
    [JsonPropertyName("toolSchemaHash")] public string? ToolSchemaHash { get; set; }

    [JsonPropertyName("msgCount")] public int? MsgCount { get; set; }
    [JsonPropertyName("msgChars")] public int? MsgChars { get; set; }

    /// <summary>历史段指纹(逐条 role + 正文增量哈希).变了说明历史被动过.</summary>
    [JsonPropertyName("msgHash")] public string? MsgHash { get; set; }

    [JsonPropertyName("streaming")] public bool? Streaming { get; set; }

    [JsonPropertyName("inputTokens")] public long? InputTokens { get; set; }
    [JsonPropertyName("outputTokens")] public long? OutputTokens { get; set; }

    /// <summary>端点自报的缓存命中 token(未上报时为 null,与"上报 0"区分).</summary>
    [JsonPropertyName("cachedTokens")] public long? CachedTokens { get; set; }

    /// <summary>端点是否上报了缓存字段.<c>false</c> 时 <see cref="CachedTokens"/> 无意义.</summary>
    [JsonPropertyName("cacheReported")] public bool? CacheReported { get; set; }

    /// <summary>
    /// 本次请求的估算费用(**微元**,1e-6 元;单价见 <c>ModelPricing</c>).
    /// ★ 存整数不存小数:几十次请求累加时 double 会末位漂移,对账就说不清是计价错还是浮点错.
    /// ★ 主口径**不含缓存折扣**(端点自报 cached 与账单对不上).
    /// </summary>
    [JsonPropertyName("costMicros")] public long? CostMicros { get; set; }

    // ── trace/request 专用（2026-12-09 字节级 calltrace）───────────────────
    // 同样全可空：非 trace 记录一个字段都不写，既有行形态不变。

    /// <summary>快照的内容寻址指纹（SHA256 全 64 位 hex）。<c>null</c> = 这次没留证据。</summary>
    [JsonPropertyName("traceHash")] public string? TraceHash { get; set; }

    /// <summary>快照字节数（落盘前的大小；用于判断"这次请求有多重"）。</summary>
    [JsonPropertyName("traceBytes")] public long? TraceBytes { get; set; }

    /// <summary>正文是否真的落盘（超上限只记 hash 不存 blob，<c>false</c>）。</summary>
    [JsonPropertyName("traceStored")] public bool? TraceStored { get; set; }

    /// <summary>调用来源（Chat / Compaction / Memory）。</summary>
    [JsonPropertyName("traceTag")] public string? TraceTag { get; set; }

    /// <summary>快照是否经过脱敏替换（true ⇒ hash 未必等于线缆字节，正文里是占位符）。</summary>
    [JsonPropertyName("traceRedacted")] public bool? TraceRedacted { get; set; }

    /// <summary>本次挂载的工具数（trace/request 用；turn/request 的清单在 <see cref="ToolNames"/>）。</summary>
    [JsonPropertyName("toolCount")] public int? ToolCount { get; set; }

    // ── compact/end 专用(2026-11-16 摘要落盘)─────────────────────────────
    // 同样全可空:非 compact 记录一个字段都不写.

    /// <summary>压缩**输入**的逐条指纹(保证回灌时走与进程内记忆完全相同的安全闸门).</summary>
    [JsonPropertyName("inputPrints")] public List<long>? InputPrints { get; set; }

    /// <summary>压缩结果的完整序列化(JSON 数组).这是回灌的真值,不是给人看的摘要.</summary>
    [JsonPropertyName("compacted")] public string? CompactedMessages { get; set; }

    [JsonPropertyName("msgBefore")] public int? MsgBefore { get; set; }
    [JsonPropertyName("msgAfter")] public int? MsgAfter { get; set; }

    // ── approval 专用(2026-11-16 审批落日志)───────────────────────────────

    /// <summary>授权级别:<c>regular</c> / <c>explicit</c> / <c>prohibited</c>(请求记录才有).</summary>
    [JsonPropertyName("access")] public string? Access { get; set; }

    /// <summary>决定:<c>allow</c> / <c>deny</c>(决定记录才有).</summary>
    [JsonPropertyName("decision")] public string? Decision { get; set; }

    /// <summary>参数摘要(16 hex).**只存摘要不存原文**:参数常含路径,命令,有时是凭据.</summary>
    [JsonPropertyName("argsHash")] public string? ArgsHash { get; set; }

    /// <summary>拒绝理由(回给模型的原文).事后复盘"模型为什么改道"只能靠它.</summary>
    [JsonPropertyName("reason")] public string? Reason { get; set; }

    // ── 审批持久化绑定（2026-11-29，借鉴 scribe 准入快照）────────────────────
    // 冻结"这次审批到底批的是谁、什么参数、到什么时候失效"，堵审批与执行之间的 TOCTOU。

    /// <summary>审批归属者（子 Agent 名 / 会话 owner）。审批请求与决定都要带同一个值。</summary>
    [JsonPropertyName("owner")] public string? Owner { get; set; }

    /// <summary>一次性随机串（防重放）：请求时生成，决定时回带并比对。</summary>
    [JsonPropertyName("nonce")] public string? Nonce { get; set; }

    /// <summary>审批有效期（请求时冻结 = now + 超时；决定晚于它即失效，fail-closed）。</summary>
    [JsonPropertyName("expiresAt")] public DateTimeOffset? ExpiresAt { get; set; }

    public bool IsTurnEnd => string.IsNullOrEmpty(Kind) || Kind == AgentLogKind.TurnEnd;
}

/// <summary>
/// 消息正文条目(<c>&lt;sid&gt;.messages.jsonl</c>).
///
/// <para><b>为什么要有它</b>:在此之前日志只有事件与 <c>textHead</c> 前缀,回答不了
/// "模型第 5 轮到底看到了什么"——所以它不够格当"唯一真源".补上正文之后:
/// ① 可以按 <c>msgId/parentId</c> 还原一次请求的完整上下文;
/// ② <c>parentId</c> 天然是一棵树,将来做会话分叉不用改结构;
/// ③ 与向量库对账时不必再比"前缀锚点",直接比正文.</para>
///
/// <para><b>刻意不存的东西</b>:工具参数与工具结果原文不单独成条(结果在 <c>tool/result</c>
/// 事件里有 <c>callId</c>,正文在 role=tool 的消息条里).存的是**模型当时看到的文本**,
/// 也就是已经被 <c>ToolResultPruner</c> 剪枝过的形态——这才是"真源"该有的口径,
/// 而不是磁盘上那份未剪枝原文.</para>
/// </summary>
public sealed class AgentMessageRecord
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = AgentLogKind.Message;

    /// <summary>本条消息 id(全局唯一,会话内也唯一);分叉时子消息用它当 parentId.</summary>
    [JsonPropertyName("msgId")] public string? MsgId { get; set; }

    /// <summary>上一条消息 id.第一条为 null ⇒ 树根.</summary>
    [JsonPropertyName("parentId")] public string? ParentId { get; set; }

    [JsonPropertyName("at")] public DateTimeOffset At { get; set; }

    /// <summary>user / assistant / tool / system(直接取 <c>ChatRole.Value</c>).</summary>
    [JsonPropertyName("role")] public string? Role { get; set; }

    /// <summary>模型看到的正文(可能为空:纯工具调用轮没有文本).</summary>
    [JsonPropertyName("text")] public string? Text { get; set; }

    /// <summary>正文长度(字数,不是字节).空文本也写 0,便于统计"这条到底有没有内容".</summary>
    [JsonPropertyName("textChars")] public int? TextChars { get; set; }

    /// <summary>assistant 消息里的工具调用 id(用于把消息条与 tool/call 事件对上).</summary>
    [JsonPropertyName("callIds")] public List<string>? CallIds { get; set; }

    /// <summary>session/link 专用:向量库里的会话键.</summary>
    [JsonPropertyName("dbKey")] public string? DbKey { get; set; }

    /// <summary>session/leaf 专用:当前分支的末端消息 id(分叉后指向旧消息,之后的追加挂在它下面).</summary>
    [JsonPropertyName("leafId")] public string? LeafId { get; set; }

    /// <summary>session/link 专用:格式版本.加字段时用它决定怎么读老文件.</summary>
    [JsonPropertyName("schema")] public int? Schema { get; set; }

    /// <summary>
    /// schema 3 起:完整消息的序列化原文(由 Agent 层用与向量库**同一套** JsonSerializerOptions
    /// 序列化).null = 旧版本记录,回放侧必须整体落回向量库,不能混读.
    /// </summary>
    [JsonPropertyName("serialized")] public string? Serialized { get; set; }
}

/// <summary>
/// ★★★ 2026-11-16(副作用账本):一条"有调用,无结果"的中断调用,以及它的处置建议.
///
/// <para><b>为什么不能只有 callId</b>:崩溃恢复时模型拿到的必须是**可执行的纪律**,
/// 而不是一句"状态未知".同一个"无结果"对只读工具是"重试即可",
/// 对写文件 / 跑命令是"可能已经生效,重放会做第二遍".把两者说成同一句话,
/// 模型要么白等,要么把有副作用的操作做两遍.</para>
/// </summary>
/// <param name="Code">写进 tool/result 事件的 NoticeCode(可审计:事后能分辨当时判成了哪类).</param>
/// <param name="Text">回给模型的说明(含"能不能重试").</param>
public readonly record struct InterruptedCall(string CallId, string? ToolName, string Code, string Text);

/// <summary>
/// 处置建议(由 Agent 侧按工具语义给出;Shared 不认识任何工具名).
/// </summary>
public readonly record struct ToolOutcomeAdvice(string Code, string Text)
{
    /// <summary>拿不准的默认值:沿用 2026-11-15 的通用措辞.</summary>
    public static ToolOutcomeAdvice Unknown => new(
        "TOOL_OUTCOME_UNKNOWN",
        "这次工具调用被中断（进程退出 / 用户停止 / 崩溃），没有记录到执行结果，状态未知。" +
        "只有只读或幂等操作可以直接重试；若可能有副作用，请先核实外部状态或询问用户，不要盲目重放。");
}

/// <summary>
/// 会话运行的追加式日志(JSONL,一个会话一个文件).
///
/// ★★★ 2026-11-14:借鉴 DeepSeek Harness"会话日志是唯一真相"的思路,但**只取最小闭环**.
///
/// 它解决的具体问题:<see cref="Core.Models.AgentRunOutcome"/> 是内存对象,
/// 会话重开时历史从向量库重建 —— 结论(截断 / 审批熔断 / 取消)就丢了,
/// 用户看到的是"回复莫名中断,没有任何说明".
///
/// 做法克制:**不改现有的历史机制**(模型历史仍由 ChatHistoryProvider 负责),
/// 只旁路记录"这一轮怎么结束的".UI 重开时按内容前缀把结论挂回对应气泡.
/// 之所以用前缀而不是序号:<c>LoadHistoryAsync</c> 会丢弃空 AI 消息,序号不稳定(踩过).
///
/// ★ 2026-11-14 扩展(P1-2 缺口):原先只有 turn/end 一类记录,没有耗时.
/// 现在补齐 turn/start,tool/call,tool/result,turn/end 四类事件 + runId,
/// **结局(耗时 / 工具调用数 / 停止原因)从日志派生**,而不是靠内存里的 AgentRunOutcome 快照.
/// 仍克制:模型历史依旧由 ChatHistoryProvider 负责,这份日志是旁路事实,不参与回放.
/// </summary>
public static class AgentSessionLog
{
    private static readonly object Gate = new();

    // ── 事件日志上限（2026-11-29）──────────────────────────────────────────
    // 高频事件（tool/call、tool/result、turn/request）会让一份长会话的 jsonl 无限膨胀：
    // ReadEvents 每次收尾都全量读，O(n) 反复执行。这两个阈值在 Append 时摊薄检查成本，
    // 超限才做一次裁剪（原子写）。裁剪绝不破坏"最后一条 turn/end 之后的未闭合前缀"。
    /// <summary>事件文件行数上限，超过才裁剪。</summary>
    public const int MaxEventLines = 20_000;
    /// <summary>裁剪后至少保留的行数（避免把刚发生的事全裁掉）。</summary>
    public const int MinKeepLines = 2_000;
    /// <summary>事件文件字节上限（compact/end 单行可能极大，行数挡不住体积）。</summary>
    public const long MaxEventBytes = 32L * 1024 * 1024;
    /// <summary>每写这么多次事件才检查一次行数（摊薄读全文的成本）。</summary>
    private const int TrimCheckEvery = 256;
    private static int _sinceTrimCheck;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // 工具事件只带 kind/runId/at/(toolName,callId),不写十几个 null 字段撑大 JSONL
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>日志根目录:与崩溃日志同域,用户反馈时只需给一个目录.</summary>
    public static string DirectoryOf(string? rootDir = null)
        => rootDir ?? Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "sessions");

    /// <param name="rootDir">测试用:覆盖落的根目录.生产调用方不传.</param>
    public static string PathOf(string? sessionId, string? rootDir = null)
    {
        var key = Sanitize(sessionId);
        return Path.Combine(DirectoryOf(rootDir), $"{key}.jsonl");
    }

    /// <summary>
    /// 会话 id → 磁盘键（非法字符替换、超长加原值 hash）。
    ///
    /// <para>★ 2026-12-09：给**其它旁路产物**（calltrace 快照目录）复用同一套命名规则。
    /// 各写一套的后果已经踩过：短 id 同名、长 id 截断后相撞，两个会话共用一份文件。</para>
    /// </summary>
    public static string KeyOf(string? sessionId) => Sanitize(sessionId);

    // ── 消息正文(P1,2026-11-15)────────────────────────────────────────────

    /// <summary>
    /// 消息文件格式版本.加字段时递增,读老文件按版本降级.
    /// <para>1 = 只有 <c>ChatMessage.Text</c>(**工具回执缺失**);
    /// 2 = 含 <c>FunctionResultContent.Result</c> 与 tool 消息的 <c>callId</c>;
    /// 3 = 每条带 <c>serialized</c>(完整消息原文)⇒ 日志具备回放资格.</para>
    /// </summary>
    public const int MessageSchema = 3;

    /// <summary>
    /// 每个文件的"最后一条消息 id"缓存.**必须缓存**:父链要连贯,
    /// 而每追加一批都去读整个文件在长会话里是 O(n²).
    /// </summary>
    private static readonly Dictionary<string, string?> LastMessageIdByPath = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>消息正文文件路径(与结局日志同目录,不同文件).</summary>
    public static string MessagesPathOf(string? sessionId, string? rootDir = null)
    {
        var key = Sanitize(sessionId);
        return Path.Combine(DirectoryOf(rootDir), $"{key}.messages.jsonl");
    }

    /// <summary>
    /// ★★★ 2026-11-15(审计 H4):删除一个会话的**全部旁路产物**,返回删掉的文件数.
    ///
    /// <para><b>为什么要有</b>:删会话原来只删向量库的行,而
    /// <c>&lt;sid&gt;.jsonl</c>(事件),<c>&lt;sid&gt;.messages.jsonl</c>(消息正文,
    /// 长会话可达数 MB),<c>logs/goals/&lt;sid&gt;.json</c>(轮次预算)全留在盘上.
    /// 用户视角是"会话删了,磁盘还在涨",而且旧 sid 一旦被复用会读到别人的目标预算.</para>
    ///
    /// <para><b>安全边界</b>:只按**已知的三种产物**删,绝不做目录清扫;
    /// 文件名一律过 <see cref="Sanitize"/>(把非法字符换成 <c>_</c>),不可能带出路径分隔符;
    /// 每个文件独立 try/catch —— 单个删不掉不影响其余.全程不抛.</para>
    /// </summary>
    /// <param name="sessionId">UI 会话 id(不是 dbKey;调用方用 <see cref="FindSessionIdByDbKey"/> 换).</param>
    /// <param name="rootDir">测试用:覆盖 sessions 根目录.生产调用方不传.</param>
    public static int PurgeArtifacts(string? sessionId, string? rootDir = null)
    {
        var removed = 0;
        try
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return 0;

            foreach (var path in new[] { PathOf(sessionId, rootDir), MessagesPathOf(sessionId, rootDir) })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    File.Delete(path);
                    removed++;
                    // 缓存里还留着这个文件"最后一条消息 id",不摘掉会让下次追加误判父链
                    // ★ 2026-11-17:与 AppendAsync 的 `GetOrAdd` 同锁——锁外 Remove 会在
                    //   "删除会话"与"同一会话的消息还在追加"并发时把刚写进去的映射摘掉,
                    //   下一次追加就从错误的 parentId 续链(会话树断成两棵).
                    lock (Gate) LastMessageIdByPath.Remove(path);
                }
                catch { /* 单个文件删不掉不影响其余 */ }
            }

            // goals 的键规则与 sid 不同(非法字符转 _,限长 64),必须走它自己的 PathOf
            try
            {
                var goalPath = AgentGoalStore.PathOf(sessionId);
                if (File.Exists(goalPath))
                {
                    File.Delete(goalPath);
                    removed++;
                }
            }
            catch { /* 同上 */ }

            // ★ 2026-12-09：字节级快照（可能几 MB）也必须跟着会话走，
            //   否则"会话删了、磁盘还在涨"这条老账会在 calltrace 上重演一遍。
            try { removed += CallTraceStore.PurgeSession(sessionId, rootDir); }
            catch { /* 同上 */ }
        }
        catch { /* 清理是旁路:绝不影响"删除会话"这个主操作的结果 */ }

        return removed;
    }

    /// <summary>
    /// 追加一批消息正文,返回写入条数(0 = 没写,可能因为会话 id 为空或没消息).
    ///
    /// <para><b>语义三条</b>(改前请先读):
    /// ① 文件第一次写时先落一条 <c>session/link</c>(带 <c>dbKey</c> + schema),之后不再写;
    /// ② 每条消息生成新 <c>msgId</c>,<c>parentId</c> 指向上一条 ⇒ 天然形成一条链,将来分叉即分叉;
    /// ③ **只管追加,绝不改写**:同一批消息重复调用会重复落(调用方负责只传新消息),
    /// 这与向量库的写入语义一致(那边每次 <c>context.RequestMessages</c> 也是增量).</para>
    /// </summary>
    public static int RecordMessages(string? sessionId, string? dbKey,
        IReadOnlyList<MessageSnapshot> messages, string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || messages is null || messages.Count == 0) return 0;

        var path = MessagesPathOf(sessionId, rootDir);
        var written = 0;

        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                var hasContent = File.Exists(path) && new FileInfo(path).Length > 0;
                var sb = new StringBuilder();

                if (!hasContent && !string.IsNullOrWhiteSpace(dbKey))
                {
                    sb.AppendLine(JsonSerializer.Serialize(new AgentMessageRecord
                    {
                        Kind = AgentLogKind.SessionLink,
                        At = DateTimeOffset.Now,
                        DbKey = dbKey,
                        Schema = MessageSchema,
                    }, JsonOptions));
                    LastMessageIdByPath[path] = null;
                }

                var parent = LastMessageIdByPath.TryGetValue(path, out var cached)
                    ? cached
                    : hasContent ? ReadLastMessageId(path) : null;

                foreach (var m in messages)
                {
                    var id = Guid.NewGuid().ToString("N")[..12];
                    sb.AppendLine(JsonSerializer.Serialize(new AgentMessageRecord
                    {
                        MsgId = id,
                        ParentId = parent,
                        At = DateTimeOffset.Now,
                        Role = m.Role,
                        Text = m.Text,
                        // 写 0 而不是 null:区分"这条没内容"与"这条没采集"
                        TextChars = m.Text?.Length ?? 0,
                        CallIds = m.CallIds is { Count: > 0 } ? m.CallIds.ToList() : null,
                        // schema 3:完整消息原文.null 时 WhenWritingNull 不写 ⇒ 老记录形态不变
                        Serialized = m.Serialized,
                    }, JsonOptions));
                    parent = id;
                    written++;
                }

                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
                LastMessageIdByPath[path] = parent;
            }
        }
        catch { /* 旁路日志失败不影响主流程 */ }

        return written;
    }

    /// <summary>读消息正文(文件顺序,旧 → 新).坏行逐条跳过,与结局日志同策略.</summary>
    public static List<AgentMessageRecord> ReadMessages(string? sessionId, string? rootDir = null)
    {
        var result = new List<AgentMessageRecord>();
        try
        {
            var path = MessagesPathOf(sessionId, rootDir);
            if (!File.Exists(path)) return result;

            string[] lines;
            lock (Gate) lines = File.ReadAllLines(path, Encoding.UTF8);

            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var record = JsonSerializer.Deserialize<AgentMessageRecord>(line, JsonOptions);
                    if (record is not null) result.Add(record);
                }
                catch { /* 单行坏数据跳过 */ }
            }
        }
        catch { }

        return result;
    }

    /// <summary>消息文件里声明的库键(<c>session/link</c>),没有则 null.</summary>
    public static string? ReadSessionLink(string? sessionId, string? rootDir = null)
        => ReadMessages(sessionId, rootDir)
            .FirstOrDefault(r => r.Kind == AgentLogKind.SessionLink && !string.IsNullOrWhiteSpace(r.DbKey))?.DbKey;

    // ── ★★★ 2026-11-16:沿 ParentId 的读路径(会话树的正确读法 + 分叉)──────────
    //
    // 数据一直是对的(每条消息都有 msgId/parentId),错的是**读法**:ReadMessages 按行序读,
    // 线性会话里行序恰好等于因果序,所以看不出问题;一旦把游标切回旧消息再继续写,
    // 行序就会把两条分支拼成一条不存在的对话.下面四个方法合起来把"读"修对:
    //   ReadLeaf / SelectLeaf  —— 游标(当前分支末端)的读写
    //   ReadPath              —— 从游标沿 parentId 回溯,得到真正喂给模型的那一串
    //   ForkToNewSession      —— 把某条分支复制成新会话(两边此后独立)

    /// <summary>读当前游标(最后一条 <c>session/leaf</c> 事件);没有则 null(回落到"推导末端").</summary>
    public static string? ReadLeaf(string? sessionId, string? rootDir = null)
    {
        try
        {
            var records = ReadMessages(sessionId, rootDir);
            for (int i = records.Count - 1; i >= 0; i--)
                if (records[i].Kind == AgentLogKind.Leaf && !string.IsNullOrWhiteSpace(records[i].LeafId))
                    return records[i].LeafId;
        }
        catch { }
        return null;
    }

    /// <summary>
    /// 把当前分支末端钉到某条已有消息上(分叉 / 切回旧分支).只追加一条事件,绝不改写历史.
    /// <para>返回 false 的两种情形都意味着"不能切":消息文件不存在,或目标 id 根本没落过盘
    /// (切到不存在的父节点上,下一次追加就会长出一条回溯不到根的孤链).</para>
    /// </summary>
    public static bool SelectLeaf(string? sessionId, string? leafId, string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(leafId)) return false;

        try
        {
            var path = MessagesPathOf(sessionId, rootDir);
            if (!File.Exists(path)) return false;

            var exists = ReadMessages(sessionId, rootDir)
                .Any(r => r.Kind == AgentLogKind.Message && string.Equals(r.MsgId, leafId, StringComparison.Ordinal));
            if (!exists) return false;

            lock (Gate)
            {
                File.AppendAllText(path, JsonSerializer.Serialize(new AgentMessageRecord
                {
                    Kind = AgentLogKind.Leaf,
                    At = DateTimeOffset.Now,
                    LeafId = leafId,
                }, JsonOptions) + Environment.NewLine, Encoding.UTF8);

                // ★ 父链缓存必须一起改:否则下一批消息仍挂在旧游标后面,等于没切.
                LastMessageIdByPath[path] = leafId;
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 从游标沿 <c>parentId</c> 回溯,返回**喂给模型的那一串**(根 → 末端).
    /// <para><paramref name="leafId"/> 为空时:优先用 <see cref="ReadLeaf"/> 的游标,
    /// 没有游标才推导(取"没有被任何人当父节点"的最后一条).旧会话没有游标事件,
    /// 推导结果与行序一致,所以这次改动对历史文件是零影响的.</para>
    /// <para>断链(parentId 指向不存在的消息)就**停在那里**并把已走过的部分返回:
    /// 截断是诚实的,猜出一段不存在的对话不是.</para>
    /// </summary>
    public static List<AgentMessageRecord> ReadPath(string? sessionId, string? leafId = null, string? rootDir = null)
        => BuildPath(ReadMessages(sessionId, rootDir), leafId);

    private static List<AgentMessageRecord> BuildPath(IReadOnlyList<AgentMessageRecord> all, string? leafId)
    {
        var messages = all.Where(r => r.Kind == AgentLogKind.Message && !string.IsNullOrWhiteSpace(r.MsgId)).ToList();
        if (messages.Count == 0) return messages;

        // 同 id 重复时后者覆盖:文件的尾部才是最新的那份
        var byId = new Dictionary<string, AgentMessageRecord>(StringComparer.Ordinal);
        foreach (var m in messages) byId[m.MsgId!] = m;

        var cursor = !string.IsNullOrWhiteSpace(leafId) ? leafId : ExplicitLeaf(all);
        // ★ 游标事件记的是"我在哪条分支上",不是"这条分支此刻的末端"——
        //   选中之后继续追加的消息都长在它下面,所以必须往下走到末梢再回溯,
        //   否则切分支之后的第一次读只能读到切换点本身(见过这个 bug:路径只剩 1 条).
        if (cursor is not null) cursor = AdvanceToTip(cursor, messages);
        else cursor = DeriveLeaf(messages);

        var path = new List<AgentMessageRecord>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (!string.IsNullOrWhiteSpace(cursor) && visited.Add(cursor!))
        {
            if (!byId.TryGetValue(cursor!, out var rec)) break;
            path.Add(rec);
            cursor = rec.ParentId;
        }

        path.Reverse();
        return path;
    }

    /// <summary>
    /// 从游标往下走到末梢:有子节点就跟,有多个子节点时跟**最新**那个(文件里靠后的).
    /// <para>多个子节点 = 真的分叉了(先切走再切回来,两边都追加过).此时"当前分支"
    /// 只能是最近写的那一条——这与"文件尾部即最新"的直觉一致.</para>
    /// </summary>
    private static string AdvanceToTip(string from, IReadOnlyList<AgentMessageRecord> messages)
    {
        var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var m in messages)
        {
            if (string.IsNullOrWhiteSpace(m.ParentId)) continue;
            if (!children.TryGetValue(m.ParentId!, out var list))
                children[m.ParentId!] = list = new List<string>();
            list.Add(m.MsgId!);
        }

        var cursor = from;
        var visited = new HashSet<string>(StringComparer.Ordinal) { cursor };
        while (children.TryGetValue(cursor, out var kids) && kids.Count > 0)
        {
            var next = kids[^1];                       // 最新那个
            if (!visited.Add(next)) break;              // 环:停手,别死循环
            cursor = next;
        }
        return cursor;
    }

    private static string? ExplicitLeaf(IReadOnlyList<AgentMessageRecord> all)
    {
        for (int i = all.Count - 1; i >= 0; i--)
            if (all[i].Kind == AgentLogKind.Leaf && !string.IsNullOrWhiteSpace(all[i].LeafId))
                return all[i].LeafId;
        return null;
    }

    /// <summary>没有游标时的推导:取"没有被任何消息当作 parentId"的最后一条.</summary>
    private static string? DeriveLeaf(IReadOnlyList<AgentMessageRecord> messages)
    {
        var parents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in messages)
            if (!string.IsNullOrWhiteSpace(m.ParentId)) parents.Add(m.ParentId!);

        for (int i = messages.Count - 1; i >= 0; i--)
            if (!parents.Contains(messages[i].MsgId!))
                return messages[i].MsgId;

        return messages[^1].MsgId;   // 全是父节点(环/脏数据):退化成文件末尾,但不会死循环
    }

    /// <summary>回退点解析结果（2026-11-29，`RewindToMessage`）。</summary>
    /// <param name="Ok">能否安全回退到这条消息之前。</param>
    /// <param name="Error">不能回退时给用户看的原因（不是异常）。</param>
    /// <param name="LeafId">回退后应把游标钉到哪条消息（= 保留的最后一条）。</param>
    /// <param name="BoundaryAt">该消息的时间戳，用来截断历史库。</param>
    /// <param name="RemovedMessages">会被丢掉的条数（含目标本身）。</param>
    public readonly record struct RewindPoint(
        bool Ok, string? Error, string? LeafId, DateTimeOffset? BoundaryAt, int RemovedMessages);

    /// <summary>
    /// 算"回退到某条消息之前"的安全切点（2026-11-29）。
    ///
    /// <para><b>为什么不能直接切在目标的父节点</b>：会话是一棵消息树，但发给模型的 transcript
    /// 必须满足"每个 <c>tool_call</c> 都有对应的 tool 结果"。切在
    /// 「发起工具调用的 assistant」或「tool 结果」之后，会把配对拆开 ——
    /// 下一轮端点直接 400（invalid tool_call_id），或者模型把结果当成凭空出现的事实。
    /// 所以从目标的父节点往前退，直到落在**安全边界**（user，或没有工具调用的 assistant）。</para>
    ///
    /// <para>代价是"可能多退一轮"：目标前一条恰好是带工具调用的 assistant 时，会继续退到
    /// 它的 user 消息。这是刻意的取舍 —— 多退一轮用户能看懂（界面会显示回退到哪），
    /// 少退一轮会让会话直接不可用。</para>
    /// </summary>
    public static RewindPoint ResolveRewindPoint(string? sessionId, string? messageId, string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(messageId))
            return new RewindPoint(false, "没有指定要回退到的消息", null, null, 0);

        try
        {
            var all = ReadMessages(sessionId, rootDir);
            var exists = all.Any(r => r.Kind == AgentLogKind.Message
                                      && string.Equals(r.MsgId, messageId, StringComparison.Ordinal));
            if (!exists)
                return new RewindPoint(false, "找不到这条消息（可能属于别的会话，或已被裁剪）", null, null, 0);

            // ★ 必须沿 parentId **从目标往上**回溯，不能用 BuildPath(all, messageId)：
            //   那个方法的语义是"从游标往下走到末梢再回溯"，传中间某条消息会把整条
            //   到末梢的后缀也带进来 —— 于是"目标的父节点"算成了别的消息（实测退错一条）。
            var path = BuildChainTo(all, messageId);
            var idx = path.Count - 2;                       // 目标的父节点
            while (idx >= 0 && IsUnsafeCut(path[idx])) idx--;

            if (idx < 0)
                return new RewindPoint(false, "目标之前没有可保留的完整轮次（回退会变成空会话）", null, null, 0);

            var leaf = path[idx];
            if (string.IsNullOrWhiteSpace(leaf.MsgId))
                return new RewindPoint(false, "回退点的消息 id 缺失（日志不完整）", null, null, 0);

            // 被丢掉多少条 = 当前分支里位于 leaf **之后**的条数（含目标本身与目标之后的消息）。
            // 只按"到目标的链"算会漏掉目标之后的回复（用户视角：那些也确实消失了）。
            var removed = path.Count - 1 - idx;
            var tipPath = BuildPath(all, null);
            var leafIdx = tipPath.FindIndex(r => string.Equals(r.MsgId, leaf.MsgId, StringComparison.Ordinal));
            if (leafIdx >= 0) removed = tipPath.Count - leafIdx - 1;

            return new RewindPoint(true, null, leaf.MsgId, leaf.At, removed);
        }
        catch (Exception ex)
        {
            return new RewindPoint(false, $"读取会话树失败：{ex.Message}", null, null, 0);
        }

        // 从目标沿 parentId 上溯到根，返回 根→目标 的顺序
        static List<AgentMessageRecord> BuildChainTo(IReadOnlyList<AgentMessageRecord> all, string messageId)
        {
            var byId = new Dictionary<string, AgentMessageRecord>(StringComparer.Ordinal);
            foreach (var r in all)
            {
                if (r.Kind == AgentLogKind.Message && !string.IsNullOrWhiteSpace(r.MsgId))
                    byId[r.MsgId!] = r;
            }

            var chain = new List<AgentMessageRecord>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var cursor = messageId;
            while (!string.IsNullOrWhiteSpace(cursor) && visited.Add(cursor!)
                   && byId.TryGetValue(cursor!, out var rec))
            {
                chain.Add(rec);
                cursor = rec.ParentId;
            }

            chain.Reverse();
            return chain;
        }

        // 切点不安全 = 会把 tool_call 与它的结果拆开
        static bool IsUnsafeCut(AgentMessageRecord r)
            => string.Equals(r.Role, "tool", StringComparison.OrdinalIgnoreCase)
               || (string.Equals(r.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                   && r.CallIds is { Count: > 0 });
    }

    /// <summary>
    /// 把某条分支复制成**新会话**(dsh 式 fork:复制线性前缀,两边此后独立).
    ///
    /// <para>新文件重新分配 <c>msgId</c>:否则两边各自继续追加时,会把对方的消息当成
    /// 自己的父节点,读路径直接串味.目标文件已存在且非空时拒绝(返回 0)——
    /// 往别人的会话里塞一段历史比失败更糟.</para>
    /// </summary>
    /// <returns>复制过去的消息条数;0 表示没做任何事.</returns>
    public static int ForkToNewSession(string? sourceSessionId, string? leafId, string? newSessionId,
        string? newDbKey = null, string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(sourceSessionId) || string.IsNullOrWhiteSpace(newSessionId)) return 0;
        if (string.Equals(sourceSessionId, newSessionId, StringComparison.OrdinalIgnoreCase)) return 0;

        var path = ReadPath(sourceSessionId, leafId, rootDir);
        if (path.Count == 0) return 0;

        var target = MessagesPathOf(newSessionId, rootDir);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            var hasContent = File.Exists(target) && new FileInfo(target).Length > 0;
            if (hasContent) return 0;

            var sb = new StringBuilder();
            var at = DateTimeOffset.Now;

            if (!string.IsNullOrWhiteSpace(newDbKey))
            {
                sb.AppendLine(JsonSerializer.Serialize(new AgentMessageRecord
                {
                    Kind = AgentLogKind.SessionLink,
                    At = at,
                    DbKey = newDbKey,
                    Schema = MessageSchema,
                }, JsonOptions));
            }

            string? parent = null;
            string? last = null;
            foreach (var m in path)
            {
                var id = Guid.NewGuid().ToString("N")[..12];
                sb.AppendLine(JsonSerializer.Serialize(new AgentMessageRecord
                {
                    MsgId = id,
                    ParentId = parent,
                    At = m.At,
                    Role = m.Role,
                    Text = m.Text,
                    TextChars = m.TextChars,
                    CallIds = m.CallIds,
                    Serialized = m.Serialized,
                }, JsonOptions));
                parent = id;
                last = id;
            }

            lock (Gate)
            {
                File.AppendAllText(target, sb.ToString(), Encoding.UTF8);
                if (last is not null) LastMessageIdByPath[target] = last;
            }
            return path.Count;
        }
        catch { return 0; }
    }

    // ── dbKey → 会话 id 反查(回放读取用)────────────────────────────────────

    /// <summary>
    /// dbKey → 会话 id 的缓存.回放侧手里只有向量库键(session state 里存的),
    /// 而日志按会话 id 命名——这张表就是两者之间的桥.
    /// </summary>
    private static readonly Dictionary<string, string> SessionIdByDbKey = new(StringComparer.Ordinal);

    /// <summary>
    /// 按向量库键反查会话 id(消息文件名).找不到返回 null.
    ///
    /// <para><b>实现刻意便宜</b>:<c>session/link</c> 永远是文件第一条(<see cref="RecordMessages"/>
    /// 只在空文件时写),所以扫描时**每个文件只读前 5 行**,不解析全量正文——
    /// 长会话的 messages.jsonl 可能上 MB,全读一遍是把启动拖慢的最快方式.</para>
    ///
    /// <para>进程内缓存 + <see cref="Purge"/> 失效;测试可传 rootDir 隔离.</para>
    /// </summary>
    public static string? FindSessionIdByDbKey(string? dbKey, string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(dbKey)) return null;

        lock (Gate)
        {
            if (SessionIdByDbKey.TryGetValue(dbKey, out var cached)) return cached;
        }

        try
        {
            var dir = DirectoryOf(rootDir);
            if (!Directory.Exists(dir)) return null;

            foreach (var file in Directory.EnumerateFiles(dir, "*.messages.jsonl"))
            {
                var name = Path.GetFileName(file);
                if (!name.EndsWith(".messages.jsonl", StringComparison.OrdinalIgnoreCase)) continue;
                // ★ 注意:GetFileNameWithoutExtension 只去掉最后一层,会留下 ".messages"
                var sid = name[..^".messages.jsonl".Length];

                var link = ReadLinkHeader(file);
                if (!string.Equals(link, dbKey, StringComparison.Ordinal)) continue;

                lock (Gate) SessionIdByDbKey[dbKey] = sid;
                return sid;
            }
        }
        catch { /* 扫不出来就当没有,调用方落回向量库 */ }

        return null;
    }

    /// <summary>只读文件头部几行找 <c>session/link</c>.正常情况第一条就是.</summary>
    private static string? ReadLinkHeader(string path)
    {
        try
        {
            using var reader = new StreamReader(path, Encoding.UTF8);
            for (var i = 0; i < 5 && !reader.EndOfStream; i++)
            {
                var line = reader.ReadLine();
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var r = JsonSerializer.Deserialize<AgentMessageRecord>(line, JsonOptions);
                    if (r is { Kind: AgentLogKind.SessionLink } && !string.IsNullOrWhiteSpace(r.DbKey))
                        return r.DbKey;
                }
                catch { /* 坏行继续看下一行 */ }
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// ★★★ 2026-11-15:删除一个会话的**全部**本地日志(结局日志 + 消息正文).
    ///
    /// <para><b>为什么必须有</b>:P1 之后正文(完整对话文本)也落在磁盘上.用户点"删除会话"时
    /// 只删向量库,日志里就留了一份完整副本——那等于"删除"是假的.凡是删除会话的路径都要调它.</para>
    ///
    /// <para>刻意保守:<paramref name="sessionId"/> 为空时**直接返回**(<c>Sanitize(null)</c> 会得到
    /// "default",绝不能拿它去删 <c>default.jsonl</c>);失败只吞掉不留痕.</para>
    /// </summary>
    public static void Purge(string? sessionId, string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;

        try
        {
            lock (Gate)
            {
                var events = PathOf(sessionId, rootDir);
                var messages = MessagesPathOf(sessionId, rootDir);

                if (File.Exists(events)) File.Delete(events);
                if (File.Exists(messages)) File.Delete(messages);

                // 父链缓存也要清,否则同名会话重建时会把新消息挂到已删文件的旧 id 上
                LastMessageIdByPath.Remove(messages);

                // dbKey 反查缓存同样失效——否则删掉的会话还能被回放侧"找到"
                var stale = SessionIdByDbKey.Where(kv => kv.Value == sessionId).Select(kv => kv.Key).ToList();
                foreach (var key in stale) SessionIdByDbKey.Remove(key);
            }
        }
        catch { /* 删不掉不影响主流程;下次删除会再试 */ }
    }

    private static string? ReadLastMessageId(string path)
    {
        try
        {
            var lines = File.ReadAllLines(path, Encoding.UTF8);
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                if (string.IsNullOrWhiteSpace(lines[i])) continue;
                try
                {
                    var r = JsonSerializer.Deserialize<AgentMessageRecord>(lines[i], JsonOptions);
                    if (!string.IsNullOrWhiteSpace(r?.MsgId)) return r!.MsgId;
                }
                catch { /* 坏行继续往前找 */ }
            }
        }
        catch { }
        return null;
    }

    /// <summary>追加一条记录.**绝不抛**——日志是旁路事实,不能因为它让发消息失败.</summary>
    public static void Record(string? sessionId, AgentTurnRecord record, string? rootDir = null)
        => Append(sessionId, record, rootDir);

    private static void Append(string? sessionId, AgentTurnRecord record, string? rootDir)
    {
        try
        {
            var path = PathOf(sessionId, rootDir);
            lock (Gate)
            {
                // ★★★ 2026-11-29(P2-23)：**跨进程**写锁。
                //   同一数据根会被多个实例共用（产品 + AgentHost，或两个产品窗口），
                //   进程内的 Gate 挡不住另一个进程：两条 line 会交错、裁剪的 Move 会
                //   把别人刚追加的行整段丢掉。命名互斥体按"文件路径 hash"取，粒度到文件。
                using var fileLock = CrossProcessLock.Acquire(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // JSONL:一行一条,追加写.坏行在读取时逐行跳过,不影响其它记录.
                File.AppendAllText(path,
                    JsonSerializer.Serialize(record, JsonOptions) + Environment.NewLine,
                    Encoding.UTF8);

                // ★ 2026-11-29：超限时裁剪。每 256 次写入才检查一次（摊薄读全文成本），
                //   字节超阈值时立即检查（大行不等计数器）。失败吞掉，日志本体已写成功。
                var check = Interlocked.Increment(ref _sinceTrimCheck) % TrimCheckEvery == 0
                            || new FileInfo(path).Length > MaxEventBytes;
                if (check) TrimIfNeeded(path);
            }
        }
        catch { /* 旁路日志失败不影响主流程 */ }
    }

    /// <summary>
    /// 算裁剪起点：从最后一条 turn/end 之后保留未闭合前缀，再往前补足到 MinKeepLines。
    /// 返回 0 = 不裁（无闭合点保护未闭合 run / 起点已在文件头）。internal 供单测直验。
    /// </summary>
    internal static int ComputeKeepFrom(IReadOnlyList<string> lines)
    {
        int lastEnd = -1;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            if (lines[i].Contains("\"kind\":\"turn/end\"", StringComparison.Ordinal))
            {
                lastEnd = i;
                break;
            }
        }
        if (lastEnd < 0) return 0;   // 无闭合点：绝不裁，保护未闭合 run
        return Math.Max(0, lastEnd + 1 - MinKeepLines);
    }

    /// <summary>
    /// 事件文件超限时裁剪到"最后一条 turn/end 之后"的未闭合前缀 + 至少 MinKeepLines 条历史。
    ///
    /// <para>★★★ 为什么以 turn/end 为界：崩溃恢复 <see cref="CloseInterruptedRun"/> 依赖
    /// "未闭合 run 的 turn/start 到工具调用"这条完整前缀。若粗暴保留最后 N 行，会剪掉
    /// turn/start 留下孤儿 tool/call ⇒ 端点 400 或有副作用操作被重放。整个文件没有
    /// turn/end（单一超长 run）时**本轮不裁剪**，否则必然破坏前缀。</para>
    ///
    /// <para>原子写 tmp + File.Move；保留原始行文本（不重序列化，避免改写老行形态破坏
    /// verify-session-truth 的 legacy 判定）。只动事件文件，不碰 .messages.jsonl。</para>
    /// </summary>
    private static void TrimIfNeeded(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return;

            var lines = File.ReadAllLines(path, Encoding.UTF8);
            // 双阈值：行数或字节任一超限才裁（compact/end 单行极大，行数挡不住体积）。
            if (lines.Length <= MaxEventLines && info.Length <= MaxEventBytes) return;

            var keepFrom = ComputeKeepFrom(lines);
            if (keepFrom <= 0) return;   // 无闭合点 / 本来没超多少：不裁

            var kept = lines.Skip(keepFrom).ToArray();
            var tmp = path + ".trim." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllLines(tmp, kept, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);

            Core.Services.LogService.Instance.AddLog("AgentSessionLog",
                $"事件日志超限已裁剪：{lines.Length} → {kept.Length} 行（保留最后一个 turn/end 后的未闭合前缀）", "info");
        }
        catch { /* 裁剪失败不影响日志本体 */ }
    }

    /// <summary>开一轮:写 turn/start 并返回 runId(事件用它串起来).</summary>
    public static string BeginRun(string? sessionId, string? rootDir = null)
    {
        var runId = Guid.NewGuid().ToString("N")[..12];
        Append(sessionId, new AgentTurnRecord
        {
            Kind = AgentLogKind.TurnStart,
            RunId = runId,
            At = DateTimeOffset.Now,
        }, rootDir);
        return runId;
    }

    /// <summary>
    /// ★★★ 2026-11-16(P0):记一次模型请求的输入构成(旁路证据,绝不抛).
    ///
    /// <para><b>为什么写在"请求前后都可以"里挑了后面</b>:token 用量只有响应回来才知道,
    /// 而一次请求只落**一条**记录才能直接对账(拆成"形状一条 + 用量一条"会让
    /// "哪条用量属于哪次请求"变成又一个要靠 seq 猜的问题).形状在发请求前算好,
    /// 拿到 usage 后连同形状一起写——日志是只追加的,晚写不影响顺序语义(有 seq).</para>
    /// </summary>
    public static void RecordRequest(string? sessionId, AgentTurnRecord record, string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        if (record is null) return;

        record.Kind = AgentLogKind.Request;
        if (record.At == default) record.At = DateTimeOffset.Now;
        Append(sessionId, record, rootDir);
    }

    /// <summary>读全部请求快照(文件顺序).<paramref name="runId"/> 非空时只取该轮.</summary>
    public static List<AgentTurnRecord> ReadRequests(string? sessionId, string? runId = null, string? rootDir = null)
    {
        var all = ReadEvents(sessionId, rootDir);
        return all.Where(e => e.Kind == AgentLogKind.Request
                              && (runId is null || e.RunId == runId)).ToList();
    }

    /// <summary>
    /// 记一条字节级快照索引(<c>trace/request</c>)。正文不在这里——只有 hash 与体积。
    /// <para>旁路：绝不抛；没有 hash 的记录直接丢弃（那说明快照本身就没落盘）。</para>
    /// </summary>
    public static void RecordTrace(string? sessionId, AgentTurnRecord record, string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || record is null) return;
        if (string.IsNullOrWhiteSpace(record.TraceHash)) return;

        record.Kind = AgentLogKind.TraceRequest;
        if (record.At == default) record.At = DateTimeOffset.Now;
        Append(sessionId, record, rootDir);
    }

    /// <summary>读快照索引(文件顺序).<paramref name="runId"/> 非空时只取该轮.</summary>
    public static List<AgentTurnRecord> ReadTraces(string? sessionId, string? runId = null, string? rootDir = null)
    {
        var all = ReadEvents(sessionId, rootDir);
        return all.Where(e => e.Kind == AgentLogKind.TraceRequest
                              && (runId is null || e.RunId == runId)).ToList();
    }

    /// <summary>
    /// 记一次语义压缩的结果快照(旁路,绝不抛).
    ///
    /// <para><b>调用方必须自己保证"真的压过"</b>:管线原样返回输入时不要记——
    /// 一轮工具循环有 N 次请求,每次都记一条会把事件日志刷成垃圾.判据见
    /// <c>VectorChatHistoryProvider</c> 的 <c>ReferenceEquals(result, kept)</c>.</para>
    /// </summary>
    public static void RecordCompaction(string? sessionId, AgentTurnRecord record, string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || record is null) return;
        if (string.IsNullOrWhiteSpace(record.CompactedMessages)) return;
        if (record.InputPrints is not { Count: > 0 }) return;

        record.Kind = AgentLogKind.Compacted;
        if (record.At == default) record.At = DateTimeOffset.Now;
        Append(sessionId, record, rootDir);
    }

    /// <summary>
    /// 最近一条压缩快照(没有则 null).**不做安全性校验**——那是读取方的事:
    /// 只有"输入指纹与当前历史逐条相同 / 且是前缀"才允许回灌,见
    /// <c>CompactionMemoCache.TryReuse</c>.
    /// </summary>
    public static AgentTurnRecord? ReadLastCompaction(string? sessionId, string? rootDir = null)
    {
        // ★ 2026-11-29：压缩快照是低频事件，先只读尾部窗口（省全量反序列化）。
        //   ★ 窗口内没有 ⇒ 必须回退全量：压缩可能发生在很早以前，误判"从未压缩"会让
        //     下一轮重跑一次完整摘要 LLM 调用（钱白烧）。
        var all = ReadEvents(sessionId, rootDir, TailWindow);
        for (int i = all.Count - 1; i >= 0; i--)
            if (all[i].Kind == AgentLogKind.Compacted && !string.IsNullOrWhiteSpace(all[i].CompactedMessages))
                return all[i];

        all = ReadEvents(sessionId, rootDir);
        for (int i = all.Count - 1; i >= 0; i--)
            if (all[i].Kind == AgentLogKind.Compacted && !string.IsNullOrWhiteSpace(all[i].CompactedMessages))
                return all[i];
        return null;
    }

    /// <summary>尾部读取窗口（事件条数）。窗口不足时调用方必须回退全量。</summary>
    private const int TailWindow = 512;

    /// <summary>
    /// 记一条审批事件(请求或决定).<paramref name="record"/> 的
    /// <see cref="AgentTurnRecord.Access"/> 与 <see cref="AgentTurnRecord.Decision"/> 至少填一个.
    /// </summary>
    public static void RecordApproval(string? sessionId, AgentTurnRecord record, string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || record is null) return;
        if (string.IsNullOrWhiteSpace(record.Access) && string.IsNullOrWhiteSpace(record.Decision)) return;

        record.Kind = AgentLogKind.Approval;
        if (record.At == default) record.At = DateTimeOffset.Now;
        Append(sessionId, record, rootDir);
    }

    /// <summary>读审批事件(文件顺序).<paramref name="runId"/> 非空时只取该轮.</summary>
    public static List<AgentTurnRecord> ReadApprovals(string? sessionId, string? runId = null, string? rootDir = null)
    {
        var all = ReadEvents(sessionId, rootDir);
        return all.Where(e => e.Kind == AgentLogKind.Approval
                              && (runId is null || e.RunId == runId)).ToList();
    }

    /// <summary>记一次工具调用 / 结果(旁路证据,绝不抛).</summary>
    public static void RecordTool(string? sessionId, string? runId, string kind,
        string? toolName, string? callId, string? rootDir = null)
    {
        if (kind is not (AgentLogKind.ToolCall or AgentLogKind.ToolResult)) return;

        Append(sessionId, new AgentTurnRecord
        {
            Kind = kind,
            RunId = runId,
            At = DateTimeOffset.Now,
            ToolName = toolName,
            CallId = callId,
        }, rootDir);
    }

    /// <summary>读全部事件(文件顺序,旧 → 新).坏行逐条跳过.</summary>
    public static List<AgentTurnRecord> ReadEvents(string? sessionId, string? rootDir = null)
        => ReadEvents(sessionId, rootDir, null);

    /// <summary>
    /// 读事件。<paramref name="maxEvents"/> 非空时**只读文件尾部 N 行**（省掉对整份历史
    /// 的反序列化——事件文件膨胀主因是 tool/call、tool/result、turn/request 三类高频事件）。
    ///
    /// <para>★★★ 调用方纪律：只有当"最近 N 行内找不到目标就回退全量"时才传 maxEvents。
    /// 崩溃恢复（<see cref="CloseInterruptedRun"/>）、未闭合 run（<see cref="LastOpenRunId"/>）、
    /// 收尾统计（<see cref="RecordEnd"/>）、审计对账都**必须全量**——截断会丢掉未闭合 run
    /// 开头的 tool/call，导致端点 400 或有副作用操作被重放。默认 null 即全量，签名兼容。</para>
    /// </summary>
    public static List<AgentTurnRecord> ReadEvents(string? sessionId, string? rootDir, int? maxEvents)
    {
        var result = new List<AgentTurnRecord>();
        try
        {
            var path = PathOf(sessionId, rootDir);
            if (!File.Exists(path)) return result;

            IEnumerable<string> lines;
            lock (Gate)
            {
                // TakeLast 仍遍历文件一次，但只反序列化尾部 N 条——对几 MB 的事件文件，
                // JSON 解析才是主要成本；真要 O(1) 磁盘 tail 需按块倒 seek，收益不抵复杂度。
                lines = maxEvents is > 0
                    ? File.ReadLines(path, Encoding.UTF8).TakeLast(maxEvents.Value).ToList()
                    : File.ReadAllLines(path, Encoding.UTF8);
            }

            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var record = JsonSerializer.Deserialize<AgentTurnRecord>(line, JsonOptions);
                    if (record is not null) result.Add(record);
                }
                catch { /* 单行坏数据跳过:日志中途写坏不该毁掉整份记录 */ }
            }
        }
        catch { }

        return result;
    }

    /// <summary>最近一条**尚未闭合**的 turn/start 的 runId;没有则 null.</summary>
    public static string? LastOpenRunId(string? sessionId, string? rootDir = null)
        => LastOpenRunIdFrom(ReadEvents(sessionId, rootDir));

    /// <summary>
    /// 从已读事件里算最近未闭合 run（2026-11-29：供 <see cref="RecordEnd"/> 复用，
    /// 避免收尾时把整份事件日志读两遍——那是一次 O(n) 读 + 一次 O(n) 解析的纯浪费）。
    /// </summary>
    private static string? LastOpenRunIdFrom(IReadOnlyList<AgentTurnRecord> events)
    {
        for (int i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].Kind == AgentLogKind.TurnEnd) return null;
            if (events[i].Kind == AgentLogKind.TurnStart) return events[i].RunId;
        }
        return null;
    }

    /// <summary>兼容旧调用:只要 callId(处置建议用通用措辞).</summary>
    public static List<string> CloseInterruptedRun(string? sessionId, string? rootDir = null)
        => CloseInterruptedRun(sessionId, rootDir, null).Select(c => c.CallId).ToList();

    /// <summary>
    /// ★★★ 2026-11-15:崩溃 / 取消后的**日志闭环**(借鉴 dsh `session/src/repair.ts` 的
    /// `openTurnClosers`).上一次 run 若只有 turn/start 没有 turn/end(进程被杀,断电,
    /// 用户强停),日志尾部就是"开着的一轮".这里为其中"有 tool/call 但无 tool/result"
    /// 的调用补写结果事件,再补一条 turn/end(interrupted),把日志收成合法前缀.
    ///
    /// <para>返回那些调用(带工具名与处置建议),供模型侧 <c>ToolCallRecovery</c> 合成
    /// error 结果——端点要求 assistant 的 tool_calls 必须有对应 tool 消息,否则冷恢复后
    /// 下一轮直接 400,或者模型以为工具没跑过而盲目重放一个有副作用的操作.</para>
    ///
    /// <para>刻意克制:只追加,不改写已有事件;时间复用最后一条真实事件(不制造未来时间);
    /// 已经是闭合前缀时返回空列表且一个字节都不写.读/写失败一律吞掉(旁路日志).</para>
    /// </summary>
    /// <param name="advise">
    /// 工具语义 → 处置建议.<c>null</c> 时一律用 <see cref="ToolOutcomeAdvice.Unknown"/>.
    /// 之所以做成委托:分类表(哪些工具会改世界)住在 Agent 层,Shared 不认识任何工具名.
    /// </param>
    public static List<InterruptedCall> CloseInterruptedRun(
        string? sessionId, string? rootDir, Func<string?, ToolOutcomeAdvice>? advise)
    {
        var pending = new List<InterruptedCall>();
        try
        {
            var events = ReadEvents(sessionId, rootDir);
            if (events.Count == 0) return pending;

            // 从尾部找"最近的未闭合 turn/start":先遇到 turn/end 说明日志已收口.
            int startIdx = -1;
            for (int i = events.Count - 1; i >= 0; i--)
            {
                if (events[i].IsTurnEnd) break;
                if (events[i].Kind == AgentLogKind.TurnStart) { startIdx = i; break; }
            }
            if (startIdx < 0) return pending;

            var start = events[startIdx];
            var runId = start.RunId;
            var calls = new List<string>();
            var callNames = new Dictionary<string, string?>(StringComparer.Ordinal);
            var answered = new HashSet<string>(StringComparer.Ordinal);

            for (int i = startIdx; i < events.Count; i++)
            {
                var e = events[i];
                if (runId is not null && e.RunId != runId) continue;
                if (string.IsNullOrWhiteSpace(e.CallId)) continue;

                if (e.Kind == AgentLogKind.ToolCall && !callNames.ContainsKey(e.CallId!))
                {
                    calls.Add(e.CallId!);
                    callNames[e.CallId!] = e.ToolName;
                }
                else if (e.Kind == AgentLogKind.ToolResult)
                {
                    answered.Add(e.CallId!);
                }
            }

            foreach (var callId in calls)
            {
                if (answered.Contains(callId)) continue;
                var toolName = callNames.TryGetValue(callId, out var n) ? n : null;
                var advice = SafeAdvise(advise, toolName);
                pending.Add(new InterruptedCall(callId, toolName, advice.Code, advice.Text));
            }

            // 时间复用最后一条真实事件;坏数据导致 default(DateTimeOffset) 时回落到 Now.
            var at = events[^1].At;
            if (at == default) at = DateTimeOffset.Now;

            foreach (var call in pending)
            {
                Append(sessionId, new AgentTurnRecord
                {
                    Kind = AgentLogKind.ToolResult,
                    RunId = runId,
                    At = at,
                    CallId = call.CallId,
                    ToolName = call.ToolName,
                    NoticeCode = call.Code,
                    NoticeText = call.Text,
                }, rootDir);
            }

            // 汇总一条:只要有"可能有副作用"的调用,整体就是"不要盲目重放"这一档.
            var sideEffects = pending.Count(c => c.Code != ToolOutcomeAdvice.Unknown.Code
                                                 && c.Code.Contains("SIDE_EFFECT", StringComparison.Ordinal));

            Append(sessionId, new AgentTurnRecord
            {
                Kind = AgentLogKind.TurnEnd,
                RunId = runId,
                At = at,
                StopReason = "interrupted",
                ToolCalls = calls.Count,
                DurationMs = Math.Max(0, (long)(at - start.At).TotalMilliseconds),
                NoticeCode = sideEffects > 0 ? "TOOL_SIDE_EFFECT_INTERRUPTED" : "TOOL_OUTCOME_UNKNOWN",
                NoticeText = sideEffects > 0
                    ? $"上一轮被中断，{sideEffects} 个未完成调用可能已经产生副作用；" +
                      "已按「先核实再重试」处理，未重放任何副作用操作。"
                    : "上一轮被中断，未完成工具调用的结果未知；已按只读/幂等才重试的原则处理。",
                NoticeLevel = "Warning",
            }, rootDir);
        }
        catch { /* 旁路恢复失败绝不能挡住发消息 */ }

        return pending;
    }

    private static ToolOutcomeAdvice SafeAdvise(Func<string?, ToolOutcomeAdvice>? advise, string? toolName)
    {
        if (advise is null) return ToolOutcomeAdvice.Unknown;
        try
        {
            var advice = advise(toolName);
            return string.IsNullOrWhiteSpace(advice.Code) || string.IsNullOrWhiteSpace(advice.Text)
                ? ToolOutcomeAdvice.Unknown
                : advice;
        }
        catch { return ToolOutcomeAdvice.Unknown; }
    }

    /// <summary>
    /// 写 turn/end:**结局从日志派生**.耗时 = 本轮 turn/start 到结束的时间差;
    /// 工具调用数 = 本轮 tool/call 事件数(比内存计数更可靠,重开也读得到).
    /// </summary>
    public static void RecordEnd(string? sessionId, AgentTurnRecord record, string? rootDir = null,
        string? runId = null)
    {
        // ★ 2026-11-29：原来这里读一遍全文、LastOpenRunId 内部又读一遍（两次 File.ReadAllLines
        //   + 两次全量反序列化）。从已读 events 直接算未闭合 run，读次数 2→1，行为逐字不变。
        var events = ReadEvents(sessionId, rootDir);

        // ★★★ 2026-11-29(P2-23)：**显式 runId 优先**。
        //   旧实现只会"扫最后一个开放的 run"——同一会话有两个 run 重叠时（Web 上一个 run
        //   收尾未落盘、控制台又发了一轮），收尾的那一方会把别人的 run 关掉：别人的 run
        //   永远停在 open（下轮被误判 interrupted），自己的 run 反而没有 end。
        //   调用方知道自己这次的 runId（AgentService._currentRunId），必须传进来。
        if (string.IsNullOrWhiteSpace(runId)) runId = LastOpenRunIdFrom(events);

        // ★ 幂等：同一个 run 已经有 turn/end 就不再写第二条。
        //   "再跑一轮补插话"与异常收口可能都走到这里，重复的 end 会让统计把一轮算成两轮。
        if (!string.IsNullOrWhiteSpace(runId)
            && events.Any(e => e.Kind == AgentLogKind.TurnEnd && e.RunId == runId))
            return;

        record.Kind = AgentLogKind.TurnEnd;
        record.RunId = runId;

        var start = runId is null ? null : events.FirstOrDefault(e =>
            e.Kind == AgentLogKind.TurnStart && e.RunId == runId);
        if (start is not null)
            record.DurationMs = Math.Max(0, (long)(record.At - start.At).TotalMilliseconds);

        var calls = runId is null ? 0 : events.Count(e =>
            e.Kind == AgentLogKind.ToolCall && e.RunId == runId);
        if (calls > 0) record.ToolCalls = calls;

        Append(sessionId, record, rootDir);
    }

    /// <summary>
    /// 取最近 <paramref name="max"/> 条**结局**(只 turn/end,最新在前).
    /// 无 kind 字段的旧行按 turn/end 处理,向后兼容.
    /// </summary>
    public static List<AgentTurnRecord> ReadRecent(string? sessionId, int max = 8, string? rootDir = null)
    {
        // ★ 2026-11-29：结局（turn/end）是低频事件，一轮里的 tool/call 可能几十条。
        //   窗口按 max×64 放大（不小于 TailWindow），且**窗口内结局不足 max 时回退全量**——
        //   否则工具事件会把结局挤出窗口，UI 恢复提示条就丢了（AgentSessionLogTests 守）。
        var window = Math.Max(TailWindow, Math.Max(1, max) * 64);
        var recent = ReadEvents(sessionId, rootDir, window)
            .Where(e => e.IsTurnEnd).Reverse().Take(max).ToList();
        if (recent.Count >= max) return recent;

        return ReadEvents(sessionId, rootDir).Where(e => e.IsTurnEnd).Reverse().Take(max).ToList();
    }

    /// <summary>从日志派生最近一轮的结局(供 UI / 排障直接读,不依赖内存快照).</summary>
    public static AgentTurnRecord? DeriveOutcome(string? sessionId, string? rootDir = null)
        => ReadRecent(sessionId, 1, rootDir).FirstOrDefault();

    /// <summary>
    /// 归一化文本前缀,用于"日志事件 ↔ UI 消息"匹配.
    /// 只做空白压缩与截断——两侧调用同一个方法,才有可比性.
    /// </summary>
    public static string NormalizeHead(string? text, int length = 40)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var sb = new StringBuilder(text.Length);
        bool lastWasSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && sb.Length > 0) sb.Append(' ');
                lastWasSpace = true;
                continue;
            }
            sb.Append(ch);
            lastWasSpace = false;
        }

        var normalized = sb.ToString().Trim();
        return normalized.Length <= length ? normalized : normalized[..length];
    }

    /// <summary>
    /// 一条日志记录是否对得上这条 UI 消息(按内容前缀).
    /// 抽成方法是为了"只有一份判定"——VM 与测试都调它,避免两边规则漂移.
    /// </summary>
    public static bool Matches(AgentTurnRecord record, string? messageContent, int length = 60)
    {
        var head = record.TextHead;
        if (string.IsNullOrWhiteSpace(head)) return false;

        var candidate = NormalizeHead(messageContent, length);
        return candidate.Length > 0 && candidate.StartsWith(head, StringComparison.Ordinal);
    }

    /// <summary>
    /// 跨进程写锁（命名互斥体，粒度到文件）。拿不到锁也照写——日志是旁路事实，
    /// 宁可偶发交错，也不能因为锁竞争把整条日志丢掉。
    /// </summary>
    private sealed class CrossProcessLock : IDisposable
    {
        private readonly Mutex? _mutex;
        private readonly bool _owned;

        private CrossProcessLock(Mutex? mutex, bool owned)
        {
            _mutex = mutex;
            _owned = owned;
        }

        public static CrossProcessLock Acquire(string path, int timeoutMs = 3000)
        {
            Mutex? mutex = null;
            try
            {
                // Local\ = 同一登录会话内共享（同一用户开两个实例 / 产品 + 宿主都能互斥）
                var name = "Local\\TestStudio.SessionLog." + StableHash(Path.GetFullPath(path).ToLowerInvariant());
                mutex = new Mutex(false, name);

                bool owned;
                try { owned = mutex.WaitOne(timeoutMs); }
                catch (AbandonedMutexException) { owned = true; }   // 持有者崩了：锁归我们

                return new CrossProcessLock(mutex, owned);
            }
            catch
            {
                try { mutex?.Dispose(); } catch { }
                return new CrossProcessLock(null, false);
            }
        }

        public void Dispose()
        {
            if (_mutex is null) return;
            try { if (_owned) _mutex.ReleaseMutex(); } catch { }
            try { _mutex.Dispose(); } catch { }
        }
    }

    private static string Sanitize(string? sessionId)
    {
        var raw = (sessionId ?? "").Trim();
        if (raw.Length == 0) return "default";

        var sb = new StringBuilder(raw.Length);
        var changed = false;
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_') sb.Append(ch);
            else { sb.Append('_'); changed = true; }
        }

        var name = sb.ToString();
        // ★ 2026-11-29(P2-23)：短且合法的 id 保持原名（老文件不用迁移）。
        if (!changed && name.Length <= 64) return name;

        // ★★★ 旧实现只截 64 位：同前缀的长 id / 非法字符 id 会**合成同一个文件**，
        //   两个会话共用一份事件日志，后写的事件串进别人的 run（RecordEnd 关错 run、
        //   崩溃恢复把别人的工具调用当自己的）。改成"前 48 位 + 原值 hash 8 位"：
        //   稳定（同一 id 永远同名）、够短、实际不碰撞。
        return $"{name[..Math.Min(48, name.Length)]}-{StableHash(raw)}";
    }

    /// <summary>原值 → 8 位十六进制（SHA-256 前 4 字节）。跨进程/跨机器稳定，不能用 string.GetHashCode。</summary>
    private static string StableHash(string value)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)), 0, 4)
                  .ToLowerInvariant();
}
