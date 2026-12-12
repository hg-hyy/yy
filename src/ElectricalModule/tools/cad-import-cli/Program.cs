using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ElectricalModule.Services;

namespace ElectricalCadImportCli;

/// <summary>
/// 「导入 CAD 图纸」离线测试：与 ElectricalDesignViewModel.ExecuteImportCadAsync
/// 的非 ODA 分支同路径 —— OpenCadStudioClient 启动/连接引擎 → GetAllEntities(full)
/// → CadComponentConverter.Convert → 元件模板。省掉 WPF 对话框与元件库落盘。
///
/// 用法:
///   cad-import-cli --exe <OpenCADStudio.exe> --file <xxx.dwg|xxx.dxf> --out <目录>
/// 退出码: 0 成功；2 用法/输入错误；3 图纸已打开但未提取到图元；4 引擎/API 错误。
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions JsonOpt = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static async Task<int> Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            var exe = Arg(args, "--exe");
            var file = Arg(args, "--file");
            var outDir = Arg(args, "--out") ?? ".";

            if (string.IsNullOrEmpty(exe) || string.IsNullOrEmpty(file))
            {
                Console.WriteLine("""
                    cad-import-cli --exe <OpenCADStudio.exe> --file <xxx.dwg|xxx.dxf> [--out 目录]
                    """);
                return 2;
            }
            if (!File.Exists(file)) { Console.Error.WriteLine($"✗ 图纸不存在: {file}"); return 2; }
            if (!File.Exists(exe)) { Console.Error.WriteLine($"✗ 引擎不存在: {exe}"); return 2; }

            Directory.CreateDirectory(outDir);
            var name = Path.GetFileNameWithoutExtension(file);
            var ext = Path.GetExtension(file).ToLowerInvariant();
            Console.WriteLine($"── 导入测试：{Path.GetFileName(file)}（{(ext == ".dwg" ? "DWG 二进制" : "DXF 文本")}，{new FileInfo(file).Length / 1024.0:F0} KB）");

            // await using：与 WPF 侧保持一致（同步 Dispose 内部等待 HTTP，
            // 有 SynchronizationContext 的宿主上会死锁）
            await using var client = new OpenCadStudioClient(port: 8090);

            // 1. 启动或连接引擎。
            //    必须无头启动（不传文件）：带文件启动是 GUI 模式，文档注册有延迟，
            //    且随后 POST /documents 再开同一文件会触发引擎文件锁冲突（os error 33），
            //    引擎写 recovery_logs 进 Recovery 模态，/query 只返回降级数据。
            Console.WriteLine("  启动/连接 OpenCADStudio ...");
            await client.StartAsync(exe);
            Console.WriteLine($"  引擎就绪，活动文档 ID: {client.ActiveDocumentId?.ToString() ?? "(null)"}");

            // 2. 单次打开目标图纸：连接的是已运行服务时先按 path 校验（避免重复打开自锁），
            //    缺失才 POST /documents；无头模式下该打开是同步的，打开后自动等待几何就绪。
            //    保证导入的就是用户选的文件（与 VM 共用同一客户端方法）。
            await client.EnsureDocumentOpenAsync(file);
            var docsRaw = await client.GetDocumentsAsync();

            // 3. 提取全部图元（full：完整坐标/几何/属性）
            var root = await client.GetAllEntitiesAsync(detail: "full");

            // 调试：CAD_IMPORT_CLI_DEBUG=1 时转储合并后的图元 JSON，用于核对引擎返回形态
            if (Environment.GetEnvironmentVariable("CAD_IMPORT_CLI_DEBUG") == "1")
            {
                var dumpPath = Path.Combine(outDir, name + ".raw-entities.json");
                await File.WriteAllTextAsync(dumpPath, root.ToString());
                Console.WriteLine($"  [debug] 已转储 {dumpPath}（count={root.GetProperty("count")}, returned={root.GetProperty("returned")}）");
            }

            if (!root.TryGetProperty("entities", out var entities) || entities.GetArrayLength() == 0)
            {
                // 与 VM 相同的安全诊断
                Console.WriteLine("  ⚠ 未提取到顶层图元。文档清单: " + docsRaw.ToString());
                var manifest = await client.GetRecordsAsync(null);
                Console.WriteLine("  ⚠ 记录集合清单: " + manifest.ToString());
                return 3;
            }

            // 4. 生产转换器 → 元件模板
            var template = CadComponentConverter.Convert(entities, name);

            // 5. 统计与落盘
            var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var layers = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var e in entities.EnumerateArray())
            {
                var t = e.TryGetProperty("type", out var tp) ? tp.GetString() ?? "?" : "?";
                byType[t] = byType.GetValueOrDefault(t) + 1;
                if (e.TryGetProperty("layer", out var lyr) && lyr.GetString() is { Length: > 0 } ln)
                    layers.Add(ln);
                if (e.TryGetProperty("bounds", out var b) && b.ValueKind == JsonValueKind.Object)
                {
                    var bmin = b.GetProperty("min");
                    var bmax = b.GetProperty("max");
                    minX = Math.Min(minX, bmin[0].GetDouble());
                    minY = Math.Min(minY, bmin[1].GetDouble());
                    maxX = Math.Max(maxX, bmax[0].GetDouble());
                    maxY = Math.Max(maxY, bmax[1].GetDouble());
                }
            }

            var svgPath = Path.Combine(outDir, name + ".svg");
            await File.WriteAllTextAsync(svgPath, template.SvgMarkup, Encoding.UTF8);
            var templatePath = Path.Combine(outDir, name + ".template.json");
            await File.WriteAllTextAsync(templatePath, JsonSerializer.Serialize(template, JsonOpt), Encoding.UTF8);
            var reportPath = Path.Combine(outDir, name + ".import-report.json");
            await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
            {
                file = Path.GetFileName(file),
                fileSizeBytes = new FileInfo(file).Length,
                activeDocumentId = client.ActiveDocumentId,
                entityCount = entities.GetArrayLength(),
                byType,
                layers,
                bounds = new { min = new[] { minX, minY }, max = new[] { maxX, maxY } },
                template = new
                {
                    template.Name, template.Category, template.Width, template.Height,
                    template.IsBuiltIn,
                    portCount = template.Ports.Count,
                    ports = template.Ports,
                    attributes = template.Attributes,
                    svgShapeCount = CountSvgShapes(template.SvgMarkup),
                },
            }, JsonOpt), Encoding.UTF8);

            Console.WriteLine($"\n── 图元 {entities.GetArrayLength()} 个｜图层 {layers.Count} 个｜包围盒 X {minX:F1}..{maxX:F1} Y {minY:F1}..{maxY:F1}");
            Console.Write("  类型分布: " + string.Join("  ", byType.Select(kv => $"{kv.Key}×{kv.Value}")));
            if (layers.Count > 0)
                Console.Write("\n  图层: " + string.Join(" / ", layers.Take(12)) + (layers.Count > 12 ? " …" : ""));
            Console.WriteLine($"\n── 元件模板：{template.Width} × {template.Height}，端子 {template.Ports.Count} 个，属性 {template.Attributes.Count} 条");
            foreach (var p in template.Ports.Take(8))
                Console.WriteLine($"     {p.Id} ({p.X}, {p.Y}) group={p.Group}");
            if (template.Ports.Count > 8) Console.WriteLine($"     …另 {template.Ports.Count - 8} 个");
            foreach (var kv in template.Attributes.Take(8))
                Console.WriteLine($"     {kv.Key} = {kv.Value}");
            if (template.Attributes.Count > 8) Console.WriteLine($"     …另 {template.Attributes.Count - 8} 条");

            Console.WriteLine($"\n产物：{svgPath} | {templatePath} | {reportPath}");
            Console.WriteLine("✔ 导入链路通过（引擎解析 → 图元提取 → 元件模板转换）。模板即将由应用的 AddCustomComponentAsync 写入元件库。");
            return 0;
        }
        catch (OpenCadStudioException ex)
        {
            Console.Error.WriteLine($"✗ CAD 引擎错误 [{ex.ErrorCode}]: {ex.Message}");
            return 4;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"✗ 导入测试异常: {ex}");
            return 2;
        }
    }

    private static int CountSvgShapes(string svg)
    {
        int n = 0, i = 0;
        while ((i = svg.IndexOf("<line", i, StringComparison.Ordinal)) >= 0) { n++; i += 5; }
        i = 0;
        while ((i = svg.IndexOf("<circle", i, StringComparison.Ordinal)) >= 0) { n++; i += 7; }
        i = 0;
        while ((i = svg.IndexOf("<poly", i, StringComparison.Ordinal)) >= 0) { n++; i += 5; }
        return n;
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
