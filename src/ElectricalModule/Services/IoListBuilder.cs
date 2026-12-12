using System.Text;
using System.Text.RegularExpressions;
using Core.Models;

namespace ElectricalModule.Services.Plc;

/// <summary>从图纸提取的 PlcIoContext 生成 IO 清单草稿。草稿一律未确认，地址是推算值。</summary>
public static class IoListBuilder
{
    public static IoList FromContext(PlcIoContext ctx, string projectName, string? addressNote = null)
    {
        var list = new IoList { ProjectName = projectName, ControllerType = ctx.ControllerType };
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(PlcIoPinMapping m, IoDirection dir)
        {
            var point = new IoPoint
            {
                Direction = dir,
                Address = m.Address,
                Module = m.Module,
                Channel = m.Pin,
                Device = m.ConnectedDevice,
                DeviceType = m.DeviceType,
                Role = m.Role,
                Contact = m.Contact,
                Comment = $"{m.ConnectedDevice} {m.FunctionDescription}".Trim(),
                DataType = string.IsNullOrEmpty(m.DataType) ? "Bool" : m.DataType,
                Note = addressNote ?? "地址按通道号推算，请对照硬件组态确认（扩展模块尤其要核对）"
            };
            point.Assign(MakeSymbol(m, dir, used), IoNameSource.Auto);
            list.Points.Add(point);
        }

        foreach (var i in ctx.Inputs) Add(i, IoDirection.Input);
        foreach (var o in ctx.Outputs) Add(o, IoDirection.Output);
        return list;
    }

    private static string MakeSymbol(PlcIoPinMapping m, IoDirection dir, HashSet<string> used)
    {
        var prefix = dir == IoDirection.Input ? "I" : "Q";
        var device = Regex.Match(m.ConnectedDevice ?? "", @"[A-Za-z][A-Za-z0-9]*").Value;

        var parts = new List<string> { prefix };
        var token = RoleToken(m.Role);
        if (token.Length > 0) parts.Add(token);
        if (device.Length > 0) parts.Add(device);
        if (parts.Count == 1) parts.Add(m.Pin);                       // 没有任何可用信息：I_DI0

        var baseName = string.Join("_", parts);
        var name = baseName;
        for (int n = 2; !used.Add(name); n++) name = $"{baseName}_{n}";
        return name;
    }

    private static string RoleToken(string role) => role switch
    {
        "EStop" => "EStop",
        "Stop" => "Stop",
        "Start" => "Start",
        "Overload" => "Overload",
        "Feedback" => "Fb",
        "Selector" => "Sel",
        "Coil" => "Coil",
        "Indicator" => "Lamp",
        "Alarm" => "Horn",
        "Valve" => "Valve",
        _ => ""
    };
}

