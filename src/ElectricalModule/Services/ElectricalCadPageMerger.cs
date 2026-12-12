using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace ElectricalModule.Services;

/// <summary>
/// 把同一个电气项目里多页图纸的前端几何（<c>window.exportCadEntities()</c> 的输出）
/// 合并成一份可整体导出的几何：按网格排布、每页加页眉标注、整体平移到正象限。
///
/// 为什么要合并而不是逐页导出多个文件：
///   · 用户要的是"按项目批量导出"——一个项目 = 一张总装 DWG，图纸检索/打印都更方便；
///   · 每页调用一次 <see cref="ElectricalCadExportService.ExportAsync"/> 就要起一次
///     CAD 内核进程，25 页项目会串行起 25 个进程，慢且容易句柄泄漏；
///   · 合并只做纯几何平移（每页在 bridge 里已经做过 Y 翻转与坐标归一），不碰内容。
/// </summary>
public static class ElectricalCadPageMerger
{
    /// <summary>一页待合并的图纸几何</summary>
    /// <param name="Title">图纸标题（页眉文字用）</param>
    /// <param name="PageNo">页号（1 起）</param>
    /// <param name="GeometryJson">该页 exportCadEntities() 的输出原文</param>
    public sealed record CadPage(string Title, int PageNo, string GeometryJson);

    public sealed record MergeResult(
        string GeometryJson,
        int PageCount,
        int EntityCount,
        int TextCount,
        int SkippedPages,
        double Width,
        double Height,
        int BlockCount);

    /// <summary>
    /// 合并多页几何。<paramref name="columns"/> 为网格列数，<paramref name="gap"/> 为页间距，
    /// <paramref name="margin"/> 为整体外边距。无法解析/没有图元的页会被跳过并计入
    /// <see cref="MergeResult.SkippedPages"/>（不抛异常，保证"大部分页能出图"）。
    /// </summary>
    public static MergeResult Merge(
        IReadOnlyList<CadPage> pages,
        int columns = 4,
        double gap = 120,
        double margin = 100)
    {
        if (pages == null || pages.Count == 0)
            throw new InvalidOperationException("没有待合并的图纸页。");

        columns = Math.Max(1, columns);
        gap = Math.Max(0, gap);

        // ---- 1. 逐页解析 + 量各自的包围盒 ----
        // ★ blocks 必须一并解析：元件在前端导出时是 BLOCK + INSERT（铁律 139），
        //   合并器丢掉 blocks = 批量导出后元件全部消失（图框/表格是散图元所以还在，
        //   用户看到的正是"元件全丢、表格线还在"）。
        var pageGeos = new List<(CadPage Page, JsonArray Entities, JsonArray Blocks, Bounds Bounds)>();
        var skippedPages = 0;

        foreach (var p in pages)
        {
            JsonArray? entities = null;
            JsonArray? blocks = null;
            try
            {
                var node = JsonNode.Parse(p.GeometryJson ?? "null");
                entities = node?["entities"] as JsonArray;
                blocks = node?["blocks"] as JsonArray;
            }
            catch
            {
                entities = null;   // 坏 JSON：跳过该页，不影响其它页
            }

            if (entities is null || entities.Count == 0) { skippedPages++; continue; }

            // 页包围盒要把"块的实际覆盖范围"算进去：INSERT 的 position 只是基点
            // （= 块包围盒中心），块从这点向四周伸展 half extent。不算的话网格间距
            // 会按"一个点"排，相邻页的元件互相压线。
            var b = BoundsOf(entities);
            if (!b.IsValid) { skippedPages++; continue; }
            b = ExpandByBlocks(b, entities, blocks);
            pageGeos.Add((p, entities, blocks ?? new JsonArray(), b));
        }

        if (pageGeos.Count == 0)
            throw new InvalidOperationException("所有页面都没有可导出的图元，无法合并导出。");

        var cellW = pageGeos.Max(x => x.Bounds.Width);
        var cellH = pageGeos.Max(x => x.Bounds.Height);

        // ---- 2. 网格排布 + 平移 + 页眉 ----
        var laid = new List<JsonNode>();
        var laidBlocks = new List<JsonNode>();          // ★ 合并后的块定义（块内实体不平移）
        var total = pageGeos.Count;
        var headerHeight = Math.Clamp(cellH * 0.024, 10, 18);

        for (var i = 0; i < pageGeos.Count; i++)
        {
            var (page, entities, blocks, b) = pageGeos[i];
            var col = i % columns;
            var row = i / columns;
            var baseX = col * (cellW + gap);
            var baseY = row * (cellH + gap);
            var dx = baseX - b.MinX;
            var dy = baseY - b.MinY;

            // ★ 块重命名：块名在前端按页内序号生成（ELEC_0001_QF0…），不同页的同类型
            //   元件块名相同，而同名块内文字（位号等随块走的文字）可能不同 ——
            //   直接合并会让后一页的 INSERT 引到前一页的块定义上。加页号保证全局唯一。
            var rename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var k = 0; k < blocks.Count; k++)
            {
                var blk = blocks[k];
                var oldName = blk?["name"]?.ToString() ?? string.Empty;
                if (string.IsNullOrEmpty(oldName)) continue;
                var newName = RenameBlock(oldName, page.PageNo, k + 1);
                rename[oldName] = newName;

                var cloned = blk.DeepClone();
                cloned!["name"] = newName;
                // 块内实体相对基点，随 INSERT 的平移在世界坐标里归位 —— 这里绝不能再平移。
                if (cloned["entities"] is not JsonArray) cloned["entities"] = new JsonArray();
                laidBlocks.Add(cloned);
            }

            foreach (var e in entities)
            {
                var moved = Translate(e, dx, dy);
                if (moved is null) continue;
                // INSERT 指到重命名后的块
                if (string.Equals(moved["type"]?.ToString(), "Insert", StringComparison.OrdinalIgnoreCase))
                {
                    var oldName = moved["name"]?.ToString() ?? string.Empty;
                    if (oldName.Length > 0 && rename.TryGetValue(oldName, out var newName))
                        moved["name"] = newName;
                }
                laid.Add(moved);
            }

            // 页眉：画在每页上方（CAD Y 轴向上，页顶之上即 y 更大）
            laid.Add(new JsonObject
            {
                ["type"] = "Text",
                ["layer"] = "OCS_TEXT",
                ["color"] = 7,
                ["value"] = $"{page.PageNo}/{total}  {page.Title}",
                ["position"] = new JsonArray(baseX, baseY + b.Height + headerHeight * 0.9),
                ["height"] = Math.Round(headerHeight, 2),
                ["rotation_deg"] = 0,
            });
        }

