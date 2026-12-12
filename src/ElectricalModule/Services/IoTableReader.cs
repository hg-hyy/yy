using System.IO;
using System.Text;

namespace ElectricalModule.Services.Plc;

public sealed record ExternalIoRow(string Name, string Address, string DataType, string Comment, string Source);

/// <summary>
/// 读取外部 IO 表（TIA Portal 导出的变量表，或自己整理的 Excel/CSV）。
/// 列名按别名自动识别（中英文均可）：名称/Name、地址/Logical Address、数据类型/Data Type、注释/Comment。
/// CSV/TXT 内置支持；读 .xlsx 需要 NuGet 包 ClosedXML，并在项目里定义编译符号 CLOSEDXML，否则请先另存为 CSV。
// NuGet: ClosedXML。项目属性 → 生成 → 条件编译符号里加上 CLOSEDXML。
/// </summary>
public static class IoTableReader
{
    private static readonly string[] NameAliases = { "name", "名称", "符号", "符号名", "symbol", "symbolicname", "tag", "tagname", "变量", "变量名" };
    private static readonly string[] AddressAliases = { "logicaladdress", "address", "absoluteaddress", "地址", "逻辑地址", "绝对地址" };
    private static readonly string[] TypeAliases = { "datatype", "type", "数据类型", "类型" };
    private static readonly string[] CommentAliases = { "comment", "注释", "说明", "描述", "备注", "description" };

    public static List<ExternalIoRow> Read(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var tables = new List<(string Name, List<string[]> Rows)>();

        if (ext is ".xlsx" or ".xlsm")
        {
#if CLOSEDXML
            tables.AddRange(XlsxTableReader.ReadAllSheets(path));
#else
            throw new NotSupportedException("读取 .xlsx 需要引用 ClosedXML 并定义 CLOSEDXML 编译符号；或先在 Excel 中另存为 CSV。");
#endif
        }
        else
        {
            tables.Add((Path.GetFileName(path), ParseCsv(ReadText(path))));
        }

        var result = new List<ExternalIoRow>();
        foreach (var (name, rows) in tables) result.AddRange(ParseTable(rows, name));
        return result;
    }

    // ───── 表头识别与行解析 ─────

    public static List<ExternalIoRow> ParseTable(List<string[]> rows, string source)
    {
        var result = new List<ExternalIoRow>();

        // 找表头：同时含“名称”和“地址”两类列名的第一行
        int headerIdx = -1, nameCol = -1, addrCol = -1, typeCol = -1, commentCol = -1;
        for (int i = 0; i < rows.Count && i < 30; i++)
        {
            var cols = rows[i].Select(NormalizeHeader).ToList();
            var n = FindCol(cols, NameAliases);
            var a = FindCol(cols, AddressAliases);
            if (n < 0 || a < 0) continue;

            headerIdx = i; nameCol = n; addrCol = a;
            typeCol = FindCol(cols, TypeAliases);
            commentCol = FindCol(cols, CommentAliases);
            break;
        }
        if (headerIdx < 0) return result;

        string Cell(string[] row, int col) => col >= 0 && col < row.Length ? row[col].Trim() : "";

        for (int i = headerIdx + 1; i < rows.Count; i++)
        {
            var row = rows[i];
            var name = Cell(row, nameCol);
            var addr = Cell(row, addrCol);
            if (name.Length == 0 && addr.Length == 0) continue;
            result.Add(new ExternalIoRow(name, addr, Cell(row, typeCol), Cell(row, commentCol), $"{source} 第 {i + 1} 行"));
        }
        return result;
    }

    private static string NormalizeHeader(string s)
        => new string(s.Where(c => !char.IsWhiteSpace(c) && c != '_' && c != '-').ToArray()).ToLowerInvariant();

    private static int FindCol(List<string> cols, string[] aliases)
    {
        for (int i = 0; i < cols.Count; i++)
            if (aliases.Contains(cols[i])) return i;
        return -1;
    }

    // ───── 文本读取与 CSV 解析 ─────

    /// <summary>UTF-8（含 BOM）优先；解码失败按 GB18030 处理（中文 Excel 另存的 CSV 常见编码）。</summary>
    private static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding("GB18030").GetString(bytes);
        }
    }

    public static List<string[]> ParseCsv(string text)
    {
        var rows = new List<string[]>();
        if (string.IsNullOrWhiteSpace(text)) return rows;

        var firstLine = text.Split('\n', 2)[0];
        var delimiter = new[] { '\t', ';', ',' }.OrderByDescending(d => firstLine.Count(c => c == d)).First();

        var row = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else inQuotes = false;
                }
                else cell.Append(c);
                continue;
            }

            if (c == '"') inQuotes = true;
            else if (c == delimiter) { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r') { /* 忽略，由 \n 结束行 */ }
            else if (c == '\n')
            {
                row.Add(cell.ToString()); cell.Clear();
                rows.Add(row.ToArray()); row.Clear();
            }
            else cell.Append(c);
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row.ToArray());
        }
        return rows;
    }
}

#if CLOSEDXML
internal static class XlsxTableReader
{
    public static List<(string Name, List<string[]> Rows)> ReadAllSheets(string path)
    {
        var tables = new List<(string, List<string[]>)>();
        using var wb = new ClosedXML.Excel.XLWorkbook(path);

        foreach (var ws in wb.Worksheets)
        {
            var range = ws.RangeUsed();
            if (range == null) continue;

            int r1 = range.FirstRow().RowNumber(), r2 = range.LastRow().RowNumber();
            int c1 = range.FirstColumn().ColumnNumber(), c2 = range.LastColumn().ColumnNumber();

            var rows = new List<string[]>();
            for (int r = r1; r <= r2; r++)
            {
                var arr = new string[c2 - c1 + 1];
                for (int c = c1; c <= c2; c++) arr[c - c1] = ws.Cell(r, c).GetString().Trim();
                rows.Add(arr);
            }
            tables.Add((ws.Name, rows));
        }
        return tables;
    }
}
#endif
