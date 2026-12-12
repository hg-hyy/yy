using Core.Interfaces;
using Core.Models;

namespace AgentHost;

/// <summary>
/// 无 UI 宿主的文档服务（2026-12-06）。
///
/// <para><b>为什么是空壳而不是真实现</b>：<see cref="IDocumentService"/> 的大半方法要弹
/// <c>SaveFileDialog</c>（导出到哪由用户选）。宿主没有窗口，这些操作本来就没有意义；
/// 真实现（Office/PDF 解析那一套）还带着 6 个文档处理包，会平白拉进宿主的依赖图。</para>
///
/// <para><b>fail-loud 而不是静默返回 null</b>：调用方如果误用了（例如某个工具想导出 Excel），
/// 应该看到一个明确的"当前宿主不支持"，而不是一个空文件或 NullReference。</para>
/// </summary>
internal sealed class HeadlessDocumentService : IDocumentService
{
    private const string NotSupported = "当前宿主没有界面，不支持文档导入/导出操作。请在桌面客户端执行。";

    public string ExtractTextFromPdf(string filePath) => throw new NotSupportedException(NotSupported);
    public List<Dictionary<string, object>> ImportExcel(string filePath) => throw new NotSupportedException(NotSupported);
    public void ExportToExcel(string filePath, object data) => throw new NotSupportedException(NotSupported);
    public void GenerateTestCaseExcelAsync(TestCase testCase) => throw new NotSupportedException(NotSupported);
    public Task<string> GenerateTestReportWordAsync(TestPlan plan, List<TestBug> bugs, string outputPath) => throw new NotSupportedException(NotSupported);
    public void ExportMarkdownToWord(string markdown, string templateFile, string logoPath, string outputPath, string title) => throw new NotSupportedException(NotSupported);
    public Task ExportMarkdown(string content) => throw new NotSupportedException(NotSupported);
    public Task<string> MarkdownToHtmlAsync(string markdown) => throw new NotSupportedException(NotSupported);
    public Task<string> MarkdownToDarkHtmlAsync(string markdown) => throw new NotSupportedException(NotSupported);
    public string CleanMarkdownResponse(string input) => input ?? "";
    public string CleanFieldContent(object val) => val?.ToString() ?? "";
    public List<string> GetExcelHeader(string filePath) => throw new NotSupportedException(NotSupported);
    public List<Dictionary<string, object>> ImportExcelWithMapping(string filePath, List<string> templateColumns) => throw new NotSupportedException(NotSupported);
    public string CleanJsonResponse(string input) => input ?? "";
    public string CleanAiJsonResponse(string rawResponse) => rawResponse ?? "";
    public TestCase ImportTestCaseExcel(string filePath) => throw new NotSupportedException(NotSupported);
    public TestCaseTemplate ImportTestCaseTemplateExcel(string filePath) => throw new NotSupportedException(NotSupported);
    public string ReadFileContent(string filePath) => File.ReadAllText(filePath);
    public string ReadFullContent(object rawObject) => rawObject?.ToString() ?? "";

    private ActiveDocumentModel? _active;
    public ActiveDocumentModel GetActiveDocument() => _active ?? new ActiveDocumentModel();
    public void SetActiveDocument(string path, string content, string language, string displayName)
        => _active = new ActiveDocumentModel { FilePath = path, Content = content, Language = language, DisplayName = displayName };

    public void UpdateActiveContent(string content)
    {
        if (_active is not null) _active.Content = content;
    }

    public void ClearActiveDocument() => _active = null;

    public bool HasActiveDocument() => _active is not null;

    public List<ParsedStoryRequirement> ParseDocx(string filePath) => throw new NotSupportedException(NotSupported);
}
