using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using ElectricalModule.Services;
using netDxf;
using netDxf.Blocks;
using netDxf.Entities;

namespace DxfBlockCheck;

/// <summary>
/// 「导出 DWG 后元件必须是块」离线验证。
/// 用法：dotnet run --project src/ElectricalModule/tools/dxf-block-check -- [输出目录]
///
/// 三层验证，从"纸面"到"真产物"：
///   ① DXF 文本结构：自写组码校验器查 BLOCK/ENDBLK 配对、块名唯一、INSERT 指向存在、
///      句柄全局唯一、$HANDSEED 为最大值 —— 这些是 AutoCAD / ZWCAD 严格模式的硬要求；
///   ② netDxf 参考：第三方解析器（**仅作参考，不作判据**，原因见下）；
///   ③ 端到端：OpenCADStudio 把 DXF 转成 DWG，再把 DWG 转回 DXF，
///      检查块定义与块引用是否**真的活在 DWG 里**（这才是用户打开 DWG 时看到的）。
///
/// ★ 为什么 netDxf 不能当判据：本项目的 DXF 是"最小可用头部"（只有 LTYPE/LAYER/STYLE +
///   BLOCK_RECORD，没有 APPID/VPORT/DIMSTYLE/VIEW/UCS 等可选表，表头也不带
///   5/330/100 AcDbSymbolTable）。OpenCADStudio（产品实际用的解析器）读得动，
///   netDxf 因为要求完整符号表而直接返回 null。实测：**不带块的旧格式 DXF，netDxf 同样读不了**
///   —— 所以这条失败与块无关，别拿它当回归信号。
/// </summary>
internal static class Program
{
    private static int _pass;
    private static int _fail;

    private static void Ok(string name, bool cond, string? extra = null)
    {
        if (cond) { _pass++; Console.WriteLine($"  ✓ {name}"); }
        else { _fail++; Console.WriteLine($"  ✗ {name}{(extra is null ? "" : "  → " + extra)}"); }
    }

    private static void Note(string text) => Console.WriteLine($"  · {text}");

    private static JsonArray P(double x, double y) =>
        new(JsonValue.Create(x), JsonValue.Create(y));

    private static JsonObject Poly(string layer, int color, bool closed, params (double X, double Y)[] pts)
    {
        var arr = new JsonArray();
        foreach (var p in pts) arr.Add(P(p.X, p.Y));
        return new JsonObject
        {
            ["type"] = "LwPolyline", ["layer"] = layer, ["color"] = color,
            ["closed"] = closed, ["vertices"] = arr,
        };
    }