        // ---- 3. 整体平移到正象限（DXF 坐标不允许负值进 $EXTMIN 太远）----
        // 块定义是相对基点的坐标，整体平移只作用于顶层图元（含 INSERT）—— 块定义不动。
        var all = BoundsOf(laid);
        var gx = margin - all.MinX;
        var gy = margin - all.MinY;
        var final = new JsonArray();
        foreach (var e in laid)
        {
            var moved = Translate(e, gx, gy);
            if (moved != null) final.Add(moved);
        }

        var finalBounds = BoundsOf(final);
        var textCount = 0;
        foreach (var n in final)
        {
            if (string.Equals(n?["type"]?.ToString(), "Text", StringComparison.OrdinalIgnoreCase))
                textCount++;
        }

        var geometryJson = new JsonObject
        {
            ["entities"] = final,
            // ★ 块定义原样随几何下发给导出服务；丢了它们，CAD 里就只剩 INSERT 空引用。
            ["blocks"] = new JsonArray(laidBlocks.Select(b => (JsonNode?)b).ToArray()),
            ["bounds"] = new JsonObject
            {
                ["minX"] = finalBounds.MinX,
                ["minY"] = finalBounds.MinY,
                ["maxX"] = finalBounds.MaxX,
                ["maxY"] = finalBounds.MaxY,
            },
        }.ToJsonString();

