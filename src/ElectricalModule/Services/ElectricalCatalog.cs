using Core.Models;
using netDxf;
using netDxf.Entities;
using Shared.Services;
using Core.Services;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arc = netDxf.Entities.Arc;
using Attribute = netDxf.Entities.Attribute;
using Text = netDxf.Entities.Text;

namespace ElectricalModule.Services;

public static class DxfToSvgConverter
{
    private const string PinLayerName = "PIN";
    private const double BaseStrokeWidthPx = 1; // 期望的“视觉粗细”，与内置元件线宽保持一致
    private const double BaseFontSizePx = 9;       // 期望的“视觉字号”，作为没有指定高度时的兜底
    private const double MinScaleForFont = 0.05;

    private const string AnnotationColor = "#94A3B8"; // 注释文字颜色，和前端端口标签色保持一致

    /// <param name="dxfFilePath">DXF 文件路径</param>
    /// <param name="targetLongSide">
    /// 自动缩放的目标：把图纸包围盒最长边缩放到大约这么多像素
    /// （和内置元件 60~160px 的常见尺寸对齐，避免导入元件在画布上显得过大或过小）
    /// </param>
    /// <param name="minAutoScale">自动计算出的缩放比例下限，防止极端图纸出现异常值</param>
    /// <param name="maxAutoScale">自动计算出的缩放比例上限，防止极端图纸出现异常值</param>
    public static ConvertedSymbol Convert(
        string dxfFilePath,
        double targetLongSide = 140,
        double minAutoScale = 0.02,
        double maxAutoScale = 50)
    {
        var doc = DxfDocument.Load(dxfFilePath);
        if (doc == null)
            throw new InvalidOperationException("Failed to load DXF file.");

        // ============ 第一遍：只测量包围盒，不生成任何 SVG 内容 ============
        // 目的：在真正生成线宽/字号之前，先知道图纸的真实尺寸，才能算出“该用多大的缩放比例”。
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        void Track(double x, double y)
        {
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
        }

        ProcessEntities(doc.Entities.All, Affine2D.Identity, sb: null, rawPins: null, track: Track,
            attributes: null, consumedPinLabelTexts: null, strokeWidth: 0, fontScaleDivisor: 1);

        if (minX == double.MaxValue) { minX = minY = 0; maxX = maxY = 0; }

        double rawWidth = maxX - minX;
        double rawHeight = maxY - minY;
        double longSide = Math.Max(rawWidth, rawHeight);

        // 自动缩放：把最长边归一化到 targetLongSide 像素左右，
        // 无论原始 DXF 用的是毫米、米还是随意的绘图单位，导入后的视觉大小都落在合理范围内，
        // 从根本上解决“转换后的元件极大、画布怎么缩小都显示不全”的问题。
        double scale = longSide > 0
            ? Math.Clamp(targetLongSide / longSide, minAutoScale, maxAutoScale)
            : 4.0;

        // 线宽/字号按 scale 反向补偿：外层 <g transform="scale(scale)"> 会把这里设置的数值再乘一次 scale，
        // 提前除以 scale，两者相乘抵消，保证不管图纸原始比例是大是小，渲染出来的线条粗细/字号视觉上恒定一致。
        double strokeWidth = BaseStrokeWidthPx;
        //double fontScaleDivisor = scale;
        double fontScaleDivisor = Math.Max(scale, MinScaleForFont);

        // ============ 第二遍：用确定好的 scale 生成真正的 SVG 内容 ============
        var sb = new StringBuilder();
        var rawPins = new List<(string Id, double X, double Y)>();
        var attributes = new Dictionary<string, string>();
        var consumedPinLabelTexts = new HashSet<Text>();

        ProcessEntities(doc.Entities.All, Affine2D.Identity, sb, rawPins, track: (_, _) => { },
            attributes, consumedPinLabelTexts, strokeWidth, fontScaleDivisor);

        double width = rawWidth * scale;
        double height = rawHeight * scale;
        string markup = Normalize(sb.ToString(), minX, maxY, scale);

        var normalizedPins = rawPins.Select(p => new ConvertedPin
        {
            Id = p.Id,
            X = (p.X - minX) * scale,
            Y = (maxY - p.Y) * scale
        }).ToList();

        return new ConvertedSymbol
        {
            SvgMarkup = markup,
            Width = width,
            Height = height,
            Pins = normalizedPins,
            Attributes = attributes,
            AppliedScale = scale
        };
    }

