using Microsoft.Extensions.AI;

namespace Agent.Middlewares;

/// <summary>
/// ★ 2026-10-24：GLM 端点兼容中间件（IChatClient 装饰器）。
///
/// 背景（用户两次报障 + 框架级复现实锤）：激活模型 GLM-5.3 @ open.bigmodel.cn/api/coding/paas/v4，
/// 该端点对 messages 有两条产品链路会撞上的硬校验（curl 实证）：
///   ① **无 user 角色消息 → 400 code 1214「messages 参数非法」**。
///      触发路径：CompactionProvider 的 SummarizationCompactionStrategy 在工具循环内总结旧组时，
///      user 组往往在「最近保留组」里，被总结跨度全是 assistant(tool_calls)+tool 组
///      ⇒ 总结器请求 [system(prompt), assistant, tool...] 无 user（复现台捕获 72 个，形态与用户实录一致）。
///   ② content 为 list（多模态 text+image_url）→ 400 code 1210「content.type 参数非法」。
///      触发路径：聊天面板粘贴图片 → AgentService.BuildUserMessage 的 TextContent+DataContent。
///
/// 本中间件在请求发出前做两件事（仅对 GLM 端点启用，由调用方传 isGlmEndpoint）：
///   ① 无 user 角色 ⇒ 追加一条合成 user 消息，满足端点最低结构要求；
///   ② 含二进制载荷（DataContent）的消息 ⇒ 把文本/图片展平成纯文本，
///      满足 content.type=text 要求。**工具协议与审批内容的结构原样保留**（见 Sanitize 的 ★★★ 注释）。
///
/// 应用点（AgentFactory.CreateChatAgent）：summarizerChatClient（主修复点）、
/// memoryChatClient、主 chatClient（纵深防御）。
/// </summary>
public static class GlmCompatibilityMiddleware
{
    /// <summary>包装 IChatClient，使其发出的请求满足 GLM 端点的结构要求。</summary>
    public static IChatClient Wrap(IChatClient inner) => new GlmCompatibilityClient(inner);

    /// <summary>
    /// 清洗入口（测试用）：与装饰器内部走的是**同一份**实现。
    ///
    /// <para>测试不直接引用 <c>GlmCompatibilityClient</c>：它是装饰器实现细节，
    /// 将来换成 builder / <c>.Use()</c> 形态时，测试不该跟着改。门面这一层就是稳定契约。</para>
    /// </summary>
    internal static List<ChatMessage> Sanitize(IEnumerable<ChatMessage> messages)
        => GlmCompatibilityClient.Sanitize(messages);
}

/// <summary>装饰器实现：转发前清洗 messages 结构。</summary>
internal sealed class GlmCompatibilityClient : IChatClient
{
    private readonly IChatClient _inner;

    public GlmCompatibilityClient(IChatClient inner) => _inner = inner;

    public void Dispose() => _inner.Dispose();

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => _inner.GetResponseAsync(Sanitize(messages), options, cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in _inner.GetStreamingResponseAsync(Sanitize(messages), options, cancellationToken))
            yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(GlmCompatibilityClient) ? this : _inner.GetService(serviceType, serviceKey);

    /// <summary>
    /// 清洗 messages：① 无 user 角色 ⇒ 注入合成 user；② 多模态 list content ⇒ 展平为纯文本。
    /// 幂等：已合规的请求原样返回（零拷贝判断）。
    /// </summary>
    internal static List<ChatMessage> Sanitize(IEnumerable<ChatMessage> messages)
    {
        var list = messages.ToList();
        bool changed = false;

        // ① 无 user 角色 ⇒ 注入合成 user（GLM 400/1214 的结构性规避）
        if (!list.Any(m => m.Role == ChatRole.User))
        {
            list.Add(new ChatMessage(ChatRole.User,
                "（系统注入）请基于以上对话内容继续处理并输出结果。"));
            changed = true;
        }

        // ② 多 content 的消息 ⇒ 按「有没有工具协议」分两种处理（GLM 400/1210 的结构性规避）
        //
        // ★★★ 2026-11-15（P0）：旧实现把**所有**多 content 消息压成一个字符串，
        //   非 Text/Data 的走 `default: c.ToString()`。而这两种最常见的形态都是多 content：
        //     ① assistant(文字 + FunctionCallContent) —— 模型说"我先看看"再调工具；
        //     ② 审批往返的 user 消息（Text + ToolApprovalResponseContent）。
        //   ⇒ FunctionCallContent / FunctionResultContent / 审批内容被抹成调试串，
        //   GLM 收到的请求里 tool_calls 结构整段消失（表现为「不再 400，但模型不干活」）。
        //
        //   修法要**保住旧行为**（多文本仍合并，这是 1210 的规避手段），只把工具协议摘出来：
        //     · 含工具调用/结果/审批 ⇒ 结构必须原样保留；只有同时含二进制时才顺带把文本合并；
        //     · 不含结构化内容（纯文本 / 文本+图片）⇒ 维持旧的「合并成一条」行为，风险与改动前一致。
        for (int i = 0; i < list.Count; i++)
        {
            var m = list[i];

            var hasBinary = m.Contents.Any(c => c is DataContent);
            var hasStructural = m.Contents.Any(c => c is FunctionCallContent or FunctionResultContent
                                                      or ToolApprovalRequestContent or ToolApprovalResponseContent);

            // 单 content 的纯文本消息：本来就不必动
            if (m.Contents.Count <= 1 && !hasBinary) continue;

            // 有工具协议、又没有二进制 ⇒ 一个字节都不动（这正是 P0 的修复点）
            if (hasStructural && !hasBinary) continue;

            var text = new System.Text.StringBuilder();
            var structural = new List<AIContent>(m.Contents.Count);

            foreach (var c in m.Contents)
            {
                switch (c)
                {
                    case TextContent t:
                        text.Append(t.Text);
                        break;

                    case DataContent:
                        text.Append("[图片内容已省略：当前模型（GLM）不支持图片输入，请用文字描述]");
                        break;

                    // 工具协议与审批：结构必须保留，压成字符串等于丢调用
                    case FunctionCallContent:
                    case FunctionResultContent:
                    case ToolApprovalRequestContent:
                    case ToolApprovalResponseContent:
                        structural.Add(c);
                        break;

                    // 纯文本路径维持旧行为：未知 AIContent 退化成字符串
                    default:
                        if (hasStructural) structural.Add(c);
                        else text.Append(c.ToString());
                        break;
                }
            }

            if (!hasStructural && structural.Count == 0)
            {
                // 纯文本 / 文本+图片：合并成一条字符串（与改动前完全一致）
                list[i] = new ChatMessage(m.Role, text.ToString());
            }
            else
            {
                var rebuilt = new List<AIContent>(structural.Count + 1);
                if (text.Length > 0) rebuilt.Add(new TextContent(text.ToString()));
                rebuilt.AddRange(structural);
                list[i] = new ChatMessage(m.Role, rebuilt) { AuthorName = m.AuthorName, MessageId = m.MessageId };
            }

            changed = true;
        }

        // 返回清洗后的列表（list 本身是拷贝，原 messages 不被改动）
        return list;
    }
}
