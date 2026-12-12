using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace ElectricalModule.Services;

/// <summary>
/// 把前端 X6 画布导出的矢量几何写成标准 DXF，再由 OpenCADStudio 的 CAD 内核
/// 转成真正的 DWG（<c>OpenCADStudio.exe --export in.dxf out.dwg</c>）。
///
/// 为什么走 DXF 而不是直接调 REST 图元接口：
///   1. <c>--export</c> 在所有版本上都能用（包括没有 <c>--http</c> 的旧版可执行文件），
///      不需要管理端口、服务进程与就绪轮询；
///   2. 落盘由 CAD 内核自己的 DWG 写入器完成，产物一定是合法 DWG；
///   3. DXF 里同时保留图层与颜色，方便对接 ZWCAD / CAXA / AutoCAD。
///
/// ★ 以下约束是在真实 OpenCADStudio.exe 上实测出来的，改动本文件时不要破坏：
///   · 每个被图元引用的图层都必须在 TABLES 的 LAYER 表里声明，
///     否则该图元的图层会被静默重置成 "0"（已实测复现并修复）。
///   · $ACADVER 必须 ≥ AC1015；R12 / AC1009 会被拒绝（"Unsupported CAD version"）。
///   · AC1021 及以上 DXF 按 UTF-8 编码，中文可无损往返（已用「接触器 KM1 主触点」验证）。
///   · 实体组码顺序为 0/8/62/几何，漏写 62 时颜色会落到图层默认值。
///   · 实体必须带句柄（组码 5）与 AcDb* 子类标记（组码 100），
///     且 HEADER 要有 $HANDSEED —— 缺这些时双击编辑等 GUI 功能会失效。
///
/// ★★ 块（2026-11-14 用户要求「导出后元件在 dwg 中必须是块」）：
///   · 元件在 DWG 里必须是 BLOCK 定义 + INSERT 引用，用户在 CAD 里才能整体框选/移动、
///     双击进块编辑。散图元拼出来的元件在 CAD 里只能一个个点，实际不可用。
///   · R13+ 的块要**三处配套**，缺一处 AutoCAD 严格模式就会"图形丢弃或块丢失"：
///       ① TABLES 段的 BLOCK_RECORD 表（每块一条记录，句柄被 BLOCK 用 330 引用）；
///       ② BLOCKS 段的 BLOCK / ENDBLK 实体（两端都要 5 + 330 + 100 AcDbEntity）；
///       ③ ENTITIES 段的 INSERT（2 = 块名，41/42/43 = 比例，50 = 旋转）。
///   · 块内几何一律是**相对基点的坐标**：前端把块内实体平移成"相对 (0,0)"的坐标，
///     所以 BLOCK 的基点（组码 10/20）必须写 **(0,0)** —— DXF 语义是
///     世界 = INSERT插入点 + (块内实体 − 块基点)，基点若写前端传来的页面世界坐标
///     （几百上千），所有元件会被拉回 "dx+gx" 附近 = 每页图框左下角堆叠
///     （2026-11-14 用户实测报障，勿回退）。INSERT 的插入点把整块平移回世界坐标。
///   · 旋转与缩放烘进块内坐标（INSERT 恒为 1:1 / 0°），避免嵌套变换把字高、线宽放大。
/// </summary>
public static class ElectricalDxfWriter
{
    /// <summary>默认目标版本：AutoCAD 2013（AC1027），兼容面与可读性平衡最好</summary>
    public const string DefaultCadVersion = "AC1027";

    /// <summary>最大兼容版本：AutoCAD 2000（AC1015），老 CAD 也能打开</summary>
    public const string LegacyCadVersion = "AC1015";

    public sealed record DxfStats(
        int Written,
        int Skipped,
        IReadOnlyList<string> Layers,
        double MinX,
        double MinY,
        double MaxX,
        double MaxY,
        int Blocks = 0);

    /// <summary>块定义（已解析好的中间结构）</summary>
    private sealed class BlockDef
    {
        public string Name = string.Empty;
        public List<JsonNode> Entities = new();
        public int RecordHandle;
        /// <summary>块内实体相对 (0,0) 的最大偏移（半宽/半高），供 INSERT 位置折算 $EXTMIN/$EXTMAX</summary>
        public double HalfW;
        public double HalfH;
    }

