namespace Core.Interfaces;

public sealed record FlowAutomationResult(bool Success, string Message, string? Value = null)
{
    public static FlowAutomationResult Ok(string message, string? value = null) => new(true, message, value);
    public static FlowAutomationResult Fail(string message) => new(false, message);
}

public sealed record FlowCookie(
    string Name,
    string Value,
    string? Domain = null,
    string Path = "/",
    bool Secure = false,
    bool HttpOnly = false,
    DateTime? Expires = null);

/// <summary>
/// 流程引擎使用的浏览器能力抽象。实现放在 Agent/TestModule，避免 Tools 直接依赖 Playwright。
/// </summary>
public interface IFlowAutomation
{
    bool IsAvailable { get; }
    string CurrentUrl { get; }

    Task<FlowAutomationResult> EnsureReadyAsync(string browserType, CancellationToken ct);
    Task<FlowAutomationResult> NavigateAsync(string url, CancellationToken ct);
    Task<FlowAutomationResult> FindElementAsync(string selector, int timeoutMs, CancellationToken ct);
    Task<FlowAutomationResult> ClickAsync(string selector, CancellationToken ct);
    Task<FlowAutomationResult> InputAsync(string selector, string value, CancellationToken ct);
    Task<FlowAutomationResult> SelectAsync(string selector, string value, CancellationToken ct);
    Task<FlowAutomationResult> UploadAsync(string selector, string filePath, CancellationToken ct);
    Task<FlowAutomationResult> WaitForElementAsync(string selector, int timeoutMs, CancellationToken ct);
    Task<FlowAutomationResult> ScrollAsync(string selector, string direction, int amount, CancellationToken ct);
    Task<FlowAutomationResult> GetTextAsync(string selector, CancellationToken ct);
    Task<FlowAutomationResult> GetAttributeAsync(string selector, string attribute, CancellationToken ct);
    Task<FlowAutomationResult> ScreenshotAsync(string path, CancellationToken ct);
    Task<FlowAutomationResult> SwitchFrameAsync(string target, bool byUrl, CancellationToken ct);
    Task<FlowAutomationResult> SwitchToMainFrameAsync(CancellationToken ct);
    Task<FlowAutomationResult> SetAuthAsync(
        string? token,
        IReadOnlyList<FlowCookie> cookies,
        string baseUrl,
        CancellationToken ct);
    Task CloseAsync(CancellationToken ct);
}

/// <summary>C# 脚本节点执行器（Roslyn 实现位于 Agent 项目）。</summary>
public interface IFlowScriptRunner
{
    Task<string> ExecuteAsync(
        string code,
        IDictionary<string, object> variables,
        CancellationToken ct);
}
