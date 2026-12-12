using System.IO.Compression;
using System.Text;
using Core.Helpers;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// Office 正文抽取（2026-12-04，docx/pptx 表格按行输出）。
///
/// <para><b>为什么这条改动值得端到端测</b>：它改的是"抽出来的文本长什么样"，
/// 而这件事的失效方式是**静默的** —— 抽取不报错、入库不报错、索引建得起来，
/// 只是"搜不到"。所以这里不用 mock，而是手写一个真 zip（`word/document.xml`）
/// 走完 <see cref="SosTextExtractor.Extract"/> 整条链路，最后用
/// <see cref="SqliteFts.IndexText"/> 断言"切完词之后这几个 token 是连续的"——
/// 那才是短语匹配能命中的充要条件。</para>
/// </summary>
public class SosTextExtractorTests
{
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";

    /// <summary>手写一个只含指定成员的 docx/pptx（本仓抽取器只解 zip，不需要 [Content_Types].xml）。</summary>
    private static byte[] OfficeZip(string memberName, string xml)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(memberName);
            using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            w.Write(xml);
        }
        return ms.ToArray();
    }

    private static string Docx(string bodyXml)
        => $"""
            <?xml version="1.0" encoding="utf-8"?>
            <w:document xmlns:w="{W}"><w:body>{bodyXml}</w:body></w:document>
            """;

    private static string P(string text) => $"<w:p><w:r><w:t>{text}</w:t></w:r></w:p>";

    private static string Row(params string[] cells)
        => "<w:tr>" + string.Concat(cells.Select(c => $"<w:tc>{P(c)}</w:tc>")) + "</w:tr>";

    // ── docx 表格 ────────────────────────────────────────────────────

    [Fact]
    public void Docx_TableBecomesOneLinePerRow()
    {
        var xml = Docx(P("接口超时说明")
                       + "<w:tbl>" + Row("场景", "超时") + Row("登录", "3000") + "</w:tbl>");

        var r = SosTextExtractor.Extract("t.docx", OfficeZip("word/document.xml", xml));

        r.Error.Should().BeEmpty();
        r.Body.Should().Contain("| 场景 | 超时 |");
        r.Body.Should().Contain("| 登录 | 3000 |",
            "一行表格必须输出成一行文本 —— 旧实现每个单元格单独一行，列关系丢失");
    }

    [Fact]
    public void Docx_TableCellsAreNotDuplicated()
    {
        var xml = Docx("<w:tbl>" + Row("场景", "超时") + "</w:tbl>");

        var r = SosTextExtractor.Extract("t.docx", OfficeZip("word/document.xml", xml));

        // 表格内的 <w:p> 会被 Descendants() 枚举到，必须靠 Ancestors 排除，
        // 否则同一段文字既进表格行又进普通段落 —— 出现两次，BM25 打分被污染
        r.Body.Split("场景").Length.Should().Be(2, "「场景」只能出现一次（Split 结果 = 出现次数 + 1）");
        r.Body.Should().NotContain("场景\n场景");
    }

    [Fact]
    public void Docx_PlainParagraphsStillWork()
    {
        var xml = Docx(P("第一段") + P("第二段"));

        var r = SosTextExtractor.Extract("t.docx", OfficeZip("word/document.xml", xml));

        r.Body.Should().Contain("第一段").And.Contain("第二段");
        r.Body.Split('\n').Where(l => l.Trim().Length > 0).Should().HaveCount(2,
            "普通段落仍是一段一行");
    }

    [Fact]
    public void Docx_EmptyCellsKeepColumnSlots()
    {
        var xml = Docx("<w:tbl>" + Row("场景", "", "3000") + "</w:tbl>");

        var r = SosTextExtractor.Extract("t.docx", OfficeZip("word/document.xml", xml));

        r.Body.Should().Contain("| 场景 |  | 3000 |",
            "空单元格要留位，否则第 3 列会顶到第 2 列，列关系还是错的");
    }

    [Fact]
    public void Docx_AllEmptyRowIsSkipped()
    {
        var xml = Docx("<w:tbl>" + Row("", "") + Row("登录", "3000") + "</w:tbl>");

        var r = SosTextExtractor.Extract("t.docx", OfficeZip("word/document.xml", xml));

        r.Body.Should().NotContain("|  |  |", "整行全空不该输出一条空表格行");
        r.Body.Should().Contain("| 登录 | 3000 |");
    }

    // ── xlsx ────────────────────────────────────────────────────────

    [Fact]
    public void Excel_AllEmptyRowsAreSkipped()
    {
        // 真实 SOS 仓库里成片的全空行（预算表、决算表常见）会被输出成 `|  |  |`：
        // 白占索引体积，还把文档长度算多了（BM25 的长度归一化跟着失真）
        var wb = new NPOI.XSSF.UserModel.XSSFWorkbook();
        var sheet = wb.CreateSheet("清单");
        // 注意：NPOI 的 CreateRow(0) 第二次调用会**覆盖**已有行，必须先拿行再建单元格
        var head = sheet.CreateRow(0);
        head.CreateCell(0).SetCellValue("场景");
        head.CreateCell(1).SetCellValue("超时");
        sheet.CreateRow(1);                                   // 全空行
        var row = sheet.CreateRow(2);
        row.CreateCell(0).SetCellValue("登录");
        row.CreateCell(1).SetCellValue("3000");

        using var ms = new MemoryStream();
        wb.Write(ms);

        var r = SosTextExtractor.Extract("t.xlsx", ms.ToArray());

        r.Error.Should().BeEmpty();
        r.Body.Should().Contain("| 登录 | 3000 |");
        r.Body.Should().NotContain("|  |", "全空行不该进索引");
    }

    // ── 扩展名与真实格式不符 ─────────────────────────────────────────

    [Fact]
    public void Excel_Ole2ContentWithXlsxExtension_StillExtracts()
    {
        // 真实事故：SOS 里 `060_2023年决算_数采网关.xlsx` 抽不出来，报 ZipException。
        // 查文件头是 D0CF11E0（OLE2）—— 那是 97-2003 的 .xls，只是被改了扩展名。
        var wb = new NPOI.HSSF.UserModel.HSSFWorkbook();
        var sheet = wb.CreateSheet("表");
        var row = sheet.CreateRow(0);
        row.CreateCell(0).SetCellValue("登录");
        row.CreateCell(1).SetCellValue("3000");

        using var ms = new MemoryStream();
        wb.Write(ms);

        var r = SosTextExtractor.Extract("t.xlsx", ms.ToArray());

        r.Error.Should().BeEmpty("魔数纠正后应走 HSSF，而不是拿 zip 解析器去开 OLE2");
        r.Body.Should().Contain("| 登录 | 3000 |");
        r.Note.Should().Contain(".xls", "要说明实际格式，否则用户不知道文件被改过名");
    }

    [Fact]
    public void Excel_ZipContentWithXlsExtension_StillExtracts()
    {
        // 反向：真 .xlsx（zip）被写成 .xls
        var wb = new NPOI.XSSF.UserModel.XSSFWorkbook();
        var sheet = wb.CreateSheet("表");
        var row = sheet.CreateRow(0);
        row.CreateCell(0).SetCellValue("场景");

        using var ms = new MemoryStream();
        wb.Write(ms);

        var r = SosTextExtractor.Extract("t.xls", ms.ToArray());

        r.Error.Should().BeEmpty();
        r.Body.Should().Contain("场景");
    }

    [Fact]
    public void EncryptedOoxml_SaysEncrypted_NotZipError()
    {
        // 加密的 OOXML 也是 OLE2（内含 EncryptedPackage 流）。
        // 旧实现报 "ZipException: EOF in header" 或 NPOI 的英文异常，都指不到"有密码"
        var fake = new byte[1024];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(fake, 0);
        Encoding.Unicode.GetBytes("EncryptedPackage").CopyTo(fake, 100);

        var r = SosTextExtractor.Extract("t.xlsx", fake);

        r.Body.Should().BeEmpty();
        r.Error.Should().Contain("加密", "用户需要知道的是「这文件有密码」，不是一句 zip 异常");
    }

    [Fact]
    public void LegacyDoc_IsStillRejected_WhenTrulyOle2()
    {
        // 普通 .doc（OLE2 但没有 EncryptedPackage）仍走"请另存为"分支
        var fake = new byte[1024];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(fake, 0);

        var r = SosTextExtractor.Extract("old.doc", fake);

        r.Error.Should().Contain(".docx");
        r.Error.Should().NotContain("加密");
    }

    // ── 端到端：抽出来之后能不能搜到 ──────────────────────────────────

    [Fact]
    public void Docx_TableRowFeedsPhraseSearch()
    {
        var xml = Docx("<w:tbl>" + Row("场景", "超时") + Row("登录", "3000") + "</w:tbl>");

        var body = SosTextExtractor.Extract("t.docx", OfficeZip("word/document.xml", xml)).Body;
        var indexText = SqliteFts.IndexText(body);

        // `|` 是分隔符，切词后丢掉 ⇒ 「登录」与「3000」的 token 相邻
        indexText.Should().Contain("登 录 3000",
            "这才是本改动的真正目的：跨列短语「登录 3000」能被 FTS5 命中");
    }

    [Fact]
    public void Docx_TableAndParagraph_KeepReadingOrder()
    {
        var xml = Docx(P("标题") + "<w:tbl>" + Row("登录", "3000") + "</w:tbl>" + P("结尾"));

        var body = SosTextExtractor.Extract("t.docx", OfficeZip("word/document.xml", xml)).Body;

        body.IndexOf("标题", StringComparison.Ordinal)
            .Should().BeLessThan(body.IndexOf("登录", StringComparison.Ordinal),
                "按文档顺序输出 —— 表格跑到标题前面会让片段读起来莫名其妙");
        body.IndexOf("登录", StringComparison.Ordinal)
            .Should().BeLessThan(body.IndexOf("结尾", StringComparison.Ordinal));
    }

    // ── pptx 同样吃这套逻辑 ──────────────────────────────────────────

    [Fact]
    public void Pptx_TableAlsoBecomesOneLinePerRow()
    {
        // pptx 的段落是 <a:p>、表格是 <a:tbl>/<a:tr>/<a:tc>，LocalName 与 docx 同名，
        // 所以同一份 ReadXmlEntry 逻辑通吃 —— 这条钉住"改名不破"
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <p:sld xmlns:a="{A}" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
              <p:cSld><p:spTree>
                <p:sp><p:txBody><a:p><a:r><a:t>封面标题</a:t></a:r></a:p></p:txBody></p:sp>
                <a:tbl>
                  <a:tr>
                    <a:tc><a:txBody><a:p><a:r><a:t>步骤</a:t></a:r></a:p></a:txBody></a:tc>
                    <a:tc><a:txBody><a:p><a:r><a:t>耗时</a:t></a:r></a:p></a:txBody></a:tc>
                  </a:tr>
                </a:tbl>
              </p:spTree></p:cSld>
            </p:sld>
            """;

        var r = SosTextExtractor.Extract("t.pptx", OfficeZip("ppt/slides/slide1.xml", xml));

        r.Error.Should().BeEmpty();
        r.Body.Should().Contain("封面标题");
        r.Body.Should().Contain("| 步骤 | 耗时 |");
    }

    // ── pptx 备注页 ─────────────────────────────────────────────────

    /// <summary>一张 slide 的 XML（只有一句正文）。</summary>
    private static string Slide(string text)
        => $"""
            <?xml version="1.0" encoding="utf-8"?>
            <p:sld xmlns:a="{A}" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
              <p:cSld><p:spTree>
                <p:sp><p:txBody><a:p><a:r><a:t>{text}</a:t></a:r></a:p></p:txBody></p:sp>
              </p:spTree></p:cSld>
            </p:sld>
            """;

    /// <summary>备注页 XML（正文同样在 a:t 里）。</summary>
    private static string Notes(string text)
        => $"""
            <?xml version="1.0" encoding="utf-8"?>
            <p:notes xmlns:a="{A}" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
              <p:cSld><p:spTree>
                <p:sp><p:txBody><a:p><a:r><a:t>{text}</a:t></a:r></a:p></p:txBody></p:sp>
              </p:spTree></p:cSld>
            </p:notes>
            """;

    /// <summary>slide 的关系文件，指向某个备注页。</summary>
    private static string SlideRels(int notesIndex)
        => $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId2"
                Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/notesSlide"
                Target="../notesSlides/notesSlide{notesIndex}.xml" />
            </Relationships>
            """;

    /// <summary>多成员 zip（pptx 需要 slide + rels + notes 三件）。</summary>
    private static byte[] PptxZip(params (string Name, string Xml)[] members)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, xml) in members)
            {
                var entry = zip.CreateEntry(name);
                using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                w.Write(xml);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public void Pptx_NotesFollowTheirOwnSlide_EvenWhenNumbersDiffer()
    {
        // slide1 的备注是 notesSlide7 —— 按"同号"猜会挂空，这是真实产物里常见的情况
        var bytes = PptxZip(
            ("ppt/slides/slide1.xml", Slide("第一页正文")),
            ("ppt/slides/_rels/slide1.xml.rels", SlideRels(7)),
            ("ppt/notesSlides/notesSlide7.xml", Notes("讲稿：这里要强调口径")));

        var r = SosTextExtractor.Extract("t.pptx", bytes);

        r.Error.Should().BeEmpty();
        r.Body.Should().Contain("第一页正文");
        r.Body.Should().Contain("> 备注：讲稿：这里要强调口径",
            "备注必须挂在它真正所属的那一页后面 —— 序号不对应时按同号猜会挂错页");

        r.Body.IndexOf("第一页正文", StringComparison.Ordinal)
            .Should().BeLessThan(r.Body.IndexOf("讲稿", StringComparison.Ordinal));
    }

    [Fact]
    public void Pptx_NotesFallBackToSameIndex_WhenRelsMissing()
    {
        // 没有 rels 的产物（部分导出工具）：退回"同号"假设，聊胜于无
        var bytes = PptxZip(
            ("ppt/slides/slide2.xml", Slide("第二页")),
            ("ppt/notesSlides/notesSlide2.xml", Notes("同号备注")));

        var r = SosTextExtractor.Extract("t.pptx", bytes);

        r.Body.Should().Contain("> 备注：同号备注", "rels 缺失时不能直接放弃备注");
    }

    [Fact]
    public void Pptx_NotesTargetMayBeAbsolutePath()
    {
        // OPC 允许 Target 以 / 开头。按相对路径处理会拼成 ppt/slides/ppt/notesSlides/x.xml，
        // GetEntry 返回 null ⇒ 备注静默丢失
        var rels = """
            <?xml version="1.0" encoding="utf-8"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId2"
                Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/notesSlide"
                Target="/ppt/notesSlides/notesSlide1.xml" />
            </Relationships>
            """;

        var bytes = PptxZip(
            ("ppt/slides/slide1.xml", Slide("正文")),
            ("ppt/slides/_rels/slide1.xml.rels", rels),
            ("ppt/notesSlides/notesSlide1.xml", Notes("绝对路径备注")));

        var r = SosTextExtractor.Extract("t.pptx", bytes);

        r.Body.Should().Contain("> 备注：绝对路径备注");
    }

    [Fact]
    public void Pptx_FullPackage_OnlySlidesAndNotesAreIndexed()
    {
        // 真实产物有 [Content_Types].xml / presentation.xml / 双向 rels。
        // 抽取器只该取 slides + notes —— 把 presentation.xml 的文本混进来会让
        // "封面标题"这种词出现在不该出现的位置
        var bytes = PptxZip(
            ("[Content_Types].xml", """<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>"""),
            ("_rels/.rels", """<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"/>"""),
            ("ppt/presentation.xml", """<?xml version="1.0"?><p:presentation xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main"><p:sldIdLst/></p:presentation>"""),
            ("ppt/slides/slide1.xml", Slide("封面标题")),
            ("ppt/slides/_rels/slide1.xml.rels", SlideRels(1)),
            ("ppt/notesSlides/notesSlide1.xml", Notes("讲稿")),
            ("ppt/notesSlides/_rels/notesSlide1.xml.rels", """<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"/>"""));

        var r = SosTextExtractor.Extract("t.pptx", bytes);

        r.Body.Should().Contain("封面标题").And.Contain("> 备注：讲稿");
        r.Body.Should().NotContain("presentation");
    }

    /// <summary>真实 notesSlide：三个占位符（缩略图 / 正文 / 页码）。body 为空时不该输出任何备注。</summary>
    private static string NotesWithPlaceholders(string bodyText, int pageNo)
        => $"""
            <?xml version="1.0" encoding="utf-8"?>
            <p:notes xmlns:a="{A}" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
              <p:cSld><p:spTree>
                <p:sp><p:nvSpPr><p:cNvPr id="2" name="Slide Image Placeholder 1"/><p:cNvSpPr/><p:nvPr><p:ph type="sldImg"/></p:nvPr></p:nvSpPr><p:spPr/></p:sp>
                <p:sp><p:nvSpPr><p:cNvPr id="3" name="Notes Placeholder 2"/><p:cNvSpPr/><p:nvPr><p:ph type="body" idx="1"/></p:nvPr></p:nvSpPr><p:spPr/>
                  <p:txBody><a:bodyPr/><a:lstStyle/><a:p>{(bodyText.Length == 0 ? "<a:endParaRPr/>" : $"<a:r><a:t>{bodyText}</a:t></a:r>")}</a:p></p:txBody></p:sp>
                <p:sp><p:nvSpPr><p:cNvPr id="4" name="Slide Number Placeholder 3"/><p:cNvSpPr/><p:nvPr><p:ph type="sldNum" sz="quarter" idx="10"/></p:nvPr></p:nvSpPr><p:spPr/>
                  <p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:fld type="slidenum"><a:rPr lang="en-US"/><a:t>{pageNo}</a:t></a:fld></a:p></p:txBody></p:sp>
              </p:spTree></p:cSld>
            </p:notes>
            """;

    [Fact]
    public void Pptx_Notes_DoNotPickUpPageNumber()
    {
        // ★ 真实事故（2026-12-04，SOS「02 经验萃取」目录）：
        //   notesSlide 里有 sldImg / body / sldNum 三个占位符，直接抽所有 <a:t>
        //   的结果是**每页的"备注"都是页码数字** —— 46 页的 pptx 抽出 46 条「> 备注：1、2、3…」
        var bytes = PptxZip(
            ("ppt/slides/slide1.xml", Slide("正文")),
            ("ppt/slides/_rels/slide1.xml.rels", SlideRels(1)),
            ("ppt/notesSlides/notesSlide1.xml", NotesWithPlaceholders("", 7)));

        var r = SosTextExtractor.Extract("t.pptx", bytes);

        r.Body.Should().NotContain("> 备注", "body 占位符是空的 ⇒ 这页没有讲稿，不该输出备注块");
        r.Body.Should().NotContain("7", "页码不是备注内容");
    }

    [Fact]
    public void Pptx_Notes_KeepRealScript_AndDropPageNumber()
    {
        var bytes = PptxZip(
            ("ppt/slides/slide1.xml", Slide("封面")),
            ("ppt/slides/_rels/slide1.xml.rels", SlideRels(1)),
            ("ppt/notesSlides/notesSlide1.xml", NotesWithPlaceholders("大家好，我是测试部的魏峰", 7)));

        var r = SosTextExtractor.Extract("t.pptx", bytes);

        r.Body.Should().Contain("> 备注：大家好，我是测试部的魏峰");
        r.Body.Should().NotContain("7", "页码必须被占位符类型过滤掉，不能混进讲稿");
    }

    [Fact]
    public void Pptx_NoNotes_ProducesNoNotesBlock()
    {
        var bytes = PptxZip(("ppt/slides/slide1.xml", Slide("只有正文")));

        var r = SosTextExtractor.Extract("t.pptx", bytes);

        r.Body.Should().NotContain("> 备注");
    }

    [Fact]
    public void Pptx_NotesAreSearchable()
    {
        var bytes = PptxZip(
            ("ppt/slides/slide1.xml", Slide("封面")),
            ("ppt/slides/_rels/slide1.xml.rels", SlideRels(1)),
            ("ppt/notesSlides/notesSlide1.xml", Notes("超时阈值 3000")));

        var body = SosTextExtractor.Extract("t.pptx", bytes).Body;

        SqliteFts.IndexText(body).Should().Contain("超 时 阈 值 3000",
            "备注的唯一价值就是能被搜到 —— 抽出来但不进索引等于没做");
    }

    [Fact]
    public void Pptx_SlideNumbersAreSequential_NotFileIndexes()
    {
        // 删过幻灯片：文件是 slide1 / slide3，但给人看的页码应是 1 / 2
        var bytes = PptxZip(
            ("ppt/slides/slide1.xml", Slide("甲")),
            ("ppt/slides/slide3.xml", Slide("乙")));

        var r = SosTextExtractor.Extract("t.pptx", bytes);

        r.Body.Should().Contain("# Slide 1").And.Contain("# Slide 2");
        r.Body.Should().NotContain("# Slide 3", "页码是顺序号，不是文件编号");
    }

    // ── 兜底 ────────────────────────────────────────────────────────

    [Fact]
    public void Docx_NoParagraphs_FallsBackToRawText()
    {
        // 极罕见结构：没有任何 <w:p> / <w:tbl>，文字直接挂 <w:t>
        var xml = Docx("<w:t>裸文本</w:t>");

        var r = SosTextExtractor.Extract("t.docx", OfficeZip("word/document.xml", xml));

        r.Body.Should().Contain("裸文本", "兜底分支不能丢内容");
    }

    [Fact]
    public void Docx_EmptyDocument_ReportsError()
    {
        var r = SosTextExtractor.Extract("t.docx", OfficeZip("word/document.xml", Docx("")));

        r.Body.Should().BeEmpty();
        r.Error.Should().Contain("抽不出文字");
    }

    [Fact]
    public void LegacyDoc_IsRejectedWithAdvice()
    {
        var r = SosTextExtractor.Extract("old.doc", [1, 2, 3]);

        r.Error.Should().Contain(".docx", "老二进制格式要给出路，不能只说「不支持」");
    }

    [Fact]
    public void OversizedFile_IsSkipped()
    {
        var big = new byte[SosTextExtractor.MaxBytes + 1];

        var r = SosTextExtractor.Extract("big.txt", big);

        r.Error.Should().Contain("MB");
    }
}
