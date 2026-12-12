using Core.Models;
using Core.Helpers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Core.Services;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using MEAI = Microsoft.Extensions.AI;

namespace Agent.Middlewares;

public static partial class AgentMiddlewares
{
    [GeneratedRegex(@"\b\d{3}-\d{3}-\d{4}\b", RegexOptions.Compiled)]
    public static partial Regex PhoneRegex();

    [GeneratedRegex(@"\b[\w\.-]+@[\w\.-]+\.\w+\b", RegexOptions.Compiled)]
    public static partial Regex EmailRegex();

    [GeneratedRegex(@"\b[A-Z][a-z]+\s[A-Z][a-z]+\b", RegexOptions.Compiled)]
    public static partial Regex NameRegex();
}


public static partial class AgentMiddlewares
{
    // ★ 2026-11-15(P0):静态只读.旧写法是每次访问都 new 的表达式属性,
    // JsonSerializer 的元数据缓存按 options 实例走 ⇒ 每次工具调用都重新建缓存.
    public static readonly JsonSerializerOptions _jsonoptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    //ChatClient 层 middleware
    public static async Task<ChatResponse> ChatClientMiddleware(
    IEnumerable<MEAI.ChatMessage> message,
    ChatOptions? options,
    IChatClient innerChatClient,
    CancellationToken cancellationToken)
    {
        try
        {

            LogService.Instance.AddLog("ChatClientMiddleware", $"[Instructions]: {options?.Instructions}", "debug");

            var lastMsg = message.LastOrDefault();

            if (lastMsg != null)
            {
                LogService.Instance.AddLog("ChatClientMiddleware", $"[最后一条消息] {lastMsg.Role}: {lastMsg.Text}", "debug");
            }

            // 发送前脱敏(手机号/身份证/邮箱/银行卡 + 2026-11-10 扩展的 IP/URL/账号口令/内网域名/密钥)
            // 非流式回答按映射还原——生成类任务需要真实 IP/账号回填,否则方案里全是占位符.
            var (redactedMessages, piiMap) = PiiRedactor.RedactMessagesWithMap(
                SanitizeMessagesForEndpoint(message));

            // ★ 2026-12-09（P0）：真正下发的那一份，落一份内容寻址快照（失败不影响请求）
            CaptureCallTrace(redactedMessages, options, streaming: false);

            var response = await innerChatClient.GetResponseAsync(redactedMessages, options, cancellationToken);
            NoteTruncatedToolCalls(response);
            return PiiRedactor.RestoreResponse(response, piiMap);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // ★ 2026-10-23(GLM 400/1214 排障):旧日志只记 Instructions + 最后一条消息,
            //   服务端 400"messages 参数非法"时看不到完整 messages 阵列 ⇒ 根因不可定位.
            //   现在异常路径全量 dump 请求形态:每条消息的角色 / content 类型 / 长度 / 文本前缀.
            //   GLM coding 端点实证判据:① 无 user 角色 ⇒ 1214;② content 为 list(多模态)⇒ 1210.
            DumpFailedRequest(message, options, ex);
            throw;
        }
        // ★★★ 2026-11-15(P1):这里原先有两个 catch(OperationCanceledException / TaskCanceledException)
        //   把取消**伪造**成一条 assistant 消息"已取消."并当成正常 ChatResponse 返回.
        //   三个后果:
        //     ① 这条伪造的 assistant 消息会被 ChatHistoryProvider 当成模型真实产出**落库**,
        //        下一轮模型看到自己说过"已取消.",与真实对话语义冲突;
        //     ② AgentService 收到的是"成功"响应,继续跑审批循环,CollectCallTrace,
        //        调用方拿到 "已取消." 这段文本,无法区分"用户取消"和"模型就答了这三个字";
        //     ③ 与流式路径**语义相反**(流式是抛 OperationCanceledException,ChatPanel 按 ct 判断),
        //        同一件事两套契约.
        //   现在统一为"取消就抛":上面的 when 过滤器在 ct 已取消时为 false,异常自然穿透.
        //   非流式侧的结局补齐放在 AgentService.SendAsync(AgentRunOutcome.Cancelled).
    }

    /// <summary>
    /// 发给模型前把"审批类内容"降级成纯文本(2026-11-04).
    ///
    /// <para><b>为什么必须做</b>:<see cref="Services.AgentService"/> 的审批循环把 N 个
    /// <c>ToolApprovalResponseContent</c> 塞进**一条 user 消息**(AgentService.cs:362),
    /// 而 MEAI 的 OpenAI 兼容客户端遇到"多个 content"会序列化成 content **数组**(多模态形态);
    /// qwen / GLM coding 这类端点直接 400(content.type 参数非法 / code 1210).
    /// 实测:子 Agent 连续审批 3 次后下一轮请求必炸 —— 委派失败,但副作用产的文件已经落盘,
    /// 用户看到的就是"出错了却还是有文档".</para>
    ///
    /// <para><b>边界</b>:只在"发给模型"的副本上降级,框架侧的审批对象原样不动
    /// (工具该执行还会执行).同时丢掉 TextReasoningContent —— 历史思考模型不需要,
    /// 它也是 content 数组的另一个来源.</para>
    /// </summary>
    internal static List<MEAI.ChatMessage> SanitizeMessagesForEndpoint(IEnumerable<MEAI.ChatMessage> messages)
    {
        var result = new List<MEAI.ChatMessage>();
        var changed = 0;

        // ★★★ 2026-11-15(P1,T2):审批往返轮**整轮豁免配对修复**.
        //   原因:下面的降级会把 ToolApprovalRequestContent 换成一行文本(ToolCall 结构随之消失),
        //   而 ToolApprovalResponseContent 不带 CallId ⇒ 降级之后 Guard 既看不到"调用侧",
        //   也无法判断"已批准的调用还在等结果".此时它做的任何删除都是**盲删**:
        //   审批轮恰好是 [assistant(发起调用), user(审批结果)] 这种"调用已发,结果未到"的形态,
        //   Guard 会把它判成悬空调用删掉 ⇒ 模型这一轮看到"approved=True,但不知道批准的是哪个工具".
        //   这一轮消息本来短,压缩也不容易在此插入孤儿,所以**宁可不修**(代价远小于误删).
        // ★ 2026-11-15:先物化一次.本方法要做"先扫一遍判断审批轮,再逐条重建"两趟,
        //   对延迟序列重复枚举会拿到不同结果(甚至重复打开枚举器).
        var source = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();

        // ★★★ 2026-11-17:把 TextReasoningContent 从**所有**要发出去的历史里摘掉.
        //
        //   实测(2026-11-17 09:38 `HTTP 400 invalid_request_error 10013`):一次 7 连工具循环之后,
        //   请求里 16 条消息是"只有 reasoning 的 assistant"——端点把这些 reasoning 拼成
        //   content **数组** 回传,DeepSeek 报"Invalid request parameters",
        //   GLM coding 端点则是 1210(content.type 非法).两者都不接受把推理内容回灌.
        //
        //   另外两笔账:① reasoning 往往比正文长好几倍,回灌纯属每轮白付输入费;
        //   ② 它对新一轮推理毫无信息量(模型自己产出的草稿).
        //   所以这里**无条件摘掉**,不再只在审批轮降级时才顺手丢(旧实现就是那样漏的).
        var stripped = 0;
        var withoutReasoning = new List<MEAI.ChatMessage>(source.Count);
        foreach (var m in source)
        {
            if (!m.Contents.Any(c => c is TextReasoningContent))
            {
                withoutReasoning.Add(m);
                continue;
            }

            var kept = m.Contents.Where(c => c is not TextReasoningContent).ToList();
            stripped++;

            // 只剩 reasoning 的消息没有任何协议价值(tool_call / 正文都不在),整条丢掉
            if (kept.Count == 0) continue;

            withoutReasoning.Add(new MEAI.ChatMessage(m.Role, kept));
        }

        if (stripped > 0)
        {
            source = withoutReasoning;
            LogService.Instance.AddLog("ChatClientMiddleware",
                $"已摘掉 {stripped} 条消息里的推理内容（reasoning 不回灌：端点会 400 / 1210，且每轮白付输入费）",
                "debug");
        }

        var hasApprovalRound = source.Any(m =>
            m.Contents.Any(c => c is ToolApprovalRequestContent or ToolApprovalResponseContent));

        foreach (var m in source)
        {
            var hasApproval = m.Contents.Any(c => c is ToolApprovalRequestContent or ToolApprovalResponseContent);
            if (!hasApproval)
            {
                result.Add(m);
                continue;
            }

            var texts = new List<string>();
            var structural = new List<AIContent>();

            foreach (var c in m.Contents)
            {
                switch (c)
                {
                    case TextContent t when !string.IsNullOrWhiteSpace(t.Text):
                        texts.Add(t.Text);
                        break;

                    case ToolApprovalRequestContent req:
                        texts.Add($"[tool-approval-request] tool={(req.ToolCall as FunctionCallContent)?.Name ?? "unknown"}");
                        break;

                    case ToolApprovalResponseContent res:
                        // ★★ 2026-11-16(授权三态):拒绝理由必须跟着降级文本一起走.
                        //   否则"命中红线,请改用文件工具"这句替代方案被降级吃掉,
                        //   模型只看到 approved=False ⇒ 换个写法再试一次,用户看到的是"它不肯干活".
                        texts.Add(string.IsNullOrWhiteSpace(res.Reason)
                            ? $"[tool-approval-result] approved={res.Approved}"
                            : $"[tool-approval-result] approved={res.Approved} reason={res.Reason}");
                        break;

                    // tool_calls / tool 结果必须保留结构(OpenAI 协议字段,不是 content 数组)
                    case FunctionCallContent:
                    case FunctionResultContent:
                        structural.Add(c);
                        break;

                    // TextReasoningContent:故意丢弃(见方法注释)
                    default:
                        break;
                }
            }

            var contents = new List<AIContent>();
            if (texts.Count > 0) contents.Add(new TextContent(string.Join("\n", texts)));
            contents.AddRange(structural);
            if (contents.Count == 0) contents.Add(new TextContent(""));

            result.Add(new MEAI.ChatMessage(m.Role, contents));
            changed++;
        }

        if (changed > 0)
            LogService.Instance.AddLog("ChatClientMiddleware",
                $"审批内容已降级为纯文本 {changed} 条（避免 content 数组触发 400）", "debug");

        // ★★★ 2026-11-15:崩溃恢复必须**排在配对闸门之前**.日志判定为中断的孤立调用
        //   先拿到合成 error 结果,Guard 再看到的就是合法的一对;反过来 Guard 会先把它
        //   "成对删除",模型便永远不知道自己曾提过这个工具(端点也不接受悬空 tool_calls).
        //   Apply 是一次性消费:正常工具循环里没有登记项,原列表原样返回,零开销.
        result = ToolCallRecovery.Apply(result, out var recoveredCallIds);
        if (recoveredCallIds.Count > 0)
            LogService.Instance.AddLog("ChatClientMiddleware",
                $"崩溃恢复：为 {recoveredCallIds.Count} 个被中断的工具调用补了 error 结果（{string.Join(", ", recoveredCallIds)}）", "warn");

        // ★★★ 2026-11-14(P0-2 缺口):发给模型前的**配对闸门**.
        //   压缩(滑动窗口 / 硬截断)与结果剪枝都是按消息/按文本操作,不知道 OpenAI 协议
        //   要求 tool_calls 与 tool 消息按 CallId 成对.删掉中间一条就会出现孤儿结果
        //   (端点 400 invalid tool_call_id)或悬空调用(模型反复重调没跑的工具).
        //   这两条路径(流式 ChatClientStreamingMiddleware / 非流式 ChatClientMiddleware)
        //   共用本方法 ⇒ 只在此处挂一次,所有请求形态都覆盖.
        //
        // ★ 2026-11-15(T2):审批往返轮跳过(见方法开头的 hasApprovalRound 说明)——
        //   降级后信息不足以正确配对,盲删比不删更伤.
        if (hasApprovalRound)
        {
            LogService.Instance.AddLog("ChatClientMiddleware",
                "审批往返轮：跳过工具配对修复（审批内容降级后无法正确关联 CallId，避免盲删）", "debug");
            return result;
        }

        var paired = ToolCallPairGuard.Repair(result);
        if (paired.Audit.HasRepairs)
            LogService.Instance.AddLog("ChatClientMiddleware",
                "工具调用配对修复（压缩后不允许把 tool_call 与 tool_result 拆开）：" + paired.Audit, "warn");
        return paired.Messages;
    }