    // 核心：递归处理实体列表（含嵌套块）。
    // sb/rawPins/attributes/consumedPinLabelTexts 传 null 表示“测量模式”：只调用 track() 收集包围盒，
    // 不生成任何标记、不收集引脚/属性——用于第一遍测量。
    private static void ProcessEntities(
        IEnumerable<EntityObject> entities,
        Affine2D transform,
        StringBuilder? sb,
        List<(string Id, double X, double Y)>? rawPins,
        Action<double, double> track,
        Dictionary<string, string>? attributes,
        HashSet<Text>? consumedPinLabelTexts,
        double strokeWidth,
        double fontScaleDivisor)
    {
        bool measureOnly = sb == null;
        var entityList = entities.ToList();
        var localTexts = entityList.OfType<Text>().ToList();

        foreach (var entity in entityList)
        {
            switch (entity)
            {
                case Line l:
                    {
                        var (x1, y1) = transform.Apply(l.StartPoint.X, l.StartPoint.Y);
                        var (x2, y2) = transform.Apply(l.EndPoint.X, l.EndPoint.Y);
                        track(x1, y1); track(x2, y2);
                        if (!measureOnly)
                            sb!.Append($"<line x1='{F(x1)}' y1='{F(-y1)}' x2='{F(x2)}' y2='{F(-y2)}' stroke='currentColor' stroke-width='{F(strokeWidth)}' vector-effect='non-scaling-stroke'/>");
                        break;
                    }

                case Circle c:
                    {
                        var (cx, cy) = transform.Apply(c.Center.X, c.Center.Y);
                        double r = c.Radius * transform.EstimateUniformScale();
                        track(cx - r, cy - r); track(cx + r, cy + r);

                        bool isPin = c.Layer.Name.Equals(PinLayerName, StringComparison.OrdinalIgnoreCase);
                        if (isPin)
                        {
                            if (!measureOnly)
                            {
                                var labelEntity = FindNearbyLabelEntity(localTexts, c.Center.X, c.Center.Y);
                                string pinId = labelEntity?.Value ?? $"P{rawPins!.Count + 1}";
                                if (labelEntity != null) consumedPinLabelTexts?.Add(labelEntity);
                                rawPins!.Add((pinId, cx, cy));
                            }
                        }
                        else if (!measureOnly)
                        {
                            sb!.Append($"<circle cx='{F(cx)}' cy='{F(-cy)}' r='{F(r)}' fill='none' stroke='currentColor' stroke-width='{F(strokeWidth)}' vector-effect='non-scaling-stroke'/>");
                        }
                        break;
                    }

                case Arc a:
                    {
                        var (ccx, ccy) = transform.Apply(a.Center.X, a.Center.Y);
                        double r = a.Radius * transform.EstimateUniformScale();
                        double rot = transform.ExtractRotationDegrees();
                        double startAngle = a.StartAngle + rot;
                        double endAngle = a.EndAngle + rot;
                        track(ccx - r, ccy - r); track(ccx + r, ccy + r);

                        if (!measureOnly)
                        {
                            double x1 = ccx + r * Math.Cos(startAngle * Math.PI / 180);
                            double y1 = ccy + r * Math.Sin(startAngle * Math.PI / 180);
                            double x2 = ccx + r * Math.Cos(endAngle * Math.PI / 180);
                            double y2 = ccy + r * Math.Sin(endAngle * Math.PI / 180);
                            int largeArc = Math.Abs(endAngle - startAngle) > 180 ? 1 : 0;
                            sb!.Append($"<path d='M {F(x1)} {F(-y1)} A {F(r)} {F(r)} 0 {largeArc} 0 {F(x2)} {F(-y2)}' fill='none' stroke='currentColor' stroke-width='{F(strokeWidth)}' vector-effect='non-scaling-stroke'/>");
                        }
                        break;
                    }

                case Polyline2D pl:
                    {
                        var pts = pl.Vertexes.Select(v => transform.Apply(v.Position.X, v.Position.Y)).ToList();
                        foreach (var (x, y) in pts) track(x, y);

                        if (!measureOnly)
                        {
                            var d = "M " + string.Join(" L ", pts.Select(p => $"{F(p.X)} {F(-p.Y)}"));
                            if (pl.IsClosed) d += " Z";
                            sb!.Append($"<path d='{d}' fill='none' stroke='currentColor' stroke-width='{F(strokeWidth)}' vector-effect='non-scaling-stroke'/>");
                        }
                        break;
                    }

                // ============ 新增：注释文字（不区分图层，跨图层的标注都会渲染） ============

                case Text txt:
                    {
                        if (consumedPinLabelTexts?.Contains(txt) == true) break;

                        var (tx, ty) = transform.Apply(txt.Position.X, txt.Position.Y);
                        track(tx, ty);

                        if (!measureOnly)
                        {
                            double rot = txt.Rotation + transform.ExtractRotationDegrees();
                            string anchor = MapHorizontalAnchor(txt.Alignment);
                            double fontSize = BaseFontSizePx / fontScaleDivisor; // 新增

                            string safeValue = System.Net.WebUtility.HtmlEncode(txt.Value ?? "");
                            string textAlign = anchor == "middle" ? "center" : anchor == "end" ? "right" : "left";

                            string translateX = anchor == "middle" ? "-50%" : anchor == "end" ? "-100%" : "0%";
                            string rotateCss = Math.Abs(rot) > 0.01 ? $" rotate({F(-rot)}deg)" : "";

                            // 关键修改：font-size 固定用目标像素值，不再除以 fontScaleDivisor；
                            // 缩放改由 CSS transform 的 scale() 直接完成，不依赖外层 <g scale()> 是否对 HTML 内容生效
                            sb!.Append(
                                $"<foreignObject x='{F(tx)}' y='{F(-ty)}' width='1' height='1' overflow='visible' data-role='annotation'>" +
                                $"<div xmlns='http://www.w3.org/1999/xhtml' style='" +
                                $"position:absolute; white-space:nowrap; font-size:{F(fontSize)}px; " +
                                $"color:{AnnotationColor}; font-family:Arial,sans-serif; text-align:{textAlign}; " +
                                $"transform: scale({F(fontScaleDivisor)}) scale(var(--dxf-text-scale, 1)) translate({translateX}, 0%){rotateCss}; " +
                                $"transform-origin: {(anchor == "middle" ? "center" : anchor == "end" ? "right" : "left")} top;'>" +
                                $"{safeValue}</div></foreignObject>");
                        }
                        break;
                    }

                case MText mtxt:
                    {
                        var (tx, ty) = transform.Apply(mtxt.Position.X, mtxt.Position.Y);
                        track(tx, ty);

                        if (!measureOnly)
                        {
                            double rot = mtxt.Rotation + transform.ExtractRotationDegrees();
                            double fontSize = BaseFontSizePx / fontScaleDivisor; // 新增

                            string plainValue = StripMTextFormatting(mtxt.Value ?? "");
                            var lines = plainValue.Split('\n');

                            string anchor = MapMTextHorizontalAnchor(mtxt.AttachmentPoint);   // "start" | "middle" | "end"
                            string baseline = MapMTextVerticalBaseline(mtxt.AttachmentPoint); // "hanging" | "middle" | "baseline"

                            // CSS text-align 对应水平锚点
                            string textAlign = anchor == "middle" ? "center" : anchor == "end" ? "right" : "left";

                            // 用 translate 百分比做整体定位偏移，
                            // 水平方向：middle 对应 -50%（让文字块中心对齐到 tx），end 对应 -100%（右边缘对齐到 tx）
                            // 垂直方向：middle 对应 -50%（块中心对齐 ty），baseline（原图里的 Bottom 系列）对应 -100%（块底部对齐 ty）
                            // hanging（原图里的 Top 系列）对应 0%，即块顶部就是 ty，不需要偏移
                            string translateX = anchor == "middle" ? "-50%" : anchor == "end" ? "-100%" : "0%";
                            string translateY = baseline == "middle" ? "-50%" : baseline == "baseline" ? "-100%" : "0%";

                            string rotateCss = Math.Abs(rot) > 0.01 ? $" rotate({F(-rot)}deg)" : "";

                            var sbLines = new StringBuilder();
                            foreach (var line in lines)
                            {
                                string safeLine = System.Net.WebUtility.HtmlEncode(line);
                                sbLines.Append($"<div>{safeLine}</div>");
                            }

                            sb!.Append(
                                $"<foreignObject x='{F(tx)}' y='{F(-ty)}' width='1' height='1' overflow='visible' data-role='annotation'>" +
                                $"<div xmlns='http://www.w3.org/1999/xhtml' style='" +
                                $"position:absolute; white-space:nowrap; font-size:{F(fontSize)}px; " +
                                $"color:{AnnotationColor}; font-family:Arial,sans-serif; text-align:{textAlign}; " +
                                $"line-height:1.2; " +
                                $"transform: scale({F(fontScaleDivisor)}) scale(var(--dxf-text-scale, 1)) translate({translateX}, {translateY}){rotateCss}; " +
                                $"transform-origin: {(anchor == "middle" ? "center" : anchor == "end" ? "right" : "left")} {(baseline == "middle" ? "center" : baseline == "baseline" ? "bottom" : "top")};" +
                                $"'>{sbLines}</div></foreignObject>");
                        }
                        break;
                    }

                case Insert ins:
                    {
                        var insertTransform = Affine2D.Translate(ins.Position.X, ins.Position.Y)
                            .Multiply(Affine2D.Rotate(ins.Rotation))
                            .Multiply(Affine2D.Scale(ins.Scale.X, ins.Scale.Y));
                        var childTransform = transform.Multiply(insertTransform);

                        if (!measureOnly && attributes != null)
                        {
                            foreach (Attribute attrib in ins.Attributes)
                            {
                                if (!string.IsNullOrWhiteSpace(attrib.Tag))
                                    attributes[attrib.Tag] = attrib.Value?.ToString() ?? "";
                            }
                        }

                        if (ins.Block?.Entities != null)
                        {
                            ProcessEntities(ins.Block.Entities, childTransform, sb, rawPins, track,
                                attributes, consumedPinLabelTexts, strokeWidth, fontScaleDivisor);
                        }
                        break;
                    }
            }
        }
    }

    private static string MapHorizontalAnchor(TextAlignment alignment) => alignment switch
    {
        TextAlignment.TopCenter or TextAlignment.MiddleCenter or
        TextAlignment.BottomCenter or TextAlignment.BaselineCenter or TextAlignment.MiddleCenter => "middle",
        TextAlignment.TopRight or TextAlignment.MiddleRight or
        TextAlignment.BottomRight or TextAlignment.BaselineRight or TextAlignment.BottomRight => "end",
        _ => "start"
    };

    // 新增:垂直方向的对齐映射,SVG 对应属性是 dominant-baseline
    private static string MapVerticalBaseline(TextAlignment alignment) => alignment switch
    {
        TextAlignment.TopLeft or TextAlignment.TopCenter or TextAlignment.TopRight => "hanging",
        TextAlignment.MiddleLeft or TextAlignment.MiddleCenter or TextAlignment.MiddleRight => "middle",
        TextAlignment.BottomLeft or TextAlignment.BottomCenter or TextAlignment.BottomRight => "baseline",
        _ => "auto" // Baseline 系列(BaselineLeft/Center/Right)本来就是基线对齐,不需要改
    };

    // 新增：MText 专用的水平/垂直附着点映射
    private static string MapMTextHorizontalAnchor(MTextAttachmentPoint ap) => ap switch
    {
        MTextAttachmentPoint.TopCenter or MTextAttachmentPoint.MiddleCenter or MTextAttachmentPoint.BottomCenter => "middle",
        MTextAttachmentPoint.TopRight or MTextAttachmentPoint.MiddleRight or MTextAttachmentPoint.BottomRight => "end",
        _ => "start"
    };

    private static string MapMTextVerticalBaseline(MTextAttachmentPoint ap) => ap switch
    {
        MTextAttachmentPoint.TopLeft or MTextAttachmentPoint.TopCenter or MTextAttachmentPoint.TopRight => "hanging",
        MTextAttachmentPoint.MiddleLeft or MTextAttachmentPoint.MiddleCenter or MTextAttachmentPoint.MiddleRight => "middle",
        _ => "baseline"
    };

    // 去除常见的 MTEXT 格式控制码（字体/颜色/对齐等控制序列），只保留纯文本内容，避免注释里混入乱码符号
    private static string StripMTextFormatting(string raw)
    {
        var text = Regex.Replace(raw, @"\\[A-Za-z][^;]*;", "");
        text = text.Replace("{", "").Replace("}", "");
        text = text.Replace(@"\P", "\n").Replace(@"\~", " ");
        return text;
    }

    private static Text? FindNearbyLabelEntity(List<Text> texts, double x, double y, double tolerance = 5.0)
        => texts.FirstOrDefault(t => Math.Abs(t.Position.X - x) < tolerance && Math.Abs(t.Position.Y - y) < tolerance);

