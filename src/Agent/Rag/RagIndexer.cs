using Agent.Services;
using Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Agent.Rag;

#region Rag

public sealed class RagFileIndex
{
    public string FilePath { get; set; } = "";
    public string Hash { get; set; } = "";
}

public sealed class DocumentationChunk
{
    [VectorStoreKey]
    public Guid Id { get; set; } = Guid.NewGuid();

    [VectorStoreData]
    public string? SourceName { get; set; }

    [VectorStoreData]
    public string? SourceLink { get; set; }

    [VectorStoreData]
    public string? Text { get; set; }

    /// <summary>
    /// 所属章节（如「3.2 测试环境」）。回答问题时要能指出处，只有文件名不够 —— 用户没法核对。
    /// docx 取 Heading 样式，md 取 # 行，pdf 取页码。
    /// </summary>
    [VectorStoreData]
    public string? Section { get; set; }

    // ★ 2026-11-04：维度必须与 embedding 模型输出、InitializeRagAsync 的 schemaDim 三者一致。
    //   1024 = bge-m3（llama.cpp 常用）；换模型（nomic 768 / text-embedding-3-small 1536）要同步改这里，
    //   否则写入会失败——启动时的维度探测会提前报错并禁用 RAG，而不是跑到一半才炸。
    [VectorStoreVector(1024)]
    public ReadOnlyMemory<float> Embedding { get; set; }
}

/// <summary>一次索引的账：给"拉了文档到底进没进库"一个可核对的答案（工具返回与日志共用）。</summary>
public sealed class RagIndexReport
{
    public int Files { get; set; }          // 目录里可索引的文件数
    public int Indexed { get; set; }        // 本次真正重建的文件数
    public int Skipped { get; set; }        // 内容未变而跳过
    public int Removed { get; set; }        // 已从目录消失、连带清块
    public int Failed { get; set; }
    public int Chunks { get; set; }         // 本次写入的块数
    public string DocsDirectory { get; set; } = "";

    public string Summary() =>
        $"目录 {Files} 个文件：新索引/重建 {Indexed}，未变跳过 {Skipped}，移除 {Removed}，失败 {Failed}，写入 {Chunks} 块";
}

public static class RagIndexer
{
    /// <summary>可索引的后缀（与 <c>ExtractTextAsync</c> 同源；知识库工具用它做前置校验）。</summary>
    public static readonly string[] SupportedExtensions = [".md", ".txt", ".docx", ".pdf"];

    public static async Task<RagIndexReport> UpdateIndexAsync(
        VectorStoreCollection<Guid, DocumentationChunk> collection,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        Agent.Rag.OcrOptions? ocr = null,
        Agent.Rag.TranslateOptions? translate = null,
        string? docsDirectory = null,
        string? indexFilePath = null,
        string? ftsDbPath = null)
    {
        var docsDir = string.IsNullOrWhiteSpace(docsDirectory)
            ? Core.Services.DataRoot.KnowledgeBase   // 2026-12-02：Docs → KnowledgeBase
            : docsDirectory;

        if (!Directory.Exists(docsDir)) Directory.CreateDirectory(docsDir);

        var report = new RagIndexReport { DocsDirectory = docsDir };
        // ★ 2026-11-20：清单必须跟着**文档目录**走，而不是永远写 AppDataRoot。
        //   否则换个 Docs 目录（运行时导入/离线探针）时清单与实际库错位：
        //   清单里没有的文件会被当成新文件，而 existing==null 又不会清旧块 ⇒ 同一份文档索引两遍。
        var indexFile = string.IsNullOrWhiteSpace(indexFilePath)
            ? Path.Combine(AgentService.AppDataRoot, "rag-index.json")
            : indexFilePath;
        var fileIndex = File.Exists(indexFile)
            ? JsonConvert.DeserializeObject<List<RagFileIndex>>(File.ReadAllText(indexFile)) ?? new()
            : new List<RagFileIndex>();

        // ★ 2026-11-04：索引源不再只认 .md —— 现场文档大多是 docx/pdf。
        //   向量库本身不挑格式（它存的是文本块），卡点在"抽文本"，这里补上。
        //   .doc（旧二进制）仍不支持：请先另存为 .docx。
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ext in SupportedExtensions) allowed.Add(ext);
        // 2026-12-04（调研报告 ②）：本次索引到的段落，最后一次性写进 FTS5。
        // 单独收集而不是逐块写库：每块开一次连接 + 事务会把索引拖慢 2~3 倍。
        var ftsRows = new List<(string Source, string Text, string? Section)>();

