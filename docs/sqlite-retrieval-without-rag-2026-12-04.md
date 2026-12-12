# 用 SQLite 做检索，不用 RAG（小语料场景）

> 2026-12-04。回答「文档数量不大时，能不能不建向量库，直接用 SQLite 检索」。
>
> 结论：**能，而且本仓已经有一套跑通的实现** —— SOS 的正文搜索（现已提升为 `Core/Helpers/SqliteFts.cs` + `SosDbService.SearchTextAsync`）。它解决的核心难题不是"怎么建索引"，而是**中文怎么切**。

---

## 1. 先看已有答案：SOS 的三件套

| 环节 | 做法 | 位置 |
|---|---|---|
| 建表 | `CREATE VIRTUAL TABLE SosTextFts USING fts5(Body, tokenize='unicode61')` | `SosDbService.cs:94` |
| 入库 | 原文进 `SosText.Body`，**预切文本**进 `SosTextFts.Body`（`SqliteFts.IndexText`） | `SosDbService.cs:669,709` |
| 查询 | `SqliteFts.Query(q)` 把每个输入词切成 token、包成连续短语，词间 AND | `SqliteFts.cs` |
| 排序 | `bm25(SosTextFts)`（**越小越相关**）+ `LIMIT` | `SosDbService.cs:806,820` |

`rowid` 显式对齐 `SosText.Id`（`INSERT INTO SosTextFts(rowid, Body) VALUES($id, $b)`），所以能 JOIN 回原文取片段。

---

## 2. 为什么必须"预切"—— 这是唯一的坑

`unicode61` 分词器按「连续的字母/数字」切 token。中文没有空格，于是：

```
原文：用户登录失败
unicode61 切出来：["用户登录失败"]        ← 整句一个 token
查询「登录」→ MATCH '登录' → 0 命中
```

SOS 的做法是在**入库前**把中文逐字拆开、西文按词、用空格连接：

```
IndexText("用户登录失败，错误码 CS0246")
→ "用 户 登 录 失 败 ， 错 误 码 cs0246"     ← 中文单字成 token
```

然后 unicode61 按空格切，正好得到单字 token。查询时把用户的词也切成 token，**包成连续短语**：

```
Query("登录失败") → "用 户 登 录 失 败" 的短语匹配
→ MATCH '"登 录 失 败"'
```

短语约束保证了「这四个字必须连续」，所以不会出现「登」「录」分散在文档两端也命中的假阳性。

**这是全套方案里唯一需要动脑的地方，其余都是标准 FTS5 用法。**

---

## 3. 完整骨架（可直接照抄）

### 3.1 建表

```csharp
// 原文表：给展示/片段用
CREATE TABLE IF NOT EXISTS DocText (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    Source TEXT NOT NULL,          -- 文件路径 / 用例 ID / 知识库条目 ID
    Title  TEXT,
    Body   TEXT,                   -- 原文，不切
    Chars  INTEGER,
    UpdatedAt TEXT
);
CREATE INDEX IF NOT EXISTS idx_doctext_source ON DocText(Source);

// 倒排表：给检索用。FTS5 不是所有 SQLite 发行版都编进去，要能降级
CREATE VIRTUAL TABLE IF NOT EXISTS DocTextFts USING fts5(
    Body,
    tokenize='unicode61'
);
```

### 3.2 分词器（`Core/Helpers/SqliteFts.cs`，直接引用即可）

```csharp
internal static class Fts
{
    // CJK 统一表意文字 + 扩展 A + 兼容区
    private static readonly Regex CjkRe =
        new(@"[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]", RegexOptions.Compiled);

    /// <summary>中文逐字、西文逐词、其余作分隔符</summary>
    public static List<string> Tokens(string? s)
    {
        var tokens = new List<string>();
        var buf = new StringBuilder();

        void Flush()
        {
            if (buf.Length == 0) return;
            tokens.Add(buf.ToString().ToLowerInvariant());
            buf.Clear();
        }

        foreach (var ch in s ?? "")
        {
            if (CjkRe.IsMatch(ch.ToString()))
            {
                Flush();
                tokens.Add(ch.ToString());          // 单字
            }
            else if (char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' or '+' or '#')
            {
                buf.Append(ch);                     // CS0246 / v1.2.3 / snake_case 保持完整
            }
            else Flush();                            // 标点/空白 = 分隔
        }

        Flush();
        return tokens;
    }

    public static string IndexText(string? s) => string.Join(" ", Tokens(s));

    /// <summary>查询串 → FTS5 MATCH 表达式：每个词包成连续短语，词间 AND</summary>
    public static string Query(string? q)
    {
        var parts = new List<string>();
        foreach (var term in (q ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var toks = Tokens(term);
            if (toks.Count == 0) continue;
            // 引号只可能出现在切好的 token 里，不会被用户输入注入
            parts.Add("\"" + string.Join(" ", toks) + "\"");
        }
        return string.Join(" AND ", parts);
    }
}
```

