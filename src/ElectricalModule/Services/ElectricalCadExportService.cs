using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ElectricalModule.Services;

/// <summary>
/// 打通「电气原理图 → 真正的 CAD DWG」的导出服务。
///
/// 主路径（DXF → DWG，已实测可用）：
///   1. 前端 X6 画布通过 <c>window.exportCadEntities()</c> 把矢量几何导成 JSON
///   2. 本服务把它写成标准 DXF（保留图层 / 颜色 / 中文文字 / 旋转角）
///   3. 调 <c>OpenCADStudio.exe --export in.dxf out.dwg</c>，
///      由 CAD 内核自己的 DWG 写入器产出合法 DWG
///
/// 为什么主路径选 DXF 而不是直接调 REST 图元接口：
///   · <c>--export</c> 在所有版本上都有（包括还没有 <c>--http</c> 的早期可执行文件），
///     不需要端口分配、服务进程管理与就绪轮询，也几乎没有端口冲突风险；
///   · 产物由 CAD 内核写盘，一定是真 DWG；
///   · 顺带得到 DXF，方便对接 ZWCAD / CAXA / AutoCAD。
///
/// 回退路径：若该可执行文件支持 <c>--http</c>（新版本）但不支持 <c>--export</c>，
/// 则改走 REST 图元接口。
/// </summary>
public class ElectricalCadExportService
{
    /// <summary>与项目中既有 OpenCadStudioClient 用法保持一致的默认端口</summary>
    public const int DefaultPort = 8090;

    /// <summary>REST 回退路径的单批图元数量</summary>
    private const int BatchSize = 400;

    public sealed record ExportResult(
        int EntityCount,
        int TextCount,
        int LayerCount,
        IReadOnlyList<string> Layers,
        string OutputPath,
        string CadVersion,
        string Mode);

    // =====================================================================
    // 可执行文件定位与能力探测
    // =====================================================================

    /// <summary>
    /// 在所有已知位置中定位 OpenCADStudio.exe。
    /// 环境变量 OPENCADSTUDIO_EXE 优先级最高（便于部署时指向自定义路径）。
    ///
    /// 为什么不能只找 BaseDirectory\Tools：
    ///   调试启动的程序目录是
    ///   bin\Debug\net10.0-windows10.0.19041.0\TestStudio\，
    ///   而 CAD 引擎在源码树 src\TestStudio\tools\ 下，与运行目录既非父子也非同级，
    ///   只有「沿祖先目录逐级上探」才能同时覆盖两种布局。
    /// </summary>
    public static string? ResolveCadExePath()
    {
        var candidates = new List<string>();

        void Add(string p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            if (candidates.Contains(p, StringComparer.OrdinalIgnoreCase)) return;
            candidates.Add(p);
        }

        var env = Environment.GetEnvironmentVariable("OPENCADSTUDIO_EXE");
        if (!string.IsNullOrWhiteSpace(env)) Add(env);

        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        // ★ 2026-10-28 路径铁律：CAD 引擎唯一真源 = {BaseDirectory}/TestStudio/Tools/OpenCADStudio.exe
        //   （用户数据/工具统一放 TestStudio/ 下）。旧路径 baseDir/Tools 已废弃，保留作兜底。
        Add(Path.Combine(baseDir, "TestStudio", "Tools", "OpenCADStudio.exe"));
        Add(Path.Combine(baseDir, "Tools", "OpenCADStudio.exe"));
        Add(Path.Combine(baseDir, "Tools", "OpenCADStudio", "OpenCADStudio.exe"));
        Add(Path.Combine(baseDir, "OpenCADStudio.exe"));
        // ★ 2026-12-02：数据根（默认 %USERPROFILE%\TestStudio）下的 Tools ——
        //   数据根 2026-11-30 从 <程序目录>\TestStudio 迁到用户目录后，"TestStudio/Tools"
        //   变成了两个不同的位置；用户把工具放在数据根时也要认（与 moli 的候选保持同源）。
        try
        {
            Add(Path.Combine(Core.Services.DataRoot.Resolve(), "Tools", "OpenCADStudio.exe"));
        }
        catch { /* 数据根不可用：跳过这一项，不影响其它候选 */ }
        // 调试运行目录兼容：<cfg>\TestStudio\tools\OpenCADStudio.exe（小写，Windows 不敏感）
        Add(Path.Combine(baseDir, "TestStudio", "tools", "OpenCADStudio.exe"));

        // 沿 BaseDirectory 逐级向上找（覆盖 bin\Debug\<tfm>\TestStudio\tools\ 这类嵌套布局）
        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            Add(Path.Combine(dir.FullName, "TestStudio", "Tools", "OpenCADStudio.exe"));
            Add(Path.Combine(dir.FullName, "tools", "OpenCADStudio.exe"));
            Add(Path.Combine(dir.FullName, "TestStudio", "tools", "OpenCADStudio.exe"));
            Add(Path.Combine(dir.FullName, "OpenCADStudio.exe"));
        }

