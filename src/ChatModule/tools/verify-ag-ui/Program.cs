using System.IO;
using System.Text.Json;
using Agent.Web;
using Core.Models;

// ─────────────────────────────────────────────────────────────────────────────
// AG-UI 兼容入口（2026-11-29，MAF 方案 §5.8 + 用户分析）。
//
// 这一层的失效方式不是"报错"，而是**给集成方一个假承诺**：
//   ① 事件名不对 / 字段名不对 ⇒ CopilotKit 之类标准客户端静默不认，前端一片空白；
//   ② 为了"支持 AG-UI"复制一份 chat 逻辑 ⇒ 以后修了自定义通道忘了 AG-UI，
//      两条通道行为分叉（审批绕过、配额漏记）；
//   ③ 声称支持 STATE_SNAPSHOT/MESSAGES_SNAPSHOT 但没有共享状态 ⇒ 集成方按协议
//      去读状态，永远读到空；
//   ④ 把旧自定义协议改成 AG-UI 事件名 ⇒ 现有 React UI 全挂。
// 所以这里既测映射形状，也测"两条通道并存、自定义协议一个字都没改"。
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0, fail = 0;
void Check(string name, bool ok, string hint = "")
{
    if (ok) { pass++; Console.WriteLine($"PASS {name}"); }
    else
    {
        fail++;
        Console.WriteLine($"FAIL {name}");
        if (!string.IsNullOrWhiteSpace(hint)) Console.WriteLine("     " + hint);
    }
}

string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "TestStudio.slnx")) && root.Length > 3)
    root = Path.GetDirectoryName(root)!;

static JsonElement J(object payload)
    => JsonDocument.Parse(AgUi.Serialize(payload)).RootElement;

string Type(object payload) => J(payload).GetProperty("type").GetString() ?? "";

// ★ 2026-12-01：--dump <path> 把"能发的每一种事件"落成 JSONL。
//   配套 verify-agui-schema.mjs 用 @ag-ui/core 的 zod schema（CopilotKit 同一份）逐条校验 ——
//   这是"字段名/可选键写错 ⇒ 客户端 zod 抛异常"这类问题的**离线**复现手段，不用起服务、不用模型。
if (args.Length >= 2 && args[0] == "--dump")
{
    var dump = new List<object>
    {
        AgUi.RunStarted("web-abc", "run-1"),
        AgUi.StateSnapshot(new { product = "X", version = "1.0" }),
        AgUi.TextStart("msg-1"),
        AgUi.TextContent("msg-1", "你好"),
        AgUi.TextEnd("msg-1"),
        AgUi.ReasoningStart("span-1"),
        AgUi.ReasoningMessageStart("rmsg-1"),
        AgUi.ReasoningContent("rmsg-1", "想一下"),
        AgUi.ReasoningMessageEnd("rmsg-1"),
        AgUi.ReasoningEnd("span-1"),
        AgUi.StepStarted("ReadFile"),
        AgUi.StepFinished("ReadFile"),
        AgUi.SubAgentStarted("task-1", "planner"),
        AgUi.SubAgentFinished("task-1", "done"),
        AgUi.SubAgentError("task-2", "炸了", "Failed"),
        AgUi.UiCardEvent(new UiCard("table", "结果", "{}")),
        AgUi.ApprovalRequired(new WebApprovalRequest("a-1", "RunShellCommand", "执行命令", "rm -rf /tmp/x", true, "bash", "不可逆", 300)),
        AgUi.ApprovalResolved("a-1", true),
        AgUi.RunFinished("web-abc", "run-1"),
        AgUi.RunFinished("web-abc", "run-1", AgUi.SuccessOutcome("call-1")),
        AgUi.RunFinished("web-abc", "run-1", AgUi.InterruptOutcome(
            AgUi.InterruptItem("a-1", "tool_call", "批准？", "call-1", DateTimeOffset.UnixEpoch))),
        AgUi.RunError("boom"),
    };
    dump.AddRange(AgUi.FromToolTrace(new AgentToolCallTrace
    {
        ToolName = "ReadFile", CallId = "call-1", Phase = AgentToolCallPhase.Call, ArgsSummary = "path=a.txt",
    }));
    dump.AddRange(AgUi.FromToolTrace(new AgentToolCallTrace
    {
        ToolName = "ReadFile", CallId = "call-1", Phase = AgentToolCallPhase.Result, ResultSummary = "ok",
    }));

    File.WriteAllLines(args[1], dump.Select(AgUi.Serialize));
    Console.WriteLine($"dumped {dump.Count} events → {args[1]}");
    return 0;
}