### 3.3 写入（更新时先删 FTS 行）

```csharp
public void Upsert(long id, string source, string title, string body)
{
    using var tx = conn.BeginTransaction();

    // 1) 原文表 upsert
    // 2) FTS 表：先删 rowid 再插（FTS5 没有 UPSERT）
    var del = conn.CreateCommand();
    del.Transaction = tx;
    del.CommandText = "DELETE FROM DocTextFts WHERE rowid=$id";
    del.Parameters.AddWithValue("$id", id);
    del.ExecuteNonQuery();

    var ins = conn.CreateCommand();
    ins.Transaction = tx;
    ins.CommandText = "INSERT INTO DocTextFts(rowid, Body) VALUES($id, $b)";
    ins.Parameters.AddWithValue("$id", id);
    ins.Parameters.AddWithValue("$b", Fts.IndexText(body));   // ← 预切
    ins.ExecuteNonQuery();

    tx.Commit();
}
```

### 3.4 查询

```sql
SELECT d.Source, d.Title, d.Body,
       bm25(DocTextFts) AS score          -- 越小越相关
FROM DocTextFts
JOIN DocText d ON d.Id = DocTextFts.rowid
WHERE DocTextFts MATCH $q
ORDER BY score
LIMIT $limit;
```

`$q` 用 `Fts.Query(userInput)` 生成。**不要**把用户输入直接拼进 MATCH —— 双引号、`*`、`NEAR` 都是 FTS5 语法。

### 3.5 片段与高亮

不要用 FTS5 的 `snippet()` / `highlight()` —— 它们作用在**预切后的文本**上，输出会是 `用 户 登 录 失 败` 这种带空格的碎片。正确做法（SOS 同款）：从 `DocText.Body` 原文里按命中词找位置截窗。

```csharp
static string Snippet(string body, IReadOnlyList<string> terms, int radius = 80)
{
    // 中文按字找、西文按词找；取第一个命中的位置，前后各 radius 字符
    foreach (var t in terms.OrderByDescending(x => x.Length))
    {
        var at = body.IndexOf(t, StringComparison.OrdinalIgnoreCase);
        if (at < 0) continue;
        var start = Math.Max(0, at - radius);
        var len = Math.Min(body.Length - start, radius * 2);
        return (start > 0 ? "…" : "") + body.Substring(start, len).Replace('\n', ' ') + "…";
    }
    return body.Length <= radius * 2 ? body : body[..(radius * 2)] + "…";
}
```

---

## 4. 中文的三种切法，怎么选

| 方案 | 索引膨胀 | 召回 | 精度 | 依赖 | 适合 |
|---|---|---|---|---|---|
| **逐字预切**（SOS） | 2~3× | 高（任意子串都能命中） | 中（单字打分区分度低） | 零 | **默认选它** |
| `tokenize='trigram'` | 3~5× | 高（真子串匹配） | 中 | SQLite ≥ 3.34 | 不想自己切、且能接受索引大 |
| 外部分词（jieba/自研） | 1.2× | 中（**分词错就永久搜不到**） | 高 | 需要分词器 | 语料领域固定、词表可控 |

**为什么默认选逐字**：分词器一旦把「登录失败」切成「登录 / 失败」，用户搜「录失」就永远搜不到 —— 而测试场景里搜的常常是**半个词、一个错误码片段、一段日志原文**。逐字预切的召回上限最高，代价只是索引大一点（小语料下无所谓）。

`trigram` 的坑：它**不支持前缀查询**（`MATCH '登*'` 无效），且 `LIKE` 优化与它互斥。

---

## 5. 规模与判据：什么时候 SQLite 就够

**文档数量不是决定性因素，查询形态才是。**

| 规模 | 建议 |
|---|---|
| < 5,000 篇 | FTS5 甚至 `LIKE '%kw%'` 都够（全表扫描几十毫秒） |
| 5,000 ~ 500,000 篇 | **FTS5 正合适** —— 倒排索引，毫秒级，比向量检索快一个数量级 |
| > 500,000 篇，或需要语义 | 才考虑向量 / 混合 |

**一条可执行的判据**：拿 50 条真实查询（从聊天记录里捞）跑一遍 FTS5，人工看 top-5：

- 命中率 **> 80%** ⇒ 不用上向量
- 命中率 50~80% ⇒ 加**同义词表**（把「报错/异常/失败」映射成同一组词），通常能补到 80%+
- 命中率 < 50% ⇒ 说明用户的提问方式和文档用词**系统性错位**，这才是向量真正擅长的场景

