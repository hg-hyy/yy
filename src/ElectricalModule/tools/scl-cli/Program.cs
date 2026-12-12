using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Models;
using ElectricalModule.Services;
using ElectricalModule.Services.Plc;

namespace ElectricalSclCli;

/// <summary>
/// TIA SCL 导出链路测试程序。两个子命令：
///   extract  ：nodes/edges/channels JSON → IO 清单草稿 + AI 提示词 + TIA 变量表 CSV
///   validate ：用生产级 SclStaticValidator 校验 .scl 与 IO 清单的一致性
/// 退出码：0 成功；2 用法/输入错误；3 提取不到任何 I/O；4 静态检查有错误；5 IO 清单自检有错误。
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions JsonOpt = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static async Task<int> Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;   // 中文日志在 bash/CI 里也要能读
            if (args.Length == 0) { Usage(); return 2; }
            return args[0].ToLowerInvariant() switch
            {
                "extract" => await ExtractAsync(args),
                "validate" => await ValidateAsync(args),
                _ => Usage(),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("scl-cli 异常: " + (ex?.StackTrace ?? ex?.ToString()));
            return 2;
        }
    }

    private static int Usage()
    {
        Console.WriteLine("""
            scl-cli extract --nodes <nodes.json> --edges <edges.json> [--channels <channels.json>]
                          --out <目录> [--project-name 名称] [--control 控制要求文本|@文件]
            scl-cli validate --scl <file.scl> --io <io-list.json> [--report <report.json>] [--known 符号,符号]
            """);
        return 2;
    }

    // ────────────────────────────── extract ──────────────────────────────

    private static async Task<int> ExtractAsync(string[] args)
    {
        var nodes = Arg(args, "--nodes") ?? throw new ArgumentException("缺少 --nodes");
        var edges = Arg(args, "--edges");
        var channels = Arg(args, "--channels");
        var outDir = Arg(args, "--out") ?? throw new ArgumentException("缺少 --out");
        var projectName = Arg(args, "--project-name") ?? "PLC 控制系统";

        Directory.CreateDirectory(outDir);

        var nodeList = JsonSerializer.Deserialize<List<SelectedComponentInfo>>(
            await File.ReadAllTextAsync(nodes), JsonOpt) ?? new();
        var edgeList = edges is null
            ? new List<WireListRow>()
            : JsonSerializer.Deserialize<List<WireListRow>>(await File.ReadAllTextAsync(edges), JsonOpt) ?? new();
        var channelList = channels is null
            ? new List<PlcChannelModel>()
            : JsonSerializer.Deserialize<List<PlcChannelModel>>(await File.ReadAllTextAsync(channels), JsonOpt) ?? new();

        Console.WriteLine($"── 输入：节点 {nodeList.Count}｜导线 {edgeList.Count}｜PLC 通道 {channelList.Count}");

        // 与 VM 一致：有通道扫描结果就走通道真源，否则回退导线拓扑
        var plc = channelList.Count > 0
            ? ElectricalService.ExtractPlcIoContextFromChannels(channelList, nodeList)
            : ElectricalService.ExtractPlcIoContext(nodeList, edgeList);

        foreach (var w in plc.Warnings) Console.WriteLine("   ⚠ " + w);

        if (plc.Inputs.Count == 0 && plc.Outputs.Count == 0)
        {
            Console.Error.WriteLine("✗ 未提取到任何 PLC I/O（图纸里没有接通现场设备的 PLC 通道）");
            return 3;
        }

        var io = IoListBuilder.FromContext(plc, projectName,
            channelList.Count > 0 ? "地址取自图纸通道标注（EPLAN 记法），导入 TIA 前需按硬件组态核对" : null);

        // 控制要求：应用里由工程师在 IO 清单对话框填写，这里用 --control 提供（@前缀=文件）
        var control = Arg(args, "--control");
        if (!string.IsNullOrEmpty(control))
        {
            io.ControlRequirements = control.StartsWith("@")
                ? await File.ReadAllTextAsync(control[1..])
                : control;
        }

        // 模拟工程师在对话框里逐条确认（地址仍建议对照硬件组态核对）
        foreach (var p in io.Points) p.Confirmed = true;

        // IO 清单自检：模拟量字通道的 ADDR_INVALID 是预期（EPLAN 记法，非 %IW 形式）
        var issues = IoListValidator.Validate(io);
        var expectedAnalog = issues
            .Where(i => i.Code == "ADDR_INVALID" && System.Text.RegularExpressions.Regex.IsMatch(i.Message ?? "", @"A[IQ]W?\d*"))
            .ToList();
        var unexpected = issues.Except(expectedAnalog).ToList();
        foreach (var i in unexpected.Where(i => i.Severity == IssueSeverity.Error))
            Console.WriteLine($"   ✗ [{i.Code}] {i.Message}");
        foreach (var i in unexpected.Where(i => i.Severity != IssueSeverity.Error))
            Console.WriteLine($"   · [{i.Code}] {i.Message}");
        if (expectedAnalog.Count > 0)
            Console.WriteLine($"   ℹ {expectedAnalog.Count} 个模拟量字通道地址（AIW/AQW 记法）按预期不在位地址校验范围，需人工核对");

        var ioTable = IoListExporter.ToPromptTable(io);
        var prompt = new StringBuilder()
            .AppendLine("# 系统提示词（Resources/Prompts/plc_tia_scl.md，生产代码原样读取）").AppendLine()
            .AppendLine(ElectricalService.ReadPlcTiaPrompt()).AppendLine()
            .AppendLine("# 用户提示词（SclPromptBuilder.BuildTiaUserPrompt 原样拼装）").AppendLine()
            .Append(SclPromptBuilder.BuildTiaUserPrompt(io, ioTable, plc))
            .ToString();

        await File.WriteAllTextAsync(Path.Combine(outDir, "plc-io.json"),
            JsonSerializer.Serialize(plc, JsonOpt));
        await File.WriteAllTextAsync(Path.Combine(outDir, "io-list.json"),
            JsonSerializer.Serialize(io, JsonOpt));
        await File.WriteAllTextAsync(Path.Combine(outDir, "tags.csv"),
            IoListExporter.ToTiaCsv(io), new UTF8Encoding(true));
        await File.WriteAllTextAsync(Path.Combine(outDir, "prompt.md"), prompt);
        await File.WriteAllTextAsync(Path.Combine(outDir, "io-issues.json"),
            JsonSerializer.Serialize(issues, JsonOpt));

        Console.WriteLine($"\n── IO 清单：输入 {plc.Inputs.Count}｜输出 {plc.Outputs.Count}");
        Console.WriteLine(ioTable);
        Console.WriteLine($"\n产物：{outDir}\\plc-io.json | io-list.json | tags.csv | prompt.md | io-issues.json");

        var hardErrors = unexpected.Count(i => i.Severity == IssueSeverity.Error);
        return hardErrors > 0 ? 5 : 0;
    }

    // ────────────────────────────── validate ──────────────────────────────

    private static async Task<int> ValidateAsync(string[] args)
    {
        var scl = Arg(args, "--scl") ?? throw new ArgumentException("缺少 --scl");
        var ioPath = Arg(args, "--io") ?? throw new ArgumentException("缺少 --io");
        var report = Arg(args, "--report");

        var io = JsonSerializer.Deserialize<IoList>(await File.ReadAllTextAsync(ioPath), JsonOpt)
                 ?? throw new InvalidDataException("io-list.json 解析失败");
        var code = await File.ReadAllTextAsync(scl);

        var options = new SclValidationOptions();
        var known = Arg(args, "--known");
        if (!string.IsNullOrEmpty(known))
            foreach (var k in known.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                options.ExtraKnownSymbols.Add(k);

        var result = SclStaticValidator.Validate(code, io, options);

        foreach (var f in result.Findings.Where(f => f.Severity == IssueSeverity.Error))
            Console.WriteLine($"   ✗ {(f.Line > 0 ? $"第 {f.Line} 行 " : "")}[{f.Code}] {f.Message}");
        foreach (var f in result.Findings.Where(f => f.Severity == IssueSeverity.Warning))
            Console.WriteLine($"   ⚠ {(f.Line > 0 ? $"第 {f.Line} 行 " : "")}[{f.Code}] {f.Message}");
        foreach (var f in result.Findings.Where(f => f.Severity == IssueSeverity.Info))
            Console.WriteLine($"   · {(f.Line > 0 ? $"第 {f.Line} 行 " : "")}[{f.Code}] {f.Message}");

        var warnCount = result.Findings.Count(f => f.Severity == IssueSeverity.Warning);
        var errCount = result.Findings.Count(f => f.Severity == IssueSeverity.Error);
        Console.WriteLine($"\n── 静态检查：错误 {errCount}｜警告 {warnCount}｜提示 {result.Findings.Count - errCount - warnCount}");

        if (report != null)
        {
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new
            {
                file = Path.GetFileName(scl),
                hasErrors = result.HasErrors,
                errors = errCount,
                warnings = warnCount,
                findings = result.Findings.Select(f => new { f.Severity, f.Code, f.Message, f.Line }),
            }, JsonOpt));
        }

        return result.HasErrors ? 4 : 0;
    }

    // ────────────────────────────── 工具 ──────────────────────────────

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