        var files = Directory.GetFiles(docsDir, "*.*", SearchOption.AllDirectories)
            .Where(f => allowed.Contains(Path.GetExtension(f)))
            .ToArray();
        report.Files = files.Length;

        if (files.Length == 0)
        {
            Debug.WriteLine($"[RAG] {docsDir} 下没有可索引的文件（支持 .md/.txt/.docx/.pdf）");
        }

        // ★ 2026-11-05：删除的文档必须从库里清掉。旧实现只增不删，
        //   删掉/改名后的文件块会永久留着，检索还会返回"已经不存在的文档"。
        var present = new HashSet<string>(files.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        foreach (var gone in fileIndex.Where(x => !present.Contains(x.FilePath)).ToList())
        {
            var removed = await DeleteChunksAsync(collection, gone.FilePath);
            fileIndex.Remove(gone);
            report.Removed++;

            if (ftsDbPath != null)
                RagFtsStore.DeleteBySource(ftsDbPath, Path.GetFileNameWithoutExtension(gone.FilePath));
            Core.Services.LogService.Instance.AddLog("RAG",
                $"文档已移除，清理 {removed} 个旧块：{Path.GetFileName(gone.FilePath)}", "info");
        }

        foreach (var file in files)
        {
            var fullPath = Path.GetFullPath(file);
            var hash = ComputeFileHash(fullPath);

            var existing = fileIndex.FirstOrDefault(x => x.FilePath.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
            if (existing != null && existing.Hash == hash) { report.Skipped++; continue; } // 跳过未修改文件

            // ★ 文档改过：先删旧块再写新块。块 Id 是随机 Guid，Upsert 不会覆盖旧版本，
            //   不清的话"改一次多一份"，检索会同时命中新旧两版。
            if (existing != null)
            {
                var stale = await DeleteChunksAsync(collection, fullPath);
                if (stale > 0)
                    Core.Services.LogService.Instance.AddLog("RAG",
                        $"文档已更新，清理 {stale} 个旧块后重建：{Path.GetFileName(fullPath)}", "debug");
            }

            // 先清掉本文件上一版的 FTS 行 —— 块 Id 是随机 Guid，不按来源清会"改一次多一份"，
            // 检索同时命中新旧两版（与 DeleteChunksAsync 同一理由）。
            if (ftsDbPath != null)
                RagFtsStore.DeleteBySource(ftsDbPath, Path.GetFileNameWithoutExtension(fullPath));

            try
            {
                var content = await ExtractTextAsync(fullPath, ocr);
                if (string.IsNullOrWhiteSpace(content))
                {
                    report.Failed++;
                    Debug.WriteLine($"[RAG] 跳过（抽取不到文本，可能是扫描件）：{Path.GetFileName(fullPath)}");
                    continue;
                }

                // ★ 2026-11-04：chunk 从 2000 降到 400。远端 embedding 服务的**物理批只有 512 token**
                //   （800 字中文 = 582 token 直接 500），2000 字的块根本发不出去。
                //   400 字留够余量，且中文 1 字≈1 token，单条稳定落在 512 以内。
                // ★ 入库翻译做在"文件级"而不是"块级"（2026-11-05）：
                //   逐块翻译会把 55 块全送进模型（中文块也白白翻一遍），实测索引从 100s 涨到 471s。
                //   正确做法：先判断整份文档是否英文，只对英文文档分段翻译一次，再分块嵌入。
                content = await TranslateDocumentIfNeededAsync(content, translate);

                var chunks = ChunkMarkdown(content, 400, 80);

                // 批量在这里没有意义：512 token 的物理批只装得下 1 条 400 字块。
                // 留着 batchSize 是为了将来换更大 batch 的服务端时改一个数就行。
                const int batchSize = 1;
                string? lastSection = null;

                for (var i = 0; i < chunks.Count; i += batchSize)
                {
                    // 章节标记随文本走：块里没有标记时沿用上一块的章节（跨块的内容归到同一节）
                    var (chunkBody, section) = PeelSection(chunks[i], lastSection);
                    lastSection = section;
                    if (string.IsNullOrWhiteSpace(chunkBody)) continue;

                    var batch = new List<string> { chunkBody };
                    Microsoft.Extensions.AI.GeneratedEmbeddings<Microsoft.Extensions.AI.Embedding<float>> embeddings;
                    try
                    {
                        embeddings = await embeddingGenerator.GenerateAsync(batch);
                    }
                    catch (Exception ex)
                    {
                        // 单块失败不能把整份文档废掉：记下来继续下一块
                        Core.Services.LogService.Instance.AddLog("RAG",
                            $"块索引失败（{Path.GetFileName(fullPath)} 第 {i / batchSize + 1} 批）：{ex.Message}", "warning");
                        continue;
                    }

                    for (var j = 0; j < batch.Count && j < embeddings.Count; j++)
                    {
                        await collection.UpsertAsync(new DocumentationChunk
                        {
                            Id = Guid.NewGuid(),
                            SourceName = Path.GetFileNameWithoutExtension(fullPath),
                            SourceLink = fullPath,
                            Text = batch[j],
                            Section = section,
                            Embedding = embeddings[j].Vector
                        });

                        // ★ 2026-12-04（调研报告 ②）：同段落写一份进 FTS5，检索时补一路 BM25。
                        //   向量对精确标识符（用例 ID / 错误码 / 路径）天然弱，而这正是测试场景的常见查询。
                        ftsRows.Add((Path.GetFileNameWithoutExtension(fullPath), batch[j], section));
                    }
                }

                if (existing == null) fileIndex.Add(new RagFileIndex { FilePath = fullPath, Hash = hash });
                else existing.Hash = hash;

                report.Indexed++;
                report.Chunks += chunks.Count;
                Debug.WriteLine($"[RAG] 已索引文件: {Path.GetFileName(file)}（{chunks.Count} 块）");
                Core.Services.LogService.Instance.AddLog("RAG",
                    $"索引 {Path.GetFileName(file)}：{chunks.Count} 块", "debug");
            }
            catch (Exception ex) { report.Failed++; Debug.WriteLine($"[RAG] 索引失败 {file}: {ex.Message}"); }
        }

        File.WriteAllText(indexFile, JsonConvert.SerializeObject(fileIndex));
                if (ftsDbPath != null && ftsRows.Count > 0)
        {
            try
            {
                int n = RagFtsStore.Upsert(ftsDbPath, ftsRows);
                Core.Services.LogService.Instance.AddLog("RAG",
                    $"BM25 索引写入 {n} 段（共收集 {ftsRows.Count}）", "debug");
            }
            catch (Exception ex)
            {
                // FTS5 不可用不能把整轮索引废掉 —— 退化成"只用向量检索"
                Core.Services.LogService.Instance.AddLog("RAG",
                    $"BM25 索引写入失败（本轮只建向量索引）：{ex.Message}", "warning");
            }
        }

return report;
    }

    /// <summary>
    /// 整份文档是英文时，分段译成中文（段大小 1200 字，避免超出翻译模型的上下文）。
    /// 中文文档直接原样返回 —— 这是"开关打开也不拖慢中文索引"的关键。
    /// </summary>
    private static async Task<string> TranslateDocumentIfNeededAsync(string content, Agent.Rag.TranslateOptions? translate)
    {
        if (translate == null || !translate.IsUsable) return content;
        if (!Agent.Rag.TextTranslator.LooksEnglish(content, translate.MinEnglishRatio)) return content;

        // 只译开头：够让中文提问命中这份文档，剩下的英文原文模型自己能读。
        // 全译的代价见 TranslateMaxCharsPerDoc 的注释（0.15s/字）。
        var budget = Math.Max(200, translate.MaxCharsPerDoc);
        var head = content.Length <= budget ? content : content[..budget];
        var tail = content.Length <= budget ? "" : content[budget..];

        var sb = new StringBuilder();
        foreach (var segment in SplitByLength(head, 500))
        {
            var zh = await Agent.Rag.TextTranslator.TranslateToChineseAsync(translate, segment);
            sb.AppendLine(string.IsNullOrWhiteSpace(zh) ? segment : zh);
        }

        if (tail.Length > 0) sb.Append(tail);

        Core.Services.LogService.Instance.AddLog("RAG",
            $"文档为英文，已译中前 {head.Length} 字（上限 {budget}），其余保留原文", "info");
        return sb.ToString();
    }

    /// <summary>按长度切段（尽量在换行处断开，避免把一句话劈成两半）。</summary>
    private static IEnumerable<string> SplitByLength(string text, int maxLen)
    {
        var start = 0;
        while (start < text.Length)
        {
            var len = Math.Min(maxLen, text.Length - start);
            if (start + len < text.Length)
            {
                var nl = text.LastIndexOf('\n', start + len - 1, len);
                if (nl > start + len / 2) len = nl - start + 1;
            }
            yield return text.Substring(start, len);
            start += len;
        }
    }

    /// <summary>markdown 标题行前打章节标记（与 docx 的 Heading 同一套标记，PeelSection 统一处理）。</summary>
    private static string MarkHeadings(string text)
    {
        var sb = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith('#'))
            {
                var title = trimmed.TrimStart('#').Trim();
                if (title.Length > 0) sb.AppendLine(SectionMark + " " + title);
                else sb.AppendLine(line);
            }
            else
            {
                sb.AppendLine(line);
            }
        }
        return sb.ToString();
    }

    /// <summary>按扩展名抽纯文本；抽不到返回空串（调用方会跳过并记日志）。</summary>
    private static async Task<string> ExtractTextAsync(string path, Agent.Rag.OcrOptions? ocr)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        switch (ext)
        {
            case ".md":
            case ".txt":
                return MarkHeadings(await File.ReadAllTextAsync(path));

            case ".docx":
                // 走带 OCR 的抽取器：图片位置的 [图N] 占位会被回填成识别出的文字
                return await Agent.Rag.DocxOcrExtractor.ExtractAsync(path, ocr);

            case ".pdf":
                return ExtractPdf(path);

            default:
                return "";
        }
    }

    /// <summary>docx → 行文本；表格输出成 markdown 行，保住列关系（OpenXml 只取 InnerText 会糊成一串）。</summary>
    private static string ExtractDocx(string path)
    {
        var sb = new StringBuilder();
        try
        {
            using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(path, false);
            var body = doc.MainDocumentPart?.Document?.Body;
            if (body == null) return "";

            // ★ 用 Descendants 而不是 Elements：只看直接子节点时，被内容控件/自定义 XML 包一层的
            //   段落会整段漏掉（实测 99k 字的方案只抽出 2.4k 字，进库 6 块）。
            //   表格单独输出成 markdown 行，表格内的段落靠 Ancestors 排除，避免重复。
            foreach (var el in body.Descendants())
            {
                switch (el)
                {
                    case DocumentFormat.OpenXml.Wordprocessing.Table tbl:
                        foreach (var row in tbl.Descendants<DocumentFormat.OpenXml.Wordprocessing.TableRow>())
                        {
                            var cells = row.Elements<DocumentFormat.OpenXml.Wordprocessing.TableCell>()
                                .Select(c => (c.InnerText ?? "").Trim().Replace("\n", " "));
                            sb.AppendLine("| " + string.Join(" | ", cells) + " |");
                        }
                        sb.AppendLine();
                        break;

                    case DocumentFormat.OpenXml.Wordprocessing.Paragraph p
                        when !p.Ancestors<DocumentFormat.OpenXml.Wordprocessing.Table>().Any():
                        var text = p.InnerText?.Trim();
                        if (!string.IsNullOrWhiteSpace(text)) sb.AppendLine(text);
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RAG] docx 抽取失败 {Path.GetFileName(path)}: {ex.Message}");
        }
        return sb.ToString();
    }

    /// <summary>pdf → 逐页文本（扫描件抽不到内容，会返回空）。</summary>
    private static string ExtractPdf(string path)
    {
        var sb = new StringBuilder();
        try
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
            var pageNo = 0;
            foreach (var page in pdf.GetPages())
            {
                pageNo++;
                sb.AppendLine(SectionMark + $" 第{pageNo}页");
                sb.AppendLine(page.Text);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RAG] pdf 抽取失败 {Path.GetFileName(path)}: {ex.Message}");
        }
        return sb.ToString();
    }

    /// <summary>章节标记前缀（抽取时写在标题行前，分块后剥离并转成 Section 元数据）。</summary>
    private const string SectionMark = "#S#";

    /// <summary>从块里剥出章节标记：返回"去掉标记的正文"和"该块所属章节"。</summary>
    private static (string Text, string? Section) PeelSection(string chunk, string? fallback)
    {
        var section = fallback;
        var sb = new StringBuilder();

        foreach (var line in chunk.Split('\n'))
        {
            if (line.StartsWith(SectionMark, StringComparison.Ordinal))
            {
                var title = line[SectionMark.Length..].Trim();
                if (title.Length > 0)
                {
                    section = title;
                    sb.AppendLine(title);   // 标题本身也进正文，否则"按章节名搜"搜不到
                }
            }
            else
            {
                sb.AppendLine(line);
            }
        }

        return (sb.ToString().Trim(), section);
    }

    /// <summary>删掉某个源文件的全部向量块（返回删除条数）。失败只告警，不中断索引。</summary>
    private static async Task<int> DeleteChunksAsync(
        VectorStoreCollection<Guid, DocumentationChunk> collection, string sourceLink)
    {
        try
        {
            var ids = new List<Guid>();
            await foreach (var record in collection.GetAsync(r => r.SourceLink == sourceLink, top: int.MaxValue))
                ids.Add(record.Id);

            if (ids.Count == 0) return 0;

            await collection.DeleteAsync(ids);
            return ids.Count;
        }
        catch (Exception ex)
        {
            Core.Services.LogService.Instance.AddLog("RAG",
                $"清理旧块失败（{Path.GetFileName(sourceLink)}）：{ex.Message}", "warning");
            return 0;
        }
    }

    private static string ComputeFileHash(string file)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    private static List<string> ChunkMarkdown(string text, int chunkSize, int overlap)
    {
        var chunks = new List<string>();
        var lines = text.Split('\n');
        var current = new StringBuilder();

        foreach (var line in lines)
        {
            if (current.Length + line.Length > chunkSize && current.Length > 0)
            {
                chunks.Add(current.ToString().Trim());
                var overlapText = current.Length > overlap ? current.ToString(current.Length - overlap, overlap) : current.ToString();
                current.Clear().Append(overlapText);
            }
            current.AppendLine(line);
        }
        if (current.Length > 0) chunks.Add(current.ToString().Trim());
        return chunks;
    }
}

#endregion