    /// <summary>
    /// LLM 请求失败时 dump 请求形态(2026-10-23).只记形态不记全文(隐私 + 日志体积),
    /// 但包含定位 GLM 400/1214 家族所需的全部结构信息:角色序列,content 类型,长度,文本前缀.
    /// </summary>
    private static void DumpFailedRequest(
        IEnumerable<MEAI.ChatMessage> messages,
        ChatOptions? options,
        Exception ex)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"LLM 请求失败：{ex.GetType().Name}: {ex.Message}");
            sb.AppendLine($"请求消息 {messages.Count()} 条（角色/content类型/长度/前缀）：");
            int idx = 0, userCount = 0, listContentCount = 0;
            foreach (var m in messages)
            {
                var content = m.Contents.Count == 1 && m.Contents[0] is TextContent single
                    ? $"text:{single.Text?.Length ?? 0}字符"
                    : string.Join("+", m.Contents.Select(c => c switch
                    {
                        TextContent t => $"text:{t.Text?.Length ?? 0}字符",
                        DataContent d => $"data({d.MediaType})",
                        FunctionCallContent f => $"tool_call({f.Name})",
                        FunctionResultContent fr => $"tool_result",
                        _ => c.GetType().Name,
                    }));
                if (m.Role == MEAI.ChatRole.User) userCount++;
                if (m.Contents.Count > 1 || m.Contents.Any(c => c is DataContent)) listContentCount++;
                var prefix = (m.Text ?? "").Replace("\n", " ").Replace("\r", " ");
                if (prefix.Length > 80) prefix = prefix[..80] + "…";
                sb.AppendLine($"  [{idx++}] {m.Role}: {content}  \"{prefix}\"");
            }
            sb.AppendLine($"判定辅助：user 消息 {userCount} 条；含 list/data content 的消息 {listContentCount} 条。");
            if (userCount == 0)
                sb.AppendLine("⚠ 无 user 角色消息 —— GLM coding 端点会返回 400 code 1214「messages 参数非法」。");
            if (listContentCount > 0)
                sb.AppendLine("⚠ 含多模态 content（list 形态）—— GLM coding 端点会返回 400 code 1210「content.type 参数非法」。");
            sb.AppendLine($"Tools: {options?.Tools?.Count ?? 0} 个；MaxOutputTokens: {options?.MaxOutputTokens}");
            LogService.Instance.AddLog("ChatClientMiddleware", sb.ToString(), "error");
        }
        catch
        {
            // dump 本身失败不能吞掉原始异常语义——忽略,让原异常继续抛出
        }
    }

    // 流式 middleware
    public static async IAsyncEnumerable<ChatResponseUpdate> ChatClientStreamingMiddleware(
        IEnumerable<MEAI.ChatMessage> messages,
        ChatOptions? options,
        IChatClient innerChatClient,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // ★ 2026-10-23:流式路径同样 dump 失败请求形态(GLM 400/1214 排障,与 ChatClientMiddleware 对称).
        //   C# 不允许 yield 出现在带 catch 的 try 内(CS1626)⇒ dump 逻辑放在非迭代器本地函数里,
        //   外层 try 只留 finally(收枚举器).
        async ValueTask<bool> MoveNextWithDumpAsync(IAsyncEnumerator<ChatResponseUpdate> e)
        {
            try
            {
                return await e.MoveNextAsync();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                DumpFailedRequest(messages, options, ex);
                throw;
            }
        }

        // 审批内容降级(与 ChatClientMiddleware 同口径):流式路径同样会把审批往返的
        // 多条 content 序列化成数组,GLM/qwen 端点 400.这里必须用同一份规范化结果发请求.
        var safeMessages = PiiRedactor.RedactMessages(SanitizeMessagesForEndpoint(messages));
        messages = safeMessages;

        // ★ 2026-12-09（P0）：流式与非流式共用同一份快照口径。
        //   streaming 是快照的一部分（两条路径的线协议不同，必须能分辨），
        //   因此跨路径的 hash 本就不同；同一路径下内容相同 ⇒ hash 相同（重试天然去重）。
        CaptureCallTrace(safeMessages, options, streaming: true);

        var enumerator = innerChatClient.GetStreamingResponseAsync(safeMessages, options, ct).GetAsyncEnumerator(ct);
        // ★★★ 2026-11-15:截断闸门的流式侧.工具参数是分片到达的,Length 只出现在最后一片,
        //   所以必须边枚举边累积 CallId,等看到 Length 时统一登记(否则只知道"截断了",不知道"哪些调用").
        List<string>? streamedCallIds = null;
        try
        {
            while (await MoveNextWithDumpAsync(enumerator))
            {
                var update = enumerator.Current;

                foreach (var content in update.Contents)
                {
                    if (content is FunctionCallContent fc && !string.IsNullOrWhiteSpace(fc.CallId))
                        (streamedCallIds ??= new List<string>()).Add(fc.CallId);
                }

                if (update.FinishReason == MEAI.ChatFinishReason.Length)
                    NoteTruncatedToolCalls(streamedCallIds);

                yield return update;
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }


    /// <summary>
    /// ★★★ 2026-11-15(移植 pi 的 <c>failToolCallsFromTruncatedMessage</c>):把"这条响应被
    /// max_tokens 截断"翻译成"其中的工具调用一律不执行".
    ///
    /// <para>非流式与流式共用登记表,判定在 <c>ToolCallMiddleware</c> 执行前一刻做.
    /// 工具执行发生在 <c>FunctionInvokingChatClient</c> 内部,AgentService 外层的
    /// <c>FinishReason == Length</c> 只能事后提示用户 —— 那时副作用已经产生了.</para>
    /// </summary>
    private static void NoteTruncatedToolCalls(ChatResponse response)
    {
        var marked = TruncatedToolCallGuard.MarkFromResponse(response);
        if (marked > 0)
            LogService.Instance.AddLog("ChatClientMiddleware",
                $"输出被 max_tokens 截断：{marked} 个工具调用被标记为「不执行」", "warning");
    }

    private static void NoteTruncatedToolCalls(IEnumerable<string>? callIds)
    {
        var marked = TruncatedToolCallGuard.Mark(callIds);
        if (marked > 0)
            LogService.Instance.AddLog("ChatClientMiddleware",
                $"输出被 max_tokens 截断：{marked} 个工具调用被标记为「不执行」", "warning");
    }

    // Chat client middleware that logs the number and names of tools on each LLM request.
    public static async Task<ChatResponse> ToolLoggingMiddleware(
        IEnumerable<MEAI.ChatMessage> messages,
        ChatOptions? options,
        IChatClient innerChatClient,
        CancellationToken cancellationToken)
    {
        LogTools(options);

        return await innerChatClient.GetResponseAsync(messages, options, cancellationToken);
    }

    // Streaming version of the tool logging middleware.
    public static async IAsyncEnumerable<ChatResponseUpdate> ToolLoggingStreamingMiddleware(
        IEnumerable<MEAI.ChatMessage> messages,
        ChatOptions? options,
        IChatClient innerChatClient,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        LogTools(options);

        await foreach (var update in innerChatClient.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            yield return update;
        }
    }

    // ── AI 自愈固化捕获(2026-10-16)────────────────────────────────────
    // 旧实现 TryUpdateRepairCache 存 "[ai-repaired]"/"{}" 占位符:一旦 IsConfirmed
    // 命中就把步骤改成不可执行的工具名 → 固化即损坏.现在从中间件层捕获 AI 在
    // 自愈期间真实调成功的动作工具(click/type/click_by_text/…),供工作流
    // AiRepairExecutor 取走写进 RepairCache.
    /// <summary>
    /// 一次自愈的捕获窗口。
    /// <para>★★★ 2026-11-19：从进程级 static 改为 <see cref="AsyncLocal{T}"/>。
    /// 旧实现是 static bool + static int，后果是<b>跨 agent 串味</b>：执行链在自愈时，
    /// 用户同一时刻发来的聊天（主 Agent 调工具）也会计入这 15 次预算；反过来主 Agent 的
    /// 长任务也能把自愈额度吃光。表现是"用例自愈失败"或"聊天突然被告知自愈预算耗尽"，
    /// 而真实原因与这两者都无关。同文件的 TokenMeter / RunBudgetGuard 早就是 AsyncLocal。</para>
    /// <para>★ 顺带修掉嵌套：旧 <c>EndRepairCapture</c> 无条件置 false，
    /// 内层自愈结束时会把外层的窗口一起关掉。</para>
    /// </summary>
    private sealed class RepairBox
    {
        public readonly List<(string Name, string Args)> Captured = new();
        public int CallCount;

        /// <summary>外层窗口。嵌套自愈时 End 必须还原到它，而不是一律置空。</summary>
        public RepairBox? Parent;
    }

    private static readonly AsyncLocal<RepairBox?> _repairBox = new();
    private static readonly object _captureLock = new();

    /// <summary>
    /// 单轮 AI 自愈的工具调用预算(2026-10-16"停止无效+AI 空转烧 token"防护).
    /// 模型抽风反复调同族工具时,每多一轮就是一次全量 LLM 往返(输入 ~5k token 起步),
    /// 用户不在场会静默烧穿预算.仅在 BeginRepairCapture 窗口(AI 自愈)内计数熔断,
    /// 不影响 ChatAgent 等其他路径.实测健康自愈 5-9 次/轮,15 留 2-3 倍余量.
    /// </summary>
    public const int RepairToolCallBudget = 15;

    /// <summary>开始捕获(AI 自愈进入前调用)</summary>
    public static void BeginRepairCapture()
        => _repairBox.Value = new RepairBox { Parent = _repairBox.Value };

    /// <summary>结束捕获：还原到外层窗口（没有外层则置空），不碰外层的内容。</summary>
    public static void EndRepairCapture() => _repairBox.Value = _repairBox.Value?.Parent;

    /// <summary>取走最后一个成功的动作类工具调用(供固化);无则返回 false</summary>
    public static bool TryTakeCapturedActionCall(out string name, out string args)
    {
        name = ""; args = "";
        var box = _repairBox.Value;
        if (box is null) return false;

        lock (_captureLock)
        {
            var last = box.Captured.LastOrDefault();
            if (last == default) return false;
            name = last.Name;
            args = last.Args;
            box.Captured.Clear();
            return true;
        }
    }

    /// <summary>结果文本像"用户没批准"——这种调用**没有执行**,账本要如实记,不能记成"做过".</summary>
    internal static bool LooksDenied(string text)
        => text.Contains("已取消") || text.Contains("没有批准") || text.Contains("未获批准")
        || text.Contains("用户拒绝") || text.Contains("已被用户拒绝");

    /// <summary>
    /// 结果文本像"工具自己报错".判据在 <see cref="ToolError.IsFailureText"/> —— 这里只做转调,
    /// 避免"缓存侧 / 中间件 / 各工具"各写一套前缀判断(口径一漂就有人把失败算成成功).
    /// </summary>
    internal static bool LooksFailedText(string text) => ToolError.IsFailureText(text);

    internal static void NoteToolCall(string functionName, string argsJson, bool success)
    {
        if (!success || !Workflow.RepairCapturePolicy.IsActionTool(functionName)) return;
        var box = _repairBox.Value;
        if (box is null) return;

        lock (_captureLock) box.Captured.Add((functionName, argsJson));
    }

    static void LogTools(ChatOptions? options)
    {
        if (options?.Tools is { Count: > 0 } tools)
        {
            var toolNames = tools.OfType<AIFunction>().Select(t => t.Name);
            LogService.Instance.AddLog("ToolLoggingMiddleware", $"call {tools.Count} tool(s): {string.Join(", ", toolNames)}");
        }
        else
        {
            LogService.Instance.AddLog("ToolLoggingMiddleware", "call 0 tools");
        }
    }

    // 工具调用 记录 
    public static async ValueTask<object?> ToolCallMiddleware(
        AIAgent innerAgent,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        string functionName = context.Function.Name;
        string argsJson = context.Arguments is not null
        ? System.Text.Json.JsonSerializer.Serialize(context.Arguments, _jsonoptions)
        : "{}";

        // ★ 2026-12-11：run_skill_script 的名字先校验再执行。
        //   实测模型会编 skillName（dummy / doctor / none），每次都要用户点审批再必然失败。
        //   放在最前面：不过闸、不弹审批、不执行 —— 直接把可用清单还给模型。
        // load_skill 是 run_skill_script 的前置：记下来，后面才允许跑脚本
        if (string.Equals(functionName, "load_skill", StringComparison.Ordinal))
        {
            var loadedName = context.Arguments is not null
                && context.Arguments.TryGetValue("skillName", out var rawLoaded)
                ? rawLoaded?.ToString() : null;
            SkillCallGuard.NoteLoaded(loadedName);
        }

        if (string.Equals(functionName, "run_skill_script", StringComparison.Ordinal))
        {
            var skillName = context.Arguments is not null
                && context.Arguments.TryGetValue("skillName", out var rawSkill)
                ? rawSkill?.ToString() : null;
            var scriptName = context.Arguments is not null
                && context.Arguments.TryGetValue("scriptName", out var rawScript)
                ? rawScript?.ToString() : null;
            if (SkillCallGuard.Check(skillName, scriptName) is { } reject)
            {
                LogService.Instance.AddLog("ToolCallMiddleware",
                    $"[技能名不存在] {skillName}，本次调用未执行（也不弹审批）", "warning");
                SaveToolExecutionLog(functionName, argsJson, "skill-guard: skipped", sw.ElapsedMilliseconds, false);
                return reject;
            }
        }

        // ★★★ 2026-12-04（批次并行）：框架层已开 AllowConcurrentInvocation，这里负责"谁让路"。
        //   只读且无共享状态的工具直通（白名单见 ToolConcurrencyGate）；其余排队拿全局写闸。
        //   ★ 位置在预算/熔断/缓存判定之前：这些判定本身是纯内存操作，但**排队时间不该算进
        //     工具耗时**——所以拿到闸之后 Restart 一次计时，日志里的 durationMs 仍是"执行耗时"。
        //   ★ using 必须覆盖到方法结束：重试路径（下方 787 行附近）也在同一把闸内，
        //     否则一次重试会绕过写闸，等于没锁。
        using var concurrencyGate = await ToolConcurrencyGate.EnterAsync(functionName, cancellationToken)
            .ConfigureAwait(false);
        sw.Restart();

        // ★★★ 2026-11-15(移植 pi 的截断闸门):这条调用的参数来自被 max_tokens 截断的回复.
        //   流式 JSON 的"尽力解析"会抢救出**语法合法但语义残缺**的参数,能过 schema,能点下去,
        //   却是半句话.宁可不执行,让模型带完整参数重发 —— 与 pi 的
        //   failToolCallsFromTruncatedMessage 同口径.放在最前面:被截断的调用不该再消耗任何预算.
        if (TruncatedToolCallGuard.TryConsume(context.CallContent?.CallId, out var truncatedTool))
        {
            var toolName = string.IsNullOrEmpty(truncatedTool) ? functionName : truncatedTool;
            LogService.Instance.AddLog("ToolCallMiddleware",
                $"[截断拒执行] {toolName} 的参数来自被 max_tokens 截断的回复，本次未执行", "warning");
            SaveToolExecutionLog(functionName, argsJson, "truncated: skipped", sw.ElapsedMilliseconds, false);
            return TruncatedToolCallGuard.BlockText(toolName);
        }

        // ★★★ 2026-11-15(移植 pi 的 finishTurn / terminate):代码级循环预算.
        //   提示词里写"最多 N 步"只是请求模型配合;这里置 Terminate 后框架跑完本批就停,
        //   是"真的停".四道判据见 RunBudgetGuard.
        if (RunBudgetGuard.TryBlock(functionName, argsJson, context.Iteration, out var budgetBlock, out var terminateLoop))
        {
            if (terminateLoop) context.Terminate = true;
            LogService.Instance.AddLog("ToolCallMiddleware",
                $"[预算拦截] {functionName}：{budgetBlock.Split('\n')[0]}{(terminateLoop ? "（并结束本轮循环）" : "")}", "error");
            SaveToolExecutionLog(functionName, argsJson, "run-budget: skipped", sw.ElapsedMilliseconds, false);
            return budgetBlock;
        }

        // ── token 预算熔断(仅 AI 自愈窗口):超限后不再真正执行工具,
        //    返回系统指令让 AI 立即停手并以文字汇报,防止空转烧 token ──
        var repair = _repairBox.Value;
        if (repair is not null)
        {
            int callNo;
            lock (_captureLock) { callNo = ++repair.CallCount; }
            if (callNo > RepairToolCallBudget)
            {
                LogService.Instance.AddLog("ToolCallMiddleware",
                    $"[预算熔断] 本轮自愈工具调用第 {callNo} 次超上限({RepairToolCallBudget})，拒绝执行 {functionName}", "error");
                return $"[系统限制] 本轮 AI 自愈的工具调用次数已达上限（{RepairToolCallBudget} 次），" +
                       "token 预算保护已触发，该调用未被执行。请立即停止调用任何工具，" +
                       "用文字汇报当前进展；若步骤无法完成，回复 [BLOCKED]: 工具调用预算耗尽。";
            }
        }

        // ★ 2026-11-14:连续失败熔断(借鉴 Agent-Reach 的 backend_health).
        //   放在预算熔断之后,真正执行之前——命中就直接把"别再调它"告诉模型,不再浪费一次执行.
        if (ToolFailureBreaker.TryGetBlocked(functionName, out var pausedSeconds))
        {
            LogService.Instance.AddLog("ToolCallMiddleware",
                $"[熔断] {functionName} 连续瞬时失败，暂停 {pausedSeconds}s，本次调用未执行", "warning");
            return ToolError.Create(
                ToolErrorCode.Busy,
                $"该工具连续失败 {ToolFailureBreaker.Threshold} 次，已暂停 {pausedSeconds} 秒。",
                $"不要再调用 {functionName}。换一种方法（别的工具/别的定位方式）继续；"
                + "实在做不了就把卡点如实汇报，不要用半成品冒充完成。").ToAgentText(functionName);
        }

        // ★★★ 2026-11-15:只读工具"同参短路"(详见 ReadOnlyCallCache 类注释).
        //   位置刻意在熔断之后,执行之前:熔断讲的是"这个工具坏了",短路讲的是"这个问题问过了".
        //   非只读工具执行前先把缓存整表清掉——写文件/跑脚本可能让所有旧结果过期.
        //   ★ 只清"会改变世界"的工具(写文件/跑命令…):TodoWrite / AppendWorkingMemory
        //     这类不碰磁盘的调用若也清表,模型每写一次待办就把读缓存全废,短路等于没做.
        //   ★★ 2026-11-15(P2,T7):判据从 `IsMutating`(手写枚举)换成
        //     `MayInvalidateCache`(只读白名单取反)——新写的写盘工具忘了登记也不会读到旧内容.
        //     不碰磁盘的工具(TodoWrite / AppendWorkingMemory…)在白名单里,不会每写一次待办就清表.
        if (ReadOnlyCallCache.MayInvalidateCache(functionName))
        {
            ReadOnlyCallCache.Clear();
        }
        else if (ReadOnlyCallCache.TryHit(functionName, argsJson, out var cachedStub))
        {
            LogService.Instance.AddLog("ToolCallMiddleware",
                $"[同参短路] {functionName} 未执行（{ReadOnlyCallCache.Normalize(argsJson).Length} 参数字符，结果未变化）", "notice");
            SaveToolExecutionLog(functionName, argsJson, cachedStub, 0, true);
            return cachedStub;
        }

        // ★★★ 2026-11-17(审计 P0-1:幂等 + 事务):副作用工具的**执行前记账**.
        //   只记 intent,不在这里做"回放"——原因很具体:callId 由模型/供应商给出,
        //   有些供应商每次回复都从 call_1 开始编号,静默跳过执行的代价(模型以为干了,
        //   其实没干)比重复执行更难发现.真正的"不重复执行"发生在**崩溃恢复**:
        //   AgentService 会拿这本账把"上次其实已经完成"的调用回放成真实结果(见 RecoveredText).
        bool effectArmed = false;
        string effectArgsHash = "";
        string? effectSession = null;
        string? effectCallId = null;

        // ★ 2026-11-17(DLQ):参数指纹算一次就够——账本用它对齐 callId,死信用它判断"同一件事"
        //   (同一工具 + 同一参数后来成功了 ⇒ 老死信自动销账).两处各算一遍没有意义.
        string argsHashOfCall = ToolEffectStore.ArgsHash(argsJson);

        if (ToolEffectLedger.Classify(functionName) == ToolEffect.SideEffect
            && !string.IsNullOrWhiteSpace(context.CallContent?.CallId))
        {
            effectCallId = context.CallContent!.CallId!.Trim();
            effectArgsHash = argsHashOfCall;
            effectSession = AccountingSessionId();

            // intent 落盘失败也继续执行(但会少一条可回放的依据,日志里能看到)
            effectArmed = ToolEffectStore.RecordIntent(effectSession, effectCallId, functionName, effectArgsHash);
        }

        try
        {
            LogService.Instance.AddLog($"ToolCallMiddleware", $"[Name:] {functionName} | [Args:]\n {argsJson}", "notice");

            // 执行工具
            var result = await next(context, cancellationToken);

            // ★ 副作用账本:拿到结果**立刻**记 outcome(这里就是"副作用已发生"与"结果落盘"之间的最小窗口)
            if (effectArmed)
            {
                string text = result?.ToString() ?? "";
                bool denied = LooksDenied(text);
                bool ok = !denied && !LooksFailedText(text);
                ToolEffectStore.RecordOutcome(effectSession, effectCallId, functionName, effectArgsHash,
                    executed: !denied, ok: ok, result: text);
            }

            // ★★★ 2026-11-18(审计 P1-1):**文本失败也要有码**.
            //   本仓工具的失败大多不抛异常(全仓约 70 处 `return $"错误: …"`),旧实现只给异常路径
            //   分类,于是三件事同时静默出错:
            //   ① 按 code 统计漏掉文本失败;② 连续失败不喂熔断器(模型连打五次坏命令也不拦);
            //   ③ "整轮致命"(进程退出/内存超限)与"这一页出错"同形 —— 正是 11-17 那次事故的形态.
            //   判据只有一处(ToolError.IsFailureText),这里不再自写前缀判断.
            var outcomeText = result?.ToString() ?? "";
            bool outcomeDenied = LooksDenied(outcomeText);
            bool outcomeFailed = !outcomeDenied && LooksFailedText(outcomeText);

            if (outcomeFailed)
            {
                var textError = ToolError.FromText(outcomeText, functionName);
                ToolErrorLog.Record(AccountingSessionId(), functionName, textError);
                if (textError.CountsTowardsBreaker) ToolFailureBreaker.Fail(functionName);

                // ★ 2026-11-18(审计第 8 条):工具调用是 span.只记结构化字段(工具名/参数指纹/错误码/耗时).
                Core.Observability.TurnTrace.Current?.AddTool(
                    functionName, argsHashOfCall, ok: false, textError.Code.ToString(), sw.ElapsedMilliseconds);

                LogService.Instance.AddLog("ToolCallMiddleware",
                    $"[tool-error] {functionName} code={textError.Code} retryable={(textError.Retryable ? "yes" : "no")}"
                    + (textError.IsFatal ? " fatal=yes" : "") + "(文本失败,非异常)",
                    textError.IsFatal ? "error" : "warning");
            }

            if (!outcomeFailed && !outcomeDenied)
            {
                Core.Observability.TurnTrace.Current?.AddTool(
                    functionName, argsHashOfCall, ok: true, null, sw.ElapsedMilliseconds);

                // ★ 2026-11-17(DLQ):同一工具 + 同一参数这次成功了 ⇒ 之前那条"没办成"的死信自动销账.
                //   让模型手工 dismiss 是靠不住的(它会忘),成功的调用不会忘.
                if (DeadLetterStore.TryResolve(AccountingSessionId(), functionName, argsHashOfCall))
                {
                    LogService.Instance.AddLog("ToolCallMiddleware",
                        $"[死信销账] {functionName} 本次成功，已关闭同参数的历史死信（{DeadLetterStore.IdFor(functionName, argsHashOfCall)}）", "notice");
                }

                // ★ 2026-11-14:成功即清零"连续失败"计数 —— 只有连续失败才熔断.
                //   ★ 2026-11-18:文本失败也必须走 Fail 分支,否则"连续"永远数不到它.
                ToolFailureBreaker.Success(functionName);
            }

            // AI 自愈固化捕获:成功的动作类工具调用进缓冲(供 RepairCache 固化真实修复路径)
            if (result != null)
            {
                var rs = result.ToString() ?? "";
                bool ok = rs.StartsWith("✓") || rs.Contains("成功");
                NoteToolCall(functionName, argsJson, ok);

                // ── token 优化:工具结果会进会话历史,被后续每次请求全量重放.
                //   ★ 2026-11-14:改走统一的 ToolResultPruner(保留**头尾** + 全文落盘 + 可执行指引).
                //   旧实现按工具分 800 / 8000 两档且只留头部,导致:
                //     ① 非读类工具(SmartGetText / SmartEvaluate)的尾部结论被砍,模型只能重跑;
                //     ② 与 BuiltinTools 内部的 8000 剪枝叠加,两处阈值不一致时互相伤害.
                //   剪枝器对未超限文本原样返回(引用相等),所以这里没有额外分配开销.
                // ★ 2026-11-15:顺手记下"全文落在哪"——同参短路时要把这个 locator 交给模型,
                //   否则它只知道"结果没变",仍然会换个目录重跑.
                string? fullTextLocator = null;
                var pruned = ToolResultPruner.Prune(rs, functionName,
                    (tool, text) => fullTextLocator = ToolResultPruner.PersistToLogs(tool, text));

                // 成功结果才入缓存:超时/网络错误要允许重试(见 ReadOnlyCallCache 类注释③)
                if (!ReadOnlyCallCache.LooksLikeFailure(rs))
                    ReadOnlyCallCache.Remember(functionName, argsJson, pruned.Length, fullTextLocator);

                if (!ReferenceEquals(pruned, rs))
                {
                    LogService.Instance.AddLog("ToolCallMiddleware",
                        $"[剪枝] {functionName} 结果 {rs.Length} → {pruned.Length} 字符（保留头部 {ToolResultPruner.HeadChars} / 尾部 {ToolResultPruner.TailChars}，全文已落盘）",
                        "debug");
                    result = pruned;
                }
            }

            // 如果执行成功,且是 Playwright 工具,我们可以将其记录到缓存
            if (result != null && result.ToString().Contains("成功"))
            {
                // 这里可以发布一个事件,通知 TestRunContext 记录修复参数
                // EventAggregator.GetEvent<ToolRepairedEvent>().Publish(...)
            }

            sw.Stop();
            // ★ 2026-11-29：累计源探索结果字符（List/Grep/Read），供子预算判"探索是否已过量"。
            try
            {
                var resultText = result?.ToString();
                if (!string.IsNullOrEmpty(resultText))
                    RunBudgetGuard.RecordSourceResult(functionName, resultText.Length);
            }
            catch { /* 计数失败不影响工具返回 */ }
            SaveToolExecutionLog(functionName, argsJson, result?.ToString(), sw.ElapsedMilliseconds, true);
            return result;
        }
        catch (Exception ex)
        {
            sw.Stop();

            // ★ 2026-11-14:先分类,再决定"重试一次"还是"直接把该怎么办告诉模型".
            //   旧实现靠 msg.Contains("timeout"/"network"/"element") 猜,于是参数错误,
            //   登录墙,限流也会被重试一次 —— 既烧 token 又放大风控,模型还看不出真实原因.
            if (effectArmed)
            {
                // 异常不等于没执行(超时恰恰常见于"命令已跑,回执没回来")⇒ 按"执行过但失败"记,
                // 回放时给的是"先核实",不是"再跑一遍"
                ToolEffectStore.RecordOutcome(effectSession, effectCallId, functionName, effectArgsHash,
                    executed: true, ok: false, result: ex.Message);
            }

            var failure = ToolError.Classify(ex, cancellationToken.IsCancellationRequested);
            LogService.Instance.AddLog("ToolCallMiddleware",
                $"[{failure.Code}] {functionName}: {failure.Message}", "error");

            if (failure.CountsTowardsBreaker) ToolFailureBreaker.Fail(functionName);

            // ★ 2026-11-18(P1-1):异常与文本失败进同一本结构化账,统计才有意义
            ToolErrorLog.Record(AccountingSessionId(), functionName, failure);

            Core.Observability.TurnTrace.Current?.AddTool(
                functionName, argsHashOfCall, ok: false, failure.Code.ToString(), sw.ElapsedMilliseconds);

            // ★★★ 2026-11-17(审计 P0-1 第二阶段):退避重试 + 死信.
            //
            //   旧实现是"失败一次就再试一次",两条边界都没管住:
            //   ① 没有退避 —— 上游还没恢复就立刻再打一次,只是把失败次数翻倍;
            //   ② 没有上限与去处 —— 试完还是失败,除了当轮回一句话,这件事就没了下文.
            //      用户走开,上下文被压缩,进程重启之后,"有件事没干成"没有任何人知道.
            //
            //   现在:只读工具按 1s/5s/30s 退避(次数由 ToolRetryPolicy 定),退完仍失败进死信;
            //   有副作用的工具**不自动重试**(超时常等于"命令已跑,回执没回"),失败直接进死信,
            //   由模型拿着存档参数重新发起,重新过审批.这条与 P0-1 的判据同源:
            //   **静默重放的代价比重复执行更贵**,所以宁可留痕让人再决定.
            bool mutating = ReadOnlyCallCache.IsMutating(functionName);
            var retryOptions = RetryOptions.Current;
            bool mayRetry = failure.Retryable
                            && retryOptions.Enabled
                            && (!mutating || retryOptions.MutatingRetry)
                            && !cancellationToken.IsCancellationRequested;

            int attempt = 1;
            while (mayRetry && attempt < ToolRetryPolicy.MaxAttempts)
            {
                var delayMs = ToolRetryPolicy.DelayMsFor(attempt);
                LogService.Instance.AddLog("ToolCallMiddleware",
                    $"[Retry {attempt + 1}/{ToolRetryPolicy.MaxAttempts}] {functionName} ({failure.Code}) " +
                    $"退避 {delayMs}ms 后重试 | Args: {argsJson}", "warning");

                try
                {
                    await ToolRetryPolicy.DelayAsync(attempt, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;   // 用户在退避期间点了停止:不再试,下面按"失败"收尾
                }

                attempt++;
                try
                {
                    var retryResult = await next(context, cancellationToken);
                    var retryText = retryResult?.ToString() ?? "";

                    // ★ 工具把失败写在返回值里(本项目大量工具如此):工具已经说清哪里不对,
                    //   再退避重试只是无视它的话.如实收尾,但**不伪造成功**.
                    if (LooksFailedText(retryText))
                    {
                        LogService.Instance.AddLog("ToolCallMiddleware",
                            $"[不重试] {functionName} 第 {attempt} 次返回了失败文本（工具已明确报错，不再退避）", "warning");
                        if (effectArmed)
                            ToolEffectStore.RecordOutcome(effectSession, effectCallId, functionName, effectArgsHash,
                                executed: true, ok: false, result: retryText);
                        SaveToolExecutionLog(functionName, argsJson, retryText, sw.ElapsedMilliseconds, false);
                        return retryText;
                    }

                    ToolFailureBreaker.Success(functionName);
                    if (effectArmed)
                        ToolEffectStore.RecordOutcome(effectSession, effectCallId, functionName, effectArgsHash,
                            executed: true, ok: true, result: retryText);
                    if (DeadLetterStore.TryResolve(AccountingSessionId(), functionName, argsHashOfCall))
                        LogService.Instance.AddLog("ToolCallMiddleware",
                            $"[死信销账] {functionName} 重试成功，已关闭同参数的历史死信", "notice");

                    SaveToolExecutionLog(functionName, argsJson, retryText, sw.ElapsedMilliseconds, true);
                    return retryResult;
                }
                catch (Exception retryEx)
                {
                    // 重试也失败:用**重试后的**错误继续判断(比首次更接近真相)
                    failure = ToolError.Classify(retryEx, cancellationToken.IsCancellationRequested);
                    if (failure.CountsTowardsBreaker) ToolFailureBreaker.Fail(functionName);
                    if (effectArmed)
                        ToolEffectStore.RecordOutcome(effectSession, effectCallId, functionName, effectArgsHash,
                            executed: true, ok: false, result: retryEx.Message);

                    mayRetry = failure.Retryable && !cancellationToken.IsCancellationRequested;
                }
            }

            if (failure.Retryable && !mayRetry && mutating && !cancellationToken.IsCancellationRequested)
            {
                // 可重试的错误类型 + 副作用工具:**刻意不自动重试**.日志留一行,否则
                // "为什么这次没重试"在排障时看不出来(旧行为是静默重试).
                LogService.Instance.AddLog("ToolCallMiddleware",
                    $"[不重试] {functionName} 是副作用工具（{failure.Code}）：重跑可能造成重复写入，" +
                    "已进死信，改交模型核实后再决定", "warning");
            }

            // ★ 死信:只收"值得重来但这次不该再试"的(billable 瞬时故障)——
            //   参数错 / 要登录 / 被限流这些重试只会放大问题,让模型自己改参数即可,不该进队列.
            DeadLetterEntry? deadLetter = null;
            if (failure.Retryable && !cancellationToken.IsCancellationRequested)
            {
                deadLetter = DeadLetterStore.Record(
                    AccountingSessionId(), functionName, argsHashOfCall, argsJson,
                    attempt, failure.Code.ToString(), failure.Message);

                if (deadLetter is not null)
                {
                    LogService.Instance.AddLog("ToolCallMiddleware",
                        $"[死信] {functionName} {deadLetter.Id} 记入 {DeadLetterStore.Root}（尝试 {attempt} 次，{failure.Code}）", "error");
                }
            }

            SaveToolExecutionLog(functionName, argsJson, failure.Message, sw.ElapsedMilliseconds, false);

            // ★ 2026-12-02：失败现场截图。旧实现（本文件里的 TryCaptureScreenshotAsync）建了目录、
            //   算了文件名，然后 `await Task.CompletedTask` —— 一张图都没截过，还带一行 TODO。
            //   现在真截：拿不到页面（纯文件/协议工具、浏览器已关、用户已取消）就返回 null，
            //   不影响返回给模型的文本。
            var failureShot = await Agent.Tools.PlaywrightTools
                .TryCaptureFailureScreenshotAsync(functionName, cancellationToken);

            var agentText = failure.ToAgentText(functionName);
            if (failureShot is not null)
            {
                // 路径必须告诉模型：否则截图只对"事后翻目录的人"可见，模型既不知道有图，
                // 也不会提议打开它——那和没截差别不大。
                agentText += $"\n[screenshot] 失败现场已截图：{failureShot}"
                           + "（可以把路径给用户，或据此判断页面当时停在哪儿）";
            }
            if (deadLetter is not null)
            {
                // ★ 必须把"接下来怎么重投"写清楚,否则死信只是一份没人读的档案:
                //   ① 参数已存档,不用凭记忆重写(压缩后它往往已经忘了);
                //   ② 但有副作用就别直接重投,先核实上一次到底生效没有.
                agentText += $"\n[dead-letter] 已记入死信 {deadLetter.Id}（本次共尝试 {attempt} 次）。"
                           + "原参数已存档；要重投请先用 ListDeadLetters 取回原样参数，"
                           + (mutating
                                ? "并先核实上一次调用是否已生效（读文件 / 查列表 / 看进程），不要盲目重跑。"
                                : "再调用一次即可。");
            }

            return agentText;
        }
    }

    // ★ 2026-12-02：原来的 TryCaptureScreenshotAsync 是空壳（建目录 + 拼文件名 +
    //   `await Task.CompletedTask` + TODO，异常全吞），"工具失败自动截图"从未生效。
    //   真正的实现挪到 PlaywrightTools.TryCaptureFailureScreenshotAsync —— 只有那里才
    //   拿得到活的 IPage（中间件是 static，够不着任何实例）。

    /// <summary>
    /// 记账用的会话 id：**本轮运行作用域优先**，没有作用域才退回进程级全局。
    ///
    /// <para><b>为什么要分两级</b>：<c>AgentPlanMode.CurrentSessionId</c> 是进程级静态委托，
    /// 多会话并存时"最后一个构造的 Agent"会覆盖它。2026-11-30 已在
    /// <c>AgentService.SendImplAsync</c> 里立了 <c>AgentSessionScope</c>（AsyncLocal），
    /// 但这里一直还在读全局 —— 于是效果账 / 错误账 / 死信账全按"别人的会话"归档：
    /// 不报错，只是 A 的失败记到 B 头上、B 的窗口轮换笔记被 A 的工具读到。</para>
    ///
    /// <para>没有作用域时（控制台、单测、脚本直调）行为与旧实现完全一致。</para>
    /// </summary>
    private static string? AccountingSessionId()
        => Core.Models.AgentSessionScope.Effective;

    private static void SaveToolExecutionLog(string tool, string args, string? result, long duration, bool success)
    {
        // ★ 2026-10-28 路径铁律:工具调用日志统一放 {BaseDirectory}/TestStudio/logs
        // ★ 2026-12-05:加 Session —— 桌面聊天与多个 CLI 任务共用同一天日志，
        //   没有会话标记就只能按时间窗猜归属，容易把别的任务的调用算进来。
        //   worker 传的 --session-key 是 task-<编号>-<次数>，可精确筛出本次调用。
        var log = new
        {
            Time = DateTime.Now,
            Session = Core.Models.AgentSessionScope.Effective,
            Tool = tool,
            Args = args,
            Result = result,
            Duration = duration,
            Success = success
        };
        var line = JsonConvert.SerializeObject(log);

        Core.Helpers.AppLogFiles.AppendLine(
            Path.Combine("ToolCallLogs", $"{DateTime.Now:yyyyMMdd}.log"),
            line);
    }


    // ── token 统计(带来源标签)────────────────────────────────────────────
    // ★ 2026-11-14:一次多步任务会触发 N 次模型请求,旧实现每次都往 UI 打一行
    //   "[Streaming][Chat] Model: ..."(刷屏且看不出总账).现在逐次明细只落文件,
    //   UI 改由 run 结束时打唯一一条总量汇总(ReportUsageSummary).
    // ★ 2026-10-20:日志带 [tag] 区分调用来源.历史事故:用户勾了"流式输出"却看到
    //   [Non-Streaming]——那是 UnitTestMemory/TotalTestMemory 的偏好提取调用
    //   (本身是非流式 GetResponseAsync,且默认上下文缺字段时每轮都触发).
    //   现在主对话=[Chat],记忆提取=[Memory],压缩摘要=[Compaction],一眼可辨.
    // 兼容旧形态:UsageMiddleware/UsageStreamingMiddleware 仍是"无参即用"的属性,
    // 现有调用点(含 verify 工具)零改动.
    /// <summary>每轮把累计用量播报给模型（2026-12-04，调研报告 ④）。见 <c>TokenMeter.StatusLine</c>。</summary>
    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, Task<ChatResponse>>
        MeterStatusMiddleware
        => async (messages, options, innerClient, ct) =>
        {
            var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();
            return await innerClient.GetResponseAsync(AppendMeterStatus(list), options, ct);
        };

    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>
        MeterStatusStreamingMiddleware
        => (messages, options, innerClient, ct) => StreamWithMeterStatusAsync(messages, options, innerClient, ct);

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamWithMeterStatusAsync(
        IEnumerable<MEAI.ChatMessage> messages,
        ChatOptions? options,
        IChatClient innerClient,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();

        await foreach (var update in innerClient.GetStreamingResponseAsync(AppendMeterStatus(list), options, ct))
            yield return update;
    }

    /// <summary>末尾追加一条用量播报；首轮没有用量时原样返回（不复制列表）。</summary>
    private static IReadOnlyList<MEAI.ChatMessage> AppendMeterStatus(IReadOnlyList<MEAI.ChatMessage> list)
    {
        var line = TokenMeter.StatusLine();
        if (line.Length == 0) return list;

        var copy = new List<MEAI.ChatMessage>(list.Count + 1);
        copy.AddRange(list);
        copy.Add(new MEAI.ChatMessage(MEAI.ChatRole.User, line));
        return copy;
    }

    /// <summary>
    /// ★★★ 2026-12-09（P0，字节级 calltrace）：在**请求真正发出前的最后一刻**拍一份不可变快照。
    ///
    /// <para><b>为什么挂在这里而不是 UsageMiddleware</b>：外层中间件看到的还是"未规范化"的历史
    /// ——推理内容没摘、审批往返没降级、工具配对没修复、PII 没脱。那些都发生在
    /// <see cref="SanitizeMessagesForEndpoint"/> 里。要"字节级"，就必须在它**之后**、
    /// 在 <c>innerChatClient</c> 之前，否则存下来的是另一份东西，事后对照线缆日志会互相矛盾。</para>
    ///
    /// <para><b>脱敏复用</b>：消息已经在外层脱过一遍，这里再过一遍是**幂等安全网**
    /// （<c>[IP_1]</c> 这类占位符不会被任何规则二次命中）。<c>instructions</c> 只在这里脱——
    /// 它此前没有任何脱敏入口，而快照是唯一会把它落盘的地方，不脱就等于绕过了
    /// <c>PiiRedactionEnabled</c>。代价是启用脱敏时 hash 未必等于线缆字节，索引里
    /// <c>traceRedacted=true</c> 如实标注。</para>
    ///
    /// <para><b>绝不抛</b>：整段包在 try 里。快照失败只意味着这次没有证据，不能挡用户发消息。</para>
    /// </summary>
    internal static void CaptureCallTrace(
        IEnumerable<MEAI.ChatMessage> messages,
        ChatOptions? options,
        bool streaming,
        string tag = "Chat")
    {
        try
        {
            var sessionId = AgentRequestLog.CurrentSessionId;
            if (sessionId is null) return;   // 没有会话作用域（旁路调用）⇒ 无处归属

            // ★ 先清再写：上一次请求若因异常没走到 Observe，残留的 hash 会被记到**这一次**
            //   turn/request 上——那是最难查的一类错账（证据指向别人的快照）。
            AgentRequestLog.StashTrace(null);

            // ★ 只物化一次：messages 可能是只能枚举一次的序列（与 UsageMiddleware 同一条纪律）。
            var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();
            var redacted = PiiRedactor.Enabled;
            var safe = redacted ? PiiRedactor.RedactMessages(list).ToList() : list;

            var entry = CallTraceStore.Capture(
                sessionId,
                AgentRequestLog.CurrentRunId,
                AgentRequestLog.CurrentRootDir,
                safe,
                options,
                streaming,
                tag,
                instructionsText: redacted ? PiiRedactor.Redact(options?.Instructions) : options?.Instructions,
                redacted: redacted,
                seq: AgentRequestLog.NextTraceSeq());

            AgentRequestLog.StashTrace(entry);
        }
        catch { /* 旁路证据：失败不影响模型调用 */ }
    }

    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, Task<ChatResponse>>
        UsageMiddleware => UsageMiddlewareFor();

    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>
        UsageStreamingMiddleware => UsageStreamingMiddlewareFor();

    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, Task<ChatResponse>>
        UsageMiddlewareFor(string tag = "Chat")
        => async (messages, options, innerClient, ct) =>
        {
            // 请求发出前先量一次构成(并与指纹一起量,见 MeasureRequest).
            // ★ 2026-11-16:这里**只物化一次** —— 旧实现量一遍,发给内层再枚举一遍,
            //   注释里自己都写着"messages 可能是只能枚举一次的序列";量完把 list 交下去才不会踩.
            var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();
            var measured = TryMeasureRequest(list, options);

            var response = await innerClient.GetResponseAsync(list, options, ct);

            // 缓存字段只读一次,日志与 turn/request 共用同一份(两处各自读会读出两个答案)
            var cache = ReadCacheUsage(response.Usage, response.RawRepresentation);
            Record(response.Usage, response.ModelId, "Non-Streaming", tag, measured?.Describe() ?? "n/a", response.RawRepresentation, cache);
            if (measured is { } shape)
                AgentRequestLog.Observe(shape, response.ModelId, false, response.Usage, cache, tag);
            return response;
        };

    // ── ★★★ 2026-11-17:输出预算联动(输入涨 → 输出让位)─────────────────────
    //
    // 要解决的问题:输出上限原来是**请求无关**的常量(GLM 32768 / 其它 8192).
    // 长会话里输入本身就能到 10 万 token,两者相加超过窗口 ⇒ 端点 400;
    // 而 400 的原文只会说"参数非法",没人能从这个报错找到"本地 max_tokens 没跟着输入变".
    //
    // 判据:
    //   ① 只有在**真的会被压**时才克隆 ChatOptions(多数请求原样下发,零分配);
    //   ② 输入估算与 usage 校准**共用一套** TokenEstimator(不许这里一套魔法数,那里一套);
    //   ③ 被压过就一定留痕(logs/TokenUsage + UI debug),否则用户会以为配置没生效.
    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, Task<ChatResponse>>
        TokenBudgetMiddlewareFor(int contextWindowTokens, int configuredMaxOutput)
        => async (messages, options, innerClient, ct) =>
        {
            var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();
            var effective = ApplyOutputBudget(options, list, contextWindowTokens, configuredMaxOutput, out var estimated);

            var response = await innerClient.GetResponseAsync(list, effective, ct);

            // 用端点上报的真实输入量校准估算比(一次请求 = 一次样本;小请求内部会自己丢弃)
            TokenEstimator.Observe(response.ModelId, estimated, response.Usage?.InputTokenCount ?? 0);
            return response;
        };

    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>
        TokenBudgetStreamingMiddlewareFor(int contextWindowTokens, int configuredMaxOutput)
        => (messages, options, innerClient, ct)
            => StreamWithTokenBudgetAsync(messages, options, innerClient, ct, contextWindowTokens, configuredMaxOutput);

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamWithTokenBudgetAsync(
        IEnumerable<MEAI.ChatMessage> messages,
        ChatOptions? options,
        IChatClient innerClient,
        [EnumeratorCancellation] CancellationToken ct,
        int contextWindowTokens,
        int configuredMaxOutput)
    {
        var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();
        var effective = ApplyOutputBudget(options, list, contextWindowTokens, configuredMaxOutput, out var estimated);

        string? modelId = null;
        long actualInput = 0;

        await foreach (var update in innerClient.GetStreamingResponseAsync(list, effective, ct))
        {
            if (!string.IsNullOrEmpty(update.ModelId)) modelId = update.ModelId;

            // 流式 usage 的正确载体是 Contents 里的 UsageContent(与 UsageMiddleware 同口径);
            // 只取最后一份非零输入量——DeepSeek 会分帧回传**累计**用量.
            var usage = update.Contents.OfType<UsageContent>().FirstOrDefault()?.Details;
            var inputNow = usage?.InputTokenCount ?? 0;
            if (inputNow > 0) actualInput = inputNow;

            yield return update;
        }

        TokenEstimator.Observe(modelId, estimated, actualInput);
    }

    /// <summary>
    /// 按剩余窗口压 <c>MaxOutputTokens</c>.返回要下发的 options(没压过就是原对象).
    /// </summary>
    internal static ChatOptions? ApplyOutputBudget(
        ChatOptions? options,
        IReadOnlyList<MEAI.ChatMessage> messages,
        int contextWindowTokens,
        int configuredMaxOutput,
        out int estimatedInputTokens)
    {
        estimatedInputTokens = EstimateRequestTokens(options?.Instructions, messages, options?.Tools);

        var current = options?.MaxOutputTokens is > 0 ? options.MaxOutputTokens.Value : configuredMaxOutput;
        var effective = Core.Models.AiModelLimits.EffectiveMaxOutputTokens(
            current, estimatedInputTokens, contextWindowTokens, out var capped);

        if (!capped || effective == current) return options;

        // ★ 必须克隆:ChatOptions 实例可能在多轮之间被复用(同一个 ChatClientAgentOptions),
        //   原地改会把"这一轮压过"的状态带给后面所有请求.
        var clone = (options ?? new ChatOptions()).Clone();
        clone.MaxOutputTokens = effective;

        LogBudgetCap(current, effective, estimatedInputTokens, contextWindowTokens);
        return clone;
    }

    /// <summary>按请求的真实构成估算输入 token(instructions + 历史 + 工具定义).</summary>
    internal static int EstimateRequestTokens(
        string? instructions,
        IReadOnlyList<MEAI.ChatMessage> messages,
        System.Collections.Generic.IList<AITool>? tools)
    {
        long total = TokenEstimator.Estimate(instructions);

        foreach (var m in messages)
        {
            foreach (var c in m.Contents)
            {
                switch (c)
                {
                    case TextContent tc:
                        total += TokenEstimator.Estimate(tc.Text);
                        break;
                    case FunctionCallContent fc:
                        total += TokenEstimator.Estimate(fc.Name);
                        try { total += TokenEstimator.Estimate(JsonConvert.SerializeObject(fc.Arguments)); }
                        catch { total += 32; }
                        break;
                    case FunctionResultContent fr:
                        total += TokenEstimator.Estimate(fr.Result?.ToString());
                        break;
                    case DataContent:
                        // 图片/二进制:真实成本由端点决定(尺寸相关,几百到一千多不等).
                        // 这里按"中位偏高"计一笔,避免整段被算成 0 而让输出预算虚高.
                        total += 1024;
                        break;
                    default:
                        total += 16;
                        break;
                }
            }
        }

        if (tools is { Count: > 0 })
        {
            foreach (var tool in tools)
            {
                total += TokenEstimator.Estimate(tool.Name) + TokenEstimator.Estimate(tool.Description);

                // schema 用反射取(版本间类型不一致);取不到就少算这一段,绝不影响请求
                try
                {
                    var schema = tool.GetType().GetProperty("JsonSchema")?.GetValue(tool)?.ToString();
                    if (!string.IsNullOrEmpty(schema)) total += TokenEstimator.Estimate(schema);
                }
                catch { }
            }
        }

        return (int)Math.Min(total, int.MaxValue);
    }

    // 压缩日志节流:贴着窗口跑的长会话会连续触发,不节流会把日志刷满
    private static long _lastBudgetLogTicks;

    private static void LogBudgetCap(int before, int after, int estimatedInput, int window)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastBudgetLogTicks);
        if (now - last < 30_000) return;
        if (Interlocked.CompareExchange(ref _lastBudgetLogTicks, now, last) != last) return;

        var text = $"输出上限按剩余窗口压缩：{before} → {after} tok"
                 + $"（估算输入 {estimatedInput} / 窗口 {window}）";

        try
        {
            Core.Helpers.AppLogFiles.AppendLine(
                System.IO.Path.Combine("TokenUsage", $"{DateTime.Now:yyyyMMdd}.log"),
                $"{DateTime.Now:HH:mm:ss} [输出预算] {text}");
        }
        catch { }

        try { LogService.Instance.AddLog("OutputBudget", text, "warn"); } catch { }
    }

    // ── ★★★ 2026-11-17:卡住检测(在**发请求前**扫消息,命中就追加一条系统观测)──────
    //
    // 为什么放在 ChatClient 层而不是工具执行处:这里看到的才是模型下一轮**真正收到**的消息
    // (压缩/剪枝之后的长相).按执行时记账会因为"模型看不到的历史"误判成卡住.
    // 追加的消息只在本请求的副本里,不落历史 —— 下一轮若照旧,检测会重新命中(有次数上限).
    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, Task<ChatResponse>>
        StuckNudgeMiddleware
        => async (messages, options, innerClient, ct) =>
        {
            var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();
            var effective = StuckDetector.Apply(list);
            return await innerClient.GetResponseAsync(effective, options, ct);
        };

    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>
        StuckNudgeStreamingMiddleware
        => (messages, options, innerClient, ct) => StreamWithStuckNudgeAsync(messages, options, innerClient, ct);

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamWithStuckNudgeAsync(
        IEnumerable<MEAI.ChatMessage> messages,
        ChatOptions? options,
        IChatClient innerClient,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();
        var effective = StuckDetector.Apply(list);

        await foreach (var update in innerClient.GetStreamingResponseAsync(effective, options, ct))
            yield return update;
    }

    public static Func<IEnumerable<MEAI.ChatMessage>, ChatOptions?, IChatClient, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>
        UsageStreamingMiddlewareFor(string tag = "Chat")
        // yield 不能出现在 lambda 里——转发到私有异步迭代器方法(EnumeratorCancellation 在那里生效)
        => (messages, options, innerClient, ct) => StreamWithUsageAsync(messages, options, innerClient, ct, tag);

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamWithUsageAsync(
        IEnumerable<MEAI.ChatMessage> messages,
        ChatOptions? options,
        IChatClient innerClient,
        [EnumeratorCancellation] CancellationToken ct,
        string tag = "Chat")
    {
        string modelId = "unknown";
        UsageDetails? finalUsage = null;
        CacheUsage finalFrameCache = CacheUsage.None;   // 只认与最终 usage 同一帧的缓存字段
        object? finalFrameRaw = null;

        // ★ 2026-11-16:与 UsageMiddlewareFor 同理,只物化一次(下发的就是这一份 list)
        var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();
        var measured = TryMeasureRequest(list, options);

        // ★★★ 2026-11-14:DeepSeek-V4-Flash 实测"一次请求分 31 帧回传**累计** usage"
        //   (In 恒为 9197,Out 从 1 递增到 50,中间还夹一帧全 0).
        //   旧实现每帧 Record 一次 ⇒ 同一次请求的 9197 输入被重复累加 31 次
        //   (旧日志刷屏的真因,也是按 run 汇总会虚高到几十万的根因).
        //   这里只在 finally 里按"一次模型请求 = 一条记录"提交最终帧.
        //   try/finally 而非流末提交:用户点停止,消费方提前 break 时,
        //   async iterator 被 Dispose 也会走 finally,已产生的用量不丢.
        try
        {
            await foreach (var update in innerClient.GetStreamingResponseAsync(list, options, ct))
            {
                if (!string.IsNullOrEmpty(update.ModelId)) modelId = update.ModelId;

                // ★ 2026-10-20:流式 usage 的**正确**载体是 Contents 里的 UsageContent ——
                //   M.E.AI 10.x 的 ChatResponseUpdate 没有 Usage 属性;旧实现查
                //   AdditionalProperties["Usage"] 永远查不到 → 流式 token 从不记录
                //   (用户报"流式下的 token 消耗可以统计吗"的根因).
                var usageContent = update.Contents.OfType<UsageContent>().FirstOrDefault();
                var usage = usageContent?.Details;

                // 兼容路径:个别客户端把 UsageDetails 塞 AdditionalProperties
                usage ??= update.AdditionalProperties != null &&
                         update.AdditionalProperties.TryGetValue("Usage", out object? legacyObj) &&
                         legacyObj is UsageDetails legacy
                    ? legacy
                    : null;

                finalUsage = PickFinalUsage(finalUsage, usage);

                // ★ 2026-11-14:DeepSeek 的 prompt_cache_hit_tokens 不会进 UsageDetails
                //   (M.E.AI.OpenAI 的 FromOpenAIUsage 只映射强类型字段),只可能留在底层
                //   ChatTokenUsage 的 SerializedAdditionalRawData ⇒ 逐帧探原始对象.
                // ★ 2026-11-15:缓存字段必须与最终 usage **同一帧**.旧实现只取第一帧,
                //   与 PickFinalUsage 挑出的最终帧混搭 ⇒ In 是最终帧,cached_tokens 是早先帧.
                //   最终帧没上报就是"未上报",绝不拿早先帧的值冒充(那才是假命中的温床).
                if (usage != null && ReferenceEquals(finalUsage, usage))
                {
                    finalFrameRaw = usageContent?.RawRepresentation ?? update.RawRepresentation;
                    finalFrameCache = ReadCacheUsage(usage, finalFrameRaw);
                }

                yield return update;
            }
        }
        finally
        {
            if (finalUsage != null)
            {
                Record(finalUsage, modelId, "Streaming", tag, measured?.Describe() ?? "n/a", finalFrameRaw, finalFrameCache);
                if (measured is { } shape)
                    AgentRequestLog.Observe(shape, modelId, true, finalUsage, finalFrameCache, tag);
            }
        }
    }

    /// <summary>
    /// 从一次流式请求的多个 usage 帧里取最终值(2026-11-14).
    /// 主流端点是"累计口径":每帧给到目前为止的总量,最后一帧即最终值;
    /// 全 0 帧(有的端点会补一帧空 usage)跳过;若出现回落,保守取总量更大的那帧.
    /// ★ 不支持"每帧增量"口径(实测端点未见);真遇到时总量会被低估而不是虚高.
    /// </summary>
    internal static UsageDetails? PickFinalUsage(UsageDetails? current, UsageDetails? next)
    {
        if (next == null) return current;
        long ni = next.InputTokenCount ?? 0, no = next.OutputTokenCount ?? 0;
        if (ni + no == 0) return current;             // 空帧不覆盖有效值
        if (current == null) return next;
        long ci = current.InputTokenCount ?? 0, co = current.OutputTokenCount ?? 0;
        return ni + no >= ci + co ? next : current;
    }

    /// <summary>
    /// 请求构成(只落文件,回答"为什么一次输入就 9000+ token").
    /// 量不出来时返回 <c>n/a</c>(历史行为:观测失败绝不能挡住模型调用).
    /// </summary>
    internal static string DescribeRequestShape(IEnumerable<MEAI.ChatMessage> messages, ChatOptions? options)
        => TryMeasureRequest(messages, options)?.Describe() ?? "n/a";

    /// <summary>
    /// <see cref="MeasureRequest"/> 的守门版:**任何异常都退化成"没量到"**.
    /// 它跑在每一次模型请求的路径上,量构成是旁路观测,绝不能因为一次反射失败
    /// 或一个只读集合的怪实现就让用户发不出消息.
    /// </summary>
    internal static RequestShape? TryMeasureRequest(IEnumerable<MEAI.ChatMessage> messages, ChatOptions? options)
    {
        try { return MeasureRequest(messages, options); }
        catch { return null; }
    }

    /// <summary>
    /// ★★★ 2026-11-16(P0,`turn/request`):一次把"人看的形状"和"机器比对的指纹"都量出来.
    ///
    /// <para>为什么不分成两个函数各扫一遍:工具 schema 要靠反射取(版本间类型不一致,只能
    /// <c>GetProperty("JsonSchema")</c>),历史正文要逐条拼接.各扫一遍等于把每次模型请求的
    /// 固定开销翻倍,而这个函数正跑在**每一次**请求的路径上.</para>
    ///
    /// <para>三个指纹各自的含义(相等即那一段没变):
    /// <c>InstrHash</c> 系统提示｜<c>ToolSchemaHash</c> 工具名+描述+schema+顺序｜
    /// <c>MsgHash</c> 历史逐条 role+正文.<b>前缀缓存命中与否,就是它们三个是否都与上次相同.</b></para>
    ///
    /// <para>分隔符是刻意的:不带分隔时"A 段 B 段"和"AB 段"会撞哈希,而前缀缓存的判据
    /// 恰恰是逐字节——哈希能撞,字节不会撞,那样记下来的"没变"就是假绿.</para>
    /// </summary>
    internal static RequestShape MeasureRequest(IEnumerable<MEAI.ChatMessage> messages, ChatOptions? options)
    {
        var list = messages as IReadOnlyList<MEAI.ChatMessage> ?? messages.ToList();

        var instructions = options?.Instructions ?? "";
        var toolNames = new List<string>();
        long toolChars = 0;

        using var toolHash = System.Security.Cryptography.IncrementalHash
            .CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);

        if (options?.Tools is { Count: > 0 } tools)
        {
            foreach (var tool in tools)
            {
                var name = tool.Name ?? "";
                var description = tool.Description ?? "";
                toolNames.Add(name);
                toolChars += name.Length + description.Length;

                toolHash.AppendData(System.Text.Encoding.UTF8.GetBytes(name));
                toolHash.AppendData([0x1e]);
                toolHash.AppendData(System.Text.Encoding.UTF8.GetBytes(description));
                toolHash.AppendData([0x1e]);

                // AIFunction 的 JsonSchema 用反射取:不同 M.E.AI 版本类型不一致,
                // 编译期硬依赖容易断;这里只量长度/取指纹,失败就少算一段,绝不影响请求.
                string? schema = null;
                try { schema = tool.GetType().GetProperty("JsonSchema")?.GetValue(tool)?.ToString(); }
                catch { }

                if (!string.IsNullOrEmpty(schema))
                {
                    toolChars += schema.Length;
                    toolHash.AppendData(System.Text.Encoding.UTF8.GetBytes(schema));
                    toolHash.AppendData([0x1e]);
                }
            }
        }

        long msgChars = 0;
        using var msgHash = System.Security.Cryptography.IncrementalHash
            .CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);

        foreach (var m in list)
        {
            msgHash.AppendData(System.Text.Encoding.UTF8.GetBytes(m.Role.Value ?? ""));

            foreach (var c in m.Contents)
            {
                switch (c)
                {
                    case TextContent tc:
                        msgChars += tc.Text?.Length ?? 0;
                        msgHash.AppendData(System.Text.Encoding.UTF8.GetBytes(tc.Text ?? ""));
                        break;
                    case FunctionCallContent fc:
                        var args = fc.Arguments is null ? "" : JsonConvert.SerializeObject(fc.Arguments);
                        msgChars += args.Length;
                        msgHash.AppendData(System.Text.Encoding.UTF8.GetBytes(fc.Name ?? ""));
                        msgHash.AppendData(System.Text.Encoding.UTF8.GetBytes(args));
                        break;
                    case FunctionResultContent fr:
                        var result = fr.Result?.ToString() ?? "";
                        msgChars += result.Length;
                        msgHash.AppendData(System.Text.Encoding.UTF8.GetBytes(result));
                        break;
                    default:
                        // 其它内容(图片等)只哈希类型名:拿不到字节也要能看出"这一段变了"
                        msgHash.AppendData(System.Text.Encoding.UTF8.GetBytes(c.GetType().Name));
                        break;
                }
            }

            msgHash.AppendData([0x1f]);   // 消息分隔:省掉它"(a,b)"与"(ab,)"同哈希
        }

        return new RequestShape(
            InstructionsChars: instructions.Length,
            InstructionsHash: AgentRequestLog.Hash16(instructions),
            ToolNames: toolNames,
            ToolSchemaHash: AgentRequestLog.Hash16(toolHash.GetHashAndReset()),
            ToolCount: toolNames.Count,
            ToolChars: toolChars,
            MessageCount: list.Count,
            MessageChars: msgChars,
            MessageHash: AgentRequestLog.Hash16(msgHash.GetHashAndReset()));
    }

    /// <summary>
    /// 一次请求的构成快照(人看的 + 机器比对的).
    /// <para><c>Describe()</c> 的输出格式与历史 <c>[构成]</c> 日志行**逐字一致**,
    /// 老日志的对比脚本不能因为这次改动失效.</para>
    /// </summary>
    internal readonly record struct RequestShape(
        int InstructionsChars,
        string InstructionsHash,
        List<string> ToolNames,
        string ToolSchemaHash,
        int ToolCount,
        long ToolChars,
        int MessageCount,
        long MessageChars,
        string MessageHash)
    {
        public string Describe()
            => $"instr={InstructionsChars}字(≈{Core.Models.AiModelLimits.EstimateTokens(InstructionsChars)}tok) " +
               $"tools={ToolCount}个/{ToolChars}字(≈{Core.Models.AiModelLimits.EstimateTokens((int)Math.Min(ToolChars, int.MaxValue))}tok) " +
               $"msgs={MessageCount}条/{MessageChars}字(≈{Core.Models.AiModelLimits.EstimateTokens((int)Math.Min(MessageChars, int.MaxValue))}tok)";
    }

    // ── 2026-11-14:DeepSeek 上下文硬盘缓存命中观测 ───────────────────────────
    // 背景:官方按"缓存命中 / 未命中"分别计价,命中部分便宜得多;但 M.E.AI.OpenAI 的
    // FromOpenAIUsage 只映射强类型字段(cached_tokens 走 InputTokenDetails),DeepSeek
    // 顶层的 prompt_cache_hit_tokens 属于未知字段,只会留在底层 ChatTokenUsage 的
    // SerializedAdditionalRawData 里.所以这里三层读取:原生 → AdditionalCounts → 原始对象.
    // ★★★ 命中 token 已计入 InputTokenCount:只标注"其中命中多少",绝不相加.
    // ★★★ 端点"没上报"与"上报 0"是两件事:CacheUsage.Reported 专门区分.

    /// <summary>一次模型请求的缓存命中结果.</summary>
    internal readonly record struct CacheUsage(long Hit, bool Reported, string Source)
    {
        public static CacheUsage None => new(0, false, "");

        // ★ 2026-11-15:官方账单缓存列为 0,按全价计费,而端点自报非 0 ⇒
        //   这里只写"端点自报 / 其余",不再写成"命中 / 未命中"这种计费结论.
        public string Describe(long input) => Reported
            ? $"端点自报 cached_tokens {Hit:N0} / 其余 {Math.Max(0, input - Hit):N0}" +
              $"（来源 {Source}，已含在「入」内，账单口径以官方为准）"
            : "端点未上报（UsageDetails 与原始 usage 均无缓存字段）";
    }

    private static readonly string[] RawDictionaryProps =
        ["SerializedAdditionalRawData", "Patch", "AdditionalCounts", "RawData", "AdditionalProperties"];

    private const BindingFlags RawMemberFlags =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>从 UsageDetails 或底层 SDK 原始对象里读"命中缓存的输入 token".</summary>
    internal static CacheUsage ReadCacheUsage(UsageDetails? usage, object? raw = null)
    {
        try
        {
            // ① M.E.AI 原生字段(OpenAI 系:prompt_tokens_details.cached_tokens)
            if (usage?.CachedInputTokenCount is long native)
                return new CacheUsage(Math.Max(0, native), true, "CachedInputTokenCount");

            // ② AdditionalCounts:部分 Provider / 中间件会透传原始 usage 键
            if (usage?.AdditionalCounts != null)
            {
                foreach (var kv in usage.AdditionalCounts)
                {
                    if (!IsCacheHitKey(kv.Key) || !TryLongFrom(kv.Value, out var hit)) continue;
                    return new CacheUsage(Math.Max(0, hit), true, $"AdditionalCounts.{kv.Key}");
                }
            }

            // ③ 底层 SDK 原始对象(DeepSeek 的 prompt_cache_hit_tokens 只可能在这里)
            var rawHit = ProbeRawCacheTokens(raw, 0);
            return rawHit.HasValue
                ? new CacheUsage(Math.Max(0, rawHit.Value), true, "原始 usage")
                : CacheUsage.None;
        }
        catch { return CacheUsage.None; }   // 观测失败绝不能影响对话
    }

    private static long? ProbeRawCacheTokens(object? raw, int depth)
    {
        if (raw == null || depth > 2 || raw is string) return null;
        var type = raw.GetType();

        // ① 未知字段字典(System.ClientModel 生成模型把多余 JSON 字段存在这里;
        //    有的版本是属性,有的是字段,两种都读,别猜 SDK 内部形状)
        foreach (var name in RawDictionaryProps)
        {
            var dict = ReadMember(type, name, raw);
            foreach (var (key, value) in EnumeratePairs(dict))
                if (IsCacheHitKey(key) && TryLongFrom(value, out var hit))
                    return Math.Max(0, hit);
        }

        // ② 直接属性 / 字段(个别 SDK 版本把缓存字段做成强类型成员)
        foreach (var name in type.GetProperties(RawMemberFlags)
                     .Where(p => p.GetIndexParameters().Length == 0)
                     .Select(p => p.Name)
                     .Concat(type.GetFields(RawMemberFlags).Select(f => f.Name)))
        {
            if (!IsCacheHitKey(name)) continue;
            if (TryLongFrom(ReadMember(type, name, raw), out var hit)) return Math.Max(0, hit);
        }

        // ③ 兜底:把 usage 对象序列化成 JSON 后找键(只在 TokenUsage 形状的窄对象上做,
        //    避免整帧 SSE 的开销).生成模型会把未知字段回写进 JSON.
        if (type.Name.Contains("TokenUsage", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var json in SerializeCandidates(raw))
            {
                var m = Regex.Match(json, "\"[^\"]*cache_hit[^\"]*\"\\s*:\\s*\"?(\\d+)", RegexOptions.IgnoreCase);
                if (m.Success && long.TryParse(m.Groups[1].Value, out var hit)) return hit;
            }
        }

        // ④ 沿 Usage / RawRepresentation 往下探(StreamingChatCompletionUpdate → Usage → ChatTokenUsage)
        foreach (var name in new[] { "Usage", "RawRepresentation" })
        {
            var next = ReadMember(type, name, raw);
            var found = ProbeRawCacheTokens(next, depth + 1);
            if (found.HasValue) return found;
        }
        return null;
    }

    private static PropertyInfo? SafeProp(Type type, string name)
    {
        try { return type.GetProperty(name, RawMemberFlags); }
        catch { return null; }
    }

    /// <summary>属性优先,字段兜底;任何 getter 抛错都只当"这个成员不存在".</summary>
    private static object? ReadMember(Type type, string name, object instance)
    {
        try
        {
            var prop = SafeProp(type, name);
            if (prop != null) return prop.GetValue(instance);
            return type.GetField(name, RawMemberFlags)?.GetValue(instance);
        }
        catch { return null; }
    }

    private static IEnumerable<string> SerializeCandidates(object raw)
    {
        var result = new List<string>();   // ★ yield 不能放在带 catch 的 try 里(CS1626)
        try { result.Add(JsonConvert.SerializeObject(raw)); }
        catch { }

        // System.ClientModel 生成模型实现 IJsonModel / IPersistableModel:ModelReaderWriter.Write
        // 会把 SerializedAdditionalRawData 一起写回,是拿 DeepSeek 顶层未知字段的最后一道口子.
        try
        {
            var mrw = Type.GetType("System.ClientModel.Primitives.ModelReaderWriter, System.ClientModel");
            var optionsType = Type.GetType("System.ClientModel.Primitives.ModelReaderWriterOptions, System.ClientModel");
            var write = mrw?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "Write" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2);
            var jsonOptions = optionsType?.GetProperty("Json", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (write != null && jsonOptions != null)
            {
                var data = write.MakeGenericMethod(raw.GetType()).Invoke(null, [raw, jsonOptions]);
                var text = data?.ToString();
                if (!string.IsNullOrEmpty(text)) result.Add(text);
            }
        }
        catch { }
        return result;
    }

    private static IEnumerable<(string Key, object? Value)> EnumeratePairs(object? dict)
    {
        if (dict == null) yield break;
        if (dict is System.Collections.IDictionary id)
        {
            foreach (System.Collections.DictionaryEntry e in id)
                yield return (e.Key?.ToString() ?? "", e.Value);
            yield break;
        }
        if (dict is not System.Collections.IEnumerable en) yield break;
        foreach (var item in en)
        {
            if (item == null) continue;
            var kp = SafeProp(item.GetType(), "Key");
            var vp = SafeProp(item.GetType(), "Value");
            if (kp == null || vp == null) continue;
            object? key, value;
            try { key = kp.GetValue(item); value = vp.GetValue(item); } catch { continue; }
            yield return (key?.ToString() ?? "", value);
        }
    }

    /// <summary>只认"命中"键;cache_miss 必须排除,否则会把未命中当成命中.</summary>
    internal static bool IsCacheHitKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        if (key.Contains("miss", StringComparison.OrdinalIgnoreCase)) return false;
        return key.Contains("cache_hit", StringComparison.OrdinalIgnoreCase)
            || key.Contains("cachehit", StringComparison.OrdinalIgnoreCase)
            || key.Contains("cache_read", StringComparison.OrdinalIgnoreCase)
            || key.Contains("cached_tokens", StringComparison.OrdinalIgnoreCase)
            || key.Contains("CachedInputTokenCount", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryLongFrom(object? value, out long result)
    {
        result = 0;
        if (value == null) return false;
        if (value is long l) { result = l; return true; }
        if (value is int i) { result = i; return true; }
        if (value is double d) { result = (long)d; return true; }
        string? text;
        try { text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture); }
        catch { return false; }
        if (string.IsNullOrEmpty(text)) return false;
        var m = Regex.Match(text, @"\d{1,18}");
        return m.Success && long.TryParse(m.Value, out result);
    }

    private static void Record(UsageDetails? usage, string model, string type, string tag,
        string? shape = null, object? raw = null, CacheUsage? resolvedCache = null)
    {
        if (usage == null) return;

        long input = usage.InputTokenCount ?? 0;
        long output = usage.OutputTokenCount ?? 0;
        var cache = resolvedCache ?? ReadCacheUsage(usage, raw);

        // ★ 2026-11-15:端点自报 cached_tokens 与官方账单对不上(13,824 vs 0).
        //   把底层 usage 原始 JSON 单独落盘,下一轮可直接逐字段核对,不再靠猜.
        DumpRawUsage(model, input, output, cache, raw);

        // 结构化计量(2026-11-05):累加到当前 run 的 TokenMeter;无 run 时是 no-op
        TokenMeter.Add(input, output, model, tag, cache.Reported ? cache.Hit : null);

        // ★★★ 2026-11-15(移植 pi 的前缀缓存经济学):每轮都付,且 UI 完全看不见的那笔钱
        //   —— 前缀缓存未命中.只记录不决策的话,问题只能靠月底账单发现.
        CacheChurnDetector.Observe(model, tag, input, cache.Hit, cache.Reported);

        // 逐次明细只落文件(AppLogFiles 内部全包异常,绝不影响模型流).
        // UI 日志由 ReportUsageSummary 在 run 结束时打唯一一条.
        Core.Helpers.AppLogFiles.AppendLine(
            Path.Combine("TokenUsage", $"{DateTime.Now:yyyyMMdd}.log"),
            $"{DateTime.Now:HH:mm:ss} [{type}][{tag}] Model: {model} | [Token] | In: {input} | Out: {output} | Total: {input + output}" +
            (string.IsNullOrEmpty(shape) ? "" : $" | [构成] {shape}") +
            $" | [缓存] {cache.Describe(input)}");
    }

    /// <summary>
    /// 把端点返回的底层 usage 原始 JSON 落盘(2026-11-15).
    /// <para>用途:官方账单"缓存Token数=0"而端点自报 cached_tokens≠0 时,逐字段核对
    /// <c>prompt_tokens_details.cached_tokens</c> / <c>prompt_cache_hit_tokens</c> 到底谁在填,填了多少.
    /// 只取 usage 窄对象(沿 Usage / RawRepresentation 下探),不写整帧 SSE;全包异常,截断长度.</para>
    /// </summary>
    private static void DumpRawUsage(string model, long input, long output, CacheUsage cache, object? raw)
    {
        try
        {
            object? target = raw;
            for (int i = 0; i < 2 && target != null; i++)
            {
                var t = target.GetType();
                if (t.Name.Contains("TokenUsage", StringComparison.OrdinalIgnoreCase)) break;
                var next = ReadMember(t, "Usage", target) ?? ReadMember(t, "RawRepresentation", target);
                if (next == null || ReferenceEquals(next, target)) break;
                target = next;
            }

            // 生成模型用 Newtonsoft 常会序列化成 "{}"(属性是显式接口实现),
            // 所以不能取第一个候选:优先带 cache 字段的,其次最长的那份 JSON.
            var json = target == null ? "" : (SerializeCandidates(target)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .OrderByDescending(s => (s.Contains("cache", StringComparison.OrdinalIgnoreCase) ? 1_000_000 : 0) + s.Length)
                .FirstOrDefault() ?? "");
            if (json.Length > 1500) json = json[..1500] + "…";
            json = json.Replace("\r", " ").Replace("\n", " ");

            Core.Helpers.AppLogFiles.AppendLine(
                Path.Combine("TokenUsage", $"raw-usage-{DateTime.Now:yyyyMMdd}.log"),
                $"{DateTime.Now:HH:mm:ss} {model} | In {input} / Out {output} | {cache.Describe(input)}" +
                $" | raw: {(target == null ? "<null>" : json)}");
        }
        catch { /* 观测失败绝不能影响模型流 */ }
    }

    /// <summary>
    /// run 结束时唯一一条 UI 用量日志(2026-11-14).逐次明细已改为只落文件,
    /// 这里输出的是整次用户请求的总账(含 Chat / Memory / Compaction 全部来源).
    /// </summary>
    internal static void ReportUsageSummary(TokenUsageSummary summary)
    {
        if (summary.IsEmpty) return;   // 没有模型请求(取消 / 预算耗尽早退)不刷零
        LogService.Instance.AddLog("UsageMiddleware", $"[Token 汇总] {summary.Format()}", "notice");
    }




    //非流式
    public static async Task<AgentResponse> LogMiddleware(
        IEnumerable<MEAI.ChatMessage> messages,
        AgentSession? session,
        AgentRunOptions? options,
        AIAgent innerAgent,
        CancellationToken cancellationToken)
    {

        foreach (var msg in messages)
        {
            LogService.Instance.AddLog("LogMiddleware", $"[{msg.Role} 消息] : {msg.Text}", "debug");
        }

        // 执行后续管道
        var response = await innerAgent.RunAsync(messages, session, options, cancellationToken);

        // 3. 记录输出消息
        if (response.Text != null)
        {
            LogService.Instance.AddLog("LogMiddleware", $"[AI 消息]: {response.Text}", "notice");
        }

        return response;
    }

    // 流式
    public static async IAsyncEnumerable<AgentResponseUpdate> LogStreamingMiddleware(
        IEnumerable<MEAI.ChatMessage> messages,
        AgentSession? session,
        AgentRunOptions? options,
        AIAgent innerAgent,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // 如果需要记录日志,在这里加,不要缓冲
        //_logService.AddLog("Agent", "Streaming started", "info");

        await foreach (var update in innerAgent.RunStreamingAsync(messages, session, options, ct))
        {
            yield return update;
        }

        //_logService.AddLog("Agent", "Streaming completed", "info");
    }


    // This middleware redacts PII information from input and output messages.

}