第二条最容易被忽略：**很多"检索不好"其实是同义词问题，不是语义问题**。加一张 20 行的同义词表，比建一个向量库便宜两个数量级。

---

## 6. 和 RAG 不是二选一

如果两边都有，正确做法是**各管一段**再融合：

| 查询形态 | 谁更强 |
|---|---|
| 用例 ID、错误码 `CS0246`、文件路径、日志原文 | **FTS5**（向量对精确标识符天然弱） |
| 中文术语（"登录失败"） | **FTS5**（向量对短词、专有名词不稳） |
| "怎么配置那个东西"（用户不知道术语） | 向量 |

融合用 RRF（Hindsight 的做法，`engine/search/fusion.py:49`）：

```
score(d) = Σ_over_lists  1 / (k + rank_i(d))      k = 60
```

它只用**名次**不用分数，所以不需要把 BM25 分数和余弦相似度归一化 —— 这是它比"加权求和"省事的地方。

---

## 7. 六个容易踩的坑（都是从 SOS 代码里读出来的）

1. **FTS5 可能没编进 SQLite** —— 建表要 try/catch，失败降级成"只能按文件名搜"（`SosDbService.cs:89-101`）。别假设它一定有。
2. **`bm25()` 越小越相关** —— 排序写 `ORDER BY score` 而不是 `DESC`。写反了会把最不相关的排第一，而且看起来"有结果"，最难发现。
3. **FTS5 没有 UPSERT** —— 更新必须"先 `DELETE WHERE rowid=$id` 再 INSERT"，否则同一 `rowid` 会插出重复行。
4. **`rowid` 必须显式对齐** —— `INSERT INTO Fts(rowid, Body) VALUES($id, $b)`。不指定的话 SQLite 自己分配，JOIN 就错位。
5. **不要拼 MATCH 字符串** —— 用户输入里的 `"`、`*`、`NEAR`、`OR` 都是语法。要么走 `Fts.Query` 包短语，要么整串当短语 `"..."`。
6. **`snippet()` 不能直接用于中文预切索引** —— 输出是带空格的碎片。片段从原文表截。

---

## 8. 落到本仓的两条路

**路 A（已完成，2026-12-04）**：`SosFts` → `Core/Helpers/SqliteFts.cs`（`public static`），
`SosDbService` 三处引用同步改名，旧文件删除，新增 `SqliteFtsTests` 19 条单测。

搬之前核实过：它是**纯函数**（`Tokens / IndexText / Query / FirstTerm / Snippet` 五个），
零表名、零连接、零 IO —— 所以搬动只是改命名空间与可见性，没有行为变化。

剩下的一步是**接 RAG**：文档检索加一路 BM25，与现有向量结果做 RRF（§6）。

**路 B（更彻底）**：把 SOS 的 `SosDbService` 里"建表 + upsert + 搜索"三段抽成一个通用的 `SqliteTextIndex`，SOS 与 RAG 都用它，只传表名。

判据：如果只有 RAG 一个新增调用方，走路 A（搬三个纯函数）；如果还想接第三、第四个语料（用例库、缺陷库、日志），走路 B。

---

## 9. 一句话

**小语料下 SQLite 检索的关键不是"用 FTS5"，是"入库前把中文逐字切开"** —— 这一件事做了，其余全是标准用法；没做，`unicode61` 会让中文检索直接失效，而且**不报错**，只是永远搜不到。

---

## 10. Office 语料（docx / pptx / xlsx / pdf）怎么处理

先纠正一个常见误判：**SOS 已经完整支持 Office 了**，不用重做。真正的风险不在"检索"，在"抽取质量" —— 抽错的东西，切词再准也搜不到。

### 10.1 现状：三种解析器，都不重

`Tools/Services/SosTextExtractor.cs`（`ExtVer = 1`）：

| 格式 | 解析方式 | 依赖 |
|---|---|---|
| `.docx` / `.pptx` | **直接解 ZIP 读 XML**（`ReadOoxmlText` / `ReadXmlEntry`） | 零（`System.IO.Compression` + `XDocument`） |
| `.xlsx` / `.xls` | NPOI（`XSSFWorkbook` / `HSSFWorkbook` + `DataFormatter`） | NPOI |
| `.pdf` | `PdfDocument.Open`（PdfPig） | PdfPig |
| 纯文本类 | UTF-8 严格解，失败退 GBK | 零 |

**docx/pptx 不用 OpenXml SDK 而是自己解 ZIP**，是个划算的取舍：省一个重依赖，代价是丢结构（下面会说）。

### 10.2 逐体裁：保留了什么、丢了什么

