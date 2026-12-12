namespace Core.Models;

public class CodegenResult
{
    public bool Success { get; set; }
    public string RawCode { get; set; } = "";   // Playwright 生成的 C# 代码
    public string Error { get; set; } = "";
    public List<ToolCallStep> ParsedSteps { get; set; } = new();

    public string LastPageHtml { get; set; } // 新增：保存最后的 HTML 镜像
}

public class ToolCallStep
{
    public string ToolName { get; set; } = "";
    public Dictionary<string, string> Args { get; set; } = new();
    public string Comment { get; set; } = "";    // 给 AI 的说明
    public string RawLine { get; set; } = "";    // 原始 C# 行
    public bool IsAssertion { get; set; }

    /// <summary>
    /// 该步骤**应在**的 frame（★ 2026-10-29，录制链治本）。
    ///   "main" = 主框架 / 其它 = iframe 选择器（如 <c>iframe</c>、<c>url=daclient</c>、<c>name=radpFrame</c>）
    /// 由 <c>PlaywrightCodegenService.ParseGeneratedCode</c> 的帧状态机按行内
    /// <c>FrameLocator(...)</c> / <c>MainFrame</c> / <c>page.</c> 直接调用算出来，写死成绝对归属。
    /// 回放时执行器每步开头按它切帧 —— 步骤自带上下文，不再依赖上一步残留的全局 <c>_currentFrame</c>。
    /// </summary>
    public string? Frame { get; set; }

    // 用于追加时记录批次
    public string BatchId { get; set; } = Guid.NewGuid().ToString()[..8];
    public DateTime RecordedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// 落库到 <see cref="TestCaseStep.ExpectedResult"/> 的文案。
    ///
    /// 录制只能确定"做了什么动作"，不能确定"结果应该是什么"：旧实现给每一步
    /// 一律写「步骤执行成功」，于是所有用例的预期输出长得一模一样，看起来像断言过、
    /// 实际只证明工具没报错。现在只有录制里的断言步（自带 expected）才写出可判定的
    /// 预期，其余留空，由 UI/报告显示「未声明预期」，业务断言交给 assert 步骤。
    /// </summary>
    public string ToExpectedResult()
    {
        if (!IsAssertion && !string.Equals(ToolName, "assert", StringComparison.OrdinalIgnoreCase))
            return "";

        Args.TryGetValue("type", out var type);
        if (Args.TryGetValue("expected", out var expected) && !string.IsNullOrWhiteSpace(expected))
        {
            return string.IsNullOrWhiteSpace(type) || string.Equals(type, "text", StringComparison.OrdinalIgnoreCase)
                ? $"页面包含「{expected}」"
                : $"断言 {type}「{expected}」";
        }

        return Comment;
    }
}
