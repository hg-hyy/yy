using System.Globalization;
using System.Windows;
using System.Windows.Media;
using MindModule.Models;

namespace MindModule.Layout;

/// <summary>
/// 布局引擎：把 <see cref="MindDocument"/> 的树结构计算为可渲染的节点坐标与连线。
/// 融合 simple-mind-map 的六种经典布局（逻辑结构图 / 思维导图 / 组织结构图 /
/// 目录组织图 / 时间轴 / 鱼骨图）。
/// </summary>
public static class MindLayoutEngine
{
    public const double HGap = 56;      // 同级水平间距
    public const double VGap = 14;      // 同级垂直间距
    public const double CatalogIndent = 34; // 目录树缩进
    public const double Padding = 80;   // 画布留白

    /// <summary>
    /// 布局原点偏移。所有布局函数都把节点坐标基于它计算，
    /// 连线路径用同一套坐标生成，因此两者永远在同一坐标系里。
    /// 只在 UI 线程调用，静态字段可接受。
    /// </summary>
    private static double _ox;
    private static double _oy;

    /// <summary>重新计算布局，产出可见节点与连线。</summary>
    public static void Apply(MindDocument doc,
        IList<MindNode> visibleNodes, IList<MindEdge> edges)
    {
        visibleNodes.Clear();
        edges.Clear();

        var root = doc.Root;
        if (root == null) return;

        EnsureAcyclic(root);        // 防御：拖拽挂接万一形成环，先断开，避免无限递归卡死
        MeasureTree(root);
        AssignLevels(root, 0);
        AssignBranchColors(root, "", 0);

        _ox = 0;
        _oy = 0;

        if (doc.LayoutType != MindLayoutType.Free)
        {
            // 第一遍：只为了量出整体包围盒，好把整张图挪进留白里
            RunLayout(doc, root, _probeNodes, _probeEdges);

            var b = Bounds(_probeNodes);
            _ox = Padding - b.X;
            _oy = Padding - b.Y;
        }

        // 第二遍：带着偏移正式产出。
        // 关键：偏移量参与坐标计算，而不是事后再平移节点 ——
        // 事后平移只会移动节点，连线路径字符串已经定型，就会「连线和主题分开」。
        RunLayout(doc, root, visibleNodes, edges);
    }

    // 第一遍的探针节点（同时用于第二遍，避免重复分配）
    private static readonly List<MindNode> _probeNodes = new();
    private static readonly List<MindEdge> _probeEdges = new();

    private static void RunLayout(MindDocument doc, MindNode root,
        IList<MindNode> visibleNodes, IList<MindEdge> edges)
    {
        visibleNodes.Clear();
        edges.Clear();

        switch (doc.LayoutType)
        {
            case MindLayoutType.LogicalStructure:
                LayoutLogical(root, visibleNodes, edges);
                break;
            case MindLayoutType.OrganizationStructure:
                LayoutOrganization(root, visibleNodes, edges);
                break;
            case MindLayoutType.CatalogOrganization:
                LayoutCatalog(root, visibleNodes, edges);
                break;
            case MindLayoutType.Timeline:
                LayoutTimeline(root, visibleNodes, edges);
                break;
            case MindLayoutType.Fishbone:
                LayoutFishbone(root, visibleNodes, edges);
                break;
            case MindLayoutType.Free:
                LayoutFree(root, visibleNodes, edges);
                break;
            default:
                LayoutMindMap(root, visibleNodes, edges);
                break;
        }
    }

    // ══════════════════════════════════════════════════════
    // 结构防御
    // ══════════════════════════════════════════════════════

    /// <summary>
    /// 防御性断环：沿 DFS 路径检测回边（child 已在当前路径上），命中即从父节点摘除。
    /// 正常情况下拖拽挂接已有环校验，这里是最后一道保险——一旦成环，
    /// 测量 / 布局会无限递归，表现为「一拖就卡死」。
    /// </summary>
    private static void EnsureAcyclic(MindNode root)
    {
        var path = new HashSet<MindNode>();

        void Visit(MindNode node)
        {
            if (!path.Add(node)) return;
            for (int i = node.Children.Count - 1; i >= 0; i--)
            {
                var child = node.Children[i];
                if (path.Contains(child))
                {
                    node.Children.RemoveAt(i);
                    child.Parent = null;
                    continue;
                }
                if (child.Parent != node) child.Parent = node;
                Visit(child);
            }
            path.Remove(node);
        }

        Visit(root);
        root.Parent = null;
    }

