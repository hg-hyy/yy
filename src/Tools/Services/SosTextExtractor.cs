using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NPOI.HSSF.UserModel;
using NPOI.SS.UserModel;
using NPOI.XSSF.UserModel;
using UglyToad.PdfPig;

namespace Tools.Services;

/// <summary>
/// 把 Office / PDF / 纯文本文件的字节抽成可检索的正文。
///
/// 只为「正文索引」服务，不是文档预览：抽不出内容就老实报原因，不抛异常、不猜。
///
/// 各类格式的取法：
/// - docx / pptx：本身就是 zip + XML，直接解包取 &lt;w:t&gt;/&lt;a:t&gt;（与 Python 版同一路数，
///   不依赖 NPOI 对 OOXML 的封装，也不会因为 NPOI 换版本而失效）；
/// - xlsx / xls：用 NPOI（SpreadsheetML 手解太复杂，NPOI 稳）；
/// - pdf：PdfPig 逐页取文本；
/// - 纯文本：先按 UTF-8 严格解码，失败退 GBK；
/// - doc / ppt（97-2003 老二进制）：**不支持**。NPOI 2.8 已移除 HWPF/HSLF，
///   手写 CFB 解析不值当，明确记 Error 让用户另存为 docx/pptx。
///
/// ★ <see cref="ExtVer"/> 是**抽取算法版本**：改了抽取逻辑就把这个数加一，
/// 全库旧行会被判定过期并自动重抽，不用手工清表。
/// </summary>
public static class SosTextExtractor
{
    /// <summary>
    /// 抽取算法版本，改抽取逻辑时 +1。
    ///
    /// <para><b>为什么必须 bump</b>：<c>SosTextIndexService</c> 用它判断"已索引的正文是否过期"
    /// （<c>st.ExtVer == SosTextExtractor.ExtVer</c> 才跳过）。改了抽取逻辑却不改这个数，
    /// 已索引的文件**永远不会重建** —— 用户升级后搜到的还是旧格式，改动等于没做。</para>
    ///
    /// <para>版本史：</para>
    /// <list type="bullet">
    /// <item>1 = 首版</item>
    /// <item>2 = 2026-12-04 docx/pptx 表格按行输出（保列关系，此前每个单元格一行）</item>
    /// <item>3 = 2026-12-04 pptx 备注页（notesSlide）一并抽取，按 rels 映射到所属 slide</item>
    /// <item>4 = 2026-12-04 Excel 整行全空跳过（此前输出成 `|  |  |`，白占体积）</item>
    /// <item>5 = 2026-12-04 Excel 表格补前后竖线，与 docx/pptx 统一成 `| a | b |`</item>
    /// <item>6 = 2026-12-04 pptx 备注只取 body 占位符（此前抽到的是页码）；docx/pptx 上限放宽到 200MB</item>
    /// <item>7 = 2026-12-04 按文件头纠正格式（.xlsx 实为 OLE2 时走 HSSF，反之亦然）</item>
    /// </list>
    /// </summary>
    public const int ExtVer = 7;

    /// <summary>单文件上限：再大就不抽（与 Python 版一致，15MB）</summary>
    public const long MaxBytes = 15L * 1024 * 1024;

    /// <summary>
    /// OOXML（docx / pptx）的单文件上限（2026-12-04）。
    ///
    /// <para><b>为什么可以比 <see cref="MaxBytes"/> 大一个量级</b>：这两类只解压
    /// <c>word/document.xml</c> / <c>ppt/slides/*.xml</c> / <c>ppt/notesSlides/*.xml</c> ——
    /// 图片与嵌入对象**从不进解析**，只是躺在 zip 里。文件大 ≠ 解析贵。</para>
    ///
    /// <para><b>为什么必须放宽</b>：实测 SOS 的「02 经验萃取」目录 79 个 pptx 里，
    /// 随手取的 3 个就有 2 个是 17~19MB（PPT 带图很容易超 15MB）—— 按旧上限
    /// 这一整类文档**根本没进索引**，而用户完全看不出来（`Error` 只在 `SosText` 表里）。</para>
    ///
    /// <para>xlsx / xls 不享受这个放宽：NPOI 要遍历全部单元格，大表是真慢。</para>
    /// </summary>
    public const long MaxOoxmlBytes = 200L * 1024 * 1024;