/// <summary>确认 IO 清单之前的自检：这些问题不解决，生成的程序就不可靠。</summary>
public static class IoListValidator
{
    private static readonly Regex SymbolPattern = new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.Compiled);

    // SCL 关键字与常用类型名：不能用作符号名
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND","OR","XOR","NOT","MOD","IF","THEN","ELSIF","ELSE","END_IF","CASE","OF","END_CASE","FOR","TO","BY","DO",
        "END_FOR","WHILE","END_WHILE","REPEAT","UNTIL","END_REPEAT","EXIT","CONTINUE","RETURN","GOTO","VAR","END_VAR",
        "BEGIN","TRUE","FALSE","BOOL","BYTE","WORD","DWORD","INT","DINT","REAL","TIME","STRING","ARRAY","STRUCT",
        "FUNCTION","FUNCTION_BLOCK","ORGANIZATION_BLOCK","DATA_BLOCK","TON","TOF","TP","CTU","CTD","R_TRIG","F_TRIG"
    };

    public static List<IoIssue> Validate(IoList list)
    {
        var issues = new List<IoIssue>();
        var pts = list.Active.ToList();

        if (pts.Count == 0)
        {
            issues.Add(new IoIssue(IssueSeverity.Error, "EMPTY", "没有启用的点位"));
            return issues;
        }

        // 符号名
        foreach (var p in pts)
        {
            if (p.Symbol.Length == 0)
                issues.Add(new IoIssue(IssueSeverity.Error, "SYMBOL_EMPTY", $"{p.Address} 没有符号名", p.Address));
            else if (Reserved.Contains(p.Symbol))
                issues.Add(new IoIssue(IssueSeverity.Error, "SYMBOL_RESERVED", $"符号名「{p.Symbol}」是 SCL 关键字或常用类型名", p.Address, p.Symbol));
            else if (!SymbolPattern.IsMatch(p.Symbol))
                issues.Add(new IoIssue(
                    p.Symbol.All(c => char.IsLetterOrDigit(c) || c == '_') ? IssueSeverity.Warning : IssueSeverity.Error,
                    "SYMBOL_CHARS",
                    $"符号名「{p.Symbol}」含非 ASCII 字符或非法字符：TIA 允许中文名，但建议用英文字母/数字/下划线，便于程序引用",
                    p.Address, p.Symbol));
        }

        foreach (var g in pts.Where(p => p.Symbol.Length > 0).GroupBy(p => p.Symbol, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            issues.Add(new IoIssue(IssueSeverity.Error, "SYMBOL_DUP", $"符号名「{g.Key}」重复：{string.Join("、", g.Select(p => p.Address))}", null, g.Key));

        // 地址
        foreach (var p in pts)
        {
            if (!IoAddress.TryParseBit(p.Address, out var addr))
            {
                issues.Add(new IoIssue(IssueSeverity.Error, "ADDR_INVALID", $"「{p.Symbol}」的地址「{p.Address}」不是合法的位地址（如 %I0.0）", p.Address, p.Symbol));
                continue;
            }

            if (p.Direction == IoDirection.Input && addr.Area != 'I')
                issues.Add(new IoIssue(IssueSeverity.Error, "DIR_MISMATCH", $"「{p.Symbol}」是输入点，但地址 {addr.Text} 是输出区", p.Address, p.Symbol));
            if (p.Direction == IoDirection.Output && addr.Area != 'Q')
                issues.Add(new IoIssue(IssueSeverity.Error, "DIR_MISMATCH", $"「{p.Symbol}」是输出点，但地址 {addr.Text} 是输入区", p.Address, p.Symbol));
        }

        foreach (var g in pts.Where(p => IoAddress.TryParseBit(p.Address, out _)).GroupBy(p => p.Address).Where(g => g.Count() > 1))
            issues.Add(new IoIssue(IssueSeverity.Error, "ADDR_DUP", $"地址 {g.Key} 被多个点位使用：{string.Join("、", g.Select(p => p.Symbol))}", g.Key));

        // 触点性质：直接决定程序里信号电平的含义
        foreach (var p in pts.Where(p => p.Direction == IoDirection.Input))
        {
            if (p.Role is "EStop" or "Stop" or "Start" or "Overload" && p.Contact.Length == 0)
                issues.Add(new IoIssue(IssueSeverity.Warning, "CONTACT_UNKNOWN", $"「{p.Symbol}」触点性质（NC/NO）未知，程序无法确定信号电平含义", p.Address, p.Symbol));
            if (p.Role == "EStop" && p.Contact == "NO")
                issues.Add(new IoIssue(IssueSeverity.Warning, "ESTOP_NO", $"急停「{p.Symbol}」以常开触点接入：断线时无法被发现，急停通常应使用常闭触点", p.Address, p.Symbol));
            if (p.Role == "Overload" && p.Contact == "NO")
                issues.Add(new IoIssue(IssueSeverity.Warning, "OVERLOAD_NO", $"过载信号「{p.Symbol}」以常开触点接入，请确认设计意图", p.Address, p.Symbol));
        }

        // 确认状态
        var unconfirmed = pts.Count(p => !p.Confirmed);
        if (unconfirmed > 0)
            issues.Add(new IoIssue(IssueSeverity.Error, "UNCONFIRMED", $"还有 {unconfirmed} 个点位未确认（草稿地址是按通道号推算的，必须对照硬件组态核对）"));

        return issues;
    }
}

public static class IoListExporter
{
    /// <summary>
    /// 导出成接近 TIA Portal 变量表导出格式的 CSV。列名以你的 TIA 版本为准：
    /// 请先在 TIA 里导出一份现有变量表，核对列名后再导入；tagTableName 同理。
    /// </summary>
    public static string ToTiaCsv(IoList list, string tagTableName = "Default tag table")
    {
        var sb = new StringBuilder();
        sb.AppendLine("Name,Path,Data Type,Logical Address,Comment,Hmi Visible,Hmi Accessible,Hmi Writeable");
        foreach (var p in list.Active)
        {
            sb.AppendLine(string.Join(",",
                Csv(p.Symbol), Csv(tagTableName), Csv(p.DataType), Csv(p.Address), Csv(p.Comment), "True", "True", "True"));
        }
        return sb.ToString();
    }

    /// <summary>给 AI 的 IO 表：只含确认过的信息，程序只能使用这里的符号。</summary>
    public static string ToPromptTable(IoList list)
    {
        var sb = new StringBuilder();
        sb.AppendLine("| 符号名 | 地址 | 方向 | 触点 | 角色 | 说明 |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");
        foreach (var p in list.Active.OrderBy(p => p.Direction).ThenBy(p => p.Address, StringComparer.Ordinal))
        {
            sb.AppendLine($"| {p.Symbol} | {p.Address} | {(p.Direction == IoDirection.Input ? "输入" : "输出")} | " +
                          $"{(p.Contact.Length == 0 ? "-" : p.Contact)} | {(p.Role.Length == 0 ? "-" : p.Role)} | {Esc(p.Comment)} |");
        }
        return sb.ToString().TrimEnd();
    }

    private static string Csv(string s)
        => s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static string Esc(string s)
        => string.IsNullOrWhiteSpace(s) ? "-" : s.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ").Trim();
}