**docx**（`ReadOoxmlText` → `ReadXmlEntry`）

- 保留：按 `<w:p>` 分段 → 每段一行（**段落边界在，短语匹配才有意义**）
- 丢失：**表格的列关系**。表格里每个 `<w:tc>` 里的 `<w:p>` 也被当段落，于是每个单元格**单独一行**：

```
原文表格：  | 场景 | 超时 |
            | 登录 | 3000 |
抽取结果：  场景
            超时
            登录
            3000
```

后果：搜「登录 3000」的短语匹配**必然失败**（中间隔了别的行）。而 `RagIndexer.ExtractDocx` 是**按行用 `|` 拼接**的（`Agent/Rag/RagIndexer.cs:304`，注释明说"表格输出成 markdown 行，保住列关系"）—— 同一个产品里两套 docx 抽取，SOS 这套更弱。

**pptx**（`ReadPptx`）

- 保留：按 `slide(\d+)` **数字排序**（不是 zip 里的字典序），每页前加 `# Slide N`
- 丢失：**备注页**（`ppt/notesSlides/notesSlideN.xml`）没抽 —— 而讲稿、口径说明常常就写在备注里

**xlsx / xls**（`ReadWorkbook`）

- 保留：`# sheet 名` 分组 + 每行 `cell1 | cell2 | cell3`（**列关系在**）+ `DataFormatter` 把日期/数字格式化成显示值（不会出现 `45000` 这种序列号）
- 限制：`MaxSheetRows = 20000`（超出的行不读）
- 丢失：公式本身（只取计算值）、批注、合并单元格的语义

**pdf**（`ReadPdf`）

- 保留：逐页 `page.Text`
- 丢失：**扫描件/纯图片 PDF 抽不出任何文字**（`Error` 记"抽不出文字（可能是纯图片/扫描件/空文档）"）、表格列关系、页眉页脚会混进正文

### 10.3 三个真实风险（比"切词准不准"更值得管）

**① 跨单元格的短语匹配：召回变好、精度变差**

`ReadWorkbook` 用 ` | ` 分隔单元格，而 `SqliteFts.Tokens` 把 `|` 当**分隔符丢掉**，所以 token 序列是连续的：

```
抽取：登录 | 3000        → tokens: 登 录 3000
查询："登 录 3000"       → 命中 ✓
```

好处：跨列搜索能工作。坏处：**"登录"和"3000"在同一个表格里但不相邻也会命中**。这在"找一个具体配置值"时会产生假阳性 —— 但比搜不到好，可以接受。

**② 截断是静默的**

`MaxBytes = 15MB`（超了不抽）、`MaxChars = 400_000`（超了只留前 40 万字）。两者都会写进 `SosText.Note`，但**搜索时不返回 Note** —— 用户搜不到后半段内容时，界面上没有任何线索说明"这个文件只索引了前 40 万字"。

**③ `.doc` / `.ppt` 明确不支持**

`Extract` 里直接返回错误："暂不支持 .doc（97-2003 老二进制格式），请另存为 .docx 后重试"。这条写得很好（给了出路），但如果 SOS 仓库里老格式占比高，等于**这一块完全不可检索**。

### 10.4 四个可落地的改进（按性价比）

**① docx 表格按行拼接（✅ 已完成 2026-12-04）**

已改 `ReadXmlEntry`：遍历 `Descendants()`，`tbl` 分支按 `<w:tr>` 输出 `| a | b |`，
`p` 分支用 `case "p" when !el.Ancestors().Any(tbl)` 排除表格内段落（否则同一段文字出现两次）。

顺带发现 **docx 与 pptx 可以共用这一份逻辑**：`w:p`/`w:tbl` 与 `a:p`/`a:tbl` 的 `LocalName` 同名，
所以 pptx 表格也一起受益，不用写第二套。

**真实文档实测**（`TestStudio/KnowledgeBase` 下的产品规格书，53KB）：
修订记录表格 7 行全部输出成 `| 日期 | 修订版本 | 变更申请号 | 修改章节 | 修改描述 | 作者 |` 这种形式，
空单元格留位（`|  |  |` 保持列位），段落与目录照旧。

**⚠ 改完必须 bump `ExtVer`**（1 → 2）。`SosTextIndexService` 用它判断"已索引正文是否过期"
（`st.ExtVer == SosTextExtractor.ExtVer` 才跳过），不改这个数，**已索引的文件永远不会重建** ——
用户升级后搜到的还是旧的散行格式，改动等于没做。这是这类改动最容易漏的一步。

收益：表格里的"场景 | 超时 | 3000"能一句搜到。这是**最高性价比**的一条 —— 现场文档里表格密度极高。