Console.WriteLine("── A. 事件映射：类型名与字段名必须按规范 ──────────────────");

var started = J(AgUi.RunStarted("web-abc", "run-1"));
Check("A1 RUN_STARTED 带 threadId/runId",
    Type(started) == "RUN_STARTED"
    && started.GetProperty("threadId").GetString() == "web-abc"
    && started.GetProperty("runId").GetString() == "run-1");

var finished = J(AgUi.RunFinished("web-abc", "run-1"));
Check("A2 RUN_FINISHED 带 threadId/runId",
    Type(finished) == "RUN_FINISHED"
    && finished.GetProperty("threadId").GetString() == "web-abc");

Check("A3 RUN_ERROR 带 message",
    Type(AgUi.RunError("boom")) == "RUN_ERROR");

var textStart = J(AgUi.TextStart("msg-1"));
Check("A4 TEXT_MESSAGE_START 带 messageId + role",
    Type(textStart) == "TEXT_MESSAGE_START"
    && textStart.GetProperty("messageId").GetString() == "msg-1"
    && textStart.GetProperty("role").GetString() == "assistant");

var textContent = J(AgUi.TextContent("msg-1", "你好"));
Check("A5 TEXT_MESSAGE_CONTENT 的字段是 delta（不是 text）",
    Type(textContent) == "TEXT_MESSAGE_CONTENT"
    && textContent.GetProperty("delta").GetString() == "你好",
    "AG-UI 规范用 delta；写成 text 客户端收不到正文");

Check("A6 TEXT_MESSAGE_END 带 messageId",
    Type(AgUi.TextEnd("msg-1")) == "TEXT_MESSAGE_END");

Console.WriteLine();
Console.WriteLine("── B. 工具调用：Call/Result 都要拆成规范的成对事件 ──────────");

var callTrace = new AgentToolCallTrace
{
    ToolName = "ReadFile",
    CallId = "call-1",
    Phase = AgentToolCallPhase.Call,
    ArgsSummary = "path=a.txt",
};

var callFrames = AgUi.FromToolTrace(callTrace);
Check("B1 Call 阶段 → TOOL_CALL_START + TOOL_CALL_ARGS",
    callFrames.Count == 2
    && Type(callFrames[0]) == "TOOL_CALL_START"
    && J(callFrames[0]).GetProperty("toolCallId").GetString() == "call-1"
    && J(callFrames[0]).GetProperty("toolCallName").GetString() == "ReadFile"
    && Type(callFrames[1]) == "TOOL_CALL_ARGS"
    && J(callFrames[1]).GetProperty("delta").GetString() == "path=a.txt",
    "工具事件缺失 ⇒ 集成方在工具执行期间看不到任何进展，只能干等");

var resultTrace = new AgentToolCallTrace
{
    ToolName = "ReadFile",
    CallId = "call-1",
    Phase = AgentToolCallPhase.Result,
    ResultSummary = "ok",
    IsError = false,
};

var resultFrames = AgUi.FromToolTrace(resultTrace);
Check("B2 Result 阶段 → TOOL_CALL_END + TOOL_CALL_RESULT（先关流再给结果）",
    resultFrames.Count == 2
    && Type(resultFrames[0]) == "TOOL_CALL_END"
    && Type(resultFrames[1]) == "TOOL_CALL_RESULT"
    && J(resultFrames[1]).GetProperty("toolCallId").GetString() == "call-1"
    && J(resultFrames[1]).GetProperty("content").GetString() == "ok",
    "顺序反了调用方会把结果当成'没有结果的调用'");

