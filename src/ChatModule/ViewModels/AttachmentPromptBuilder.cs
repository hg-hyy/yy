using System.IO;
using System.Text;
using Core.Models;
using Tools.Services;

namespace ChatModule.ViewModels;

/// <summary>
/// 附件 → 发给模型的载荷（正文内联 / 图片路径）。
/// 从 ChatPanelViewModel.PrepareMultimodalPrompt 抽出来：这条分派表是「拖进来的文件到底能不能被
/// AI 看见」的唯一真源，必须能脱离 WPF 与 DI 容器单测。
///
/// 三条分支都必须交代清楚：**读得出正文**、**读不出正文（说明原因 + 给路径）**、
/// **类型不认识（给路径）**。任何一条落到"什么都不拼"就是静默丢附件 —— 用户看到气泡上有文件名，
/// AI 却回一句"请把文档内容发我"，线上报障正是这个（2026-11-04：拖 docx 生成测试方案）。
/// </summary>
public static class AttachmentPromptBuilder
{
    /// <summary>单文件内联上限（字符）。抽取器自身允许 40 万字，整份塞进 prompt 会挤爆上下文，反而变成请求失败。</summary>
    public const int MaxInlineChars = 60_000;

    /// <summary>当纯文本直接读的文件（沿用历史白名单，行为不变）。</summary>
    private static readonly string[] PlainTextExts = [".txt", ".md", ".json", ".py", ".cs", ".js"];

    /// <summary>
    /// 需要走抽取器的文档体裁（与 SosTextExtractor.SupportedExtensions 对齐）。
    /// .doc/.ppt 不在那份清单里但单独列出：老二进制格式要给出「另存为 docx/pptx」的明确原因，
    /// 而不是落进"不认识"的分支。
    /// </summary>
    private static readonly string[] DocumentExts =
    [
        ".docx", ".xlsx", ".xls", ".pptx", ".pdf", ".csv", ".xml", ".html", ".htm",
        ".log", ".ini", ".yml", ".yaml", ".sql", ".config", ".doc", ".ppt",
    ];

    public static bool IsPlainTextExt(string? ext) => PlainTextExts.Contains(ext ?? "", StringComparer.OrdinalIgnoreCase);

    public static bool IsDocumentExt(string? ext) => DocumentExts.Contains(ext ?? "", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="glmActive"/>：GLM coding 端点的 messages.content 只接受 type="text"，
    /// 多模态消息会被拒 400 code 1210（curl 实测 + Tests/tools/verify-glm-1214 同结论），
    /// 所以此时图片降级成文字说明。
    /// 返回的 <paramref name="unread"/> 是"没能给出正文"的文件名，调用方据此写日志。
    /// </summary>
    public static async Task<(string Prompt, List<string> Images, List<string> Unread, int SkippedImageCount)> BuildAsync(
        string originalText, IReadOnlyList<UploadedFileModel> files, bool glmActive)
    {
        var images = new List<string>();
        var skippedImages = new List<string>();
        var unread = new List<string>();
        if (files.Count == 0) return (originalText, images, unread, 0);

        var sb = new StringBuilder(originalText);
        var textFiles = new StringBuilder();

        foreach (var file in files)
        {
            string ext = Path.GetExtension(file.FilePath);

            if (IsPlainTextExt(ext))
            {
                try
                {
                    var content = await File.ReadAllTextAsync(file.FilePath);
                    textFiles.AppendLine($"\n[文件: {file.FileName}]\n{Clamp(content)}");
                }
                catch (Exception ex)
                {
                    textFiles.AppendLine($"\n[文件: {file.FileName}] (读取失败: {ex.Message})\n本地路径：{file.FilePath}");
                    unread.Add(file.FileName);
                }
            }
            else if (ChatAttachment.IsImageFile(file.FilePath))
            {
                if (glmActive) skippedImages.Add(file.FileName);
                else images.Add(file.FilePath);
            }
            else if (IsDocumentExt(ext))
            {
                string body = "";
                string failure = "";
                try
                {
                    var data = await File.ReadAllBytesAsync(file.FilePath);
                    var extracted = SosTextExtractor.Extract(file.FileName, data);
                    body = extracted.Body;
                    failure = extracted.Error;
                }
                catch (Exception ex)
                {
                    failure = $"{ex.GetType().Name}: {ex.Message}";
                }

                if (string.IsNullOrEmpty(failure) && body.Length == 0)
                    failure = "文档里没有可抽取的文字（可能是扫描件或纯图片）";

                if (!string.IsNullOrEmpty(failure))
                {
                    textFiles.AppendLine(
                        $"\n[文件: {file.FileName}] 未能读出正文：{failure}\n本地路径：{file.FilePath}\n"
                        + "（这份附件的正文没有送到你手上。请如实告诉用户读不出来以及原因，"
                        + "不要假装看过内容；确实需要时可以用本地路径自行处理。）");
                    unread.Add(file.FileName);
                }
                else
                {
                    textFiles.AppendLine($"\n[文件: {file.FileName}]\n{Clamp(body)}");
                }
            }
            else
            {
                textFiles.AppendLine(
                    $"\n[文件: {file.FileName}]（{ext} 这类文件本产品暂不解析正文）本地路径：{file.FilePath}");
                unread.Add(file.FileName);
            }
        }

        if (textFiles.Length > 0)
            sb.AppendLine("\n\n--- 附件上下文 ---").Append(textFiles);
        if (images.Count > 0)
            sb.AppendLine($"\n\n（随消息附带 {images.Count} 张图片：{string.Join("、", images.Select(Path.GetFileName))}）");
        if (skippedImages.Count > 0)
            sb.AppendLine($"\n\n⚠ 当前激活模型（GLM）不支持图片输入，以下图片未发送：{string.Join("、", skippedImages)}。"
                + "如需识图，请在「AI 配置」切换到支持视觉的模型（如 qwen-max / gpt-4o），或用文字描述图片内容。");

        return (sb.ToString(), images, unread, skippedImages.Count);
    }

    private static string Clamp(string content)
        => content.Length <= MaxInlineChars
            ? content
            : content[..MaxInlineChars]
              + $"\n…（正文共 {content.Length} 字，此处只送到 {MaxInlineChars} 字；"
              + "后面还有内容，需要哪一部分请让用户指明或分段再发）";
}