    private static string Normalize(string rawMarkup, double minX, double maxY, double scale)
        => $"<g transform='translate({F(-minX * scale)},{F(maxY * scale)}) scale({F(scale)})'>{rawMarkup}</g>";

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}


public static class ElectricalCatalog
{
    // ══════════════════════════════════════════════════════════════════
    //  图纸类型（SheetKind）与符号库种类（一对一强绑定）
    //    schematic 电气图  → GetSymbolCatalog()  电气符号
    //    graphic   布局图  → GetGraphCatalog()   图形符号（2D 安装板）
    //    system    系统图  → GetSystemCatalog()  系统符号（示意图，无端子）
    //  ★ 强限定：一张图纸只能放置与自身类型一致的符号，图框类三图通用。
    // ══════════════════════════════════════════════════════════════════
    public const string KindSchematic = "schematic";
    public const string KindGraphic = "graphic";
    public const string KindSystem = "system";

    /// <summary>把任意输入归一化为三种合法图纸类型之一（默认电气图）。</summary>
    public static string NormalizeKind(string? kind) => kind switch
    {
        KindGraphic => KindGraphic,
        KindSystem => KindSystem,
        _ => KindSchematic,
    };

    /// <summary>图纸类型的中文名。</summary>
    public static string KindDisplayName(string? kind) => NormalizeKind(kind) switch
    {
        KindGraphic => "布局图",
        KindSystem => "系统图",
        _ => "电气图",
    };

    /// <summary>该图纸类型允许放置的符号库名称（用于提示文案）。</summary>
    public static string KindSymbolName(string? kind) => NormalizeKind(kind) switch
    {
        KindGraphic => "图形符号",
        KindSystem => "系统符号",
        _ => "电气符号",
    };

    /// <summary>按图纸类型取对应的符号库。</summary>
    /// <remarks>
    /// ★ 内置三类列表 + 自定义元件库（library.json）里归入该种类的元件一并返回，
    ///   否则「导入 JSON 新增的元件」永远不会出现在左侧工具箱里。
    ///   自定义元件归到哪一库，由 ResolveKindOfType()（清单声明 &gt; 元件自身 kind &gt; Id 前缀）决定。
    /// </remarks>
    public static List<ComponentTemplate> GetCatalogByKind(string? kind)
    {
        var k = NormalizeKind(kind);
        var builtIn = k switch
        {
            KindGraphic => GetGraphCatalog(),
            KindSystem => GetSystemCatalog(),
            _ => GetSymbolCatalog(),
        };

        var seen = new HashSet<string>(builtIn.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
        var merged = new List<ComponentTemplate>(builtIn);
        foreach (var t in Load())
        {
            if (string.IsNullOrWhiteSpace(t.Id) || seen.Contains(t.Id)) continue;
            if (ResolveKindOfType(t.Id) != k) continue;
            merged.Add(t);
            seen.Add(t.Id);
        }
        return merged;
    }

    // 与图纸类型无关的「通用符号」：图框 / 封面 / 目录 + 说明文本 + 电缆标记。
    //   三种图纸都允许放置（系统图需要"电缆标记文本"，见需求）。
    //   ★ EPLAN 级「工程标注 / 连接」图元（电缆定义线 / 电位定义点 / 设备连接点）
    //     同样是画图辅助标注而非某一类专业符号，三图通用 —— 电缆定义线要横跨
    //     系统图上的动力回路，电位定义点在三种图上都可能出现。
    //     必须与前端 5.interactions.js 的 __COMMON_SYMBOL_TYPES 保持一致。
    private static readonly HashSet<string> _commonTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "A3_Landscape", "Sheet_A3_Landscape", "Project_Cover", "Directory_Page",
        "A4_Landscape", "A2_Landscape",
        // ★ 9 张工程表格表单（EPLAN *.f26）—— 与前端 window.ELECTRICAL_TABLE_FORMS 同源，
        //   新增/改名必须同步 TableForms，契约 verify-tableforms-contract.js 守着。
        "Table_Cover", "Table_MaterialSpec", "Table_DrawingDirectory",
        "Table_StructureOverview", "Table_PartSummary", "Table_CableOverview",
        "Table_CableDiagram", "Table_TerminalStripOverview", "Table_TerminalDiagram",
        "TextNote", "Cable_Marker",
        "Cable_Definition_Line", "Potential_Definition_Point", "Potential_Connection_Point", "Device_Connection_Point",
        // ★ 导线级连接件（与 TNode / Corner 同类，见前端 5.interactions.js 的
        //   __COMMON_SYMBOL_TYPES）：连接分线器 T / 十字、跳线、十字接头、
        //   导线跨越跳线、电缆屏蔽层 —— 三图通用。
        "Line_Splitter_T", "Line_Splitter_Cross", "Jumper_Marker_Arrow",
        "Diagonal_Cross_Joint", "Wire_Jumper", "Cable_Shielding",
    };

    /// <summary>一张 EPLAN 工程表单（*.f26）的元数据。</summary>
    public sealed class TableFormInfo
    {
        public string SymbolType { get; init; } = "";   // 前端 SYMBOL_DEFS 键（= Id）
        public string Id { get; init; } = "";           // 表单编号，如 F26_001
        public string Name { get; init; } = "";         // 中文名，如 封面
        public string FileName { get; init; } = "";     // 表单文件，如 F26_001.f26

        /// <summary>下拉框显示文本：「封面 (F26_001.f26)」</summary>
        public override string ToString() => $"{Name} ({FileName})";
    }

    /// <summary>
    /// ★★ 工程表格表单总表（唯一真源）。
    ///   必须与前端 js/1.graph.js 的 window.ELECTRICAL_TABLE_FORMS、
    ///   js/15.table.js 的 SYMBOL_DEFS.Table_* 一一对应。
    /// </summary>
    public static readonly IReadOnlyList<TableFormInfo> TableForms = new List<TableFormInfo>
    {
        new() { SymbolType = "Table_Cover",                 Id = "F26_001", Name = "封面",           FileName = "F26_001.f26" },
        new() { SymbolType = "Table_MaterialSpec",          Id = "F26_006", Name = "材料规格",       FileName = "F26_006.f26" },
        new() { SymbolType = "Table_DrawingDirectory",      Id = "F06_001", Name = "图纸目录",       FileName = "F06_001.f26" },
        new() { SymbolType = "Table_StructureOverview",     Id = "F24_001", Name = "结构标识符总览", FileName = "F24_001.f26" },
        new() { SymbolType = "Table_PartSummary",           Id = "F02_001", Name = "部件汇总表",     FileName = "F02_001.f26" },
        new() { SymbolType = "Table_CableOverview",         Id = "F10_003", Name = "电缆总览",       FileName = "F10_003.f26" },
        new() { SymbolType = "Table_CableDiagram",          Id = "F09_002", Name = "电缆图表",       FileName = "F09_002.f26" },
        new() { SymbolType = "Table_TerminalStripOverview", Id = "F14_001", Name = "端子排总览",     FileName = "F14_001.f26" },
        new() { SymbolType = "Table_TerminalDiagram",       Id = "F13_001", Name = "端子图表",       FileName = "F13_001.f26" },
    };