Check("B3 没有 CallId 时也要能配对（不能生成两个孤立事件）",
    AgUi.FromToolTrace(new AgentToolCallTrace
    {
        ToolName = "Grep",
        CallId = null,
        Phase = AgentToolCallPhase.Call,
        ArgsSummary = "q=x",
    }).Count == 2,
    "缺 callId 就丢掉配对键 ⇒ START 与 RESULT 永远配不上");

Console.WriteLine();
Console.WriteLine("── C. 审批走 CUSTOM（不发明新事件名）──────────────────────");

var approval = J(AgUi.ApprovalRequired(new WebApprovalRequest(
    "a-1", "RunShellCommand", "执行命令", "rm -rf /tmp/x", true, "bash", "不可逆操作", 300)));

Check("C1 approval_required 是 CUSTOM + name 字段",
    Type(approval) == "CUSTOM" && approval.GetProperty("name").GetString() == "approval_required",
    "AG-UI 的扩展事件是 CUSTOM；自造 AG_APPROVAL_REQUIRED 之类标准客户端直接忽略");

Check("C2 审批载荷带 id/工具名/内容/超时（够渲染确认框）",
    approval.GetProperty("value").GetProperty("id").GetString() == "a-1"
    && approval.GetProperty("value").GetProperty("toolName").GetString() == "RunShellCommand"
    && approval.GetProperty("value").GetProperty("content").GetString() == "rm -rf /tmp/x"
    && approval.GetProperty("value").GetProperty("timeoutSeconds").GetInt32() == 300);

var resolved = J(AgUi.ApprovalResolved("a-1", true));
Check("C3 approval_resolved 也是 CUSTOM（多页面同步「已处理」）",
    Type(resolved) == "CUSTOM"
    && resolved.GetProperty("name").GetString() == "approval_resolved"
    && resolved.GetProperty("value").GetProperty("approved").GetBoolean());

Console.WriteLine();
Console.WriteLine("── D. 双入口共用运行时（不复制逻辑）──────────────────────");

var hostSrc = File.ReadAllText(Path.Combine(root, "src/Agent/Web/AgentWebHost.cs"));
var agSrc = File.ReadAllText(Path.Combine(root, "src/Agent/Web/AgUiEvents.cs"));

// ★ 2026-12-01：断言改成"两个入口都落到 ChatCore"，不再钉完整签名 ——
//   签名加了参数（agUiBody，interrupt/resume 要用）时这条会假报错，但它要守的是
//   "不复制逻辑"这个性质，不是形参列表。
Check("D1 /v1/ag-ui 与 /v1/chat 共用同一个 ChatCore",
    hostSrc.Contains("MapPost(\"/v1/ag-ui\"")
    && hostSrc.Contains("ChatCore(ctx, req, ct, agUi: false)")
    && hostSrc.Contains("ChatCore(ctx, parsed.ToChatRequest(), ct, agUi: true")
    && hostSrc.Split("Task ChatCore(").Length == 2,
    "各写一份 ⇒ 以后修了一个通道忘了另一个（审批绕过 / 配额漏记）");

Check("D2 自定义协议一个字都没改（旧 React UI 不受影响）",
    hostSrc.Contains("await WriteEventAsync(ctx.Response, \"chunk\"")
    && hostSrc.Contains("await WriteEventAsync(ctx.Response, \"done\"")
    && hostSrc.Contains("\"approval_required\""),
    "把旧协议改成 AG-UI 事件名 ⇒ 现有前端全挂");

Check("D3 SSE 补了 id + retry（断线续传的前提）",
    hostSrc.Contains("sb.Append(\"id: \")") && hostSrc.Contains("sb.Append(\"retry: \")"),
    "没有 id ⇒ 浏览器带不了 Last-Event-ID，断线只能整轮重来");