    /// <summary>
    /// 计算每个节点的分支配色（连线的默认颜色）。
    /// 一级分支用自身底色，其余层级继承所属分支的颜色；
    /// 这样「改边框色」只影响边框，不会把整条连线也改掉。
    /// </summary>
    private static void AssignBranchColors(MindNode node, string inherited, int siblingIndex)
    {
        string own;

        if (node.Parent == null)
        {
            own = PickColor(node.Style.BranchColor, node.Style.Fill, "#94A3B8");
        }
        else if (node.Level == 1)
        {
            own = PickColor(
                node.Style.BranchColor,
                node.Style.Fill,
                inherited,
                MindColors.BranchColors[siblingIndex % MindColors.BranchColors.Length]);
        }
        else
        {
            own = PickColor(inherited, node.Style.BranchColor, "#94A3B8");
        }

        if (node.Style.BranchColor != own) node.Style.BranchColor = own;

        for (int i = 0; i < node.Children.Count; i++)
            AssignBranchColors(node.Children[i], own, i);
    }

    /// <summary>取第一个“可用”的颜色（非空、非透明、合法十六进制）。</summary>
    private static string PickColor(params string?[] candidates)
    {
        foreach (var c in candidates)
            if (IsUsableColor(c)) return c!;
        return "#94A3B8";
    }

    private static bool IsUsableColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return false;
        if (color.Equals("Transparent", StringComparison.OrdinalIgnoreCase)) return false;

        var hex = color.Trim().TrimStart('#');
        if (hex.Length != 6 && hex.Length != 8) return false;
        if (!hex.All(Uri.IsHexDigit)) return false;

