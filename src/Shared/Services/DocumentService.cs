using System.IO;
using ClosedXML.Excel;
using Core.Events;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using HtmlAgilityPack;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.Win32;
using MiniExcelLibs;
using Newtonsoft.Json;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Core.Models;
using UglyToad.PdfPig;

// DrawingML aliases — only used for logo image embedding
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using Pic = DocumentFormat.OpenXml.Drawing.Pictures;
using Core.Interfaces;
using Core.Services;
using Core.Enums;


namespace Shared.Services;


public class DocumentService : IDocumentService
{
    private ScenarioTabModel _activeTab;

    private EditorTabModel _activeEditorTab;

    private readonly IEventAggregator _ea;
    public DocumentService(IEventAggregator ea)
    {
        _ea = ea;
        // 监听 Tab 切换
        _ea.GetEvent<ActiveTabChangedEvent>().Subscribe(
           tab => _activeTab = tab,
           ThreadOption.UIThread,
           keepSubscriberReferenceAlive: true);

        // 监听 EditorView 的 Tab 切换
        _ea.GetEvent<EditorTabChangedEvent>().Subscribe(
            tab =>
            {
                _activeEditorTab = tab;
                if (tab != null)
                    SetActiveDocument(tab.FilePath, tab.Content, tab.Language, tab.Title);
                else
                    ClearActiveDocument();
            },
            ThreadOption.UIThread,
            keepSubscriberReferenceAlive: true);
    }

    public bool HasActiveDocument() => _activeTab != null;

    public string GetActiveContent() => _activeTab?.Content ?? "";
    public string GetActiveLanguage() => _activeTab?.Language?.ToLower() ?? "";
    public string GetActiveFilePath() => _activeTab?.FilePath ?? "";


    private ActiveDocumentModel _activeDocument;

    public ActiveDocumentModel GetActiveDocument() => _activeDocument;

    public void SetActiveDocument(string path, string content, string language, string title)
    {
        _activeDocument = new ActiveDocumentModel
        {
            FilePath = path,
            Content = content,
            Language = language,
            DisplayName = title
        };
        _ea.GetEvent<ActiveDocumentChangedEvent>().Publish();
    }

    public void UpdateActiveContent(string content)
    {
        if (_activeDocument != null)
        {
            _activeDocument.Content = content;
        }
        // ✅ 同步回 EditorTabModel，保证 AI 拿到的是最新内容
        if (_activeEditorTab != null)
            _activeEditorTab.Content = content;
    }

    public void ClearActiveDocument()
    {
        _activeDocument = null;
        _ea.GetEvent<ActiveDocumentChangedEvent>().Publish();
    }


    
    // 1. PDF
    

    public string ExtractTextFromPdf(string filePath)
    {
        if (!File.Exists(filePath)) return string.Empty;
        var sb = new StringBuilder();
        try
        {
            using var pdf = PdfDocument.Open(filePath);
            foreach (var page in pdf.GetPages())
                sb.AppendLine(page.Text);
            return sb.ToString();
        }
        catch (Exception ex) { return $"PDF解析失败: {ex.Message}"; }
    }

    
    // 2. Excel
    

    public List<Dictionary<string, object>> ImportExcel(string filePath)
        => MiniExcel.Query(filePath)
                    .Cast<IDictionary<string, object>>()
                    .Select(d => d.ToDictionary(k => k.Key, v => v.Value))
                    .ToList();

    public void ExportToExcel(string filePath, object data)
        => MiniExcel.SaveAs(filePath, data);



    public async void GenerateTestCaseExcelAsync(TestCase testCase)
    {
        if (testCase == null) return;
        var sfd = new SaveFileDialog
        {
            Filter = "Excel Files (*.xlsx)|*.xlsx",
            FileName = $"{testCase.Name}.xlsx"
        };
        if (sfd.ShowDialog() != true) return;

        try
        {
            // 先把内存里最新的步骤重算回派生列（步骤描述 / 预期输出）。
            // ★ 2026-10-30：这里**不再有**「元数据」—— SyncStepsToTestCaseList
            //   会主动 Remove 旧键（单一真源），所以下面导出的 RawData 里不可能
            //   再出现该列。原先针对「元数据」的 JSON 序列化特判已删除（死代码）。
            testCase.SyncStepsToTestCaseList();

            // 直接用 RawData：key = 列名，value = 单元格值
            var rows = testCase.TestCaseItemList
                               .Select(item => new Dictionary<string, object>(item.RawData))
                               .ToList();

            MiniExcel.SaveAs(sfd.FileName, rows, overwriteFile: true);
            Log.Info("导出成功");
        }
        catch (Exception ex)
        {
            Log.Error($"导出失败: {ex.Message}");
        }
    }

    public List<string> GetExcelHeader(string filePath)
    {
        if (!File.Exists(filePath)) return [];
        try
        {
            var firstRow = MiniExcel.Query(filePath, useHeaderRow: false)
                                    .Cast<IDictionary<string, object>>()
                                    .FirstOrDefault();
            return firstRow?.Values
                            .Select(v => v?.ToString()?.Trim() ?? string.Empty)
                            .Where(v => !string.IsNullOrWhiteSpace(v))
                            .ToList() ?? [];
        }
        catch (Exception ex) { throw new Exception($"读取Excel表头失败: {ex.Message}"); }
    }

    public List<Dictionary<string, object>> ImportExcelWithMapping(string filePath, List<string> templateColumns)
    {
        var allRows = MiniExcel.Query(filePath, useHeaderRow: false)
                               .Cast<IDictionary<string, object>>()
                               .ToList();
        if (allRows.Count < 2) return [];

        var headerRow = allRows[0].Values.Select(v => v?.ToString()?.Trim()).ToList();
        var colMap = new Dictionary<string, int>();
        foreach (var col in templateColumns)
        {
            int idx = headerRow.IndexOf(col);
            if (idx != -1) colMap[col] = idx;
        }

        var result = new List<Dictionary<string, object>>();
        for (int i = 1; i < allRows.Count; i++)
        {
            var rowData = allRows[i].Values.ToList();
            var dict = new Dictionary<string, object>();
            bool hasData = false;

            foreach (var colName in templateColumns)
            {
                int excelIdx = colMap.TryGetValue(colName, out var ci) ? ci : -1;
                string val = excelIdx >= 0 && excelIdx < rowData.Count
                               ? rowData[excelIdx]?.ToString() ?? ""
                               : "";
                dict[colName] = val;
                if (!string.IsNullOrWhiteSpace(val)) hasData = true;
            }
            if (hasData) result.Add(dict);
        }
        return result;
    }