    /// <summary>包围盒累加器</summary>
    private sealed class BoundsAcc
    {
        public double MinX = double.MaxValue;
        public double MinY = double.MaxValue;
        public double MaxX = double.MinValue;
        public double MaxY = double.MinValue;

        public void Add(double x, double y)
        {
            if (x < MinX) MinX = x;
            if (x > MaxX) MaxX = x;
            if (y < MinY) MinY = y;
            if (y > MaxY) MaxY = y;
        }
    }

    /// <summary>
    /// 生成完整 DXF 文本。DXF 是纯文本格式，行尾必须用 CRLF。
    /// </summary>
    public static string Build(
        IReadOnlyList<JsonNode> entities,
        string cadVersion,
        out DxfStats stats)
        => Build(entities, null, cadVersion, out stats);

    /// <summary>
    /// 生成完整 DXF 文本（带块定义）。
    /// </summary>
    /// <param name="entities">顶层图元；<c>type=Insert</c> 的条目按块引用写出</param>
    /// <param name="blocks">块定义：<c>{ name, base:[x,y], entities:[...] }</c>（坐标相对基点）</param>
    public static string Build(
        IReadOnlyList<JsonNode> entities,
        IReadOnlyList<JsonNode>? blocks,
        string cadVersion,
        out DxfStats stats)
    {
        if (string.IsNullOrWhiteSpace(cadVersion)) cadVersion = DefaultCadVersion;

        var layerMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        layerMap["0"] = 7;

        var bounds = new BoundsAcc();
        var handle = FirstHandle;      // 句柄计数器（16 进制写出）
        var written = 0;
        var skipped = 0;

        // ---- 0. 块定义先解析（要先把 BLOCK_RECORD 句柄分配出来，写 TABLES 时要用）----
        var defs = new List<BlockDef>();
        if (blocks is not null)
        {
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in blocks)
            {
                if (b is null) continue;
                var name = Sanitize(b["name"]?.ToString() ?? string.Empty);
                if (string.IsNullOrEmpty(name)) continue;
                if (!usedNames.Add(name))
                {
                    // 同名块会让后一条 INSERT 指向前一个定义，直接丢弃更安全
                    skipped++;
                    continue;
                }
                var list = new List<JsonNode>();
                if (b["entities"] is JsonArray ea)
                {
                    foreach (var e in ea) if (e is not null) list.Add(e);
                }
                if (list.Count == 0) { skipped++; continue; }
                var def = new BlockDef
                {
                    Name = name,
                    Entities = list,
                    RecordHandle = handle++,
                };
                // ★ 块内实体是相对 (0,0) 的坐标（前端已减去基点），这里量出半宽/半高，
                //   供 INSERT 按"插入点 ± 半宽"把块范围折进顶层包围盒。
                double hw = 0, hh = 0;
                foreach (var e in list) AccumulateExtents(e, ref hw, ref hh);
                def.HalfW = hw;
                def.HalfH = hh;
                defs.Add(def);
            }
        }

        // ---- 1. 顶层实体 ----
        var blockExtents = defs.ToDictionary(
            d => d.Name, d => (d.HalfW, d.HalfH), StringComparer.OrdinalIgnoreCase);
        var body = new StringBuilder();
        EmitEntities(body, entities, bounds, layerMap, blockExtents, ref handle, ref written, ref skipped);