**改的时候必须避开一个坑**（`RagIndexer.cs:317-319` 的注释记着实战教训）：遍历要用 `Descendants()` 而不是 `Elements()`。
只看直接子节点时，**被内容控件/自定义 XML 包一层的段落会整段漏掉** —— 实测一份 99k 字的方案只抽出 2.4k 字，进库 6 块。
SOS 现在用的就是 `Descendants`（没问题），改表格逻辑时别顺手退回 `Elements`。

**② 补 pptx 备注页（✅ 已完成 2026-12-04）**

**这里有个必须先搞清的坑：slide 与 notesSlide 的序号不一定对应。**
`slide1.xml` 的备注完全可能是 `notesSlide7.xml` —— 真实映射写在
`ppt/slides/_rels/slideN.xml.rels` 里（`Relationship` 的 `Type` 以 `/notesSlide` 结尾）。
按"同号"硬猜，在删过幻灯片 / WPS 另存 / 合并过的产物上会把备注挂到**别的页**，
而且不报错 —— 用户搜到的备注显示成另一页的内容，比搜不到更误导。

实现（`ResolveNotesPath`）：
1. 读 `slideN.xml.rels`，找 `Type` 以 `/notesSlide` 结尾的关系，取 `Target`；
2. `Target` 规范化（`../notesSlides/x.xml` 相对 `ppt/slides`；也接受 `/ppt/...` 绝对路径，
   OPC 允许，少数导出工具就这么写）；
3. rels 缺失时**退回同号假设**（fallback，不是主路径）。

拼接格式用 markdown 引用块，多行备注每行都带 `> `：

```
# Slide 3
季度目标：把超时率降到 1% 以下
> 备注：这里要强调口径 —— 只统计主链路
> 旁路不计入
```

顺带保留了一个既有语义：`# Slide N` 的 N 是**顺序号**（给人看的页码），不是文件编号。
删过幻灯片后文件是 `slide1/slide3`，但页码仍应是 1、2。

**⚠ 又要 bump `ExtVer`**（2 → 3）：否则已索引的 pptx 不会重抽，备注永远搜不到。

**③ 截断要能被搜到**

在 `SosTextHit` 里带上 `Note`（或至少带一个 `Truncated` 标志），搜索结果显示"该文件仅索引前 40 万字"。改一个返回字段，不改检索逻辑。

**④ 老格式给一条出路**

`.doc/.ppt` 现在只有"请另存为"的提示。如果这类文件多，可以：装配期检测到就写一条 warning 到索引报告（"仓库里有 N 个 .doc，无法检索"），让用户知道规模，而不是逐个撞。

### 10.5 检索策略：三层，别只靠正文

Office 语料的特点是**文件名/标题的信息量很高**（"XX系统接口清单V2.3.docx"），所以别把宝全押在正文上：

| 层 | 靠什么 | 什么时候用 |
|---|---|---|
| **L1 文件名** | `Files` 表 + `SosSearchFiles` | 用户知道文档大概叫什么 —— 最快、最准 |
| **L2 正文** | `SosTextFts`（本文档 §3） | 用户记得内容但忘了文件名 |
| **L3 结构标记** | `# Slide N` / `# sheet 名` / 表格行 | 定位到"第几页、哪个 sheet" —— 这一层 SOS 已经做了，是它比通用 RAG 强的地方 |

**关键判断**：Office 检索的质量上限由**抽取时的结构标记**决定，不由切词算法决定。SOS 已经做了 slide 序号和 sheet 名（这是对的），缺的是 docx 表格的列关系与 pptx 备注。

### 10.6 一句话

**Office 的检索问题，九成是抽取问题**：表格抽成散行、备注页没抽、扫描件抽不出、大文件截断不可见。切词（`SqliteFts`）已经把中文这一关过了，剩下的该在 `SosTextExtractor` 里改。

---

## 11. 真实 SOS 实测（2026-12-04）

用生产库跑通「连接 → 下载 → 抽取 → FTS5 搜索」全链路，验证 ①② 在真实 Office 语料上的效果。

### 11.1 连接（两个坑）

| 坑 | 现象 | 结论 |
|---|---|---|
| **`E1.数采网关` 是库别名，不是项目名** | 登录后拿它当项目查，报 400 / **Error-ID 421** | 31 个库之一（`Aliases[15]`），项目根是 `$/03数采网关` |
| 只填 Server/Name/Password | 抛"缺少数据库别名（-alias）" | `SosConfig` 必填 `Alias`（或 `UsePath + Database`） |

排查顺序：先 `SosWireClient.ReadBanner(server)`（**免登录**）拿全部别名与库路径，再填 `Alias`。

