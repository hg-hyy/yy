using System.Text;
using System.Text.RegularExpressions;
using Core.Models;

namespace ElectricalModule.Services.Plc;

public sealed record SclFinding(IssueSeverity Severity, string Code, string Message, int Line = 0);

public sealed class SclValidationResult
{
    public List<SclFinding> Findings { get; } = new();
    public bool HasErrors => Findings.Any(f => f.Severity == IssueSeverity.Error);

    public string ToFeedback(int maxItems = 25)
    {
        var lines = Findings
            .Where(f => f.Severity != IssueSeverity.Info)
            .OrderBy(f => f.Severity)
            .Select(f => $"- [{(f.Severity == IssueSeverity.Error ? "错误" : "警告")}]{(f.Line > 0 ? $" 第 {f.Line} 行：" : " ")}{f.Message}")
            .ToList();

        if (lines.Count > maxItems)
        {
            var extra = lines.Count - maxItems;
            lines = lines.Take(maxItems).ToList();
            lines.Add($"- …另有 {extra} 条未列出");
        }
        return string.Join("\n", lines);
    }
}

public sealed class SclValidationOptions
{
    /// <summary>工程里已存在、允许程序引用的块/背景数据块名称（如 "FB_Motor"、"Motor_DB"）。</summary>
    public HashSet<string> ExtraKnownSymbols { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 针对 TIA Portal（S7-1200/1500 SCL）的静态检查。只做“不用编译器也能确定的错误”：
/// 结构是否完整、是否混入 Codesys 写法、符号/地址是否都来自确认过的 IO 清单、安全相关信号是否被使用。
/// 它不能替代 TIA 里的编译，更不能替代仿真测试和人工审查。
/// </summary>
public static class SclStaticValidator
{
    private static readonly (string Pattern, string Code, string Message)[] DialectChecks =
    {
        (@"\bPROGRAM\b|\bEND_PROGRAM\b", "CODESYS_PROGRAM", "TIA 的 SCL 不支持 PROGRAM，应使用 ORGANIZATION_BLOCK（主程序）或 FUNCTION_BLOCK"),
        (@"\bVAR_GLOBAL\b", "CODESYS_GLOBAL", "TIA 的 SCL 源文件不能声明全局变量 VAR_GLOBAL：全局 IO 变量在 PLC 变量表中定义，程序里用 \"符号名\" 引用"),
        (@"\bAT\s+%", "CODESYS_AT", "TIA 不支持用 AT %I0.0 声明变量到绝对地址：请在 PLC 变量表中定义，程序里用 \"符号名\" 引用"),
        (@"\{\s*attribute\b", "CODESYS_ATTRIBUTE", "出现 Codesys 的 {attribute ...} 语法，TIA 不支持"),
        (@"\bADR\s*\(|\bTHIS\^|\bREFERENCE\s+TO\b", "CODESYS_POINTER", "出现 Codesys 的指针/引用写法（ADR、THIS^、REFERENCE TO），TIA 不支持"),
    };

    // 定时器、计数器、边沿检测必须通过实例调用；直接 TON(...) 在 TIA 里会报错
    private static readonly Regex BareFbCall =
        new(@"(?<![\w#.""])\b(TON|TOF|TP|CTU|CTD|CTUD|R_TRIG|F_TRIG)\s*\(", RegexOptions.Compiled);

    public static SclValidationResult Validate(string code, IoList io, SclValidationOptions? options = null)
    {
        options ??= new SclValidationOptions();
        var result = new SclValidationResult();
        var raw = code ?? "";
        var clean = Strip(raw);                                   // 去掉注释和单引号字符串，长度与行号不变

        void Add(IssueSeverity sev, string c, string msg, int index = -1)
            => result.Findings.Add(new SclFinding(sev, c, msg, index >= 0 ? LineOf(raw, index) : 0));

        // ───── 1. 结构完整性 ─────
        var openComments = Regex.Matches(raw, @"\(\*").Count;
        var closeComments = Regex.Matches(raw, @"\*\)").Count;
        if (openComments != closeComments)
            Add(IssueSeverity.Error, "COMMENT_UNBALANCED", $"块注释 (* 与 *) 数量不一致（{openComments} 个 vs {closeComments} 个），输出可能被截断");

        var declared = new HashSet<string>(options.ExtraKnownSymbols, StringComparer.OrdinalIgnoreCase);
        var headers = Regex.Matches(clean, @"\b(ORGANIZATION_BLOCK|FUNCTION_BLOCK|FUNCTION|DATA_BLOCK)\b\s+(?:""([^""\r\n]+)""|([A-Za-z_]\w*))");
        foreach (Match h in headers)
            declared.Add(h.Groups[2].Success ? h.Groups[2].Value : h.Groups[3].Value);

        if (headers.Count == 0)
            Add(IssueSeverity.Error, "NO_BLOCK", "没有找到 ORGANIZATION_BLOCK / FUNCTION_BLOCK / FUNCTION 定义，不是 TIA 可导入的 SCL 源文件");
        else if (headers.Cast<Match>().Any(h => h.Groups[1].Value != "DATA_BLOCK") && !Regex.IsMatch(clean, @"\bBEGIN\b"))
            Add(IssueSeverity.Error, "NO_BEGIN", "块定义缺少 BEGIN，程序主体不完整");

        void Pair(string open, string close)
        {
            var o = Regex.Matches(clean, $@"\b{open}\b").Count;
            var c = Regex.Matches(clean, $@"\b{close}\b").Count;
            if (o != c)
                Add(IssueSeverity.Error, "UNBALANCED", $"{open} 与 {close} 数量不一致（{o} 个 vs {c} 个）：输出可能被截断或写错");
        }

        foreach (var (open, close) in new[]
                 {
                     ("ORGANIZATION_BLOCK", "END_ORGANIZATION_BLOCK"), ("FUNCTION_BLOCK", "END_FUNCTION_BLOCK"),
                     ("FUNCTION", "END_FUNCTION"), ("DATA_BLOCK", "END_DATA_BLOCK"),
                     ("IF", "END_IF"), ("CASE", "END_CASE"), ("FOR", "END_FOR"),
                     ("WHILE", "END_WHILE"), ("REPEAT", "END_REPEAT"), ("REGION", "END_REGION")
                 })
            Pair(open, close);

        var varOpen = Regex.Matches(clean, @"\bVAR(?:_INPUT|_OUTPUT|_IN_OUT|_TEMP|_GLOBAL|_STAT)?\b").Count;
        var varClose = Regex.Matches(clean, @"\bEND_VAR\b").Count;
        if (varOpen != varClose)
            Add(IssueSeverity.Error, "UNBALANCED", $"VAR 段与 END_VAR 数量不一致（{varOpen} 个 vs {varClose} 个）");

        // ───── 2. 方言：混入 Codesys 写法 ─────
        foreach (var (pattern, c, message) in DialectChecks)
        {
            var m = Regex.Match(clean, pattern);
            if (m.Success) Add(IssueSeverity.Error, c, message, m.Index);
        }

        foreach (Match m in BareFbCall.Matches(clean))
            Add(IssueSeverity.Error, "FB_NO_INSTANCE",
                $"{m.Groups[1].Value}(...) 没有实例：定时器、计数器、边沿检测必须声明实例（如 timer : TON_TIME;）后用 #timer(...) 调用", m.Index);

        // ───── 3. 局部变量 ─────
        var locals = ParseLocals(clean);
        var reportedLocals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(clean, @"(?<!\w)#([A-Za-z_]\w*)"))
        {
            var name = m.Groups[1].Value;
            if (!locals.Contains(name) && reportedLocals.Add(name))
                Add(IssueSeverity.Error, "LOCAL_UNDECLARED", $"局部变量 #{name} 没有在 VAR 段中声明", m.Index);
        }

        // ───── 4. 对 IO 清单的引用 ─────
        var ioBySymbol = io.Active
            .Where(p => p.Symbol.Length > 0)
            .GroupBy(p => p.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var usage = ioBySymbol.Values.ToDictionary(p => p, _ => new Usage());
        var unknown = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in Regex.Matches(clean, @"""([^""\r\n]+)"""))
        {
            var name = m.Groups[1].Value;
            if (declared.Contains(name)) continue;

            if (!ioBySymbol.TryGetValue(name, out var point))
            {
                if (!unknown.ContainsKey(name)) unknown[name] = m.Index;
                continue;
            }

            if (!string.Equals(name, point.Symbol, StringComparison.Ordinal))
                Add(IssueSeverity.Warning, "NAME_CASE", $"\"{name}\" 与 IO 清单中的「{point.Symbol}」大小写不同，请保持一致", m.Index);

            var after = clean[(m.Index + m.Length)..Math.Min(clean.Length, m.Index + m.Length + 8)];
            var before = clean[Math.Max(0, m.Index - 12)..m.Index];
            var u = usage[point];
            if (Regex.IsMatch(after, @"^\s*:=")) u.Writes++;
            else
            {
                u.Reads++;
                if (Regex.IsMatch(before, @"\bNOT\s+$")) u.NotReads++;
            }
        }

        var ioNames = ioBySymbol.Keys.ToList();
        foreach (var (name, index) in unknown)
        {
            var near = ioNames.Where(n => name.Length >= 4 && Distance(name.ToLowerInvariant(), n.ToLowerInvariant()) <= 2)
                              .OrderBy(n => Distance(name.ToLowerInvariant(), n.ToLowerInvariant())).FirstOrDefault();
            if (near != null)
                Add(IssueSeverity.Error, "SYMBOL_TYPO", $"\"{name}\" 不在 IO 清单中，疑似拼错，是否应为 \"{near}\"？", index);
            else
                Add(IssueSeverity.Warning, "SYMBOL_UNKNOWN",
                    $"\"{name}\" 不在 IO 清单中，也不是本次生成的块；如果它是工程里已有的块/DB，请加入已知符号，否则 TIA 编译会失败", index);
        }

        // PLC 变量必须带双引号，否则 TIA 会把它当成未声明的局部变量
        var noQuotes = Regex.Replace(clean, @"""[^""\r\n]*""", m => Blank(m.Value));
        foreach (var p in ioBySymbol.Values.Where(p => !locals.Contains(p.Symbol)))
        {
            var m = Regex.Match(noQuotes, $@"(?<![\w#.]){Regex.Escape(p.Symbol)}(?!\w)", RegexOptions.IgnoreCase);
            if (m.Success)
                Add(IssueSeverity.Error, "TAG_UNQUOTED", $"IO 符号 {p.Symbol} 没有加双引号：TIA 中引用 PLC 变量必须写成 \"{p.Symbol}\"", m.Index);
        }

        // ───── 5. 绝对地址 ─────
        var seenAddr = new HashSet<string>();
        foreach (Match m in Regex.Matches(clean, @"%[IQ]X?\d+\.[0-7]\b"))
        {
            if (!IoAddress.TryParseBit(m.Value, out var a) || !seenAddr.Add(a.Text)) continue;

            var point = io.Active.FirstOrDefault(p => p.Address == a.Text);
            if (point == null)
                Add(IssueSeverity.Error, "ADDR_UNKNOWN", $"程序使用了 IO 清单之外的地址 {a.Text}", m.Index);
            else
                Add(IssueSeverity.Warning, "ADDR_ABSOLUTE", $"直接使用了绝对地址 {a.Text}，清单中已有符号名「{point.Symbol}」，建议改用符号名", m.Index);
        }
        var wordAddr = Regex.Match(clean, @"%[IQ][BWD]\d+");
        if (wordAddr.Success)
            Add(IssueSeverity.Warning, "ADDR_WORD", $"程序使用了字/双字地址 {wordAddr.Value}，本次 IO 清单只包含位地址，请人工核对", wordAddr.Index);

        // ───── 6. 读写与安全信号 ─────
        if (usage.Values.All(u => u.Reads + u.Writes == 0))
            Add(IssueSeverity.Error, "NO_IO_USED", "程序没有引用 IO 清单中的任何符号");

        foreach (var (p, u) in usage)
        {
            if (p.Direction == IoDirection.Input && u.Writes > 0)
                Add(IssueSeverity.Error, "WRITE_INPUT", $"输入 \"{p.Symbol}\"（{p.Address}）被赋值：输入点不能在程序中写入");

            if (p.Direction == IoDirection.Output && u.Writes >= 3)
                Add(IssueSeverity.Warning, "MULTI_WRITE", $"输出 \"{p.Symbol}\" 在 {u.Writes} 处被赋值，请确认没有互相覆盖");

            if (p.Direction == IoDirection.Input && p.Role is "EStop" or "Overload" && u.Reads == 0)
                Add(IssueSeverity.Error, "SAFETY_UNUSED", $"安全相关输入 \"{p.Symbol}\"（{p.Role}）没有在程序中使用");
            else if (p.Direction == IoDirection.Input && p.Role is "Start" or "Stop" && u.Reads == 0)
                Add(IssueSeverity.Warning, "INPUT_UNUSED", $"输入 \"{p.Symbol}\"（{p.Role}）没有在程序中使用");

            if (p.Direction == IoDirection.Output && p.Role is "Coil" or "Indicator" or "Valve" or "Alarm" && u.Writes == 0)
                Add(IssueSeverity.Warning, "OUTPUT_UNUSED", $"输出 \"{p.Symbol}\"（{p.Role}）从未被赋值");

            // 极性不能靠语法判断，只列出来让人核对
            if (p.Direction == IoDirection.Input && p.Role is "EStop" or "Overload" or "Stop" && u.Reads > 0 && p.Contact.Length > 0)
            {
                var meaning = p.Contact == "NC" ? "TRUE=回路完好，FALSE=已动作" : "TRUE=已动作";
                Add(IssueSeverity.Info, "POLARITY",
                    $"{p.Symbol}（{p.Contact} 接入，{meaning}）被读取 {u.Reads} 次，其中 {u.NotReads} 次带 NOT——请核对每处的极性是否与接线一致");
            }
        }

        return result;
    }

    /// <summary>校验不通过时发给 AI 的修正消息。</summary>
    public static string BuildRetryMessage(string ioTable, string previousCode, SclValidationResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你上一次生成的 SCL 程序未通过静态检查，请逐条修正后重新输出完整的程序（仍然只输出一个 ```scl 代码块，不要解释）。");
        sb.AppendLine();
        sb.AppendLine("【IO 清单（只能使用这里的符号）】");
        sb.AppendLine(ioTable);
        sb.AppendLine();
        sb.AppendLine("【检查结果】");
        sb.AppendLine(result.ToFeedback());
        sb.AppendLine();
        sb.AppendLine("【上一次的程序】");
        sb.AppendLine(previousCode);
        return sb.ToString();
    }

    // ───── 内部工具 ─────

    private sealed class Usage
    {
        public int Reads;
        public int NotReads;
        public int Writes;
    }

    private static HashSet<string> ParseLocals(string clean)
    {
        var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match sec in Regex.Matches(clean, @"\bVAR(?:_[A-Z_]+)?\b(.*?)\bEND_VAR\b", RegexOptions.Singleline))
        {
            foreach (var stmt in sec.Groups[1].Value.Split(';'))
            {
                var idx = stmt.IndexOf(':');
                if (idx <= 0) continue;

                var left = Regex.Replace(stmt[..idx], @"\{[^}]*\}", " ");                       // 去掉 { S7_SetPoint := ... } 属性
                left = Regex.Replace(left, @"^\s*(CONSTANT|RETAIN|NON_RETAIN)\b", "");
                foreach (var part in left.Split(','))
                {
                    var n = part.Trim();
                    if (Regex.IsMatch(n, @"^[A-Za-z_]\w*$")) locals.Add(n);
                }
            }
        }
        return locals;
    }

    private static string Blank(string s) => Regex.Replace(s, @"[^\r\n]", " ");

    /// <summary>把注释和单引号字符串替换成等长空白：关键字统计不会被注释干扰，行号也不变。</summary>
    private static string Strip(string raw)
        => Regex.Replace(raw, @"\(\*.*?\*\)|//[^\r\n]*|'(?:[^'\r\n]|'')*'", m => Blank(m.Value), RegexOptions.Singleline);

    private static int LineOf(string text, int index)
    {
        var line = 1;
        for (int i = 0; i < index && i < text.Length; i++)
            if (text[i] == '\n') line++;
        return line;
    }

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}
