using Core.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Newtonsoft.Json.Linq;

namespace Agent.Rag;

/// <summary>OCR 运行参数（由 <c>ConfigModel</c> 投影而来，不在 Rag 层直接读配置）。</summary>
public sealed class OcrOptions
{
    /// <summary>完整的 chat/completions 地址，如 http://host:9933/v1/chat/completions。</summary>
    public string Endpoint { get; init; } = "";

    public string ApiKey { get; init; } = "";

    /// <summary>视觉模型名（必须支持 image_url 输入）。</summary>
    public string Model { get; init; } = "";

    /// <summary>单份文档最多识别多少张图（防止一份 200 页的方案把索引拖成半小时）。</summary>
    public int MaxImagesPerDoc { get; init; } = 30;

    public int TimeoutSeconds { get; init; } = 90;

    public bool IsUsable => !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(Model);
}

/// <summary>
/// 把 docx 抽成纯文本，并把**图片里的文字**也抽出来（2026-11-05）。
///
/// <para><b>为什么必须做</b>：现场的方案/报告大量内容是截图（11MB 的《安全测试方案》正文只有 2 千字，
/// 其余 9 张图全是截图）。只抽 w:t 的话，RAG 里根本没有这些信息 —— 检索分数低不是模型差，是语料缺。</para>
///
/// <para><b>做法</b>：段落里出现图片就在该位置插入 <c>[图N]</c> 占位，OCR 完成后把文字回填到占位处，
/// 这样图片文字与上下文保持邻近（而不是全堆到文末，检索时会和所在章节脱节）。</para>
///
/// <para><b>失败策略</b>：单图失败/超时只记日志，不影响整份文档入库；OCR 未配置时退化为纯文本抽取。</para>
/// </summary>
public static class DocxOcrExtractor
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false })
    {
        // 单张图可能几十秒（本地视觉模型），逐图超时在下面单独控制
        Timeout = TimeSpan.FromMinutes(3),
    };

    /// <summary>抽取文本；<paramref name="ocr"/> 为 null 或不可用时只抽正文。</summary>
    public static async Task<string> ExtractAsync(string path, OcrOptions? ocr, CancellationToken ct = default)
    {
        string text;
        List<ImageBlob> images;

        try
        {
            (text, images) = ExtractTextWithPlaceholders(path);
        }
        catch (Exception ex)
        {
            Core.Services.LogService.Instance.AddLog("RAG",
                $"docx 解析失败 {Path.GetFileName(path)}：{ex.Message}", "warning");
            return "";
        }

        if (ocr == null || !ocr.IsUsable || images.Count == 0)
            return text;

        var limit = Math.Min(images.Count, Math.Max(0, ocr.MaxImagesPerDoc));
        if (images.Count > limit)
        {
            Core.Services.LogService.Instance.AddLog("RAG",
                $"{Path.GetFileName(path)}：{images.Count} 张图，超过上限 {limit}，只识别前 {limit} 张", "info");
        }

        var done = 0;
        foreach (var img in images.Take(limit))
        {
            ct.ThrowIfCancellationRequested();

            var ocrText = await OcrOneAsync(ocr, img, ct);
            if (string.IsNullOrWhiteSpace(ocrText)) continue;

            done++;
            // 回填到占位处，保持与所在段落邻近
            text = text.Replace($"[图{img.Index}]", $"[图{img.Index}] {CleanOcr(ocrText)}");
        }

        Core.Services.LogService.Instance.AddLog("RAG",
            $"OCR {Path.GetFileName(path)}：识别 {done}/{limit} 张图", "info");

        return text;
    }

    private sealed record ImageBlob(int Index, byte[] Bytes, string ContentType);

    /// <summary>同步抽出正文 + 图片；图片位置写入 <c>[图N]</c> 占位。</summary>
    private static (string Text, List<ImageBlob> Images) ExtractTextWithPlaceholders(string path)
    {
        var sb = new StringBuilder();
        var blobs = new List<ImageBlob>();

        using var doc = WordprocessingDocument.Open(path, false);
        var main = doc.MainDocumentPart;
        var body = main?.Document?.Body;
        if (body == null || main == null) return ("", blobs);

        var imageIndex = 0;

        foreach (var el in body.Descendants())
        {
            switch (el)
            {
                case Table tbl:
                    foreach (var row in tbl.Descendants<TableRow>())
                    {
                        var cells = row.Elements<TableCell>()
                            .Select(c => (c.InnerText ?? "").Trim().Replace("\n", " "));
                        sb.AppendLine("| " + string.Join(" | ", cells) + " |");
                    }
                    sb.AppendLine();
                    break;

                case Paragraph p when !p.Ancestors<Table>().Any():
                    // ★ 2026-11-20：目录段落不进库。旧实现把整份 TOC 抽成
                    //   "1产品概述 PAGEREF _Toc230187790 \h 4" 这类行：一份 2.8k 字的规格书里
                    //   近 600 字是页码，既挤掉正文块，又让"查规格"命中一堆目录行（实测 top3 全是 TOC）。
                    //   判据：段落样式 TOC1/TOC2… 或段内有 PAGEREF 域代码。
                    var styleId = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
                    if (styleId != null && styleId.StartsWith("TOC", StringComparison.OrdinalIgnoreCase))
                        break;
                    if (p.Descendants<FieldCode>()
                         .Any(f => (f.Text ?? "").Contains("PAGEREF", StringComparison.OrdinalIgnoreCase)))
                        break;

                    var line = p.InnerText?.Trim() ?? "";

                    // 段落内的图片两种存法都要认：
                    //   · w:drawing（DrawingML，现代 Word 粘贴位图）→ a:blip/@r:embed
                    //   · w:pict / v:imagedata（VML，老文档与 Visio 粘贴常见）→ @r:id
                    // 实测这批判方案全走 VML，只认 drawing 会一张都抓不到。
                    var rids = new List<string>();
                    foreach (var d in p.Descendants<DocumentFormat.OpenXml.Wordprocessing.Drawing>())
                    {
                        var rid = d.Descendants<DocumentFormat.OpenXml.Drawing.Blip>()
                                   .FirstOrDefault()?.Embed?.Value;
                        if (rid != null) rids.Add(rid);
                    }
                    foreach (var v in p.Descendants<DocumentFormat.OpenXml.Vml.ImageData>())
                    {
                        var rid = v.RelationshipId?.Value;
                        if (rid != null) rids.Add(rid);
                    }

                    if (rids.Count > 0)
                    {
                        var marks = new StringBuilder();
                        foreach (var rid in rids)
                        {
                            imageIndex++;
                            marks.Append($" [图{imageIndex}]");

                            if (main.GetPartById(rid) is not ImagePart part) continue;

                            using var stream = part.GetStream();
                            using var ms = new MemoryStream();
                            stream.CopyTo(ms);
                            var raw = ms.ToArray();

                            // EMF/WMF 是矢量格式，视觉模型不认，先栅格化成 PNG
                            var png = ToRasterPng(raw, part.ContentType);
                            if (png == null)
                            {
                                Core.Services.LogService.Instance.AddLog("RAG",
                                    $"图{imageIndex} 无法转成位图（{part.ContentType}），跳过 OCR", "warning");
                                continue;
                            }

                            blobs.Add(new ImageBlob(imageIndex, png, "image/png"));
                        }
                        line += marks.ToString();
                    }

                    // 标题段落打上章节标记（RagIndexer.PeelSection 会把它转成 Section 元数据）
                    var isHeading = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value
                                        ?.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) == true
                                    || p.ParagraphProperties?.OutlineLevel?.Val?.Value != null;

                    if (!string.IsNullOrWhiteSpace(line))
                        sb.AppendLine(isHeading ? "#S# " + line : line);
                    break;
            }
        }

        return (sb.ToString(), blobs);
    }

    /// <summary>
    /// 把图片字节转成位图 PNG。位图原样返回；EMF/WMF 用 GDI+ 渲染（视觉模型只认 png/jpg）。
    /// 返回 null = 转换失败，调用方会跳过这张图而不是让整份文档失败。
    /// </summary>
    private static byte[]? ToRasterPng(byte[] bytes, string contentType)
    {
        var ct = (contentType ?? "").ToLowerInvariant();
        if (ct.Contains("png") || ct.Contains("jpeg") || ct.Contains("jpg") || ct.Contains("bmp") || ct.Contains("gif"))
            return bytes;

        // ★ 2026-12-06：GDI+（System.Drawing）只有 Windows 有实现，而 Agent 现在是 net10.0。
        //   Linux 上必须直接放弃这张图 —— 调用方本来就把 null 当"跳过这张"，
        //   不放弃的话运行期是 PlatformNotSupportedException，编译期是 CA1416。
        //   判据要带版本：`IsWindows()` 只保证"windows"，而 GDI+ 标的是 `windows 6.1+`，
        //   用不带版本的重载分析器照样报 CA1416（实测）。
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) return null;

        try
        {
            using var src = System.Drawing.Image.FromStream(new MemoryStream(bytes));

            // 小图（logo、图标）识别不出东西，却同样要占一次模型调用 —— 直接跳过
            if (Math.Max(src.Width, src.Height) < 120)
                return null;

            // 控制长边：太大浪费 token，太小 OCR 看不清，1600 是经验值
            const int maxSide = 1600;
            var scale = Math.Min(1.0, maxSide / (double)Math.Max(src.Width, src.Height));
            var w = Math.Max(1, (int)(src.Width * scale));
            var h = Math.Max(1, (int)(src.Height * scale));

            using var bmp = new System.Drawing.Bitmap(w, h);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.Clear(System.Drawing.Color.White);   // EMF 背景透明，必须铺白底否则 OCR 看到黑底
                g.DrawImage(src, 0, 0, w, h);
            }

            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            Core.Services.LogService.Instance.AddLog("RAG", $"图片栅格化失败：{ex.Message}", "warning");
            return null;
        }
    }

    /// <summary>调视觉模型识别一张图；失败返回 null（调用方跳过）。</summary>
    private static async Task<string?> OcrOneAsync(OcrOptions ocr, ImageBlob img, CancellationToken ct)
    {
        try
        {
            var dataUrl = $"data:{img.ContentType};base64,{Convert.ToBase64String(img.Bytes)}";
            var payload = new
            {
                model = ocr.Model,
                temperature = 0,
                max_tokens = 2000,
                messages = new object[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new
                            {
                                type = "text",
                                text = "提取这张图中的全部文字，保持原有的行与层级结构；表格按行输出、列用 | 分隔。"
                                     + "只输出文字本身，不要解释、不要总结、不要加“图片内容如下”这类前后缀。图中没有文字就输出空。",
                            },
                            new { type = "image_url", image_url = new { url = dataUrl } },
                        },
                    },
                },
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, ocr.Endpoint)
            {
                Content = new StringContent(Newtonsoft.Json.JsonConvert.SerializeObject(payload),
                    Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(ocr.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ocr.ApiKey);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, ocr.TimeoutSeconds)));

            using var resp = await Http.SendAsync(req, timeoutCts.Token);
            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);

            if (!resp.IsSuccessStatusCode)
            {
                Core.Services.LogService.Instance.AddLog("RAG",
                    $"OCR 图{img.Index} 失败 {(int)resp.StatusCode}：{(body.Length > 150 ? body[..150] : body)}", "warning");
                return null;
            }

            var jo = JObject.Parse(body);
            return jo["choices"]?[0]?["message"]?["content"]?.ToString();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Core.Services.LogService.Instance.AddLog("RAG",
                $"OCR 图{img.Index} 超过 {ocr.TimeoutSeconds}s 未返回，跳过", "warning");
            return null;
        }
        catch (Exception ex)
        {
            Core.Services.LogService.Instance.AddLog("RAG",
                $"OCR 图{img.Index} 异常：{ex.Message}", "warning");
            return null;
        }
    }

    /// <summary>去掉模型爱加的客套前后缀与代码围栏，避免污染检索块。</summary>
    private static string CleanOcr(string text)
    {
        var t = text.Trim();
        if (t.StartsWith("```")) t = t.Trim('`').Trim();
        foreach (var prefix in new[] { "图片内容如下：", "图片中的文字如下：", "以下是图片中的文字：" })
            if (t.StartsWith(prefix, StringComparison.Ordinal)) t = t[prefix.Length..].TrimStart();
        return t.Replace("\r\n", " ").Replace("\n", " ");
    }
}
