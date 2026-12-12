using Agent.Rag;
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using Newtonsoft.Json;
using Prism.Events;
using System.Security.Cryptography;
using System.Text;

namespace Agent.Services;

/// <summary>知识库里的一个文件（工具返回与"已索引/未索引"判定共用）。</summary>
public sealed class KnowledgeFileInfo
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime LastWrite { get; set; }
    public bool Indexed { get; set; }
    public string Note { get; set; } = "";
}

public sealed class KnowledgeImportOutcome
{
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public bool Copied { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>
/// RAG 文档库（<c>{bin}/TestStudio/Docs</c>）的运行时门面。
///
/// <para><b>为什么需要它</b>：索引原先只在 <c>AgentFactory.InitializeAsync</c> 里后台跑一次。
/// 用户在会话中让 Agent 从 SOS 拉一份方案进 Docs，文件躺在磁盘上、<c>rag-index.json</c> 没它，
/// 检索永远命中不到——表现成"我拉了啊，它怎么还说不知道"。索引是**可重放的派生数据**，
/// 必须能在运行时重建，而不是等下次重启。</para>
///
/// <para><b>边界</b>：这里只做"目录 + 索引 + 技能注册"三件事。
/// 检索打分/rerank 在 <see cref="AgentFactory.SearchDocsTextAsync"/>，
/// 分块与抽取在 <see cref="RagIndexer"/>——改口径去那边改，别在这里复制一份。</para>
/// </summary>
public sealed class KnowledgeBaseService
{
    /// <summary>当前实例。工具是静态方法，拿不到 DI 容器，只能这样接。</summary>
    public static KnowledgeBaseService? Current { get; private set; }

    public static void Attach(KnowledgeBaseService? service) => Current = service;

    private const long MaxImportBytes = 64L * 1024 * 1024;

    private readonly IStorageService _storage;
    private readonly IEventAggregator? _ea;
    private readonly OcrOptions? _ocr;
    private readonly TranslateOptions? _translate;

    // 启动后台索引与工具触发的索引会撞车：同一个 collection 并发写，
    // 清单文件也会互相覆盖（一个读到旧清单，把另一批"已索引"判成未索引重跑）。
    private readonly SemaphoreSlim _gate = new(1, 1);

    private VectorStoreCollection<Guid, DocumentationChunk>? _collection;
    private IEmbeddingGenerator<string, Embedding<float>>? _generator;

    public KnowledgeBaseService(
        IStorageService storage,
        IEventAggregator? ea = null,
        OcrOptions? ocr = null,
        TranslateOptions? translate = null,
        string? root = null)
    {
        _storage = storage;
        _ea = ea;
        _ocr = ocr;
        _translate = translate;
        Root = string.IsNullOrWhiteSpace(root) ? DefaultRoot : root;
    }

    /// <summary>文档库目录。<b>全仓唯一真源</b>：工具/日志/提示词都从这里取，不要各写一遍路径。</summary>
    public static string DefaultRoot => Core.Services.DataRoot.KnowledgeBase;

    public string Root { get; }

    public bool IsReady => _collection != null && _generator != null;

    /// <summary>未就绪原因（RAG 关 / 维度不符 / 初始化异常）。工具要把它原样说出来，不能让模型猜。</summary>
    public string? NotReadyReason { get; private set; }

    /// <summary>索引清单文件：与文档目录同级的 <c>rag-index.json</c>（与 <see cref="RagIndexer"/> 同口径）。</summary>
    public string IndexFile => Path.Combine(
        Path.GetDirectoryName(Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            ?? Root,
        "rag-index.json");

    /// <summary>RAG 管线就绪后挂上（在 <c>InitializeRagAsync</c> 成功分支里调用）。</summary>
    public void SetPipeline(
        VectorStoreCollection<Guid, DocumentationChunk> collection,
        IEmbeddingGenerator<string, Embedding<float>> generator)
    {
        _collection = collection;
        _generator = generator;
        NotReadyReason = null;
    }

    public void MarkNotReady(string reason)
    {
        _collection = null;
        _generator = null;
        NotReadyReason = reason;
    }

    // ── 目录盘点 ─────────────────────────────────────────────

    public IReadOnlyList<KnowledgeFileInfo> List()
    {
        var result = new List<KnowledgeFileInfo>();
        if (!Directory.Exists(Root)) return result;

        var indexed = LoadIndexHashes();

        foreach (var file in Directory.GetFiles(Root, "*.*", SearchOption.AllDirectories)
                     .Where(f => RagIndexer.SupportedExtensions.Contains(
                         Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var info = new FileInfo(file);
            var full = Path.GetFullPath(file);
            var entry = new KnowledgeFileInfo
            {
                Name = Path.GetFileName(file),
                FullPath = full,
                SizeBytes = info.Length,
                LastWrite = info.LastWriteTime,
                Indexed = indexed.TryGetValue(full, out var hash) && hash == HashOf(full),
            };
            if (info.Length == 0) entry.Note = "空文件";
            result.Add(entry);
        }

        return result;
    }

    public string Describe()
    {
        var files = List();
        var sb = new StringBuilder();
        sb.AppendLine($"知识库目录：{Root}");
        sb.AppendLine(IsReady
            ? "检索状态：就绪（可用 SearchDocs 检索）"
            : $"检索状态：**未启用** —— {NotReadyReason ?? "RAG 未初始化"}");

        if (files.Count == 0)
        {
            sb.AppendLine("目录里还没有文档。用 `SosPullToKnowledgeBase`（从 SOS 拉）或 `AddToKnowledgeBase`（本地文件）加入。");
            return sb.ToString().TrimEnd();
        }

        var pending = files.Count(f => !f.Indexed);
        sb.AppendLine($"文档 {files.Count} 个（未索引 {pending} 个）");
        foreach (var f in files.Take(40))
            sb.AppendLine($"- {(f.Indexed ? "✓" : "○")} {f.Name}　{f.SizeBytes / 1024}KB　{f.LastWrite:yyyy-MM-dd HH:mm}");
        if (files.Count > 40) sb.AppendLine($"…其余 {files.Count - 40} 个略");

        if (pending > 0)
            sb.AppendLine($"\n> 有 {pending} 个文档不在索引里（新增/改过/上次索引失败）。调 `ReindexKnowledgeBase` 建索引后才能检索到。");

        return sb.ToString().TrimEnd();
    }

    // ── 索引 ─────────────────────────────────────────────────

    /// <summary>
    /// 重建索引。<paramref name="force"/>=true 时作废清单全量重跑；
    /// 否则只处理新增/内容变化的文件（<see cref="RagIndexer"/> 按 SHA256 判定）。
    /// </summary>
    /// <exception cref="InvalidOperationException">RAG 管线未就绪（调用方负责把原因说成人话）。</exception>
    public async Task<RagIndexReport> ReindexAsync(bool force, CancellationToken ct = default)
    {
        if (!IsReady || _collection == null || _generator == null)
            throw new InvalidOperationException(NotReadyReason ?? "知识库检索未就绪（RAG 未启用）");

        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Root);

            if (force && File.Exists(IndexFile))
            {
                // 清单是"哪些文件已索引"的唯一依据；删掉等于全量重跑。
                try { File.Delete(IndexFile); }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("RAG", $"作废旧索引清单失败（将按增量处理）：{ex.Message}", "warning");
                }
            }

            // BM25 索引与向量表同库（rag.db），见 RagFtsStore
            string ftsDb = Path.Combine(AgentService.AppDataRoot, "rag.db");

            var report = await RagIndexer.UpdateIndexAsync(
                _collection, _generator, _ocr, _translate, Root, IndexFile, ftsDbPath: ftsDb);
            LogService.Instance.AddLog("RAG", $"知识库索引：{report.Summary()}", "info");
            return report;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ── 导入 ─────────────────────────────────────────────────

    /// <summary>
    /// 把本地文件（或目录，递归）收进知识库目录。
    /// <para>同名不同内容**不覆盖**，改存 <c>name_2.ext</c>——知识库是累积的，
    /// 覆盖等于悄悄销毁上一份结论（用户要的是"对比两版"，不是"只剩最新"）。</para>
    /// </summary>
    public async Task<List<KnowledgeImportOutcome>> ImportAsync(
        IEnumerable<string> sources, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Root);
        var outcomes = new List<KnowledgeImportOutcome>();

        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(source)) continue;

            var full = Path.GetFullPath(source);
            if (Directory.Exists(full))
            {
                foreach (var f in Directory.GetFiles(full, "*.*", SearchOption.AllDirectories)
                             .Where(f => RagIndexer.SupportedExtensions.Contains(
                                 Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)))
                {
                    outcomes.Add(ImportOne(f));
                }
            }
            else if (File.Exists(full))
            {
                outcomes.Add(ImportOne(full));
            }
            else
            {
                outcomes.Add(new KnowledgeImportOutcome { Source = source, Note = "不存在或不可读" });
            }
        }

        await Task.CompletedTask;
        return outcomes;
    }

    private KnowledgeImportOutcome ImportOne(string source)
    {
        var outcome = new KnowledgeImportOutcome { Source = source };
        try
        {
            var ext = Path.GetExtension(source);
            if (!RagIndexer.SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                outcome.Note = $"后缀 {ext} 不支持（只收 {string.Join('/', RagIndexer.SupportedExtensions)}；.doc 请先另存为 .docx）";
                return outcome;
            }

            var info = new FileInfo(source);
            if (info.Length > MaxImportBytes)
            {
                outcome.Note = $"超过 {MaxImportBytes / 1024 / 1024}MB，跳过（索引会被拖死）";
                return outcome;
            }

            var target = UniqueTarget(Path.GetFileNameWithoutExtension(source), ext, source);
            outcome.Target = target;

            if (target.Equals(Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
            {
                outcome.Note = "已在知识库目录内";
                return outcome;
            }

            // UniqueTarget 只在"同名同内容"时返回一个已存在的路径；此时不该再 Copy（会抛 IOException）
            if (File.Exists(target))
            {
                outcome.Note = "库里已有同一份（内容相同），未重复收录";
                return outcome;
            }

            File.Copy(source, target, overwrite: false);
            outcome.Copied = true;
            return outcome;
        }
        catch (Exception ex)
        {
            outcome.Note = $"复制失败：{ex.Message}";
            return outcome;
        }
    }

    /// <summary>同名同内容 → 直接用已有文件；同名不同内容 → 追加 _2/_3。</summary>
    private string UniqueTarget(string baseName, string ext, string source)
    {
        var safe = SanitizeFileName(baseName);
        if (safe.Length == 0) safe = "doc_" + Guid.NewGuid().ToString("N")[..8];

        var candidate = Path.Combine(Root, safe + ext);
        var n = 2;
        while (File.Exists(candidate))
        {
            if (HashOf(candidate) == HashOf(source)) return candidate;   // 已有同一份，不重复收
            candidate = Path.Combine(Root, $"{safe}_{n++}{ext}");
        }
        return candidate;
    }

    private static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var ch in name)
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        return sb.ToString().Trim().TrimEnd('.');
    }

    // ── 知识型技能 ───────────────────────────────────────────

    /// <summary>
    /// 把一份文档（或一段结论）注册成**知识型技能**：常驻提示词、按 keywords 触发。
    ///
    /// <para><b>为什么还要这一步</b>：RAG 是"问到才查"，模型并不知道库里有这份东西；
    /// 知识型技能是"先告诉它有这么一份、什么时候该去查"，正文只放要点（几百字），
    /// 细节仍留在向量库里。两者分工，不是重复。</para>
    /// </summary>
    public async Task<string> CreateSkillAsync(
        string name, string keywords, string summary, string docFile, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return "错误：技能名不能为空。";
        if (string.IsNullOrWhiteSpace(keywords)) return "错误：keywords 不能为空（它是触发条件，没它这条知识永远不会被注入）。";

        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();

        var dir = _storage.GetFolder("", "", FolderCategory.SkillTemplates);
        Directory.CreateDirectory(dir);

        var id = "kb_" + StableId(name);
        var path = Path.Combine(dir, id + ".md");
        var existed = File.Exists(path);

        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"name: {name.Replace("\r", "").Replace("\n", " ")}");
        sb.AppendLine($"description: {keywords.Replace("\r", "").Replace("\n", " ")}");
        sb.AppendLine($"keywords: {keywords.Replace("\r", "").Replace("\n", " ")}");
        sb.AppendLine("enabled: true");
        sb.AppendLine("icon: 📚");
        sb.AppendLine("---");
        sb.AppendLine($"# {name}");
        sb.AppendLine();
        sb.AppendLine(summary?.Trim() ?? "");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(docFile))
        {
            var docPath = Path.Combine(Root, Path.GetFileName(docFile));
            sb.AppendLine("## 出处");
            sb.AppendLine($"- 文档：`{docFile}`（知识库目录：{Root}）");
            sb.AppendLine("- 细节用 `SearchDocs(query)` 检索原文；本文只是索引与结论。");

            // 附一段原文开头：让"这条技能被注入时"至少带上文档的真实口吻与字段名。
            try
            {
                if (File.Exists(docPath) && Path.GetExtension(docPath).Equals(".md", StringComparison.OrdinalIgnoreCase))
                {
                    var text = await File.ReadAllTextAsync(docPath, ct);
                    if (text.Length > 1200) text = text[..1200] + "…";
                    sb.AppendLine();
                    sb.AppendLine("## 原文开头");
                    sb.AppendLine(text.Trim());
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("RAG", $"知识技能附原文失败（{docFile}）：{ex.Message}", "warning");
            }
        }

        await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(false), ct);

