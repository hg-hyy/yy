using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Shared.Helpers;

/// <summary>
/// 需求分析纪要的轻量解析（2026-11-10）。
///
/// <para><b>为什么单独一个类</b>：HelloView（首页展示）与 ConfigView（产品配置页的
/// 「根据需求分析创建产品/版本」按钮）都要从同一份纪要里取「版本号 + 定版时间」，
/// 解析口径必须一致，不能各写一套正则。</para>
///
/// <para>实测样例（国产数采网关需求分析.docx）：</para>
/// <code>
/// 会议结论：
/// 1.	定版本时间11月30日;对应版本号同步更新为: V3.0.261130;
/// </code>
/// </summary>
public static class RequirementDocParser
{
    /// <summary>带上下文的版本号（"版本号同步更新为: V3.0.261130"）。</summary>
    private static readonly Regex VersionNearKeyword = new(
        @"(?:版本号[^:：\n]{0,16}[:：]|同步更新为\s*[:：]?)\s*(V\d+(?:\.\d+)+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>兜底：正文里任意位置的 Vx.y.z 形态。</summary>
    private static readonly Regex VersionAny = new(
        @"(?<![A-Za-z0-9])(V\d+\.\d+(?:\.\d+){0,2})(?![0-9])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>定版时间：定版本时间11月30日 / 定版时间：2026年11月30日。</summary>
    private static readonly Regex DueDate = new(
        @"定版(?:本)?时间\s*[:：]?\s*(?:(\d{4})\s*年)?\s*(\d{1,2})\s*月\s*(\d{1,2})\s*[日号]",
        RegexOptions.Compiled);

    /// <summary>
    /// 从纪要全文解析会议结论里的版本号与定版时间；解析不到返回 null（调用方决定如何提示）。
    /// </summary>
    public static (string? VersionNumber, DateTime? DueDate) ParseMeetingConclusion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, null);

        string? version = null;
        var near = VersionNearKeyword.Match(text);
        if (near.Success)
        {
            version = near.Groups[1].Value.ToUpperInvariant();
        }
        else
        {
            var any = VersionAny.Match(text);
            if (any.Success) version = any.Groups[1].Value.ToUpperInvariant();
        }

        DateTime? due = null;
        var date = DueDate.Match(text);
        if (date.Success)
        {
            var year = date.Groups[1].Success ? int.Parse(date.Groups[1].Value) : DateTime.Now.Year;
            var month = int.Parse(date.Groups[2].Value);
            var day = int.Parse(date.Groups[3].Value);

            // 没写年份时：月份明显小于当前月（如 1 月定的 12 月版本）视为明年
            if (!date.Groups[1].Success && month < DateTime.Now.Month - 6) year += 1;

            try
            {
                due = new DateTime(year, month, day);
            }
            catch (ArgumentOutOfRangeException)
            {
                due = null;
            }
        }

        return (version, due);
    }

    /// <summary>
    /// 从需求文档文件名猜产品名：<c>261023_需求分析纪要_(035)国产数采网关需求分析.docx</c> → <c>国产数采网关</c>。
    /// 只作为「工作区里还没有任何产品」时的兜底；有产品时一律以用户选中的产品为准。
    /// </summary>
    public static string? GuessProductName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;

        var name = Path.GetFileNameWithoutExtension(fileName);

        name = Regex.Replace(name, @"^\d{6,8}[_\-—\s]*", "");          // 前缀日期 261023_
        name = Regex.Replace(name, @"[（(]\d+[)）]", "");               // 文档编号 (035)
        name = Regex.Replace(name, @"需求分析纪要|需求分析|需求说明书|需求规格说明书|需求文档|需求", "");
        name = Regex.Replace(name, @"^[_\-—\s]+|[_\-—\s]+$", "");      // 残留分隔符

        return name.Length >= 2 ? name : null;
    }

    /// <summary>
    /// 读取需求文档正文（docx 走 zip + word/document.xml；md/txt 直接读）。
    /// 与 HelloViewModel 原来的私有实现同源，抽到公共层避免两处口径不一致。
    /// </summary>
    public static string ReadDocumentText(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return "";

        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".docx" => ReadDocxText(filePath),
            ".md" or ".txt" => File.ReadAllText(filePath),
            _ => ""
        };
    }

    /// <summary>docx 是 zip 包，正文在 word/document.xml 的段落里。</summary>
    public static string ReadDocxText(string filePath)
    {
        using var archive = ZipFile.OpenRead(filePath);
        var entry = archive.GetEntry("word/document.xml");
        if (entry == null) return "";

        using var stream = entry.Open();
        var document = XDocument.Load(stream);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var builder = new StringBuilder();
        foreach (var paragraph in document.Descendants(w + "p"))
        {
            string text = string.Concat(paragraph.Descendants(w + "t").Select(node => node.Value));
            if (!string.IsNullOrWhiteSpace(text)) builder.AppendLine(text);
        }
        return builder.ToString();
    }
}