    public TestCase ImportTestCaseExcel(string filePath)
    {
        try
        {
            var columns = GetExcelHeader(filePath);
            var data = ImportExcelWithMapping(filePath, columns);

            // ★ 2026-10-30：旧版导出的 Excel 里还带着「元数据」列（一段 JSON）。
            //   如果原样塞进 RawData，它立刻又变成「步骤」的第二份可变副本 ——
            //   而步骤的唯一真源是 TestCaseSteps，这一列导进来只会误导编辑与导出。
            //   导入即丢弃（源文件不动，只影响内存对象）。
            //   清理逻辑收在 TestCase.StripLegacyColumns，与 Normalize 同一口径。
            int legacyMetaCols = TestCase.StripLegacyColumns(data);
            if (legacyMetaCols > 0)
                LogService.Instance.AddLog("DocumentService",
                    $"导入用例：已丢弃 {legacyMetaCols} 行旧版「元数据」列（步骤真源是结构化 steps，不再接受文本副本）",
                    "notice");

            var testCase = new TestCase
            {
                Id = Guid.NewGuid().ToString(),
                Name = Path.GetFileNameWithoutExtension(filePath),
                TestCaseItemList = data.Select(d => TestCaseItem.FromRawData(d)).ToList(),
                Origin = DocOrigin.Import,
                ImportOrCreatedDate = DateTime.Now.ToString(),
                CreateBy = "administrator",
                LastModifiedDate = DateTime.Now,
                Description = "导入的测试用例"
            };
            // 导入的表格只有文本列：清掉可能被表头带进来的旧键（幂等）
            testCase.Normalize();
            // ★ 2026-10-29 单一真源：Excel 里只有文本列，没有工具名/参数，
            //   已不再用正则从文本"猜"出可执行步骤（那正是跑不通 + 烧 token 的源头）。
            //   导入结果只有文本，执行前会由 ValidateStructure() 判为不可执行；
            //   需要可执行版本请走 AI 生成（生成时直接产出结构化 steps）。
            LogService.Instance.AddLog("DocumentService",
                $"导入用例「{testCase.Name}」：Excel 仅含文本，未生成可执行步骤；"
                + "如需可执行版本请改用 AI 生成（生成时直接产出结构化 steps）", "warning");
            return testCase;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("DocumentService", ex.Message, "error");
            return null;
        }
    }

    public TestCaseTemplate ImportTestCaseTemplateExcel(string filePath)
    {
        try
        {
            return new TestCaseTemplate
            {
                Id = Guid.NewGuid().ToString(),
                Name = Path.GetFileNameWithoutExtension(filePath),
                ColumnNames = GetExcelHeader(filePath)
            };
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("DocumentService", ex.Message, "error");
            return null;
        }
    }


    /// <summary>
    /// 导出测试方案为 Markdown 文件
    /// </summary>
    /// <param name="testPlan">测试方案对象</param>
    public async Task ExportMarkdown(String content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return;
        }

        // 1. 配置保存对话框
        var saveFileDialog = new SaveFileDialog
        {
            Title = "选择导出位置",
            FileName = $"untile.md", // 默认文件名
            DefaultExt = ".md",
            Filter = "Markdown 文件 (*.md)|*.md|文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            RestoreDirectory = true
        };