⚠ **Error-ID 421 不在 `Codes` 字典里**（字典只到 420），且服务器返回的是 GBK 中文，按 UTF-8 解会乱码。看到 421 先怀疑**别名/库不对**，不要先怀疑账号密码。

### 11.2 抽取结果（4 个目录 / 14 个 Office 文件）

docx 表格列关系完整，会议纪要与实验报告的表头都是对的：

```
| 时    间 | 2025-06-24 | 地     点 | 镇海炼化油库管理中心办公室 |
| 实验人 | 赵佩然 | 日期 | 2019.08.14 |
```

xlsx 正常（`005_数采网关_客户需求列表.xlsx` 73 行表格）。

### 11.3 端到端 FTS5：跨列短语真的能搜到

把真实 docx 抽出的正文切词入库，用 `SqliteFts.Query` 生成表达式：

| 查询 | MATCH 表达式 | 命中 |
|---|---|---|
| `实验人 赵佩然` | `"实 验 人" AND "赵 佩 然"` | **1** ✓ 跨列短语（表格内容） |
| `Python 网络配置` | `"python" AND "网 络 配 置"` | **1** ✓ |
| `数采网关` | `"数 采 网 关"` | 0 |
| `不存在的词组合` | `"不 存 在 的 词 组 合"` | 0 ✓ 无假阳性 |

「数采网关」命中 0 **不是 bug** —— 查证后正文里确实没有这四个字（产品名只在文件名与页眉）。**遇到"搜不到"要先验证正文是否真含该词，再怀疑切词。**

### 11.4 真实数据暴露并修掉的两个问题

**① Excel 全空行输出成 `|  |  |`**

旧实现只判 `line.Length > 0`，而 `string.Join(" | ", ["","",""])` 是 `" |  | "`，Trim 后仍非空。真实预算/决算表里成片空行全进了索引——白占体积，还把文档长度算多了（BM25 的长度归一化跟着失真）。

**② Excel 表格没有前后竖线**

第一列非空时输出 `a | b`，第一列为空时才是 ` | a | b` —— 同一份索引里两种形状并存。检索侧想按 `"| "` 认表格行就得写两个分支。已统一成 docx/pptx 的 `| a | b |`。

### 11.5 一个数据问题（不是代码问题）

`060_2023年决算_数采网关.xlsx`（5.4MB）抽取报 `ZipException: EOF in header`。抽取器**正确报错、不崩溃**（`Error` 字段），文件本身 zip 结构有问题。这类文件在索引报告里能看到失败原因，不需要改代码。

### 11.6 诚实的边界

**没有 pptx 样本**（这几个目录里一个都没有）—— 备注页逻辑只有构造的完整包测试覆盖，未经真实数据验证。等真实 pptx 出现时值得再跑一遍。

`ExtVer` 一天内 bump 到 **5**（1→2 docx 表格 →3 pptx 备注 →4 Excel 空行 →5 Excel 竖线）。每次改抽取逻辑都必须 bump，否则已索引的文件不会重建。

---

## 12. pptx 真实语料验证（`1.产品研发` 库，2026-12-04）

用户指定的目录 `$/07测试部/02 经验萃取`：**81 个文件，79 个 pptx** —— 正好补上 §11.6 说的"没有 pptx 样本"。

### 12.1 发现的真 bug：备注抽到的是页码

第一轮抽取 6 个 pptx，其中 46 页的那份报 `notes=46`，但每条都是 `> 备注：1`、`> 备注：2`……

dump 真实 `notesSlide1.xml` 后看清结构——**每页备注有三个占位符**：

```xml
<p:sp><p:nvPr><p:ph type="sldImg"/></p:nvPr>        <!-- 幻灯片缩略图，无文字 -->
<p:sp><p:nvPr><p:ph type="body" idx="1"/></p:nvPr>   <!-- 讲稿正文 -->
<p:sp><p:nvPr><p:ph type="sldNum" idx="10"/></p:nvPr>
  <a:p><a:fld type="slidenum"><a:t>1</a:t></a:fld></a:p>   <!-- 页码 -->
```

`ReadXmlEntry` 抽所有 `<a:t>`，于是**每页都"有备注"，内容就是页码**。

修法（`ReadNotesText`）：只认 `ph type="body"`（或没写 type 的占位符），`sldImg` / `sldNum` 一律跳过。

**修复效果**：那份 46 页的 pptx 从 `notes=46`（全是页码）变成 `notes=0`（确实没写讲稿），字符数从 4647 降到 4240（少了 46 个数字）。

### 12.2 真讲稿验证

扫了 11 个 pptx（<10MB 的），**只有 1 个有真备注**：

`260320_汽油调合惠州项目&海南产品测试阶段性复盘_经验萃取_魏峰.pptx`（109KB，8 页）

