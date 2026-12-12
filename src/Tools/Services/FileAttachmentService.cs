using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using System.Text;

namespace Tools.Services;

public enum AttachmentType { Text, Image, Pdf, Word }

public class FileAttachment
{
    public string FilePath { get; set; }
    public string FileName { get; set; }
    public AttachmentType Type { get; set; }
    public string TextContent { get; set; }   // Text/Word 用
    public string Base64Content { get; set; } // Image/PDF 用
    public string MediaType { get; set; }     // image/jpeg、application/pdf 等
}

public static class FileAttachmentService
{
    public static FileAttachment Process(string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLower();
        string fileName = Path.GetFileName(filePath);

        return ext switch
        {
            ".txt" or ".md" or ".csv" => new FileAttachment
            {
                FilePath = filePath,
                FileName = fileName,
                Type = AttachmentType.Text,
                TextContent = File.ReadAllText(filePath, Encoding.UTF8)
            },

            ".docx" => new FileAttachment
            {
                FilePath = filePath,
                FileName = fileName,
                Type = AttachmentType.Word,
                TextContent = ExtractWordText(filePath)
            },

            ".pdf" => new FileAttachment
            {
                FilePath = filePath,
                FileName = fileName,
                Type = AttachmentType.Pdf,
                Base64Content = Convert.ToBase64String(File.ReadAllBytes(filePath)),
                MediaType = "application/pdf"
            },

            ".png" => new FileAttachment
            {
                FilePath = filePath,
                FileName = fileName,
                Type = AttachmentType.Image,
                Base64Content = Convert.ToBase64String(File.ReadAllBytes(filePath)),
                MediaType = "image/png"
            },

            ".jpg" or ".jpeg" => new FileAttachment
            {
                FilePath = filePath,
                FileName = fileName,
                Type = AttachmentType.Image,
                Base64Content = Convert.ToBase64String(File.ReadAllBytes(filePath)),
                MediaType = "image/jpeg"
            },

            _ => new FileAttachment
            {
                FilePath = filePath,
                FileName = fileName,
                Type = AttachmentType.Text,
                TextContent = $"[不支持的文件类型: {ext}]"
            }
        };
    }

    private static string ExtractWordText(string filePath)
    {
        var sb = new StringBuilder();
        using var doc = WordprocessingDocument.Open(filePath, false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body == null) return string.Empty;

        // ✅ 按段落提取，保留换行结构
        foreach (var para in body.Descendants<Paragraph>())
        {
            string paraText = para.InnerText.Trim();
            if (!string.IsNullOrEmpty(paraText))
                sb.AppendLine(paraText);
        }

        return sb.ToString();
    }
}