        _ea?.GetEvent<SkillsChangedEvent>().Publish();
        LogService.Instance.AddLog("RAG", $"知识型技能{(existed ? "已更新" : "已创建")}：{name}（{id}.md）", "info");

        return (existed ? "已更新知识型技能" : "已创建知识型技能")
             + $"「{name}」：{path}\n"
             + $"触发词：{keywords}\n"
             + "下一轮对话生效（按触发词命中才注入，不命中不占 token）。"
             + (IsReady ? "" : $"\n> 注意：知识库检索未就绪（{NotReadyReason}），文档正文暂时只能整段读。");
    }

    private static string StableId(string name)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(name.Trim()));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }

    // ── 索引清单 ─────────────────────────────────────────────

    private Dictionary<string, string> LoadIndexHashes()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(IndexFile)) return map;
            var rows = JsonConvert.DeserializeObject<List<RagFileIndex>>(File.ReadAllText(IndexFile));
            foreach (var r in rows ?? new List<RagFileIndex>())
                if (!string.IsNullOrWhiteSpace(r.FilePath)) map[r.FilePath] = r.Hash;
        }
        catch
        {
            // 清单坏了就当没有：List 只影响"○/✓"的展示，不影响索引本身（RagIndexer 会重建它）
        }
        return map;
    }

    private static string HashOf(string file)
    {
        try
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(file);
            return Convert.ToHexString(sha.ComputeHash(fs));
        }
        catch
        {
            return "";
        }
    }
}