```
[# Slide 1] > 备注：大家好，我是测试部的魏峰。今天我将为大家带来关于“汽油调合惠州项目”与“海南产品测试”的阶段性复盘报告。本次复盘旨在总结我们在过去…
```

备注挂在第 1 页，内容是**真讲稿**，页码被正确过滤。

### 12.3 另一个真实问题：15MB 上限把 pptx 挡在门外

79 个 pptx 里随手取的 3 个就有 2 个是 **17~19MB**（PPT 带图很容易超 15MB）。按旧的 `MaxBytes = 15MB`，这一类**根本没进索引**，而用户看不出来（`Error` 只在 `SosText` 表里）。

修法：**docx / pptx 单独放宽到 200MB**（`MaxOoxmlBytes`）。

理由：这两类只解压 `word/document.xml` / `ppt/slides/*.xml` / `ppt/notesSlides/*.xml`，**图片与嵌入对象从不进解析**，只是躺在 zip 里。文件大 ≠ 解析贵。

xlsx / xls 不享受放宽：NPOI 要遍历全部单元格，大表是真慢。pdf 同理（PdfPig 解析全页）。

**效果**：17MB 的从 `chars=0 / ERR=超过15MB` 变成 `chars=5760 / slides=19`；19MB 的变成 `chars=2687 / slides=19`。

### 12.4 一个诚实的观察

扫了 11 个「经验萃取」类 PPT，**只有 1 个写了讲稿备注**。这类 PPT 普遍是"图 + 少量文字"，备注功能对它们收益有限。

但**功能本身是对的**（有就抽，没有就不输出），而且成本极低（只多读一个 XML 成员）。真正值得记的是 §12.1 那个 bug —— 如果不修，"每页都有备注"会让人误以为语料质量很高，实际全是页码噪音。

### 12.5 累计口径

`ExtVer` 到 **6**：

| 版本 | 改动 |
|---|---|
| 2 | docx/pptx 表格按行输出 |
| 3 | pptx 备注页抽取（rels 映射） |
| 4 | Excel 全空行跳过 |
| 5 | Excel 表格补前后竖线 |
| 6 | pptx 备注只取 body 占位符；docx/pptx 上限放宽到 200MB |

---

## 13. 修 bug：扩展名与真实格式不符（2026-12-04）

§11.5 把 `060_2023年决算_数采网关.xlsx`（5.4MB）的抽取失败记成了"数据问题"。**这个判断是错的**，追下去发现是我们的 bug。

### 13.1 诊断链

| 步骤 | 观察 |
|---|---|
| 1. 下载完整性 | `data.Length = 5597184`，帧头 `Original-Size = 5597184` **一致** ⇒ 下载完整 |
| 2. 裸 zip 打开 | `InvalidDataException: End of Central Directory record could not be found` |
| 3. **文件头** | `D0 CF 11 E0 A1 B1 1A E1` ⇒ **OLE2**（97-2003 容器），不是 zip |
| 4. 结论 | 文件实际是 **`.xls`**，扩展名被改成了 `.xlsx` |

我们只按扩展名分派 ⇒ 拿 `XSSFWorkbook`（zip 解析器）去开 OLE2 文件 ⇒ 报 zip 错。

**这类"改名"在真实仓库里不罕见**（另存时选错格式、或为了"看起来新"），而失败信息（zip 错）**完全指不到真正原因** —— 用户只会觉得"这个文件坏了"。

### 13.2 修法：按文件头纠正

```csharp
// 50 4B 03 04 = ZIP（docx/xlsx/pptx）
// D0 CF 11 E0 A1 B1 1A E1 = OLE2（doc/xls/ppt）
private static string SniffExt(string ext, byte[] data) => ...
```

两个方向都处理：`.xlsx` 实为 OLE2 → 走 HSSF；`.xls` 实为 zip → 走 XSSF。

同时在 `Note` 里写明"实际格式 .xls（扩展名是 .xlsx）"，用户才知道文件被改过名。

### 13.3 第二层：它是**加密**的

魔数纠正后走了 HSSF，但抛 `EncryptedDocumentException`：

> The supplied spreadsheet seems to be an Encrypted .xlsx file. It must be decrypted before use by XSSF, it cannot be used by HSSF

**加密的 Office 文件也是 OLE2 容器**（里面装 `EncryptedPackage` 流），所以魔数会把它认成老格式。

修：OLE2 里搜 UTF-16LE 的 `EncryptedPackage`（目录项名就是这么存的），命中就给人话：

```
文件已加密（受密码保护），无法抽取正文；如需检索请另存为不加密版本
```

比一句英文异常有用得多 —— 用户至少知道"该去要密码或要一份不加密的"。

