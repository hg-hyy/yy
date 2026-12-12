using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Agent.Web;

/// <summary>AG-UI <c>RunAgentInput.tools[]</c> 的一项：<c>{name, description, parameters(JSON Schema)}</c>。</summary>
public sealed record AgUiToolSpec(string Name, string? Description, JsonElement? Parameters);

/// <summary>
/// AG-UI <c>messages[]</c> 里的一条<b>工具结果</b>（<c>role:"tool"</c>，2026-12-01）。
///
/// <para>规范要求 <c>{id, role:"tool", content, toolCallId}</c>，可选 <c>error</c>。
/// 这是"前端工具"闭环的后半段：上一轮我们发 <c>RUN_FINISHED{outcome:{type:"success",
/// pendingToolCallIds}}</c> 告诉客户端"该你执行了"，客户端执行完把结果塞回 <c>messages</c>，
/// 服务端在这里读出来注入本轮输入 —— 模型才真正看到执行结果。</para>
/// </summary>
public sealed record AgUiToolResult(string CallId, string Content, string? Error);

/// <summary>
/// 客户端提供的"前端工具"（2026-12-01，AG-UI <c>tools[]</c>）。
///
/// <para><b>它不由我们执行</b>：模型调用时，这里只做两件事 ——</para>
/// <list type="number">
/// <item>把这次调用登记进 <c>pendingToolCallIds</c>；</item>
/// <item>回一条明确的"该工具由客户端执行"的提示，让模型据此收口，不要原地重试。</item>
/// </list>
///
/// <para>本轮结束时服务端发 <c>RUN_FINISHED{outcome:{type:"success", pendingToolCallIds:[…]}}</c>
/// —— 这是 AG-UI 规范给"前端工具"留的标准位置（"A completed run may still have left
/// frontend tool calls for the application to answer"）。客户端执行完，把结果作为
/// <c>role:"tool"</c> 的消息放进下一轮 <c>messages[]</c>。</para>
///
/// <para><b>闭环（2026-12-01 补齐）</b>：客户端执行完后把结果作为 <c>role:"tool"</c> 的消息放回
/// <c>messages[]</c>，服务端用 <c>AgUiRequest.ParseToolResults</c> 取出来、拼成带边界的
/// "工具执行结果"块注入本轮输入（见 <see cref="AgUiToolResult"/>）。</para>
///
/// <para><b>★ 为什么注入成 user 文本而不是真正的 <c>ChatRole.Tool</c></b>：MEAI 的
/// <c>FunctionInvokingChatClient</c> 在库内部就替这条工具调用写好了结果消息（我们回的那句
/// "由客户端执行"），并配上 Provider 生成的 CallId。再插一条同 CallId 的 tool 消息就是
/// **重复结果**，OpenAI 兼容端点会直接 400；而拿不到 Provider 那个 CallId 也无法自己拼
/// 一对 assistant(tool_calls)+tool。所以我们把真实结果作为带明确边界的输入交给模型，
/// 并在块里声明"以此为准，不要重复调用" —— 语义正确、协议安全。</para>
/// </summary>
internal sealed class FrontendToolFunction : AIFunction
{
    private static readonly JsonElement EmptyObjectSchema = JsonDocument
        .Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

    private readonly JsonElement _schema;
    private readonly Action<string> _record;

    public FrontendToolFunction(AgUiToolSpec spec, Action<string> record)
    {
        Name = spec.Name;
        Description = string.IsNullOrWhiteSpace(spec.Description)
            ? $"客户端提供的工具「{spec.Name}」（由前端执行，服务端不实现）。"
            : spec.Description!;
        _schema = spec.Parameters is { } p && p.ValueKind == JsonValueKind.Object
            ? p.Clone()
            : EmptyObjectSchema;
        _record = record;
    }

    public override string Name { get; }

    // ★ 2026-12-01 审计：基类这一项是 string（非可空），写成 string? 会 CS8764。
    //   两个分支都给了兜底文案，逻辑上本来就不会是 null。
    public override string Description { get; }

    public override JsonElement JsonSchema => _schema;

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken ct)
    {
        string id = "ft-" + Name + "-" + Guid.NewGuid().ToString("N")[..8];
        _record(id);

        // 参数只取键名，不回显值：前端参数可能含用户输入，没必要进模型上下文再存一遍。
        string argNames = arguments is null || arguments.Count == 0
            ? "（无参数）"
            : "（参数：" + string.Join("、", arguments.Keys) + "）";

        return new ValueTask<object?>(
            $"[前端工具 {Name} 已登记{argNames}。该工具由客户端执行，本轮拿不到结果。"
            + $"请直接告诉用户「已请求执行 {Name}」并结束本次回答，不要重复调用同一工具。]");
    }
}