        // ---- 2. 块内实体（各自独立的坐标空间）----
        var blockBody = new StringBuilder();
        var emptyExtents = new Dictionary<string, (double, double)>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in defs)
        {
            var inner = new StringBuilder();
            var innerBounds = new BoundsAcc();
            var innerWritten = 0;
            var innerSkipped = 0;
            EmitEntities(inner, def.Entities, innerBounds, layerMap, emptyExtents, ref handle, ref innerWritten, ref innerSkipped);
            written += innerWritten;
            skipped += innerSkipped;

            // ★ 块内几何不进顶层 bounds：它们是相对坐标，世界范围由 EmitEntities 的
            //   INSERT 分支按"插入点 ± 半宽"折算（一个块可以被多处引用，按基点折算
            //   只能覆盖一处、还会把陈旧的页面坐标混进 $EXTMIN/$EXTMAX）。

            // ★ 句柄全局唯一：BLOCK / ENDBLK 各自要一个新句柄，
            //   只有 330（owner）才引用 BLOCK_RECORD 的句柄。两者混用会让 CAD 判定句柄冲突。
            G(blockBody, 0, "BLOCK");
            G(blockBody, 5, (handle++).ToString("X", CultureInfo.InvariantCulture));
            G(blockBody, 330, def.RecordHandle.ToString("X", CultureInfo.InvariantCulture));
            G(blockBody, 100, "AcDbEntity");
            G(blockBody, 8, "0");
            G(blockBody, 100, "AcDbBlockBegin");
            G(blockBody, 2, def.Name);
            G(blockBody, 70, "0");
            // ★ 基点必须写 (0,0)：块内实体是相对坐标，DXF 语义为
            //   世界 = INSERT插入点 + (实体 − 基点)。基点写页面世界坐标会把
            //   所有元件拉回每页左下角（2026-11-14 实测报障）。
            G(blockBody, 10, 0); G(blockBody, 20, 0); G(blockBody, 30, 0);
            G(blockBody, 3, def.Name);
            G(blockBody, 1, "");                  // 外部参照路径（空 = 内部块）
            blockBody.Append(inner);

            G(blockBody, 0, "ENDBLK");
            G(blockBody, 5, (handle++).ToString("X", CultureInfo.InvariantCulture));
            G(blockBody, 330, def.RecordHandle.ToString("X", CultureInfo.InvariantCulture));
            G(blockBody, 100, "AcDbEntity");
            G(blockBody, 8, "0");
            G(blockBody, 100, "AcDbBlockEnd");
        }

        if (!double.IsFinite(bounds.MinX)) { bounds.MinX = bounds.MinY = 0; bounds.MaxX = bounds.MaxY = 100; }

        var layers = layerMap.Keys
            .Where(k => !string.Equals(k, "0", StringComparison.Ordinal))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .Prepend("0")
            .ToList();

        var sb = new StringBuilder(body.Length + blockBody.Length + 4096);

        // ---- HEADER ----
        G(sb, 0, "SECTION"); G(sb, 2, "HEADER");
        G(sb, 9, "$ACADVER"); G(sb, 1, cadVersion);
        G(sb, 9, "$INSUNITS"); G(sb, 70, "4");            // 4 = 毫米
        // 句柄种子：必须大于所有实体句柄，否则重存时新实体句柄会撞上旧实体
        G(sb, 9, "$HANDSEED"); G(sb, 5, handle.ToString("X", CultureInfo.InvariantCulture));
        G(sb, 9, "$EXTMIN"); G(sb, 10, bounds.MinX); G(sb, 20, bounds.MinY); G(sb, 30, 0);
        G(sb, 9, "$EXTMAX"); G(sb, 10, bounds.MaxX); G(sb, 20, bounds.MaxY); G(sb, 30, 0);
        G(sb, 9, "$LIMMIN"); G(sb, 10, bounds.MinX); G(sb, 20, bounds.MinY);
        G(sb, 9, "$LIMMAX"); G(sb, 10, bounds.MaxX); G(sb, 20, bounds.MaxY);
        G(sb, 0, "ENDSEC");

        // ---- TABLES ----
        G(sb, 0, "SECTION"); G(sb, 2, "TABLES");

        G(sb, 0, "TABLE"); G(sb, 2, "LTYPE"); G(sb, 70, "1");
        G(sb, 0, "LTYPE"); G(sb, 2, "CONTINUOUS"); G(sb, 70, "0");
        G(sb, 3, "Solid line"); G(sb, 72, "65"); G(sb, 73, "0"); G(sb, 40, 0);
        G(sb, 0, "ENDTAB");

        // ★ 必须声明全部图层，否则实体的图层会被读方重置为 "0"
        G(sb, 0, "TABLE"); G(sb, 2, "LAYER"); G(sb, 70, layers.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var name in layers)
        {
            G(sb, 0, "LAYER"); G(sb, 2, Sanitize(name)); G(sb, 70, "0");
            G(sb, 62, layerMap[name]); G(sb, 6, "CONTINUOUS");
        }
        G(sb, 0, "ENDTAB");

        G(sb, 0, "TABLE"); G(sb, 2, "STYLE"); G(sb, 70, "1");
        G(sb, 0, "STYLE"); G(sb, 2, "STANDARD"); G(sb, 70, "0");
        G(sb, 40, 0); G(sb, 41, 0.75); G(sb, 50, 0); G(sb, 71, "0"); G(sb, 42, 0.2);
        G(sb, 3, "txt"); G(sb, 4, "");
        G(sb, 0, "ENDTAB");

        // ★★ 块记录表：BLOCKS 段里每个 BLOCK 都必须有对应的 BLOCK_RECORD，
        //    否则 AutoCAD / ZWCAD 会认为"块定义没有符号表记录"而整块丢弃（图形还在，块没了）。
        //    *Model_Space / *Paper_Space 是 R13+ 的两个固有块记录，模型空间实体挂在第一个下面。
        var recordCount = defs.Count + 2;
        G(sb, 0, "TABLE"); G(sb, 2, "BLOCK_RECORD"); G(sb, 70, recordCount.ToString(CultureInfo.InvariantCulture));
        G(sb, 0, "BLOCK_RECORD");
        G(sb, 5, "1F"); G(sb, 330, "0");
        G(sb, 100, "AcDbSymbolTableRecord"); G(sb, 100, "AcDbBlockTableRecord");
        G(sb, 2, "*Model_Space"); G(sb, 70, "0");
        G(sb, 0, "BLOCK_RECORD");
        G(sb, 5, "1B"); G(sb, 330, "0");
        G(sb, 100, "AcDbSymbolTableRecord"); G(sb, 100, "AcDbBlockTableRecord");
        G(sb, 2, "*Paper_Space"); G(sb, 70, "0");
        foreach (var def in defs)
        {
            G(sb, 0, "BLOCK_RECORD");
            G(sb, 5, def.RecordHandle.ToString("X", CultureInfo.InvariantCulture)); G(sb, 330, "0");
            G(sb, 100, "AcDbSymbolTableRecord"); G(sb, 100, "AcDbBlockTableRecord");
            G(sb, 2, def.Name); G(sb, 70, "0");
        }
        G(sb, 0, "ENDTAB");

        G(sb, 0, "ENDSEC");

        // ---- BLOCKS ----
        // 块定义必须包含 *Model_Space / *Paper_Space 的空壳：只写 BLOCK_RECORD 不写 BLOCK，
        // 严格解析器会报 "block record without block definition"。
        G(sb, 0, "SECTION"); G(sb, 2, "BLOCKS");
        EmitPaperSpaces(sb, includeModel: true);
        sb.Append(blockBody);
        G(sb, 0, "ENDSEC");

        // ---- ENTITIES ----
        G(sb, 0, "SECTION"); G(sb, 2, "ENTITIES");
        sb.Append(body);
        G(sb, 0, "ENDSEC");

        G(sb, 0, "EOF");

        stats = new DxfStats(
            written, skipped, layers,
            Math.Round(bounds.MinX, 4), Math.Round(bounds.MinY, 4),
            Math.Round(bounds.MaxX, 4), Math.Round(bounds.MaxY, 4),
            defs.Count);
        return sb.ToString();
    }

    /// <summary>
    /// 写 *Model_Space / *Paper_Space 两个空块定义。
    /// 句柄刻意用固定值（1F / 1B 对应 BLOCK_RECORD 里的记录），它们不参与计数器。
    /// </summary>
    private static void EmitPaperSpaces(StringBuilder sb, bool includeModel)
    {
        if (includeModel)
        {
            G(sb, 0, "BLOCK"); G(sb, 5, "20"); G(sb, 330, "1F");
            G(sb, 100, "AcDbEntity"); G(sb, 8, "0"); G(sb, 100, "AcDbBlockBegin");
            G(sb, 2, "*Model_Space"); G(sb, 70, "0");
            G(sb, 10, 0); G(sb, 20, 0); G(sb, 30, 0);
            G(sb, 3, "*Model_Space"); G(sb, 1, "");
            G(sb, 0, "ENDBLK"); G(sb, 5, "21"); G(sb, 330, "1F");
            G(sb, 100, "AcDbEntity"); G(sb, 8, "0"); G(sb, 100, "AcDbBlockEnd");
        }

        G(sb, 0, "BLOCK"); G(sb, 5, "1C"); G(sb, 330, "1B");
        G(sb, 100, "AcDbEntity"); G(sb, 8, "0"); G(sb, 100, "AcDbBlockBegin");
        G(sb, 2, "*Paper_Space"); G(sb, 70, "0");
        G(sb, 10, 0); G(sb, 20, 0); G(sb, 30, 0);
        G(sb, 3, "*Paper_Space"); G(sb, 1, "");
        G(sb, 0, "ENDBLK"); G(sb, 5, "1D"); G(sb, 330, "1B");
        G(sb, 100, "AcDbEntity"); G(sb, 8, "0"); G(sb, 100, "AcDbBlockEnd");
    }

    /// <summary>句柄计数器起点（16 进制）。DXF R13+ 要求每个实体都有唯一句柄。</summary>
    private const int FirstHandle = 0x100;

    /// <summary>
    /// 把一批图元写进 <paramref name="sink"/>，并把几何累加进 <paramref name="bounds"/>。
    /// 返回时 <paramref name="handle"/> 已推进，<paramref name="written"/>/<paramref name="skipped"/> 已累加。
    /// </summary>
    private static void EmitEntities(
        StringBuilder sink,
        IReadOnlyList<JsonNode> entities,
        BoundsAcc bounds,
        Dictionary<string, int> layerMap,
        Dictionary<string, (double HalfW, double HalfH)> blockExtents,
        ref int handle,
        ref int written,
        ref int skipped)
    {
        foreach (var e in entities)
        {
            if (e is null) { skipped++; continue; }

            var type = (e["type"]?.ToString() ?? string.Empty).Trim().ToLowerInvariant();
            var layer = (e["layer"]?.ToString() ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(layer)) layer = "0";
            var color = (int)Math.Round(Num(e["color"]));
            if (color <= 0 || color > 255) color = 7;
            if (!layerMap.ContainsKey(layer)) layerMap[layer] = color;

            switch (type)
            {
                case "line":
                    {
                        var p1 = Point(e["start"]);
                        var p2 = Point(e["end"]);
                        if (p1 is null || p2 is null) { skipped++; continue; }
                        EmitHead(sink, "LINE", layer, color, ref handle);
                        G(sink, 10, p1.Value.X); G(sink, 20, p1.Value.Y); G(sink, 30, 0);
                        G(sink, 11, p2.Value.X); G(sink, 21, p2.Value.Y); G(sink, 31, 0);
                        bounds.Add(p1.Value.X, p1.Value.Y);
                        bounds.Add(p2.Value.X, p2.Value.Y);
                        written++;
                        break;
                    }

                case "circle":
                    {
                        var c = Point(e["center"]);
                        var r = Num(e["radius"]);
                        if (c is null || r <= 0) { skipped++; continue; }
                        EmitHead(sink, "CIRCLE", layer, color, ref handle);
                        G(sink, 10, c.Value.X); G(sink, 20, c.Value.Y); G(sink, 30, 0);
                        G(sink, 40, r);
                        bounds.Add(c.Value.X - r, c.Value.Y - r);
                        bounds.Add(c.Value.X + r, c.Value.Y + r);
                        written++;
                        break;
                    }

                case "arc":
                    {
                        var c = Point(e["center"]);
                        var r = Num(e["radius"]);
                        if (c is null || r <= 0) { skipped++; continue; }
                        EmitHead(sink, "ARC", layer, color, ref handle);
                        G(sink, 10, c.Value.X); G(sink, 20, c.Value.Y); G(sink, 30, 0);
                        G(sink, 40, r);
                        G(sink, 50, Num(e["start_angle_deg"]));
                        G(sink, 51, Num(e["end_angle_deg"]));
                        bounds.Add(c.Value.X - r, c.Value.Y - r);
                        bounds.Add(c.Value.X + r, c.Value.Y + r);
                        written++;
                        break;
                    }

                case "point":
                    {
                        var p = Point(e["position"]);
                        if (p is null) { skipped++; continue; }
                        EmitHead(sink, "POINT", layer, color, ref handle);
                        G(sink, 10, p.Value.X); G(sink, 20, p.Value.Y); G(sink, 30, 0);
                        bounds.Add(p.Value.X, p.Value.Y);
                        written++;
                        break;
                    }

                case "text":
                    {
                        var p = Point(e["position"]);
                        var value = e["value"]?.ToString() ?? string.Empty;
                        var height = Num(e["height"]);
                        if (p is null || string.IsNullOrEmpty(value) || height <= 0) { skipped++; continue; }
                        var rot = Num(e["rotation_deg"]);

                        EmitHead(sink, "TEXT", layer, color, ref handle);
                        G(sink, 10, p.Value.X); G(sink, 20, p.Value.Y); G(sink, 30, 0);
                        G(sink, 40, height);
                        G(sink, 1, Sanitize(value));
                        if (Math.Abs(rot) > 0.01) G(sink, 50, rot);
                        G(sink, 7, "STANDARD");
                        bounds.Add(p.Value.X, p.Value.Y);
                        written++;
                        break;
                    }

                case "insert":
                    {
                        var name = Sanitize(e["name"]?.ToString() ?? string.Empty);
                        var p = Point(e["position"]);
                        if (string.IsNullOrEmpty(name) || p is null) { skipped++; continue; }
                        var sx = Num(e["scale_x"]); if (sx <= 0) sx = 1;
                        var sy = Num(e["scale_y"]); if (sy <= 0) sy = 1;
                        var rot = Num(e["rotation_deg"]);

                        EmitHead(sink, "INSERT", layer, color, ref handle);
                        G(sink, 2, name);
                        G(sink, 10, p.Value.X); G(sink, 20, p.Value.Y); G(sink, 30, 0);
                        G(sink, 41, sx); G(sink, 42, sy); G(sink, 43, 1);
                        if (Math.Abs(rot) > 0.01) G(sink, 50, rot);
                        // ★ 块范围按"插入点 ± 半宽/半高"折进顶层包围盒：
                        //   INSERT 本体只是一个点，不折算的话 $EXTMIN/$EXTMAX 会漏掉元件，
                        //   CAD 打开后缩放范围（Zoom Extents）就把元件裁在视图外。
                        if (blockExtents.TryGetValue(name, out var ext) && (ext.HalfW > 0 || ext.HalfH > 0))
                        {
                            bounds.Add(p.Value.X - ext.HalfW, p.Value.Y - ext.HalfH);
                            bounds.Add(p.Value.X + ext.HalfW, p.Value.Y + ext.HalfH);
                        }
                        written++;
                        break;
                    }

                default:
                    {
                        // 其余一律按折线处理（前端导出的导线/轮廓都是 LwPolyline）
                        var verts = Vertices(e["vertices"]);
                        if (verts.Count < 2) { skipped++; continue; }
                        var closed = Bool(e["closed"]);

                        EmitHead(sink, "LWPOLYLINE", layer, color, ref handle);
                        G(sink, 90, verts.Count);
                        G(sink, 70, closed ? 1 : 0);
                        foreach (var v in verts)
                        {
                            G(sink, 10, v.X);
                            G(sink, 20, v.Y);
                            bounds.Add(v.X, v.Y);
                        }
                        written++;
                        break;
                    }
            }
        }
    }

    /// <summary>
    /// 量块内实体的相对偏移极值（半宽/半高）。块内坐标是相对 (0,0) 的，
    /// 圆要按半径扩到外接方框，否则靠边的圆在 Zoom Extents 时被裁掉。
    /// </summary>
    private static void AccumulateExtents(JsonNode? e, ref double hw, ref double hh)
    {
        if (e is not JsonObject o) return;
        var type = (o["type"]?.ToString() ?? string.Empty).Trim();

        if (string.Equals(type, "Circle", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "Arc", StringComparison.OrdinalIgnoreCase))
        {
            var c = Point(o["center"]);
            if (c is null) return;
            var r = Num(o["radius"]);
            hw = Math.Max(hw, Math.Abs(c.Value.X) + r);
            hh = Math.Max(hh, Math.Abs(c.Value.Y) + r);
            return;
        }

        foreach (var key in new[] { "vertices", "position", "start", "end", "location" })
        {
            if (o[key] is JsonArray arr && arr.Count >= 2 && arr[0] is not JsonArray)
            {
                var x = Math.Abs(Num(arr[0]));
                var y = Math.Abs(Num(arr[1]));
                hw = Math.Max(hw, x);
                hh = Math.Max(hh, y);
                continue;
            }
            if (o[key] is not JsonArray list) continue;
            foreach (var item in list)
            {
                if (item is not JsonArray pt || pt.Count < 2) continue;
                var x = Math.Abs(Num(pt[0]));
                var y = Math.Abs(Num(pt[1]));
                hw = Math.Max(hw, x);
                hh = Math.Max(hh, y);
            }
        }
    }

    /// <summary>
    /// 写实体公共头：类型 / 句柄 / AcDbEntity 标记 / 图层 / 颜色 / 具体子类标记。
    /// 句柄与子类标记是"标准 DXF"的必需项：缺句柄时部分 CAD  GUI 的
    /// 双击编辑（依赖 handle → entity 定位）会失效；缺 100 子类标记时
    /// 严格解析器会把后续组码判成"未知实体字段"而丢弃。
    /// </summary>
    private static void EmitHead(StringBuilder sb, string type, string layer, int color, ref int handle)
    {
        G(sb, 0, type);
        G(sb, 5, handle.ToString("X", CultureInfo.InvariantCulture));
        handle++;
        G(sb, 100, "AcDbEntity");
        G(sb, 8, Sanitize(layer));
        G(sb, 62, color);
        // DXF 类型 → AcDb 子类标记（LWPOLYLINE 与 POLYLINE 同为 AcDbPolyline）
        var subclass = type switch
        {
            "LINE" => "AcDbLine",
            "CIRCLE" => "AcDbCircle",
            "ARC" => "AcDbArc",
            "POINT" => "AcDbPoint",
            "TEXT" => "AcDbText",
            "INSERT" => "AcDbBlockReference",
            _ => "AcDbPolyline",
        };
        G(sb, 100, subclass);
    }

    /// <summary>写一个 DXF 组码行对（组码行 + 值行），行尾 CRLF</summary>
    private static void G(StringBuilder sb, int code, string value)
    {
        sb.Append(code.ToString(CultureInfo.InvariantCulture)).Append("\r\n")
          .Append(value).Append("\r\n");
    }

    private static void G(StringBuilder sb, int code, double value) => G(sb, code, Fmt(value));

    private static string Fmt(double v)
    {
        if (!IsFinite(v)) v = 0;
        // 去掉多余小数位，同时避免科学计数法（部分 DXF 解析器不认）
        var s = v.ToString("0.########", CultureInfo.InvariantCulture);
        return s == "-0" ? "0" : s;
    }

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    /// <summary>
    /// DXF 中值行不能含换行；顺带把制表符压成空格。
    /// ★ 不间断空格 \u00A0（EPLAN 导出数据里常见）也要归一：CAD 内置 txt 字体
    ///   没有这个字形，会渲染成方框（实测日志 "glyph U+00A0 not found in font 'txt'"）。
    /// </summary>
    private static string Sanitize(string s) =>
        (s ?? string.Empty)
            .Replace("\r", " ").Replace("\n", " ").Replace("\t", " ")
            .Replace('\u00A0', ' ')
            .Trim();

    private static double Num(JsonNode? n)
    {
        if (n is null) return 0;

        // JSON 布尔要先拦住：JsonValue.TryGetValue<double> 对 true/false 会失败，
        // 落到字符串分支又会解析出 0，导致 closed:true 被静默当成 false。
        try
        {
            if (n.AsValue().TryGetValue<bool>(out var b)) return b ? 1 : 0;
        }
        catch { /* 不是布尔就继续按数字解析 */ }

        try
        {
            if (n.AsValue().TryGetValue<double>(out var d)) return IsFinite(d) ? d : 0;
        }
        catch { /* 非数值节点走下面的字符串解析 */ }

        var text = n.ToString();
        if (bool.TryParse(text, out var pb)) return pb ? 1 : 0;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
               IsFinite(parsed)
            ? parsed
            : 0;
    }

    /// <summary>读取布尔值，兼容 true/false、"true"/"false"、1/0</summary>
    private static bool Bool(JsonNode? n)
    {
        if (n is null) return false;
        try
        {
            if (n.AsValue().TryGetValue<bool>(out var b)) return b;
        }
        catch { /* 继续尝试其它表示 */ }
        return Num(n) > 0.5;
    }

    /// <summary>读取 [x, y] 形式的点</summary>
    private static (double X, double Y)? Point(JsonNode? n)
    {
        if (n is JsonArray a && a.Count >= 2)
        {
            return (Num(a[0]), Num(a[1]));
        }
        if (n is JsonObject o && o.ContainsKey("x") && o.ContainsKey("y"))
        {
            return (Num(o["x"]), Num(o["y"]));
        }
        return null;
    }

    private static List<(double X, double Y)> Vertices(JsonNode? n)
    {
        var list = new List<(double X, double Y)>();
        if (n is not JsonArray arr) return list;
        foreach (var item in arr)
        {
            var p = Point(item);
            if (p is not null) list.Add(p.Value);
        }
        return list;
    }
}