Check("D4 工具轨迹真的进了流（不再只有文字）",
    // ★ 2026-11-29：工具轨迹从 "\\0TOOL:" 前缀改成类型化帧（trace 旁路），断言跟着改指向
    // ★ 2026-12-01：回调体从单行表达式变成块（要顺手记"已输出"标记），断言不再钉整行写法
    hostSrc.Contains("onToolCall: t =>")
    && hostSrc.Contains("channel.Writer.TryWrite(AgentStreamFrame.Tool(t))")
    && hostSrc.Contains("AgentStreamFrameKind.Tool"),
    "不传 onToolCall ⇒ 实时流永远不会有结构化工具事件");

Check("D5 审批结算通知挂在流上，且收尾时摘掉",
    hostSrc.Contains("broker.AttachNoticeSink(")
    && hostSrc.Contains("broker.AttachNoticeSink(null)"),
    "不摘 sink ⇒ 流结束后通知还往已关闭的 channel 里写");

Console.WriteLine();
Console.WriteLine("── E. 官方 SDK：类型化事件 + 不许出现 null ─────────────────");

// ★ 2026-12-01 迁 SDK 后的不变式：optional 键**必须省略**，不能写 null。
//   官方 @ag-ui/client 用 zod 校验，`toolCallId: null` 会抛 ZodError 把整条流读崩。
var allEvents = new object[]
{
    AgUi.RunStarted("web-abc", "run-1"),
    AgUi.RunFinished("web-abc", "run-1"),
    AgUi.TextStart("msg-1"),
    AgUi.TextContent("msg-1", "你好"),
    AgUi.ToolStart("c1", "ReadFile"),
    AgUi.ToolArgs("c1", "path=a.txt"),
    AgUi.ToolEnd("c1"),
    AgUi.ToolResult("m2", "c1", "ok"),
    AgUi.StateSnapshot(new { product = "X" }),
    AgUi.StateDelta([new { op = "replace", path = "/product", value = "Y" }]),
    AgUi.StepStarted("ReadFile"),
    AgUi.SubAgentStarted("task-1", "planner"),
    AgUi.SubAgentFinished("task-1", "done"),
    AgUi.SubAgentError("task-1", "炸了", "Failed"),
    AgUi.RunFinished("web-abc", "run-1", AgUi.InterruptOutcome(
        AgUi.InterruptItem("a-1", "tool_call", "批准？", null, null))),
};

var nullTyped = allEvents.Where(e => J(e).EnumerateObject().Any(pr => pr.Value.ValueKind == JsonValueKind.Null)).ToList();
Check("E1 事件里不出现 null 值（optional 键必须省略而不是写 null）",
    nullTyped.Count == 0,
    "出现 null 的：" + string.Join(", ", nullTyped.Select(e => Type(e))));

Check("E2 事件全部是官方 AGUI.Abstractions 类型（不再手拼匿名对象）",
    allEvents.All(e => e is AGUI.Abstractions.BaseEvent),
    "手拼匿名对象 ⇒ optional 字段/字段名只能靠人工核对，迟早漏");

Check("E3 中文不转义（日志/抓包可读）",
    AgUi.Serialize(AgUi.TextContent("m1", "你好")).Contains("你好"),
    "默认 encoder 会写成转义序列，看起来像乱码还涨流量");

Check("E4 SUBAGENT_ERROR 不带规范外的 code 键（状态拼进 message）",
    !J(AgUi.SubAgentError("t1", "失败", "TimedOut")).TryGetProperty("code", out _)
    && J(AgUi.SubAgentError("t1", "失败", "TimedOut")).GetProperty("message").GetString()!.Contains("TimedOut"),
    "规范 unevaluatedProperties:false，多一个键严格客户端整条丢");

Console.WriteLine();
Console.WriteLine("── F. 不假装有的能力（诚实边界）──────────────────────────");

Check("F1 STATE_* 只带 snapshot/delta（不带 threadId/runId）",
    !J(AgUi.StateSnapshot(new { a = 1 })).TryGetProperty("threadId", out _)
    && !J(AgUi.StateDelta([new { op = "remove", path = "/a" }])).TryGetProperty("runId", out _),
    "STATE 只继承 BaseEvent + Attributable，schema 是 unevaluatedProperties:false");