        return new MergeResult(
            geometryJson, pageGeos.Count, final.Count, textCount, skippedPages,
            finalBounds.Width, finalBounds.Height, laidBlocks.Count);
    }

    // ---------------------------------------------------------------- 内部

    private readonly record struct Bounds(double MinX, double MinY, double MaxX, double MaxY)
    {
        public bool IsValid =>
            double.IsFinite(MinX) && double.IsFinite(MinY) &&
            double.IsFinite(MaxX) && double.IsFinite(MaxY);
        public double Width => MaxX - MinX;
        public double Height => MaxY - MinY;
    }

    /// <summary>读一个点坐标（兼容 [x,y] 数组与 {x,y} 对象两种表示）</summary>
    private static (double X, double Y)? Point(JsonNode? n)
    {
        if (n is JsonArray a && a.Count >= 2)
        {
            return (Num(a[0]), Num(a[1]));
        }
        if (n is JsonObject o && o["x"] is not null && o["y"] is not null)
        {
            return (Num(o["x"]), Num(o["y"]));
        }
        return null;
    }

    private static double Num(JsonNode? n)
    {
        if (n is null) return 0;
        if (n is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return double.IsFinite(d) ? d : 0;
        }
        return double.TryParse(n.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) &&
               double.IsFinite(p)
            ? p
            : 0;
    }

    /// <summary>一个图元覆盖到的代表点（圆要把半径算进去，否则贴边大圆会被裁掉）</summary>
    private static void Accumulate(JsonNode? e, ref double minX, ref double minY, ref double maxX, ref double maxY)
    {
        if (e is not JsonObject o) return;
        var type = (o["type"]?.ToString() ?? string.Empty).Trim();

        if (string.Equals(type, "Circle", StringComparison.OrdinalIgnoreCase))
        {
            var c = Point(o["center"]);
            var r = Num(o["radius"]);
            if (c is null) return;
            if (c.Value.X - r < minX) minX = c.Value.X - r;
            if (c.Value.Y - r < minY) minY = c.Value.Y - r;
            if (c.Value.X + r > maxX) maxX = c.Value.X + r;
            if (c.Value.Y + r > maxY) maxY = c.Value.Y + r;
            return;
        }

        if (o["vertices"] is JsonArray verts)
        {
            foreach (var v in verts)
            {
                var p = Point(v);
                if (p is null) continue;
                if (p.Value.X < minX) minX = p.Value.X;
                if (p.Value.Y < minY) minY = p.Value.Y;
                if (p.Value.X > maxX) maxX = p.Value.X;
                if (p.Value.Y > maxY) maxY = p.Value.Y;
            }
            return;
        }

        foreach (var key in new[] { "position", "start", "end", "location" })
        {
            var p = Point(o[key]);
            if (p is null) continue;
            if (p.Value.X < minX) minX = p.Value.X;
            if (p.Value.Y < minY) minY = p.Value.Y;
            if (p.Value.X > maxX) maxX = p.Value.X;
            if (p.Value.Y > maxY) maxY = p.Value.Y;
        }
    }

    private static Bounds BoundsOf(IEnumerable<JsonNode?> entities)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var e in entities)
        {
            Accumulate(e, ref minX, ref minY, ref maxX, ref maxY);
        }
        if (double.IsInfinity(minX) || double.IsInfinity(minY) ||
            double.IsInfinity(maxX) || double.IsInfinity(maxY))
        {
            return new Bounds(0, 0, 0, 0);
        }
        return new Bounds(minX, minY, maxX, maxY);
    }

    /// <summary>把图元平移 (dx,dy)。Arc 的角度不受平移影响，Text 的旋转角同理。</summary>
    private static JsonNode? Translate(JsonNode? entity, double dx, double dy)
    {
        if (entity is not JsonObject src) return null;
        var type = (src["type"]?.ToString() ?? string.Empty).Trim();
        var dst = (JsonObject)src.DeepClone();

        if (string.Equals(type, "Circle", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "Arc", StringComparison.OrdinalIgnoreCase))
        {
            var c = Point(src["center"]);
            if (c is not null) dst["center"] = Pt(c.Value.X + dx, c.Value.Y + dy);
        }
        else if (string.Equals(type, "Text", StringComparison.OrdinalIgnoreCase))
        {
            var p = Point(src["position"]);
            if (p is not null) dst["position"] = Pt(p.Value.X + dx, p.Value.Y + dy);
        }
        else if (string.Equals(type, "Line", StringComparison.OrdinalIgnoreCase))
        {
            var s = Point(src["start"]);
            var e = Point(src["end"]);
            if (s is not null) dst["start"] = Pt(s.Value.X + dx, s.Value.Y + dy);
            if (e is not null) dst["end"] = Pt(e.Value.X + dx, e.Value.Y + dy);
        }
        else if (string.Equals(type, "Point", StringComparison.OrdinalIgnoreCase))
        {
            var l = Point(src["location"]) ?? Point(src["position"]);
            if (l is not null) dst["location"] = Pt(l.Value.X + dx, l.Value.Y + dy);
        }
        else if (string.Equals(type, "Insert", StringComparison.OrdinalIgnoreCase))
        {
            // ★ 块引用的插入点必须随页平移；块内实体是相对基点的坐标，不能动。
            var p = Point(src["position"]);
            if (p is not null) dst["position"] = Pt(p.Value.X + dx, p.Value.Y + dy);
        }

        if (src["vertices"] is JsonArray verts && dst["vertices"] is JsonArray dstVerts)
        {
            for (var i = 0; i < verts.Count && i < dstVerts.Count; i++)
            {
                var p = Point(verts[i]);
                if (p is not null) dstVerts[i] = Pt(p.Value.X + dx, p.Value.Y + dy);
            }
        }

        return dst;
    }

    /// <summary>
    /// 把页内块名改成跨页唯一名：ELEC_0001_QF0 → ELEC_P3_0001_QF0（P3 = 第 3 页）。
    /// 只动前缀，保留原序号与元件标签，CAD 块列表里仍能认出是什么元件。
    /// </summary>
    private static string RenameBlock(string oldName, int pageNo, int seqInPage)
    {
        var body = oldName.StartsWith("ELEC_", StringComparison.OrdinalIgnoreCase)
            ? oldName.Substring(5)
            : oldName;
        // 兜底清理：块名只允许 ASCII 字母数字下划线连字符（DXF 块名的安全子集）
        var safe = new string(body.Select(c =>
            char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray());
        return $"ELEC_P{pageNo}_{seqInPage}_{safe}";
    }

    /// <summary>
    /// 把块的覆盖范围折进页包围盒：INSERT 的 position 只是块包围盒中心，
    /// 块会从这点向四周伸展"块内实体相对基点的最大偏移"。不算的话，元件多的页
    /// 会在网格排布时与相邻页的元件互相压线。
    /// </summary>
    private static Bounds ExpandByBlocks(Bounds b, JsonArray entities, JsonArray? blocks)
    {
        if (blocks is null || blocks.Count == 0) return b;

        // 块名 → 半宽/半高（块内实体相对 (0,0) 的最大偏移）。
        // ★ 前端已把块内实体平移成相对坐标（减去基点），base 字段存的是页面世界坐标
        //   （= INSERT 插入点）—— 这里绝不能再拿 base 去减一遍，否则半宽会被
        //   撑到几百，页包围盒虚胀、网格排布稀疏一塌糊涂。
        var half = new Dictionary<string, (double Hw, double Hh)>(StringComparer.OrdinalIgnoreCase);
        foreach (var blk in blocks)
        {
            var name = blk?["name"]?.ToString() ?? string.Empty;
            if (name.Length == 0 || blk!["entities"] is not JsonArray ents) continue;
            double hw = 0, hh = 0;
            foreach (var e in ents)
            {
                foreach (var pt in PointsOf(e))
                {
                    hw = Math.Max(hw, Math.Abs(pt.X));
                    hh = Math.Max(hh, Math.Abs(pt.Y));
                }
            }
            if (hw > 0 || hh > 0) half[name] = (hw, hh);
        }
        if (half.Count == 0) return b;

        var minX = b.MinX; var minY = b.MinY; var maxX = b.MaxX; var maxY = b.MaxY;
        foreach (var e in entities)
        {
            if (e is not JsonObject o) continue;
            if (!string.Equals(o["type"]?.ToString(), "Insert", StringComparison.OrdinalIgnoreCase)) continue;
            var name = o["name"]?.ToString() ?? string.Empty;
            if (!half.TryGetValue(name, out var ext)) continue;
            var p = Point(o["position"]);
            if (p is null) continue;
            minX = Math.Min(minX, p.Value.X - ext.Hw);
            minY = Math.Min(minY, p.Value.Y - ext.Hh);
            maxX = Math.Max(maxX, p.Value.X + ext.Hw);
            maxY = Math.Max(maxY, p.Value.Y + ext.Hh);
        }
        return new Bounds(minX, minY, maxX, maxY);
    }

    /// <summary>枚举一个图元的全部代表点（圆按半径扩展到外接方框）。</summary>
    private static IEnumerable<(double X, double Y)> PointsOf(JsonNode? e)
    {
        if (e is not JsonObject o) yield break;
        var type = (o["type"]?.ToString() ?? string.Empty).Trim();

        if (string.Equals(type, "Circle", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "Arc", StringComparison.OrdinalIgnoreCase))
        {
            var c = Point(o["center"]);
            if (c is not null)
            {
                var r = Num(o["radius"]);
                yield return (c.Value.X - r, c.Value.Y - r);
                yield return (c.Value.X + r, c.Value.Y + r);
            }
            yield break;
        }

        if (o["vertices"] is JsonArray verts)
        {
            foreach (var v in verts)
            {
                var p = Point(v);
                if (p is not null) yield return p.Value;
            }
            yield break;
        }

        foreach (var key in new[] { "position", "start", "end", "location" })
        {
            var p = Point(o[key]);
            if (p is not null) yield return p.Value;
        }
    }

    private static JsonArray Pt(double x, double y) =>
        new(Math.Round(x, 4), Math.Round(y, 4));
}