        // 纯白/近白作为分支线色几乎不可见，视为不可用
        if (hex.Length >= 6)
        {
            int r = Convert.ToInt32(hex[..2], 16);
            int g = Convert.ToInt32(hex[2..4], 16);
            int b = Convert.ToInt32(hex[4..6], 16);
            if (r > 245 && g > 245 && b > 245) return false;
        }
        return true;
    }

    // ══════════════════════════════════════════════════════
    // 尺寸测量
    // ══════════════════════════════════════════════════════

    private static void MeasureTree(MindNode node)
    {
        foreach (var child in node.Children) MeasureTree(child);
        Measure(node);
    }

    /// <summary>测量单个节点的宽高（文字自适应 + 图标/图片预留）。</summary>
    public static void Measure(MindNode node)
    {
        double fs = node.Style.FontSize <= 0 ? 13 : node.Style.FontSize;
        double textW = MeasureText(node.Text, node.Style.FontFamily, fs, node.Style.IsBold, node.Style.IsItalic);

        double padX = node.Level == 0 ? 22 : 16;
        double padY = node.Level == 0 ? 12 : 8;

        double extra = 0;
        if (node.HasIcon) extra += fs + 8;
        if (!string.IsNullOrEmpty(node.ImagePath)) extra += 48;

        double minW = node.Level == 0 ? 150 : 90;
        node.W = Math.Max(minW, textW + padX * 2 + extra);
        node.H = Math.Max(30, fs * 1.5 + padY * 2);
        node.GeometryData = MindShapes.Path(node.Style.Shape, node.W, node.H, node.Style.CornerRadius);
    }

    private static double MeasureText(string? text, string fontFamily, double fontSize, bool bold, bool italic = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return 40;
        try
        {
            var typeface = new Typeface(
                new FontFamily(string.IsNullOrWhiteSpace(fontFamily) ? "Microsoft YaHei" : fontFamily),
                italic ? FontStyles.Italic : FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal,
                FontStretches.Normal);

            var ft = new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                Brushes.Black,
                96.0);

            return ft.Width;
        }
        catch
        {
            // 度量失败时按字符数粗估，保证不崩溃
            return text.Length * fontSize * 0.95;
        }
    }

    private static void AssignLevels(MindNode node, int level)
    {
        node.Level = level;
        foreach (var child in node.Children) AssignLevels(child, level + 1);
    }

    // ══════════════════════════════════════════════════════
    // 1. 思维导图（根居中，左右均衡）
    // ══════════════════════════════════════════════════════

    private static void LayoutMindMap(MindNode root, IList<MindNode> nodes, IList<MindEdge> edges)
    {
        root.Direction = 0;
        root.X = _ox;
        root.Y = _oy;
        nodes.Add(root);

        var left = new List<MindNode>();
        var right = new List<MindNode>();

        for (int i = 0; i < root.Children.Count; i++)
        {
            var child = root.Children[i];

            // 只给「没有方向」的节点做左右均衡；用户显式指定过方向的节点必须原样保留，
            // 否则「在左边添加子主题」会被均衡逻辑翻到右边去。
            if (child.Direction == 0)
                child.Direction = (i % 2 != 0) ? -1 : 1;

            (child.Direction < 0 ? left : right).Add(child);
            SetSubtreeDirection(child, child.Direction);
        }

        double rootCenter = root.Y + root.H / 2;

        // 右侧
        double totalR = GroupExtent(right);
        double y = rootCenter - totalR / 2;
        foreach (var child in right)
        {
            double e = SubtreeExtent(child);
            LayoutHorizontal(child, root.X + root.W + HGap, y + e / 2, 1, nodes, edges);
            edges.Add(Edge(root, child, Bezier(
                root.X + root.W, root.Y + root.H / 2,
                child.X, child.Y + child.H / 2, true)));
            y += e + VGap;
        }

        // 左侧
        double totalL = GroupExtent(left);
        y = rootCenter - totalL / 2;
        foreach (var child in left)
        {
            double e = SubtreeExtent(child);
            LayoutHorizontal(child, root.X - HGap, y + e / 2, -1, nodes, edges);
            edges.Add(Edge(root, child, Bezier(
                root.X, root.Y + root.H / 2,
                child.X + child.W, child.Y + child.H / 2, false)));
            y += e + VGap;
        }
    }

    /// <summary>水平树布局（dir = 1 向右，-1 向左）。anchorX 为父节点靠外的边。</summary>
    private static double LayoutHorizontal(MindNode node, double anchorX, double centerY,
        int dir, IList<MindNode> nodes, IList<MindEdge> edges)
    {
        if (!node.DirectionLocked) node.Direction = dir;
        node.X = dir > 0 ? anchorX : anchorX - node.W;
        node.Y = centerY - node.H / 2;
        nodes.Add(node);

        double extent = node.H;
        if (node.IsCollapsed || node.Children.Count == 0) return extent;

        double total = GroupExtent(node.Children);
        double y = centerY - total / 2;

        foreach (var child in node.Children)
        {
            // 被用户显式指定方向的子节点保持自己的方向，其余继承父分支方向
            int childDir = child.DirectionLocked
                ? (child.Direction < 0 ? -1 : 1)
                : dir;

            double childAnchor = childDir > 0
                ? node.X + node.W + HGap
                : node.X - HGap;

            double e = SubtreeExtent(child);
            LayoutHorizontal(child, childAnchor, y + e / 2, childDir, nodes, edges);

            double sx = childDir > 0 ? node.X + node.W : node.X;
            double tx = childDir > 0 ? child.X : child.X + child.W;
            edges.Add(Edge(node, child, Bezier(sx, node.Y + node.H / 2, tx, child.Y + child.H / 2, childDir > 0)));

            y += e + VGap;
        }

        return Math.Max(node.H, total);
    }

    private static void SetSubtreeDirection(MindNode node, int dir)
    {
        if (!node.DirectionLocked) node.Direction = dir;
        foreach (var child in node.Children) SetSubtreeDirection(child, node.Direction);
    }

    private static double SubtreeExtent(MindNode node)
    {
        if (node.IsCollapsed || node.Children.Count == 0) return node.H;
        return Math.Max(node.H, GroupExtent(node.Children));
    }

    private static double GroupExtent(IReadOnlyList<MindNode> nodes)
    {
        if (nodes.Count == 0) return 0;
        double sum = 0;
        foreach (var n in nodes) sum += SubtreeExtent(n);
        return sum + (nodes.Count - 1) * VGap;
    }

    // ══════════════════════════════════════════════════════
    // 2. 逻辑结构图（单向向右）
    // ══════════════════════════════════════════════════════

    private static void LayoutLogical(MindNode root, IList<MindNode> nodes, IList<MindEdge> edges)
    {
        root.Direction = 1;
        SetSubtreeDirection(root, 1);

        double total = GroupExtent(root.Children);
        root.X = _ox;
        root.Y = _oy;
        root.Direction = 1;
        nodes.Add(root);

        double y = _oy - total / 2 + root.H / 2;

        foreach (var child in root.Children)
        {
            int childDir = child.DirectionLocked ? (child.Direction < 0 ? -1 : 1) : 1;
            double childAnchor = childDir > 0 ? root.X + root.W + HGap : root.X - HGap;

            double e = SubtreeExtent(child);
            LayoutHorizontal(child, childAnchor, y + e / 2, childDir, nodes, edges);

            double sx = childDir > 0 ? root.X + root.W : root.X;
            double tx = childDir > 0 ? child.X : child.X + child.W;
            edges.Add(Edge(root, child, Bezier(sx, root.Y + root.H / 2, tx, child.Y + child.H / 2, childDir > 0)));

            y += e + VGap;
        }
    }

    // ══════════════════════════════════════════════════════
    // 3. 组织结构图（自上而下，兄弟水平排列）
    // ══════════════════════════════════════════════════════

    private static void LayoutOrganization(MindNode root, IList<MindNode> nodes, IList<MindEdge> edges)
    {
        SetSubtreeDirection(root, 1);
        LayoutVertical(root, _ox, _oy, nodes, edges);
    }

    private static double LayoutVertical(MindNode node, double left, double top,
        IList<MindNode> nodes, IList<MindEdge> edges)
    {
        node.X = left;
        node.Y = top;
        nodes.Add(node);

        if (node.IsCollapsed || node.Children.Count == 0) return node.W;

        double childTop = top + node.H + VGap;
        double total = GroupWidth(node.Children);
        double x = left + node.W / 2 - total / 2;

        foreach (var child in node.Children)
        {
            double w = SubtreeWidth(child);
            LayoutVertical(child, x, childTop, nodes, edges);

            edges.Add(Edge(node, child, Elbow(
                node.X + node.W / 2, node.Y + node.H,
                child.X + child.W / 2, child.Y)));

            x += w + HGap;
        }

        return Math.Max(node.W, total);
    }

    private static double SubtreeWidth(MindNode node)
    {
        if (node.IsCollapsed || node.Children.Count == 0) return node.W;
        return Math.Max(node.W, GroupWidth(node.Children));
    }

    private static double GroupWidth(IReadOnlyList<MindNode> nodes)
    {
        if (nodes.Count == 0) return 0;
        double sum = 0;
        foreach (var n in nodes) sum += SubtreeWidth(n);
        return sum + (nodes.Count - 1) * HGap;
    }

    // ══════════════════════════════════════════════════════
    // 4. 目录组织图（自上而下缩进目录树）
    // ══════════════════════════════════════════════════════

    private static void LayoutCatalog(MindNode root, IList<MindNode> nodes, IList<MindEdge> edges)
    {
        SetSubtreeDirection(root, 1);
        double y = _oy;
        CatalogWalk(root, 0, ref y, nodes, edges);
    }

    private static void CatalogWalk(MindNode node, int depth, ref double y,
        IList<MindNode> nodes, IList<MindEdge> edges)
    {
        node.X = _ox + depth * CatalogIndent;
        node.Y = y;
        y += node.H + VGap;
        nodes.Add(node);

        if (node.IsCollapsed || node.Children.Count == 0) return;

        foreach (var child in node.Children)
        {
            CatalogWalk(child, depth + 1, ref y, nodes, edges);
            edges.Add(Edge(node, child, Elbow(
                node.X + node.W, node.Y + node.H / 2,
                child.X, child.Y + child.H / 2)));
        }
    }

    // ══════════════════════════════════════════════════════
    // 5. 时间轴（水平主轴，子节点上下交替）
    // ══════════════════════════════════════════════════════

    private static void LayoutTimeline(MindNode root, IList<MindNode> nodes, IList<MindEdge> edges)
    {
        root.X = _ox;
        root.Y = _oy;
        root.Direction = 1;
        nodes.Add(root);

        double x = root.X + root.W + HGap * 2;
        bool up = true;

        foreach (var child in root.Children)
        {
            int dir = up ? -1 : 1;
            child.Direction = dir;
            TimelineWalk(child, ref x, _oy, dir, 1, nodes, edges);

            // 主轴连线（从根到每个一级节点）
            double cy = child.Y + child.H / 2;
            edges.Add(Edge(root, child, Straight(root.X + root.W, root.Y + root.H / 2, child.X, cy)));

            x += HGap;
            up = !up;
        }
    }

    private static void TimelineWalk(MindNode node, ref double x, double axisY,
        int dir, int depth, IList<MindNode> nodes, IList<MindEdge> edges)
    {
        node.X = x;
        double offset = depth * (node.H + VGap);
        node.Y = axisY - node.H / 2 + (dir < 0 ? -offset : offset);
        nodes.Add(node);

        if (node.IsCollapsed || node.Children.Count == 0) return;

        double childX = x + node.W + HGap;
        foreach (var child in node.Children)
        {
            child.Direction = dir;
            TimelineWalk(child, ref childX, axisY, dir, depth + 1, nodes, edges);
            edges.Add(Edge(node, child, Straight(
                node.X + node.W, node.Y + node.H / 2,
                child.X, child.Y + child.H / 2)));
        }
        x = Math.Max(x, childX);
    }

    // ══════════════════════════════════════════════════════
    // 6. 鱼骨图（脊柱 + 斜向鱼刺）
    // ══════════════════════════════════════════════════════

    private static void LayoutFishbone(MindNode root, IList<MindNode> nodes, IList<MindEdge> edges)
    {
        root.X = _ox;
        root.Y = _oy;
        root.Direction = 1;
        nodes.Add(root);

        double spineY = root.Y + root.H / 2;
        double cursorX = root.X + root.W + HGap;
        const double ribRise = 90;     // 鱼刺竖直高度
        const double ribSpread = 150;  // 鱼刺水平跨度
        bool up = true;

        foreach (var child in root.Children)
        {
            int dir = up ? -1 : 1;
            child.Direction = dir;

            // 鱼刺上的主节点（沿斜线向右上 / 右下）
            child.X = cursorX + ribSpread * 0.3;
            child.Y = spineY + (dir < 0 ? -ribRise : ribRise) - child.H / 2;
            nodes.Add(child);

            // 鱼刺必须从根节点出发沿脊柱延伸，再斜向接到主节点上。
            // 原来直接从 cursorX 起笔，越靠右的鱼刺离根节点越远，看起来就是「悬空的线」。
            edges.Add(Edge(root, child, Polyline(
                (root.X + root.W, spineY),
                (cursorX, spineY),
                (child.X, child.Y + child.H / 2))));

            // 鱼刺的后续节点：沿鱼刺方向继续向外堆叠，保证深层节点不丢失
            var descendants = child.Flatten().Skip(1).ToList();
            double step = 0;
            double descX = 0;

            foreach (var desc in descendants)
            {
                step += desc.H + 6;
                desc.Direction = dir;
                desc.X = child.X + child.W + 34 + descX;
                desc.Y = child.Y + dir * step;
                nodes.Add(desc);

                var parent = desc.Parent ?? child;
                edges.Add(Edge(parent, desc, Straight(
                    parent.X + parent.W, parent.Y + parent.H / 2,
                    desc.X, desc.Y + desc.H / 2)));

                descX += 0;
            }

            double maxDescW = descendants.Count == 0 ? 0 : descendants.Max(d => d.W) + 34;
            cursorX += Math.Max(ribSpread, child.W + maxDescW + 50);
            up = !up;
        }
    }

    // ══════════════════════════════════════════════════════
    // 7. 自由布局（保留手工坐标，仅重建连线）
    // ══════════════════════════════════════════════════════

    private static void LayoutFree(MindNode root, IList<MindNode> nodes, IList<MindEdge> edges)
    {
        WalkFree(root, nodes, edges);
    }

    private static void WalkFree(MindNode node, IList<MindNode> nodes, IList<MindEdge> edges)
    {
        nodes.Add(node);
        if (node.IsCollapsed) return;

        double cursorY = node.Y + node.H + VGap;

        foreach (var child in node.Children)
        {
            bool left = (child.Direction != 0 ? child.Direction : node.Direction) < 0;

            // 还没被手工摆放过的节点：紧贴父节点自动落位。
            // 否则自由布局下新主题会全部堆在 (0,0)，也就是用户看到的「全都在同一个位置」。
            if (!child.HasManualPosition)
            {
                child.X = left ? node.X - HGap - child.W : node.X + node.W + HGap;
                child.Y = cursorY;
                cursorY += child.H + VGap;
                child.HasManualPosition = true;
            }

            double sx = left ? node.X : node.X + node.W;
            double tx = left ? child.X + child.W : child.X;
            edges.Add(Edge(node, child, Bezier(
                sx, node.Y + node.H / 2, tx, child.Y + child.H / 2, !left)));

            WalkFree(child, nodes, edges);
        }
    }

    // ══════════════════════════════════════════════════════
    // 连线路径
    // ══════════════════════════════════════════════════════

    private static MindEdge Edge(MindNode parent, MindNode child, string path)
    {
        // 连线色优先级：节点显式指定的连线色 → 该节点的分支配色 → 父分支配色。
        // 注意这里刻意不使用 BorderColor：改边框色不应该顺带把连线改掉。
        string color = PickColor(
            child.Style.LineColor,
            child.Style.BranchColor,
            parent.Style.BranchColor,
            "#94A3B8");

        return new MindEdge
        {
            SourceId = parent.Id,
            TargetId = child.Id,
            PathData = path,
            Color = color,
            LineStyle = MindLineStyle.Bezier,
        };
    }

    /// <summary>水平贝塞尔曲线。</summary>
    public static string Bezier(double x1, double y1, double x2, double y2, bool rightward)
    {
        double dx = Math.Abs(x2 - x1);
        double cp = Math.Max(dx < 50 ? dx * 0.25 : dx * 0.5, 12);
        return rightward
            ? $"M {x1:F1},{y1:F1} C {x1 + cp:F1},{y1:F1} {x2 - cp:F1},{y2:F1} {x2:F1},{y2:F1}"
            : $"M {x1:F1},{y1:F1} C {x1 - cp:F1},{y1:F1} {x2 + cp:F1},{y2:F1} {x2:F1},{y2:F1}";
    }

    /// <summary>正交折线（带圆角过渡）。</summary>
    public static string Elbow(double x1, double y1, double x2, double y2)
    {
        double midY = (y1 + y2) / 2;
        double r = Math.Min(10, Math.Abs(x2 - x1) / 2);
        if (Math.Abs(x2 - x1) < 1)
            return $"M {x1:F1},{y1:F1} L {x2:F1},{y2:F1}";

        return $"M {x1:F1},{y1:F1} L {x1:F1},{midY - r:F1} Q {x1:F1},{midY:F1} {x1 + Math.Sign(x2 - x1) * r:F1},{midY:F1} " +
               $"L {x2 - Math.Sign(x2 - x1) * r:F1},{midY:F1} Q {x2:F1},{midY:F1} {x2:F1},{midY + r:F1} L {x2:F1},{y2:F1}";
    }

    public static string Straight(double x1, double y1, double x2, double y2)
        => $"M {x1:F1},{y1:F1} L {x2:F1},{y2:F1}";

    /// <summary>折线（把若干点顺序连起来，如鱼骨图的「脊柱 + 鱼刺」）。</summary>
    public static string Polyline(params (double X, double Y)[] points)
    {
        if (points.Length == 0) return "";
        var sb = new System.Text.StringBuilder();
        sb.Append($"M {points[0].X:F1},{points[0].Y:F1}");
        for (int i = 1; i < points.Length; i++)
            sb.Append($" L {points[i].X:F1},{points[i].Y:F1}");
        return sb.ToString();
    }

    // ══════════════════════════════════════════════════════
    // 包围盒
    // ══════════════════════════════════════════════════════

    // 注意：这里曾经有一个「布局完成后再把所有节点平移到留白里」的 Normalize()。
    // 它只平移节点、不平移已经定型的连线路径字符串，导致连线整体偏移、
    // 看起来「连线和主题分开」。现在改为在布局时就把偏移量算进坐标（_ox/_oy），
    // 节点和连线天然同坐标系，所以不再需要事后归一化。

    /// <summary>计算内容包围盒（用于视图自适应）。</summary>
    public static Rect Bounds(IEnumerable<MindNode> nodes)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        bool any = false;

        foreach (var n in nodes)
        {
            any = true;
            minX = Math.Min(minX, n.X);
            minY = Math.Min(minY, n.Y);
            maxX = Math.Max(maxX, n.X + n.W);
            maxY = Math.Max(maxY, n.Y + n.H);
        }

        return any ? new Rect(minX, minY, maxX - minX, maxY - minY) : new Rect(0, 0, 0, 0);
    }
}