var agCode = string.Join('\n', agSrc.Split('\n')
    .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

Check("F2 不声明 MESSAGES_SNAPSHOT",
    !agCode.Contains("MESSAGES_SNAPSHOT"),
    "历史只有'形状'（/v1/sessions/{key}/events），没有可回放的完整消息快照");

Check("F3 STEP 与 TOOL 走同一数据源（工具执行＝一步，不另造阶段）",
    hostSrc.Contains("AgUi.StepStarted(trace.ToolName)")
    && hostSrc.Contains("AgUi.StepFinished(trace.ToolName)"),
    "没有真实的多步事件源就不要编 stepName");

Console.WriteLine();
Console.WriteLine("── G. 入参：官方 RunAgentInput（2026-12-01）───────────────");

AgentWebHost.AgUiRequest In(string json) => AgentWebHost.AgUiRequest.Parse(JsonDocument.Parse(json).RootElement);

var in1 = In("""
{"threadId":"t1","messages":[
  {"id":"1","role":"user","content":"你好"},
  {"id":"2","role":"assistant","content":"好","toolCalls":[{"id":"c1","type":"function","function":{"name":"ReadFile","arguments":"{}"}}]},
  {"id":"3","role":"tool","toolCallId":"c1","content":"文件内容"}
]}
""");
var tools1 = in1.ParseToolResults();
Check("G1 messages 多态（user/assistant/tool）按官方类型解析",
    in1.Input.Messages.Count == 3
    && in1.Input.Messages[2] is AGUI.Abstractions.AGUIToolMessage
    && in1.HasToolResults()
    && in1.ToChatRequest().Text == "你好"
    && tools1.Count == 1 && tools1[0].Content == "文件内容" && tools1[0].CallId == "c1",
    "手写 JsonElement 那一套最容易错的就是角色/字段名，官方类型直接把它们固定住");

var in2 = In("""
{"threadId":"t2","messages":[{"role":"user","content":"x"}],
 "tools":[{"name":"doIt","description":"d","parameters":{"type":"object"}}],
 "context":[{"description":"当前产品","value":"产品A"}],
 "resume":[{"interruptId":"a1","status":"resolved","payload":{"approved":true}}]}
""");
Check("G2 tools / context / resume 都走官方类型",
    in2.ParseTools().Count == 1 && in2.ParseTools()[0].Name == "doIt"
    && in2.BuildContextPrefix().Contains("产品A")
    && in2.ParseResume().Count == 1 && in2.ParseResume()[0].Approved,
    "三套解析各写一遍 ⇒ 规范加字段时要改三处，且没人提醒");

Check("G3 单个 {type:text} content 被宽容包成数组",
    In("""
        {"messages":[{"role":"user","content":{"type":"text","text":"单段"}}]}
        """).ToChatRequest().Text == "单段",
    "SDK 的 converter 对单对象直接抛 'Content must be a string or an array of parts'，要先包一层");

// G4：多模态 part 的落点（2026-12-01）。上一版只把图片 part 记成"已忽略"，
//     调用方以为模型看见了图 —— 现在真的翻成 AIContent 送进模型。
const string Png1x1 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
var in4 = In("""
{"messages":[{"role":"user","content":[
  {"type":"text","text":"看图"},
  {"type":"image","source":{"type":"data","value":"PIC","mimeType":"image/png"}}]}]}
""".Replace("PIC", Png1x1));
var m4 = in4.ExtractMedia();
Check("G4 图片 part 真的变成模型输入（不再只是'已忽略'）",
    in4.ToChatRequest().Text == "看图"
    && m4.Contents.Count == 1 && m4.Contents[0].GetType().Name == "DataContent"
    && m4.Notes.Count == 0,
    "静默丢弃 ⇒ 调用方以为模型看见了图；只说明不投喂 ⇒ 一样看不见");

var in4b = In("""
{"messages":[{"role":"user","content":[
  {"type":"image","source":{"type":"data","value":"PIC","mimeType":"image/png"}}]}]}
""".Replace("PIC", Png1x1));
var m4b = in4b.ExtractMedia(acceptsMedia: false);
Check("G4b 模型不吃非文本时不硬塞，且如实告知",
    m4b.Contents.Count == 0
    && m4b.Notes.Any(n => n.Contains("已跳过"))
    && in4b.BuildContextPrefix(acceptsMedia: false).Contains("没有送进模型"),
    "GLM coding 端点吃多模态 list 会 400（code 1210），硬塞等于整轮失败");

var in4c = In("""
{"messages":[{"role":"user","content":[
  {"type":"image","source":{"type":"file","value":"file-abc","provider":"openai"}}]}]}
""");
var m4c = in4c.ExtractMedia();
Check("G4c provider 句柄不 fetch，只解释",
    m4c.Contents.Count == 0 && m4c.Notes.Count == 1 && m4c.Notes[0].Contains("provider"),
    "规范明写 file source 的句柄只有签发方能解，其他方 MUST NOT fetch");

// G4d：音频格式（2026-12-01 实测）。SDK 的 input_audio 只映射 wav/mp3，
//      其他音频 mime 在请求体里**静默消失** —— 不报错、不告警，模型只收到一句文字。
//      浏览器 MediaRecorder 默认产 webm ⇒ 本机解 Opus 再包 wav（AudioTranscoder）。
var in4d = In("""
{"messages":[{"role":"user","content":[
  {"type":"text","text":"这段录音说了什么"},
  {"type":"audio","source":{"type":"data","value":"AQID","mimeType":"audio/webm;codecs=opus"}}]}]}
""");
var m4d = in4d.ExtractMedia();
Check("G4d 坏 webm 解不出来时如实说明（不是静默丢，也不是硬塞给 SDK）",
    m4d.Contents.Count == 0 && m4d.Notes.Count == 1
    && m4d.Notes[0].Contains("Opus") && m4d.Notes[0].Contains("wav"),
    "解不出来还硬塞 ⇒ SDK 把那项删掉，模型凭空回答\"录音内容\"");

Check("G4d3 转码能力只声明真支持的两族容器",
    Agent.Media.AudioTranscoder.CanDecode("audio/webm;codecs=opus")
    && Agent.Media.AudioTranscoder.CanDecode("audio/ogg")
    && !Agent.Media.AudioTranscoder.CanDecode("audio/flac")
    && !Agent.Media.AudioTranscoder.CanDecode("audio/mp4"),
    "把 flac/aac 也说成\"能转\" ⇒ 请求里多一段没用的解码尝试，失败原因还会误导调用方");

var in4d2 = In("""
{"messages":[{"role":"user","content":[
  {"type":"audio","source":{"type":"data","value":"AQID","mimeType":"audio/mp3"}}]}]}
""");
var m4d2 = in4d2.ExtractMedia();
Check("G4d2 audio/mp3 归一成 audio/mpeg（SDK 只认后者）",
    m4d2.Contents.Count == 1 && m4d2.Contents[0].GetType().Name == "DataContent",
    "写 audio/mp3 会被 SDK 整项丢掉 —— 归一化是唯一能真送到模型的路");

// G4e：跨轮"再看下那张图"（2026-12-01）。历史附件不重复投喂，但必须留痕。
var in4e = In("""
{"messages":[
  {"role":"user","content":[{"type":"image","source":{"type":"data","value":"PIC","mimeType":"image/png"}}]},
  {"role":"assistant","content":"图里是一个登录页"},
  {"role":"user","content":"再看下那张图"}]}
""".Replace("PIC", Png1x1));
Check("G4e 跨轮引用历史附件：不重发、但告诉模型\"历史里有\"且禁止凭印象",
    in4e.ExtractMedia().Contents.Count == 0
    && in4e.HistoricalMediaCount() == 1
    && in4e.BuildContextPrefix().Contains("不要凭印象"),
    "不说清楚 ⇒ 模型按印象描述图片内容（编造）；每轮重发 ⇒ token 翻倍");

var in4f = In("""{"messages":[{"role":"user","content":"画个流程图"}]}""");
Check("G4f 普通提问不塞媒体提示（\"画个流程图\"不是指代附件）",
    !AgentWebHost.AgUiRequest.LooksLikeMediaReference("画个流程图")
    && AgentWebHost.AgUiRequest.LooksLikeMediaReference("上面那张截图里按钮颜色不对")
    && in4f.BuildContextPrefix().Length == 0,
    "每轮都往上下文里塞一句\"没有附件\"，长期看是在稀释真正的输入");

// G4g：带附件失败的降级判定（桌面端 ChatPanel 同款退路，网页侧多一条硬约束）
Check("G4g 只有\"零输出\"才允许去掉附件重试",
    AgUiMediaMapper.ShouldRetryWithoutMedia(new Exception("400"), 1, false, false)
    && !AgUiMediaMapper.ShouldRetryWithoutMedia(new Exception("400"), 1, true, false)
    && !AgUiMediaMapper.ShouldRetryWithoutMedia(new Exception("400"), 0, false, false)
    && !AgUiMediaMapper.ShouldRetryWithoutMedia(new Exception("400"), 1, false, true),
    "SSE 撤不回已吐出的正文，重试等于把同一段话说两遍；用户点了停止更不能变成\"再跑一轮\"");

// G4h：SDK 的**类型白名单**（2026-12-01 实测）。只有 image/*、audio/wav|mpeg、
//      application/pdf 会被翻成消息 part；docx / xlsx / text/csv / octet-stream
//      以及**所有非图片的 UriContent** 都是整项静默消失（请求体里连痕迹都没有）。
//      放行等于告诉调用方"模型看到了文档"，所以只在白名单内投喂，其余如实说明。
var in4h = In("""
{"messages":[{"role":"user","content":[
  {"type":"text","text":"看看这份文档"},
  {"type":"document","source":{"type":"data","value":"UEsDBAo=","mimeType":"application/vnd.openxmlformats-officedocument.wordprocessingml.document"}}]}]}
""");
var m4h = in4h.ExtractMedia();
Check("G4h 非白名单文档（docx）如实说明，不硬塞给 SDK",
    m4h.Contents.Count == 0 && m4h.Notes.Count == 1
    && m4h.Notes[0].Contains("PDF") && m4h.Notes[0].Contains("纯文本"),
    "docx 送进去会被 SDK 整项删掉 ⇒ 模型只看到\"看看这份文档\"，却没人告诉它文档没到");

var in4h2 = In("""
{"messages":[{"role":"user","content":[
  {"type":"text","text":"看看这个"},
  {"type":"document","source":{"type":"data","value":"JVBERi0xLjQ=","mimeType":"application/pdf"}}]}]}
""");
var m4h2 = in4h2.ExtractMedia();
Check("G4h2 内联 PDF 仍然投喂（SDK 会翻成 file part）",
    m4h2.Contents.Count == 1 && m4h2.Contents[0].GetType().Name == "DataContent",
    "PDF 是白名单成员，一刀切拒绝等于自断能力");

var in4i = In("""
{"messages":[{"role":"user","content":[
  {"type":"text","text":"听一下"},
  {"type":"audio","source":{"type":"url","value":"https://example.com/a.wav","mimeType":"audio/wav"}}]}]}
""");
var m4i = in4i.ExtractMedia();
Check("G4i 远端音频不假装投递（SDK 不认 UriContent 音频，会整项删掉）",
    m4i.Contents.Count == 0 && m4i.Notes.Count == 1 && m4i.Notes[0].Contains("内联"),
    "旧实现放行 wav/mp3 的 URL ⇒ 调用方以为模型听到了远端录音，实际什么都没收到");

var in4i2 = In("""
{"messages":[{"role":"user","content":[
  {"type":"text","text":"看看"},
  {"type":"document","source":{"type":"url","value":"https://example.com/a.pdf","mimeType":"application/pdf"}}]}]}
""");
var m4i2 = in4i2.ExtractMedia();
Check("G4i2 远端文档同理（只有远端图片能变 image_url）",
    m4i2.Contents.Count == 0 && m4i2.Notes.Count == 1 && m4i2.Notes[0].Contains("图片"),
    "远端 PDF 走 UriContent 会被 SDK 静默删掉，等于骗调用方\"文档送到了\"");

var in4j = In("""
{"messages":[{"role":"user","content":[
  {"type":"text","text":"看看这张"},
  {"type":"image","source":{"type":"url","value":"https://example.com/a.png"}}]}]}
""");
var m4j = in4j.ExtractMedia();
Check("G4j 远端图片仍然放行（image_url）",
    m4j.Contents.Count == 1 && m4j.Contents[0].GetType().Name == "UriContent",
    "为修远端文档把远端图片一起拦掉，等于回退一个原本能用的能力");

// G4k：音频上限是**管线口径**，不是解码器口径（2026-12-02）。已经是 wav/mp3 的音频原来
//      原样透传：20 分钟的 mp3 整条进模型，6 分钟的 16k wav 则先撞 10MB 单条上限被整条丢掉。
{
    const int frameLen = 417;                                  // MPEG-1 L3 / 128kbps / 44.1kHz
    const double frameSeconds = 1152.0 / 44_100;
    var frames = (int)Math.Ceiling(200 / frameSeconds);
    var mp3 = new byte[frames * frameLen];
    for (var i = 0; i < frames; i++)
    {
        mp3[i * frameLen] = 0xFF;
        mp3[i * frameLen + 1] = 0xFB;
        mp3[i * frameLen + 2] = 0x90;
    }

    var clipped = Agent.Media.AudioTranscoder.TryLimitDuration(mp3, "audio/mpeg", out var limited, out _);
    var seconds = limited.Length / frameLen * frameSeconds;
    Check("G4k 原生 mp3/wav 超过 180 秒按帧边界裁剪（不是整条塞进去）",
        clipped && limited.Length % frameLen == 0 && seconds is > 179.9 and < 180.1,
        "上限只管转码那条路 ⇒ 长录音要么撑爆上下文，要么先撞 10MB 被整条丢掉");
}

// G4l：解不出来 ⇒ 说明必须进上下文（模型据此对用户说实话），且**不重试**。
var in4l = In("""
{"messages":[{"role":"user","content":[
  {"type":"text","text":"这段录音说了什么"},
  {"type":"audio","source":{"type":"data","value":"GkXfow==","mimeType":"audio/webm"}}]}]}
""");
var m4l = in4l.ExtractMedia();
Check("G4l 音频解不出来：把\"不要编\"写进上下文，且不触发重试",
    m4l.Contents.Count == 0 && m4l.Notes.Count == 1
    && m4l.Notes[0].Contains("不要按时长")
    && in4l.BuildContextPrefix().Contains("不要按时长")
    && !AgUiMediaMapper.ShouldRetryWithoutMedia(new Exception("400"), m4l.Contents.Count, false, false),
    "重发同一段字节不会有不同结果；没有这句话模型就会按时长/文件名编一段录音内容");

var in5 = In("""{"text":"一句话","selection":{"product":"P1"}}""");
Check("G5 非规范便利字段 text / selection 仍可用",
    in5.ToChatRequest().Text == "一句话" && in5.Selection?.Product == "P1",
    "老调用方直接发 text 的用法不能被规范迁走时砍掉");

Check("G6 端点用 JsonElement + AgUiRequest.Parse（不再交给最小 API 绑定）",
    hostSrc.Contains("AgUiRequest.Parse(body)")
    && hostSrc.Contains("MapPost(\"/v1/ag-ui\", async (HttpContext ctx, JsonElement body"),
    "交给默认绑定会撞 '无法实例化抽象类型'（AGUIMessage 是抽象基类 + 自定义 converter）");

Console.WriteLine();
Console.WriteLine($"========== AG-UI 兼容: {pass} PASS / {fail} FAIL ==========");
return fail == 0 ? 0 : 1;
