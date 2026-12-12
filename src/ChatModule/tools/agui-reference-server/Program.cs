using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hosting.AGUI.AspNetCore;
using Microsoft.Extensions.AI;

// 对照服务：用**官方** MapAGUIServer 暴露一个 AG-UI 端点，行为尽量贴近我们的 /v1/ag-ui。
//
// 目的只有一个：判断"resume 卡住"是**我们服务端独有**的 bug，还是 AG-UI 协议/官方 SDK 的通用行为。
// 所以模型用 stub（不依赖网络、结果确定），只保留两件事：
//   1. 普通消息 → 直接回文本；
//   2. 含 whoami 的消息 → 发起一次工具调用，工具被 ToolApprovalAgent 包成审批 → interrupt。
//
// 跑法：dotnet run --urls http://127.0.0.1:5350

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAGUIServer();

var app = builder.Build();

AIAgent inner = new StubChatClient().AsAIAgent(
    name: "ReferenceAgent",
    instructions: "对照服务：只用于验证 AG-UI interrupt/resume 语义。",
    tools:
    [
        // ★ 必须包成 ApprovalRequiredAIFunction 才会产生审批请求：
        //   光有 ToolApprovalAgent 不够 —— 它只对"标记为需要审批"的工具生效。
        new ApprovalRequiredAIFunction(AIFunctionFactory.Create(
            (string cmd) => $"executed: {cmd}",
            name: "RunShellCommand",
            description: "在本地执行一条 shell 命令。")),
    ]);

// 所有工具调用都走审批（没有 AutoApprovalRules）—— 这正是我们要复现的 interrupt 场景。
AIAgent agent = new ToolApprovalAgent(inner);

app.MapAGUIServer("/v1/ag-ui", agent);
app.MapGet("/healthz", () => Results.Ok(new { ok = true }));
app.Run();

/// <summary>
/// 最小 IChatClient：按最后一条用户消息决定"回文本"还是"调工具"。
/// 不接真实模型 —— 对照实验要的是**确定性**，不是智能。
/// </summary>
internal sealed class StubChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(BuildResponse(messages));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = BuildResponse(messages);
        foreach (var msg in response.Messages)
        {
            foreach (var content in msg.Contents)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
                await Task.Yield();
            }
        }
    }

    private static ChatResponse BuildResponse(IEnumerable<ChatMessage> messages)
    {
        var list = messages.ToList();
        var lastUser = list.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
        bool hasToolResult = list.Any(m => m.Role == ChatRole.Tool);

        // 工具执行完 → 给一句结论，让 run 自然结束
        if (hasToolResult)
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "工具已执行完毕。"));

        // 触发审批：只有这种消息才调工具
        if (lastUser.Contains("whoami", StringComparison.OrdinalIgnoreCase))
        {
            var call = new FunctionCallContent(
                "call-" + Guid.NewGuid().ToString("N")[..8],
                "RunShellCommand",
                new Dictionary<string, object?> { ["cmd"] = "whoami" });
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]));
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, "好"));
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}
