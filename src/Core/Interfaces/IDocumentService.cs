
using Core.Models;

namespace Core.Interfaces;


// 辅助模型
public class ActiveDocumentModel
{
    public string FilePath { get; set; }
    public string Content { get; set; }
    public string Language { get; set; }
    public string FileName => System.IO.Path.GetFileName(FilePath);

    public string DisplayName { get; set; }
}


public interface IDocumentService
{
    // PDF 处理
    string ExtractTextFromPdf(string filePath);

    // Excel 处理
    List<Dictionary<string, object>> ImportExcel(string filePath);

    void ExportToExcel(string filePath, object data);

    void GenerateTestCaseExcelAsync(TestCase testCase);

    // Word 处理
    Task<string> GenerateTestReportWordAsync(TestPlan plan, List<TestBug> bugs, string outputPath);

    void ExportMarkdownToWord(string markdown, string templateFile,string logoPath, string outputPath,string title);


    Task ExportMarkdown(string content);

    // Markdown / HTML 转换
    Task<string> MarkdownToHtmlAsync(string markdown);

    Task<string> MarkdownToDarkHtmlAsync(string markdown);

    string CleanMarkdownResponse(string input);

    // 提取 Excel 第一行作为列名列表

    string CleanFieldContent(object val);
    List<string> GetExcelHeader(string filePath);

    // 根据模板列名映射导入 Excel 数据
    List<Dictionary<string, object>> ImportExcelWithMapping(string filePath, List<string> templateColumns);

    string CleanJsonResponse(string input);
    string CleanAiJsonResponse(string rawResponse);

    TestCase ImportTestCaseExcel(string filePath);
    TestCaseTemplate ImportTestCaseTemplateExcel(string filePath);

    string ReadFileContent(string filePath);

    string ReadFullContent(object rawObject);


    // 新增：获取当前正在编辑的文档信息
    ActiveDocumentModel GetActiveDocument();

    // 新增：设置当前活跃文档
    void SetActiveDocument(string path, string content, string language, string displayName);

    // 新增：仅更新内容（用户打字时调用）
    void UpdateActiveContent(string content);

    // 新增：清除活跃状态
    void ClearActiveDocument();

    // 新增：判断是否有活跃文档
    bool HasActiveDocument();

    List<ParsedStoryRequirement> ParseDocx(string docxFilePath);
}