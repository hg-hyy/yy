using System.Text.Json;
using Core.Models;

namespace ElectricalModule.Services;

/// <summary>
/// OpenCADStudio 实体 JSON → 元件模板（ComponentTemplate）。
/// 从 ElectricalDesignViewModel 抽出——应用内导入命令与 tools/cad-import-cli
/// 离线测试走同一份代码，保证测试验的就是生产路径。
/// 约定（与服务端 entities detail=full 输出对应）：
///   - type: Line / Circle / LwPolyline / Text / MText / Point …
///   - bounds:{min:[x,y],max:[x,y]}；Line:start/end；Circle:center/radius；
///     LwPolyline:vertices[[x,y]…]/closed；Text/MText:text|value；
///     Point:location|center|position
///   - CAD Y 轴向上、SVG Y 轴向下 → 归一化到 (0,0) 并翻转 Y
///
/// 线宽策略（2026-10-15 修复"导入元件线宽太粗看不见细节"）：
///   stroke-width 按图纸自身几何特征尺度的中位数自适应（≈细节的 30%），
///   不再使用固定值 1.5——后者在 17777 单位的柜门布置图上比典型线段还粗，
///   细节全部糊成色块。前端 svgStringToJsonMarkup 对 stroke-width 原样透传。
///
/// 文字策略（2026-10-15 修复"文字丢失"）：
///   Text/MText 渲染为 SVG &lt;text&gt;（多行拆 tspan），字体走 Web 安全栈
///   （Arial + 中文回退），不引用 CAD 字体名（用户机器未必有 YouYuan 等）。
///   不可见图元与 Defpoints 图层跳过；无文字字段的图纸不受影响。
///
/// 归一化外框口径（2026-10-15 修复"图特别小、只占节点框 1/3"）：
///   外框（k=320/外框、strokeWidth 两档、字号保底判定）只统计会被渲染的
///   图元（IsRenderableEntity）。不渲染图元的 bounds 一旦计入，外框被撑大、
///   k 偏小，可见内容等比缩小——ST30 的 39 个直径 ~1400 的框外椭圆即把
///   外框从 597×420 撑到 1778×1930。
///   已知边界：Spline/Ellipse/Arc/Hatch 暂不渲染（约 28% 图元），其 bounds
///   同样不计入外框；需要曲线细节时应补齐渲染而非改外框口径。
/// </summary>
public static class CadComponentConverter
{
    /// <summary>
    /// 图元是否会被第二遍真正渲染。归一化包围盒（k=320/外框）、线宽采样、
    /// 字号保底统计必须与第二遍 switch 保持同一口径，否则不渲染图元的 bounds
    /// 会把外框撑大、可见内容被同位缩小：
    ///   · 不可见图元 / Defpoints 图层；
    ///   · 未支持类型（Spline/Ellipse/Arc/Hatch —— ST30 的 1400 Spline +
    ///     174 Ellipse 就占 28% 图元，其中 39 个直径 ~1400 的椭圆在图框外，
    ///     把外框从 597×420 撑到 1778×1930，可见内容缩成节点框的 1/3）。
    /// 端子/属性识别不走本过滤（Point 图元不渲染，但端子要认）。
    /// </summary>
    private static bool IsRenderableEntity(JsonElement e, string type)
    {
        // 类型口径与第二遍 switch 逐一对应（大小写敏感，引擎返回规范类型名）
        if (type != "Line" && type != "Circle" && type != "LwPolyline"
            && type != "Text" && type != "MText")
            return false;

        var layer = e.TryGetProperty("layer", out var l) ? l.GetString() ?? "" : "";
        bool invisible = e.TryGetProperty("properties", out var pe) && pe.TryGetProperty("common", out var pc)
            && pc.TryGetProperty("invisible", out var iv) && iv.ValueKind == JsonValueKind.True;
        if (invisible || layer.Equals("Defpoints", StringComparison.OrdinalIgnoreCase)) return false;

        // 文字还要有内容且有位置，否则第二遍会 break——bounds 同样不进外框
        if (type == "Text" || type == "MText")
        {
            var txt = e.TryGetProperty("text", out var t) ? t.GetString()
                    : e.TryGetProperty("value", out var v) ? v.GetString() : null;
            if (string.IsNullOrWhiteSpace(txt)) return false;
            if (!((e.TryGetProperty("alignment_point", out var apEl) && TryReadPoint(apEl, out _, out _))
                || (e.TryGetProperty("insertion_point", out var ipEl) && TryReadPoint(ipEl, out _, out _))
                || (e.TryGetProperty("position", out var psEl) && TryReadPoint(psEl, out _, out _))))
                return false;
        }
        return true;
    }