### 13.4 判据

- **扩展名是用户输入，文件头是事实**。凡按扩展名选解析器的地方，都该先看一眼魔数（成本 4 行）。
- 加密文档**不要试图解**（需要密码，也不该在检索侧处理）。识别出来 + 说清原因，就是正确行为。
- 顺手把"`Error` 里只有一句英文异常"改成了人话 —— 索引报告是给人看的。

`ExtVer` 到 **7**（普通 .xls 改名成 .xlsx 的文件从此能抽出，属于抽取结果变化）。

---

## 14. 同步提速与删除同步（2026-12-04）

三处改动，都只碰同步，不碰检索。

### 14.1 一个必须先纠正的事实

§13 之前我写过「写库是 `DELETE FROM Folders; DELETE FROM Files;` 再全量重插」——**那是废弃的 `SaveFullIndexToDbAsync111`**。当前实现是：

```sql
DELETE FROM Folders;                                    -- 只清目录表
INSERT INTO Files ... ON CONFLICT(FileName,ParentPath)  -- 文件是 upsert
  DO UPDATE SET Version=excluded.Version, CheckInDate=excluded.CheckInDate;
```

所以**新增和修改早就是增量的**，真正缺的是**删除**：服务端删掉的文件在本地永远留着。

### 14.2 删除同步（正确性问题）

修法：用集合差，而不是协议里的 126「已删文件列表」。

```
serverKeys = 本次同步拿到的全部 (ParentPath, FileName)
localKeys  = SELECT ParentPath, FileName FROM Files
差集 → 一条命令清三张表：
  DELETE FROM SosTextFts WHERE rowid IN (SELECT Id FROM SosText WHERE ParentPath=$d AND FileName=$n);
  DELETE FROM SosText   WHERE ParentPath=$d AND FileName=$n;
  DELETE FROM Files     WHERE ParentPath=$d AND FileName=$n;
```

**为什么不用 126**：`GetFileList` 返回该目录**当前全部文件**，所以"本地有、服务端清单没有"就是删除 —— **零额外请求**，而且能覆盖"删了又 purge"（126 只列回收站里还没清掉的）。

**为什么必须连 `SosText` 一起删**：`SosText.PruneTextAsync` 只在**建正文索引时**才跑，用户可能几个月不点。不删就会出现"按内容搜得到、点开没有"。

### 14.3 树只拉一次

```csharp
// 旧：每个目录各拉一次自己的子树（而每次只取直接子项）
var treeTask = _sosService.GetProjectTreeAsync(currentNode.FullPath);

// 新：一次拉回全树，按「父路径 → 直接子项」建索引
var treeIndex = await BuildTreeIndexAsync(ct);   // 1 次
bool treeInIndex = treeIndex.ContainsKey(currentNode.FullPath);
```

**实测依据**（`E1.数采网关`，3399 节点）：抽 9 个目录（含 `$/02工作区` 这种 2331 后代的）单独拉，与根树里同前缀的逐个比对，**missing=0 / extra=0**。

**兜底**：树里查不到的目录，递归时仍走原来的"树 + 文件"双请求 —— 服务端截断或权限差异时行为退化成旧版，不会漏目录。

### 14.4 忽略名单支持通配

原来只支持精确名称（`02工作区`、`09工作区` 要写两行）。现在模式 B 走 `Core.Helpers.GlobMatch`，`*工作区` 一条覆盖全部编号。

模式 A（`$/...` 绝对路径）**保持原样**（精确 + 前缀），没有加通配 —— 路径级通配的语义容易歧义（`*` 要不要跨 `/`），先不碰。

### 14.5 实测收益

`1.产品研发` 库有 **8464 个节点**，`E1.数采网关` 有 **3399 个**，合计 11863 个目录：

| | 请求数 |
|---|---|
| 旧（每目录 2 次） | 23726 |
| 新（1 + 每目录 1 次） | 11864 |

**少一半**，且不再重复传输子树（原来每个目录都把自己的整棵子树传一遍，平方级）。

### 14.6 验证

端到端跑通「真实 SOS → 同步 → 建索引 → 搜索 → 模拟删除 → 搜索消失」：

```
树节点 8464，一级目录 10 个
$/07测试部/02 经验萃取 文件 81 个
抽取：1379 字，备注 1 处
删除前搜索「魏峰」命中 1 条；删除后 0 条
```

单测：
- `SosIndexPruneTests` 4 条（删除同步 / 无变化不误删 / 版本更新 / 同名文件跨目录不连带删）
- `GlobMatchTests` 17 条（精确 / 通配 / 大小写 / 空模式 / 正则元字符 / `*工作区` 真实场景）
