using Core.Models;

namespace Core.Interfaces;

public interface IPlaywrightCodegenService
{
    /// <summary>启动录制：打开 Inspector，用户录制后返回生成的代码</summary>
    Task<CodegenResult> StartRecordingAsync(string url,string browser, CancellationToken ct);

    /// <summary>解析 Playwright C# 代码 → ToolCall 序列</summary>
    List<ToolCallStep> ParseGeneratedCode(string csharpCode);

    /// <summary>AI 增强：将录制代码 + 页面结构 → 智能 ToolCall + 断言</summary>
    Task<List<ToolCallStep>> AiEnhanceCodeAsync(string csharpCode,
        string pageHtml, string testGoal, CancellationToken ct);

    string GenerateCsharpExecutionCode(
        IEnumerable<ToolCallStep> steps,
        string targetUrl,
        string username = "",
        string password = "");

    string GenerateJavascriptExecutionCode(
    IEnumerable<ToolCallStep> steps,
    string targetUrl,
    string username = "",
    string password = "");

    Task<string> GetCurrentPageHtmlAsync();

}