    public static ComponentTemplate Convert(JsonElement entities, string componentName)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        var ports = new List<PortDef>();
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var svgShapes = new List<string>();

        // 几何特征长度采样：用于推导自适应线宽（见下方 strokeWidth 计算）。
        // 只用"自身尺度"参与统计——Line 取线段长、LwPolyline 取各分段长、
        // Circle 取半径。整幅外框尺寸刻意不入样：否则大图纸(如 17777 的柜门布置图)
        // 会把中位数抬到与外框同量级，失去"细节尺度"的含义。
        var featureLengths = new List<double>();

        int pinIndex = 1;

        // 第一遍：计算整体包围盒并收集端子/属性
        foreach (var e in entities.EnumerateArray())
        {
            var type = e.GetProperty("type").GetString() ?? "";
            var layer = e.TryGetProperty("layer", out var lyr) ? lyr.GetString() ?? "" : "";

            // ★ 外框只统计"会被渲染"的图元（2026-10-15 修复 ST30 内容缩成 1/3）：
            //   k=320/外框 与 strokeWidth 两档都以它为准。不渲染图元（不可见 /
            //   Defpoints / 未支持类型）的 bounds 一旦计入，外框被撑大、k 偏小，
            //   可见内容跟着等比缩小——ST30 图框只占节点框 1/3 即为此因。
            //   端子/属性识别不受影响：Point 图元不渲染但端子要认，故不过滤。
            bool renderable = IsRenderableEntity(e, type);

            // 1. 尝试从 bounds 获取范围（仅可渲染图元参与外框）
            if (renderable && e.TryGetProperty("bounds", out var bounds) && bounds.ValueKind == JsonValueKind.Object)
            {
                var bMin = bounds.GetProperty("min");
                var bMax = bounds.GetProperty("max");
                minX = Math.Min(minX, bMin[0].GetDouble());
                minY = Math.Min(minY, bMin[1].GetDouble());
                maxX = Math.Max(maxX, bMax[0].GetDouble());
                maxY = Math.Max(maxY, bMax[1].GetDouble());
            }

            // 2. 识别端子 (Port / Pin)：通常位于 PIN/PORT 图层，或特定的点图元
            bool isPinLayer = layer.Contains("PIN", StringComparison.OrdinalIgnoreCase) ||
                              layer.Contains("PORT", StringComparison.OrdinalIgnoreCase);

            if (isPinLayer || type.Equals("Point", StringComparison.OrdinalIgnoreCase))
            {
                double px = 0, py = 0;
                if (e.TryGetProperty("location", out var loc)) { px = loc[0].GetDouble(); py = loc[1].GetDouble(); }
                else if (e.TryGetProperty("center", out var cen)) { px = cen[0].GetDouble(); py = cen[1].GetDouble(); }
                else if (e.TryGetProperty("position", out var pos)) { px = pos[0].GetDouble(); py = pos[1].GetDouble(); }

                ports.Add(new PortDef
                {
                    Id = $"P{pinIndex++}",
                    X = px,
                    Y = py
                });
            }

            // 3. 识别文字与属性 (Text / MText)（不可见文字不取属性）
            if (renderable && (type.Equals("Text", StringComparison.OrdinalIgnoreCase) || type.Equals("MText", StringComparison.OrdinalIgnoreCase)))
            {
                var text = e.TryGetProperty("text", out var t) ? t.GetString() :
                          (e.TryGetProperty("value", out var v) ? v.GetString() : null);

                if (!string.IsNullOrWhiteSpace(text) && text.Contains('='))
                {
                    var parts = text.Split('=', 2);
                    attributes[parts[0].Trim()] = parts[1].Trim();
                }
            }

            // 4. 几何特征长度采样（自适应线宽用；bounds 缺失时也能从原始几何拿到）
            //    仅可渲染图元：不可见线的线段长不应参与中位数统计
            if (renderable && type.Equals("Line", StringComparison.OrdinalIgnoreCase) &&
                e.TryGetProperty("start", out var ls) && e.TryGetProperty("end", out var le))
            {
                featureLengths.Add(Math.Sqrt(
                    Math.Pow(le[0].GetDouble() - ls[0].GetDouble(), 2) +
                    Math.Pow(le[1].GetDouble() - ls[1].GetDouble(), 2)));
            }
            else if (type.Equals("Circle", StringComparison.OrdinalIgnoreCase) &&
                     e.TryGetProperty("radius", out var cr))
            {
                featureLengths.Add(cr.GetDouble());
            }
            else if (type.Equals("LwPolyline", StringComparison.OrdinalIgnoreCase) &&
                     e.TryGetProperty("vertices", out var vs) && vs.ValueKind == JsonValueKind.Array)
            {
                var vsList = new List<double[]>();
                foreach (var v in vs.EnumerateArray())
                {
                    if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() >= 2)
                        vsList.Add(new[] { v[0].GetDouble(), v[1].GetDouble() });
                }
                for (int i = 1; i < vsList.Count; i++)
                {
                    featureLengths.Add(Math.Sqrt(
                        Math.Pow(vsList[i][0] - vsList[i - 1][0], 2) +
                        Math.Pow(vsList[i][1] - vsList[i - 1][1], 2)));
                }
            }
        }

        // 防止全空或者点图元导致除以零
        if (minX == double.MaxValue || maxX == double.MinValue)
        {
            minX = 0; minY = 0; maxX = 100; maxY = 100;
        }

        double width = Math.Max(10, Math.Round(maxX - minX, 2));
        double height = Math.Max(10, Math.Round(maxY - minY, 2));

        // ── 自适应线宽 ────────────────────────────────────────────────
        // 历史缺陷：stroke-width 固定 1.5，与图纸自身尺度完全脱节。
        //   实测 1200.dwg（9080×17777）：线段长中位数仅 0.65，图纸自标线宽 0.09mm，
        //   1.5 的描边比典型线段还长 2.3 倍 → 细节全部糊成蓝块，"看不清细节"。
        // 规则：线宽取几何特征长度中位数的 30%（约为最短可见细节的 1/3，
        //   既有足够对比度又不并线），再按外框尺寸 clamp：
        //   · 下限 外框×0.00001（超大图纸防止细到不可见）
        //   · 上限 外框×0.0004（超大图纸防止比例失衡）
        // 无几何采样（纯点图元）时退化为 外框×0.001。
        double strokeWidth;
        double bboxDim = Math.Max(width, height);
        if (featureLengths.Count > 0)
        {
            featureLengths.Sort();
            double median = featureLengths[featureLengths.Count / 2];
            strokeWidth = Math.Clamp(median * 0.3, bboxDim * 0.00001, bboxDim * 0.0004);
        }
        else
        {
            strokeWidth = bboxDim * 0.001;
        }
        strokeWidth = Math.Round(strokeWidth, 3);

        // ── 尺寸归一化（2026-10-15 修复"比例不正确/放大1000倍才看得清"）──────
        // 历史缺陷：模板 Width/Height 直接用 CAD 单位当像素（ST30.dxf 是
        // 1778×1930 的巨型节点，比内置电机大 30 倍），用户只能把节点拖小，
        // 内部图元随 contentGroup 等比缩小 → 细节和文字全部缩没。
        // 归一化目标：长边统一到 320px（内置符号 60-120px 量级，CAD 模块取
        // 上限以容纳端子密度）。k 同时作用于坐标/半径/折线/线宽/字号/端子，
        // 节点框与内部几何严格一致（嵌套 svg 已在 7.bridge.js 展平，内部
        // 尺度从此由节点框决定，不再适配浏览器画布大小）。
        double k = 320.0 / bboxDim;

        // 线宽分两档：
        //   · 细节图元（线长 < 外框 2%）：等比 strokeWidth×k，保住 CAD 细节比例
        //     （炸开文字的字符笔画通常只有 0.1-0.5 单位，线宽一保底就糊成团）；
        //   · 主结构图元（线长 ≥ 外框 2%，如设备外壳/图框）：max(等比, 0.35px)，
        //     保证 100% 缩放下符号剪影可见（对齐内置符号 0.5 的视觉重量）。
        double swFine = Math.Round(strokeWidth * k, 4);
        double swStruct = Math.Max(swFine, 0.35);
        double structThreshold = bboxDim * 0.02;

        // 稀疏图纸（真文字 ≤60 条，元件型图纸）字号保底 3.5px，100% 缩放可读；
        // 密集图纸（如整幅柜门布置图 2933 条标注）不保底——否则标签互相叠成一团。
        int textEntityCount = 0;
        foreach (var e2 in entities.EnumerateArray())
        {
            var t2 = e2.GetProperty("type").GetString() ?? "";
            if (!IsRenderableEntity(e2, t2)) continue;
            if (t2.Equals("Text", StringComparison.OrdinalIgnoreCase) || t2.Equals("MText", StringComparison.OrdinalIgnoreCase))
                textEntityCount++;
        }
        double minFontNorm = textEntityCount <= 60 ? 3.5 : 0;

        // 第二遍：坐标归一化到 (0,0) 并构建 SVG 标记（CAD 的 Y 轴通常向上，SVG 的 Y 轴向下）
        foreach (var e in entities.EnumerateArray())
        {
            var type = e.GetProperty("type").GetString() ?? "";

            // 不可见图元 / Defpoints 图层 / 未支持类型一律跳过（与第一遍外框口径一致）
            if (!IsRenderableEntity(e, type)) continue;

            switch (type)
            {
                case "Line":
                    var s = e.GetProperty("start");
                    var end = e.GetProperty("end");
                    double x1 = (s[0].GetDouble() - minX) * k;
                    double y1 = (maxY - s[1].GetDouble()) * k; // 翻转 Y
                    double x2 = (end[0].GetDouble() - minX) * k;
                    double y2 = (maxY - end[1].GetDouble()) * k;
                    double lineLen = Math.Sqrt(Math.Pow(end[0].GetDouble() - s[0].GetDouble(), 2) +
                                               Math.Pow(end[1].GetDouble() - s[1].GetDouble(), 2));
                    string lineSw = lineLen >= structThreshold ? Sw(swStruct) : Sw(swFine);
                    svgShapes.Add($"<line x1=\"{x1:F2}\" y1=\"{y1:F2}\" x2=\"{x2:F2}\" y2=\"{y2:F2}\" stroke=\"currentColor\" stroke-width=\"{lineSw}\" />");
                    break;

                case "Circle":
                    var c = e.GetProperty("center");
                    double cx = (c[0].GetDouble() - minX) * k;
                    double cy = (maxY - c[1].GetDouble()) * k;
                    double r = e.GetProperty("radius").GetDouble() * k;
                    string circleSw = e.GetProperty("radius").GetDouble() * 2 >= structThreshold ? Sw(swStruct) : Sw(swFine);
                    svgShapes.Add($"<circle cx=\"{cx:F2}\" cy=\"{cy:F2}\" r=\"{r:F2}\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"{circleSw}\" />");
                    break;

                case "LwPolyline":
                    if (e.TryGetProperty("vertices", out var verts))
                    {
                        var pts = new List<string>();
                        double pMinX = double.MaxValue, pMinY = double.MaxValue, pMaxX = double.MinValue, pMaxY = double.MinValue;
                        foreach (var v in verts.EnumerateArray())
                        {
                            double vx = (v[0].GetDouble() - minX) * k;
                            double vy = (maxY - v[1].GetDouble()) * k;
                            pts.Add($"{vx:F2},{vy:F2}");
                            pMinX = Math.Min(pMinX, vx); pMaxX = Math.Max(pMaxX, vx);
                            pMinY = Math.Min(pMinY, vy); pMaxY = Math.Max(pMaxY, vy);
                        }
                        // 折线整体尺度用 CAD 原坐标对角线（归一化后除以 k 还原）与阈值比较
                        double diag = Math.Sqrt(Math.Pow(pMaxX - pMinX, 2) + Math.Pow(pMaxY - pMinY, 2)) / k;
                        bool closed = e.TryGetProperty("closed", out var cl) && cl.GetBoolean();
                        var tag = closed ? "polygon" : "polyline";
                        string polySw = diag >= structThreshold ? Sw(swStruct) : Sw(swFine);
                        svgShapes.Add($"<{tag} points=\"{string.Join(" ", pts)}\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"{polySw}\" />");
                    }
                    break;

                case "Text":
                case "MText":
                    {
                        // ── 文字渲染（2026-10-15 修复"文字丢失"）──────────────────
                        // 历史缺陷：switch 只处理 Line/Circle/LwPolyline，Text/MText
                        // 被整体丢弃——1200.dwg 有 2933 个文字图元（标题栏/设备标签），
                        // 导入后全部消失。引擎 detail=full 已返回渲染所需的全套字段：
                        //   text / height / insertion_point|position / rotation /
                        //   horizontal_alignment+vertical_alignment（Text）、
                        //   attachment_point（MText，如 TopLeft/BottomCenter）。
                        // 字体刻意用 Web 安全栈（Arial + 中文回退）：CAD 字体名
                        //   （YouYuan/Microsoft YaHei/ARR…）在用户机器上未必存在，
                        //   引用它只会引入 tofu 方框；中文回退链保证中西文都渲染。
                        var rawText = e.TryGetProperty("text", out var txv) ? txv.GetString()
                                    : e.TryGetProperty("value", out var tvv) ? tvv.GetString() : null;

                        // 不可见图元 / 定义点图层已在循环入口统一跳过（IsRenderableEntity）

                        if (string.IsNullOrWhiteSpace(rawText)) break;

                        // 位置：Text 非左对齐时锚点是 alignment_point；否则 insertion_point。
                        double tx = 0, ty = 0;
                        bool hasPos = false;
                        if (e.TryGetProperty("alignment_point", out var apEl) && TryReadPoint(apEl, out tx, out ty)) hasPos = true;
                        else if (e.TryGetProperty("insertion_point", out var ipEl) && TryReadPoint(ipEl, out tx, out ty)) hasPos = true;
                        else if (e.TryGetProperty("position", out var psEl) && TryReadPoint(psEl, out tx, out ty)) hasPos = true;
                        if (!hasPos) break;

                        // 字号：CAD 字高 × k；稀疏元件型图纸保底 3.5 归一化单位（≈3.5px）
                        double fsRaw = e.TryGetProperty("height", out var fh) && fh.ValueKind == JsonValueKind.Number && fh.GetDouble() > 0
                            ? fh.GetDouble()
                            : Math.Max(1, Math.Round(bboxDim * 0.01, 2));
                        double fs = Math.Max(fsRaw * k, minFontNorm);

                        // 旋转：CAD 逆时针（Y 轴向上）→ SVG 顺时针（Y 轴向下）需取负角。
                        // 引擎 rotation 单位未文档化：|值| > 2π 只可能是角度，直接用；
                        // 其余按弧度换算成角度（|值| ≤ 2π 是弧度值的合法范围）。
                        double rotRaw = e.TryGetProperty("rotation", out var rv) && rv.ValueKind == JsonValueKind.Number ? rv.GetDouble() : 0;
                        double rotDeg = Math.Abs(rotRaw) > Math.PI * 2 ? rotRaw : rotRaw * 180.0 / Math.PI;

                        // 对齐：Text 用 horizontal/vertical_alignment；MText 用 attachment_point
                        string hAlign = "Left", vAlign = "Baseline";
                        if (e.TryGetProperty("properties", out var tp))
                        {
                            if (tp.TryGetProperty("attachment_point", out var apx) && apx.ValueKind == JsonValueKind.String)
                            {
                                var attachStr = apx.GetString() ?? "BottomLeft";
                                vAlign = attachStr.StartsWith("Top", StringComparison.OrdinalIgnoreCase) ? "Top"
                                       : attachStr.StartsWith("Middle", StringComparison.OrdinalIgnoreCase) ? "Middle" : "Bottom";
                                hAlign = attachStr.EndsWith("Left", StringComparison.OrdinalIgnoreCase) ? "Left"
                                       : attachStr.EndsWith("Right", StringComparison.OrdinalIgnoreCase) ? "Right" : "Center";
                            }
                            else
                            {
                                if (tp.TryGetProperty("horizontal_alignment", out var ha) && ha.ValueKind == JsonValueKind.String)
                                    hAlign = ha.GetString() ?? "Left";
                                if (tp.TryGetProperty("vertical_alignment", out var va) && va.ValueKind == JsonValueKind.String)
                                    vAlign = va.GetString() ?? "Baseline";
                            }
                        }

                        string anchor = hAlign switch
                        {
                            "Center" or "Middle" => "middle",
                            "Right" => "end",
                            _ => "start"
                        };
                        string baseline = vAlign switch
                        {
                            "Top" => "text-before-edge",
                            "Middle" => "central",
                            "Bottom" => "text-after-edge",
                            _ => "alphabetic"
                        };

                        // 多行（MText 的 text 字段含 \n；容错 "\P"）。
                        // 空行保留：CAD 里空行是真实的垂直间距，滤掉会压缩多段文字。
                        var lines = rawText
                            .Replace("\\P", "\n")
                            .Split('\n')
                            .Select(l => l.TrimEnd('\r'))
                            .ToArray();
                        if (lines.All(l => l.Trim().Length == 0)) break;

                        double sx = (tx - minX) * k;
                        double sy = (maxY - ty) * k;
                        // SVG 的 rotate 为正角度时顺时针，与 CAD 逆时针相反 → 取负
                        string rotAttr = Math.Abs(rotDeg) > 0.01
                            ? $" transform=\"rotate({(-rotDeg).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} {sx.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} {sy.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)})\""
                            : "";
                        string fsAttr = fs.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

                        if (lines.Length == 1)
                        {
                            svgShapes.Add($"<text x=\"{sx:0.##}\" y=\"{sy:0.##}\" font-size=\"{fsAttr}\" font-family=\"Arial, 'Microsoft YaHei', 'PingFang SC', 'Noto Sans CJK SC', sans-serif\" fill=\"currentColor\" text-anchor=\"{anchor}\" dominant-baseline=\"{baseline}\"{rotAttr}>{EscapeXmlText(lines[0])}</text>");
                        }
                        else
                        {
                            // 首行作为 textContent，后续行用 tspan（x 与锚点一致，dy 步行距）
                            var sb = new System.Text.StringBuilder();
                            sb.Append($"<text x=\"{sx:0.##}\" y=\"{sy:0.##}\" font-size=\"{fsAttr}\" font-family=\"Arial, 'Microsoft YaHei', 'PingFang SC', 'Noto Sans CJK SC', sans-serif\" fill=\"currentColor\" text-anchor=\"{anchor}\" dominant-baseline=\"{baseline}\"{rotAttr}>");
                            sb.Append(EscapeXmlText(lines[0]));
                            string dy = (fs * 1.2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
                            for (int li = 1; li < lines.Length; li++)
                            {
                                sb.Append($"<tspan x=\"{sx:0.##}\" dy=\"{dy}\" fill=\"currentColor\">{EscapeXmlText(lines[li])}</tspan>");
                            }
                            sb.Append("</text>");
                            svgShapes.Add(sb.ToString());
                        }
                    }
                    break;
            }
        }

        // 纠正端子坐标（相对偏移 + Y 翻转 + 归一化缩放，与 SVG 图元同一坐标系）
        double normWidth = Math.Round(width * k, 2);
        double normHeight = Math.Round(height * k, 2);
        foreach (var p in ports)
        {
            double relX = Math.Round((p.X - minX) * k, 2);
            double relY = Math.Round((maxY - p.Y) * k, 2);
            p.X = relX;
            p.Y = relY;
            p.Group = InferGroup(relX, relY, normWidth, normHeight);
        }

        var svgContent = string.Join("\n  ", svgShapes);
        var fullSvg = $"<svg viewBox=\"0 0 {normWidth} {normHeight}\" xmlns=\"http://www.w3.org/2000/svg\">\n  {svgContent}\n</svg>";

        return new ComponentTemplate
        {
            Name = componentName,
            Category = "自定义",
            Width = normWidth,
            Height = normHeight,
            SvgMarkup = fullSvg,
            Ports = ports,
            Attributes = attributes,
            IsBuiltIn = false
        };
    }

    /// <summary>按元件包围盒边缘距离判断引脚归属方向（连线路由分组用）。</summary>
    public static string InferGroup(double x, double y, double w, double h)
    {
        double distTop = y, distBottom = h - y, distLeft = x, distRight = w - x;
        double min = Math.Min(Math.Min(distTop, distBottom), Math.Min(distLeft, distRight));
        if (min == distTop) return "top";
        if (min == distBottom) return "bottom";
        if (min == distLeft) return "left";
        return "right";
    }

    /// <summary>从 JSON 数组 [x,y(,z)] 读二维点。</summary>
    private static bool TryReadPoint(JsonElement el, out double x, out double y)
    {
        x = 0; y = 0;
        if (el.ValueKind != JsonValueKind.Array || el.GetArrayLength() < 2) return false;
        if (el[0].ValueKind != JsonValueKind.Number || el[1].ValueKind != JsonValueKind.Number) return false;
        x = el[0].GetDouble();
        y = el[1].GetDouble();
        return true;
    }

    /// <summary>线宽数值 → SVG 属性值（不变文化，最多 4 位小数）。</summary>
    private static string Sw(double v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>XML 文本节点转义（CAD 文字可能含 &amp; &lt; &gt; 等）。</summary>
    private static string EscapeXmlText(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