    /// <summary>按「F26_001」/「F26_001.f26」/「封面」/ SymbolType 反查表单；找不到返回 null。</summary>
    public static TableFormInfo? FindTableForm(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var k = key.Trim();
        return TableForms.FirstOrDefault(f =>
            string.Equals(f.Id, k, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.FileName, k, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.SymbolType, k, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.Name, k, StringComparison.Ordinal)) ??
            // 下拉文本形如「封面 (F26_001.f26)」——允许整串回传
            TableForms.FirstOrDefault(f => k.Contains(f.Id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>符号 Id → 所属符号库种类（前缀判定，与前端 __symbolKindOf 保持一致）。</summary>
    public static string ResolveKindOfType(string? typeId)
    {
        var t = typeId ?? "";

        // ★ JSON 驱动的种类覆盖（最高优先级）：
        //   1) 自定义元件在 library.json 里声明的 kind 字段
        //   2) 符号库清单 library.manifest.json 的 symbols[].kind
        //   只要声明了就以前者为准，否则回落到下面的 Id 前缀规则（保持向后兼容）。
        var declared = DeclaredKindOf(t);
        if (!string.IsNullOrEmpty(declared)) return NormalizeKind(declared);

        if (t.StartsWith("Sys_", StringComparison.OrdinalIgnoreCase)) return KindSystem;
        if (t.StartsWith("Graph_", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("Panel_", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("Physical_", StringComparison.OrdinalIgnoreCase)) return KindGraphic;
        return KindSchematic;
    }

    // 已声明的种类覆盖表（幂等重建；键 = 符号 Id，值 = kind）
    private static Dictionary<string, string>? _declaredKindCache;

    /// <summary>清空种类覆盖缓存（导入新库 / 保存元件后必须调用）。</summary>
    public static void InvalidateCaches()
    {
        _declaredKindCache = null;
        _manifestCache = null;
    }

    private static Dictionary<string, string> DeclaredKindMap()
    {
        if (_declaredKindCache != null) return _declaredKindCache;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1) 清单里的显式声明（symbols[].kind）
        var manifest = LoadManifest();
        foreach (var s in manifest.Symbols)
        {
            if (!string.IsNullOrWhiteSpace(s.Id) && !string.IsNullOrWhiteSpace(s.Kind))
                map[s.Id] = s.Kind!;
        }

        // 2) 自定义元件库里的 kind 字段（清单未声明时才生效）
        foreach (var t in Load())
        {
            if (!string.IsNullOrWhiteSpace(t.Id) && !string.IsNullOrWhiteSpace(t.Kind) && !map.ContainsKey(t.Id))
                map[t.Id] = t.Kind;
        }

        _declaredKindCache = map;
        return map;
    }

    private static string? DeclaredKindOf(string typeId)
    {
        if (string.IsNullOrEmpty(typeId)) return null;
        return DeclaredKindMap().TryGetValue(typeId, out var k) ? k : null;
    }

    public static bool IsAllowedOnSheet(string? typeId, string? sheetKind)
    {
        if (string.IsNullOrWhiteSpace(typeId)) return false;
        if (_commonTypes.Contains(typeId)) return true;
        return ResolveKindOfType(typeId) == NormalizeKind(sheetKind);
    }

    // ══════════════════════════════════════════════════════════════════
    //  ★ 符号库清单（library.manifest.json）—— 「导入 JSON 自动更新元件库」的元数据入口
    //
    //  落盘位置：<exe>/Components/library.manifest.json
    //  首次运行自动生成一份带默认值的清单，用户/脚本可以直接编辑，
    //  或通过 Ribbon「导入符号库清单」把外部 JSON 合并进来 —— 前端符号库对话框、
    //  左侧工具箱、2D 机柜布局图的映射表都会随之自动刷新，无需改任何代码。
    // ══════════════════════════════════════════════════════════════════
    private static readonly string _manifestPath =
        // ★ 2026-10-28 路径铁律：用户自定义元件库（运行时生成）统一放 {BaseDirectory}/TestStudio/Components
        Path.Combine(Core.Services.DataRoot.Resolve(), "Components", "library.manifest.json");

    public static string ManifestPath => _manifestPath;

    private static SymbolLibraryManifest? _manifestCache;
    private static DateTime _manifestStampUtc;

    /// <summary>读取符号库清单（按文件时间戳缓存；文件不存在时返回内存默认清单，不落盘）。</summary>
    public static SymbolLibraryManifest LoadManifest()
    {
        try
        {
            if (File.Exists(_manifestPath))
            {
                var stamp = File.GetLastWriteTimeUtc(_manifestPath);
                if (_manifestCache != null && stamp == _manifestStampUtc) return _manifestCache;

                var parsed = JsonSerializer.Deserialize<SymbolLibraryManifest>(
                    File.ReadAllText(_manifestPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (parsed != null)
                {
                    parsed.KindTabs ??= new();
                    parsed.CategoryOrder ??= new();
                    parsed.Symbols ??= new();
                    parsed.PanelDeviceMap ??= new();
                    parsed.CablePresets ??= new();
                    _manifestCache = parsed;
                    _manifestStampUtc = stamp;
                    return parsed;
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalCatalog", $"读取符号库清单失败（改用默认值）: {ex.Message}", "warn");
        }

        _manifestCache = CreateDefaultManifest();
        _manifestStampUtc = DateTime.MinValue;
        return _manifestCache;
    }

    public static void SaveManifest(SymbolLibraryManifest manifest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_manifestPath)!);
        File.WriteAllText(_manifestPath,
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        InvalidateCaches();
    }

    /// <summary>首次运行把默认清单落盘，让用户/脚本有可编辑的模板（已存在则跳过）。</summary>
    public static void EnsureManifestSeeded()
    {
        if (File.Exists(_manifestPath)) return;
        try { SaveManifest(CreateDefaultManifest()); }
        catch (Exception ex) { LogService.Instance.AddLog("ElectricalCatalog", $"生成默认符号库清单失败: {ex.Message}", "warn"); }
    }

    /// <summary>把外部 JSON 合并进清单（同 Id 覆盖；其余保留），返回合并的符号条数。</summary>
    public static int MergeManifest(string json)
    {
        SymbolLibraryManifest? incoming;
        try
        {
            incoming = JsonSerializer.Deserialize<SymbolLibraryManifest>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"JSON 格式不正确: {ex.Message}", ex);
        }
        if (incoming == null) throw new InvalidDataException("JSON 内容为空");

        var current = LoadManifest();

        if (incoming.KindTabs.Count > 0)
        {
            foreach (var tab in incoming.KindTabs)
            {
                if (string.IsNullOrWhiteSpace(tab.Kind)) continue;
                current.KindTabs.RemoveAll(x => string.Equals(x.Kind, tab.Kind, StringComparison.OrdinalIgnoreCase));
                current.KindTabs.Add(tab);
            }
        }

        if (incoming.CategoryOrder.Count > 0)
        {
            foreach (var c in incoming.CategoryOrder)
                if (!string.IsNullOrWhiteSpace(c) && !current.CategoryOrder.Contains(c)) current.CategoryOrder.Add(c);
        }

        if (incoming.CablePresets.Count > 0)
        {
            foreach (var p in incoming.CablePresets)
                if (!string.IsNullOrWhiteSpace(p) && !current.CablePresets.Contains(p)) current.CablePresets.Add(p);
        }

        foreach (var (k, v) in incoming.PanelDeviceMap)
        {
            if (!string.IsNullOrWhiteSpace(k)) current.PanelDeviceMap[k] = v;
        }

        int n = 0;
        foreach (var s in incoming.Symbols)
        {
            if (string.IsNullOrWhiteSpace(s.Id)) continue;
            var idx = current.Symbols.FindIndex(x => string.Equals(x.Id, s.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) current.Symbols[idx] = s; else current.Symbols.Add(s);
            if (s.Panel != null && !current.PanelDeviceMap.ContainsKey(s.Id)) current.PanelDeviceMap[s.Id] = s.Panel;
            n++;
        }

        SaveManifest(current);
        return n;
    }

    /// <summary>原理图符号 Id → 2D 物理器件映射（清单里的 panelDeviceMap 优先，symbols[].panel 兜底）。</summary>
    public static Dictionary<string, SymbolPanelMapping> GetPanelDeviceMap()
    {
        var manifest = LoadManifest();
        var map = new Dictionary<string, SymbolPanelMapping>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in manifest.PanelDeviceMap)
            if (!string.IsNullOrWhiteSpace(k) && v != null && !string.IsNullOrWhiteSpace(v.Def)) map[k] = v;
        foreach (var s in manifest.Symbols)
            if (s.Panel != null && !string.IsNullOrWhiteSpace(s.Panel.Def) && !map.ContainsKey(s.Id)) map[s.Id] = s.Panel;
        return map;
    }

    public static List<SymbolKindTab> GetKindTabs()
    {
        var tabs = LoadManifest().KindTabs;
        return tabs.Count > 0 ? tabs : CreateDefaultManifest().KindTabs;
    }

    public static List<string> GetCategoryOrder()
    {
        var order = LoadManifest().CategoryOrder;
        return order.Count > 0 ? order : CreateDefaultManifest().CategoryOrder;
    }

    public static List<string> GetManifestCablePresets() => LoadManifest().CablePresets;

    /// <summary>默认清单：把原先硬编码在三处（WPF 目录 / 前端 NAME_MAP / PANEL_DEVICE_MAP）的元数据集中成一份 JSON。</summary>
    public static SymbolLibraryManifest CreateDefaultManifest() => new()
    {
        Version = 1,
        KindTabs = new()
        {
            new SymbolKindTab { Kind = KindSchematic, Glyph = "⚡", Title = "电气符号" },
            new SymbolKindTab { Kind = KindGraphic,   Glyph = "📦", Title = "图形符号" },
            new SymbolKindTab { Kind = KindSystem,    Glyph = "⛓", Title = "系统符号" },
        },
        CategoryOrder = new()
        {
            "系统图", "安装类", "电源类", "保护类", "控制类", "操作面板", "负载类", "PLC",
            "端子类", "插座类", "连接类", "测量仪表", "驱动/变频器", "辅助类", "警示类", "指示类",
            "控制箱", "执行器", "传感器/仪表", "照明", "负载", "图框", "自定义", "其他",
        },
        Symbols = new()
        {
            // ★ 示例：把某个符号挪到别的符号库 / 改名 / 改分类，只要在这里写一条即可。
            // new SymbolManifestEntry { Id = "Fan", Name = "风机/风扇 (FAN)", Category = "负载类", Kind = KindSchematic },
        },
        PanelDeviceMap = DefaultPanelDeviceMap(),
        CablePresets = new()
        {
            "5*10mm² (AC380V主电源)",
            "5*4mm² (增压泵配电)",
            "5*2.5mm² (电机动力)",
            "3*4mm² (空调动力)",
            "3*2.5mm² (照明/加热)",
            "3*6mm² (仪表电源)",
            "6*1.0mm² (可燃气/毒气信号)",
            "2*2*1.5mm² (电磁阀/报警信号)",
            "2*1.5mm² (流量信号 4-20mA)",
            "6*2*1.5mm² (操作柱多芯线)",
        },
    };

    /// <summary>2D 机柜布局图的默认「原理图符号 → 物理器件」映射（与前端内置表保持一致）。</summary>
    private static Dictionary<string, SymbolPanelMapping> DefaultPanelDeviceMap()
    {
        var m = new Dictionary<string, SymbolPanelMapping>(StringComparer.OrdinalIgnoreCase);
        void Put(string id, string def, int rail = 0, bool device = false, bool strip = false)
            => m[id] = new SymbolPanelMapping { Def = def, Rail = rail, Device = device, Strip = strip };

        // 上导轨：电源 / 保护
        Put("Breaker_1P", "Graph_Breaker_1P", 1);
        Put("Breaker_2P", "Graph_Breaker_2P", 1);
        Put("Breaker_3P", "Graph_Breaker_3P", 1);
        Put("Breaker_4P", "Graph_Breaker_4P", 1);
        Put("Switch_QS_3P", "Graph_Switch_QS", 1);
        Put("Switch_QS", "Graph_Switch_QS", 1);
        Put("Disconnect_Switch", "Graph_Switch_QS", 1);
        Put("Fuse_1P", "Graph_Fuse_1P", 1);
        Put("Fuse_3P", "Graph_Fuse_3P", 1);
        Put("Fuse", "Graph_Fuse_3P", 1);
        Put("Surge_Arrester", "Graph_Fuse_Terminal", 1);
        Put("PowerSupply_24V", "Graph_PowerSupply_PM207", 1);
        Put("PowerSupply", "Graph_PowerSupply_PM207", 1);

        // 中导轨：控制
        Put("KM_Contactor_Main", "Graph_KM_Contactor", 2);
        Put("KM_Contactor", "Graph_KM_Contactor", 2);
        Put("Contactor", "Graph_KM_Contactor", 2);
        Put("FR_ThermalRelay", "Graph_FR_ThermalRelay", 2);
        Put("ThermalRelay", "Graph_FR_ThermalRelay", 2);
        Put("Relay_Coil", "Graph_Relay_Base", 2);
        Put("KA_Relay_Coil", "Graph_Relay_Base", 2);
        Put("KT_Coil_OnDelay", "Graph_TimeRelay", 2);
        Put("KT_Coil_OffDelay", "Graph_TimeRelay", 2);
        Put("TimeRelay", "Graph_TimeRelay", 2);
        Put("PLC", "Graph_PLC_ST40", 2);
        Put("PLC_ST40", "Graph_PLC_ST40", 2);

        // 下导轨：端子 / 接地
        Put("Terminal", "Graph_Terminal", 3, strip: true);
        Put("Ground_General", "Graph_Ground_Busbar", 3);
        Put("Ground_PE", "Graph_Ground_Busbar", 3);
        Put("Ground_Chassis", "Graph_Ground_Busbar", 3);

        // 面板操作器件（单独一行）
        Put("Button_NO", "Graph_Button_NO", device: true);
        Put("Button_NC", "Graph_Button_NC", device: true);
        Put("Button_EStop", "Graph_Button_EStop", device: true);
        Put("Switch_Selector", "Graph_Switch_Selector", device: true);
        Put("PilotLight_Red", "Graph_PilotLight_Red", device: true);
        Put("PilotLight_Green", "Graph_PilotLight_Green", device: true);
        Put("PilotLight_Yellow", "Graph_PilotLight_Yellow", device: true);
        Put("Socket", "Graph_Socket", device: true);

        return m;
    }

    // ★ 2026-10-28 路径铁律：元件库放 {BaseDirectory}/TestStudio/Components
    private static readonly string _libPath = Path.Combine(Core.Services.DataRoot.Resolve(), "Components", "library.json");

    public static List<ComponentTemplate> Load()
    {
        if (!File.Exists(_libPath)) return new();
        return JsonSerializer.Deserialize<List<ComponentTemplate>>(File.ReadAllText(_libPath)) ?? new();
    }

    public static void Save(List<ComponentTemplate> templates)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_libPath)!);
        File.WriteAllText(_libPath, JsonSerializer.Serialize(templates, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static void AddOrUpdate(ComponentTemplate t)
    {
        var list = Load();
        list.RemoveAll(x => x.Id == t.Id);
        list.Add(t);
        Save(list);
        InvalidateCaches();
    }

    public static void Delete(string id)
    {
        var list = Load();
        // 从列表中移除对应 Id 的元件
        int removedCount = list.RemoveAll(x => x.Id == id);

        // 如果确实移除了，就重新保存覆盖 library.json
        if (removedCount > 0)
        {
            Save(list);
            InvalidateCaches();
        }
    }

    // ══════════════════════════════════════════════════════════════════
    //  ★ 元件定义 JSON 解析 —— 同时支持「单条对象」与「数组批量」
    //
    //  单条：{ "name": "...", "ports": [...], "kind": "schematic", ... }
    //  批量：[ { ... }, { ... } ]                 ← 一次导入多个元件
    //  也允许 { "components": [ ... ] } 包装形态，以及带 BOM / 前后空白的文本。
    // ══════════════════════════════════════════════════════════════════
    public static List<ComponentTemplate> ParseComponentJson(string raw)
    {
        var text = (raw ?? "").Trim().TrimStart('\uFEFF').Trim();
        if (text.Length == 0) throw new InvalidDataException("文件内容为空");

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        List<ImportedComponentDto> dtos = new();

        if (text.StartsWith('['))
        {
            dtos = JsonSerializer.Deserialize<List<ImportedComponentDto>>(text, options) ?? new();
        }
        else
        {
            var single = JsonSerializer.Deserialize<ImportedComponentDto>(text, options);
            if (single != null) dtos.Add(single);
        }

        if (dtos.Count == 0) throw new InvalidDataException("没有解析到任何元件");

        var list = new List<ComponentTemplate>();
        foreach (var dto in dtos)
        {
            var t = FromDto(dto);
            list.Add(t);
        }
        return list;
    }

    /// <summary>把外部 JSON DTO 转成内部元件模板（校验端口分组 / 推断 Id）。</summary>
    public static ComponentTemplate FromDto(ImportedComponentDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Name))
            throw new InvalidDataException("元件缺少 name 字段");

        var ports = dto.Ports ?? new List<ImportedPortDto>();
        if (ports.Count == 0)
            throw new InvalidDataException($"元件 [{dto.Name}] 缺少 ports 字段（至少 1 个端子）");

        var invalid = ports.FirstOrDefault(p =>
            string.IsNullOrWhiteSpace(p.Id) ||
            !new[] { "top", "bottom", "left", "right" }.Contains(p.Group));
        if (invalid != null)
            throw new InvalidDataException(
                $"端子 {(string.IsNullOrWhiteSpace(invalid.Id) ? "(无名)" : invalid.Id)} 的 group 值 '{invalid.Group}' 不合法（只能是 top/bottom/left/right）");

        var t = new ComponentTemplate
        {
            Id = string.IsNullOrWhiteSpace(dto.Id) ? Guid.NewGuid().ToString("N") : dto.Id!,
            Name = dto.Name,
            Category = string.IsNullOrWhiteSpace(dto.Category) ? "自定义" : dto.Category!,
            Width = dto.Width ?? 100,
            Height = dto.Height ?? 60,
            Color = string.IsNullOrWhiteSpace(dto.Color) ? "#3B82F6" : dto.Color!,
            SvgMarkup = dto.SvgMarkup ?? "",
            Ports = ports.Select(p => new PortDef
            {
                Id = p.Id,
                Group = p.Group,
                X = p.X ?? 0,
                Y = p.Y ?? 0,
            }).ToList(),
            Attributes = dto.Attributes ?? new Dictionary<string, string>(),
            IsBuiltIn = false,

            // ★ JSON 驱动的元数据：导入时就能声明符号库种类与 2D 布局物理映射
            Kind = string.IsNullOrWhiteSpace(dto.Kind) ? "" : NormalizeKindOrRaw(dto.Kind!),
            PanelDevice = dto.PanelDevice ?? "",
            PanelRail = dto.PanelRail ?? 0,
            PanelIsDevice = dto.PanelIsDevice ?? false,
            PanelStrip = dto.PanelStrip ?? false,
        };

        return t;
    }

    /// <summary>kind 允许写中文别名（电气/图形/系统）或英文枚举，未知值原样保留交给上层报错。</summary>
    private static string NormalizeKindOrRaw(string kind)
    {
        var k = kind.Trim();
        return k switch
        {
            "电气" or "电气图" or "电气符号" => KindSchematic,
            "图形" or "布局图" or "图形符号" => KindGraphic,
            "系统" or "系统图" or "系统符号" => KindSystem,
            _ => k,
        };
    }


    // 这里只登记 Id/Name/Category，用来驱动左侧工具箱按钮，
    // 具体图形/端口定义由 SYMBOL_DEFS 负责渲染，
    // 两边的 Id 必须一一对应

    // 1. 电气符号库
    public static List<ComponentTemplate> GetSymbolCatalog() => new()
        {
            new ComponentTemplate { Id = "InterruptionPoint", Name = "中断点", Category = "连接类", IsBuiltIn = true },
            new ComponentTemplate { Id = "TNode",             Name = "T 节点",  Category = "连接类", IsBuiltIn = true },
            new ComponentTemplate {Id = "Corner",             Name = "拐角 (Corner)",Category = "连接类",Width = 20,Height = 20,IsBuiltIn = true},
            new ComponentTemplate { Id = "Jumper_Marker_Arrow",    Name = "跳线",      Category = "连接类", Width = 16,  Height = 20, IsBuiltIn = true },
            new ComponentTemplate { Id = "Diagonal_Cross_Joint",   Name = "十字接头",  Category = "连接类", Width = 20,  Height = 24, IsBuiltIn = true },
            new ComponentTemplate { Id = "Terminal",          Name = "端子 (XT)",      Category = "连接类", IsBuiltIn = true },
            // 连接与分线类补充
            new ComponentTemplate {
                Id = "Line_Splitter_T",
                Name = "连接分线器（T）",
                Category = "连接类",
                Width = 20,
                Height = 20,
                IsBuiltIn = true
            },
            new ComponentTemplate {
                Id = "Line_Splitter_Cross",
                Name = "连接分线器 (十字)",
                Category = "连接类",
                Width = 20,
                Height = 20,
                IsBuiltIn = true
            },

            new ComponentTemplate { Id = "Busbar_WE",               Name = "母线排 (-WE)",     Category = "连接类", Width = 160, Height = 24, IsBuiltIn = true },
            
        // 连接与母线类补充
            new ComponentTemplate {
                Id = "Busbar_Connection_Point",
                Name = "母线连接点 (-WE:1)",
                Category = "连接类",
                Width = 20,
                Height = 20,
                IsBuiltIn = true
            },

            new ComponentTemplate { Id = "Connection_Def_Point",   Name = "连接定义点 (CDP)",     Category = "连接类", Width = 20,  Height = 20, IsBuiltIn = true },
            new ComponentTemplate { Id = "Cable_Shielding",        Name = "电缆屏蔽层 (Shield)",   Category = "连接类", Width = 100, Height = 30, IsBuiltIn = true },

            new ComponentTemplate { Id = "PLC_Input",          Name = "PLC 输入模块", Category = "PLC", IsBuiltIn = true },
            new ComponentTemplate { Id = "PLC_Output",         Name = "PLC 输出模块", Category = "PLC", IsBuiltIn = true },
            new ComponentTemplate { Id = "PLC_Distributed_DI", Name = "PLC 输入点 (DI)",Category = "PLC",Width = 60,Height = 40,IsBuiltIn = true },
            new ComponentTemplate { Id = "PLC_Distributed_DQ", Name = "PLC 输出点 (DQ)",Category = "PLC",Width = 60,Height = 40,IsBuiltIn = true },
            new ComponentTemplate { Id = "PLC_Distributed_AI", Name = "PLC 输入点 (AI)",Category = "PLC",Width = 120,Height = 40,IsBuiltIn = true },
            new ComponentTemplate { Id = "PLC_Distributed_AQ", Name = "PLC 输出点 (AQ)",Category = "PLC",Width = 120,Height = 40,IsBuiltIn = true },
            new ComponentTemplate { Id = "PLC_CPU_SR30",       Name = "PLC CPU (SR30)",Category = "PLC",Width = 100,Height = 180,IsBuiltIn = true },
            new ComponentTemplate { Id = "PLC_EM_AE08",        Name = "EM (AE08)",Category = "PLC",Width = 100,Height = 180,IsBuiltIn = true },
            new ComponentTemplate { Id = "PLC_Power",          Name = "PLC 电源模块", Category = "PLC", IsBuiltIn = true },
            new ComponentTemplate { Id = "PLC_PowerModule",          Name = "PLC 电源模块（ST20）", Category = "PLC", IsBuiltIn = true },
            new ComponentTemplate { Id = "PLC_PowerSummary",          Name = "PLC 电源总览", Category = "PLC", IsBuiltIn = true },

            new ComponentTemplate { Id = "KA_Relay_Coil",   Name = "KA 继电器线圈(Coil)",    Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "KA_Contact_NO",   Name = "KA 常开触点 (NO)",      Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "KA_Contact_NC",   Name = "KA 常闭触点 (NC)",      Category = "控制类", IsBuiltIn = true },

            new ComponentTemplate { Id = "KT_Coil_OnDelay",  Name = "通电延时线圈 (KT)", Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "KT_Coil_OffDelay", Name = "断电延时线圈 (KT)", Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "KT_Coil_OnDelay_H", Name = "断电延时线圈 (KT)", Category = "控制类", IsBuiltIn = true },

            new ComponentTemplate { Id = "KT_NO_OnDelay",  Name = "KT 通电延时常开 (NO)", Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "KT_NO_OffDelay", Name = "KT 断电延时常开 (NO)", Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "KT_NC_OffDelay", Name = "KT 断电延时常闭 (NC)", Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "KT_NC_OnDelay",  Name = "KT 通电延时常闭 (NC)", Category = "控制类", IsBuiltIn = true },

            new ComponentTemplate { Id = "TextNote",     Name = "文本",         Category = "辅助类", IsBuiltIn = true },

            new ComponentTemplate { Id = "PilotLight_Red",    Name = "HL 指示灯-红 (R)",  Category = "辅助类", IsBuiltIn = true },
            new ComponentTemplate { Id = "PilotLight_Green",  Name = "HL 指示灯-绿 (G)",  Category = "辅助类", IsBuiltIn = true },
            new ComponentTemplate { Id = "PilotLight_Yellow", Name = "HL 指示灯-黄 (Y)",  Category = "辅助类", IsBuiltIn = true },

            new ComponentTemplate { Id = "PowerSupply_24V",   Name = "开关电源 (24V)",   Category = "电源类", IsBuiltIn = true },

            new ComponentTemplate { Id = "Switch_QS",    Name = "QS 隔离开关 (3P)",     Category = "保护类", IsBuiltIn = true },

            new ComponentTemplate { Id = "Fuse_1P",         Name = "FU 熔断器 (1P)",       Category = "保护类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Fuse_3P",         Name = "FU 熔断器 (3P)",    Category = "保护类", IsBuiltIn = true },

            new ComponentTemplate { Id = "FR_ThermalRelay", Name = "热继电器 (FR)",      Category = "保护类", IsBuiltIn = true },
            new ComponentTemplate { Id = "FR_Contact_NO",   Name = "FR 常开辅助触点 (NO)", Category = "保护类", IsBuiltIn = true },
            new ComponentTemplate { Id = "FR_Contact_NC",   Name = "FR 常闭辅助触点 (NC)", Category = "保护类", IsBuiltIn = true },

            // 接触器
            new ComponentTemplate { Id = "KM_Contactor_Main",  Name = "KM 接触器主触点 (3P)",    Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "KM_Contactor_Coil",  Name = "KM 接触器线圈 (Coil)",   Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "KM_Contact_NO",      Name = "KM 常开触点 (NO)",  Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "KM_Contact_NC",      Name = "KM 常闭触点 (NC)",  Category = "控制类", IsBuiltIn = true },

            new ComponentTemplate { Id = "KM_Contactor_Full", Name = "KM 交流接触器总成",   Category = "控制类", Width = 160, Height = 70, IsBuiltIn = true },
            new ComponentTemplate { Id = "KM_Aux_LADN11",     Name = "KM 辅助触点 NO+NC", Category = "控制类", Width = 50,  Height = 60, IsBuiltIn = true },
            new ComponentTemplate { Id = "KM_Aux_LADN20",     Name = "KM 辅助触点 2NO",     Category = "控制类", Width = 50,  Height = 60, IsBuiltIn = true },
            new ComponentTemplate { Id = "KM_Aux_LADN02",     Name = "KM 辅助触点 2NC",     Category = "控制类", Width = 50,  Height = 60, IsBuiltIn = true },

            new ComponentTemplate { Id = "Button_NO",      Name = "SB 按钮 (G)",     Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Button_NC",      Name = "SB 按钮 (R)",     Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Button_EStop",        Name = "ESD 急停按钮",    Category = "保护类", IsBuiltIn = true },

            new ComponentTemplate { Id = "Breaker_1P",    Name = "QF 单极断路器 (1P)", Category = "保护类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Breaker_2P",    Name = "QF 双极断路器 (2P)", Category = "保护类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Breaker_3P",    Name = "QF 三极断路器 (3P)", Category = "保护类", IsBuiltIn = true },

            // 接地类
            new ComponentTemplate { Id = "Ground_General",  Name = "一般接地 (GND)",   Category = "连接类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Ground_PE",       Name = "保护接地 (PE)",    Category = "连接类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Ground_Chassis",  Name = "接机壳",           Category = "连接类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Ground_Busbar",   Name = "接地排 (PE)",      Category = "连接类",Width = 140,Height = 40,IsBuiltIn = true},

            // 控制类
            new ComponentTemplate { Id = "Contact_Changeover", Name = "转换触点 (SPDT)", Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Horn_Sounder",        Name = "蜂鸣器 (HA)", Category = "辅助类", IsBuiltIn = true },

            // 旋钮开关
            new ComponentTemplate { Id = "Switch_Selector",   Name = "旋钮选择开关 (SA)", Category = "控制类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Switch_Selector_V", Name = "旋钮选择开关 (SA—V)", Category = "控制类", IsBuiltIn = true },


            // 负载与传感器类
            new ComponentTemplate { Id = "Motor_1P",        Name = "单相电机 (M 1~)",    Category = "负载类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Motor_3P",        Name = "三相电机 (M 3~)",       Category = "负载类", IsBuiltIn = true },
            new ComponentTemplate { Id = "Fan",             Name = "风机/风扇 (FAN)",  Category = "负载类",      IsBuiltIn = true },
            new ComponentTemplate { Id = "Heater_Element",  Name = "电加热元件 (EH)",  Category = "负载类",      IsBuiltIn = true },
            new ComponentTemplate { Id = "Solenoid_Valve",  Name = "电磁阀 (YV)",    Category = "负载类", IsBuiltIn = true },

            // 保护类
            new ComponentTemplate { Id = "Surge_Arrester",   Name = "避雷器/浪涌 (SPD)", Category = "保护类", IsBuiltIn = true },

            // 连线与辅助类
            new ComponentTemplate { Id = "Wire_Jumper",      Name = "导线跨越跳线",    Category = "连接类",   IsBuiltIn = true },
            new ComponentTemplate { Id = "Cable_Marker",     Name = "电缆标记 (W)",   Category = "连接类",   IsBuiltIn = true },
            new ComponentTemplate { Id = "Receptacle_6P",    Name = "6P 插座 (XS)",  Category = "连接类",   IsBuiltIn = true },

            // EPLAN 级工程标注 / 连接图元（几何在 2.symboldef.js，行为在 13.systemdef.js）
            //   电缆定义线：横向蓝线穿过导线 → 自动求交、打线色标（BK/BN/GNYE）、自动改规格
            new ComponentTemplate { Id = "Cable_Definition_Line",    Name = "电缆定义线 (自动相交打标)", Category = "连接类", Width = 240, Height = 46, IsBuiltIn = true },
            //   电位定义点：6×6 微型斜划，直接贴在导线上（不打断），按电位名自动配色
            new ComponentTemplate { Id = "Potential_Definition_Point", Name = "电位定义点 (PDP 6×6 斜划)", Category = "连接类", Width = 6,   Height = 6,  IsBuiltIn = true },
            //   电位连接点：引线 + 空心圆（圆心端口），只允许导线端点接线
            new ComponentTemplate { Id = "Potential_Connection_Point", Name = "电位连接点 (端点接线)",     Category = "连接类", Width = 20,  Height = 20, IsBuiltIn = true },
            //   设备连接点：黑盒设备的引出脚（-U1:1），双击可改
            new ComponentTemplate { Id = "Device_Connection_Point",  Name = "设备连接点 (DCP -U:1)",   Category = "连接类", Width = 20,  Height = 26, IsBuiltIn = true },


            // 测量仪表
            new ComponentTemplate { Id = "Transformer_CT",   Name = "电流互感器 (CT)",   Category = "测量仪表", IsBuiltIn = true },
            new ComponentTemplate { Id = "Meter_Voltage",    Name = "电压表 (V)",      Category = "测量仪表", IsBuiltIn = true },
            new ComponentTemplate { Id = "Meter_Current",    Name = "电流表 (A)",      Category = "测量仪表", IsBuiltIn = true },

            // 执行器类
            new ComponentTemplate { Id = "VF",    Name = "变频器 (VF)",      Category = "驱动/变频器", IsBuiltIn = true },
            new ComponentTemplate { Id = "QSR",   Name = "软启动器 (QSR)",      Category = "驱动/变频器", IsBuiltIn = true },

            new ComponentTemplate { Id = "Project_Cover",  Name = "封面 (A3)", Category = "图框", IsBuiltIn = true },
            new ComponentTemplate { Id = "Directory_Page", Name = "图纸目录清单 (A3)", Category = "图框", IsBuiltIn = true },
            new ComponentTemplate { Id = "A3_Landscape", Name = "图框（A3）", Category = "图框", IsBuiltIn = true },


            // 传感器与环境监控仪表类
            new ComponentTemplate { Id = "Transmitter_Temp_2Wire",Name = "二线制变送器 (TT 4-20mA)",Category = "传感器/仪表",Width = 60,Height = 70,IsBuiltIn = true},
            new ComponentTemplate { Id = "Gas_Detector_LEL",   Name = "可燃气体探测器 (EX)",     Category = "传感器/仪表", Width = 60, Height = 70, IsBuiltIn = true },
            new ComponentTemplate { Id = "Gas_Detector_H2S",   Name = "硫化氢检测器 (H2S)",    Category = "传感器/仪表", Width = 60, Height = 70, IsBuiltIn = true },
            new ComponentTemplate { Id = "Transmitter_4Wire",  Name = "四线制变送器 (隔离型)",   Category = "传感器/仪表", Width = 80, Height = 60, IsBuiltIn = true },
            // 结构与黑盒类
            new ComponentTemplate { Id = "BlackBox_Location",Name = "黑盒/结构盒子 (-U)",Category = "辅助类",Width = 120,Height = 90,IsBuiltIn = true},



    };

    // 2. 图形符号库
    public static List<ComponentTemplate> GetGraphCatalog() => new()
    {
        // 柜体与导轨结构类
        new ComponentTemplate { Id = "Panel_Backplate",    Name = "安装底板 (800×600)",  Category = "安装类", Width = 800, Height = 600, IsBuiltIn = true },
        new ComponentTemplate { Id = "Panel_DinRail",      Name = "DIN 导轨 (TS35/700)", Category = "安装类", Width = 700, Height = 35,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Panel_DinRail_V",    Name = "DIN 导轨 (TS35/700)", Category = "安装类", Width = 700, Height = 35,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Panel_CableDuct",    Name = "PVC 线槽 (60×40)",  Category = "安装类", Width = 700, Height = 40,  IsBuiltIn = true },

        // 保护类
        new ComponentTemplate { Id = "Graph_Switch_QS",  Name = "隔离开关 (QS)",  Category = "保护类", Width = 70,  Height = 90,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Breaker_1P", Name = "断路器 1P ",  Category = "保护类", Width = 27,  Height = 81, IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Breaker_2P", Name = "断路器 2P",  Category = "保护类", Width = 54,  Height = 81, IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Breaker_3P", Name = "断路器 3P",  Category = "保护类", Width = 81,  Height = 81, IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Breaker_4P", Name = "断路器 4P", Category = "保护类", Width = 108, Height = 81, IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Fuse_1P",    Name = "熔断器底座 1P (FU)", Category = "保护类", Width = 18,  Height = 80,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Fuse_3P",    Name = "熔断器底座 3P (FU)", Category = "保护类", Width = 54,  Height = 80,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Fuse_Terminal",           Name = "保险丝端子",Category = "保护类",Width = 17,Height = 80,IsBuiltIn = true},
        new ComponentTemplate { Id = "Graph_FR_ThermalRelay_Base",    Name = "热过载继电器 (FR_Base)",   Category = "保护类", Width = 45,  Height = 75,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_FR_ThermalRelay",         Name = "热过载继电器 (FR_Mount)",   Category = "保护类", Width = 45,  Height = 75,  IsBuiltIn = true },
        
        // 控制类
        new ComponentTemplate { Id = "Graph_KM_Contactor",Name = "接触器 (KM)",Category = "保护类",Width = 45,Height = 85,IsBuiltIn = true},
        new ComponentTemplate { Id = "Graph_Relay",       Name = "中间继电器 (KA)",     Category = "控制类", Width = 28,  Height = 80,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_TimeRelay",   Name = "时间继电器 (KT)",     Category = "控制类", Width = 30,  Height = 80,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Relay_Base",  Name = "继电器底座",Category = "控制类",Width = 22,Height = 75,IsBuiltIn = true},

        new ComponentTemplate { Id = "Graph_Switch", Name = "工业交换机 (SW)",     Category = "控制类", Width = 40,  Height = 110, IsBuiltIn = true },

        // PLC 类
        new ComponentTemplate { Id = "Graph_PLC_ST40",    Name = "ST40",Category = "PLC",Width = 125,Height = 100,IsBuiltIn = true},
        new ComponentTemplate { Id = "Graph_PLC_EM_DQ16", Name = "16路数字量输出 (EM QT16)",Category = "PLC",Width = 45,Height = 100,IsBuiltIn = true},
        new ComponentTemplate { Id = "Graph_PLC_EM_AE08", Name = "8路模拟量输入 (EM AE08)",Category = "PLC",Width = 45,Height = 100,IsBuiltIn = true},

        // 电源类
        new ComponentTemplate { Id = "Graph_PowerSupply_24V",  Name = "开关电源 (PS24V)",   Category = "电源类", Width = 45,  Height = 90,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_PowerSupply_PM207",Name = "电源 (PM207)",Category = "电源类",Width = 45,Height = 100,IsBuiltIn = true},
        new ComponentTemplate { Id = "Graph_PowerSupply_SITOP",Name = "电源 (SITOP)",Category = "电源类",Width = 56,Height = 123,IsBuiltIn = true},

        // 前面板安装件
        new ComponentTemplate { Id = "Panel_Door",                 Name = "控制柜门板",    Category = "安装类", Width = 800, Height = 600, IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Button_NO",      Name = "启动按钮绿 ",    Category = "操作面板", Width = 32,  Height = 32,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Button_NC",        Name = "停止按钮红",    Category = "操作面板", Width = 32,  Height = 32,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Button_EStop",      Name = "急停旋钮",   Category = "操作面板", Width = 44,  Height = 44,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_PilotLight_Red",    Name = "信号指示灯红",  Category = "操作面板", Width = 30,  Height = 30,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_PilotLight_Green",  Name = "信号指示灯绿",  Category = "操作面板", Width = 30,  Height = 30,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_PilotLight_Yellow", Name = "信号指示灯黄",  Category = "操作面板", Width = 30,  Height = 30,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Switch_Selector",   Name = "旋钮选择开关",   Category = "操作面板", Width = 44,  Height = 44,  IsBuiltIn = true },
        
        // 插座类
        new ComponentTemplate { Id = "Graph_Socket",Name = "导轨插座 (五孔)",Category = "插座类",Width = 35,Height = 82,IsBuiltIn = true},

        // 端子类类
        new ComponentTemplate { Id = "Graph_Terminal",    Name = "接线端子",Category = "端子类",Width = 6.2,Height = 42.5,IsBuiltIn = true},
        new ComponentTemplate { Id = "Graph_Terminal_PE", Name = "接地端子 (PE)",     Category = "端子类", Width = 8,  Height = 45, IsBuiltIn = true },
        new ComponentTemplate { Id = "Graph_Ground_Busbar",Name = "接地铜排 (TMY)",Category = "安装类",Width = 220,Height = 40,IsBuiltIn = true},

        new ComponentTemplate {
            Id = "Physical_Transmitter_Temp",
            Name = "圆形温变模块 (Rosemount Φ44mm)",
            Category = "安装类",
            Width = 44,
            Height = 44,
            IsBuiltIn = true
        },
        // ★ R9：现场安装板布置页只能出现「物理件」，不得出现 Graph_* 图形符号。
        //   这三个是现场操作柱 / 现场防护盒上的实物件，供安装板布局页使用。
        new ComponentTemplate {
            Id = "Physical_Switch_Selector",
            Name = "现场旋钮选择开关 (防雨型 Φ48)",
            Category = "安装类",
            Width = 48,
            Height = 48,
            IsBuiltIn = true
        },
        new ComponentTemplate {
            Id = "Physical_Button_EStop",
            Name = "现场急停按钮 (警示底盘 Φ48)",
            Category = "安装类",
            Width = 48,
            Height = 48,
            IsBuiltIn = true
        },
        new ComponentTemplate {
            Id = "Physical_Breaker_1P",
            Name = "现场断路器 (IP65 防护盒)",
            Category = "安装类",
            Width = 44,
            Height = 66,
            IsBuiltIn = true
        },

    };

    // 3. 系统符号库（系统电缆连接图专用「示意图」符号：不显示端子号；带可吸附的电缆连接口）
    //    前端 SYMBOL_DEFS 里的 Sys_* 通过 attachSystemCablePorts 挂隐藏磁吸端口，
    //    导线可直接接到系统符号；Id 必须与之一一对应。
    //    控制箱等需要"看得见"的格兰头（电缆进线口）时，由属性面板 / Ribbon 动态追加。
    public static List<ComponentTemplate> GetSystemCatalog() => new()
    {
        new ComponentTemplate { Id = "Sys_Cabinet",     Name = "接线箱",    Category = "控制箱", Width = 220, Height = 76, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Valve",       Name = "电磁阀",     Category = "执行器", Width = 76,  Height = 64, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Sensor",      Name = "传感器", Category = "传感器/仪表", Width = 30, Height = 60, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Heater_Element",  Name = "电加热器", Category = "负载", Width = 30, Height = 80, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Lighting_Lamp",    Name = "荧光灯", Category = "照明", Width = 30, Height = 70, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Power_Socket",     Name = "插座", Category = "负载", Width = 30, Height = 70, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Alarm_SoundLight",        Name = "声光报警器 (AL)",       Category = "传感器/仪表", Width = 50, Height = 70, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Gas_Detector_LEL",  Name = "可燃气检测器 (LEL)", Category = "传感器/仪表", Width = 50, Height = 70, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Gas_Detector_H2S",  Name = "硫化氢检测器 (H2S)", Category = "传感器/仪表", Width = 50, Height = 70, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Pump_Booster",            Name = "增压泵 (M)",  Category = "负载类",      Width = 70, Height = 70, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Ex_Fan_Motor",        Name = "防爆风机 (EX)",        Category = "负载类", Width = 60, Height = 60, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Ex_Air_Conditioner",  Name = "防爆空调机组 (EX)",    Category = "负载类", Width = 80, Height = 60, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Ex_Switch_Fan",       Name = "风机强启开关 (EX)",    Category = "控制类", Width = 40, Height = 50, IsBuiltIn = true },
        new ComponentTemplate { Id = "Sys_Ex_Switch_Lighting",  Name = "防爆照明开关 (EX)",    Category = "控制类", Width = 40, Height = 50, IsBuiltIn = true },
        
        // 图框与文本
        new ComponentTemplate { Id = "TextNote",     Name = "文本",   Category = "辅助类", IsBuiltIn = true },
        new ComponentTemplate { Id = "A3_Landscape", Name = "图框（A3）", Category = "图框",   IsBuiltIn = true },

        // EPLAN 级工程标注 / 连接图元（系统图上同样要用：电缆定义线横跨动力回路、
        // 电位定义点标 L/N/PE、设备连接点标黑盒设备引出脚）
        new ComponentTemplate { Id = "Cable_Definition_Line",     Name = "电缆定义线 (自动相交打标)", Category = "连接类", Width = 240, Height = 46, IsBuiltIn = true },
        new ComponentTemplate { Id = "Potential_Definition_Point", Name = "电位定义点 (PDP 6×6 斜划)", Category = "连接类", Width = 6,   Height = 6,  IsBuiltIn = true },
        new ComponentTemplate { Id = "Potential_Connection_Point", Name = "电位连接点 (端点接线)",     Category = "连接类", Width = 20,  Height = 20, IsBuiltIn = true },
        new ComponentTemplate { Id = "Device_Connection_Point",   Name = "设备连接点 (DCP -U:1)",   Category = "连接类", Width = 20,  Height = 26, IsBuiltIn = true },
    };

}