        // 开发机：桌面源码工程的 cargo build 产物 / 用户下载的发行版
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new[]
        {
            Path.Combine(profile, "Desktop", "OpenCADStudio", "target"),
            Path.Combine(profile, "Downloads"),
            Path.Combine(profile, "Desktop"),
        };
        foreach (var root in roots)
        {
            candidates.Add(Path.Combine(root, "OpenCADStudio.exe"));
            foreach (var sub in new[] { "release", "debug" })
            {
                candidates.Add(Path.Combine(root, sub, "OpenCADStudio.exe"));
                candidates.Add(Path.Combine(root, sub, "ocs_launcher.exe"));
                candidates.Add(Path.Combine(root, sub, "open_cad_studio.exe"));
            }
        }

        return candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
    }

    private static readonly Dictionary<string, HashSet<string>> HelpFlagsCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 读取 <c>exe --help</c> 中出现过的长选项，用于判断支持 --export 还是 --http。
    /// 结果按可执行文件路径缓存（子进程启动很快，但仍不值得每次导出都跑一遍）。
    /// </summary>
    private static HashSet<string> GetSupportedFlags(string exe)
    {
        lock (HelpFlagsCache)
        {
            if (HelpFlagsCache.TryGetValue(exe, out var cached)) return cached;
        }

        var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--help");

            using var p = Process.Start(psi);
            if (p != null)
            {
                var text = p.StandardOutput.ReadToEnd() + "\n" + p.StandardError.ReadToEnd();
                p.WaitForExit(8000);
                foreach (Match m in Regex.Matches(text, @"--[a-z][a-z0-9-]*"))
                {
                    flags.Add(m.Value);
                }
            }
        }
        catch { /* 探测失败就当作都不支持，由调用方决定报错内容 */ }

        lock (HelpFlagsCache) { HelpFlagsCache[exe] = flags; }
        return flags;
    }

    // =====================================================================
    // 主入口
    // =====================================================================

    /// <summary>
    /// 把 <paramref name="geometryJson"/>（前端 exportCadEntities 的输出）导出为 DWG/DXF。
    /// </summary>
    /// <param name="geometryJson">形如 {"entities":[...],"bounds":{...}} 的 JSON 文本</param>
    /// <param name="targetPath">目标路径，扩展名决定产物格式（.dwg / .dxf）</param>
    /// <param name="cadVersion">DXF 的 $ACADVER；实测它会决定产出的 DWG 版本</param>
    /// <param name="log">可选日志回调</param>
    public async Task<ExportResult> ExportAsync(
        string geometryJson,
        string targetPath,
        string cadVersion = ElectricalDxfWriter.DefaultCadVersion,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(geometryJson))
            throw new InvalidOperationException("画布几何数据为空，无法导出图纸。");

        if (string.IsNullOrWhiteSpace(targetPath))
            throw new InvalidOperationException("未指定输出路径。");

        // ---- 1. 解析前端几何 ----
        var entities = ParseEntities(geometryJson);
        var blocks = ParseBlocks(geometryJson);
        if (entities.Count == 0 && blocks.Count == 0)
            throw new InvalidOperationException("画布上没有可导出的矢量图元（请先绘制元件与导线）。");

        // 文字统计要把**块内**的文字也算上：元件成块后，位号/规格字都在块定义里，
        // 只统计顶层 entities 会把 textCount 报成 0。
        var textCount = CountText(entities);
        foreach (var b in blocks)
        {
            if (b["entities"] is JsonArray inner)
                textCount += CountText(inner.Where(n => n is not null).Select(n => n!));
        }

        var fullPath = Path.GetFullPath(targetPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var isDxfTarget = string.Equals(Path.GetExtension(fullPath), ".dxf", StringComparison.OrdinalIgnoreCase);

        // ---- 2. 生成 DXF 文本 ----
        var dxfText = ElectricalDxfWriter.Build(entities, blocks, cadVersion, out var dxfStats);
        log?.Invoke($"几何已序列化：{dxfStats.Written} 个图元 / {dxfStats.Layers.Count} 个图层" +
                    (dxfStats.Blocks > 0 ? $" / {dxfStats.Blocks} 个元件块" : string.Empty) +
                    (dxfStats.Skipped > 0 ? $"（跳过 {dxfStats.Skipped} 个无效图元）" : string.Empty));

        // ---- 2a. 目标是 DXF：直接落盘，不需要 CAD 引擎 ----
        if (isDxfTarget)
        {
            await File.WriteAllTextAsync(fullPath, dxfText, new UTF8Encoding(false));
            log?.Invoke($"已直接写出 DXF：{fullPath}");
            return new ExportResult(entities.Count, textCount, dxfStats.Layers.Count,
                dxfStats.Layers, fullPath, cadVersion, "DXF 直写");
        }

        // ---- 3. 定位 CAD 引擎 ----
        var exe = ResolveCadExePath();
        if (string.IsNullOrEmpty(exe))
        {
            // 没有 CAD 引擎时，至少把 DXF 落盘，避免用户一无所获
            var rescueDxf = Path.ChangeExtension(fullPath, ".dxf");
            await File.WriteAllTextAsync(rescueDxf, dxfText, new UTF8Encoding(false));
            log?.Invoke($"未找到 CAD 引擎，已改存 DXF：{rescueDxf}");

            throw new FileNotFoundException(
                "未找到 OpenCADStudio.exe，因此无法生成 DWG（几何已另存为 DXF 备用）。请任选其一：\n" +
                $"  1) 把 OpenCADStudio.exe 放到程序目录 Tools\\OpenCADStudio.exe（本次已尝试的备用输出：{rescueDxf}）；\n" +
                "  2) 设置环境变量 OPENCADSTUDIO_EXE 指向可执行文件；\n" +
                "  3) 直接改用 DXF 输出（导出对话框里选 DXF 图纸，无需 CAD 引擎）。");
        }

        var flags = GetSupportedFlags(exe);

        // ---- 4. 主路径：--export 做 DXF → DWG ----
        if (flags.Count == 0 || flags.Contains("--export"))
        {
            var tmpDxf = Path.Combine(Path.GetTempPath(),
                $"elec_schematic_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.dxf");
            try
            {
                await File.WriteAllTextAsync(tmpDxf, dxfText, new UTF8Encoding(false));
                log?.Invoke($"正在调用 CAD 内核转换：{Path.GetFileName(exe)} --export → DWG（目标版本 {cadVersion}）");

                var (exitCode, output) = await RunExportAsync(exe, tmpDxf, fullPath);

                var verified = VerifyDwg(fullPath);
                if (verified is not null)
                {
                    log?.Invoke($"DWG 校验通过（{verified}）");
                    return new ExportResult(entities.Count, textCount, dxfStats.Layers.Count,
                        dxfStats.Layers, fullPath, cadVersion, "DXF → DWG（CAD 内核）");
                }

                log?.Invoke($"CAD 引擎未产出有效 DWG（退出码 {exitCode}）：{Summarize(output)}");
            }
            catch (Exception ex) when (ex is not FileNotFoundException)
            {
                log?.Invoke($"DXF → DWG 转换失败：{ex.Message}");
            }
            finally
            {
                try { if (File.Exists(tmpDxf)) File.Delete(tmpDxf); } catch { /* 临时文件清理失败可忽略 */ }
            }
        }

        // ---- 5. 回退路径：REST 图元接口（需要 --http 支持）----
        if (flags.Contains("--http"))
        {
            // REST 图元接口没有"块"的概念，只能把块摊平回世界坐标 —— 降级但不丢图。
            var flat = FlattenBlocks(entities, blocks);
            if (blocks.Count > 0)
                log?.Invoke($"REST 模式不支持块引用，已将 {blocks.Count} 个元件展开为独立图元。");
            log?.Invoke("改用 REST 图元接口写入（--http 模式）…");
            return await ExportViaRestAsync(exe, flat, textCount, dxfStats, fullPath, cadVersion, log);
        }

        // ---- 6. 两条路都不通 ----
        var fallbackDxf = Path.ChangeExtension(fullPath, ".dxf");
        await File.WriteAllTextAsync(fallbackDxf, dxfText, new UTF8Encoding(false));
        throw new InvalidOperationException(
            $"该 OpenCADStudio 不支持 --export，也没有 --http，无法生成 DWG。\n" +
            $"几何已另存为 DXF：{fallbackDxf}\n" +
            $"可执行文件：{exe}");
    }

    /// <summary>
    /// 用 OpenCADStudio 图形界面打开刚生成的图纸。
    /// <c>OpenCADStudio.exe &lt;file.dwg&gt;</c> 会直接在 GUI 中载入该文件，
    /// 这是"原理图 → CAD"闭环里用户真正看得见的一步。
    /// </summary>
    public static bool TryLaunchWithFile(string dwgPath, out string message)
    {
        message = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(dwgPath) || !File.Exists(dwgPath))
            {
                message = "图纸文件不存在，无法在 CAD 中打开。";
                return false;
            }

            var exe = ResolveCadExePath();
            if (string.IsNullOrEmpty(exe))
            {
                message = "未找到 OpenCADStudio.exe，无法在 CAD 中打开。";
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(dwgPath) ?? AppDomain.CurrentDomain.BaseDirectory,
            };
            psi.ArgumentList.Add(dwgPath);
            Process.Start(psi);

            message = "已在 OpenCADStudio 中打开：" + Path.GetFileName(dwgPath);
            return true;
        }
        catch (Exception ex)
        {
            message = "调起 OpenCADStudio 失败：" + ex.Message;
            return false;
        }
    }

    // =====================================================================
    // 内部实现
    // =====================================================================

    private static List<JsonNode> ParseEntities(string geometryJson)
    {
        var entities = new List<JsonNode>();
        using var doc = JsonDocument.Parse(geometryJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty("entities", out var arr) || arr.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("画布几何数据缺少 entities 数组。");

        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var node = JsonNode.Parse(el.GetRawText());
            if (node != null) entities.Add(node);
        }
        return entities;
    }

    /// <summary>
    /// 解析前端 <c>blocks</c> 数组：每个元素是 <c>{ name, layer, base:[x,y], entities:[...] }</c>。
    /// 老版本前端没有这个字段 —— 那是"元件全是散图元"的旧行为，返回空列表即可，导出照常。
    /// </summary>
    private static List<JsonNode> ParseBlocks(string geometryJson)
    {
        var blocks = new List<JsonNode>();
        using var doc = JsonDocument.Parse(geometryJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty("blocks", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return blocks;

        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var node = JsonNode.Parse(el.GetRawText());
            if (node != null) blocks.Add(node);
        }
        return blocks;
    }

    private static int CountText(IEnumerable<JsonNode> entities) =>
        entities.Count(e => string.Equals(e?["type"]?.ToString(), "Text", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 把块引用展开成世界坐标下的独立图元（块内坐标 = 世界坐标 − 基点，所以还原就是加回基点）。
    /// 只在没有 <c>--export</c>、退到 REST 图元接口时使用。
    /// </summary>
    private static List<JsonNode> FlattenBlocks(
        IReadOnlyList<JsonNode> entities,
        IReadOnlyList<JsonNode> blocks)
    {
        if (blocks.Count == 0) return entities.ToList();

        var byName = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in blocks)
        {
            var name = b["name"]?.ToString();
            if (!string.IsNullOrWhiteSpace(name)) byName[name] = b;
        }

        var result = new List<JsonNode>(entities.Count);
        foreach (var e in entities)
        {
            var type = (e?["type"]?.ToString() ?? string.Empty).Trim();
            if (!string.Equals(type, "Insert", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(e!);
                continue;
            }

            var name = e!["name"]?.ToString() ?? string.Empty;
            if (!byName.TryGetValue(name, out var def)) continue;

            var pos = ToPointArray(e["position"]);
            var dx = pos is not null ? GetComponent(pos, 0) : 0;
            var dy = pos is not null ? GetComponent(pos, 1) : 0;

            if (def["entities"] is not JsonArray inner) continue;
            foreach (var child in inner)
            {
                if (child is not JsonObject src) continue;
                var copy = (JsonObject)src.DeepClone();
                TranslateInPlace(copy, dx, dy);
                result.Add(copy);
            }
        }
        return result;
    }

    private static double GetComponent(JsonArray arr, int index)
    {
        if (index >= arr.Count) return 0;
        try { return arr[index]?.GetValue<double>() ?? 0; } catch { return 0; }
    }

    /// <summary>把一条图元的几何按 (dx, dy) 平移（原地改 JsonObject）</summary>
    private static void TranslateInPlace(JsonObject e, double dx, double dy)
    {
        if (dx == 0 && dy == 0) return;

        static JsonArray? Shift(JsonArray? p, double dx, double dy)
        {
            if (p is null || p.Count < 2) return p;
            var x = p[0]?.GetValue<double>() ?? 0;
            var y = p[1]?.GetValue<double>() ?? 0;
            return new JsonArray(x + dx, y + dy);
        }

        if (e["center"] is JsonArray c) e["center"] = Shift(c, dx, dy);
        if (e["position"] is JsonArray p2) e["position"] = Shift(p2, dx, dy);
        if (e["start"] is JsonArray s) e["start"] = Shift(s, dx, dy);
        if (e["end"] is JsonArray en) e["end"] = Shift(en, dx, dy);
        if (e["vertices"] is JsonArray verts)
        {
            var next = new JsonArray();
            foreach (var v in verts)
            {
                if (v is not JsonArray pt || pt.Count < 2) continue;
                var x = pt[0]?.GetValue<double>() ?? 0;
                var y = pt[1]?.GetValue<double>() ?? 0;
                next.Add(new JsonArray(x + dx, y + dy));
            }
            e["vertices"] = next;
        }
    }

    private static async Task<(int ExitCode, string Output)> RunExportAsync(
        string exe, string inputPath, string outputPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--export");
        psi.ArgumentList.Add(inputPath);
        psi.ArgumentList.Add(outputPath);

        using var p = Process.Start(psi)
            ?? throw new InvalidOperationException("启动 OpenCADStudio 导出进程失败。");

        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException("CAD 引擎转换超时（3 分钟）。");
        }

        var output = (await stdoutTask) + "\n" + (await stderrTask);
        return (p.ExitCode, output);
    }

    /// <summary>
    /// 校验产物确实是 DWG：文件存在、非空、且以 AC10xx 魔术字节开头。
    /// 实测 OpenCADStudio 的 --export 在失败时也会返回退出码 0，
    /// 所以只能靠文件本身判断成败。
    /// </summary>
    private static string? VerifyDwg(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length < 128) return null;

            using var fs = File.OpenRead(path);
            var magic = new byte[6];
            var read = fs.Read(magic, 0, magic.Length);
            if (read < 6) return null;

            var text = Encoding.ASCII.GetString(magic);
            if (!text.StartsWith("AC10", StringComparison.Ordinal)) return null;

            return $"{text} / {info.Length / 1024.0:0.#} KB";
        }
        catch
        {
            return null;
        }
    }

    private static string Summarize(string text)
    {
        var lines = (text ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("[gpu]", StringComparison.OrdinalIgnoreCase))
            .Take(3)
            .ToArray();
        return lines.Length > 0 ? string.Join(" | ", lines) : "无输出";
    }

    // =====================================================================
    // 前端几何结构 → OpenCADStudio REST 图元结构的字段换算
    //
    // 实测差异（少一个转换就会整批 400 invalid_vertices）：
    //   前端 exportCadEntities():          CAD 引擎 rest 图元接口:
    //     { x, y } 对象顶点                  [x, y] 数值数组
    //     center / position: {x,y}           center / position: [x,y]
    //   CAD 引擎的校验是**整批原子**的：一条不合法整批回滚，
    //   所以这里必须逐字段严格转换，不能原样转发。
    // =====================================================================

    /// <summary>把 {x,y} / {x,y,z} 对象或 [x,y] 数组统一成 [x, y(, z)] 数值数组</summary>
    private static JsonArray? ToPointArray(JsonNode? node)
    {
        if (node is null) return null;

        if (node is JsonArray arr)
        {
            if (arr.Count < 2) return null;
            var outp = new JsonArray();
            foreach (var item in arr)
            {
                if (item is null) continue;
                var v = item.GetValue<double>();
                outp.Add(JsonValue.Create(v));
            }
            return outp.Count >= 2 ? outp : null;
        }

        if (node is JsonObject obj)
        {
            double Read(string key)
            {
                var v = obj[key];
                if (v is null) return 0;
                try { return v.GetValue<double>(); } catch { return 0; }
            }
            var x = Read("x");
            var y = Read("y");
            if (!double.IsFinite(x) || !double.IsFinite(y)) return null;
            var z = obj["z"];
            if (z is not null)
            {
                try { return new JsonArray(x, y, z.GetValue<double>()); } catch { /* 用二维 */ }
            }
            return new JsonArray(x, y);
        }

        return null;
    }

    /// <summary>把一条前端几何图元转换成 CAD 引擎能接受的 REST 图元</summary>
    private static JsonNode NormalizeForRest(JsonNode entity)
    {
        if (entity is not JsonObject src) return entity;

        var type = (src["type"]?.ToString() ?? string.Empty).Trim();
        var dst = new JsonObject();

        // 公共属性：图层 / 颜色索引（引擎按 ACI 索引着色，与前端 cadAciFromCss 一致）
        if (src["layer"] is JsonNode layer) dst["layer"] = layer.DeepClone();
        if (src["color"] is JsonNode color) dst["color"] = color.DeepClone();

        switch (type.ToLowerInvariant())
        {
            case "lwpolyline":
            case "polyline":
                {
                    dst["type"] = "LwPolyline";
                    var verts = new JsonArray();
                    if (src["vertices"] is JsonArray varr)
                    {
                        foreach (var v in varr)
                        {
                            var pt = ToPointArray(v);
                            if (pt is not null) verts.Add(pt);
                        }
                    }
                    // 引擎要求 vertices 至少 2 点，否则整批 400
                    if (verts.Count < 2) return new JsonObject { ["__skip"] = true };
                    dst["vertices"] = verts;
                    dst["closed"] = src["closed"]?.GetValue<bool>() ?? false;
                    if (src["constant_width"] is JsonNode cw) dst["constant_width"] = cw.DeepClone();
                    break;
                }

            case "circle":
                {
                    dst["type"] = "Circle";
                    var c = ToPointArray(src["center"]);
                    if (c is null) return new JsonObject { ["__skip"] = true };
                    var radius = src["radius"]?.GetValue<double>() ?? 0;
                    if (!double.IsFinite(radius) || radius < 0) return new JsonObject { ["__skip"] = true };
                    dst["center"] = c;
                    dst["radius"] = JsonValue.Create(radius);
                    break;
                }

            case "arc":
                {
                    dst["type"] = "Arc";
                    var c = ToPointArray(src["center"]);
                    var radius = src["radius"]?.GetValue<double>() ?? 0;
                    if (c is null || !double.IsFinite(radius) || radius <= 0) return new JsonObject { ["__skip"] = true };
                    dst["center"] = c;
                    dst["radius"] = JsonValue.Create(radius);
                    dst["start_angle_deg"] = JsonValue.Create(src["start_angle_deg"]?.GetValue<double>() ?? 0);
                    dst["end_angle_deg"] = JsonValue.Create(src["end_angle_deg"]?.GetValue<double>() ?? 0);
                    break;
                }

            case "line":
                {
                    dst["type"] = "Line";
                    var s = ToPointArray(src["start"]);
                    var e = ToPointArray(src["end"]);
                    if (s is null || e is null) return new JsonObject { ["__skip"] = true };
                    dst["start"] = s;
                    dst["end"] = e;
                    break;
                }

            case "text":
                {
                    var value = src["value"]?.ToString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(value)) return new JsonObject { ["__skip"] = true };
                    dst["type"] = "Text";
                    var p = ToPointArray(src["position"]);
                    if (p is null) return new JsonObject { ["__skip"] = true };
                    dst["value"] = JsonValue.Create(value);
                    dst["position"] = p;
                    // 引擎要求 height 有限；0/负值会被夹到 1e-6 → 看不见，这里兜底给 2.5
                    var height = src["height"]?.GetValue<double>() ?? 2.5;
                    if (!double.IsFinite(height) || Math.Abs(height) < 1e-6) height = 2.5;
                    dst["height"] = JsonValue.Create(Math.Abs(height));
                    dst["rotation_deg"] = JsonValue.Create(src["rotation_deg"]?.GetValue<double>() ?? 0);
                    if (src["style"] is JsonNode style) dst["style"] = style.DeepClone();
                    break;
                }

            case "point":
                {
                    dst["type"] = "Point";
                    var loc = ToPointArray(src["location"]);
                    if (loc is null) return new JsonObject { ["__skip"] = true };
                    dst["location"] = loc;
                    break;
                }

            default:
                // 已经是引擎原生结构（或未知类型）：原样转发，让引擎自己判定
                return src.DeepClone();
        }

        return dst;
    }

    /// <summary>回退路径：通过 REST 图元接口逐批写入再保存（需要 --http 支持）</summary>
    private async Task<ExportResult> ExportViaRestAsync(
        string exe,
        List<JsonNode> entities,
        int textCount,
        ElectricalDxfWriter.DxfStats dxfStats,
        string fullPath,
        string cadVersion,
        Action<string>? log)
    {
        // ★ 前端几何结构必须先换算成 CAD 引擎的 REST 图元结构，否则整批 400
        var normalized = new List<JsonNode>(entities.Count);
        var skipped = 0;
        foreach (var e in entities)
        {
            var n = NormalizeForRest(e);
            if (n is JsonObject o && o["__skip"] is not null) { skipped++; continue; }
            normalized.Add(n);
        }
        if (skipped > 0)
        {
            log?.Invoke($"已剔除 {skipped} 个引擎无法接受的退化图元（顶点不足 / 半径非法等）。");
        }
        if (normalized.Count == 0)
        {
            throw new InvalidOperationException("没有任何图元能转换为 CAD 引擎可接受的几何。");
        }

        // await using：同步 Dispose 内部会同步等待 HTTP 丢弃文档，
        // 若本方法由 UI 线程调用，同步 using 会 sync-over-async 死锁
        await using var client = new OpenCadStudioClient(DefaultPort);

        var reused = await client.IsRunningAsync();
        if (reused)
        {
            log?.Invoke($"已检测到运行中的 OpenCADStudio 服务 (端口 {DefaultPort})，直接复用。");
            await client.RefreshStateAsync();
        }
        else
        {
            log?.Invoke($"正在启动 CAD 引擎（--http {DefaultPort}）：{exe}");
            await client.StartAsync(exe);
        }

        await client.NewDocumentAsync();
        log?.Invoke("CAD 空白图纸已就绪，开始写入图元…");

        var handles = new List<string>();
        var batchCount = 0;
        for (var i = 0; i < normalized.Count; i += BatchSize)
        {
            var slice = normalized.Skip(i).Take(BatchSize).ToList();
            try
            {
                handles.AddRange(await client.CreateEntitiesAsync(slice));
            }
            catch (OpenCadStudioException ex)
            {
                // 整批原子校验失败时，把首条可疑图元打出来，便于定位
                var sample = slice.Count > 0 ? slice[0].ToJsonString() : "(空)";
                throw new OpenCadStudioException(
                    $"{ex.Message}\n批次 {batchCount + 1} 第 1 条图元：{Truncate(sample, 300)}", ex.ErrorCode);
            }
            batchCount++;
            log?.Invoke($"  批次 {batchCount}：写入 {slice.Count} 个图元（累计 {handles.Count}）");
        }

        if (handles.Count == 0)
        {
            log?.Invoke("提示：服务端未返回图元句柄，仍继续保存图纸。");
        }

        await client.SaveAsync(fullPath);
        log?.Invoke($"已保存：{fullPath}");

        // ★ CAD 进程仍持有图纸句柄，先释放再校验，避免"文件被占用"
        client.Dispose();

        var verified = VerifyDwg(fullPath);
        if (verified is null)
        {
            throw new InvalidOperationException(
                $"REST 通道已保存但产物不是合法 DWG：{fullPath}");
        }
        log?.Invoke($"DWG 校验通过（{verified}）");

        return new ExportResult(normalized.Count, textCount, dxfStats.Layers.Count,
            dxfStats.Layers, fullPath, cadVersion, "REST 图元接口（--http）");
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";
}