        // 2. 用户选择路径
        if (saveFileDialog.ShowDialog() == true)
        {
            try
            {
                string filePath = saveFileDialog.FileName;

                // 3. 异步写入文件
                await File.WriteAllTextAsync(filePath, content, Encoding.UTF8);

                // 4. 记录日志与通知
                LogService.Instance.AddLog("ExportService", $"导出成功：{filePath}", "success");

                // 可选：导出后自动打开文件夹并选中文件
                Process.Start("explorer.exe", $"/select,\"{filePath}\"");
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ExportService", $"导出文件失败: {ex.Message}", "error");
            }
        }
    }


    
    // 3. Markdown / HTML helpers
    

    public async Task<string> MarkdownToHtmlAsync(string markdown)
    {
        return await Task.Run(() =>
        {
            var pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();
            string htmlBody = Markdown.ToHtml(markdown ?? "", pipeline);
            return $@"<html><head><style>
                body {{ font-family:'SimSun',serif; padding:50px; background:#f0f2f5;
                        display:flex; justify-content:center; }}
                .page {{ background:white; width:210mm; padding:25mm;
                         box-shadow:0 0 10px rgba(0,0,0,.1); min-height:297mm; }}
                table {{ width:100%; border-collapse:collapse; margin:20px 0; }}
                th,td {{ border:1px solid black; padding:8px; text-align:left; }}
                th {{ background-color:#f2f2f2; }}
                h1 {{ text-align:center; font-size:22pt; }}
            </style></head><body><div class='page'>{htmlBody}</div></body></html>";
        });
    }

    public async Task<string> MarkdownToDarkHtmlAsync(string markdown)
    {
        return await Task.Run(() =>
        {
            var pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();
            string htmlBody = Markdown.ToHtml(markdown ?? "", pipeline);
            return $@"<!DOCTYPE html><html><head><meta charset='utf-8'><style>
                body {{ background:#2D2D5E; color:#A599E9;
                        font-family:'Segoe UI','宋体',sans-serif;
                        line-height:1.6; padding:40px; margin:0; }}
                .page {{ background:#2D2D5E; width:210mm; padding:25mm;
                         box-shadow:0 0 20px rgba(0,0,0,.5); min-height:297mm; }}
                h1,h2,h3,h4 {{ color:#FFCC00; border-bottom:1px solid #4B4B8B; padding-bottom:10px; }}
                table {{ width:100%; border-collapse:collapse; margin:20px 0; background:#222244; }}
                th,td {{ border:1px solid #4B4B8B; padding:12px; text-align:left; }}
                th {{ background:#1E1E3F; color:#FFCC00; font-weight:bold; }}
                tr:nth-child(even) {{ background:#28284E; }}
                code {{ background:#1E1E3F; color:#9EFFFF; padding:2px 5px; border-radius:3px; }}
                blockquote {{ border-left:5px solid #FFCC00; background:#3E3E6E;
                              margin:20px 0; padding:10px 20px; color:#D4D4D4; }}
                a {{ color:#FFCC00; text-decoration:none; }}
                a:hover {{ text-decoration:underline; }}
            </style></head><body><div class='page'>{htmlBody}</div></body></html>";
        });
    }

    public string ExtractJsonArray(string text)
    {
        if (string.IsNullOrEmpty(text)) return "[]";
        int start = text.IndexOf('[');
        int end = text.LastIndexOf(']');
        if (start != -1 && end != -1 && end > start)
            return text.Substring(start, end - start + 1);
        return text.Replace("```json", "").Replace("```", "").Trim();
    }

    public string CleanMarkdownResponse(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        string output = Regex.Replace(input,
            @"<think>.*?</think>", string.Empty,
            RegexOptions.Singleline | RegexOptions.IgnoreCase).Trim();

        var match = Regex.Match(output,
            @"^```(?:markdown|html|md)?\s*(.*?)\s*```$",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (match.Success) output = match.Groups[1].Value.Trim();

        string[] lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);
        if (lines.Length > 0)
        {
            string first = lines[0].Trim().ToLower();
            if (first is "html" or "markdown" or "md")
                output = string.Join(Environment.NewLine, lines.Skip(1)).Trim();
        }

        lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);
        if (lines.Length > 1 && lines[0].Trim().StartsWith('#') && output.Contains("doc-header"))
            output = string.Join(Environment.NewLine, lines.Skip(1)).Trim();

        return output;
    }

    public string CleanFieldContent(object val)
    {
        if (val == null) return string.Empty;
        string content = val.ToString().Trim();

        if (content.StartsWith('[') && content.EndsWith(']'))
        {
            try
            {
                var list = JsonConvert.DeserializeObject<List<string>>(content);
                if (list?.Count > 0)
                    return string.Join(Environment.NewLine,
                        list.Select((s, i) => list.Count > 1 ? $"{i + 1}. {s.Trim()}" : s.Trim()));
            }
            catch { content = content.Trim('[', ']'); }
        }

        if (content.StartsWith('"') && content.EndsWith('"') && content.Length >= 2)
            content = content.Substring(1, content.Length - 2);

        content = content.Replace("\\n", "\n").Replace("\r", "");
        content = content.Replace("\n", Environment.NewLine);
        content = content.Replace("**", "");
        return content.Trim();
    }

    public string CleanJsonResponse111(string input)
    {
        if (input.Contains("```json"))
        {
            int start = input.IndexOf("```json") + 7;
            int end = input.LastIndexOf("```");
            return input.Substring(start, end - start).Trim();
        }
        return input.Trim();
    }

    public string CleanJsonResponse(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "[]";

        // 1. 如果包含 <think> 标签，先移除掉思考过程
        // 某些模型会输出 <think> 过程 </think> [JSON数据]
        if (input.Contains("<think>"))
        {
            int thinkEnd = input.LastIndexOf("</think>");
            if (thinkEnd != -1)
            {
                input = input.Substring(thinkEnd + 8).Trim(); // 8 是 "</think>" 的长度
            }
            else
            {
                // 如果只有 <think> 没有闭合，尝试直接找后面的 JSON 部分
                int firstBracket = input.IndexOfAny(new[] { '[', '{' });
                if (firstBracket != -1)
                {
                    input = input.Substring(firstBracket).Trim();
                }
            }
        }

        // 2. 处理 Markdown 代码块
        // 查找 ```json 和 ``` 之间的内容
        if (input.Contains("```"))
        {
            // 匹配 ```json 或 ```JSON 或 ``` 
            var match = System.Text.RegularExpressions.Regex.Match(input, @"```(?:json)?\s*([\s\S]*?)\s*```", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (match.Success)
            {
                return match.Groups[1].Value.Trim();
            }
        }

        // 3. 最终兜底：寻找第一个 [ 或 { 和最后一个 ] 或 }
        // 这一步能有效过滤掉任何残留的文字解释或标签
        int startJson = input.IndexOfAny(new[] { '[', '{' });
        int endJson = input.LastIndexOfAny(new[] { ']', '}' });

        if (startJson != -1 && endJson != -1 && endJson > startJson)
        {
            return input.Substring(startJson, endJson - startJson + 1).Trim();
        }

        return input.Trim();
    }

    public string CleanAiJsonResponse(string rawResponse)
    {
        if (string.IsNullOrWhiteSpace(rawResponse)) return "[]";
        var match = Regex.Match(rawResponse, @"```json\s*([\s\S]*?)\s*```");
        if (match.Success) return match.Groups[1].Value.Trim();
        int first = rawResponse.IndexOf('['), last = rawResponse.LastIndexOf(']');
        if (first != -1 && last != -1 && last > first)
            return rawResponse.Substring(first, last - first + 1);
        return rawResponse.Trim();
    }

    
    // 4. Word — DocumentFormat.OpenXml only
    

    // ── 4a. Test report ──────────────────────────────────────────────────────

    public async Task<string> GenerateTestReportWordAsync(
        TestPlan plan, List<TestBug> bugs, string outputPath)
    {
        return await Task.Run(() =>
        {
            using var wordDoc = WordprocessingDocument.Create(
                outputPath, WordprocessingDocumentType.Document);
            var mainPart = wordDoc.AddMainDocumentPart();
            var body = new Body();
            mainPart.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(body);

            // Title + meta
            body.Append(WxParagraph("测试执行报告",
                halfPtSize: 48, bold: true, align: JustificationValues.Center, spacingAfter: 240));
            body.Append(WxParagraph($"方案名称: {plan.Name}", spacingAfter: 160));
            body.Append(WxParagraph($"日期: {DateTime.Now:yyyy-MM-dd}", spacingAfter: 280));
            body.Append(WxParagraph("1. 缺陷汇总", halfPtSize: 32, bold: true, spacingAfter: 200));

            if (bugs?.Count > 0)
                body.Append(BuildBugTable(bugs));
            else
                body.Append(WxParagraph("未发现缺陷。"));

            body.Append(DefaultSectionProperties());
            mainPart.Document.Save();
            return outputPath;
        });
    }

    // ── 4b. Markdown → Word ──────────────────────────────────────────────────

    /// <summary>
    /// Converts a Markdown string to a Word document.
    /// If <paramref name="templateFile"/> exists it is copied as the base so existing
    /// Styles/Numbering parts are preserved; otherwise a clean document is created.
    /// </summary>

    // 1. 修改方法签名，增加 documentTitle 参数
    public void ExportMarkdownToWord(
        string markdown, string templateFile, string logoPath, string outputPath, string documentTitle = "")
    {
        if (File.Exists(templateFile))
            File.Copy(templateFile, outputPath, overwrite: true);
        else if (File.Exists(outputPath))
            File.Delete(outputPath);

        bool fromTemplate = File.Exists(outputPath);

        using var wordDoc = fromTemplate
            ? WordprocessingDocument.Open(outputPath, isEditable: true)
            : WordprocessingDocument.Create(outputPath, WordprocessingDocumentType.Document);

        MainDocumentPart mainPart = wordDoc.MainDocumentPart ?? wordDoc.AddMainDocumentPart();
        if (mainPart.Document == null)
            mainPart.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(new Body());

        var body = mainPart.Document.Body;

        // --- 需求 1: 如果使用模板，替换页眉中的标题 ---
        if (fromTemplate && !string.IsNullOrEmpty(documentTitle))
        {
            if (templateFile.Contains("plan"))
            {

                ReplaceTextInHeadersFooters(mainPart, "测试方案", documentTitle);
            }
            if (templateFile.Contains("report"))
            {

                ReplaceTextInHeadersFooters(mainPart, "测试报告", documentTitle);
            }
        }

        // 清理正文内容（保留节属性 SectionProperties）
        //if (fromTemplate)
        //{
        //    var existingSect = body.Elements<SectionProperties>().LastOrDefault()?.CloneNode(true);
        //    body.RemoveAllChildren();
        //    if (existingSect != null) body.Append(existingSect);
        //}

        var sectPr = body.Elements<SectionProperties>().LastOrDefault();
        if (sectPr == null)
        {
            sectPr = DefaultSectionProperties();
            body.Append(sectPr);
        }

        if (body.ChildElements.Count > 1)
        {
            var startPageBreak = new Paragraph(new Run(new Break { Type = BreakValues.Page }));
            if (sectPr != null)
                body.InsertBefore(startPageBreak, sectPr);
            else
                body.AppendChild(startPageBreak);
        }

        // 如果不是从模板创建，则生成默认页眉（可选）
        if (!fromTemplate)
        {
            SetupHeaderFooter(mainPart, logoPath, sectPr);
        }

        // 渲染 Markdown
        var pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();
        var mdDoc = Markdown.Parse(markdown ?? "", pipeline);
        foreach (var block in mdDoc)
            RenderMdBlock(body, block, sectPr);

        mainPart.Document.Save();
    }

    // 辅助方法：替换页眉/页脚中的文本
    private static void ReplaceTextInHeadersFooters(MainDocumentPart mainPart, string oldValue, string newValue)
    {
        // 遍历所有页眉部件
        foreach (var headerPart in mainPart.HeaderParts)
        {
            // 针对页眉中的每一个段落进行检查
            foreach (var para in headerPart.Header.Descendants<Paragraph>())
            {
                if (para.InnerText.Contains(oldValue))
                {
                    // 获取原有样式信息（如果有的话，尝试保留第一个 Run 的字体大小）
                    var firstRun = para.GetFirstChild<Run>();
                    var size = firstRun?.RunProperties?.FontSize?.Val?.Value ?? "22";

                    // 替换文本
                    string updatedText = para.InnerText.Replace(oldValue, newValue);

                    // 清空段落中的所有 Run
                    para.RemoveAllChildren<Run>();

                    // 重新插入替换后的文本，并应用字体规则（宋体+新罗马）
                    para.Append(WxRun(updatedText, "宋体", int.Parse(size), bold: true));
                }
            }
        }
    }

    // ── Header / Footer ──────────────────────────────────────────────────────
    /// <summary>
    /// Creates a header (logo | plan name | 秘密) and a centred page-number footer,
    /// then registers both on the document's section properties.
    /// </summary>
    private static void SetupHeaderFooter(
        MainDocumentPart mainPart, string logoPath, SectionProperties sectPr)
    {
        // Remove stale header/footer references so we start clean
        sectPr.RemoveAllChildren<HeaderReference>();
        sectPr.RemoveAllChildren<FooterReference>();

        // ── Header ───────────────────────────────────────────────────────────
        var headerPart = mainPart.AddNewPart<HeaderPart>();
        headerPart.Header = BuildHeader(headerPart, logoPath);
        headerPart.Header.Save();

        sectPr.Append(new HeaderReference
        {
            Type = HeaderFooterValues.Default,
            Id = mainPart.GetIdOfPart(headerPart)
        });

        // ── Footer ───────────────────────────────────────────────────────────
        var footerPart = mainPart.AddNewPart<FooterPart>();
        footerPart.Footer = BuildFooter();
        footerPart.Footer.Save();

        sectPr.Append(new FooterReference
        {
            Type = HeaderFooterValues.Default,
            Id = mainPart.GetIdOfPart(footerPart)
        });
    }

    private static Header BuildHeader(HeaderPart headerPart, string logoPath)
    {
        var header = new Header();

        // ── 3-column layout paragraph using tab stops ─────────────────────
        // Column 1 (left-aligned): Logo image
        // Column 2 (centred):      Plan name
        // Column 3 (right-aligned):秘密
        //
        // We use a single paragraph with tab stops rather than a table because
        // SKILL.md notes tables in headers can render as empty boxes in some viewers.
        // Layout: logo run | TAB | title run | TAB | secret run

        // Tab stop positions (A4 text width ≈ 8306 twips, left margin = 1800)
        // Centre tab at 4153, right tab at 8306
        var tabStops = new Tabs(
            new TabStop { Val = TabStopValues.Center, Position = 4153 },
            new TabStop { Val = TabStopValues.Right, Position = 8306 }
        );

        var paraProps = new ParagraphProperties(
            tabStops,
            new SpacingBetweenLines { After = "0" });

        var para = new Paragraph(paraProps);

        // Logo run (left-aligned, no tab before it)
        if (File.Exists(logoPath))
        {
            var imgPart = headerPart.AddImagePart(DetectImagePartType(logoPath));
            using var fs = File.OpenRead(logoPath);
            imgPart.FeedData(fs);
            string relId = headerPart.GetIdOfPart(imgPart);
            // 26 pt × 12700 EMU/pt ≈ 330200 EMU
            para.Append(new Run(CreateInlineImage(relId, 330200L, 330200L)));
        }

        // TAB → centred title
        para.Append(new Run(new TabChar()));
        para.Append(WxRun("功能测试方案", "宋体", halfPtSize: 22, bold: true));

        // TAB → right-aligned secret
        para.Append(new Run(new TabChar()));
        para.Append(WxRun("秘密", "宋体", halfPtSize: 21));

        header.Append(para);

        // Horizontal rule below header paragraph
        var rulePara = new Paragraph(new ParagraphProperties(
            new ParagraphBorders(new BottomBorder
            {
                Val = BorderValues.Single,
                Size = 6,
                Space = 1,
                Color = "000000"
            }),
            new SpacingBetweenLines { After = "0" }));
        header.Append(rulePara);

        return header;
    }

    private static Footer BuildFooter()
    {
        var footer = new Footer();
        var para = new Paragraph(
            new ParagraphProperties(new Justification { Val = JustificationValues.Center }));

        // "第 PAGE 页 / 共 NUMPAGES 页" using FieldChar runs (broadest compatibility)
        para.Append(WxRun("第 ", "宋体", 18));
        AppendField(para, " PAGE ");
        para.Append(WxRun(" 页 / 共 ", "宋体", 18));
        AppendField(para, " NUMPAGES ");
        para.Append(WxRun(" 页", "宋体", 18));

        footer.Append(para);
        return footer;
    }

    /// <summary>Appends a w:fldChar / w:instrText / w:fldChar field triplet to a paragraph.</summary>
    private static void AppendField(Paragraph para, string instruction)
    {
        var rp = new RunProperties();
        rp.Append(new RunFonts { Ascii = "宋体", EastAsia = "宋体" });
        rp.Append(new FontSize { Val = "18" });

        para.Append(new Run((RunProperties)rp.CloneNode(true),
            new FieldChar { FieldCharType = FieldCharValues.Begin }));
        para.Append(new Run((RunProperties)rp.CloneNode(true),
            new FieldCode(instruction) { Space = SpaceProcessingModeValues.Preserve }));
        para.Append(new Run((RunProperties)rp.CloneNode(true),
            new FieldChar { FieldCharType = FieldCharValues.Separate }));
        para.Append(new Run((RunProperties)rp.CloneNode(true),
            new FieldChar { FieldCharType = FieldCharValues.End }));
    }

    // ── Markdown block rendering ─────────────────────────────────────────────

    /// <summary>Renders a single Markdig block into the Word body, inserted before <paramref name="anchor"/>.</summary>
    private static void RenderMdBlock(Body body, Block block, SectionProperties anchor)
    {
        switch (block)
        {
            case HeadingBlock h:
                {
                    //不在需要默认从第二页开始追加
                    //string titleText = GetInlineText(h.Inline);

                    //// --- 如果标题包含“测试目标\测试概述”，在前面插入分页符 ---
                    //if (titleText.Contains("测试目标") || titleText.Contains("测试概述"))
                    //{
                    //    var pageBreakPara = new Paragraph(new Run(new Break { Type = BreakValues.Page }));
                    //    body.InsertBefore(pageBreakPara, anchor);
                    //}

                    int halfPt = h.Level switch { 1 => 44, 2 => 36, 3 => 28, _ => 24 };
                    var align = h.Level == 1
                                 ? JustificationValues.Center
                                 : JustificationValues.Left;
                    var para = WxParagraph(GetInlineText(h.Inline),
                        halfPtSize: halfPt, bold: true, align: align, spacingAfter: 200);
                    body.InsertBefore(para, anchor);
                    break;
                }

            case ParagraphBlock p:
                {
                    var para = new Paragraph(new ParagraphProperties(
                        new SpacingBetweenLines { After = "160" }));
                    RenderInlines(para, p.Inline);
                    body.InsertBefore(para, anchor);
                    break;
                }

            // --- 新增：处理列表 (有序和无序) ---
            case ListBlock lb:
                RenderListBlock(body, lb, anchor, 0);
                break;

            case Markdig.Extensions.Tables.Table mdTable:
                {
                    body.InsertBefore(BuildMarkdownTable(mdTable), anchor);
                    body.InsertBefore(new Paragraph(new ParagraphProperties(
                        new SpacingBetweenLines { After = "80" })), anchor);
                    break;
                }

            case HtmlBlock hb:
                {
                    string raw = string.Join("\n",
                        hb.Lines.Lines.Take(hb.Lines.Count).Select(l => l.ToString()));
                    if (raw.Contains("doc-header")) break; // handled by header
                    ProcessHtmlBlock(body, raw, anchor);
                    break;
                }

            case ThematicBreakBlock:
                {
                    var hrPara = new Paragraph(new ParagraphProperties(
                        new ParagraphBorders(new BottomBorder
                        {
                            Val = BorderValues.Single,
                            Size = 6,
                            Space = 1,
                            Color = "000000"
                        })));
                    body.InsertBefore(hrPara, anchor);
                    break;
                }
        }
    }

    private static void RenderListBlock(Body body, ListBlock lb, SectionProperties anchor, int level)
    {
        int itemIndex = 1; // 用于有序列表计数
        foreach (var item in lb)
        {
            if (item is ListItemBlock li)
            {
                foreach (var subBlock in li)
                {
                    if (subBlock is ParagraphBlock pb)
                    {
                        var para = new Paragraph();

                        // 设置段落缩进：每层级增加 360 twips (约 0.63 厘米)
                        int leftIndent = (level + 1) * 360;
                        int hanging = 360; // 悬挂缩进，给符号留出空间

                        var paraProps = new ParagraphProperties(
                            new Indentation { Left = leftIndent.ToString(), Hanging = hanging.ToString() },
                            new SpacingBetweenLines { After = "100" }
                        );
                        para.Append(paraProps);

                        // 生成前缀 (数字或圆点)
                        // 有序列表用 "1. ", 无序列表用 "• "
                        string prefix = lb.IsOrdered ? $"{itemIndex}. " : "• ";

                        // 前缀 Run
                        para.Append(WxRun(prefix, "宋体", 21, bold: lb.IsOrdered));

                        // 内容 Run
                        RenderInlines(para, pb.Inline);

                        body.InsertBefore(para, anchor);
                    }
                    else if (subBlock is ListBlock subLb)
                    {
                        // 递归处理嵌套列表
                        RenderListBlock(body, subLb, anchor, level + 1);
                    }
                }
                itemIndex++;
            }
        }
    }

    /// <summary>Renders Markdig inline nodes as OpenXml Runs into an existing Paragraph.</summary>
    private static void RenderInlines(Paragraph para, ContainerInline inlines)
    {
        if (inlines == null) return;
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case LiteralInline lit:
                    para.Append(WxRun(lit.Content.ToString(), "宋体", 21));
                    break;

                case EmphasisInline em:
                    foreach (var child in em)
                    {
                        if (child is not LiteralInline clit) continue;
                        bool isBold = em.DelimiterCount == 2;
                        para.Append(WxRun(clit.Content.ToString(), "宋体", 21,
                            bold: isBold, italic: !isBold));
                    }
                    break;

                case LineBreakInline:
                    para.Append(new Run(new Break()));
                    break;

                case CodeInline code:
                    // 2026-11-10（用户反馈）：行内代码原来用 Word 黄色高亮，导出后满篇黄块很难看；
                    // 改成等宽字体 + 无高亮（着色交给字体本身，保持“这是代码”的可读性）。
                    para.Append(WxRun(code.Content, "Consolas", 20));
                    break;

                case LinkInline link:
                    {
                        string txt = string.Join("",
                            link.Select(l => (l as LiteralInline)?.Content.ToString() ?? ""));
                        para.Append(WxRun($"{txt} ({link.Url})", "宋体", 21,
                            colorHex: "0563C1", underline: UnderlineValues.Single));
                        break;
                    }
            }
        }
    }

    // ── Table rendering ──────────────────────────────────────────────────────

    private static Table BuildMarkdownTable(Markdig.Extensions.Tables.Table tableBlock)
    {
        int rowCount = tableBlock.Count;
        if (rowCount == 0) return new Table();

        int colCount = ((Markdig.Extensions.Tables.TableRow)tableBlock.First()).Count;
        var table = CreateBaseTable(colCount);

        for (int r = 0; r < rowCount; r++)
        {
            var mdRow = (Markdig.Extensions.Tables.TableRow)tableBlock[r];
            bool isHeader = mdRow.IsHeader || r == 0;
            var wordRow = new TableRow();

            for (int c = 0; c < colCount && c < mdRow.Count; c++)
            {
                var mdCell = (Markdig.Extensions.Tables.TableCell)mdRow[c];
                var cellPara = new Paragraph(new ParagraphProperties(
                    new Justification
                    {
                        Val = isHeader ? JustificationValues.Center : JustificationValues.Left
                    }));

                foreach (var blk in mdCell)
                    if (blk is ParagraphBlock pb) RenderInlines(cellPara, pb.Inline);

                // Bold all runs in header cells
                if (isHeader)
                    foreach (var run in cellPara.Elements<Run>())
                    {
                        run.RunProperties ??= new RunProperties();
                        if (run.RunProperties.Bold == null)
                            run.RunProperties.Append(new Bold());
                    }

                var cellProps = BuildCellProperties(isHeader);
                wordRow.Append(new TableCell(cellProps, cellPara));
            }
            table.Append(wordRow);
        }
        return table;
    }

    private static void ProcessHtmlBlock(Body body, string html, SectionProperties anchor)
    {
        var htmlDoc = new HtmlDocument();
        htmlDoc.LoadHtml(html);

        var tableNode = htmlDoc.DocumentNode.SelectSingleNode("//table");
        if (tableNode != null)
            body.InsertBefore(BuildHtmlTable(tableNode), anchor);
    }

    private static Table BuildHtmlTable(HtmlNode htmlTable)
    {
        var rows = htmlTable.SelectNodes(".//tr");
        if (rows == null) return new Table();

        int colCount = rows.Max(r => r.SelectNodes("th|td")?.Count ?? 0);
        var table = CreateBaseTable(colCount);

        foreach (HtmlNode htmlRow in rows)
        {
            var cells = htmlRow.SelectNodes("th|td");
            var wordRow = new TableRow();
            for (int c = 0; c < (cells?.Count ?? 0); c++)
            {
                var cellNode = cells[c];
                bool isHeader = cellNode.Name == "th";
                var cellPara = new Paragraph(
                    new ParagraphProperties(new Justification
                    {
                        Val = isHeader ? JustificationValues.Center : JustificationValues.Left
                    }),
                    WxRun(cellNode.InnerText.Trim(), "宋体", 21, bold: isHeader));
                wordRow.Append(new TableCell(BuildCellProperties(isHeader), cellPara));
            }
            table.Append(wordRow);
        }
        return table;
    }

    private static Table BuildBugTable(List<TestBug> bugs)
    {
        var table = CreateBaseTable(3);
        var headers = new[] { "ID", "标题", "状态" };

        // Header row
        var hRow = new TableRow();
        foreach (var h in headers)
            hRow.Append(new TableCell(
                BuildCellProperties(isHeader: true),
                new Paragraph(
                    new ParagraphProperties(new Justification { Val = JustificationValues.Center }),
                    WxRun(h, "宋体", 22, bold: true))));
        table.Append(hRow);

        // Data rows
        foreach (var bug in bugs)
        {
            var row = new TableRow();
            foreach (var txt in new[] { bug.Id, bug.Name, bug.Status.ToString() })
                row.Append(new TableCell(
                    BuildCellProperties(isHeader: false),
                    new Paragraph(WxRun(txt ?? "", "宋体", 21))));
            table.Append(row);
        }
        return table;
    }

    // ── OpenXml element factories ────────────────────────────────────────────

    /// <summary>Creates a standard full-width table with grid borders.</summary>
    private static Table CreateBaseTable(int colCount)
    {
        var table = new Table();

        // 表格属性设置
        var tblProps = new TableProperties(
            // 1. 设置表格在页面中水平居中
            new TableJustification { Val = TableRowAlignmentValues.Center },

            // 2. 设置表格宽度为 100% (Pct 单位下 5000 代表 100%)
            new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct },

            // 3. 布局方式设为自动（让 Word 根据内容调整）或固定
            new TableLayout { Type = TableLayoutValues.Autofit },

            new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 4 },
                new BottomBorder { Val = BorderValues.Single, Size = 4 },
                new LeftBorder { Val = BorderValues.Single, Size = 4 },
                new RightBorder { Val = BorderValues.Single, Size = 4 },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 },
                new InsideVerticalBorder { Val = BorderValues.Single, Size = 4 }
            ),
            new TableCellMarginDefault(
                new TopMargin { Width = "80", Type = TableWidthUnitValues.Dxa },
                new BottomMargin { Width = "80", Type = TableWidthUnitValues.Dxa },
                new LeftMargin { Width = "120", Type = TableWidthUnitValues.Dxa },
                new RightMargin { Width = "120", Type = TableWidthUnitValues.Dxa }
            )
        );

        table.Append(tblProps);

        // 定义列宽网格（平均分配）
        var tblGrid = new TableGrid();
        for (int i = 0; i < colCount; i++)
        {
            tblGrid.Append(new GridColumn());
        }
        table.Append(tblGrid);

        return table;
    }

    private static TableCellProperties BuildCellProperties(bool isHeader)
    {
        var props = new TableCellProperties(
            // 强制文字方向为水平 (解决图片中文字竖向的问题)
            new TextDirection { Val = TextDirectionValues.LefToRightTopToBottom },

            // 垂直居中
            new TableCellVerticalAlignment { Val = TableVerticalAlignmentValues.Center },

            // 宽度设为自动
            new TableCellWidth { Type = TableWidthUnitValues.Auto }
        );

        if (isHeader)
        {
            props.Append(new Shading
            {
                Val = ShadingPatternValues.Clear,
                Color = "auto",
                Fill = "BFBFBF" // 浅灰色表头
            });
        }
        return props;
    }



    /// <summary>
    /// Creates a complete Paragraph with a single run.
    /// <paramref name="halfPtSize"/> is in OpenXml half-points (11 pt = 22).
    /// </summary>
    private static Paragraph WxParagraph(
        string text,
        int halfPtSize = 22,
        bool bold = false,
        bool italic = false,
        JustificationValues? align = null,
        int spacingAfter = 160,
        string colorHex = null)
    {
        var justification = new Justification { Val = align ?? JustificationValues.Left };
        return new Paragraph(
            new ParagraphProperties(
                justification,
                new SpacingBetweenLines { After = spacingAfter.ToString() }),
            WxRun(text, "宋体", halfPtSize, bold, italic, colorHex));
    }

    /// <summary>Creates a Run with full RunProperties.</summary>
    private static Run WxRun(
        string text,
        string fontName = "宋体",
        int halfPtSize = 22,
        bool bold = false,
        bool italic = false,
        string colorHex = null,
        UnderlineValues? underline = null,
        HighlightColorValues? highlight = null)
    {
        var rp = new RunProperties();
        rp.Append(new RunFonts
        {
            Ascii = "Times New Roman",
            HighAnsi = "Times New Roman",
            EastAsia = "宋体"
        });
        rp.Append(new FontSize { Val = halfPtSize.ToString() });
        rp.Append(new FontSizeComplexScript { Val = halfPtSize.ToString() });
        if (bold) rp.Append(new Bold());
        if (italic) rp.Append(new Italic());
        if (colorHex != null) rp.Append(new Color { Val = colorHex });
        if (underline != null) rp.Append(new Underline { Val = underline.Value });
        if (highlight != null) rp.Append(new Highlight { Val = highlight.Value });

        return new Run(rp, new Text(text ?? "")
        {
            Space = SpaceProcessingModeValues.Preserve
        });
    }

    private static SectionProperties DefaultSectionProperties() =>
        new SectionProperties(
            new PageSize { Width = 11906U, Height = 16838U }, // A4
            new PageMargin { Top = 1440, Bottom = 1440, Left = 1800, Right = 1800 }
        );

    // ── Image helpers ────────────────────────────────────────────────────────

    private static Drawing CreateInlineImage(string relId, long widthEmu, long heightEmu)
    {
        return new Drawing(
            new DW.Inline(
                new DW.Extent { Cx = widthEmu, Cy = heightEmu },
                new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                new DW.DocProperties { Id = 1U, Name = "Logo" },
                new DW.NonVisualGraphicFrameDrawingProperties(
                    new A.GraphicFrameLocks { NoChangeAspect = true }),
                new A.Graphic(
                    new A.GraphicData(
                        new Pic.Picture(
                            new Pic.NonVisualPictureProperties(
                                new Pic.NonVisualDrawingProperties { Id = 0U, Name = "logo" },
                                new Pic.NonVisualPictureDrawingProperties()),
                            new Pic.BlipFill(
                                new A.Blip { Embed = relId },
                                new A.Stretch(new A.FillRectangle())),
                            new Pic.ShapeProperties(
                                new A.Transform2D(
                                    new A.Offset { X = 0L, Y = 0L },
                                    new A.Extents { Cx = widthEmu, Cy = heightEmu }),
                                new A.PresetGeometry(new A.AdjustValueList())
                                { Preset = A.ShapeTypeValues.Rectangle })
                        )
                    )
                    { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }
                )
            )
            {
                DistanceFromTop = 0U,
                DistanceFromBottom = 0U,
                DistanceFromLeft = 0U,
                DistanceFromRight = 0U
            }
        );
    }

    private static PartTypeInfo DetectImagePartType(string path) =>
        Path.GetExtension(path).ToLower() switch
        {
            ".png" => ImagePartType.Png,
            ".gif" => ImagePartType.Gif,
            ".bmp" => ImagePartType.Bmp,
            _ => ImagePartType.Jpeg
        };

    // ── Inline text extractor ────────────────────────────────────────────────

    private static string GetInlineText(ContainerInline inlines)
    {
        if (inlines == null) return string.Empty;
        var sb = new StringBuilder();
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case LiteralInline lit: sb.Append(lit.Content.ToString()); break;
                case EmphasisInline em:
                    foreach (var c in em)
                        if (c is LiteralInline cl) sb.Append(cl.Content.ToString());
                    break;
                case LineBreakInline: sb.Append(Environment.NewLine); break;
            }
        }
        return sb.ToString();
    }

    
    // 5. File reading — DocumentFormat.OpenXml only
    

    public string ReadFileContent(string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            return "内容为空或文件不存在";
        return Path.GetExtension(filePath).ToLower() switch
        {
            ".docx" => ExtractTextFromWord(filePath),
            ".pdf" => ExtractTextFromPdf(filePath),
            ".xlsx" or ".xls" => ExtractTextFromExcel(filePath),
            ".txt" or ".md" or ".json" => ReadPlainText(filePath),
            ".doc" => throw new NotSupportedException(
                                              "暂不支持旧版 .doc 格式，请转换为 .docx"),
            var ext => throw new NotSupportedException(
                                              $"暂不支持读取 {ext} 格式的内容")
        };
    }

    public string ReadFullContent(object rawObject)
    {
        string filePath = rawObject is ITestBase hp
            ? hp.FilePath
            : rawObject?.GetType().GetProperty("FilePath")?.GetValue(rawObject)?.ToString();

        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            return "内容为空或文件不存在";

        try
        {
            return Path.GetExtension(filePath).ToLower() switch
            {
                ".docx" => ExtractTextFromWord(filePath),
                ".pdf" => ExtractTextFromPdf(filePath),
                ".xlsx" or ".xls" => ExtractTextFromExcel(filePath),
                ".txt" or ".md" or ".json" or ".py" or ".js" => ReadPlainText(filePath),
                var ext => $"[暂不支持解析 {ext} 格式的文本内容]"
            };
        }
        catch (Exception ex)
        {
            return $"解析文件 {Path.GetFileName(filePath)} 出错: {ex.Message}";
        }
    }

    private static string ReadPlainText(string filePath)
    {
        using var reader = new StreamReader(filePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string ExtractTextFromWord(string path)
    {
        var sb = new StringBuilder();
        try
        {
            using var doc = WordprocessingDocument.Open(path, isEditable: false);
            foreach (var para in doc.MainDocumentPart.Document.Body.Descendants<Paragraph>())
            {
                string text = para.InnerText;
                if (!string.IsNullOrWhiteSpace(text)) sb.AppendLine(text);
            }
        }
        catch (Exception ex) { return $"读取失败: {ex.Message}"; }
        return sb.ToString();
    }

    private static string ExtractTextFromExcel(string path)
    {
        var sb = new StringBuilder();
        using var workbook = new XLWorkbook(path);
        foreach (var sheet in workbook.Worksheets)
        {
            sb.AppendLine($"--- Sheet: {sheet.Name} ---");
            foreach (var row in sheet.RangeUsed().RowsUsed())
                sb.AppendLine(string.Join(" | ", row.Cells().Select(c => c.Value.ToString())));
        }
        return sb.ToString();
    }


    #region story

    /// <summary>
    /// 【入口】读取 Word 文档并智能拆解为需求列表与 Markdown
    /// </summary>
    public List<ParsedStoryRequirement> ParseDocx(string docxFilePath)
    {
        if (!File.Exists(docxFilePath))
            throw new FileNotFoundException("文件不存在", docxFilePath);

        var lines = ExtractParagraphLines(docxFilePath);
        return ParseLinesToRequirements(lines);
    }

    /// <summary>
    /// 逐段读取 Word 文本
    /// </summary>
    private List<string> ExtractParagraphLines(string filePath)
    {
        var lines = new List<string>();

        using (var doc = WordprocessingDocument.Open(filePath, false))
        {
            var body = doc.MainDocumentPart?.Document?.Body;
            if (body == null) return lines;

            foreach (var para in body.Elements<Paragraph>())
            {
                var rawText = para.InnerText;
                // 清洗 Word 遗留的项目符号与 Wingdings 乱码 (•, \t,  等)
                var cleanText = CleanWordArtifacts(rawText);
                if (!string.IsNullOrWhiteSpace(cleanText))
                {
                    lines.Add(cleanText);
                }
            }
        }
        return lines;
    }


    private readonly Regex StoryTitleRegex =
        new(@"^需求\s*(\d+)[\s:：]+(.*)$", RegexOptions.Compiled);


    // 值部分必须包含非空白字符 (\S+)，防止空冒号行被误匹配为键值对
    private readonly Regex KeyValueRegex =
        new(@"^([^\r\n:：]{2,12})[:：]\s*(\S+.*)$", RegexOptions.Compiled);

    public string CleanWordArtifacts(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        text = text.Replace('\u00A0', ' ').Replace('\u200B', ' ');
        text = Regex.Replace(text, @"[\uE000-\uF8FF]", "");
        text = Regex.Replace(text, @"^[•·●◆■▪\-\*\t\s\.\u2022\u00B7\u25AA\u25CF]+", "");
        return text.Trim();
    }


    // 已知的4个分段关键词，可按实际文档再补充
    private static readonly string[] SectionKeywords =
    {
      "需求背景", "技术可行性", "系统关联性", "实现目标"
    };

    private static readonly Regex LeadingNumberRegex =
        new(@"^[\s0-9一二三四五六七八九十\(\)（）\.．、]{1,6}", RegexOptions.Compiled);

    private bool TryMatchSection(string line, out string sectionName, out string prefix)
    {
        var numMatch = LeadingNumberRegex.Match(line);
        prefix = numMatch.Success ? numMatch.Value.Trim() : "";   // 例如 "1）"

        string stripped = LeadingNumberRegex.Replace(line, "");
        stripped = stripped.TrimEnd(':', '：', ' ', '\t');

        foreach (var kw in SectionKeywords)
        {
            if (stripped.StartsWith(kw))
            {
                sectionName = kw;
                return true;
            }
        }

        sectionName = null;
        return false;
    }

    public List<ParsedStoryRequirement> ParseLinesToRequirements(List<string> lines)
    {
        var resultList = new List<ParsedStoryRequirement>();
        ParsedStoryRequirement currentStory = null;
        var mdBuilder = new StringBuilder();
        var specBuilder = new StringBuilder();

        bool isInBackgroundSection = false;
        bool isInSystemRelationSection = false; // 标记是否在系统关联性段落

        foreach (var rawLine in lines)
        {
            var line = CleanWordArtifacts(rawLine);
            if (string.IsNullOrWhiteSpace(line)) continue;

            // A. 匹配需求大标题 (如 需求22906：xxxx)
            var storyMatch = StoryTitleRegex.Match(line);
            if (storyMatch.Success)
            {
                if (currentStory != null)
                {
                    currentStory.MarkdownAnalysis = mdBuilder.ToString().Trim();
                    currentStory.SpecDescription = specBuilder.ToString().Trim();
                    resultList.Add(currentStory);
                }

                int.TryParse(storyMatch.Groups[1].Value, out int id);
                string title = storyMatch.Groups[2].Value.Trim();

                currentStory = new ParsedStoryRequirement
                {
                    StoryId = id,
                    Title = string.IsNullOrEmpty(title) ? $"需求 #{id}" : title
                };

                mdBuilder.Clear();
                specBuilder.Clear();
                isInBackgroundSection = false;
                isInSystemRelationSection = false;

                // 不要要需求标题
                //mdBuilder.AppendLine($"## 需求 {id}：{currentStory.Title}\n");
                continue;
            }

            if (currentStory == null) continue;

            if (TryMatchSection(line, out var secName, out var prefix))
            {
                mdBuilder.AppendLine($"\n### {prefix}{secName}\n");   // → ### 1）需求背景

                isInBackgroundSection = secName.Contains("背景") || secName.Contains("目标");
                isInSystemRelationSection = secName.Contains("系统关联");
                continue;
            }

            // C. 匹配标准属性键值对 (提出角色：xxx)
            var kvMatch = KeyValueRegex.Match(line);
            if (kvMatch.Success)
            {
                string key = kvMatch.Groups[1].Value.Trim();
                string val = kvMatch.Groups[2].Value.Trim();

                mdBuilder.AppendLine($"- **{key}**：{val}");

                if (isInBackgroundSection)
                {
                    specBuilder.AppendLine($"{key}：{val}");
                }
                continue;
            }

            // D. 针对“系统关联性”这类没有 Key 的普通文本做智能格式规整
            if (isInSystemRelationSection)
            {
                mdBuilder.AppendLine($"- {line}");
            }
            else
            {
                // 其他普通补充说明，作为常规列表项或说明展示
                mdBuilder.AppendLine($"- {line}");
                if (isInBackgroundSection)
                {
                    specBuilder.AppendLine(line);
                }
            }
        }

        if (currentStory != null)
        {
            currentStory.MarkdownAnalysis = mdBuilder.ToString().Trim();
            currentStory.SpecDescription = specBuilder.ToString().Trim();
            resultList.Add(currentStory);
        }

        return resultList;
    }

    #endregion

}