    private static async Task<int> Main(string[] args)
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* 老终端忽略 */ }

        // --json <path>：用"真实工程"的 exportCadEntities() 输出跑同一条链路
        //   （probe-cad-export-color.mjs --dump=<dir> 会产出这个文件）
        var jsonArg = args.FirstOrDefault(a => a.StartsWith("--json=", StringComparison.Ordinal));
        if (jsonArg is not null)
            return await RunFromRealJson(jsonArg["--json=".Length..]);

        // --merge=<dir>：模拟"批量导出整项目"链路 —— dir 里要有 page1.json / page2.json
        //   （probe-cad-multipage.mjs 产出：page1 = 原理图页（含元件块），page2 = 表格类页）。
        //   走 ElectricalCadPageMerger.Merge → Build → DWG 回转，专查"合并后块还在不在"。
        var mergeArg = args.FirstOrDefault(a => a.StartsWith("--merge=", StringComparison.Ordinal));
        if (mergeArg is not null)
            return await RunMerge(mergeArg["--merge=".Length..]);

        var outDir = args.Length > 0 ? args[0] : "C:/temp/dxf-blocks";
        Directory.CreateDirectory(outDir);

        Console.WriteLine("== 造样本几何（模拟前端 exportCadEntities 的输出）==");

        // ---- 顶层：1 个图框矩形 + 2 条导线 ----
        var entities = new JsonArray
        {
            Poly("OCS_FRAME", 7, true, (0, 0), (420, 0), (420, 297), (0, 297)),
            Poly("OCS_WIRES", 4, false, (40, 250), (40, 120)),
            Poly("OCS_WIRES", 4, false, (40, 120), (150, 120)),
        };

        // ---- 两个元件块：块内坐标是**相对基点**的 ----
        JsonObject MakeBlock(string name, double bx, double by, string tag) => new()
        {
            ["name"] = name, ["layer"] = "OCS_SYMBOLS", ["base"] = P(bx, by),
            ["entities"] = new JsonArray(
                Poly("OCS_SYMBOLS", 7, false, (-12, -18), (12, -18)),
                new JsonObject
                {
                    ["type"] = "Circle", ["layer"] = "OCS_SYMBOLS", ["color"] = 7,
                    ["center"] = P(0, 0), ["radius"] = 6.0,
                },
                new JsonObject
                {
                    ["type"] = "Text", ["layer"] = "OCS_TEXT", ["color"] = 7,
                    ["value"] = tag, ["position"] = P(-9, 12), ["height"] = 4.5,
                    ["rotation_deg"] = 0.0,
                }),
        };

        JsonObject MakeInsert(string name, double x, double y) => new()
        {
            ["type"] = "Insert", ["name"] = name, ["layer"] = "OCS_SYMBOLS",
            ["color"] = 7, ["position"] = P(x, y), ["rotation_deg"] = 0.0,
            ["scale_x"] = 1.0, ["scale_y"] = 1.0,
        };

        var blocks = new JsonArray
        {
            MakeBlock("ELEC_0001_KM1", 100, 200, "KM1"),
            MakeBlock("ELEC_0002_KM2", 220, 200, "KM2"),
        };

        entities.Add(MakeInsert("ELEC_0001_KM1", 100, 200));
        entities.Add(MakeInsert("ELEC_0002_KM2", 220, 200));

        var entityList = entities.Select(n => n!).ToList();
        var blockList = blocks.Select(n => n!).ToList();
        Console.WriteLine($"  顶层图元 {entityList.Count} 个（含 2 个块引用）；块定义 {blockList.Count} 个");

        // ---- 生成 DXF ----
        var dxf = ElectricalDxfWriter.Build(entityList, blockList, ElectricalDxfWriter.DefaultCadVersion, out var stats);
        var dxfPath = Path.Combine(outDir, "blocks.dxf");
        await File.WriteAllTextAsync(dxfPath, dxf, new System.Text.UTF8Encoding(false));
        Console.WriteLine($"\n== 写入 DXF：{dxfPath}（{dxf.Length / 1024.0:0.#} KB）==");
        Note($"图元 {stats.Written} / 跳过 {stats.Skipped} / 图层 {stats.Layers.Count} / 块 {stats.Blocks}");

        // ================= ① DXF 文本结构（自写组码校验） =================
        Console.WriteLine("\n== ① DXF 结构校验（组码级）==");
        var pairs = ParsePairs(dxf);
        var scan = ScanDxf(pairs);

        Ok("DxfStats.Blocks == 2", stats.Blocks == 2, stats.Blocks.ToString());
        Ok("BLOCK / ENDBLK 严格配对", scan.BlockOpen == 0 && scan.BlockCount == 4,
            $"未闭合 {scan.BlockOpen}，BLOCK 总数 {scan.BlockCount}（含 2 个 *Space）");
        Ok("自定义块名唯一且为 2 个", scan.UserBlockNames.Count == 2 && scan.UserBlockNames.Distinct().Count() == 2,
            string.Join(",", scan.UserBlockNames));
        Ok("每个块都有对应 BLOCK_RECORD", scan.UserBlockNames.All(n => scan.BlockRecordNames.Contains(n)),
            "记录：" + string.Join(",", scan.BlockRecordNames));
        Ok("INSERT 数 == 2", scan.InsertNames.Count == 2, scan.InsertNames.Count.ToString());
        Ok("每个 INSERT 都指向存在的块定义",
            scan.InsertNames.All(n => scan.UserBlockNames.Contains(n)),
            string.Join(",", scan.InsertNames));
        var dupHandles = scan.HandleCounts.Where(kv => kv.Value > 1).Select(kv => kv.Key).ToList();
        Ok("句柄全局唯一（BLOCK / ENDBLK / 实体 / BLOCK_RECORD 不撞号）",
            dupHandles.Count == 0, "重复：" + string.Join(",", dupHandles.Take(8)));
        Ok("$HANDSEED 大于所有句柄", scan.HandSeed is not null && scan.MaxHandle < scan.HandSeed,
            $"HANDSEED={scan.HandSeed?.ToString("X")} maxHandle={scan.MaxHandle:X}");

        // 块内文字必须**在块里**，不能同时留一份在顶层（否则 DWG 里字会画两遍）
        var topLevelTexts = scan.TopLevelTextValues;
        Ok("块内文字没有在顶层重复出现", !topLevelTexts.Contains("KM1") && !topLevelTexts.Contains("KM2"),
            string.Join("|", topLevelTexts));

        // ★ 位置断言（堆叠事故看门人）：KM1 应落在 (100,200)、KM2 落在 (220,200)
        Ok("用户块基点为 (0,0)（块内实体是相对坐标）",
            scan.UserBlockNames.All(n => scan.UserBlockBases.TryGetValue(n, out var b)
                && Math.Abs(b.X) < 0.01 && Math.Abs(b.Y) < 0.01),
            string.Join(",", scan.UserBlockNames.Select(n =>
                $"{n}@({(scan.UserBlockBases.TryGetValue(n, out var bb) ? bb.X : -1):0.#},{(scan.UserBlockBases.TryGetValue(n, out var bc) ? bc.Y : -1):0.#})")));
        var km1 = scan.InsertPositions.FirstOrDefault(p => p.Name == "ELEC_0001_KM1");
        var km2 = scan.InsertPositions.FirstOrDefault(p => p.Name == "ELEC_0002_KM2");
        Ok("INSERT 世界位置正确（KM1≈100,200 / KM2≈220,200，元件没有堆叠）",
            Math.Abs(km1.X - 100) < 0.5 && Math.Abs(km1.Y - 200) < 0.5 &&
            Math.Abs(km2.X - 220) < 0.5 && Math.Abs(km2.Y - 200) < 0.5,
            $"KM1=({km1.X:0.#},{km1.Y:0.#}) KM2=({km2.X:0.#},{km2.Y:0.#})");

        // ================= ② netDxf（仅参考） =================
        Console.WriteLine("\n== ② netDxf 第三方解析（仅参考，不作判据）==");
        var refDoc = DxfDocument.Load(dxfPath);
        Note(refDoc is null
            ? "netDxf 读不了（预期：本项目 DXF 是\"最小头部\"，缺 APPID/VPORT/DIMSTYLE 等可选表；不带块的旧格式同样读不了）"
            : $"netDxf 读通：块 {refDoc.Blocks.Count(b => !b.Name.StartsWith("*"))} 个，块引用 {refDoc.Entities.Inserts.Count()} 个");

        // ================= ③ 端到端：DXF → DWG → DXF =================
        Console.WriteLine("\n== ③ 端到端：DXF → DWG → 回转 DXF（块是否真的活在 DWG 里）==");
        var exe = FindCadExe();
        if (exe is null)
        {
            Console.WriteLine("  · 未找到 OpenCADStudio.exe —— 跳过端到端验证（结构与文本层已通过）");
        }
        else
        {
            var dwgPath = Path.Combine(outDir, "blocks.dwg");
            var backPath = Path.Combine(outDir, "roundtrip.dxf");
            foreach (var f in new[] { dwgPath, backPath }) { try { if (File.Exists(f)) File.Delete(f); } catch { } }

            var (code1, out1) = await RunCad(exe, dxfPath, dwgPath);
            var dwgOk = File.Exists(dwgPath) && new FileInfo(dwgPath).Length > 128;
            var head = dwgOk ? ReadHead(dwgPath, 6) : "";
            Ok("CAD 引擎产出 DWG，魔术字节 AC10xx",
                dwgOk && head.StartsWith("AC10", StringComparison.Ordinal),
                dwgOk ? $"{head} / {new FileInfo(dwgPath).Length / 1024.0:0.#} KB" : Summarize(out1));

            if (dwgOk)
            {
                var (code2, out2) = await RunCad(exe, dwgPath, backPath);
                if (File.Exists(backPath))
                {
                    var backPairs = ParsePairs(await File.ReadAllTextAsync(backPath));
                    var back = ScanDxf(backPairs);
                    Ok("DWG 回转后自定义块仍在（2 个）", back.UserBlockNames.Count == 2,
                        string.Join(",", back.UserBlockNames));
                    Ok("DWG 回转后块名保持（ELEC_0001_KM1 / ELEC_0002_KM2）",
                        back.UserBlockNames.Contains("ELEC_0001_KM1") && back.UserBlockNames.Contains("ELEC_0002_KM2"),
                        string.Join(",", back.UserBlockNames));
                    Ok("DWG 回转后有 2 个块引用", back.InsertNames.Count == 2,
                        string.Join(",", back.InsertNames));
                    Ok("块引用仍指向这两个块",
                        back.InsertNames.All(n => back.UserBlockNames.Contains(n)),
                        string.Join(",", back.InsertNames));
                    Note($"产物：{dwgPath}");
                    Note($"回转：{backPath}");
                }
                else
                {
                    Ok("DWG 能回转成 DXF 以核对块", false, Summarize(out2));
                }
            }
        }

        Console.WriteLine($"\n结果：{_pass} PASS / {_fail} FAIL");
        return _fail == 0 ? 0 : 1;
    }

    // ================================================================= 真实工程路径

    /// <summary>
    /// 用真实工程的 exportCadEntities() 产物跑 "JSON → DXF → DWG → 回转 DXF"。
    /// 这是最接近用户的验证：块名来自真实位号（可能含中文）、文字含中文、元件数量多。
    /// </summary>
    // ================================================================= 批量导出（Merge）端到端
    // 历史事故：ElectricalCadPageMerger 只合并 entities、丢 blocks → 批量导出后元件全部消失。
    // 本模式把"合并 → 序列化 → DWG → 回转"整条链路重新验一遍，防止回归。

    private static async Task<int> RunMerge(string dir)
    {
        Console.WriteLine($"== 批量导出端到端（Merge）：{dir} ==");
        var p1 = Path.Combine(dir, "page1.json");
        var p2 = Path.Combine(dir, "page2.json");
        if (!File.Exists(p1)) { Console.WriteLine("  缺 page1.json（probe-cad-multipage.mjs 产出）"); return 2; }

        var pages = new List<ElectricalCadPageMerger.CadPage> { new("电机主回路", 1, await File.ReadAllTextAsync(p1)) };
        if (File.Exists(p2)) pages.Add(new ElectricalCadPageMerger.CadPage("项目封面", 2, await File.ReadAllTextAsync(p2)));

        var merged = ElectricalCadPageMerger.Merge(pages);
        Console.WriteLine($"  合并：{merged.PageCount} 页 / 顶层图元 {merged.EntityCount} / 块 {merged.BlockCount}");

        var mroot = JsonNode.Parse(merged.GeometryJson);
        var mEnt = new List<JsonNode>();
        var mBlk = new List<JsonNode>();
        if (mroot?["entities"] is JsonArray ea) foreach (var e in ea) if (e is not null) mEnt.Add(e);
        if (mroot?["blocks"] is JsonArray ba) foreach (var b in ba) if (b is not null) mBlk.Add(b);

        var insNames = mEnt
            .Where(e => string.Equals(e?["type"]?.ToString(), "Insert", StringComparison.OrdinalIgnoreCase))
            .Select(e => e!["name"]?.ToString() ?? "")
            .ToList();
        var defNames = mBlk.Select(b => b?["name"]?.ToString() ?? "").ToList();

        Ok("合并后块定义数 = 0 页块之和", mBlk.Count == merged.BlockCount && mBlk.Count > 0, $"{mBlk.Count}");
        Ok("合并后 INSERT 数 > 0（元件还在）", insNames.Count > 0, $"{insNames.Count}");
        Ok("块名全局唯一（不同页同名块已重命名）",
            defNames.Count == defNames.Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            string.Join(",", defNames.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).Take(5)));
        Ok("每个 INSERT 指向合并后存在的块", insNames.All(defNames.Contains),
            string.Join(",", insNames.Where(n => !defNames.Contains(n)).Take(5)));
        Ok("INSERT 坐标已随页平移（无负坐标）",
            mEnt.Where(e => string.Equals(e?["type"]?.ToString(), "Insert", StringComparison.OrdinalIgnoreCase))
                .Select(e => e!["position"]).All(p => p is JsonArray a && a.Count >= 2
                    && (a[0]?.GetValue<double>() ?? -1) > -0.01 && (a[1]?.GetValue<double>() ?? -1) > -0.01),
            "存在负坐标插入点");

        // ---- Build → DXF 结构 ----
        var dxf = ElectricalDxfWriter.Build(mEnt, mBlk, ElectricalDxfWriter.DefaultCadVersion, out var stats);
        var outDir = Path.Combine("C:/temp/dxf-blocks", "merge");
        Directory.CreateDirectory(outDir);
        var dxfPath = Path.Combine(outDir, "merged.dxf");
        await File.WriteAllTextAsync(dxfPath, dxf, new System.Text.UTF8Encoding(false));
        Console.WriteLine($"  写入 {dxfPath}；图元 {stats.Written} / 块 {stats.Blocks} / 跳过 {stats.Skipped}");

        var scan = ScanDxf(ParsePairs(dxf));
        Ok("DXF：BLOCK 定义数 == INSERT 数", scan.UserBlockNames.Count == scan.InsertNames.Count,
            $"{scan.UserBlockNames.Count} vs {scan.InsertNames.Count}");
        Ok("DXF：每个 INSERT 指向存在的块", scan.InsertNames.All(n => scan.UserBlockNames.Contains(n)));
        Ok("DXF：句柄全局唯一", scan.HandleCounts.All(kv => kv.Value == 1));
        Ok("DXF：BLOCK/ENDBLK 配对", scan.BlockOpen == 0);

        // ---- ★ 位置断言（2026-11-14「元件全部堆叠在图框左下角」事故的看门人）----
        //   根因：BLOCK 基点写了页面世界坐标，而块内实体是相对坐标 —— DXF 语义
        //   世界 = INSERT + (实体 − 基点)，基点不为 0 时所有元件被拉回同一处。
        Ok("DXF：用户块基点必须为 (0,0)（块内实体是相对坐标）",
            scan.UserBlockNames.All(n => scan.UserBlockBases.TryGetValue(n, out var b)
                && Math.Abs(b.X) < 0.01 && Math.Abs(b.Y) < 0.01),
            "非零基点：" + string.Join(",", scan.UserBlockNames
                .Where(n => scan.UserBlockBases.TryGetValue(n, out var b) && (Math.Abs(b.X) > 0.01 || Math.Abs(b.Y) > 0.01))
                .Select(n => $"{n}@({scan.UserBlockBases[n].X:0.#},{scan.UserBlockBases[n].Y:0.#})").Take(5)));
        var uniqInserts = scan.InsertPositions.Select(p => (p.X, p.Y)).Distinct().Count();
        Ok("DXF：INSERT 插入点两两不同（元件没有堆叠）",
            uniqInserts == scan.InsertPositions.Count,
            $"{uniqInserts} / {scan.InsertPositions.Count}");
        Ok("DXF：INSERT 世界坐标全为正（已平移到正象限）",
            scan.InsertPositions.All(p => p.X > -0.01 && p.Y > -0.01),
            "负坐标：" + string.Join(",", scan.InsertPositions.Where(p => p.X < 0 || p.Y < 0).Take(5)));

        // ---- netDxf（仅参考）：本项目 DXF 是"最小可用头部"，netDxf 因缺可选表
        //      直接返回 null 是预期 —— 判据是组码扫描 + DWG 回转，别把 netDxf 当裁判。
        var refDoc = DxfDocument.Load(dxfPath);
        Console.WriteLine(refDoc is not null
            ? $"  · netDxf 参考：读回 {refDoc.Entities.Inserts.Count()} 个块引用（参考值）"
            : "  · netDxf 参考：读不了（预期，最小头部缺可选符号表）");

        // ---- DWG 端到端 ----
        var exe = FindCadExe();
        if (exe is null) { Console.WriteLine("  · 未找到 CAD 引擎，跳过 DWG 端到端"); return _fail > 0 ? 1 : 0; }
        var dwgPath = Path.Combine(outDir, "merged.dwg");
        var backPath = Path.Combine(outDir, "merged-roundtrip.dxf");
        foreach (var f in new[] { dwgPath, backPath }) { try { if (File.Exists(f)) File.Delete(f); } catch { } }
        var (_, out1) = await RunCad(exe, dxfPath, dwgPath);
        var dwgOk = File.Exists(dwgPath) && new FileInfo(dwgPath).Length > 128;
        Ok("CAD 引擎产出合并 DWG", dwgOk && ReadHead(dwgPath, 6).StartsWith("AC10", StringComparison.Ordinal), Summarize(out1));
        if (dwgOk)
        {
            await RunCad(exe, dwgPath, backPath);
            if (File.Exists(backPath))
            {
                var back = ScanDxf(ParsePairs(await File.ReadAllTextAsync(backPath)));
                Ok("DWG 回转后块数不变", back.UserBlockNames.Count == scan.UserBlockNames.Count,
                    $"原 {scan.UserBlockNames.Count} → 回转 {back.UserBlockNames.Count}");
                Ok("DWG 回转后 INSERT 数不变", back.InsertNames.Count == scan.InsertNames.Count,
                    $"原 {scan.InsertNames.Count} → 回转 {back.InsertNames.Count}");
                var backUniq = back.InsertPositions.Select(p => (p.X, p.Y)).Distinct().Count();
                Ok("DWG 回转后 INSERT 位置两两不同（DWG 里元件没有堆到左下角）",
                    backUniq == back.InsertPositions.Count && back.InsertPositions.Count > 0,
                    $"{backUniq} / {back.InsertPositions.Count}");
                Console.WriteLine($"  · 产物：{dwgPath}");
            }
        }

        Console.WriteLine($"\n结果：{_pass} PASS / {_fail} FAIL");
        return _fail > 0 ? 1 : 0;
    }

    private static async Task<int> RunFromRealJson(string jsonPath)
    {        Console.WriteLine($"== 真实工程几何：{jsonPath} ==");
        if (!File.Exists(jsonPath)) { Console.WriteLine("  文件不存在"); return 2; }

        var text = await File.ReadAllTextAsync(jsonPath);
        var root = JsonNode.Parse(text);
        var entities = new List<JsonNode>();
        var blocks = new List<JsonNode>();
        if (root?["entities"] is JsonArray ea)
            foreach (var e in ea) if (e is not null) entities.Add(e);
        if (root?["blocks"] is JsonArray ba)
            foreach (var b in ba) if (b is not null) blocks.Add(b);

        Console.WriteLine($"  顶层图元 {entities.Count} / 块定义 {blocks.Count}");
        if (blocks.Count == 0) { Console.WriteLine("  ✗ 没有块 —— 元件仍在摊平导出"); return 1; }

        var outDir = Path.Combine("C:/temp/dxf-blocks", "real");
        Directory.CreateDirectory(outDir);

        var dxf = ElectricalDxfWriter.Build(entities, blocks, ElectricalDxfWriter.DefaultCadVersion, out var stats);
        var dxfPath = Path.Combine(outDir, "real.dxf");
        await File.WriteAllTextAsync(dxfPath, dxf, new System.Text.UTF8Encoding(false));
        Console.WriteLine($"  写入 {dxfPath}（{dxf.Length / 1024.0:0.#} KB）；图元 {stats.Written} / 块 {stats.Blocks} / 跳过 {stats.Skipped}");

        var scan = ScanDxf(ParsePairs(dxf));
        Ok("块定义数 == 块引用数", scan.UserBlockNames.Count == scan.InsertNames.Count,
            $"{scan.UserBlockNames.Count} vs {scan.InsertNames.Count}");
        Ok("每个 INSERT 指向存在的块",
            scan.InsertNames.All(n => scan.UserBlockNames.Contains(n)),
            string.Join(",", scan.InsertNames.Where(n => !scan.UserBlockNames.Contains(n)).Take(5)));
        Ok("句柄全局唯一", scan.HandleCounts.All(kv => kv.Value == 1),
            string.Join(",", scan.HandleCounts.Where(kv => kv.Value > 1).Select(kv => kv.Key).Take(5)));
        Ok("BLOCK / ENDBLK 配对（无未闭合）", scan.BlockOpen == 0, scan.BlockOpen.ToString());
        Ok("$HANDSEED 大于所有句柄", scan.HandSeed is not null && scan.MaxHandle < scan.HandSeed,
            $"HANDSEED={scan.HandSeed?.ToString("X")} max={scan.MaxHandle:X}");
        Ok("块名全部 ASCII 安全（CAD 不接受中文块名）",
            scan.UserBlockNames.All(n => n.All(ch => ch < 128)),
            string.Join(",", scan.UserBlockNames.Where(n => n.Any(ch => ch >= 128)).Take(5)));
        // ★ 位置断言（堆叠事故看门人，与 --merge 模式同源）
        Ok("用户块基点必须为 (0,0)（块内实体是相对坐标）",
            scan.UserBlockNames.All(n => scan.UserBlockBases.TryGetValue(n, out var b)
                && Math.Abs(b.X) < 0.01 && Math.Abs(b.Y) < 0.01),
            "非零基点：" + string.Join(",", scan.UserBlockNames
                .Where(n => scan.UserBlockBases.TryGetValue(n, out var b) && (Math.Abs(b.X) > 0.01 || Math.Abs(b.Y) > 0.01))
                .Select(n => $"{n}@({scan.UserBlockBases[n].X:0.#},{scan.UserBlockBases[n].Y:0.#})").Take(5)));
        var uniqIns = scan.InsertPositions.Select(p => (p.X, p.Y)).Distinct().Count();
        Ok("INSERT 插入点两两不同（元件没有堆叠）",
            uniqIns == scan.InsertPositions.Count,
            $"{uniqIns} / {scan.InsertPositions.Count}");

        var exe = FindCadExe();
        if (exe is null) { Console.WriteLine("  · 未找到 CAD 引擎，跳过端到端"); }
        else
        {
            var dwgPath = Path.Combine(outDir, "real.dwg");
            var backPath = Path.Combine(outDir, "real-roundtrip.dxf");
            foreach (var f in new[] { dwgPath, backPath }) { try { if (File.Exists(f)) File.Delete(f); } catch { } }

            var (_, out1) = await RunCad(exe, dxfPath, dwgPath);
            var dwgOk = File.Exists(dwgPath) && new FileInfo(dwgPath).Length > 128;
            Ok("CAD 引擎产出 DWG", dwgOk && ReadHead(dwgPath, 6).StartsWith("AC10", StringComparison.Ordinal),
                dwgOk ? $"{new FileInfo(dwgPath).Length / 1024.0:0.#} KB" : Summarize(out1));

            if (dwgOk)
            {
                var (_, out2) = await RunCad(exe, dwgPath, backPath);
                if (File.Exists(backPath))
                {
                    var back = ScanDxf(ParsePairs(await File.ReadAllTextAsync(backPath)));
                    Ok("DWG 回转后块数不变（块真的活在 DWG 里）",
                        back.UserBlockNames.Count == scan.UserBlockNames.Count,
                        $"原 {scan.UserBlockNames.Count} → 回转 {back.UserBlockNames.Count}");
                    Ok("DWG 回转后块引用数不变",
                        back.InsertNames.Count == scan.InsertNames.Count,
                        $"原 {scan.InsertNames.Count} → 回转 {back.InsertNames.Count}");
                    Console.WriteLine($"  · 产物：{dwgPath}");
                }
                else Ok("DWG 能回转成 DXF", false, Summarize(out2));
            }
        }

        Console.WriteLine($"\n结果：{_pass} PASS / {_fail} FAIL");
        return _fail == 0 ? 0 : 1;
    }

    // ================================================================= 组码工具

    private static List<(string Code, string Value)> ParsePairs(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var list = new List<(string, string)>();
        for (var i = 0; i + 1 < lines.Length; i += 2)
            list.Add((lines[i].Trim(), lines[i + 1]));
        return list;
    }

    private sealed class DxfScan
    {
        public int BlockCount;              // BLOCK 出现次数
        public int BlockOpen;               // 未闭合的 BLOCK（应为 0）
        public List<string> UserBlockNames = new();     // 非 * 开头的块
        public List<string> BlockRecordNames = new();
        public List<string> InsertNames = new();
        public Dictionary<string, int> HandleCounts = new(StringComparer.OrdinalIgnoreCase);
        public int MaxHandle;
        public int? HandSeed;
        public List<string> TopLevelTextValues = new();
        /// <summary>用户块名 → BLOCK 基点（组码 10/20）。块内实体是相对坐标，基点必须是 (0,0)。</summary>
        public Dictionary<string, (double X, double Y)> UserBlockBases = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>INSERT 的块名与插入点（组码 2 / 10 / 20）。合并后各元件插入点必须两两不同。</summary>
        public List<(string Name, double X, double Y)> InsertPositions = new();
    }

    private static DxfScan ScanDxf(List<(string Code, string Value)> pairs)
    {
        var s = new DxfScan();
        var section = "";
        var inBlock = false;

        string NextValue(int from, string code)
        {
            for (var j = from; j < pairs.Count; j++)
            {
                if (pairs[j].Code == "0") return "";      // 撞到下一个实体就停
                if (pairs[j].Code == code) return pairs[j].Value;
            }
            return "";
        }

        for (var i = 0; i < pairs.Count; i++)
        {
            var (code, value) = pairs[i];

            if (i > 0 && pairs[i - 1].Code == "0" && pairs[i - 1].Value == "SECTION") { section = value; continue; }

            if (code == "9" && value == "$HANDSEED")
            {
                for (var j = i + 1; j < pairs.Count; j++)
                {
                    if (pairs[j].Code != "5") continue;
                    s.HandSeed = Convert.ToInt32(pairs[j].Value, 16);
                    break;
                }
                continue;
            }

            if (code == "5")
            {
                // $HANDSEED 的值也写在组码 5 上，但它**不是句柄**，只是种子值。
                // 不排除的话 maxHandle 会等于 HANDSEED，判据永远假失败（踩过）。
                if (i > 0 && pairs[i - 1].Code == "9" && pairs[i - 1].Value == "$HANDSEED") continue;

                var key = value;
                s.HandleCounts[key] = s.HandleCounts.TryGetValue(key, out var n) ? n + 1 : 1;
                try
                {
                    var h = Convert.ToInt32(value, 16);
                    if (h > s.MaxHandle) s.MaxHandle = h;
                }
                catch { /* 非数字句柄忽略 */ }
                continue;
            }

            if (code != "0") continue;

            if (value == "BLOCK" && section == "BLOCKS")
            {
                s.BlockCount++;
                inBlock = true;
                var name = NextValue(i + 1, "2");
                if (!string.IsNullOrEmpty(name) && !name.StartsWith("*", StringComparison.Ordinal))
                {
                    s.UserBlockNames.Add(name);
                    var bxS = NextValue(i + 1, "10");
                    var byS = NextValue(i + 1, "20");
                    _ = double.TryParse(bxS, NumberStyles.Float, CultureInfo.InvariantCulture, out var bvx);
                    _ = double.TryParse(byS, NumberStyles.Float, CultureInfo.InvariantCulture, out var bvy);
                    s.UserBlockBases[name] = (bvx, bvy);
                }
                continue;
            }
            if (value == "ENDBLK") { inBlock = false; continue; }
            if (value == "BLOCK_RECORD") s.BlockRecordNames.Add(NextValue(i + 1, "2"));
            if (value == "INSERT")
            {
                var iname = NextValue(i + 1, "2");
                var ixS = NextValue(i + 1, "10");
                var iyS = NextValue(i + 1, "20");
                _ = double.TryParse(ixS, NumberStyles.Float, CultureInfo.InvariantCulture, out var ivx);
                _ = double.TryParse(iyS, NumberStyles.Float, CultureInfo.InvariantCulture, out var ivy);
                s.InsertNames.Add(iname);
                s.InsertPositions.Add((iname, ivx, ivy));
            }
            if (value == "TEXT")
            {
                var txt = NextValue(i + 1, "1");
                if (!inBlock && !string.IsNullOrEmpty(txt)) s.TopLevelTextValues.Add(txt);
            }
        }

        s.BlockOpen = 0;
        var open = 0;
        foreach (var (code, value) in pairs)
        {
            if (code != "0") continue;
            if (value == "BLOCK") open++;
            else if (value == "ENDBLK" && open > 0) open--;
        }
        s.BlockOpen = open;

        // BLOCK_RECORD 里 *Space 也在列表里，但用户块比对时只看匹配项
        return s;
    }

    private static string? FindCadExe()
    {
        var env = Environment.GetEnvironmentVariable("OPENCADSTUDIO_EXE");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

        var candidates = new[]
        {
            "C:/Users/Administrator/Desktop/TestStudio/src/TestStudio/bin/Debug/net10.0-windows10.0.19041.0/TestStudio/Tools/OpenCADStudio.exe",
            Path.Combine(AppContext.BaseDirectory, "Tools", "OpenCADStudio.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task<(int Code, string Output)> RunCad(string exe, string inPath, string outPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--export");
        psi.ArgumentList.Add(inPath);
        psi.ArgumentList.Add(outPath);

        using var p = Process.Start(psi)!;
        var stdout = await p.StandardOutput.ReadToEndAsync();
        var stderr = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, stdout + "\n" + stderr);
    }

    private static string ReadHead(string path, int n)
    {
        using var fs = File.OpenRead(path);
        var buf = new byte[n];
        var read = fs.Read(buf, 0, n);
        return System.Text.Encoding.ASCII.GetString(buf, 0, Math.Min(read, n));
    }

    private static string Summarize(string text) =>
        string.Join(" | ", (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("[gpu]")).Take(3));
}