    /// <summary>单个文件最多保留多少字，防止超大表格把库撑爆</summary>
    public const int MaxChars = 400_000;

    /// <summary>Excel 最多读多少行，超过只取前面这些</summary>
    private const int MaxSheetRows = 20000;

    private static readonly Regex SlideRe = new(@"^ppt/slides/slide(\d+)\.xml$", RegexOptions.Compiled);

    /// <summary>能抽正文的后缀（小写，带点）</summary>
    public static readonly string[] SupportedExtensions =
    {
        ".docx", ".xlsx", ".xls", ".pptx", ".pdf",
        ".txt", ".csv", ".md", ".json", ".xml", ".html", ".htm",
        ".log", ".ini", ".yml", ".yaml", ".sql", ".config",
    };

    /// <summary>把文件抽成正文。<paramref name="error"/> 非空表示抽不出来（仍会入库，便于统计与重试）</summary>
    public static (string Kind, string Body, string Note, string Error) Extract(string fileName, byte[] data)
    {
        string ext = (Path.GetExtension(fileName ?? "") ?? "").ToLowerInvariant();
        string kind = KindOf(ext);

        if (data == null || data.Length == 0)
            return (kind, "", "", "文件是空的");

        // ★★★ 2026-12-04：按**文件头**纠正格式，别只信扩展名。
        //
        //   真实事故：SOS 里 `060_2023年决算_数采网关.xlsx`（5.4MB）抽不出来，报
        //   `ZipException: EOF in header`。查文件头发现是 `D0 CF 11 E0` —— 那是 **OLE2**
        //   （97-2003 的 .xls），只是扩展名被改成了 .xlsx（另存时选错格式、或为了"看起来新"）。
        //   我们按 .xlsx 走 XSSF，NPOI 去找 zip 中央目录，自然报 zip 错。
        //
        //   这类"改名"在真实仓库里不罕见，而且失败信息（zip 错）**完全指不到真正原因** ——
        //   用户只会觉得"这个文件坏了"。按魔数纠一次，成本几行，省掉一整类误判。
        string actual = SniffExt(ext, data);
        string notePrefix = actual == ext ? "" : $"实际格式 {actual}（扩展名是 {ext}）；";
        ext = actual;

        // ★★★ 2026-12-04：加密的 OOXML 也是 OLE2 容器（里面有 `EncryptedPackage` 流），
        //   所以魔数会把它认成老格式。但 HSSF 会抛 EncryptedDocumentException，
        //   用户看到的是"supplied spreadsheet seems to be an Encrypted .xlsx"——
        //   一句英文异常，指不到"这个文件有密码"。这里先认出来，给人话。
        if (ext is ".xls" or ".doc" or ".ppt" && LooksEncryptedOoxml(data))
            return (kind, "", notePrefix, "文件已加密（受密码保护），无法抽取正文；如需检索请另存为不加密版本");

        // docx/pptx 只解 XML，图片不参与解析 ⇒ 用宽松上限；其余仍按 15MB
        long limit = ext is ".docx" or ".pptx" ? MaxOoxmlBytes : MaxBytes;
        if (data.Length > limit)
            return (kind, "", "", $"超过 {limit / 1024 / 1024}MB，没抽正文");

        if (ext is ".doc" or ".ppt")
            return (kind, "", "", $"暂不支持 {ext}（97-2003 老二进制格式），请另存为 {ext}x 后重试");

        try
        {
            string body;
            string note = "";

            switch (ext)
            {
                case ".docx": body = ReadDocx(data); break;
                case ".pptx": body = ReadPptx(data); break;
                case ".xlsx": body = ReadWorkbook(data, true); break;
                case ".xls": body = ReadWorkbook(data, false); break;
                case ".pdf": body = ReadPdf(data); break;
                default:
                    body = ReadPlainText(data, out string enc);
                    note = $"encoding={enc}";
                    break;
            }

            body = (body ?? "").Trim();
            if (body.Length == 0)
                return (kind, "", note, notePrefix + "抽不出文字（可能是纯图片/扫描件/空文档）");

            if (body.Length > MaxChars)
            {
                body = body[..MaxChars];
                note = string.IsNullOrEmpty(note)
                    ? $"超过 {MaxChars} 字，只取前面这些"
                    : note + $"；超过 {MaxChars} 字，只取前面这些";
            }

            return (kind, body, notePrefix + note, "");
        }
        catch (Exception e)
        {
            return (kind, "", "", $"{e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// 是不是"加密的 OOXML"（受密码保护的 docx/xlsx/pptx）。
    ///
    /// <para>加密后的 Office 文件不再是 zip，而是 OLE2 复合文档，里面装一个名为
    /// <c>EncryptedPackage</c> 的流。OLE2 目录项名按 UTF-16LE 存，所以直接在字节里找它即可 ——
    /// 比解 OLE2 目录简单，误判率也够低（普通 .xls 不会有这个流名）。</para>
    /// </summary>
    private static bool LooksEncryptedOoxml(byte[] data)
    {
        if (data.Length < 512) return false;
        return data.AsSpan().IndexOf(Encoding.Unicode.GetBytes("EncryptedPackage")) >= 0;
    }

    /// <summary>
    /// 按文件头纠正扩展名（2026-12-04）。
    /// <para><c>50 4B 03 04</c> = ZIP（docx/xlsx/pptx）；<c>D0 CF 11 E0 A1 B1 1A E1</c> = OLE2
    /// （doc/xls/ppt）。两者互换时按真实容器走对应解析器。</para>
    /// </summary>
    private static string SniffExt(string ext, byte[] data)
    {
        // ZIP → 若是老扩展名，说明实际是新格式
        if (data.Length >= 4 && data[0] == 0x50 && data[1] == 0x4B && data[2] == 0x03 && data[3] == 0x04)
            return ext switch { ".xls" => ".xlsx", ".doc" => ".docx", ".ppt" => ".pptx", _ => ext };

        // OLE2 → 若是新扩展名，说明实际是 97-2003 老格式
        if (data.Length >= 8
            && data[0] == 0xD0 && data[1] == 0xCF && data[2] == 0x11 && data[3] == 0xE0
            && data[4] == 0xA1 && data[5] == 0xB1 && data[6] == 0x1A && data[7] == 0xE1)
            return ext switch { ".xlsx" => ".xls", ".docx" => ".doc", ".pptx" => ".ppt", _ => ext };

        return ext;
    }

    /// <summary>按后缀给个体裁标签，抽失败时也能归类</summary>
    public static string KindOf(string ext) => ext switch
    {
        ".doc" or ".docx" => "word",
        ".xls" or ".xlsx" => "excel",
        ".ppt" or ".pptx" => "ppt",
        ".pdf" => "pdf",
        _ => "text",
    };

    // ---------------- 各体裁 ----------------

    private static string ReadDocx(byte[] data)
        => ReadOoxmlText(data, name => name == "word/document.xml");

    private static string ReadPptx(byte[] data)
    {
        using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);

        // ★★★ 2026-12-04：备注页（notesSlide）一起抽。
        //
        //   **序号不一定对应**：slide1 的备注完全可能是 notesSlide7.xml。真实映射在
        //   ppt/slides/_rels/slideN.xml.rels 里（Relationship 的 Type 以 /notesSlide 结尾）。
        //   按"同号"硬猜，在删过幻灯片 / WPS 另存 / 合并过的产物上会把备注挂到**别的页**，
        //   而且不报错 —— 用户搜到的备注显示成另一页的内容，比搜不到更误导。
        var notesBySlide = MapNotesToSlides(zip);

        var slides = zip.Entries
            .Select(e => (Entry: e, Match: SlideRe.Match(e.FullName)))
            .Where(x => x.Match.Success)
            .Select(x => (x.Entry, Num: ParseIndex(x.Match)))
            .OrderBy(x => x.Num)
            .ToList();

        var sb = new StringBuilder();
        int page = 0;
        foreach (var (entry, num) in slides)
        {
            // page 是**顺序号**（给人看的"第几页"），num 是文件编号（找备注用）。
            // 两者可能不同：删过幻灯片后 slide1/slide3 是连续的，但页码只有 1、2。
            sb.Append("# Slide ").AppendLine((++page).ToString());
            sb.AppendLine(ReadXmlEntry(entry));

            if (notesBySlide.TryGetValue(num, out var notesEntry))
            {
                string notes = ReadNotesText(notesEntry).Trim();
                if (notes.Length > 0)
                {
                    // 每行都进引用块：读起来是"这几行属于上一页"，而不是一串游离的段落
                    sb.Append("> 备注：")
                      .AppendLine(notes.Replace("\r", "").Replace("\n", "\n> "));
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 抽备注页的**正文**（2026-12-04）。
    ///
    /// <para><b>为什么不能用 <see cref="ReadXmlEntry"/></b>：真实 notesSlide 里有三个占位符 ——
    /// <c>sldImg</c>（幻灯片缩略图，无文字）、<c>body</c>（讲稿）、<c>sldNum</c>（页码，
    /// 内容是 <c>&lt;a:fld type="slidenum"&gt;&lt;a:t&gt;1&lt;/a:t&gt;</c>）。
    /// 直接抽所有 <c>&lt;a:t&gt;</c> 的结果是**每页的"备注"都是页码数字**，
    /// 真正的讲稿反而被淹没 —— 实测 46 页的 pptx 抽出 46 条 <c>&gt; 备注：1</c>、<c>2</c>……</para>
    ///
    /// <para>所以只认 <c>ph type="body"</c>（或没写 type 的占位符）。</para>
    /// </summary>
    private static string ReadNotesText(ZipArchiveEntry entry)
    {
        XDocument doc;
        using (var s = entry.Open())
        {
            try { doc = XDocument.Load(s); }
            catch { return ""; }
        }

        var sb = new StringBuilder();

        foreach (var sp in doc.Descendants().Where(x => x.Name.LocalName == "sp"))
        {
            var ph = sp.Descendants().FirstOrDefault(x => x.Name.LocalName == "ph");
            string type = (string?)ph?.Attribute("type") ?? "";

            // 只认正文占位符；sldImg（缩略图）与 sldNum（页码）都不是讲稿。
            // type 缺省时按正文处理 —— 少数导出工具不写 type。
            if (type.Length > 0 && !string.Equals(type, "body", StringComparison.OrdinalIgnoreCase))
                continue;

            string text = FlattenText(sp);
            if (text.Length > 0) sb.AppendLine(text);
        }

        return sb.ToString();
    }

    /// <summary>slide 文件编号（<c>slide12.xml</c> → 12）。</summary>
    private static int ParseIndex(Match m)
        => int.TryParse(m.Groups[1].Value, out int n) ? n : int.MaxValue;

    /// <summary>
    /// 建「slide 编号 → 备注页条目」的映射。
    /// <para>优先读 rels（唯一正确的来源）；rels 缺失或写得不规范时退回"同号"假设 ——
    /// 这是 <b>fallback 而不是主路径</b>：有些导出工具不写 rels，此时同号命中的概率高于放弃备注。</para>
    /// </summary>
    private static Dictionary<int, ZipArchiveEntry> MapNotesToSlides(ZipArchive zip)
    {
        var map = new Dictionary<int, ZipArchiveEntry>();

        foreach (var slide in zip.Entries)
        {
            var m = SlideRe.Match(slide.FullName);
            if (!m.Success) continue;

            int num = ParseIndex(m);
            string? path = ResolveNotesPath(zip, slide, num);
            if (path is null) continue;

            var entry = zip.GetEntry(path);
            if (entry != null) map[num] = entry;
        }

        return map;
    }

    /// <summary>解析某张 slide 对应的备注页 zip 路径；没有备注返回 null。</summary>
    private static string? ResolveNotesPath(ZipArchive zip, ZipArchiveEntry slide, int slideNum)
    {
        // ppt/slides/slideN.xml → ppt/slides/_rels/slideN.xml.rels
        var rels = zip.GetEntry(slide.FullName.Replace("slides/", "slides/_rels/") + ".rels");
        if (rels != null)
        {
            try
            {
                using var s = rels.Open();
                var doc = XDocument.Load(s);

                var target = doc.Root?.Elements()
                    .FirstOrDefault(e =>
                        (string?)e.Attribute("Type") is { } type
                        && type.EndsWith("/notesSlide", StringComparison.Ordinal))
                    ?.Attribute("Target")?.Value;

                if (!string.IsNullOrWhiteSpace(target))
                {
                    // Target 是相对 ppt/slides/ 的路径，形如 ../notesSlides/notesSlide7.xml
                    string resolved = NormalizeZipPath("ppt/slides", target!);
                    if (zip.GetEntry(resolved) != null) return resolved;
                }
            }
            catch { /* rels 坏了就退回同号 */ }
        }

        string guess = $"ppt/notesSlides/notesSlide{slideNum}.xml";
        return zip.GetEntry(guess) != null ? guess : null;
    }

    /// <summary>
    /// 把 zip 内相对路径规范化：<c>../notesSlides/x.xml</c> + base <c>ppt/slides</c> → <c>ppt/notesSlides/x.xml</c>。
    /// <para>也接受**绝对路径**（<c>/ppt/notesSlides/x.xml</c>）：OPC 规范允许 Target 以 <c>/</c> 开头，
    /// 少数导出工具就是这么写的。按相对路径处理会拼出 <c>ppt/slides/ppt/notesSlides/x.xml</c>，
    /// 然后 `GetEntry` 返回 null —— 表现为"这份 pptx 的备注抽不出来"，不报错。</para>
    /// </summary>
    private static string NormalizeZipPath(string baseDir, string relative)
    {
        if (relative.StartsWith('/')) return relative.TrimStart('/');

        var parts = new List<string>(baseDir.Split('/', StringSplitOptions.RemoveEmptyEntries));

        foreach (var seg in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            }
            else if (seg != ".") parts.Add(seg);
        }

        return string.Join("/", parts);
    }

    /// <summary>docx 的 word/document.xml：按 &lt;w:p&gt; 分段，段内取 &lt;w:t&gt;</summary>
    private static string ReadOoxmlText(byte[] data, Func<string, bool> memberMatch)
    {
        using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
        var sb = new StringBuilder();
        foreach (var entry in zip.Entries.Where(e => memberMatch(e.FullName)))
            sb.AppendLine(ReadXmlEntry(entry));
        return sb.ToString();
    }

    /// <summary>
    /// 解一个 XML 成员：段落按行、**表格按行**（保住列关系）。
    ///
    /// <para>docx 用 <c>w:p</c> / <c>w:tbl</c>，pptx 用 <c>a:p</c> / <c>a:tbl</c> —— <c>LocalName</c>
    /// 同名，所以这一份逻辑同时服务两种体裁。</para>
    ///
    /// <para><b>为什么表格要单独处理</b>（2026-12-04）：旧实现把 <c>Descendants()</c> 里所有
    /// <c>&lt;p&gt;</c> 平铺成行，表格每个单元格里的段落也被算进去 ⇒ 一行表格变成 N 行文本，
    /// 列关系丢失。于是「场景=登录 / 超时=3000」抽出来是四行，搜「登录 3000」的短语匹配
    /// <b>必然失败</b>（中间隔着别的行）。现场文档里表格密度极高，这条影响很大。</para>
    ///
    /// <para><b>遍历必须用 <c>Descendants()</c> 而不是 <c>Elements()</c></b>：只看直接子节点时，
    /// 被内容控件 / 自定义 XML 包一层的段落会整段漏掉 —— 实测一份 99k 字的方案只抽出 2.4k 字
    /// （见 <c>RagIndexer.ExtractDocx</c> 的注释）。</para>
    /// </summary>
    private static string ReadXmlEntry(ZipArchiveEntry entry)
    {
        XDocument doc;
        using (var s = entry.Open())
        {
            try { doc = XDocument.Load(s); }
            catch { return ""; }
        }

        var sb = new StringBuilder();

        foreach (var el in doc.Descendants())
        {
            switch (el.Name.LocalName)
            {
                case "tbl":
                    // 每个 <tr> 一行、单元格用 | 分隔 —— 与 RagIndexer.ExtractDocx 同口径，
                    // 也与 Excel 抽取（ReadWorkbook 的 string.Join(" | ", cells)）一致，
                    // 三种体裁的表格在索引里长得一样，检索侧不用分支。
                    foreach (var row in el.Descendants().Where(x => x.Name.LocalName == "tr"))
                    {
                        // Elements() 而不是 Descendants()：嵌套表格的内层单元格
                        // 不该被外层行重复取一遍
                        var cells = row.Elements()
                            .Where(x => x.Name.LocalName == "tc")
                            .Select(FlattenText)
                            .ToList();

                        if (cells.Exists(c => c.Length > 0))
                            sb.AppendLine("| " + string.Join(" | ", cells) + " |");
                    }
                    break;

                // 段落：跳过表格内的（已由上面的 tbl 输出，否则同一段文字会出现两次）
                case "p" when !el.Ancestors().Any(a => a.Name.LocalName == "tbl"):
                    string line = FlattenText(el);
                    if (line.Length > 0) sb.AppendLine(line);
                    break;
            }
        }

        if (sb.Length > 0) return sb.ToString();

        // 兜底：整份文档没有任何 p / tbl（少见的结构），退回直接拼 <t>
        return string.Concat(doc.Descendants()
                               .Where(t => t.Name.LocalName == "t")
                               .Select(t => t.Value));

    }

    /// <summary>一个节点的纯文本：&lt;t&gt; 拼接后压掉换行（表格单元格里常有软回车）。</summary>
    private static string FlattenText(XElement node)
        => string.Concat(node.Descendants()
                             .Where(t => t.Name.LocalName == "t")
                             .Select(t => t.Value))
                 .Replace("\r", " ").Replace("\n", " ").Trim();

    private static string ReadWorkbook(byte[] data, bool isXlsx)
    {
        using var ms = new MemoryStream(data);
        IWorkbook book = isXlsx ? new XSSFWorkbook(ms) : new HSSFWorkbook(ms);

        var sb = new StringBuilder();
        var fmt = new DataFormatter();

        for (int s = 0; s < book.NumberOfSheets; s++)
        {
            ISheet? sheet = book.GetSheetAt(s);
            if (sheet == null) continue;

            sb.Append("# ").AppendLine(sheet.SheetName);

            int last = Math.Min(sheet.LastRowNum, MaxSheetRows);
            for (int r = 0; r <= last; r++)
            {
                IRow? row = sheet.GetRow(r);
                if (row == null) continue;

                var cells = new List<string>();
                for (int c = 0; c < row.LastCellNum; c++)
                {
                    ICell? cell = row.GetCell(c);
                    if (cell == null) { cells.Add(""); continue; }

                    cells.Add(cell.CellType switch
                    {
                        CellType.String => cell.StringCellValue ?? "",
                        CellType.Numeric => fmt.FormatCellValue(cell) ?? "",
                        CellType.Boolean => cell.BooleanCellValue ? "TRUE" : "FALSE",
                        CellType.Formula => fmt.FormatCellValue(cell) ?? "",
                        _ => "",
                    });
                }

                // ★ 2026-12-04：整行全空就跳过。旧实现只判 `line.Length > 0`，
                //   而 `string.Join(" | ", ["", "", ""])` 是 " |  | "，Trim 后仍非空 ⇒
                //   真实表格里成片的全空行被输出成 `|  |  |`，白占索引体积还污染 BM25 的
                //   IDF 统计（空 token 不参与打分，但行数进了文档长度归一化）。
                if (!cells.Exists(c => c.Length > 0)) continue;

                // ★ 2026-12-04：与 docx/pptx 统一成 `| a | b |`。
                //   旧实现只 `string.Join(" | ", cells)`，第一列非空时输出是 `a | b`
                //   （没有前后竖线），第一列为空时又变成 ` | a | b` —— 同一份索引里
                //   两种形状并存，检索侧想按 "| " 认表格行就得写两个分支。
                sb.AppendLine("| " + string.Join(" | ", cells) + " |");
            }
        }
        return sb.ToString();
    }

    private static string ReadPdf(byte[] data)
    {
        using var pdf = PdfDocument.Open(data);
        var sb = new StringBuilder();
        foreach (var page in pdf.GetPages())
            sb.AppendLine(page.Text);
        return sb.ToString();
    }

    /// <summary>纯文本：先按 UTF-8 严格解，失败再按 GBK（中文 Windows 的老文件）</summary>
    private static string ReadPlainText(byte[] data, out string encoding)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
        {
            encoding = "utf-8-bom";
            return Encoding.UTF8.GetString(data, 3, data.Length - 3);
        }

        try
        {
            var strict = new UTF8Encoding(false, true);
            string text = strict.GetString(data);
            encoding = "utf-8";
            return text;
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            encoding = "gbk";
            return Encoding.GetEncoding(936).GetString(data);
        }
    }
}
