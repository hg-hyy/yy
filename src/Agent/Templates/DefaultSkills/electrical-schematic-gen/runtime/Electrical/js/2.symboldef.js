// Electrical Definitions & Symbol Library
// 1. 方向几何定义
// 2. 控制元件旋转定义
// 3. SYMBOL_DEFS 图元库


// 中断点 2 种正交朝向几何配置（★ 本轮重做）
//   造型 = 等腰三角形 + 一条贯穿"顶点与短边(底边)中点"的直线：
//     · 直线总长 40，三角形高(沿直线方向的 altitude) 20，直线两端各露出 10；
//     · ★ 端口在贯穿直线两端（0,10)/(40,10) 或 (10,0)/(10,40)，隐藏（interruption_port 组透明）；
//     · ★ 4 个方向（顶点朝右/下/左/上），Tab 键顺时针循环旋转；
//     · 水平类方向只允许左右拉线，垂直类方向只允许上下拉线（方向约束保证）。
window.INTERRUPTION_DIRECTIONS = {
    // ---------------------------------------------------------------------
    // 1. 顶点朝右 (Right) —— 你的标准基准
    // ---------------------------------------------------------------------
    right: {
        width: 10,
        height: 10,
        axis: "horizontal", // ★ 轴向约束：水平方向只允许左右拉线（interruptionAxisOf 读取）
        arrowD: "M 2.5 3 L 7.5 5 L 2.5 7 Z",
        stemD: "M 0 5 L 2.5 5",
        ports: [
            { id: "in", x: 0, y: 5, group: "left" },  // 尾部 (0, 5)
            { id: "out", x: 7.5, y: 5, group: "right" }  // 尖端 (7.5, 5)
        ],
        label: { x: -10, y: 0, anchor: "start" },  // 电位名 (如 L1) 居中浮于上方
        ref: { x: -15, y: 0, anchor: "start" }   // 跨页索引 (/ 2.7) 偏置于右下避让尖端出线
    },

    // ---------------------------------------------------------------------
    // 2. 顶点朝左 (Left) —— 水平镜像对称
    // 尾部在右 (10, 5)，底边在 x=7.5，尖端指向左 (2.5, 5)
    // ---------------------------------------------------------------------
    left: {
        width: 10,
        height: 10,
        axis: "horizontal", // ★ 同上：水平轴向约束
        arrowD: "M 7.5 3 L 2.5 5 L 7.5 7 Z",
        stemD: "M 10 5 L 7.5 5",
        ports: [
            { id: "in", x: 10, y: 5, group: "right" },   // 尾部 (10, 5)
            { id: "out", x: 2.5, y: 5, group: "left" }   // 尖端 (2.5, 5)
        ],
        label: { x: 10, y: 0, anchor: "start" },
        ref: { x: 15, y: 0, anchor: "start" }      // 跨页索引 (2.7 /) 偏置于左下避让尖端出线
    },

    // ---------------------------------------------------------------------
    // 3. 顶点朝下 (Bottom) —— 顺时针 90° 旋转
    // 尾部在顶 (5, 0)，底边在 y=2.5 (x 从 3 到 7)，尖端指向底 (5, 7.5)
    // ---------------------------------------------------------------------
    bottom: {
        width: 10,
        height: 10,
        axis: "vertical", // ★ 轴向约束：垂直方向只允许上下拉线
        arrowD: "M 3 2.5 L 5 7.5 L 7 2.5 Z",
        stemD: "M 5 0 L 5 2.5",
        ports: [
            { id: "in", x: 5, y: 0, group: "top" },    // 尾部 (5, 0)
            { id: "out", x: 5, y: 7.5, group: "bottom" }  // 尖端 (5, 7.5)
        ],
        label: { x: 12, y: 3, anchor: "start" },  // 电位名放右侧
        ref: { x: 12, y: 11, anchor: "start" }   // 跨页索引放右侧偏下
    },

    // ---------------------------------------------------------------------
    // 4. 顶点朝上 (Top) —— 逆时针 90° 旋转
    // 尾部在底 (5, 10)，底边在 y=7.5 (x 从 3 到 7)，尖端指向顶 (5, 2.5)
    // ---------------------------------------------------------------------
    top: {
        width: 10,
        height: 10,
        axis: "vertical", // ★ 同上：垂直轴向约束
        arrowD: "M 3 7.5 L 5 2.5 L 7 7.5 Z",
        stemD: "M 5 10 L 5 7.5",
        ports: [
            { id: "in", x: 5, y: 10, group: "bottom" }, // 尾部 (5, 10)
            { id: "out", x: 5, y: 2.5, group: "top" }     // 尖端 (5, 2.5)
        ],
        label: { x: 12, y: 7, anchor: "start" },
        ref: { x: 12, y: -1, anchor: "start" }   // 跨页索引放右侧偏上
    }
};

// Tab 旋转顺序（顺时针）：右 → 下 → 左 → 上
window.INTERRUPTION_ROTATE_ORDER = ["right", "bottom", "left", "top"];

// 旧版方向名 → 新 4 方向（旧图纸迁移用）
window.INTERRUPTION_LEGACY_MAP = {
    // 2 朝向版数据 → 新 4 方向
    horizontal: "right",
    vertical: "bottom",
    // 旧 4 方向版数据原样保留
    right: "right",
    left: "left",
    bottom: "bottom",
    top: "top",
};

// 把任意（含旧版）方向名归一化成 4 方向名
window.normalizeInterruptionDirection = function (dir) {
    const d = String(dir || "");
    if (window.INTERRUPTION_DIRECTIONS[d]) return d;
    return window.INTERRUPTION_LEGACY_MAP[d] || "right";
};

// 读取「导线端点类元件」当前朝向的轴向（"horizontal" | "vertical"），其它元件返回 null。
// 供 connecting.validateConnection 做方向约束：水平只允许左右拉线，垂直只允许上下拉线。
//   · 中断点 InterruptionPoint：4 方向（right/left=水平，bottom/top=垂直）
//   · 端子 Terminal：vertical/horizontal（Tab 可切换）
// ★ 用户需求：中断点 / 端子与导线必须同向连接，方向不一致必须改走 T 节点或拐角。
window.interruptionAxisOf = function (cell) {
    try {
        const d = cell?.getData ? cell.getData() : null;
        if (!d) return null;
        if (d.symbolType === "InterruptionPoint") {
            const dir = window.normalizeInterruptionDirection(d.direction);
            return window.INTERRUPTION_DIRECTIONS?.[dir]?.axis || null;
        }
        if (d.symbolType === "Terminal") {
            // 端子：垂直放置 → 只允许上下拉线；水平放置 → 只允许左右拉线
            const dir = String(d.direction || "vertical").toLowerCase();
            return dir === "horizontal" ? "horizontal" : "vertical";
        }
        return null;
    } catch (e) { return null; }
};

// 轴向校验：远端点必须落在中断点的轴向允许半平面内（dx/dy 对比，45° 视为放行）
window.interruptionAxisCheck = function (axis, nearCell, farPt) {
    if (!axis || !nearCell || !farPt) return true;
    try {
        const p = nearCell.getPosition();
        const s = nearCell.getSize();
        const near = { x: p.x + s.width / 2, y: p.y + s.height / 2 };
        const dx = Math.abs(farPt.x - near.x);
        const dy = Math.abs(farPt.y - near.y);
        if (axis === "horizontal") return dx >= dy;
        if (axis === "vertical") return dy >= dx;
    } catch (e) { /* 读不到几何信息时放行 */ }
    return true;
};

//  连接分线器 4 个正交方向几何配置 
const TNODE_DIRECTIONS = {
    // 1. 向下分支 (Bottom)：水平主线 (0,10)->(20,10)，分支垂直向下到 (10,20)
    //    ★ 45° 导向斜切角（EPLAN 标准画法）：主线在交叉点处留 3px 切口，
    //      再用一段 45° 斜线把切口端点 (13,10) 与分支上距中心 3px 的点 (10,13) 相连。
    //      四个方向都必须带斜线 —— 旧表四向全缺，Tab 一转就把 SYMBOL_DEFS.TNode
    //      初始几何里的斜线永久覆盖掉（用户报障："T节点Tab旋转后样式丢失，是有45°斜线的"）。
    bottom: {
        linesD: "M 0 10 L 10 10 M 13 10 L 20 10 M 10 10 L 10 20 M 10 13 L 13 10",
        dot: { cx: 10, cy: 10 },
        ports: [
            { id: "1", x: 0, y: 10, group: "left" },
            { id: "2", x: 20, y: 10, group: "right" },
            { id: "3", x: 10, y: 20, group: "bottom" },
        ],
    },
    // 2. 向左分支 (Left)：垂直主线 (10,0)->(10,20)，分支水平向左到 (0,10)
    left: {
        linesD: "M 10 0 L 10 10 M 10 13 L 10 20 M 10 10 L 0 10 M 7 10 L 10 13",
        dot: { cx: 10, cy: 10 },
        ports: [
            { id: "1", x: 10, y: 0, group: "top" },
            { id: "2", x: 10, y: 20, group: "bottom" },
            { id: "3", x: 0, y: 10, group: "left" },
        ],
    },
    // 3. 向上分支 (Top)：水平主线 (0,10)->(20,10)，分支垂直向上到 (10,0)
    top: {
        linesD: "M 20 10 L 10 10 M 7 10 L 0 10 M 10 10 L 10 0 M 10 7 L 7 10",
        dot: { cx: 10, cy: 10 },
        ports: [
            { id: "1", x: 0, y: 10, group: "left" },
            { id: "2", x: 20, y: 10, group: "right" },
            { id: "3", x: 10, y: 0, group: "top" },
        ],
    },
    // 4. 向右分支 (Right)：垂直主线 (10,0)->(10,20)，分支水平向右到 (20,10)
    right: {
        linesD: "M 10 20 L 10 10 M 10 7 L 10 0 M 10 10 L 20 10 M 13 10 L 10 7",
        dot: { cx: 10, cy: 10 },
        ports: [
            { id: "1", x: 10, y: 0, group: "top" },
            { id: "2", x: 10, y: 20, group: "bottom" },
            { id: "3", x: 20, y: 10, group: "right" },
        ],
    },
};


// 拐角连接符号 4 个正交方向几何配置
const CORNER_DIRECTIONS = {
    // 1. 左上角 (Top-Left / 对应截图左上：从上垂直进，折向右水平出)
    topLeft: {
        d: "M 10 0 L 10 10 L 20 10", // 上边到中点，中点折到右边
        ports: [
            { id: "1", x: 10, y: 0, group: "top" },
            { id: "2", x: 20, y: 10, group: "right" }
        ]
    },
    // 2. 右下角 (Bottom-Right / 对应截图右下：从左水平进，折向上垂直出)
    bottomRight: {
        d: "M 0 10 L 10 10 L 10 0", // 左边到中点，中点折到上边
        ports: [
            { id: "1", x: 0, y: 10, group: "left" },
            { id: "2", x: 10, y: 0, group: "top" }
        ]
    },
    // 3. 右上角 (Top-Right: 从上垂直进，折向左水平出)
    topRight: {
        d: "M 10 0 L 10 10 L 0 10",
        ports: [
            { id: "1", x: 10, y: 0, group: "top" },
            { id: "2", x: 0, y: 10, group: "left" }
        ]
    },
    // 4. 左下角 (Bottom-Left: 从右水平进，折向下垂直出)
    bottomLeft: {
        d: "M 20 10 L 10 10 L 10 20",
        ports: [
            { id: "1", x: 20, y: 10, group: "right" },
            { id: "2", x: 10, y: 20, group: "bottom" }
        ]
    },
    // 5. 左折下 (Left-Bottom: 从左水平进，折向下垂直出)
    //    ★ 补全 4 个正交方向里**唯一缺失**的一组 L 形组合（左 ↔ 下）：
    //      上面 4 个方向覆盖了 {上,右} {上,左} {左,上} {右,下}，
    //      唯独"导线自左来、末端要折向下"没有对应拐角 ——
    //      而这正是「母线末端必须用拐角收口」（母线自左向右走到底、下面挂分支）的标准画法。
    //      此前只能借 bottomLeft 的"1 号端口在右边缘 + 折臂与来线共线"绕过（导线会与折臂重叠 10~20px）。
    leftBottom: {
        d: "M 0 10 L 10 10 L 10 20", // 左边到中点，中点折到下边
        ports: [
            { id: "1", x: 0, y: 10, group: "left" },
            { id: "2", x: 10, y: 20, group: "bottom" }
        ]
    }
};

// ★ 挂到 window：5.interactions.js 的 rotateCorner 跨文件引用（与 TNODE_DIRECTIONS 同一约定）
window.CORNER_DIRECTIONS = CORNER_DIRECTIONS;
window.TNODE_DIRECTIONS = TNODE_DIRECTIONS;


//  接线端子的两种正交状态 (垂直 / 水平)
//  ★ 必须挂到 window —— 5.interactions.js 的 rotateTerminal 跨文件引用它，
//    文件级 const 跨文件不可见（此前 Tab 旋转端子报 ReferenceError 失败的根因）。
//  ★ 引线是"贯穿直线"（leadLine，line 元素 x1/y1/x2/y2），端口在直线两端、隐藏可拉线。
const TERMINAL_DIRECTIONS = {
    // 垂直模式：文字在右侧，导线走中间纵向
    vertical: {
        width: 20,
        height: 20,
        leadLine: { x1: 10, y1: 0, x2: 10, y2: 20 },
        ports: [
            { id: "1", x: 10, y: 0 },      // 直线上端
            { id: "2", x: 10, y: 20 },     // 直线下端
        ],
        // 文字在右边，不压竖线
        label: { x: 18, y: 10, textAnchor: "start", dominantBaseline: "middle" },
        stripTag: { x: 18, y: 3, textAnchor: "start" },
        funcTag: { x: 18, y: 22, textAnchor: "start" },
    },
    // 水平模式：导线走中间横向，三行文字移到横线上/下方，绝不压线
    horizontal: {
        width: 20,
        height: 20,
        leadLine: { x1: 0, y1: 10, x2: 20, y2: 10 },
        ports: [
            { id: "1", x: 0, y: 10 },      // 直线左端
            { id: "2", x: 20, y: 10 },     // 直线右端
        ],
        // 关键修复：文字整体移到横线上方/下方，绝对不压水平导线！
        label: { x: 10, y: 2, textAnchor: "middle", dominantBaseline: "auto" },
        stripTag: { x: 10, y: -6, textAnchor: "middle" },
        funcTag: { x: 10, y: 24, textAnchor: "middle" },
    },
};
window.TERMINAL_DIRECTIONS = TERMINAL_DIRECTIONS;

//  触点与线圈正交状态定义 (全坐标符合 4 和 10 的公倍数) 
const CONTROL_ROTATION_DEFS = {
    // 1. 中间继电器线圈 (KA)
    Relay_Coil: {
        vertical: {
            width: 40,
            height: 60,
            leads: { in: { x1: 20, y1: 0, x2: 20, y2: 15 }, out: { x1: 20, y1: 45, x2: 20, y2: 60 } },
            coil: { x: 8, y: 15, width: 24, height: 30 },
            slash: { x1: 8, y1: 45, x2: 32, y2: 15 },
            ports: [
                { id: "A1", x: 20, y: 0, g: "top" },
                { id: "A2", x: 20, y: 60, g: "bottom" },
            ],
            label: { x: 38, y: 25, anchor: "start" },
            spec: { x: 38, y: 38, anchor: "start" },
        },
        horizontal: {
            width: 60,
            height: 40,
            leads: { in: { x1: 0, y1: 20, x2: 15, y2: 20 }, out: { x1: 45, y1: 20, x2: 60, y2: 20 } },
            coil: { x: 15, y: 8, width: 30, height: 24 },
            slash: { x1: 15, y1: 32, x2: 45, y2: 8 },
            ports: [
                { id: "A1", x: 0, y: 20, g: "left" },
                { id: "A2", x: 60, y: 20, g: "right" },
            ],
            label: { x: 30, y: 4, anchor: "middle" }, // 水平时文字在正上方
            spec: { x: 30, y: 38, anchor: "middle" }, // 规格在正下方
        },
    },

};

// 指示灯的旋转定义
CONTROL_ROTATION_DEFS.PilotLight = {
    vertical: {
        width: 40,
        height: 60,
        leads: { in: { x1: 20, y1: 0, x2: 20, y2: 18 }, out: { x1: 20, y1: 42, x2: 20, y2: 60 } },
        circle: { cx: 20, cy: 30 },
        cross1: { x1: 11.5, y1: 21.5, x2: 28.5, y2: 38.5 },
        cross2: { x1: 11.5, y1: 38.5, x2: 28.5, y2: 21.5 },
        ports: [
            { id: "X1", x: 20, y: 0 },
            { id: "X2", x: 20, y: 60 },
        ],
        label: { x: 36, y: 25, anchor: "start" },
        spec: { x: 36, y: 38, anchor: "start" },
    },
    horizontal: {
        width: 60,
        height: 40,
        leads: { in: { x1: 0, y1: 20, x2: 18, y2: 20 }, out: { x1: 42, y1: 20, x2: 60, y2: 20 } },
        circle: { cx: 30, cy: 20 },
        cross1: { x1: 21.5, y1: 11.5, x2: 38.5, y2: 28.5 },
        cross2: { x1: 21.5, y1: 28.5, x2: 38.5, y2: 11.5 },
        ports: [
            { id: "X1", x: 0, y: 20 },
            { id: "X2", x: 60, y: 20 },
        ],
        label: { x: 30, y: 4, anchor: "middle" },
        spec: { x: 30, y: 38, anchor: "middle" },
    },
};

window.rotatePilotLight = function (cell) {
    if (!cell) return;
    const currentDir = cell.data?.direction || "vertical";
    const nextDir = currentDir === "vertical" ? "horizontal" : "vertical";
    const cfg = CONTROL_ROTATION_DEFS.PilotLight[nextDir];

    window.mergeCellData(cell, { direction: nextDir });

    cell.setAttrByPath("leadIn/x1", cfg.leads.in.x1);
    cell.setAttrByPath("leadIn/y1", cfg.leads.in.y1);
    cell.setAttrByPath("leadIn/x2", cfg.leads.in.x2);
    cell.setAttrByPath("leadIn/y2", cfg.leads.in.y2);

    cell.setAttrByPath("leadOut/x1", cfg.leads.out.x1);
    cell.setAttrByPath("leadOut/y1", cfg.leads.out.y1);
    cell.setAttrByPath("leadOut/x2", cfg.leads.out.x2);
    cell.setAttrByPath("leadOut/y2", cfg.leads.out.y2);

    cell.setAttrByPath("lightCircle/cx", cfg.circle.cx);
    cell.setAttrByPath("lightCircle/cy", cfg.circle.cy);

    cell.setAttrByPath("cross1/x1", cfg.cross1.x1);
    cell.setAttrByPath("cross1/y1", cfg.cross1.y1);
    cell.setAttrByPath("cross1/x2", cfg.cross1.x2);
    cell.setAttrByPath("cross1/y2", cfg.cross1.y2);

    cell.setAttrByPath("cross2/x1", cfg.cross2.x1);
    cell.setAttrByPath("cross2/y1", cfg.cross2.y1);
    cell.setAttrByPath("cross2/x2", cfg.cross2.x2);
    cell.setAttrByPath("cross2/y2", cfg.cross2.y2);

    cell.setAttrByPath("label/x", cfg.label.x);
    cell.setAttrByPath("label/y", cfg.label.y);
    cell.setAttrByPath("label/textAnchor", cfg.label.anchor);

    cell.setAttrByPath("spec/x", cfg.spec.x);
    cell.setAttrByPath("spec/y", cfg.spec.y);
    cell.setAttrByPath("spec/textAnchor", cfg.spec.anchor);

    cfg.ports.forEach(p => {
        cell.portProp(p.id, "args", { x: p.x, y: p.y });
    });

    // ★ 换方向后重基准化：外框 = 新方向固有尺寸 × 用户缩放，端口基准同步换新
    window.rebaseDirectionGeometry(cell, cfg, cfg.ports);

    scheduleJunctionUpdate();
};

//  线圈旋转控制器
window.rotateRelayCoil = function (cell) {
    if (!cell || cell.data?.symbolType !== "Relay_Coil") return;

    const currentDir = cell.data?.direction || "vertical";
    const nextDir = currentDir === "vertical" ? "horizontal" : "vertical";
    const cfg = CONTROL_ROTATION_DEFS.Relay_Coil[nextDir];

    window.mergeCellData(cell, { direction: nextDir });

    // 1. 切换引线与线圈位置
    cell.setAttrByPath("leadIn/x1", cfg.leads.in.x1);
    cell.setAttrByPath("leadIn/y1", cfg.leads.in.y1);
    cell.setAttrByPath("leadIn/x2", cfg.leads.in.x2);
    cell.setAttrByPath("leadIn/y2", cfg.leads.in.y2);

    cell.setAttrByPath("leadOut/x1", cfg.leads.out.x1);
    cell.setAttrByPath("leadOut/y1", cfg.leads.out.y1);
    cell.setAttrByPath("leadOut/x2", cfg.leads.out.x2);
    cell.setAttrByPath("leadOut/y2", cfg.leads.out.y2);

    cell.setAttrByPath("coil/x", cfg.coil.x);
    cell.setAttrByPath("coil/y", cfg.coil.y);
    cell.setAttrByPath("coil/width", cfg.coil.width);
    cell.setAttrByPath("coil/height", cfg.coil.height);

    cell.setAttrByPath("slash/x1", cfg.slash.x1);
    cell.setAttrByPath("slash/y1", cfg.slash.y1);
    cell.setAttrByPath("slash/x2", cfg.slash.x2);
    cell.setAttrByPath("slash/y2", cfg.slash.y2);

    // 2. 文字恒定水平！
    cell.setAttrByPath("label/x", cfg.label.x);
    cell.setAttrByPath("label/y", cfg.label.y);
    cell.setAttrByPath("label/textAnchor", cfg.label.anchor);

    cell.setAttrByPath("spec/x", cfg.spec.x);
    cell.setAttrByPath("spec/y", cfg.spec.y);
    cell.setAttrByPath("spec/textAnchor", cfg.spec.anchor);

    // 3. 端口移到两端
    cfg.ports.forEach(p => {
        cell.portProp(p.id, "args", { x: p.x, y: p.y });
    });

    // ★ 换方向后重基准化：外框 = 新方向固有尺寸 × 用户缩放，端口基准同步换新
    //   （旧实现直接 resize 会被 bindSizeToScale 误判为缩放，导致几何被拉伸变形）
    window.rebaseDirectionGeometry(cell, cfg, cfg.ports);

    scheduleJunctionUpdate();
};

//  触点 (NO / NC) 旋转控制器
window.rotateContact = function (cell) {
    const type = cell.data?.symbolType;
    if (!cell || (type !== "Contact_NO" && type !== "Contact_NC")) return;

    const currentDir = cell.data?.direction || "vertical";
    const nextDir = currentDir === "vertical" ? "horizontal" : "vertical";
    const cfg = CONTROL_ROTATION_DEFS[type][nextDir];

    window.mergeCellData(cell, { direction: nextDir });

    // 1. 引线几何更新
    cell.setAttrByPath("leadTop/x1", cfg.leadTop.x1);
    cell.setAttrByPath("leadTop/y1", cfg.leadTop.y1);
    cell.setAttrByPath("leadTop/x2", cfg.leadTop.x2);
    cell.setAttrByPath("leadTop/y2", cfg.leadTop.y2);

    cell.setAttrByPath("leadBottom/x1", cfg.leadBottom.x1);
    cell.setAttrByPath("leadBottom/y1", cfg.leadBottom.y1);
    cell.setAttrByPath("leadBottom/x2", cfg.leadBottom.x2);
    cell.setAttrByPath("leadBottom/y2", cfg.leadBottom.y2);

    cell.setAttrByPath("fixedDot/cx", cfg.fixedDot.cx);
    cell.setAttrByPath("fixedDot/cy", cfg.fixedDot.cy);

    cell.setAttrByPath("movingContact/x1", cfg.moving.x1);
    cell.setAttrByPath("movingContact/y1", cfg.moving.y1);
    cell.setAttrByPath("movingContact/x2", cfg.moving.x2);
    cell.setAttrByPath("movingContact/y2", cfg.moving.y2);

    if (type === "Contact_NC" && cfg.bridge) {
        cell.setAttrByPath("bridge/x1", cfg.bridge.x1);
        cell.setAttrByPath("bridge/y1", cfg.bridge.y1);
        cell.setAttrByPath("bridge/x2", cfg.bridge.x2);
        cell.setAttrByPath("bridge/y2", cfg.bridge.y2);
    }

    // 2. 文字保持水平
    cell.setAttrByPath("label/x", cfg.label.x);
    cell.setAttrByPath("label/y", cfg.label.y);
    cell.setAttrByPath("label/textAnchor", cfg.label.anchor);

    cell.setAttrByPath("spec/x", cfg.spec.x);
    cell.setAttrByPath("spec/y", cfg.spec.y);
    cell.setAttrByPath("spec/textAnchor", cfg.spec.anchor);

    // 3. 端口物理坐标迁移
    cfg.ports.forEach(p => {
        cell.portProp(p.id, "args", { x: p.x, y: p.y });
    });

    // ★ 换方向后重基准化：外框 = 新方向固有尺寸 × 用户缩放，端口基准同步换新
    window.rebaseDirectionGeometry(cell, cfg, cfg.ports);

    scheduleJunctionUpdate();
};


//  GB/T 4728 电气图元符号库(SVG markup)
const SYMBOL_DEFS = {

    // 中断点 (Interruption Point)
    InterruptionPoint : {
        width: 10,
        height: 10,
        color: "#EF4444", // 高亮红
        defaultDirection: "right", // 默认顶点朝右（与 attrs 默认几何一致）；Tab 键 4 向循环
        markup: [
            { tagName: "path", selector: "stem" },   // 贯穿微导线
            { tagName: "path", selector: "arrow" },  // 实心尖锐等腰三角箭头
            { tagName: "text", selector: "label" },  // 电位名 (如 L1)
            { tagName: "text", selector: "ref" }     // 草绿色跨页参考 (如 / 2.7)
        ],
        attrs: c => {
            const dir = window.INTERRUPTION_DIRECTIONS.right;
            return {
                stem: {
                    d: dir.stemD,
                    stroke: c,
                    strokeWidth: 0.5,
                    fill: "none"
                },
                arrow: {
                    d: dir.arrowD,
                    fill: c,
                    stroke: "none"
                },
                label: {
                    text: "L1",
                    refX: 0, refY: 0,
                    x: dir.label.x,
                    y: dir.label.y,
                    fill: "#FFFFFF",
                    fontSize: 3.5,
                    fontWeight: "bold",
                    fontFamily: "Arial, sans-serif",
                    textAnchor: dir.label.anchor,
                    dominantBaseline: "central"
                },
                ref: {
                    text: "/ 2.7",
                    refX: 0, refY: 0,
                    x: dir.ref.x,
                    y: dir.ref.y,
                    fill: "#84CC16", // 截图同款草绿色
                    fontSize: 2.5,
                    fontWeight: "bold",
                    fontFamily: "Courier New, monospace",
                    textAnchor: dir.ref.anchor,
                    dominantBaseline: "central"
                }
            };
        },
        // ★★★ 核心激活：默认包含 in 和 out 两个端口，两端均可拉出与接入导线！★★★
        ports: [
            { g: "left", ids: ["in"], xs: [0], ys: [5] },
            { g: "right", ids: ["out"], xs: [7.5], ys: [5] }
        ],
        defaultAttributes: { "电位": "L1", "交叉引用": "/ 2.7" }
    },
};

// =========================================================================
// EPLAN 标准连接分线器 (Line Splitter: T型分线器 -X4 & 十字分线器 -X5)
// 特征：中心实心深蓝大圆点 + 平直分线引出臂 + 左下角醒目位号文字
// =========================================================================

// 1. T型连接分线器 (Splitter T: 3向分支，对应截图 -X4)
SYMBOL_DEFS.Line_Splitter_T = {
    width: 20,
    height: 20,
    color: "#0000FF", // EPLAN 标志性纯正工业蓝
    markup: [
        // 1. 三向平直导电引出臂 (左 0..10, 右 10..20, 下 10..20)
        { tagName: "line", selector: "armH" }, // 水平通臂 (0,10 -> 20,10)
        { tagName: "line", selector: "armV" }, // 垂直下引臂 (10,10 -> 10,20)
        // 2. 中心实心深蓝核心大圆点 (直径 6px, 半径 3)
        { tagName: "circle", selector: "centerDot" },
        // 3. 左下方设备位号文字 (如 -X4)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 三向引出臂 (线宽 1.5px，深蓝色)
        armH: { x1: 0, y1: 10, x2: 20, y2: 10, stroke: "#0000FF", strokeWidth: 0.5 },
        armV: { x1: 10, y1: 10, x2: 10, y2: 20, stroke: "#0000FF", strokeWidth: 0.5 },

        // 中心实心圆点 (圆心 10,10, 半径 3.2，纯蓝填充)
        centerDot: { cx: 10, cy: 10, r: 3.2, fill: "#0000FF", stroke: "none" },

        // 左下方设备标识符 (如 -X4，大字深蓝粗体)
        label: {
            text: "-X4",
            refX: 0, refY: 0,
            x: -2, y: 18,
            fill: "#0000FF",
            fontSize: 10,
            fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "end" // 右对齐在圆点左下方
        }
    }),
    defaultAttributes: { "设备标识符": "-X4", "类型": "T型连接分线器" },
    defaultDirection: "bottom", // 分臂默认朝下；Tab 键 4 向循环
    // 3 个端子位于左(0,10)、右(20,10)、下(10,20)
    ports: [
        { g: "left",   ids: ["1"], xs: [0],  ys: [10] },
        { g: "right",  ids: ["2"], xs: [20], ys: [10] },
        { g: "bottom", ids: ["3"], xs: [10], ys: [20] }
    ]
};

// 2. 十字连接分线器 (Splitter Cross: 4向十字全通分支，对应截图 -X5)
SYMBOL_DEFS.Line_Splitter_Cross = {
    width: 20,
    height: 20,
    color: "#0000FF",
    markup: [
        // 1. 四向十字平直导电引出臂 (水平线 + 垂直线贯穿)
        { tagName: "line", selector: "armH" },
        { tagName: "line", selector: "armV" },
        // 2. 中心实心深蓝大圆点
        { tagName: "circle", selector: "centerDot" },
        // 3. 左下方设备位号文字 (如 -X5)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 十字贯通引出臂 (水平 0..20, 垂直 0..20)
        armH: { x1: 0, y1: 10, x2: 20, y2: 10, stroke: "#0000FF", strokeWidth: 0.5 },
        armV: { x1: 10, y1: 0, x2: 10, y2: 20, stroke: "#0000FF", strokeWidth: 0.5 },

        // 中心实心圆点
        centerDot: { cx: 10, cy: 10, r: 3.2, fill: "#0000FF", stroke: "none" },

        // 左下方设备标识符 (如 -X5)
        label: {
            text: "-X5",
            refX: 0, refY: 0,
            x: -2, y: 18,
            fill: "#0000FF",
            fontSize: 10,
            fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "end"
        }
    }),
    defaultAttributes: { "设备标识符": "-X5", "类型": "十字连接分线器" },
    defaultDirection: "bottom", // 十字 4 向对称，direction 仅作状态位
    // 4 个端子分别位于左(0,10)、右(20,10)、上(10,0)、下(10,20)
    ports: [
        { g: "left",   ids: ["1"], xs: [0],  ys: [10] },
        { g: "right",  ids: ["2"], xs: [20], ys: [10] },
        { g: "top",    ids: ["3"], xs: [10], ys: [0] },
        { g: "bottom", ids: ["4"], xs: [10], ys: [20] }
    ]
};

// T 节点 
SYMBOL_DEFS.TNode = {
    width: 20, height: 20, color: "#EF4444",
    markup: [
        { tagName: "path", selector: "lines" }
    ],
    attrs: c => ({
        // 水平贯穿 (0,10 -> 20,10) + 垂直下引 (10,10 -> 10,20) + 右上 45° 导向斜切角 (10,13 -> 13,10)
        lines: {
            d: "M 0 10 L 10 10 M 13 10 L 20 10 M 10 10 L 10 20 M 10 13 L 13 10",
            stroke: c,
            strokeWidth: 0.5,
            fill: "none"
        }
    }),
    ports: [
        { g: "left", ids: ["1"], xs: [0], ys: [10] },
        { g: "right", ids: ["2"], xs: [20], ys: [10] },
        { g: "bottom", ids: ["3"], xs: [10], ys: [20] }
    ]
};


// 拐角 (Corner)
SYMBOL_DEFS.Corner = {
    width: 20,
    height: 20,
    color: "#EF4444", // 红色高亮折角 (可自适应为导线蓝 #38BDF8)
    markup: [
        { tagName: "path", selector: "cornerLine" } // 唯一的两段直角折线
    ],
    attrs: c => ({
        cornerLine: {
            d: CORNER_DIRECTIONS.topLeft.d, // 默认左上角
            fill: "none",
            stroke: c,
            strokeWidth: 0.5, // 与导线粗细保持绝对一致
            strokeLinecap: "square",
            strokeLinejoin: "miter"
        }
    }),
    defaultAttributes: { "类型": "EPLAN 拐角符号", "方向": "topLeft" },
    // 默认两个无缝端口
    ports: [
        { g: "top", ids: ["1"], xs: [10], ys: [0] },
        { g: "right", ids: ["2"], xs: [20], ys: [10] }
    ]
};


// 母线排
// 特征：长方形细黑框 + 内部4个带引出线的蓝色空心圆圈母线连接点
SYMBOL_DEFS.Busbar_WE = {
    width: 160,
    height: 24,
    color: "#0F172A",
    markup: [
        { tagName: "rect", selector: "busbarFrame" }, // 黑色长矩形框
        // 4 个母线接线端子圆圈 (x=20, 60, 100, 140)
        { tagName: "circle", selector: "pin1" }, { tagName: "line", selector: "stem1" },
        { tagName: "circle", selector: "pin2" }, { tagName: "line", selector: "stem2" },
        { tagName: "circle", selector: "pin3" }, { tagName: "line", selector: "stem3" },
        { tagName: "circle", selector: "pin4" }, { tagName: "line", selector: "stem4" },
        // 标号文字与位号说明
        { tagName: "text", selector: "pinTag1" }, { tagName: "text", selector: "pinTag2" },
        { tagName: "text", selector: "pinTag3" }, { tagName: "text", selector: "pinTag4" },
        { tagName: "text", selector: "busbarLabel" }
    ],
    attrs: c => ({
        // 母线外边框 (长 160, 高 20, 位于 y: 2~22)
        busbarFrame: { x: 0, y: 2, width: 160, height: 20, fill: "#0A0E1A", stroke: "#0F172A", strokeWidth: 0.5 },

        // 4 个带引出线的蓝色空心圆 (圆心 y=12, 半径 3.5)
        pin1: { cx: 20, cy: 12, r: 3.5, fill: "#0A0E1A", stroke: "#2563EB", strokeWidth: 0.5 },
        stem1: { x1: 20, y1: 0, x2: 20, y2: 8.5, stroke: "#2563EB", strokeWidth: 0.5 },

        pin2: { cx: 60, cy: 12, r: 3.5, fill: "#0A0E1A", stroke: "#2563EB", strokeWidth: 0.5 },
        stem2: { x1: 60, y1: 0, x2: 60, y2: 8.5, stroke: "#2563EB", strokeWidth: 0.5 },

        pin3: { cx: 100, cy: 12, r: 3.5, fill: "#0A0E1A", stroke: "#2563EB", strokeWidth: 0.5 },
        stem3: { x1: 100, y1: 0, x2: 100, y2: 8.5, stroke: "#2563EB", strokeWidth: 0.5 },

        pin4: { cx: 140, cy: 12, r: 3.5, fill: "#0A0E1A", stroke: "#2563EB", strokeWidth: 0.5 },
        stem4: { x1: 140, y1: 0, x2: 140, y2: 8.5, stroke: "#2563EB", strokeWidth: 0.5 },

        // 端口下方微型标号
        pinTag1: { text: "-WE1:1", x: 20, y: 19, fill: "#0F172A", fontSize: 6.5, textAnchor: "middle", fontFamily: "Courier New" },
        pinTag2: { text: "2", x: 60, y: 8, fill: "#2563EB", fontSize: 7, textAnchor: "middle" },
        pinTag3: { text: "3", x: 100, y: 19, fill: "#0F172A", fontSize: 6.5, textAnchor: "middle" },
        pinTag4: { text: "4", x: 140, y: 19, fill: "#0F172A", fontSize: 6.5, textAnchor: "middle" },

        // 母线全称说明
        busbarLabel: { text: "-WE1 = 母线 PE", x: 85, y: 10, fill: "#2563EB", fontSize: 8, fontWeight: "bold" }
    }),
    ports: [
        // 顶部 4 个标准直通连接引脚
        { g: "top", ids: ["1", "2", "3", "4"], xs: [20, 60, 100, 140], ys: [0, 0, 0, 0] },
        // 底部 1 个 PE 接地端子 (从第 2 个脚垂直向下引出)
        { g: "bottom", ids: ["PE"], xs: [60], ys: [25] }
    ]
};

// 连接定义点 
// 特征：穿过导线的 45° 红色斜切划线 + 旁边文字 "L2-1"
SYMBOL_DEFS.Connection_Def_Point = {
    width: 20,
    height: 20,
    color: "#EF4444",
    markup: [
        { tagName: "line", selector: "slashLine" }, // 45° 红色斜线 (贯穿导线)
        { tagName: "text", selector: "connLabel" }  // 线号/连接文字 (如 L2-1)
    ],
    attrs: c => ({
        // 45° 倾斜短划线 (从 4,4 到 16,16，中心恰好在 10,10 导线相交处)
        slashLine: { x1: 4, y1: 4, x2: 16, y2: 16, stroke: "#EF4444", strokeWidth: 0.5, strokeLinecap: "round" },
        // 标注文字：置于斜线上方偏右，红色等宽字体
        connLabel: {
            text: "L2-1",
            refX: 0, refY: 0,
            x: 18, y: 6,
            fill: "#EF4444",
            fontSize: 9,
            fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "start"
        }
    }),
    defaultAttributes: { "连接代号": "L2-1", "导线截面": "1.5mm²", "导线颜色": "RD" },
    ports: [] // 吸附在导线上，不打断导线
};

// 电缆屏蔽层
// 特征：跑道胶囊形蓝色虚线框 + 左端尖角遮蔽符号 "<"
SYMBOL_DEFS.Cable_Shielding = {
    width: 100,
    height: 30,
    color: "#2563EB",
    markup: [
        { tagName: "rect", selector: "shieldCapsule" }, // 两端半圆的跑道胶囊框
        { tagName: "path", selector: "shieldChevron" }  // 左端尖角符号 "<"
    ],
    attrs: c => ({
        // 胶囊跑道外框 (高 24px, 圆角 rx=12 形成完美两端半圆)
        shieldCapsule: {
            x: 0, y: 3, width: 100, height: 24,
            fill: "transparent",
            stroke: "#2563EB",
            strokeWidth: 0.5,
            strokeDasharray: "5,3", // 蓝色虚线
            rx: 12, ry: 12,
            style: { pointerEvents: "none" } // 内部穿透不阻碍导线
        },
        // 左端黑色粗尖角 "<" (位于 12,15 处)
        shieldChevron: {
            d: "M 12 10 L 6 15 L 12 20",
            fill: "none",
            stroke: "#0F172A",
            strokeWidth: 0.5,
            strokeLinecap: "round",
            strokeLinejoin: "miter"
        }
    }),
    defaultAttributes: { "屏蔽类型": "铜丝编织屏蔽", "接地状态": "单端接地" },
    ports: []
};

// 跳线
SYMBOL_DEFS.Jumper_Marker_Arrow = {
    width: 10,
    height: 10,
    color: "#EF4444",
    defaultDirection: "bottom", // 跳线箭头默认朝下；Tab 键 4 向循环（right→top→left）
    markup: [
        { tagName: "line", selector: "stem" },
        { tagName: "path", selector: "arrowHead" }
    ],
    attrs: c => ({
        stem: { x1: 5, y1: 0, x2: 5, y2: 10, stroke: "#EF4444", strokeWidth: 0.5 },
        arrowHead: {
            d: "M 0 5 L 5 10 L 10 5",
            fill: "none",
            stroke: "#EF4444",
            strokeWidth: 0.5,
            strokeLinecap: "round",
            strokeLinejoin: "round"
        }
    }),
    ports: [
        { g: "left", ids: ["1"], xs: [0], ys: [5] },
        { g: "top", ids: ["2"], xs: [5], ys: [0] },
        { g: "right", ids: ["3"], xs: [10], ys: [5] },
        { g: "bottom", ids: ["4"], xs: [5], ys: [10] }
    ]
};

// 十字接头
SYMBOL_DEFS.Diagonal_Cross_Joint = {
    width: 10,
    height: 10,
    color: "#EF4444",
    defaultDirection: "bottom", // 十字接头默认 0° 朝向；Tab 键 4 向循环
    markup: [
        { tagName: "path", selector: "lightningLine" } 
    ],
    attrs: c => ({
        lightningLine: {
            d: "M 0 5 L 5 10 L 5 0 L 10 5",
            fill: "none",
            stroke: c,
            strokeWidth: 0.5,
            strokeLinecap: "round",
            strokeLinejoin: "miter"
        }
    }),

    ports: [
        { g: "left", ids: ["1"], xs: [0], ys: [5] },
        { g: "top", ids: ["2"], xs: [5], ys: [0] },
        { g: "right", ids: ["3"], xs: [10], ys: [5] },
        { g: "bottom", ids: ["4"], xs: [5], ys: [10] }
    ]
};


// 指示灯通用发生器
function makePilotLightDef(colorName, hexColor) {
    return {
        width: 40,
        height: 60,
        color: hexColor,
        markup: [
            { tagName: "line", selector: "leadIn" },
            { tagName: "line", selector: "leadOut" },
            { tagName: "circle", selector: "lightCircle" },
            { tagName: "line", selector: "cross1" },
            { tagName: "line", selector: "cross2" },
            { tagName: "text", selector: "label" },
            { tagName: "text", selector: "spec" },
        ],
        attrs: c => ({
            leadIn: { x1: 20, y1: 0, x2: 20, y2: 18, stroke: c, strokeWidth: 0.5 },
            leadOut: { x1: 20, y1: 42, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
            // 中间标准指示灯圆圈 (圆心 20, 30, 半径 12)
            lightCircle: { cx: 20, cy: 30, r: 12, fill: "#131929", stroke: c, strokeWidth: 0.5 },
            // 内嵌 ✕ 十字叉
            cross1: { x1: 11.5, y1: 21.5, x2: 28.5, y2: 38.5, stroke: c, strokeWidth: 0.5 },
            cross2: { x1: 11.5, y1: 38.5, x2: 28.5, y2: 21.5, stroke: c, strokeWidth: 0.5 },
            label: { text: "HL", x: 36, y: 25, fill: "#E2E8F0", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
            spec: { text: colorName, x: 36, y: 38, fill: hexColor, fontSize: 8, textAnchor: "start" },
        }),
        defaultAttributes: { 颜色: colorName, 工作电压: "DC24V" },
        ports: [
            // 标准端子 X1, X2 居中锁定在 x = 20
            { g: "top", ids: ["X1"], xs: [20], ys: [0] },
            { g: "bottom", ids: ["X2"], xs: [20], ys: [60] },
        ],
    };
}

// 红、绿、黄三种指示灯
SYMBOL_DEFS.PilotLight_Red = makePilotLightDef("红色", "#EF4444");
SYMBOL_DEFS.PilotLight_Green = makePilotLightDef("绿色", "#10B981");
SYMBOL_DEFS.PilotLight_Yellow = makePilotLightDef("黄色", "#FACC15");

// 开关电源 (220VAC 转 24VDC)
SYMBOL_DEFS.PowerSupply_24V = {
    width: 130,
    height: 80,
    color: "#06B6D4",
    markup: [
        { tagName: "rect", selector: "body" },
        { tagName: "line", selector: "divider" },
        { tagName: "text", selector: "convSymbol" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" },
    ],
    attrs: c => ({
        // ★ 内部透明：用 "transparent" 而不是 "none" ——
        //   transparent 仍然参与 SVG 命中测试，点框内照样能选中元件；none 会让整个内部"漏点"。
        body: { width: 130, height: 80, fill: "transparent", stroke: c, strokeWidth: 0.5, rx: 6, ry: 6 },
        // 中间对角转换分割斜线
        divider: { x1: 10, y1: 70, x2: 120, y2: 10, stroke: "#1E293B", strokeWidth: 0.5 },
        convSymbol: { text: "AC ~     = DC", x: 30, y: 40, fill: "#64748B", fontSize: 9, textAnchor: "left" },
        // 位号 PS1：上提至 y: 26，避开斜线和端子
        label: { text: "PS1", x: 140, y: 80, fill: "#E2E8F0", fontSize: 11, textAnchor: "left", fontWeight: "bold" },
        // 型号规格：放在中心靠下 y: 58，不会压到底部的 +24V/0V
        spec: { text: "24V 5A", x: 140, y: 90, fill: "#94A3B8", fontSize: 8, textAnchor: "left" },
    }),
    defaultAttributes: { 型号: "S8VK-C12024", 输入: "AC220V", 输出: "DC24V 5A" },
    ports: [
        // 顶部输入 (AC 侧)
        { g: "top", ids: ["L", "N", "PE"], xs: [30, 60, 90], ys: [0, 0, 0] },
        // 底部输出 (DC 侧)
        { g: "bottom", ids: ["+24V_1", "+24V_2", "0V_1", "0V_2"], xs: [20, 50, 80, 110], ys: [80, 80, 80, 80] },
    ],
};

//  说明文本框 (固定宽度，自动向下折行) 
SYMBOL_DEFS.TextNote = {
    width: 140,
    height: 50,
    color: "#94A3B8",
    // ★ 自适应文本框：body 用 refWidth/refHeight = 100% 跟随外框，
    //   label 用 refX/refY + textWrap 自动重排。
    //   它已经是"改尺寸即重排"，再叠一层内容缩放会变成双重缩放（字被拉变形），
    //   因此显式退出统一缩放模型。
    ignoreContentScale: true,
    markup: [
        { tagName: "rect", selector: "body" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        body: {
            refWidth: "100%",
            refHeight: "100%",
            fill: "transparent",
            stroke: "#334155",
            strokeWidth: 0.5,
            strokeDasharray: "3,3",
            rx: 3, ry: 3
        },
        label: {
            text: "双击输入工艺说明...",
            // ★★ 2026-10-27 用户实锤「文本还是不居中」——真因不是 anchor，而是 **x/y 没生效**：
            //   X6 的 <text> **不认** `refX: "50%"` 这类百分比（实测文字被排到 cell 原点 (0,0)，
            //   水平偏 -70px、垂直偏 -25px），只认**数值 x/y**。
            //   所以默认值直接给 140×50 的中心 (70,25)；尺寸变化时由
            //   `window.__centerTextNote()`（node:change:size 钩子）按新尺寸重算。
            refX: 0,
            refY: 0,
            x: 70,          // = width / 2
            y: 25,          // = height / 2
            fill: "#E2E8F0",
            fontSize: 11,
            fontFamily: "Arial, sans-serif",
            textAnchor: "middle",
            textVerticalAnchor: "middle",
            textWrap: {
                width: -16,
                breakWord: true
            }
        }
    }),
    defaultAttributes: { 文本类型: "图面说明" },
    ports: []
};

//3P 断路器 (QF)
SYMBOL_DEFS.Breaker_3P = {
    width: 120,
    height: 70,
    color: "#EF4444",
    markup: [
        { tagName: "rect", selector: "body" },
        { tagName: "line", selector: "l1" },
        { tagName: "line", selector: "l2" },
        { tagName: "line", selector: "l3" },
        { tagName: "circle", selector: "d1" },
        { tagName: "circle", selector: "d2" },
        { tagName: "circle", selector: "d3" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" },
    ],
    attrs: c => ({
        body: { width: 120, height: 70, fill: "transparent", stroke: "none" },
        // 三条触点垂直线，间距严格为 40px (4个网格)
        l1: { x1: 20, y1: 15, x2: 20, y2: 45, stroke: c, strokeWidth: 0.5 },
        l2: { x1: 60, y1: 15, x2: 60, y2: 45, stroke: c, strokeWidth: 0.5 },
        l3: { x1: 100, y1: 15, x2: 100, y2: 45, stroke: c, strokeWidth: 0.5 },
        d1: { cx: 20, cy: 15, r: 2.5, fill: c },
        d2: { cx: 60, cy: 15, r: 2.5, fill: c },
        d3: { cx: 100, cy: 15, r: 2.5, fill: c },
        label: { text: "QF", x: 60, y: 58, fill: "#E2E8F0", fontSize: 11, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "", x: 60, y: 68, fill: "#94A3B8", fontSize: 9, textAnchor: "middle" },
    }),
    defaultAttributes: { 型号: "DZ47-63", 额定电流: "16A" },
    ports: [
        // 顶部进线与底部出线全部锁定在 20, 60, 100
        { g: "top", ids: ["L1", "L2", "L3"], xs: [20, 60, 100], ys: [0, 0, 0] },
        { g: "bottom", ids: ["T1", "T2", "T3"], xs: [20, 60, 100], ys: [60, 60, 60] },
    ],
},
  
    // 热过载继电器(FR Auxiliary Contacts) 
    SYMBOL_DEFS.FR_ThermalRelay = {
        width: 120,
        height: 50,
        color: "#10B981",
        markup: [
            // 三相国标弯折热敏元件（类似图形中的梯形或弯钩画法）
            { tagName: "path", selector: "elem1" },
            { tagName: "path", selector: "elem2" },
            { tagName: "path", selector: "elem3" },
            { tagName: "rect", selector: "frame" },
            { tagName: "text", selector: "label" },
            { tagName: "text", selector: "spec" },
            { tagName: "text", selector: "xref" }, // ★ 关联参考（辅助触点分布页）
        ],
        attrs: c => ({
            elem1: { d: "M 20 0 L 20 15 L 26 15 L 26 35 L 20 35 L 20 50", fill: "none", stroke: c, strokeWidth: 0.5 },
            elem2: { d: "M 60 0 L 60 15 L 66 15 L 66 35 L 60 35 L 60 50", fill: "none", stroke: c, strokeWidth: 0.5 },
            elem3: { d: "M 100 0 L 100 15 L 106 15 L 106 35 L 100 35 L 100 50", fill: "none", stroke: c, strokeWidth: 0.5 },
            frame: { x: 10, y: 10, width: 100, height: 30, fill: "none", stroke: c, strokeWidth: 0.5, rx: 2 },

            label: { text: "FR", x: 120, y: 50, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
            spec: { text: "", x: 120, y: 60, fill: "#94A3B8", fontSize: 9, textAnchor: "start" },
            xref: { text: "", x: 120, y: 70, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" },
        }),
        defaultAttributes: { 型号: "JR28-25", 额定电流: "16A" },
        ports: [
            { g: "top", ids: ["L1", "L2", "L3"], xs: [20, 60, 100], ys: [0, 0, 0] },
            { g: "bottom", ids: ["T1", "T2", "T3"], xs: [20, 60, 100], ys: [50, 50, 50] },
        ]
    },

    // 1. FR 常开辅助触点 (FR NO: 97-98)
    SYMBOL_DEFS.FR_Contact_NO = {
        width: 50,
        height: 60,
        color: "#10B981",
        markup: [
            { tagName: "line", selector: "leadTop" },
            { tagName: "line", selector: "leadBottom" },
            { tagName: "path", selector: "thermalMark" },
            { tagName: "line", selector: "tieBar" },
            { tagName: "line", selector: "moving" },
            { tagName: "text", selector: "label" },
            { tagName: "text", selector: "spec" },
            { tagName: "text", selector: "xref" } // ★ 关联参考
        ],
        attrs: c => ({
            leadTop: { x1: 30, y1: 0, x2: 30, y2: 18, stroke: c, strokeWidth: 0.5 },
            leadBottom: { x1: 30, y1: 42, x2: 30, y2: 60, stroke: c, strokeWidth: 0.5 },
            thermalMark: { d: "M 10 20 L 10 30 L 16 30 L 16 36 L 10 36 L 10 46", fill: "none", stroke: c, strokeWidth: 0.5 },
            tieBar: { x1: 16, y1: 33, x2: 24, y2: 33, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },
            // 动合斜触片 (断开状态)
            moving: { x1: 30, y1: 42, x2: 20, y2: 18, stroke: c, strokeWidth: 0.5 },
            label: { text: "FR", x: 12, y: 14, fill: "#38BDF8", fontSize: 11, textAnchor: "middle", fontWeight: "bold" },
            spec: { text: "97-98", x: 42, y: 35, fill: "#94A3B8", fontSize: 8, textAnchor: "start" },
            xref: { text: "", x: 42, y: 47, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" }
        }),
        ports: [
            { g: "top", ids: ["97"], xs: [30], ys: [0] },
            { g: "bottom", ids: ["98"], xs: [30], ys: [60] }
        ]
    };

// 2. FR 常闭辅助触点 (FR NO: 95-96)
SYMBOL_DEFS.FR_Contact_NC = {
    width: 50,
    height: 60,
    color: "#EF4444",
    markup: [
        { tagName: "line", selector: "leadTop" },
        { tagName: "line", selector: "fixedHook" },
        { tagName: "path", selector: "thermalMark" }, // 左侧凹凸热脱扣标记
        { tagName: "line", selector: "tieBar" },      // 机械联动虚线
        { tagName: "line", selector: "blade" },       // 斜搭动断触刀
        { tagName: "line", selector: "leadBottom" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" },
        { tagName: "text", selector: "xref" } // ★ 关联参考
    ],
    attrs: c => ({
        leadTop: { x1: 30, y1: 0, x2: 30, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 顶部向右折角 (30,20 -> 37,20)
        fixedHook: { x1: 30, y1: 20, x2: 37, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 左侧凹凸热脱扣符号
        thermalMark: { d: "M 10 22 L 10 30 L 16 30 L 16 36 L 10 36 L 10 44", fill: "none", stroke: c, strokeWidth: 0.5 },
        // 虚线联动杆穿向动触片
        tieBar: { x1: 16, y1: 33, x2: 34, y2: 33, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },
        // ★ 核心修复：触刀从下端 (30,40) 斜拉向上搭在固定横钩上 (37,20)，呈真实闭合相接态
        blade: { x1: 30, y1: 40, x2: 37, y2: 20, stroke: c, strokeWidth: 0.5 },
        leadBottom: { x1: 30, y1: 40, x2: 30, y2: 60, stroke: c, strokeWidth: 0.5 },
        label: { text: "FR", x: 12, y: 15, fill: "#38BDF8", fontSize: 11, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "95-96", x: 40, y: 35, fill: "#94A3B8", fontSize: 8, textAnchor: "start" },
        xref: { text: "", x: 40, y: 47, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" }
    }),
    ports: [
        { g: "top", ids: ["95"], xs: [30], ys: [0] },
        { g: "bottom", ids: ["96"], xs: [30], ys: [60] }
    ]
};

// 继电器
SYMBOL_DEFS.KA_Relay_Coil = {
    width: 40,
    height: 60,
    color: "#F59E0B",
    markup: [
        { tagName: "line", selector: "leadIn" }, // 上进线
        { tagName: "line", selector: "leadOut" }, // 下出线
        { tagName: "rect", selector: "coil" }, // 线圈矩形框
        { tagName: "line", selector: "slash" }, // 内部对角斜线（标准继电器画法）
        { tagName: "text", selector: "label" }, // 位号 (KA1)
        { tagName: "text", selector: "spec" }, // 规格 (DC24V)
        { tagName: "text", selector: "xref" }, // ★ 关联参考 (触点分布页:列)
    ],
    attrs: c => ({
        // 垂直中心轴锁定在 x = 20 网格线上！
        leadIn: { x1: 20, y1: 0, x2: 20, y2: 15, stroke: c, strokeWidth: 0.5 },
        leadOut: { x1: 20, y1: 45, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
        // 线圈矩形框：宽 24，高 30，居中对称 (x: 8~32, y: 15~45)
        coil: { x: 8, y: 15, width: 24, height: 30, fill: "#131929", stroke: c, strokeWidth: 0.5, rx: 2 },
        slash: { x1: 8.5, y1: 44.5, x2: 31.5, y2: 15.5, stroke: c, strokeWidth: 0.5 },
        // 位号与规格标注在右侧 (避开导线)
        label: { text: "KA", x: 38, y: 25, fill: "#E2E8F0", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "DC24V", x: 38, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" },
        // ★ 关联参考：同一位号在本工程其它页的表示位置（EPLAN 交叉参考）
        xref: { text: "", x: 38, y: 49, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" },
    }),
    defaultAttributes: { 型号: "MY4N-J", 线圈电压: "DC24V" },
    ports: [
        // 顶部引脚 A1 (20, 0)，底部引脚 A2 (20, 60)
        { g: "top", ids: ["A1"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["A2"], xs: [20], ys: [60] },
    ],
},

    SYMBOL_DEFS.KA_Contact_NO = {
        width: 40,
        height: 60,
        color: "#10B981",
        markup: [
            { tagName: "line", selector: "leadTop" },
            { tagName: "line", selector: "leadBottom" },
            { tagName: "line", selector: "movingContact" }, // 动合触头斜线
            { tagName: "circle", selector: "fixedDot" }, // 静触点圆点
            { tagName: "text", selector: "label" },
            { tagName: "text", selector: "spec" },
            { tagName: "text", selector: "xref" }, // ★ 关联参考（线圈所在页）
        ],
        attrs: c => ({
            leadTop: { x1: 20, y1: 0, x2: 20, y2: 20, stroke: c, strokeWidth: 0.5 },
            leadBottom: { x1: 20, y1: 40, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
            // 静触头圆点
            fixedDot: { cx: 20, cy: 20, r: 2, fill: c },
            // 动合触片：处于断开状态，从 (14, 40) 斜向 (14, 18)
            movingContact: { x1: 20, y1: 40, x2: 12, y2: 20, stroke: c, strokeWidth: 0.5 },
            label: { text: "KA", x: 28, y: 26, fill: "#E2E8F0", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
            spec: { text: "NO", x: 28, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" },
            xref: { text: "", x: 28, y: 49, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" },
        }),
        defaultAttributes: { 触点类型: "常开 (NO)", 触点容量: "5A" },
        ports: [
            // 标准引脚号 13 / 14
            { g: "top", ids: ["13"], xs: [20], ys: [0] },
            { g: "bottom", ids: ["14"], xs: [20], ys: [60] },
        ],
    },

    SYMBOL_DEFS.KA_Contact_NC = {
        width: 40,
        height: 60,
        color: "#EF4444",
        markup: [
            { tagName: "line", selector: "leadTop" },
            { tagName: "line", selector: "leadBottom" },
            { tagName: "line", selector: "movingContact" }, // 动断触头斜线
            { tagName: "line", selector: "bridge" }, // 闭合接触片
            { tagName: "circle", selector: "fixedDot" }, // 静触点圆点
            { tagName: "text", selector: "label" },
            { tagName: "text", selector: "spec" },
            { tagName: "text", selector: "xref" }, // ★ 关联参考（线圈所在页）
        ],
        attrs: c => ({
            leadTop: { x1: 20, y1: 0, x2: 20, y2: 20, stroke: c, strokeWidth: 0.5 },
            leadBottom: { x1: 20, y1: 40, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
            fixedDot: { cx: 20, cy: 20, r: 2, fill: c },
            // 动断触片：处于闭合接通状态
            movingContact: { x1: 20, y1: 40, x2: 26, y2: 20, stroke: c, strokeWidth: 0.5 },
            bridge: { x1: 20, y1: 20, x2: 26, y2: 20, stroke: c, strokeWidth: 0.5 },
            label: { text: "KA", x: 32, y: 26, fill: "#E2E8F0", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
            spec: { text: "NC", x: 32, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" },
            xref: { text: "", x: 32, y: 49, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" },
        }),
        defaultAttributes: { 触点类型: "常闭 (NC)", 触点容量: "5A" },
        ports: [
            // 标准引脚号 11 / 12 (或 21 / 22)
            { g: "top", ids: ["11"], xs: [20], ys: [0] },
            { g: "bottom", ids: ["12"], xs: [20], ys: [60] },
        ],
    },

    // (可选) 水平走线版的通电延时线圈
    SYMBOL_DEFS.KT_Coil_OnDelay_H = {
        width: 60,
        height: 40,
        color: "#38BDF8",
        markup: [
            { tagName: "line", selector: "leadLeft" },
            { tagName: "line", selector: "leadRight" },
            { tagName: "rect", selector: "bodyRect" },
            { tagName: "line", selector: "dividerLine" },
            { tagName: "line", selector: "cross1" },
            { tagName: "line", selector: "cross2" },
            { tagName: "text", selector: "label" }
        ],
        attrs: c => ({
            leadLeft: { x1: 0, y1: 20, x2: 20, y2: 20, stroke: c, strokeWidth: 0.5 },
            leadRight: { x1: 40, y1: 20, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },
            bodyRect: { x: 20, y: 5, width: 20, height: 30, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
            dividerLine: { x1: 20, y1: 13, x2: 40, y2: 13, stroke: c, strokeWidth: 0.5 },
            cross1: { x1: 20, y1: 5, x2: 40, y2: 13, stroke: "#EF4444", strokeWidth: 0.5 },
            cross2: { x1: 20, y1: 13, x2: 40, y2: 5, stroke: "#EF4444", strokeWidth: 0.5 },
            label: { text: "KT", x: 30, y: 24, fill: "#E2E8F0", fontSize: 9, textAnchor: "middle", fontWeight: "bold" }
        }),
        ports: [
            { g: "left", ids: ["A1"], xs: [0], ys: [20] },
            { g: "right", ids: ["A2"], xs: [60], ys: [20] }
        ]
    };
   
    // 1. 通电延时线圈 (KT Coil On-Delay)
    SYMBOL_DEFS.KT_Coil_OnDelay = {
        width: 40,
        height: 60,
        color: "#38BDF8",
        markup: [
            { tagName: "line", selector: "leadTop" },
            { tagName: "line", selector: "leadBottom" },
            { tagName: "rect", selector: "bodyRect" },       // 主矩形框
            { tagName: "line", selector: "dividerLine" },    // 顶部小隔间分割线
            { tagName: "line", selector: "cross1" },         // 交叉线 1
            { tagName: "line", selector: "cross2" },         // 交叉线 2
            { tagName: "text", selector: "label" },
            { tagName: "text", selector: "spec" },
            { tagName: "text", selector: "xref" }, // ★ 关联参考
        ],
        attrs: c => ({
            // 上进线与下出线 (x=20)
            leadTop: { x1: 20, y1: 0, x2: 20, y2: 15, stroke: c, strokeWidth: 0.5 },
            leadBottom: { x1: 20, y1: 45, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },

            // 主线圈矩形框 (宽 20, 高 30，居中在 x: 10~30, y: 15~45)
            bodyRect: { x: 10, y: 15, width: 20, height: 30, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

            // 顶部小隔间分割线 (y=23，高 8px 的顶部小框)
            dividerLine: { x1: 10, y1: 23, x2: 30, y2: 23, stroke: c, strokeWidth: 0.5 },

            // 小隔间内部红色交叉打叉 "✕"
            cross1: { x1: 10, y1: 15, x2: 30, y2: 23, stroke: "#EF4444", strokeWidth: 0.5 },
            cross2: { x1: 10, y1: 23, x2: 30, y2: 15, stroke: "#EF4444", strokeWidth: 0.5 },

            // 位号标注
            label: { text: "KT", x: 35, y: 25, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
            spec: { text: "通电延时", x: 35, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" },
            xref: { text: "", x: 35, y: 49, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" }
        }),
        ports: [
            { g: "top", ids: ["A1"], xs: [20], ys: [0] },
            { g: "bottom", ids: ["A2"], xs: [20], ys: [60] }
        ]
    };

// 2. 断电延时线圈 (KT Coil Off-Delay)
SYMBOL_DEFS.KT_Coil_OffDelay = {
    width: 40,
    height: 60,
    color: "#38BDF8",
    markup: [
        { tagName: "line", selector: "leadTop" },
        { tagName: "line", selector: "leadBottom" },
        { tagName: "rect", selector: "bodyRect" },       // 主矩形框
        { tagName: "rect", selector: "fillBlock" },      // 顶部实心填充色块
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" },
        { tagName: "text", selector: "xref" }, // ★ 关联参考
    ],
    attrs: c => ({
        leadTop: { x1: 20, y1: 0, x2: 20, y2: 15, stroke: c, strokeWidth: 0.5 },
        leadBottom: { x1: 20, y1: 45, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },

        // 主线圈下半部矩形框 (x: 10~30, y: 15~45)
        bodyRect: { x: 10, y: 15, width: 20, height: 30, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        // 顶部实心填充色块 (高 8px，完全填满红块，与截图一致)
        fillBlock: { x: 10, y: 15, width: 20, height: 8, fill: "#EF4444", stroke: c, strokeWidth: 0.5 },

        // 位号标注
        label: { text: "KT", x: 35, y: 25, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "断电延时", x: 35, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" },
        xref: { text: "", x: 35, y: 49, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" }
    }),
    ports: [
        { g: "top", ids: ["A1"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["A2"], xs: [20], ys: [60] }
    ]
};

    // 1. 延时闭合动合触点 (通电延时常开 KT NO)    
    SYMBOL_DEFS.KT_NO_OnDelay = {
        width: 60,
        height: 40,
        color: "#10B981",
        markup: [
            { tagName: "line", selector: "leadIn" },
            { tagName: "line", selector: "blade" },       // 动触刀
            { tagName: "path", selector: "delayArc" },    // 延时半圆伞帽 (弧朝上)
            { tagName: "line", selector: "leadOut" },
            { tagName: "text", selector: "label" },
            { tagName: "text", selector: "spec" },
            { tagName: "text", selector: "xref" }, // ★ 关联参考
        ],
        attrs: c => ({
            // 左进线 (0,20 -> 15,20)
            leadIn: { x1: 0, y1: 20, x2: 15, y2: 20, stroke: c, strokeWidth: 0.5 },
            // 动触刀：从 (15,20) 向上挑起到 (35,8)
            blade: { x1: 15, y1: 20, x2: 35, y2: 8, stroke: c, strokeWidth: 0.5 },
            // 延时圆弧：在触刀上端，开口朝下、圆弧朝上凸 (圆心在 27,8, 半径 6)
            // 加上垂直压杆直插触刀
            delayArc: {
                d: "M 21 8 A 6 6 0 0 1 33 8 M 27 2 L 27 13",
                fill: "none",
                stroke: c,
                strokeWidth: 0.5
            },
            // 右静触头出线 (35,20 -> 60,20)
            leadOut: { x1: 35, y1: 20, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },
            label: { text: "KT", x: 70, y: 20, fill: "#E2E8F0", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
            spec: { text: "通电延时NO", x: 70, y: 30, fill: "#94A3B8", fontSize: 7, textAnchor: "start" },
            xref: { text: "", x: 70, y: 40, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" }
        }),
        ports: [
            { g: "left", ids: ["17"], xs: [0], ys: [20] },
            { g: "right", ids: ["18"], xs: [60], ys: [20] }
        ]
    };

// 2. 延时断开动合触点 (断电延时常开 KT NO)
SYMBOL_DEFS.KT_NO_OffDelay = {
    width: 60,
    height: 40,
    color: "#10B981",
    markup: [
        { tagName: "line", selector: "leadIn" },
        { tagName: "line", selector: "blade" },
        { tagName: "path", selector: "delayArc" },    // 延时半圆弧 (碗形开口朝上)
        { tagName: "line", selector: "leadOut" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" },
        { tagName: "text", selector: "xref" }, // ★ 关联参考
    ],
    attrs: c => ({
        leadIn: { x1: 0, y1: 20, x2: 15, y2: 20, stroke: c, strokeWidth: 0.5 },
        blade: { x1: 15, y1: 20, x2: 35, y2: 8, stroke: c, strokeWidth: 0.5 },
        // 延时圆弧：碗状凹面朝上 (圆心在 27,3, 半径 6)
        delayArc: {
            d: "M 21 3 A 6 6 0 0 0 33 3 M 27 9 L 27 13",
            fill: "none",
            stroke: c,
            strokeWidth: 0.5
        },
        leadOut: { x1: 35, y1: 20, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },
        label: { text: "KT", x: 70, y: 20, fill: "#E2E8F0", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "断电延时NO", x: 70, y: 30, fill: "#94A3B8", fontSize: 7, textAnchor: "start" },
        xref: { text: "", x: 70, y: 40, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" }
    }),
    ports: [
        { g: "left", ids: ["27"], xs: [0], ys: [20] },
        { g: "right", ids: ["28"], xs: [60], ys: [20] }
    ]
};

// 3. 延时闭合动断触点 (断电延时常闭 KT NC 55-56)
SYMBOL_DEFS.KT_NC_OffDelay = {
    width: 60,
    height: 50,
    color: "#EF4444",
    markup: [
        { tagName: "line", selector: "leadIn" },      // 左进线
        { tagName: "line", selector: "blade" },       // 动触刀
        { tagName: "path", selector: "delayCup" },    // 碗形圆弧 + 连杆
        { tagName: "path", selector: "rightHook" },   // 右静触头直角搭接线
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" },
        { tagName: "text", selector: "xref" }, // ★ 关联参考
    ],
    attrs: c => ({
        // 1. 左水平进线：(0,20) -> (15,20)
        leadIn: { x1: 0, y1: 20, x2: 15, y2: 20, stroke: c, strokeWidth: 0.5 },

        // 2. 动触刀：从 (15,20) 斜向右下切过并延伸至 (38,34)
        blade: { x1: 15, y1: 20, x2: 38, y2: 34, stroke: c, strokeWidth: 0.5 },

        // 3. ★ 核心修复：碗形圆弧 (开口朝上) + 垂直连杆直插斜刀！
        //    M 21 8 A 6 6 0 0 0 33 8 : 绘制顶部开口朝上的碗形凹弧
        //    M 27 14 L 27 27.5 : 垂直顶杆从碗底 (27,14) 笔直插到动触刀背上 (27,27.5)！严丝合缝接通！
        delayCup: {
            d: "M 21 8 A 6 6 0 0 0 33 8 M 27 14 L 27 27.5",
            fill: "none",
            stroke: c,
            strokeWidth: 0.5
        },

        // 4. 右侧静触头：从切点 (35,32) 垂直向上到 (35,20)，水平向右出线到 (60,20)
        //    与动触刀在 (35,32) 处紧紧相切搭接闭合
        rightHook: {
            d: "M 35 32 L 35 20 L 60 20",
            fill: "none",
            stroke: c,
            strokeWidth: 0.5
        },

        // 5. 标注
        label: { text: "KT", x: 70, y: 20, fill: "#E2E8F0", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "断电延时NC", x: 70, y: 30, fill: "#94A3B8", fontSize: 7, textAnchor: "start" },
        xref: { text: "", x: 70, y: 40, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" }
    }),
    ports: [
        { g: "left", ids: ["55"], xs: [0], ys: [20] },
        { g: "right", ids: ["56"], xs: [60], ys: [20] }
    ]
};

// 4. 延时断开动断触点 (通电延时常闭 KT NC)
SYMBOL_DEFS.KT_NC_OnDelay = {
    width: 60,
    height: 50,
    color: "#EF4444",
    markup: [
        { tagName: "line", selector: "leadIn" },      // 左进线
        { tagName: "line", selector: "blade" },       // 斜切动触刀
        { tagName: "path", selector: "delayArc" },    // 开口朝上的延时半圆弧 + 顶杆
        { tagName: "path", selector: "rightHook" },   // 右静触头直角折线
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" },
        { tagName: "text", selector: "xref" }, // ★ 关联参考
    ],
    attrs: c => ({
        // 1. 左水平进线：(0,20) -> (15,20)
        leadIn: { x1: 0, y1: 20, x2: 15, y2: 20, stroke: c, strokeWidth: 0.5 },

        // 2. 斜动触刀：从 (15,20) 斜向右下方长长切出到 (38,34)，穿过闭合点
        blade: { x1: 15, y1: 20, x2: 38, y2: 34, stroke: c, strokeWidth: 0.5 },

        // 3. ★ 核心纠正：开口朝上的延时半圆弧 (碗形凹槽) + 垂直连杆！
        //    M 21 34: 从左侧 (21,34) 起笔
        //    A 6 6 0 0 0 33 34: 逆时针画一段下陷的凹弧到 (33,34) (碗形弧，开口朝上！)
        //    M 27 27 L 27 40: 垂直支杆从触刀背部 (27,27) 稳稳插到圆弧底中心 (27,40)
        delayArc: {
            d: "M 21 34 A 6 6 0 0 0 33 34 M 27 27 L 27 40",
            fill: "none",
            stroke: c,
            strokeWidth: 0.5
        },

        // 4. 右侧静触头：从切点 (35,32) 垂直向上折到 (35,20)，再水平向右引出到 (60,20)
        //    动触刀与静触点在 (35,32) 紧紧贴合闭合！
        rightHook: {
            d: "M 35 32 L 35 20 L 60 20",
            fill: "none",
            stroke: c,
            strokeWidth: 0.5
        },

        // 5. 标注位置避让
        label: { text: "KT", x: 70, y: 20, fill: "#E2E8F0", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "通电延时NC", x: 70, y: 30, fill: "#94A3B8", fontSize: 7, textAnchor: "start" },
        xref: { text: "", x: 70, y: 40, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" }
    }),
    ports: [
        { g: "left", ids: ["65"], xs: [0], ys: [20] },
        { g: "right", ids: ["66"], xs: [60], ys: [20] }
    ]
};

    //  1. 交流接触器 (KM)：线圈
    SYMBOL_DEFS.KM_Contactor_Coil = {
        width: 40,
        height: 50,
        color: "#38BDF8",
        markup: [
            { tagName: "line", selector: "leadTop" },
            { tagName: "rect", selector: "coilBody" },
            { tagName: "line", selector: "leadBottom" },
            { tagName: "text", selector: "label" },
            { tagName: "text", selector: "a1" },
            { tagName: "text", selector: "a2" },
            { tagName: "text", selector: "xref" } // ★ 关联参考（主触点/辅助触点分布页）
        ],
        attrs: c => ({
            leadTop: { x1: 20, y1: 0, x2: 20, y2: 15, stroke: c, strokeWidth: 0.5 },
            // 中间矩形线圈 (18x20)
            coilBody: { x: 10, y: 15, width: 20, height: 20, fill: "none", stroke: c, strokeWidth: 0.5 },
            leadBottom: { x1: 20, y1: 35, x2: 20, y2: 50, stroke: c, strokeWidth: 0.5 },
            // 右侧位号
            label: { text: "KM", x: 28, y: 28, fill: "#38BDF8", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
            a1: { text: "A1", x: 18, y: 10, fill: "#64748B", fontSize: 7, textAnchor: "start" },
            a2: { text: "A2", x: 18, y: 44, fill: "#64748B", fontSize: 7, textAnchor: "start" },
            xref: { text: "", x: 28, y: 42, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" }
        }),
        ports: [
            { g: "top", ids: ["A1"], xs: [20], ys: [0] },
            { g: "bottom", ids: ["A2"], xs: [20], ys: [50] }
        ]
    };

//  2. 交流接触器 (KM)：主触点 
SYMBOL_DEFS.KM_Contactor_Main = {
    width: 120,
    height: 60,
    color: "#F59E0B",
    markup: [
        // 三极主触点垂直进出线与斜拉触片
        { tagName: "line", selector: "in1" }, { tagName: "circle", selector: "d1" }, { tagName: "line", selector: "m1" }, { tagName: "line", selector: "out1" },
        { tagName: "line", selector: "in2" }, { tagName: "circle", selector: "d2" }, { tagName: "line", selector: "m2" }, { tagName: "line", selector: "out2" },
        { tagName: "line", selector: "in3" }, { tagName: "circle", selector: "d3" }, { tagName: "line", selector: "m3" }, { tagName: "line", selector: "out3" },
        { tagName: "line", selector: "tieBar" }, // 三极机械联动虚线
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" },
        { tagName: "text", selector: "xref" }, // ★ 关联参考（线圈所在页）
    ],
    attrs: c => ({
        // L1 (20)
        in1: { x1: 20, y1: 0, x2: 20, y2: 18, stroke: c, strokeWidth: 0.5 },
        d1: { cx: 20, cy: 18, r: 2.5, fill: c },
        m1: { x1: 20, y1: 42, x2: 12, y2: 18, stroke: c, strokeWidth: 0.5 },
        out1: { x1: 20, y1: 42, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
        // L2 (60)
        in2: { x1: 60, y1: 0, x2: 60, y2: 18, stroke: c, strokeWidth: 0.5 },
        d2: { cx: 60, cy: 18, r: 2.5, fill: c },
        m2: { x1: 60, y1: 42, x2: 52, y2: 18, stroke: c, strokeWidth: 0.5 },
        out2: { x1: 60, y1: 42, x2: 60, y2: 60, stroke: c, strokeWidth: 0.5 },
        // L3 (100)
        in3: { x1: 100, y1: 0, x2: 100, y2: 18, stroke: c, strokeWidth: 0.5 },
        d3: { cx: 100, cy: 18, r: 2.5, fill: c },
        m3: { x1: 100, y1: 42, x2: 92, y2: 18, stroke: c, strokeWidth: 0.5 },
        out3: { x1: 100, y1: 42, x2: 100, y2: 60, stroke: c, strokeWidth: 0.5 },
        // 三相虚线联动连杆
        tieBar: { x1: 16, y1: 30, x2: 96, y2: 30, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },
        label: { text: "KM", x: 120, y: 50, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "CJX2-1810", x: 120, y: 60, fill: "#94A3B8", fontSize: 9, textAnchor: "start" },
        xref: { text: "", x: 60, y: 56, fill: "#38BDF8", fontSize: 7.5, textAnchor: "start", fontWeight: "bold" },
    }),
    ports: [
        { g: "top", ids: ["L1", "L2", "L3"], xs: [20, 60, 100], ys: [0, 0, 0] },
        { g: "bottom", ids: ["T1", "T2", "T3"], xs: [20, 60, 100], ys: [60, 60, 60] },
    ]
},

    //  3. 交流接触器 (KM):常开辅助触点
    SYMBOL_DEFS.KM_Contact_NO_V = {
        width: 40,
        height: 60,
        color: "#10B981",
        markup: [
            { tagName: "line", selector: "leadTop" },
            { tagName: "line", selector: "blade" },       // 动触刀
            { tagName: "line", selector: "leadBottom" },
            { tagName: "text", selector: "label" },
            { tagName: "text", selector: "spec" }
        ],
        attrs: c => ({
            // 顶部静触点垂直引线 (20,0 -> 20,20)，干干净净，绝无横折！
            leadTop: { x1: 20, y1: 0, x2: 20, y2: 20, stroke: c, strokeWidth: 0.5 },
            // 动触刀：从下方 (20,40) 向上伸出，斜向左上方 (11,18)，断开角度清晰
            blade: { x1: 20, y1: 40, x2: 11, y2: 18, stroke: c, strokeWidth: 0.5 },
            // 底部引线 (20,40 -> 20,60)
            leadBottom: { x1: 20, y1: 40, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
            label: { text: "KA", x: 26, y: 25, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
            spec: { text: "NO", x: 26, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" }
        }),
        ports: [
            { g: "top", ids: ["13"], xs: [20], ys: [0] },
            { g: "bottom", ids: ["14"], xs: [20], ys: [60] }
        ]
    };

//  4. 交流接触器 (KM):常闭辅助触点
SYMBOL_DEFS.KM_Contact_NC_V = {
    width: 40,
    height: 60,
    color: "#EF4444",
    markup: [
        { tagName: "line", selector: "leadTop" },
        { tagName: "line", selector: "fixedHook" }, // 上部向右折出的接触头
        { tagName: "line", selector: "blade" },     // 斜向搭接的动触刀
        { tagName: "line", selector: "leadBottom" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        leadTop: { x1: 20, y1: 0, x2: 20, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 静触头在 (20,20) 向右伸出 7px 的搭接钩 (20,20 -> 27,20)
        fixedHook: { x1: 20, y1: 20, x2: 27, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 动触刀：从下柱 (20,40) 斜向右上紧紧闭合搭在接触头上 (20,40 -> 27,20)
        blade: { x1: 20, y1: 40, x2: 27, y2: 20, stroke: c, strokeWidth: 0.5 },
        leadBottom: { x1: 20, y1: 40, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
        label: { text: "KA", x: 30, y: 25, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "NC", x: 30, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" }
    }),
    ports: [
        { g: "top", ids: ["11"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["12"], xs: [20], ys: [60] }
    ]
};

// 1. 3极接触器总成一体化符号 (LC1-D09至D95: 线圈 + 3主触头 + 1NO + 1NC)
SYMBOL_DEFS.KM_Contactor_Full = {
    width: 160,
    height: 70,
    color: "#F59E0B",
    markup: [
        // (1) 左侧线圈 (x=15, 宽12, 高18)
        { tagName: "line", selector: "coilIn" },
        { tagName: "rect", selector: "coilBody" },
        { tagName: "line", selector: "coilOut" },
        // (2) 三极主触头 (相距 25px: x=45, 70, 95)
        { tagName: "line", selector: "mIn1" }, { tagName: "path", selector: "mArc1" }, { tagName: "line", selector: "mBlade1" }, { tagName: "line", selector: "mOut1" },
        { tagName: "line", selector: "mIn2" }, { tagName: "path", selector: "mArc2" }, { tagName: "line", selector: "mBlade2" }, { tagName: "line", selector: "mOut2" },
        { tagName: "line", selector: "mIn3" }, { tagName: "path", selector: "mArc3" }, { tagName: "line", selector: "mBlade3" }, { tagName: "line", selector: "mOut3" },
        // (3) 常开辅助触点 13-14 (x=120)
        { tagName: "line", selector: "noIn" }, { tagName: "line", selector: "noBlade" }, { tagName: "line", selector: "noOut" },
        // (4) 常闭辅助触点 21-22 (x=145)
        { tagName: "line", selector: "ncIn" }, { tagName: "line", selector: "ncBlade" }, { tagName: "line", selector: "ncOut" },
        // (5) 贯穿全宽的水平机械联动虚线
        { tagName: "line", selector: "tieBar" },
        // 标号文字
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 线圈 (x=15, y: 0~70)
        coilIn: { x1: 15, y1: 0, x2: 15, y2: 26, stroke: c, strokeWidth: 0.5 },
        coilBody: { x: 9, y: 26, width: 12, height: 18, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        coilOut: { x1: 15, y1: 44, x2: 15, y2: 70, stroke: c, strokeWidth: 0.5 },

        // 主触头 1/L1 - 2/T1 (x=45) 带半圆弧
        mIn1: { x1: 45, y1: 0, x2: 45, y2: 33, stroke: c, strokeWidth: 0.5 },
        mArc1: { d: "M 45 24 A 4 4 0 0 0 45 32", fill: "none", stroke: c, strokeWidth: 0.5 },
        mBlade1: { x1: 45, y1: 46, x2: 31, y2: 26, stroke: c, strokeWidth: 0.5 },
        mOut1: { x1: 45, y1: 46, x2: 45, y2: 70, stroke: c, strokeWidth: 0.5 },

        // 主触头 3/L2 - 4/T2 (x=70)
        mIn2: { x1: 70, y1: 0, x2: 70, y2: 33, stroke: c, strokeWidth: 0.5 },
        mArc2: { d: "M 70 24 A 4 4 0 0 0 70 32", fill: "none", stroke: c, strokeWidth: 0.5 },
        mBlade2: { x1: 70, y1: 46, x2: 55, y2: 26, stroke: c, strokeWidth: 0.5 },
        mOut2: { x1: 70, y1: 46, x2: 70, y2: 70, stroke: c, strokeWidth: 0.5 },

        // 主触头 5/L3 - 6/T3 (x=95)
        mIn3: { x1: 95, y1: 0, x2: 95, y2: 33, stroke: c, strokeWidth: 0.5 },
        mArc3: { d: "M 95 24 A 4 4 0 0 0 95 32", fill: "none", stroke: c, strokeWidth: 0.5 },
        mBlade3: { x1: 95, y1: 46, x2: 81, y2: 26, stroke: c, strokeWidth: 0.5 },
        mOut3: { x1: 95, y1: 46, x2: 95, y2: 70, stroke: c, strokeWidth: 0.5 },

        // 辅助常开 NO 13-14 (x=120)
        noIn: { x1: 120, y1: 0, x2: 120, y2: 26, stroke: c, strokeWidth: 0.5 },
        noBlade: { x1: 120, y1: 46, x2: 108, y2: 26, stroke: c, strokeWidth: 0.5 },
        noOut: { x1: 120, y1: 46, x2: 120, y2: 70, stroke: c, strokeWidth: 0.5 },

        // 辅助常闭 NC 21-22 (x=145)
        ncIn: { x1: 145, y1: 0, x2: 145, y2: 26, stroke: c, strokeWidth: 0.5 },
        ncBlade: { x1: 145, y1: 46, x2: 157, y2: 26, stroke: c, strokeWidth: 0.5 },
        ncOut: { x1: 145, y1: 46, x2: 145, y2: 70, stroke: c, strokeWidth: 0.5 },

        // 水平机械联动虚线 (贯穿线圈到辅助触点, y=35)
        tieBar: { x1: 21, y1: 35, x2: 149, y2: 35, stroke: c, strokeWidth: 0.5, strokeDasharray: "3,3" },

        label: { text: "KM1", x: 80, y: 12, fill: "#E2E8F0", fontSize: 11, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "LC1-D09", x: 80, y: 64, fill: "#94A3B8", fontSize: 8, textAnchor: "middle" }
    }),
    ports: [
        // 顶部进线引脚 (y=0)
        { g: "top", ids: ["A1", "1/L1", "3/L2", "5/L3", "13", "21"], xs: [15, 45, 70, 95, 120, 145], ys: [0, 0, 0, 0, 0, 0] },
        // 底部出线引脚 (y=70)
        { g: "bottom", ids: ["A2", "2/T1", "4/T2", "6/T3", "14", "22"], xs: [15, 45, 70, 95, 120, 145], ys: [70, 70, 70, 70, 70, 70] }
    ]
};

// 2. 正装辅助触点模块 LADN11 (1NO + 1NC: 53-54, 61-62)
SYMBOL_DEFS.KM_Aux_LADN11 = {
    width: 50,
    height: 60,
    color: "#38BDF8",
    markup: [
        // NO (x=15)
        { tagName: "line", selector: "noIn" }, { tagName: "line", selector: "noBlade" }, { tagName: "line", selector: "noOut" },
        // NC (x=35)
        { tagName: "line", selector: "ncIn" }, { tagName: "line", selector: "ncBlade" }, { tagName: "line", selector: "ncOut" },
        // 联动虚线
        { tagName: "line", selector: "tieBar" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        noIn: { x1: 15, y1: 0, x2: 15, y2: 22, stroke: c, strokeWidth: 0.5 },
        noBlade: { x1: 15, y1: 38, x2: 7, y2: 21, stroke: c, strokeWidth: 0.5 },
        noOut: { x1: 15, y1: 38, x2: 15, y2: 60, stroke: c, strokeWidth: 0.5 },

        ncIn: { x1: 35, y1: 0, x2: 35, y2: 22, stroke: c, strokeWidth: 0.5 },
        ncBlade: { x1: 35, y1: 38, x2: 42, y2: 22, stroke: c, strokeWidth: 0.5 },
        ncOut: { x1: 35, y1: 38, x2: 35, y2: 60, stroke: c, strokeWidth: 0.5 },

        tieBar: { x1: 11, y1: 30, x2: 39, y2: 30, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },
        label: { text: "LADN11", x: 25, y: 12, fill: "#E2E8F0", fontSize: 8, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: [
        { g: "top", ids: ["53", "61"], xs: [15, 35], ys: [0, 0] },
        { g: "bottom", ids: ["54", "62"], xs: [15, 35], ys: [60, 60] }
    ]
};

// 3. 正装辅助触点模块 LADN20 (2NO: 53-54, 63-64)
SYMBOL_DEFS.KM_Aux_LADN20 = {
    width: 50,
    height: 60,
    color: "#10B981",
    markup: [
        // NO1 (x=15)
        { tagName: "line", selector: "noIn1" }, { tagName: "line", selector: "noBlade1" }, { tagName: "line", selector: "noOut1" },
        // NO2 (x=35)
        { tagName: "line", selector: "noIn2" }, { tagName: "line", selector: "noBlade2" }, { tagName: "line", selector: "noOut2" },
        { tagName: "line", selector: "tieBar" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        noIn1: { x1: 15, y1: 0, x2: 15, y2: 22, stroke: c, strokeWidth: 0.5 },
        noBlade1: { x1: 15, y1: 38, x2: 7, y2: 21, stroke: c, strokeWidth: 0.5 },
        noOut1: { x1: 15, y1: 38, x2: 15, y2: 60, stroke: c, strokeWidth: 0.5 },

        noIn2: { x1: 35, y1: 0, x2: 35, y2: 22, stroke: c, strokeWidth: 0.5 },
        noBlade2: { x1: 35, y1: 38, x2: 27, y2: 21, stroke: c, strokeWidth: 0.5 },
        noOut2: { x1: 35, y1: 38, x2: 35, y2: 60, stroke: c, strokeWidth: 0.5 },

        tieBar: { x1: 11, y1: 30, x2: 31, y2: 30, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },
        label: { text: "LADN20", x: 25, y: 12, fill: "#E2E8F0", fontSize: 8, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: [
        { g: "top", ids: ["53", "63"], xs: [15, 35], ys: [0, 0] },
        { g: "bottom", ids: ["54", "64"], xs: [15, 35], ys: [60, 60] }
    ]
};

// 4. 正装辅助触点模块 LADN02 (2NC: 51-52, 61-62)
SYMBOL_DEFS.KM_Aux_LADN02 = {
    width: 50,
    height: 60,
    color: "#EF4444",
    markup: [
        // NC1 (x=15)
        { tagName: "line", selector: "ncIn1" },
        { tagName: "line", selector: "crossBar1" }, 
        { tagName: "line", selector: "ncBlade1" },
        { tagName: "line", selector: "ncOut1" },
        // NC2 (x=35)
        { tagName: "line", selector: "ncIn2" },
        { tagName: "line", selector: "crossBar2" }, 
        { tagName: "line", selector: "ncBlade2" },
        { tagName: "line", selector: "ncOut2" },
        { tagName: "line", selector: "tieBar" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        ncIn1: { x1: 15, y1: 0, x2: 15, y2: 22, stroke: c, strokeWidth: 0.5 },
        crossBar1: { x1: 15, y1: 22, x2: 25, y2: 22, stroke: c, strokeWidth: 0.5 },
        ncBlade1: { x1: 15, y1: 38, x2: 22, y2: 20, stroke: c, strokeWidth: 0.5 },
        ncOut1: { x1: 15, y1: 38, x2: 15, y2: 60, stroke: c, strokeWidth: 0.5 },

        ncIn2: { x1: 35, y1: 0, x2: 35, y2: 22, stroke: c, strokeWidth: 0.5 },
        crossBar2: { x1: 35, y1: 22, x2: 45, y2: 22, stroke: c, strokeWidth: 0.5 },
        ncBlade2: { x1: 35, y1: 38, x2: 42, y2: 20, stroke: c, strokeWidth: 0.5 },
        ncOut2: { x1: 35, y1: 38, x2: 35, y2: 60, stroke: c, strokeWidth: 0.5 },

        tieBar: { x1: 18, y1: 30, x2: 38, y2: 30, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },
        label: { text: "LADN02", x: 25, y: 12, fill: "#E2E8F0", fontSize: 8, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: [
        { g: "top", ids: ["51", "61"], xs: [15, 35], ys: [0, 0] },
        { g: "bottom", ids: ["52", "62"], xs: [15, 35], ys: [60, 60] }
    ]
};

// 1. 单相熔断器 (Fuse_1P)
SYMBOL_DEFS.Fuse_1P = {
    width: 60,
    height: 40,
    color: "#FACC15",
    markup: [
        { tagName: "line", selector: "leadLeft" },
        { tagName: "rect", selector: "fuseBody" },
        { tagName: "line", selector: "fuseWire" },
        { tagName: "line", selector: "leadRight" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 左进线与右出线 (y=20)
        leadLeft: { x1: 0, y1: 20, x2: 15, y2: 20, stroke: c, strokeWidth: 0.5 },
        leadRight: { x1: 45, y1: 20, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 矩形熔断管 (宽30, 高14)
        fuseBody: { x: 15, y: 13, width: 30, height: 14, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        // 贯穿熔断器的中轴熔体线
        fuseWire: { x1: 15, y1: 20, x2: 45, y2: 20, stroke: c, strokeWidth: 0.5 },
        label: { text: "FU", x: 30, y: 8, fill: "#E2E8F0", fontSize: 10, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "2A", x: 30, y: 36, fill: "#94A3B8", fontSize: 8, textAnchor: "middle" }
    }),
    ports: [
        { g: "left", ids: ["1"], xs: [0], ys: [20] },
        { g: "right", ids: ["2"], xs: [60], ys: [20] }
    ]
};

// 2. 三相熔断器 (Fuse_3P)
SYMBOL_DEFS.Fuse_3P = {
    width: 120,
    height: 60,
    color: "#FACC15",
    markup: [
        // 三个独立的长条保险丝线圈/管体，相间距严格为 40px (20, 60, 100)
        { tagName: "line", selector: "in1" },
        { tagName: "rect", selector: "body1" },
        { tagName: "line", selector: "fuseWire1" },
        { tagName: "line", selector: "out1" },
        { tagName: "line", selector: "in2" },
        { tagName: "rect", selector: "body2" },
        { tagName: "line", selector: "fuseWire2" },

        { tagName: "line", selector: "out2" },
        { tagName: "line", selector: "in3" },
        { tagName: "rect", selector: "body3" },
        { tagName: "line", selector: "fuseWire3" },

        { tagName: "line", selector: "out3" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" },
    ],
    attrs: c => ({
        // L1 极 (x=20)
        in1: { x1: 20, y1: 0, x2: 20, y2: 15, stroke: c, strokeWidth: 0.5 },
        body1: { x: 14, y: 15, width: 12, height: 30, fill: "none", stroke: c, strokeWidth: 0.5 },
        fuseWire1: { x1: 20, y1: 15, x2: 20, y2: 45, stroke: c, strokeWidth: 0.5 },
        out1: { x1: 20, y1: 45, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
        // L2 极 (x=60)
        in2: { x1: 60, y1: 0, x2: 60, y2: 15, stroke: c, strokeWidth: 0.5 },
        body2: { x: 54, y: 15, width: 12, height: 30, fill: "none", stroke: c, strokeWidth: 0.5 },
        fuseWire2: { x1: 60, y1: 15, x2: 60, y2: 45, stroke: c, strokeWidth: 0.5 },
        out2: { x1: 60, y1: 45, x2: 60, y2: 60, stroke: c, strokeWidth: 0.5 },
        // L3 极 (x=100)
        in3: { x1: 100, y1: 0, x2: 100, y2: 15, stroke: c, strokeWidth: 0.5 },
        body3: { x: 94, y: 15, width: 12, height: 30, fill: "none", stroke: c, strokeWidth: 0.5 },
        fuseWire3: { x1: 100, y1: 15, x2: 100, y2: 45, stroke: c, strokeWidth: 0.5 },
        out3: { x1: 100, y1: 45, x2: 100, y2: 60, stroke: c, strokeWidth: 0.5 },
        // 标注
        label: { text: "FU1", x: 120, y: 60, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "RT18-32", x: 120, y: 70, fill: "#94A3B8", fontSize: 9, textAnchor: "start" },
    }),
    ports: [
        { g: "top", ids: ["L1", "L2", "L3"], xs: [20, 60, 100], ys: [0, 0, 0] },
        { g: "bottom", ids: ["T1", "T2", "T3"], xs: [20, 60, 100], ys: [60, 60, 60] },
    ]
},

    // 1. 常闭按钮 (SB 常闭 NC 11-12)
    SYMBOL_DEFS.Button_NC = {
        width: 40,
        height: 60,
        color: "#EF4444",
        markup: [
            { tagName: "line", selector: "leadTop" },
            { tagName: "line", selector: "fixedContact" }, // 上静触头横搭边
            { tagName: "line", selector: "blade" },        // 真实闭合的动触刀
            { tagName: "path", selector: "buttonCap" },    // 按钮蘑菇头与压杆
            { tagName: "line", selector: "leadBottom" },
            { tagName: "text", selector: "label" },
            { tagName: "text", selector: "spec" }
        ],
        attrs: c => ({
            // 1. 顶部垂直进线：轴线锁定在 x=20 (0 -> 18)
            leadTop: { x1: 20, y1: 0, x2: 20, y2: 19, stroke: c, strokeWidth: 0.5 },

            // 2. 上静触头：在 (20,18) 处向右折出 6px 的接触平台 (20,18 -> 26,18)
            fixedContact: { x1: 20, y1: 18, x2: 30, y2: 18, stroke: c, strokeWidth: 0.5 },

            // 3. ★ 核心闭合触刀：从下方 (20,40) 斜拉向上，准确搭在静触头上 (26,18)！
            //    端点完全重合，呈现完美的物理接通闭合状态！
            blade: { x1: 20, y1: 40, x2: 27, y2: 15, stroke: c, strokeWidth: 0.5 },

            // 4. ★ 按钮蘑菇头操作柄：正对动触头上方！
            //    横盖帽在上方 (y=24)，压杆垂直向下指向触刀，表示“向下按压即断开”
            buttonCap: { d: "M 8 22 L 8 38 M 8 30 L 16 30", stroke: c, strokeWidth: 0.5 },

            // 5. 底部垂直出线：轴线锁定在 x=20 (40 -> 60)
            leadBottom: { x1: 20, y1: 39, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },

            // 6. 文字标注避让（放右侧，不遮挡按钮）
            label: { text: "SB1", x: 30, y: 25, fill: "#E2E8F0", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
            spec: { text: "停止", x: 30, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" }
        }),
        ports: [
            { g: "top", ids: ["11"], xs: [20], ys: [0] },
            { g: "bottom", ids: ["12"], xs: [20], ys: [60] }
        ]
    };

// 2. 常开按钮 (SB 常开 NC 13-14)
SYMBOL_DEFS.Button_NO = {
    width: 60,
    height: 60,
    color: "#10B981",
    markup: [
        { tagName: "line", selector: "leadTop" },
        { tagName: "line", selector: "leadBottom" },
        { tagName: "path", selector: "buttonCap" },
        { tagName: "line", selector: "moving" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        leadTop: { x1: 30, y1: 0, x2: 30, y2: 18, stroke: c, strokeWidth: 0.5 },
        leadBottom: { x1: 30, y1: 42, x2: 30, y2: 60, stroke: c, strokeWidth: 0.5 },
        buttonCap: { d: "M 8 22 L 8 38 M 8 30 L 16 30", stroke: c, strokeWidth: 0.5 },
        // 动合斜片 (处于断开角度)
        moving: { x1: 30, y1: 42, x2: 17, y2: 18, stroke: c, strokeWidth: 0.5 },
        label: { text: "SB2", x: 4, y: 15, fill: "#E2E8F0", fontSize: 10, textAnchor: "end", fontWeight: "bold" }
    }),
    ports: [
        { g: "top", ids: ["13"], xs: [30], ys: [0] },
        { g: "bottom", ids: ["14"], xs: [30], ys: [60] }
    ]
};

// 2. 急停按钮 (E-Stop 动断常闭 NC) —— 完全还原图2
SYMBOL_DEFS.Button_EStop = {
    width: 60,
    height: 40,
    color: "#EF4444",
    markup: [
        { tagName: "line", selector: "leadLeft" },    // 左引线
        { tagName: "line", selector: "blade" },       // 斜切闭合触刀
        { tagName: "path", selector: "hookRight" },   // 右侧折头引出线
        { tagName: "path", selector: "mushroomCap" }, // 顶部蘑菇头压盖
        { tagName: "line", selector: "tieRod" },      // 黄色虚线连杆
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 左进线水平引入 (0,25 -> 15,25)
        leadLeft: { x1: 0, y1: 25, x2: 15, y2: 25, stroke: c, strokeWidth: 0.5 },

        // 斜切常闭触刀：从 (15,25) 斜切穿过 (33,35)
        blade: { x1: 15, y1: 25, x2: 33, y2: 35, stroke: c, strokeWidth: 0.5 },

        // 右静触头：从 (30,35) 垂直向上到 (30,25)，再水平引出到右端 (60,25)
        hookRight: { d: "M 30 35 L 30 25 L 60 25", fill: "none", stroke: c, strokeWidth: 0.5 },

        // 顶部急停蘑菇头操作帽 (M 20 12 H 30 且两端垂直向下弯钩 5px)
        mushroomCap: { d: "M 20 12 L 20 7 L 30 7 L 30 12", fill: "none", stroke: c, strokeWidth: 0.5 },

        // ★ 黄色机械联动虚线顶杆：从蘑菇头底部中点垂直连接到动触刀背上
        tieRod: { x1: 25, y1: 7, x2: 25, y2: 31, stroke: "#FACC15", strokeWidth: 0.5, strokeDasharray: "2,2" },

        label: { text: "SB", x: 10, y: 12, fill: "#E2E8F0", fontSize: 10, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "急停", x: 45, y: 12, fill: "#EF4444", fontSize: 8, textAnchor: "middle" }
    }),
    ports: [
        { g: "left", ids: ["11"], xs: [0], ys: [25] },
        { g: "right", ids: ["12"], xs: [60], ys: [25] }
    ]
};
  
    // 4. 隔离开关 / 负荷开关 (QS 3P)
    SYMBOL_DEFS.Switch_QS = {
        width: 80,
        height: 70,
        color: "#38BDF8",
        markup: [
            // 三极进线、刀闸动触点与出线
            { tagName: "line", selector: "in1" }, { tagName: "line", selector: "sw1" }, { tagName: "line", selector: "out1" },
            { tagName: "line", selector: "in2" }, { tagName: "line", selector: "sw2" }, { tagName: "line", selector: "out2" },
            { tagName: "line", selector: "in3" }, { tagName: "line", selector: "sw3" }, { tagName: "line", selector: "out3" },
            // 机械联动虚线与手柄操作符
            { tagName: "line", selector: "tieBar" },
            { tagName: "line", selector: "handle" },
            { tagName: "text", selector: "label" }
        ],
        attrs: c => ({
            // L1 极 (y=15)
            in1: { x1: 0, y1: 15, x2: 25, y2: 15, stroke: c, strokeWidth: 0.5 },
            sw1: { x1: 25, y1: 22, x2: 45, y2: 15, stroke: c, strokeWidth: 0.5 },
            out1: { x1: 45, y1: 15, x2: 80, y2: 15, stroke: c, strokeWidth: 0.5 },

            // L2 极 (y=35)
            in2: { x1: 0, y1: 35, x2: 25, y2: 35, stroke: c, strokeWidth: 0.5 },
            sw2: { x1: 25, y1: 42, x2: 45, y2: 35, stroke: c, strokeWidth: 0.5 },
            out2: { x1: 45, y1: 35, x2: 80, y2: 35, stroke: c, strokeWidth: 0.5 },

            // L3 极 (y=55)
            in3: { x1: 0, y1: 55, x2: 25, y2: 55, stroke: c, strokeWidth: 0.5 },
            sw3: { x1: 25, y1: 62, x2: 45, y2: 55, stroke: c, strokeWidth: 0.5 },
            out3: { x1: 45, y1: 55, x2: 80, y2: 55, stroke: c, strokeWidth: 0.5 },

            // 垂直联动虚线
            tieBar: { x1: 35, y1: 18, x2: 35, y2: 68, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },
            // 底部操作手柄横线 "T"
            handle: { x1: 30, y1: 68, x2: 40, y2: 68, stroke: c, strokeWidth: 0.5 },
            label: { text: "QS", x: 40, y: 10, fill: "#E2E8F0", fontSize: 11, textAnchor: "middle", fontWeight: "bold" }
        }),
        ports: [
            { g: "left", ids: ["L1", "L2", "L3"], xs: [0, 0, 0], ys: [15, 35, 55] },
            { g: "right", ids: ["T1", "T2", "T3"], xs: [80, 80, 80], ys: [15, 35, 55] }
        ]
    };

// ★ 2026-10-25 用户要求：垂直版辅助触点（top:13 / bottom:14），用于竖排控制回路的自锁并联
//   说明：文件 1599/1627 处的垂直版曾写在未执行的作用域里（从未注册），这里在顶层重新定义。
SYMBOL_DEFS.KM_Contact_NO_V = {
    width: 40,
    height: 60,
    color: "#10B981",
    markup: [
        { tagName: "line", selector: "leadTop" },
        { tagName: "line", selector: "blade" },
        { tagName: "line", selector: "leadBottom" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        leadTop: { x1: 20, y1: 0, x2: 20, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 动触刀：从下限 40 向上斜挑到 11,18（断开态，与竖排符号风格一致）
        blade: { x1: 20, y1: 40, x2: 11, y2: 18, stroke: c, strokeWidth: 0.5 },
        leadBottom: { x1: 20, y1: 40, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
        label: { text: "KM", x: 26, y: 25, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "NO", x: 26, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" }
    }),
    ports: [
        { g: "top", ids: ["13"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["14"], xs: [20], ys: [60] }
    ]
};

SYMBOL_DEFS.KM_Contact_NC_V = {
    width: 40,
    height: 60,
    color: "#EF4444",
    markup: [
        { tagName: "line", selector: "leadTop" },
        { tagName: "line", selector: "fixedHook" },
        { tagName: "line", selector: "blade" },
        { tagName: "line", selector: "leadBottom" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        leadTop: { x1: 20, y1: 0, x2: 20, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 固定钩：上部向右折出（常闭触点的静触点）
        fixedHook: { x1: 20, y1: 20, x2: 28, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 动触刀：闭合态贴着静触点
        blade: { x1: 20, y1: 40, x2: 28, y2: 20, stroke: c, strokeWidth: 0.5 },
        leadBottom: { x1: 20, y1: 40, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
        label: { text: "KM", x: 32, y: 25, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "NC", x: 32, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" }
    }),
    ports: [
        { g: "top", ids: ["11"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["12"], xs: [20], ys: [60] }
    ]
};

// 1. 接触器动断触点 (KM 常开 NO)
SYMBOL_DEFS.KM_Contact_NO = {
    width: 60,
    height: 40,
    color: "#10B981",
    markup: [
        { tagName: "line", selector: "leadIn" },
        { tagName: "line", selector: "blade" },            // 加长动触刀
        { tagName: "path", selector: "closedSemiCircle" }, // 封闭半圆
        { tagName: "line", selector: "leadOut" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "xref" } // ★ 关联参考（线圈所在页）
    ],
    attrs: c => ({
        // 左进线长 15px (0,20 -> 15,20)
        leadIn: { x1: 0, y1: 20, x2: 15, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 动触刀加长：从 15,20 向上昂扬挑起，斜拉至 34,7 (斜长约 23px，气势舒展)
        blade: { x1: 15, y1: 20, x2: 34, y2: 7, stroke: c, strokeWidth: 0.5 },
        // 封闭半圆：起点(35,20)，圆弧半径r=5朝上凸起，到底部(45,20)，再封底回到(35,20)
        closedSemiCircle: {
            d: "M 35 20 A 5 5 0 0 1 45 20 L 35 20 Z",
            fill: "#0A0E1A",
            stroke: c,
            strokeWidth: 0.5
        },
        // 右出线 (45,20 -> 60,20)
        leadOut: { x1: 45, y1: 20, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },
        label: { text: "KM", x: 30, y: 4, fill: "#E2E8F0", fontSize: 10, textAnchor: "middle", fontWeight: "bold" },
        xref: { text: "", x: 30, y: 36, fill: "#38BDF8", fontSize: 7.5, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: [
        { g: "left", ids: ["13"], xs: [0], ys: [20] },
        { g: "right", ids: ["14"], xs: [60], ys: [20] }
    ]
};

// 2. 接触器动断触点 (KM 常闭 NC)
SYMBOL_DEFS.KM_Contact_NC = {
    width: 60,
    height: 40,
    color: "#EF4444",
    markup: [
        { tagName: "line", selector: "leadIn" },
        { tagName: "line", selector: "blade" },            // 斜拉动触杆
        { tagName: "line", selector: "crossBar" },         // ★ 补上：相切处的竖短线
        { tagName: "path", selector: "closedSemiCircle" }, // 封闭半圆
        { tagName: "line", selector: "leadOut" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "xref" } // ★ 关联参考（线圈所在页）
    ],
    attrs: c => ({
        // 左进线 (0,20 -> 15,20)
        leadIn: { x1: 0, y1: 20, x2: 15, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 斜拉触杆：从 (15,20) 昂起到半圆左顶 (33,12)
        blade: { x1: 15, y1: 20, x2: 33, y2: 12, stroke: c, strokeWidth: 0.5 },
        // ★ 核心修复：竖切短线 (x=33, 从 y=8 到 y=20)，紧紧卡在半圆弧左侧相切并封闭接地！
        crossBar: { x1: 33, y1: 8, x2: 33, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 封闭半圆 (33,20 -> 43,20)
        closedSemiCircle: {
            d: "M 33 20 A 5 5 0 0 1 43 20 L 33 20 Z",
            fill: "#0A0E1A",
            stroke: c,
            strokeWidth: 0.5
        },
        // 右出线 (43,20 -> 60,20)
        leadOut: { x1: 43, y1: 20, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },
        label: { text: "KM", x: 30, y: 4, fill: "#E2E8F0", fontSize: 10, textAnchor: "middle", fontWeight: "bold" },
        xref: { text: "", x: 30, y: 36, fill: "#38BDF8", fontSize: 7.5, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: [
        { g: "left", ids: ["21"], xs: [0], ys: [20] },
        { g: "right", ids: ["22"], xs: [60], ys: [20] }
    ]
};

// 1. 单极断路器 (Breaker_1P / QF 1P)
SYMBOL_DEFS.Breaker_1P = {
    width: 40,
    height: 60,
    color: "#EF4444",
    markup: [
        { tagName: "line", selector: "inLine" },
        // 自动脱扣 "✕" 符号
        { tagName: "line", selector: "cross1" },
        { tagName: "line", selector: "cross2" },
        // 动触头刀闸与下出线
        { tagName: "line", selector: "blade" },
        { tagName: "line", selector: "outLine" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 进线 (中心轴 x=20)
        inLine: { x1: 20, y1: 0, x2: 20, y2: 20, stroke: c, strokeWidth: 0.5 },
        // "✕" 符号 (中心在 20, 20)
        cross1: { x1: 16.5, y1: 16.5, x2: 23.5, y2: 23.5, stroke: c, strokeWidth: 0.5 },
        cross2: { x1: 16.5, y1: 23.5, x2: 23.5, y2: 16.5, stroke: c, strokeWidth: 0.5 },
        // 触刀 (从下触点 20,38 斜拉向左上 12,20)
        blade: { x1: 20, y1: 38, x2: 11, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 出线
        outLine: { x1: 20, y1: 38, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
        label: { text: "QF", x: 28, y: 25, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "16A", x: 28, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" }
    }),
    ports: [
        { g: "top", ids: ["1"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["2"], xs: [20], ys: [60] }
    ]
};

// 2. 双极断路器 (Breaker_2P / QF 2P)
SYMBOL_DEFS.Breaker_2P = {
    width: 80,
    height: 60,
    color: "#EF4444",
    markup: [
        // L1 极
        { tagName: "line", selector: "in1" }, { tagName: "line", selector: "c1_1" }, { tagName: "line", selector: "c1_2" },
        { tagName: "line", selector: "b1" }, { tagName: "line", selector: "out1" },
        // L2 极
        { tagName: "line", selector: "in2" }, { tagName: "line", selector: "c2_1" }, { tagName: "line", selector: "c2_2" },
        { tagName: "line", selector: "b2" }, { tagName: "line", selector: "out2" },
        // 联动虚线
        { tagName: "line", selector: "tieBar" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // L1 (x=20)
        in1: { x1: 20, y1: 0, x2: 20, y2: 20, stroke: c, strokeWidth: 0.5 },
        c1_1: { x1: 16.5, y1: 16.5, x2: 23.5, y2: 23.5, stroke: c, strokeWidth: 0.5 },
        c1_2: { x1: 16.5, y1: 23.5, x2: 23.5, y2: 16.5, stroke: c, strokeWidth: 0.5 },
        b1: { x1: 20, y1: 38, x2: 11, y2: 20, stroke: c, strokeWidth: 0.5 },
        out1: { x1: 20, y1: 38, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },

        // L2 (x=60)
        in2: { x1: 60, y1: 0, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },
        c2_1: { x1: 56.5, y1: 16.5, x2: 63.5, y2: 23.5, stroke: c, strokeWidth: 0.5 },
        c2_2: { x1: 56.5, y1: 23.5, x2: 63.5, y2: 16.5, stroke: c, strokeWidth: 0.5 },
        b2: { x1: 60, y1: 38, x2: 51, y2: 20, stroke: c, strokeWidth: 0.5 },
        out2: { x1: 60, y1: 38, x2: 60, y2: 60, stroke: c, strokeWidth: 0.5 },

        // 联动虚线 (穿过刀闸)
        tieBar: { x1: 16, y1: 29, x2: 56, y2: 29, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },
        label: { text: "QF", x: 72, y: 25, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "C16", x: 72, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" }
    }),
    ports: [
        { g: "top", ids: ["1", "3"], xs: [20, 60], ys: [0, 0] },
        { g: "bottom", ids: ["2", "4"], xs: [20, 60], ys: [60, 60] }
    ]
};

// 3. 三极断路器 (Breaker_3P / QF 3P)
SYMBOL_DEFS.Breaker_3P = {
    width: 120,
    height: 60,
    color: "#EF4444",
    markup: [
        // L1
        { tagName: "line", selector: "in1" }, { tagName: "line", selector: "c1_1" }, { tagName: "line", selector: "c1_2" },
        { tagName: "line", selector: "b1" }, { tagName: "line", selector: "out1" },
        // L2
        { tagName: "line", selector: "in2" }, { tagName: "line", selector: "c2_1" }, { tagName: "line", selector: "c2_2" },
        { tagName: "line", selector: "b2" }, { tagName: "line", selector: "out2" },
        // L3
        { tagName: "line", selector: "in3" }, { tagName: "line", selector: "c3_1" }, { tagName: "line", selector: "c3_2" },
        { tagName: "line", selector: "b3" }, { tagName: "line", selector: "out3" },
        // 贯通联动虚线
        { tagName: "line", selector: "tieBar" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // L1 (20)
        in1: { x1: 20, y1: 0, x2: 20, y2: 20, stroke: c, strokeWidth: 0.5 },
        c1_1: { x1: 16.5, y1: 16.5, x2: 23.5, y2: 23.5, stroke: c, strokeWidth: 0.5 },
        c1_2: { x1: 16.5, y1: 23.5, x2: 23.5, y2: 16.5, stroke: c, strokeWidth: 0.5 },
        b1: { x1: 20, y1: 38, x2: 11, y2: 20, stroke: c, strokeWidth: 0.5 },
        out1: { x1: 20, y1: 38, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },

        // L2 (60)
        in2: { x1: 60, y1: 0, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },
        c2_1: { x1: 56.5, y1: 16.5, x2: 63.5, y2: 23.5, stroke: c, strokeWidth: 0.5 },
        c2_2: { x1: 56.5, y1: 23.5, x2: 63.5, y2: 16.5, stroke: c, strokeWidth: 0.5 },
        b2: { x1: 60, y1: 38, x2: 51, y2: 20, stroke: c, strokeWidth: 0.5 },
        out2: { x1: 60, y1: 38, x2: 60, y2: 60, stroke: c, strokeWidth: 0.5 },

        // L3 (100)
        in3: { x1: 100, y1: 0, x2: 100, y2: 20, stroke: c, strokeWidth: 0.5 },
        c3_1: { x1: 96.5, y1: 16.5, x2: 103.5, y2: 23.5, stroke: c, strokeWidth: 0.5 },
        c3_2: { x1: 96.5, y1: 23.5, x2: 103.5, y2: 16.5, stroke: c, strokeWidth: 0.5 },
        b3: { x1: 100, y1: 38, x2: 91, y2: 20, stroke: c, strokeWidth: 0.5 },
        out3: { x1: 100, y1: 38, x2: 100, y2: 60, stroke: c, strokeWidth: 0.5 },

        // 穿透三相的联动虚线
        tieBar: { x1: 16, y1: 29, x2: 96, y2: 29, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },
        label: { text: "QF", x: 112, y: 25, fill: "#E2E8F0", fontSize: 11, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "32A", x: 112, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" }
    }),
    ports: [
        { g: "top", ids: ["1", "3", "5"], xs: [20, 60, 100], ys: [0, 0, 0] },
        { g: "bottom", ids: ["2", "4", "6"], xs: [20, 60, 100], ys: [60, 60, 60] }
    ]
};

// 单相交流电动机 (Single-Phase AC Motor / M 1~)
SYMBOL_DEFS.Motor_1P = {
    width: 60,
    height: 40,
    color: "#8B5CF6", // 动力电机紫色
    markup: [
        { tagName: "circle", selector: "motorBody" }, // 电机正圆外壳
        // 两侧向上 U 型弯折进线
        { tagName: "line", selector: "leadLeftH" },   // 左横引线
        { tagName: "line", selector: "leadLeftV" },   // 左垂直向上端子线
        { tagName: "line", selector: "leadRightH" },  // 右横引线
        { tagName: "line", selector: "leadRightV" },  // 右垂直向上端子线
        { tagName: "text", selector: "labelM" },      // 文字 "M"
        { tagName: "text", selector: "labelPhase" },  // 文字 "1~"
        { tagName: "text", selector: "labelTag" },     // 元件位号 M1
        { tagName: "text", selector: "spec" },

    ],
    attrs: c => ({
        // 电机中心圆 (圆心 40,38，半径 16)
        motorBody: { cx: 30, cy: 20, r: 16, fill: "#131929", stroke: c, strokeWidth: 0.5 },

        // 左引出线
        leadLeftH: { x1: 14, y1: 20, x2: 0, y2: 20, stroke: c, strokeWidth: 0.5 },
        leadLeftV: { x1: 0, y1: 20, x2: 0, y2: 0, stroke: c, strokeWidth: 0.5 },

        // 右引出线
        leadRightH: { x1: 46, y1: 20, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },
        leadRightV: { x1: 60, y1: 0, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },

        // 内部标识文字：居中偏上 "M"，居中偏下 "1~"
        labelM: { text: "M", x: 30, y: 10, fill: "#E2E8F0", fontSize: 11, textAnchor: "middle", fontWeight: "bold" },
        labelPhase: { text: "1 ~", x: 30, y: 20, fill: "#E2E8F0", fontSize: 9, textAnchor: "middle" },
        labelTag: { text: "M1", x: 50, y: 30, fill: "#94A3B8", fontSize: 9, textAnchor: "left", fontWeight: "bold" },
        spec: { text: "", x: 50, y: 40, fill: "#94A3B8", fontSize: 9, textAnchor: "left" },

    }),
    defaultAttributes: { 型号: "Y100L-4", 额定功率: "3.0kW" },
    ports: [
        // 顶部两个对称端子接两相电源)
        { g: "top", ids: ["U1", "U2"], xs: [0, 60], ys: [0, 0] },
        // 底部可选接地端
        { g: "bottom", ids: ["PE"], xs: [30], ys: [40] ,textAnchor:"bottom",dy:15}
    ]
};

// 三相电机 (Motor)
SYMBOL_DEFS.Motor_3P = {
    width: 80,
    height: 60,
    color: "#8B5CF6",
    markup: [
        { tagName: "circle", selector: "body" },
        // ★ 2026-10-25 用户要求：电机内部画齿轮（只转齿轮，不转整个元件）
        { tagName: "circle", selector: "gearRing" },   // 齿轮外圈（虚线环，旋转即有齿感）
        { tagName: "circle", selector: "gearHub" },    // 齿轮轴心
        { tagName: "line", selector: "leadLeftV" },   // 左垂直向上端子线
        { tagName: "line", selector: "leadLeftH" },   // 左横引线
        { tagName: "line", selector: "middleV" },     // 中间向上端子线
        { tagName: "line", selector: "leadRightV" },   // 左垂直向上端子线
        { tagName: "line", selector: "leadRightH" },   // 左横引线
        { tagName: "text", selector: "labelM" },      // 文字 "M"
        { tagName: "text", selector: "labelPhase" },  // 文字 "1~"
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" },
    ],
    attrs: c => ({
        // 圆心位于正中心 (60, 40)
        body: { cx: 40, cy: 40, r: 18, fill: "#131929", stroke: c, strokeWidth: 0.5 },
        // 齿轮：外圈虚线环（转动时有齿感）+ 轴心实心点；data-role 供 CSS 动画选择
        gearRing: { cx: 40, cy: 42, r: 8, fill: "none", stroke: c, strokeWidth: 1.3,
                    strokeDasharray: "2.6 1.8", "data-role": "gear" },
        gearHub: { cx: 40, cy: 42, r: 2.6, fill: c, stroke: "none", "data-role": "gear-hub" },
        // 左引出线
        leadLeftV: { x1: 0, y1: 20, x2: 0, y2: 0, stroke: c, strokeWidth: 0.5 },
        leadLeftH: { x1: 0, y1: 20, x2: 27, y2: 28, stroke: c, strokeWidth: 0.5 },

        // 中间引出线
        middleV: { x1: 40, y1: 0, x2: 40, y2: 22, stroke: c, strokeWidth: 0.5 },

        // 右引出线
        leadRightV: { x1: 80, y1: 0, x2: 80, y2: 20, stroke: c, strokeWidth: 0.5 },
        leadRightH: { x1: 80, y1: 20, x2: 53, y2: 28, stroke: c, strokeWidth: 0.5 },

        // 内部标识文字：居中偏上 "M"，居中偏下 "1~"
        labelM: { text: "M", x: 40, y: 25, fill: "#E2E8F0", fontSize: 11, textAnchor: "middle", fontWeight: "bold" },
        labelPhase: { text: "3 ~", x: 40, y: 33, fill: "#E2E8F0", fontSize: 9, textAnchor: "middle" },
        label: { text: "M\n3~", x: 60, y: 50, fill: "#E2E8F0", fontSize: 9, textAnchor: "left", fontWeight: "bold" },
        spec: { text: "", x: 60, y: 60, fill: "#94A3B8", fontSize: 9, textAnchor: "left" },
    }),
    defaultAttributes: { 型号: "Y100L-4", 额定功率: "3.0kW" },
    ports: [
        // 三相垂直完全对齐上面的 FR/KM/QF
        { g: "top", ids: ["U", "V", "W"], xs: [0, 40, 80], ys: [0, 0, 0] },
        { g: "bottom", ids: ["PE"], xs: [40],ys:[60] },
    ],
},

    // 2. 风机 / 风扇 (Fan / M) 
    SYMBOL_DEFS.Fan = {
        width: 60,
        height: 40,
        color: "#38BDF8",
        markup: [
            { tagName: "line", selector: "leadLeft" },    // 左引线
            { tagName: "line", selector: "leadRight" },   // 右引线
            { tagName: "circle", selector: "outerCircle" },// 外保护壳正圆
            { tagName: "path", selector: "blade1" },      // 上桨叶弧
            { tagName: "path", selector: "blade2" },      // 左下桨叶弧
            { tagName: "path", selector: "blade3" },      // 右下桨叶弧
            { tagName: "text", selector: "label" },
            { tagName: "text", selector: "spec" },
        ],
        attrs: c => ({
            // 左右接线端子水平引入 (y=25)
            leadLeft: { x1: 0, y1: 20, x2: 14, y2: 20, stroke: c, strokeWidth: 0.5 },
            leadRight: { x1: 46, y1: 20, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },

            // 外圆：圆心在 (30,25)，半径 16
            outerCircle: { cx: 30, cy: 20, r: 16, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

            // ★ 内部完美交织的三叶桨：由三条圆弧首尾相扣形成的三叶花瓣轮廓
            // ★ 三叶桨：每条叶片由两段圆弧组成，围绕圆心 (30,20) 均匀分布
            // 叶片1：上方，从 (30,6) 到 (30,20) 的弧，再回到 (30,6)
            blade1: {
                d: "M 30 6 A 14 14 0 0 1 30 20 A 14 14 0 0 0 30 6 Z",
                fill: "none", stroke: c, strokeWidth: 0.5
            },
            // 叶片2：左下，从 (17.88,27) 到 (30,20) 的弧，再回到 (17.88,27)
            blade2: {
                d: "M 17.88 27 A 14 14 0 0 1 30 20 A 14 14 0 0 0 17.88 27 Z",
                fill: "none", stroke: c, strokeWidth: 0.5
            },
            // 叶片3：右下，从 (42.12,27) 到 (30,20) 的弧，再回到 (42.12,27)
            blade3: {
                d: "M 42.12 27 A 14 14 0 0 1 30 20 A 14 14 0 0 0 42.12 27 Z",
                fill: "none", stroke: c, strokeWidth: 0.5
            },

            label: { text: "FAN", x: 30, y: 20, fill: "#E2E8F0", fontSize: 9, textAnchor: "right", fontWeight: "bold" },
            spec: { text: "100/5", x: 30, y: 30, fill: "#94A3B8", fontSize: 7, textAnchor: "right" }

        }),
        defaultAttributes: { 型号: "Y100L-4", 额定功率: "3.0kW" },

        ports: [
            { g: "left", ids: ["1"], xs: [0], ys: [20] },
            { g: "right", ids: ["2"], xs: [60], ys: [20] }
        ]
    };

// 3. 电加热元件 / 加热器 (Heater / EH)
SYMBOL_DEFS.Heater_Element = {
    width: 60,
    height: 40,
    color: "#FACC15",
    markup: [
        { tagName: "line", selector: "leadLeft" },    // 左引线
        { tagName: "line", selector: "leadRight" },   // 右引线
        { tagName: "rect", selector: "box" },         // 加热器矩形外壳
        // 内部 3 根红色加热丝栅格
        { tagName: "line", selector: "grid1" },
        { tagName: "line", selector: "grid2" },
        { tagName: "line", selector: "grid3" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 左右接线端子水平居中引入 (y=20)
        leadLeft: { x1: 0, y1: 20, x2: 15, y2: 20, stroke: c, strokeWidth: 0.5 },
        leadRight: { x1: 45, y1: 20, x2: 60, y2: 20, stroke: c, strokeWidth: 0.5 },

        // 加热管矩形框：宽 30, 高 12 (位于 x: 15~45, y: 14~26)
        box: { x: 15, y: 14, width: 30, height: 12, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        // ★ 内部 3 条等间距垂直红色电热丝 (间距 7.5px)
        grid1: { x1: 22.5, y1: 14, x2: 22.5, y2: 26, stroke: "#EF4444", strokeWidth: 0.5 },
        grid2: { x1: 30, y1: 14, x2: 30, y2: 26, stroke: "#EF4444", strokeWidth: 0.5 },
        grid3: { x1: 37.5, y1: 14, x2: 37.5, y2: 26, stroke: "#EF4444", strokeWidth: 0.5 },

        label: { text: "EH", x: 30, y: 9, fill: "#E2E8F0", fontSize: 10, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "2kW", x: 30, y: 36, fill: "#94A3B8", fontSize: 8, textAnchor: "middle" }
    }),
    defaultAttributes: { 型号: "Y100L-4", 额定功率: "3.0kW" },

    ports: [
        { g: "left", ids: ["1"], xs: [0], ys: [20] },
        { g: "right", ids: ["2"], xs: [60], ys: [20] }
    ]
};

SYMBOL_DEFS.VF = {
    name: "ABB ACS510 变频器",
    category: "驱动/变频器",
    width: 180,
    height: 130,   // ★ 110 → 130：左侧 6 个端口要全部落在 10 的倍数格点上（10/30/50/70/90/110）
    color: "#06B6D4",
    markup: [
        { tagName: 'rect', selector: 'body' },
        { tagName: 'text', selector: 'title' },
        { tagName: 'text', selector: 'model' },
        { tagName: 'text', selector: 'power' },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // ★ 内部透明（transparent 保留命中面积，框内仍可点选）；线宽统一 1
        body: { width: 180, height: 130, fill: 'transparent', stroke: '#06B6D4', strokeWidth: 0.5, rx: 4, ry: 4 },
        // ★ 铭牌文字整体让到框中央：上/下边线内 10 有端子号、左/右边线内也有端子号，
        //   中间 x∈[32,148] y∈[22,112] 才是真正的空白带，文字全部落在这里。
        title: { text: 'VF', x: 90, y: 38, fill: '#06B6D4', fontSize: 12, textAnchor: 'middle', fontWeight: 'bold' },
        model: { text: 'ACS510', x: 90, y: 52, fill: '#E2E8F0', fontSize: 10, textAnchor: 'middle' },
        power: { text: '380V', x: 90, y: 64, fill: '#94A3B8', fontSize: 9, textAnchor: 'middle' },
        label: { text: 'VF', x: 90, y: 82, fill: '#E2E8F0', fontSize: 12, textAnchor: 'middle' },
        spec: { text: "2kW", x: 90, y: 94, fill: "#94A3B8", fontSize: 8, textAnchor: "middle" }

    }),
    defaultAttributes: {
        型号: "ACS510-01-031A-4",
        额定功率: "15kW",
        额定电流: "31A",
        输入电压: "3PH AC380V-480V",
        输出频率: "0-500Hz",
        生产厂家: "ABB"
    },
    // ★ 关键：扁平数组，分组用 g，端口名用 ids
    //   ★ 所有坐标都必须是 10 的倍数（网格对齐），并且必须靠 mod_* 端口组的
    //     position:"absolute" 才会被 X6 原样采用（沿边均布的组会忽略这些声明值）。
    ports: [
        // 顶部：R S T PE，x = 30/70/110/150，y = 0
        { g: "top", ids: ["R", "S", "T", "PE"], xs: [30, 70, 110, 150], ys: [0, 0, 0, 0] },
        // 底部：U V W UDC+ BRK，x = 10/50/90/130/170（等距 40），y = 130
        { g: "bottom", ids: ["U", "V", "W", "UDC+", "BRK"], xs: [10, 50, 90, 130, 170], ys: [130, 130, 130, 130, 130] },
        // 左侧：+24V DI1 DI2 DI3 COM AI1，y = 10/30/50/70/90/110（等距 20），x = 0
        { g: "left", ids: ["+24V", "DI1", "DI2", "DI3", "COM", "AI1"], xs: [0, 0, 0, 0, 0, 0], ys: [10, 30, 50, 70, 90, 110] },
        // 右侧：RO1A RO1B RO1C AO1，y = 20/50/80/110（等距 30），x = 180
        { g: "right", ids: ["RO1A", "RO1B", "RO1C", "AO1"], xs: [180, 180, 180, 180], ys: [20, 50, 80, 110] }
    ]
};

SYMBOL_DEFS.QSR = {
    name: "施耐德 ATS48 软启动器",
    category: "驱动/变频类",
    width: 160,
    height: 100,
    color: "#06B6D4",
    markup: [
        { tagName: 'rect', selector: 'body' },
        { tagName: 'text', selector: 'title' },
        { tagName: 'text', selector: 'model' },
        { tagName: 'text', selector: 'power' },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        body: { width: 160, height: 100, rx: 6, ry: 6, fill: 'transparent', stroke: '#06B6D4', strokeWidth: 0.5 },
        title: { text: 'QSR', x: 0, y: 0, fill: '#06B6D4', fontSize: 12, textAnchor: 'middle', fontWeight: 'bold' },
        model: { text: 'ATS48', x: 0, y: 20, fill: '#E2E8F0', fontSize: 10, textAnchor: 'middle' },
        power: { text: '220V', x: 80, y: 76, fill: '#94A3B8', fontSize: 9, textAnchor: 'middle' },
        label: { text: 'VF', x: 90, y: 65, fill: '#E2E8F0', fontSize: 12, textAnchor: 'right' },
        spec: { text: "2kW", x: 90, y: 75, fill: "#94A3B8", fontSize: 8, textAnchor: "right" }

    }),
    defaultAttributes: {
        型号: "ATS48D75Q",
        额定功率: "37kW",
        额定电流: "75A",
        额定电压: "AC380V-415V",
        生产厂家: "施耐德电气 (Schneider)"
    },
    ports: [
        { g: "top", ids: ["1/L1", "3/L2", "5/L3", "PE"], xs: [30, 70, 110, 150], ys: [0, 0, 0, 0] },
        { g: "bottom", ids: ["2/T1", "4/T2", "6/T3"], xs: [40, 80, 120], ys: [100, 100, 100] },
        { g: "left", ids: ["RUN", "STOP", "+24V", "COM"], xs: [0, 0, 0, 0], ys: [30, 50, 70, 90] },
        { g: "right", ids: ["R1A", "R1C", "R2A", "R2C"], xs: [160, 160, 160, 160], ys: [30, 50, 70, 90] }
    ]
};   


// 1. PLC 电源供电模块
SYMBOL_DEFS.PLC_Power = {
    width: 80, height: 30, color: "#6366F1",
    markup: [
        { tagName: "rect", selector: "body" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        body: { x: 0, y: 0, width: 80, height: 30, fill: "transparent", stroke: c, strokeWidth: 0.5, rx: 3 },
        label: { text: "PLC_PWR", x: 90, y: 30, fill: "#E2E8F0", fontSize: 10, textAnchor: "right", fontWeight: "bold" },
        spec: { text: "24V DC IN", x: 90, y: 40, fill: "#94A3B8", fontSize: 8, textAnchor: "right" }
    }),
    ports: [
        { g: "top", ids: ["L+", "M","PE"], xs: [10, 40,70], ys: [0, 0,0] },
    ],
    plcConfig: { isPlc: false }
};


SYMBOL_DEFS.PLC_PowerModule = {
    width: 80,
    height: 40,
    color: "#2563EB",

    markup: [
        // 外框（粉红虚线，左侧两个台阶）
        { tagName: "path", selector: "border" },
        // 底部型号条带分隔线
        { tagName: "line", selector: "divider" },

        // 3 个电源端子圆环
        { tagName: "circle", selector: "term1" },
        { tagName: "circle", selector: "term2" },
        { tagName: "circle", selector: "term3" },

        // 左侧位号 / 型号
        { tagName: "text", selector: "tagA4" },
        { tagName: "text", selector: "tagModelLeft" },

        // 端子编号 -X1 与引脚号 6/7/8
        { tagName: "text", selector: "x1a" },
        { tagName: "text", selector: "x1b" },
        { tagName: "text", selector: "x1c" },
        { tagName: "text", selector: "pin1" },
        { tagName: "text", selector: "pin2" },
        { tagName: "text", selector: "pin3" },

        // 端子上方极性 L+ / M / PE
        { tagName: "text", selector: "pol1" },
        { tagName: "text", selector: "pol2" },
        { tagName: "text", selector: "pol3" },

        // 每个端子下方的绿色型号注释
        { tagName: "text", selector: "lbl1" },
        { tagName: "text", selector: "lbl2" },
        { tagName: "text", selector: "lbl3" },

        // 底部条带型号
        { tagName: "text", selector: "model" },
        { tagName: "text", selector: "type" },
        { tagName: "text", selector: "brand" }
    ],

    attrs: c => ({
        // ---- 外框：从 (3,2) 到 (77,38)，左侧两个台阶 ----
        border: {
            d: "M 3 2 L 77 2 L 77 38 L 3 38 L 3 30 L 5 30 L 5 28 L 3 28 L 3 12 L 5 12 L 5 10 L 3 10 Z",
            fill: "none", stroke: "#FF00FF", strokeWidth: 0.8, strokeDasharray: "4,2"
        },
        divider: { x1: 5, y1: 27, x2: 77, y2: 27, stroke: "#FF00FF", strokeWidth: 0.8, strokeDasharray: "4,2" },

        // ---- 3 个电源端子圆环（间距 20，居中）----
        term1: { cx: 25, cy: 12, r: 2, fill: "none", stroke: "#FF00FF", strokeWidth: 1 },
        term2: { cx: 45, cy: 12, r: 2, fill: "none", stroke: "#FF00FF", strokeWidth: 1 },
        term3: { cx: 65, cy: 12, r: 2, fill: "none", stroke: "#FF00FF", strokeWidth: 1 },

        // ---- 左侧位号 ----
        tagA4: { text: "-A4", x: 2, y: 10, fill: "#2563EB", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        tagModelLeft: { text: "6ES7 288-1ST20-0AA0", x: 2, y: 17, fill: "#84CC16", fontSize: 3.5, textAnchor: "end", textVerticalAnchor: "middle" },

        // ---- 端子编号 -X1（端子左侧）----
        x1a: { text: "-X1", x: 20, y: 12, fill: "#64748B", fontSize: 4, textAnchor: "end", textVerticalAnchor: "middle" },
        x1b: { text: "-X1", x: 40, y: 12, fill: "#64748B", fontSize: 4, textAnchor: "end", textVerticalAnchor: "middle" },
        x1c: { text: "-X1", x: 60, y: 12, fill: "#64748B", fontSize: 4, textAnchor: "end", textVerticalAnchor: "middle" },

        // ---- 引脚号（端子右侧）----
        pin1: { text: "6", x: 30, y: 12, fill: "#64748B", fontSize: 4, textAnchor: "start", textVerticalAnchor: "middle" },
        pin2: { text: "7", x: 50, y: 12, fill: "#64748B", fontSize: 4, textAnchor: "start", textVerticalAnchor: "middle" },
        pin3: { text: "8", x: 70, y: 12, fill: "#64748B", fontSize: 4, textAnchor: "start", textVerticalAnchor: "middle" },

        // ---- 端子上方极性（蓝色）----
        pol1: { text: "L+", x: 25, y: 5, fill: "#2563EB", fontSize: 4.5, textAnchor: "middle", textVerticalAnchor: "middle", fontWeight: "bold" },
        pol2: { text: "M", x: 45, y: 5, fill: "#2563EB", fontSize: 4.5, textAnchor: "middle", textVerticalAnchor: "middle", fontWeight: "bold" },
        pol3: { text: "PE", x: 65, y: 5, fill: "#2563EB", fontSize: 4.5, textAnchor: "middle", textVerticalAnchor: "middle", fontWeight: "bold" },

        // ---- 端子下方绿色型号注释 ----
        lbl1: { text: "6ES7 288-1ST20-0AA0", x: 25, y: 20, fill: "#84CC16", fontSize: 3, textAnchor: "middle", textVerticalAnchor: "middle" },
        lbl2: { text: "6ES7 288-1ST20-0AA0", x: 45, y: 20, fill: "#84CC16", fontSize: 3, textAnchor: "middle", textVerticalAnchor: "middle" },
        lbl3: { text: "6ES7 288-1ST20-0AA0", x: 65, y: 20, fill: "#84CC16", fontSize: 3, textAnchor: "middle", textVerticalAnchor: "middle" },

        // ---- 底部条带 ----
        model: { text: "6ES7288-1ST20-0AA0", x: 8, y: 33, fill: "#2563EB", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle", fontWeight: "bold" },
        type: { text: "CPU ST20", x: 47, y: 33, fill: "#2563EB", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle", fontWeight: "bold" },
        brand: { text: "SIEMENS", x: 75, y: 33, fill: "#2563EB", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle", fontWeight: "bold" }
    }),

    defaultAttributes: {
        型号: "6ES7288-1ST20-0AA0",
        类型: "CPU ST20 电源端子",
        端子数: "3（L+ / M / PE）",
        生产厂家: "SIEMENS"
    },

    // 扁平端口格式
    ports: [
        { g: "top", ids: ["6", "7", "8"], xs: [25, 45, 65], ys: [10, 10, 10] }
    ]
};



SYMBOL_DEFS.PLC_PowerSummary = {
    width: 160,
    height: 40,
    color: "#2563EB",

    markup: [
        // 外框
        { tagName: "path", selector: "border" },

        // ===== 顶部端子（4 个）=====
        { tagName: "circle", selector: "t1" },
        { tagName: "circle", selector: "t2" },
        { tagName: "circle", selector: "t3" },
        { tagName: "circle", selector: "t4" },

        // ===== 底部端子（4 个）=====
        { tagName: "circle", selector: "b1" },
        { tagName: "circle", selector: "b2" },
        { tagName: "circle", selector: "b3" },
        { tagName: "circle", selector: "b4" },

        // 顶部端子标签
        { tagName: "text", selector: "t1x1" },
        { tagName: "text", selector: "t1p" },
        { tagName: "text", selector: "t2x1" },
        { tagName: "text", selector: "t2p" },
        { tagName: "text", selector: "t3x1" },
        { tagName: "text", selector: "t3p" },
        { tagName: "text", selector: "t4x1" },
        { tagName: "text", selector: "t4p" },

        // 底部端子标签
        { tagName: "text", selector: "b1x1" },
        { tagName: "text", selector: "b1p" },
        { tagName: "text", selector: "b2x1" },
        { tagName: "text", selector: "b2p" },
        { tagName: "text", selector: "b3x1" },
        { tagName: "text", selector: "b3p" },
        { tagName: "text", selector: "b4x1" },
        { tagName: "text", selector: "b4p" },

        // 位号 / 型号
        { tagName: "text", selector: "tagA1" },
        { tagName: "text", selector: "tagModel" }
    ],

    attrs: c => ({
        // ---- 外框 (3,3) → (157,37) ----
        border: {
            d: "M 3 3 L 157 3 L 157 37 L 3 37 Z",
            fill: "none", stroke: "#FF00FF", strokeWidth: 0.8, strokeDasharray: "4,2"
        },

        // ---- 顶部端子（y=8，圆环不出边框）----
        t1: { cx: 20, cy: 8, r: 2, fill: "none", stroke: "#FF00FF", strokeWidth: 1 },
        t2: { cx: 105, cy: 8, r: 2, fill: "none", stroke: "#FF00FF", strokeWidth: 1 },
        t3: { cx: 125, cy: 8, r: 2, fill: "none", stroke: "#FF00FF", strokeWidth: 1 },
        t4: { cx: 145, cy: 8, r: 2, fill: "none", stroke: "#FF00FF", strokeWidth: 1 },

        // ---- 底部端子（y=32，圆环不出边框）----
        b1: { cx: 20, cy: 32, r: 2, fill: "none", stroke: "#FF00FF", strokeWidth: 1 },
        b2: { cx: 40, cy: 32, r: 2, fill: "none", stroke: "#FF00FF", strokeWidth: 1 },
        b3: { cx: 60, cy: 32, r: 2, fill: "none", stroke: "#FF00FF", strokeWidth: 1 },
        b4: { cx: 80, cy: 32, r: 2, fill: "none", stroke: "#FF00FF", strokeWidth: 1 },

        // ---- 顶部端子标签 ----
        t1x1: { text: "-X1", x: 16, y: 8, fill: "#64748B", fontSize: 4, textAnchor: "end", textVerticalAnchor: "middle" },
        t1p: { text: "1", x: 24, y: 8, fill: "#64748B", fontSize: 4, textAnchor: "start", textVerticalAnchor: "middle" },
        t2x1: { text: "-X1", x: 101, y: 8, fill: "#64748B", fontSize: 4, textAnchor: "end", textVerticalAnchor: "middle" },
        t2p: { text: "20", x: 109, y: 8, fill: "#64748B", fontSize: 4, textAnchor: "start", textVerticalAnchor: "middle" },
        t3x1: { text: "-X1", x: 121, y: 8, fill: "#64748B", fontSize: 4, textAnchor: "end", textVerticalAnchor: "middle" },
        t3p: { text: "21", x: 129, y: 8, fill: "#64748B", fontSize: 4, textAnchor: "start", textVerticalAnchor: "middle" },
        t4x1: { text: "-X1", x: 141, y: 8, fill: "#64748B", fontSize: 4, textAnchor: "end", textVerticalAnchor: "middle" },
        t4p: { text: "22", x: 149, y: 8, fill: "#64748B", fontSize: 4, textAnchor: "start", textVerticalAnchor: "middle" },

        // ---- 底部端子标签 ----
        b1x1: { text: "-X1", x: 16, y: 32, fill: "#64748B", fontSize: 4, textAnchor: "end", textVerticalAnchor: "middle" },
        b1p: { text: "4", x: 24, y: 32, fill: "#64748B", fontSize: 4, textAnchor: "start", textVerticalAnchor: "middle" },
        b2x1: { text: "-X1", x: 36, y: 32, fill: "#64748B", fontSize: 4, textAnchor: "end", textVerticalAnchor: "middle" },
        b2p: { text: "5", x: 44, y: 32, fill: "#64748B", fontSize: 4, textAnchor: "start", textVerticalAnchor: "middle" },
        b3x1: { text: "-X1", x: 56, y: 32, fill: "#64748B", fontSize: 4, textAnchor: "end", textVerticalAnchor: "middle" },
        b3p: { text: "11", x: 64, y: 32, fill: "#64748B", fontSize: 4, textAnchor: "start", textVerticalAnchor: "middle" },
        b4x1: { text: "-X1", x: 76, y: 32, fill: "#64748B", fontSize: 4, textAnchor: "end", textVerticalAnchor: "middle" },
        b4p: { text: "12", x: 84, y: 32, fill: "#64748B", fontSize: 4, textAnchor: "start", textVerticalAnchor: "middle" },

        // ---- 位号 / 型号 ----
        tagA1: { text: "-A1", x: 5, y: 10, fill: "#2563EB", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle", fontWeight: "bold" },
        tagModel: { text: "6ES7288-1ST40-0AA0", x: 5, y: 18, fill: "#84CC16", fontSize: 3, textAnchor: "start", textVerticalAnchor: "middle" }
    }),

    defaultAttributes: {
        型号: "6ES7288-1ST40-0AA0",
        类型: "CPU ST40",
        端子数: "顶部 4 / 底部 4",
        生产厂家: "SIEMENS"
    },

    // 扁平端口格式，端口在边框内（圆环位置）
    ports: [
        { g: "top", ids: ["1", "20", "21", "22"], xs: [20, 105, 125, 145], ys: [10, 10, 10, 10] },
        { g: "bottom", ids: ["4", "5", "11", "12"], xs: [20, 40, 60, 80], ys: [30, 30, 30, 30] }
    ]
};




// 2. PLC 数字量输入模块
SYMBOL_DEFS.PLC_Input = {
    width: 100, height: 30, color: "#6366F1",
    markup: [
        { tagName: "rect", selector: "body" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        body: { x: 0, y: 0, width: 100, height: 30, fill: "transparent", stroke: c, strokeWidth: 0.5, rx: 3 },
        label: { text: "PLC1_DI", x: 110, y: 30, fill: "#E2E8F0", fontSize: 11, textAnchor: "right", fontWeight: "bold" },
        spec: { text: "DI 8×24VDC", x: 110, y: 40, fill: "#94A3B8", fontSize: 8, textAnchor: "right" }
    }),
    ports: [

        // 8 个数字量输入点：DI0 ~ DI7
        {
            g: "top", ids: ["1M","DI0", "DI1", "DI2", "DI3", "DI4", "DI5", "DI6", "DI7"],
            xs: [10, 20, 30, 40, 50, 60, 70, 80, 90], ys: [0, 0, 0, 0, 0, 0, 0, 0, 0],
            fontSize: 3
        }
    ],
    plcConfig: {
        titlePath: "label/text", modelPath: "spec/text", isDistributed: false,
        channels: [
            { portId: "DI0", type: "DI", defaultAddr: "I0.0" },
            { portId: "DI1", type: "DI", defaultAddr: "I0.1" },
            { portId: "DI2", type: "DI", defaultAddr: "I0.2" },
            { portId: "DI3", type: "DI", defaultAddr: "I0.3" },
            { portId: "DI4", type: "DI", defaultAddr: "I0.4" },
            { portId: "DI5", type: "DI", defaultAddr: "I0.5" },
            { portId: "DI6", type: "DI", defaultAddr: "I0.6" },
            { portId: "DI7", type: "DI", defaultAddr: "I0.7" }
        ]
    }
};

// 3. PLC 数字量输出模块
SYMBOL_DEFS.PLC_Output = {
    width: 100, height: 30, color: "#6366F1",
    markup: [
        { tagName: "rect", selector: "body" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        body: { x: 0, y: 0, width: 100, height: 30, fill: "transparent", stroke: c, strokeWidth: 0.5, rx: 3 },
        label: { text: "PLC1_DQ", x: 110, y: 30, fill: "#E2E8F0", fontSize: 11, textAnchor: "right", fontWeight: "bold" },
        spec: { text: "DQ 8×晶体管", x: 110, y: 40, fill: "#94A3B8", fontSize: 8, textAnchor: "right" }
    }),
    ports: [
        //  8 个输出点：DQ0 ~ DQ7
        {
            g: "bottom", ids: ["1L","DQ0", "DQ1", "DQ2", "DQ3", "DQ4", "DQ5", "DQ6", "DQ7"],
            xs: [10, 20, 30, 40, 50, 60, 70, 80, 90], ys: [30, 30, 30, 30, 30, 30, 30, 30, 30],
            fontSize:3
        },
    ],
    plcConfig: {
        titlePath: "label/text", modelPath: "spec/text", isDistributed: false,
        channels: [
            { portId: "DQ0", type: "DQ", defaultAddr: "Q0.0" },
            { portId: "DQ1", type: "DQ", defaultAddr: "Q0.1" },
            { portId: "DQ2", type: "DQ", defaultAddr: "Q0.2" },
            { portId: "DQ3", type: "DQ", defaultAddr: "Q0.3" },
            { portId: "DQ4", type: "DQ", defaultAddr: "Q0.4" },
            { portId: "DQ5", type: "DQ", defaultAddr: "Q0.5" },
            { portId: "DQ6", type: "DQ", defaultAddr: "Q0.6" },
            { portId: "DQ7", type: "DQ", defaultAddr: "Q0.7" }
        ]
    }
};

// 分散式 PLC 数字量输入点
SYMBOL_DEFS.PLC_Distributed_DI = {
    width: 60,
    height: 40,
    color: "#E024C3", // EPLAN 标志性洋红色
    // ★ 2026-11-14 用户定版：分布式 PLC IO 的端口圆半径**单独声明**为 2。
    //   全局真源 window.PORT_CIRCLE_R 仍是 0.5（用户 2026-10-17 调小，其它元件不动），
    //   本符号按需放大 —— 见 1.graph.js 的 normalizeDistributedIoLayout()。
    portCircleR: 2,
    markup: [
        { tagName: "rect", selector: "dashedBox" },  // 洋红色虚线外框

        { tagName: "text", selector: "bmkTag" },     // 设备标识符 (-A1 / /11.1)
        { tagName: "text", selector: "pinText" },    // 插头端子 (-X10 6)
        { tagName: "text", selector: "addrText" },   // 物理地址 (I0.4)
        { tagName: "text", selector: "funcText" },    // 功能描述 (排风扇合控制)

        { tagName: "line", selector: "divider" },

         // 顶部型号条带
        { tagName: "text", selector: "model" },
        { tagName: "text", selector: "type" },
    ],
    attrs: c => ({
        dashedBox: {
            x: 0, y: 0, width: 60, height: 40, fill: "transparent", stroke: "#E024C3", strokeWidth: 0.5, strokeDasharray: "4,2"
        },

        // 左上方：所属总机架设备标识符与总览参考页码
        bmkTag: { text: "-A1\n/11.1", x: 5, y: 5, fill: "#38BDF8", fontSize: 5, textAnchor: "start", fontFamily: "Arial", textVerticalAnchor: "middle" },

        // ★★★ 2026-11-14 用户定版版面（**输入方向：从上到下 = 端口 → 插头号 → 连接点代号 → 功能文本**）
        //   第 1 行 y=10 端口圆点（不在 markup 里，由 ports 生成）
        //   第 2 行 y=16.5 插头号（-X10:6，灰）
        //   第 3 行 y=21.5 连接点代号（= 端口标签 = PLC 地址 I0.0，绿）
        //   第 4 行 y=26   功能文本（启动按钮，粉）
        //   ★ 旧实现把 "-X10   6" 居中在端口圆心 (30,10) 上，圆点正好咬掉中间的 "10"，
        //     而端口标签（数据真源）又被画在右侧 ⇒ 两段文字糊成 "610.0" 那一坨。
        pinText: { text: "-X10:6", x: 30, y: 16.5, fill: "#94A3B8", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },

        // 连接点代号（= 端口标签 = PLC 地址）：绿色粗体 (I0.0) —— 插头号下面一行
        addrText: { text: "I0.0", x: 30, y: 21.5, fill: "#10B981", fontSize: 3.5, textAnchor: "middle", fontWeight: "bold", textVerticalAnchor: "middle" },

        // 最里一行：工艺功能文本（粉色，与"代号绿 / 插头号灰"三色分工）
        funcText: { text: "启动按钮", x: 30, y: 26, fill: "#F472B6", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },

        divider: { x1: 0, y1: 30, x2: 60, y2: 30, stroke: "#FF00FF", strokeWidth: 0.5, strokeDasharray: "4,2", textVerticalAnchor: "middle" },

        // ---- 顶部型号条带 ----
        model: { text: "6ES7288-3AQ04", x: 5, y: 35, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
        type: { text: "EM AQ04", x: 40, y: 35, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
    }),
    ports: [
        // 顶部进线端子 (导线直接扎入 x=30, y=0 笔直接入)
        { g: "top", ids: ["IN"], xs: [30], ys: [10] }
    ],
    plcConfig: {
        titlePath: "bmkTag/text", modelPath: "model/text", isDistributed: true,
        channels: [
            { portId: "IN", type: "DI", defaultAddr: "I0.4", addrPath: "addrText/text", funcPath: "funcText/text" }
        ]
    }
};

// 分散式 PLC 数字量输出点
SYMBOL_DEFS.PLC_Distributed_DQ = {
    width: 60,
    height: 40,
    color: "#E024C3",
    portCircleR: 2,   // ★ 同 DI：本符号端口圆半径单独声明（全局默认仍 0.5）
    markup: [
        { tagName: "rect", selector: "dashedBox" },

        // 底部型号条带
        { tagName: "text", selector: "model" },
        { tagName: "text", selector: "type" },

        { tagName: "line", selector: "divider" },

        { tagName: "text", selector: "bmkTag" },
        { tagName: "text", selector: "addrText" },
        { tagName: "text", selector: "pinText" },
        { tagName: "text", selector: "funcText" }
    ],
    attrs: c => ({
        dashedBox: {
            x: 0, y: 0, width: 60, height: 40,fill: "rgba(224, 36, 195, 0.03)", stroke: "#E024C3", strokeWidth: 0.5, strokeDasharray: "4,2"
        },

        divider: { x1: 0, y1: 10, x2: 60, y2: 10, stroke: "#FF00FF", strokeWidth: 0.5, strokeDasharray: "4,2" },
        bmkTag: { text: "-A1\n/11.1", x: 5, y: 15, fill: "#38BDF8", fontSize: 5, textAnchor: "start", fontFamily: "Arial", textVerticalAnchor: "middle" },
        // ★★★ 2026-11-14 用户定版版面（**输出方向：从上到下 = 功能文本 → 连接点代号 → 插头号 → 端口**）
        //   第 1 行 y=14   功能文本（粉色）
        //   第 2 行 y=18.5 连接点代号（= 端口标签 = PLC 地址 Q0.0，绿）
        //   第 3 行 y=23.5 插头号（-X12:2，灰）
        //   第 4 行 y=30   端口圆点（底部）
        funcText: { text: "打开阀门", x: 30, y: 14, fill: "#F472B6", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },
        addrText: { text: "Q0.0", x: 30, y: 18.5, fill: "#10B981", fontSize: 3.5, textAnchor: "middle", fontWeight: "bold" ,textVerticalAnchor: "middle" },
        pinText: { text: "-X12:2", x: 30, y: 23.5, fill: "#94A3B8", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },

        // ---- 顶部型号条带 ----
        model: { text: "6ES7288-3AQ04", x: 5, y: 5, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
        type: { text: "EM AQ04", x: 40, y: 5, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
    }),
    ports: [
        // 底部出线端子 (x=30, y=40 笔直向下输出驱动线圈)
        { g: "bottom", ids: ["OUT"], xs: [30], ys: [30] }
    ],
    plcConfig: {
        titlePath: "bmkTag/text", modelPath: "model/text", isDistributed: true,
        channels: [
            { portId: "OUT", type: "DQ", defaultAddr: "Q0.0", addrPath: "addrText/text", funcPath: "funcText/text" }
        ]
    }
};

// 分散式 PLC 模拟量输入点
SYMBOL_DEFS.PLC_Distributed_AI = {
    width: 90,
    height: 40,
    color: "#2563EB",
    portCircleR: 2,   // ★ 同 DI/DQ：本符号端口圆半径单独声明（全局默认仍 0.5）

    markup: [
        // 外框（型号条带在底部）
        { tagName: "path", selector: "border" },
        { tagName: "line", selector: "divider" },

        // 左侧位号
        { tagName: "text", selector: "tagA2" },
        { tagName: "text", selector: "tagLoc" },

        // 极性 / 通道地址
        { tagName: "text", selector: "pol1" },
        { tagName: "text", selector: "pol2" },
        { tagName: "text", selector: "aiw1" },
        { tagName: "text", selector: "aiw2" },

        { tagName: "text", selector: "funcText" },

        // 插头号（每个端口一行：-X10:4 / -X10:5 —— 同一通道两端子的插头号**不同**）
        { tagName: "text", selector: "pinText" },
        { tagName: "text", selector: "pinText2" },

        // 底部型号条带
        { tagName: "text", selector: "model" },
        { tagName: "text", selector: "type" },
    ],

    attrs: c => ({
        // ---- 外框：从 (2,2) 到 (105,38)，右下角内凹台阶 ----
        border: {
            d: "M 0 0 L 90 0 L 90 40 L 0 40 Z",
            fill: "transparent", stroke: "#FF00FF", strokeWidth: 0.5, strokeDasharray: "4,2"
        },
        divider: { x1: 0, y1: 30, x2: 90, y2: 30, stroke: "#FF00FF", strokeWidth: 0.5, strokeDasharray: "4,2" },

        // ---- 左侧位号 ----
        tagA2: { text: "-A2", x: 5, y: 5, fill: "#2563EB", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        tagLoc: { text: "/11.4", x: 5, y: 11.2, fill: "#84CC16", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },

        // ---- 极性 / 通道地址 ----
        pol1: { text: "0+", x: 30, y: 3, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
        pol2: { text: "0-", x: 60, y: 3, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
        // ★★★ 2026-11-14 用户定版（模拟量输入，方向与数字量输入一致：端口 → 插头号 → 连接点代号 → 功能）
        //   第 1 行 y=10   两个端口圆点（x=30 / x=60）
        //   第 2 行 y=16.5 插头号，两端子**不同**（-X10:4 / -X10:5）
        //   第 3 行 y=21.5 连接点代号，同一通道两端子**相同**（AIW16 / AIW16，绿）
        //   第 4 行 y=26   功能文本，跨两列居中**只有一个**（温度传感器，粉）
        pinText: { text: "-X10:4", x: 30, y: 16.5, fill: "#94A3B8", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },
        pinText2: { text: "-X10:5", x: 60, y: 16.5, fill: "#94A3B8", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },
        aiw1: { text: "AIW16", x: 30, y: 21.5, fill: "#10B981", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },
        aiw2: { text: "AIW16", x: 60, y: 21.5, fill: "#10B981", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },
        funcText: { text: "温度传感器", x: 45, y: 26, fill: "#F472B6", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },

        // ---- 底部型号条带 ----
        model: { text: "6ES7288-3AE08", x: 5, y: 35, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
        type: { text: "EM AE08", x: 40, y: 35, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
    }),

    defaultAttributes: {
        型号: "6ES7288-3AE08-0AA0",
        类型: "EM AE08",
        通道数: "2 路模拟量输入",
        分辨率: "12 位",
        信号类型: "0-10V / 0-20mA / ±10V",
        生产厂家: "SIEMENS"
    },

    // 扁平端口格式（向上引线）
    ports: [
        { g: "top", ids: ["4", "5"], xs: [30, 60], ys: [10, 10] }
    ],
    plcConfig: {
        titlePath: "tagA2/text", modelPath: "model/text", isDistributed: true,
        channels: [
            // AI 默认数据类型设为 WORD，一对针脚 (0+, 0-) 只需要注册一个主通道
            { portId: "4", type: "AI", defaultAddr: "AIW16", defaultDataType: "WORD", addrPaths: ["aiw1/text", "aiw2/text"], funcPaths: ["funcText/text"] }
        ]
    }
};

// 分散式 PLC 模拟量输出点
SYMBOL_DEFS.PLC_Distributed_AQ = {
    width: 90,
    height: 40,
    color: "#2563EB",
    portCircleR: 2,   // ★ 同 DI/DQ：本符号端口圆半径单独声明（全局默认仍 0.5）

    markup: [
        // 外框（型号条带在顶部）
        { tagName: "path", selector: "border" },
        { tagName: "line", selector: "divider" },

        // 左侧位号
        { tagName: "text", selector: "tagA3" },
        { tagName: "text", selector: "tagLoc" },

        // 极性 / 通道地址
        { tagName: "text", selector: "pol1" },
        { tagName: "text", selector: "pol2" },
        { tagName: "text", selector: "aqw1" },
        { tagName: "text", selector: "aqw2" },


        { tagName: "text", selector: "funcText" },

        // 插头号（每个端口一行：-X10:4 / -X10:5 —— 同一通道两端子的插头号**不同**）
        { tagName: "text", selector: "pinText" },
        { tagName: "text", selector: "pinText2" },

        // 顶部型号条带
        { tagName: "text", selector: "model" },
        { tagName: "text", selector: "type" },
    ],

    attrs: c => ({
        border: {
            d: "M 0 0 L 90 0 L 90 40 L 0 40 Z",fill: "transparent", stroke: "#FF00FF", strokeWidth: 0.5, strokeDasharray: "4,2"
        },
        divider: { x1: 0, y1: 10, x2: 90, y2: 10, stroke: "#FF00FF", strokeWidth: 0.5, strokeDasharray: "4,2" },

        // ---- 左侧位号 ----
        tagA3: { text: "-A3", x: 5, y: 15, fill: "#2563EB", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        tagLoc: { text: "/11.5", x: 5, y: 20, fill: "#84CC16", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },

        // ---- 极性 / 通道地址 ----
        pol1: { text: "I0+", x: 30, y: 37, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
        pol2: { text: "I1+", x: 60, y: 37, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
        // ★★★ 2026-11-14 用户定版（模拟量输出 = 输入方向反过来：功能 → 代号 → 插头号 → 端口）
        //   第 1 行 y=14   功能文本，跨两列居中**只有一个**（粉）
        //   第 2 行 y=18.5 连接点代号，同一通道两端子**相同**（AQW16 / AQW16，绿）
        //   第 3 行 y=23.5 插头号，两端子**不同**（-X10:4 / -X10:5，灰）
        //   第 4 行 y=30   两个端口圆点（底部 x=30 / x=60）
        funcText: { text: "温度传感器", x: 45, y: 14, fill: "#F472B6", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },

        aqw1: { text: "AQW16", x: 30, y: 18.5, fill: "#10B981", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },
        aqw2: { text: "AQW16", x: 60, y: 18.5, fill: "#10B981", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },

        pinText: { text: "-X10:4", x: 30, y: 23.5, fill: "#94A3B8", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },
        pinText2: { text: "-X10:5", x: 60, y: 23.5, fill: "#94A3B8", fontSize: 3.5, textAnchor: "middle", textVerticalAnchor: "middle" },

        // ---- 顶部型号条带 ----
        model: { text: "6ES7288-3AQ04", x: 5, y: 5, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
        type: { text: "EM AQ04", x: 50, y: 5, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
    }),

    defaultAttributes: {
        型号: "6ES7288-3AQ04-0AA0",
        类型: "EM AQ04",
        通道数: "2 路模拟量输出",
        分辨率: "12 位",
        信号类型: "0-10V / 0-20mA",
        生产厂家: "SIEMENS"
    },

    // 扁平端口格式（向下引线）
    ports: [
        { g: "bottom", ids: ["4", "5"], xs: [30, 60], ys: [30, 30] }
    ],
    plcConfig: {
        titlePath: "tagA3/text", modelPath: "model/text", isDistributed: true,
        channels: [
            { portId: "4", type: "AQ", defaultAddr: "AQW16", defaultDataType: "WORD", addrPaths: ["aqw1/text", "aqw2/text"], funcPaths: ["funcText/text"] }
        ]
    }
};

// plc 总览
SYMBOL_DEFS.PLC_CPU_SR30 = {
    width: 100,
    height: 220,
    color: "#2563EB",

    markup: [
        // 外框
        { tagName: "path", selector: "border" },

        // 顶部标识
        { tagName: "text", selector: "tagA1" },
        { tagName: "text", selector: "tagModel" },
        { tagName: "text", selector: "tagCpu" },
        { tagName: "text", selector: "tagBrand" },


        // 底部型号
        { tagName: "text", selector: "footerModel" },

        // 输入侧导轨
        { tagName: "line", selector: "inRail" },

        // 输入标签（14 个）
        { tagName: "text", selector: "i0t" },
        { tagName: "text", selector: "i1t" },
        { tagName: "text", selector: "i2t" },
        { tagName: "text", selector: "i3t" },
        { tagName: "text", selector: "i4t" },
        { tagName: "text", selector: "i5t" },
        { tagName: "text", selector: "i6t" },
        { tagName: "text", selector: "i7t" },
        { tagName: "text", selector: "i8t" },
        { tagName: "text", selector: "i9t" },
        { tagName: "text", selector: "i10t" },
        { tagName: "text", selector: "i11t" },
        { tagName: "text", selector: "i12t" },
        { tagName: "text", selector: "i13t" },
        { tagName: "text", selector: "i14t" },
        { tagName: "text", selector: "i15t" },
        { tagName: "text", selector: "i16t" },

        // 输出侧导轨
        { tagName: "line", selector: "outRail" },

        // 继电器块（12 个）
        { tagName: "rect", selector: "r0" },
        { tagName: "rect", selector: "r1" },
        { tagName: "rect", selector: "r2" },
        { tagName: "rect", selector: "r3" },
        { tagName: "rect", selector: "r4" },
        { tagName: "rect", selector: "r5" },
        { tagName: "rect", selector: "r6" },
        { tagName: "rect", selector: "r7" },
        { tagName: "rect", selector: "r8" },
        { tagName: "rect", selector: "r9" },
        { tagName: "rect", selector: "r10" },
        { tagName: "rect", selector: "r11" },

        // 输出标签（15 个）
        { tagName: "text", selector: "o0t" },
        { tagName: "text", selector: "o1t" },
        { tagName: "text", selector: "o2t" },
        { tagName: "text", selector: "o3t" },
        { tagName: "text", selector: "o4t" },
        { tagName: "text", selector: "o5t" },
        { tagName: "text", selector: "o6t" },
        { tagName: "text", selector: "o7t" },
        { tagName: "text", selector: "o8t" },
        { tagName: "text", selector: "o9t" },
        { tagName: "text", selector: "o10t" },
        { tagName: "text", selector: "o11t" },
        { tagName: "text", selector: "o12t" },
        { tagName: "text", selector: "o13t" },
        { tagName: "text", selector: "o14t" }
    ],

    attrs: c => ({
        // ---- 外框 (10,40) → (90,220) ----
        border: {
            d: "M 0 20 L 100 20 L 100 220 L 0 220 Z",
            fill: "transparent", stroke: "#FF00FF", strokeWidth: 0.5, strokeDasharray: "4,2"
        },

        // ---- 顶部标识 ----
        tagA1: { text: "-A1", x: 0, y: 0, fill: "#2563EB", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        tagModel: { text: "6ES7288-1SR30-0AA1", x: 0, y: 10, fill: "#2563EB", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle", fontWeight: "bold" },
        tagCpu: { text: "S7-200 SMART CPU SR30", x: 10, y: 30, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
        tagBrand: { text: "SIEMENS", x: 90, y: 30, fill: "#2563EB", fontSize: 3.5, textAnchor: "end", textVerticalAnchor: "middle" },

        // ---- 底部型号 ----
        footerModel: { text: "6ES7288-1SR30-0AA1", x: 10, y: 210, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle", fontWeight: "bold" },

        // ---- 输入导轨 x=30 ----
        inRail: { x1: 30, y1: 50, x2: 30, y2: 200, stroke: "#FF00FF", strokeWidth: 0.5 },

        // ---- 输入标签（x=20 右对齐，y 从 50 到 180 间距 10） ----
        i0t:  { text: "1M",     x: -5, y: 40,  fill: "#F59E0B", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i1t:  { text: "DI0.0",  x: -5, y: 50,  fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i2t:  { text: "DI0.1",  x: -5, y: 60,  fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i3t:  { text: "DI0.2",  x: -5, y: 70,  fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i4t:  { text: "DI0.3",  x: -5, y: 80,  fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i5t:  { text: "DI0.4",  x: -5, y: 90, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i6t:  { text: "DI0.5",  x: -5, y: 100, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i7t:  { text: "DI0.6",  x: -5, y: 110, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i8t:  { text: "DI0.7",  x: -5, y: 120, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i9t:  { text: "DI1.0",  x: -5, y: 130, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i10t: { text: "DI1.1",  x: -5, y: 140, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i11t: { text: "DI1.2",  x: -5, y: 150, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i12t: { text: "DI1.3",  x: -5, y: 160, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i13t: { text: "DI1.4",  x: -5, y: 170, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i14t: { text: "L", x: -5, y: 180, fill: "#F59E0B", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i15t: { text: "N", x: -5, y: 190, fill: "#F59E0B", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i16t: { text: "PE", x: -5, y: 200, fill: "#F59E0B", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },

        // ---- 输出导轨 x=50 ----
        outRail: { x1: 50, y1: 50, x2: 50, y2: 200, stroke: "#FF00FF", strokeWidth: 0.5 },

        // ---- 继电器块（x=40, w=20, h=10，与 Q 端子同 y） ----
        r0:  { x: 60, y: 47,  width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },
        r1:  { x: 60, y: 57,  width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },
        r2:  { x: 60, y: 67,  width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },
        r3:  { x: 60, y: 77,  width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },


        r4:  { x: 60, y: 97,  width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },
        r5:  { x: 60, y: 107, width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },
        r6:  { x: 60, y: 117, width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },
        r7:  { x: 60, y: 127, width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },


        r8:  { x: 60, y: 147, width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },
        r9:  { x: 60, y: 157, width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },
        r10: { x: 60, y: 167, width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },
        r11: { x: 60, y: 177, width: 12, height: 7, fill: "#0A0E1A", stroke: "#64748B", strokeWidth: 0.5 },

        // ---- 输出标签（x=80 左对齐，y 从 50 到 190 间距 10） ----
        o0t:  { text: "1L",    x: 105, y: 40,  fill: "#F59E0B", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o1t:  { text: "Q0.0",  x: 105,  y: 50,  fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o2t:  { text: "Q0.1",  x: 105,  y: 60,  fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o3t:  { text: "Q0.2",  x: 105,  y: 70,  fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o4t:  { text: "Q0.3",  x: 105,  y: 80,  fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o5t:  { text: "2L",    x: 105,  y: 90, fill: "#F59E0B", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o6t:  { text: "Q0.4",  x: 105,  y: 100, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o7t:  { text: "Q0.5",  x: 105,  y: 110, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o8t:  { text: "Q0.6",  x: 105,  y: 120, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o9t:  { text: "Q0.7",  x: 105,  y: 130, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o10t: { text: "3L",    x: 105,  y: 140, fill: "#F59E0B", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o11t: { text: "Q1.0",  x: 105,  y: 150, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o12t: { text: "Q1.1",  x: 105,  y: 160, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o13t: { text: "Q1.2",  x: 105,  y: 170, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o14t: { text: "Q1.3",  x: 105,  y: 180, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" }
    }),

    defaultAttributes: {
        型号: "6ES7288-1SR30-0AA1",
        类型: "CPU SR30",
        输入点数: "18 路数字量输入",
        输出点数: "12 路继电器输出",
        供电: "AC 85-264V",
        生产厂家: "SIEMENS"
    },

    // 扁平端口格式（左侧 14 输入 + 右侧 15 输出）
    ports: [
        {
            g: "left",
            ids: ["1M", "DI0.0", "DI0.1", "DI0.2", "DI0.3", "DI0.4", "DI0.5", "DI0.6", "DI0.7", "DI1.0", "DI1.1", "DI1.2", "DI1.3", "DI1.4", "L", "N", "PE"],
            xs: [10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10,10,10,10],
            ys: [40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160, 170,180,190,200]
        },
        {
            g: "right",
            ids: ["1L", "Q0.0", "Q0.1", "Q0.2", "Q0.3", "2L", "Q0.4", "Q0.5", "Q0.6", "Q0.7", "3L", "Q1.0", "Q1.1", "Q1.2", "Q1.3"],
            xs: [90, 90, 90, 90, 90, 90, 90, 90, 90, 90, 90, 90, 90, 90, 90],
            ys: [40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160, 170, 180, 190]

        }
    ],
    plcConfig: {
        titlePath: "tagA1/text", modelPath: "tagModel/text", isDistributed: false,
        channels: [
            // 精确映射每一个引脚与 SVG 底层标签的选择器关联
            { portId: "DI0.0", type: "DI", defaultAddr: "I0.0", addrPath: "i1t/text" },
            { portId: "DI0.1", type: "DI", defaultAddr: "I0.1", addrPath: "i2t/text" },
            { portId: "DI0.2", type: "DI", defaultAddr: "I0.2", addrPath: "i3t/text" },
            { portId: "DI0.3", type: "DI", defaultAddr: "I0.3", addrPath: "i4t/text" },
            { portId: "DI0.4", type: "DI", defaultAddr: "I0.4", addrPath: "i5t/text" },
            { portId: "DI0.5", type: "DI", defaultAddr: "I0.5", addrPath: "i6t/text" },
            { portId: "DI0.6", type: "DI", defaultAddr: "I0.6", addrPath: "i7t/text" },
            { portId: "DI0.7", type: "DI", defaultAddr: "I0.7", addrPath: "i8t/text" },
            { portId: "DI1.0", type: "DI", defaultAddr: "I1.0", addrPath: "i9t/text" },
            { portId: "DI1.1", type: "DI", defaultAddr: "I1.1", addrPath: "i10t/text" },
            { portId: "DI1.2", type: "DI", defaultAddr: "I1.2", addrPath: "i11t/text" },
            { portId: "DI1.3", type: "DI", defaultAddr: "I1.3", addrPath: "i12t/text" },
            { portId: "DI1.4", type: "DI", defaultAddr: "I1.4", addrPath: "i13t/text" },
            { portId: "Q0.0", type: "DQ", defaultAddr: "Q0.0", addrPath: "o1t/text" },
            { portId: "Q0.1", type: "DQ", defaultAddr: "Q0.1", addrPath: "o2t/text" },
            { portId: "Q0.2", type: "DQ", defaultAddr: "Q0.2", addrPath: "o3t/text" },
            { portId: "Q0.3", type: "DQ", defaultAddr: "Q0.3", addrPath: "o4t/text" },
            { portId: "Q0.4", type: "DQ", defaultAddr: "Q0.4", addrPath: "o6t/text" },
            { portId: "Q0.5", type: "DQ", defaultAddr: "Q0.5", addrPath: "o7t/text" },
            { portId: "Q0.6", type: "DQ", defaultAddr: "Q0.6", addrPath: "o8t/text" },
            { portId: "Q0.7", type: "DQ", defaultAddr: "Q0.7", addrPath: "o9t/text" },
            { portId: "Q1.0", type: "DQ", defaultAddr: "Q1.0", addrPath: "o11t/text" },
            { portId: "Q1.1", type: "DQ", defaultAddr: "Q1.1", addrPath: "o12t/text" },
            { portId: "Q1.2", type: "DQ", defaultAddr: "Q1.2", addrPath: "o13t/text" },
            { portId: "Q1.3", type: "DQ", defaultAddr: "Q1.3", addrPath: "o14t/text" }
        ]
    }
};

SYMBOL_DEFS.PLC_EM_AE08 = {
    width: 100,
    height: 220,
    color: "#2563EB",

    markup: [
        // 外框
        { tagName: "path", selector: "border" },

        // 顶部标识
        { tagName: "text", selector: "tagA1" },
        { tagName: "text", selector: "tagModel" },
        { tagName: "text", selector: "tagCpu" },
        { tagName: "text", selector: "tagBrand" },


        // 底部型号
        { tagName: "text", selector: "footerModel" },

        // 输入标签（11 个）
        { tagName: "text", selector: "i0t" },
        { tagName: "text", selector: "i1t" },
        { tagName: "text", selector: "i2t" },
        { tagName: "text", selector: "i3t" },
        { tagName: "text", selector: "i4t" },
        { tagName: "text", selector: "i5t" },
        { tagName: "text", selector: "i6t" },
        { tagName: "text", selector: "i7t" },
        { tagName: "text", selector: "i8t" },
        { tagName: "text", selector: "i9t" },
        { tagName: "text", selector: "i10t" },
        { tagName: "text", selector: "i11t" },
        { tagName: "text", selector: "i12t" },
        { tagName: "text", selector: "i13t" },


        // 回路导线（用一条 path 画 L 形，再加一条底部横线）
        { tagName: "path", selector: "l_wireTop_1" },    // 顶部左段 + 右段 + 右侧竖线
        { tagName: "line", selector: "l_wireBottom_1" }, // 底部横线

        // 表盘
        { tagName: "circle", selector: "l_meterDial_1" },
        { tagName: "line", selector: "l_1diagonal_1" },

        // 文字
        { tagName: "text", selector: "l_txtV_1" },
        { tagName: "text", selector: "l_txtA_1" },
        { tagName: "text", selector: "l_txtPlus_1" },
        { tagName: "text", selector: "l_txtMinus_1" },


        // 回路导线（用一条 path 画 L 形，再加一条底部横线）
        { tagName: "path", selector: "r_wireTop_1" },    // 顶部左段 + 右段 + 右侧竖线
        { tagName: "line", selector: "r_wireBottom_1" }, // 底部横线

        // 表盘
        { tagName: "circle", selector: "r_meterDial_1" },
        { tagName: "line", selector: "r_diagonal_1" },

        // 文字
        { tagName: "text", selector: "r_txtV_1" },
        { tagName: "text", selector: "r_txtA_1" },
        { tagName: "text", selector: "r_txtPlus_1" },
        { tagName: "text", selector: "r_txtMinus_1" },



        // 输出标签（15 个）
        { tagName: "text", selector: "o0t" },
        { tagName: "text", selector: "o1t" },
        { tagName: "text", selector: "o2t" },
        { tagName: "text", selector: "o3t" },
        { tagName: "text", selector: "o4t" },
        { tagName: "text", selector: "o5t" },
        { tagName: "text", selector: "o6t" },
        { tagName: "text", selector: "o7t" },
        { tagName: "text", selector: "o8t" },
        { tagName: "text", selector: "o9t" },
        { tagName: "text", selector: "o10t" },
        { tagName: "text", selector: "o11t" },
        { tagName: "text", selector: "o12t" },
        { tagName: "text", selector: "o13t" },
    ],

    attrs: c => ({
        // ---- 外框 (10,40) → (90,220) ----
        border: {
            d: "M 0 20 L 100 20 L 100 220 L 0 220 Z",
            fill: "transparent", stroke: "#FF00FF", strokeWidth: 0.5, strokeDasharray: "4,2"
        },

        // ---- 顶部标识 ----
        tagA1: { text: "-A2", x: 0, y: 0, fill: "#2563EB", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        tagModel: { text: "6ES7288-3AE08-0AA0", x: 0, y: 10, fill: "#2563EB", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle", fontWeight: "bold" },
        tagCpu: { text: "EM AE08", x: 10, y: 30, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle" },
        tagBrand: { text: "SIEMENS", x: 90, y: 30, fill: "#2563EB", fontSize: 3.5, textAnchor: "end", textVerticalAnchor: "middle" },

        // ---- 底部型号 ----
        footerModel: { text: "6ES7288-3AE08-0AA0", x: 10, y: 210, fill: "#2563EB", fontSize: 3.5, textAnchor: "start", textVerticalAnchor: "middle", fontWeight: "bold" },


        // ---- 左侧标签（x=20 右对齐，y 从 50 到 180 间距 10） ----
        i0t:  { text: "1L",     x: -5, y: 40,  fill: "#F59E0B", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i1t: { text: "M", x: -5, y: 50, fill: "#F59E0B", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i2t: { text: "PE", x: -5, y: 60, fill: "#F59E0B", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },

        i3t:  { text: "AIW16",  x: -5, y: 70,  fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i4t: { text: "AIW16", x: -5, y: 80, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },

        i5t: { text: "AIW18",  x: -5, y: 90, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i6t: { text: "AIW18", x: -5, y: 100, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },

        i7t: { text: "", x: -5, y: 110, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        i8t: { text: "", x: -5, y: 120, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        i9t: { text: "", x: -5, y: 130, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },


        i10t: { text: "AIW20",  x: -5, y: 140, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i11t: { text: "AIW20", x: -5, y: 150, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },

        i12t: { text: "AIW22",  x: -5, y: 160, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },
        i13t: { text: "AIW22", x: -5, y: 170, fill: "#0EA5E9", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },


        // ---- 导线回路 ----
        l_wireTop_1: {
            d: "M 30 70 L 35 70 M 40 70 L 50 70 L 50 80", fill: "none", stroke: "#fF172A", strokeWidth: 0.5, strokeLinecap: "round"
        },
        l_wireBottom_1: { x1: 30, y1: 80, x2: 50, y2: 80, stroke: "#fF172A", strokeWidth: 0.5, strokeLinecap: "round" },

        // ---- 表盘 ----
        l_meterDial_1: { cx: 40, cy: 70, r: 6, fill: "#FFFFFF", stroke: "#fF172A", strokeWidth: 0.5 },
        l_diagonal_1: { x1: 37, y1: 67, x2: 43, y2: 73, stroke: "#fF172A", strokeWidth: 0.5 },

        // ---- V / A ----
        l_txtV_1: {
            text: "V", x: 42, y: 68,
            fill: "#4338CA", fontSize: 3.5, fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "middle", textVerticalAnchor: "middle"
        },
        l_txtA_1: {
            text: "A", x: 38, y: 72,
            fill: "#4338CA", fontSize: 3.5, fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "middle", textVerticalAnchor: "middle"
        },

        // ---- + / − ----
        l_txtPlus_1: {
            text: "+", x: 30, y: 65,
            fill: "#4338CA", fontSize: 3.5, fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "middle", textVerticalAnchor: "middle"
        },
        l_txtMinus_1: {
            text: "−", x: 50, y: 65,
            fill: "#4338CA", fontSize: 3.5, fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "middle", textVerticalAnchor: "middle"
        },

        // ---- 导线回路 ----
        r_wireTop_1: {
            d: "M 70 160 L 65 160 M 53 160 L 50 160 L 50 170", fill: "none", stroke: "#fF172A", strokeWidth: 0.5, strokeLinecap: "round"
        },
        r_wireBottom_1: { x1: 50, y1: 170, x2: 70, y2: 170, stroke: "#fF172A", strokeWidth: 0.5, strokeLinecap: "round" },

        // ---- 表盘 ----
        r_meterDial_1: { cx: 60, cy: 160, r: 6, fill: "#FFFFFF", stroke: "#fF172A", strokeWidth: 0.5 },
        r_diagonal_1: { x1: 57, y1: 157, x2: 63, y2: 163, stroke: "#fF172A", strokeWidth: 0.5 },

        // ---- V / A ----
        r_txtV_1: {
            text: "V", x: 62, y: 158,
            fill: "#4338CA", fontSize: 3.5, fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "middle", textVerticalAnchor: "middle"
        },
        r_txtA_1: {
            text: "A", x: 58, y: 162,
            fill: "#4338CA", fontSize: 3.5, fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "middle", textVerticalAnchor: "middle"
        },

        // ---- + / − ----
        r_txtPlus_1: {
            text: "+", x: 50, y: 155,
            fill: "#4338CA", fontSize: 3.5, fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "middle", textVerticalAnchor: "middle"
        },
        r_txtMinus_1: {
            text: "−", x: 70, y: 155,
            fill: "#4338CA", fontSize: 3.5, fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "middle", textVerticalAnchor: "middle"
        },

        // ---- 右侧 ----
        o0t: { text: "", x: 105, y: 40, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o1t:  { text: "",  x: 105,  y: 50,  fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o2t:  { text: "",  x: 105,  y: 60,  fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o3t: { text: "AIW24",  x: 105,  y: 70,  fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o4t: { text: "AIW24",  x: 105,  y: 80,  fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o5t: { text: "AIW26", x: 105, y: 90, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o6t: { text: "AIW26",  x: 105,  y: 100, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o7t:  { text: "",  x: 105,  y: 110, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o8t:  { text: "",  x: 105,  y: 120, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o9t:  { text: "",  x: 105,  y: 130, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o10t: { text: "AIW28", x: 105, y: 140, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o11t: { text: "AIW28",  x: 105,  y: 150, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o12t: { text: "AIW30",  x: 105,  y: 160, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
        o13t: { text: "AIW30",  x: 105,  y: 170, fill: "#0EA5E9", fontSize: 5, textAnchor: "start", textVerticalAnchor: "middle" },
    }),

    defaultAttributes: {
        型号: "6ES7288-3AE08-0AA0",
        类型: "EM AE08",
        输入点数: "8路模拟量输入",
        供电: "DC 24V",
        生产厂家: "SIEMENS"
    },

    // 扁平端口格式（左侧 4 输入 + 右侧 4 输入）
    ports: [
        {
            g: "left",
            ids: ["L", "M", "PE", "AIW16+", "AIW16-", "AIW18+", "AIW18-", "nc1", "nc2", "nc3", "AIW20+", "AIW20-", "AIW22+", "AIW22-"],
            xs: [10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10,10,10,10],
            ys: [40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160, 170]
        },
        {
            g: "right",
            ids: ["nc4", "nc5", "nc6", "AIW24+", "AIW24-", "AIW26+", "AIW26-", "nc7", "nc8", "nc9", "AIW28+", "AIW28-", "AIW30+", "AIW30-"],
            xs: [90, 90, 90, 90, 90, 90, 90, 90, 90, 90, 90, 90, 90, 90],
            ys: [40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160, 170, 180]

        }
    ],
    plcConfig: {
        titlePath: "tagA1/text", modelPath: "tagModel/text", isDistributed: false,
        channels: [
            { portId: "AIW16+", type: "AI", defaultAddr: "AIW16", defaultDataType: "WORD", addrPaths: ["i3t/text", "i4t/text"] },
            { portId: "AIW18+", type: "AI", defaultAddr: "AIW18", defaultDataType: "WORD", addrPaths: ["i5t/text", "i6t/text"] },
            { portId: "AIW20+", type: "AI", defaultAddr: "AIW20", defaultDataType: "WORD", addrPaths: ["i10t/text", "i11t/text"] },
            { portId: "AIW22+", type: "AI", defaultAddr: "AIW22", defaultDataType: "WORD", addrPaths: ["i12t/text", "i13t/text"] },
            { portId: "AIW24+", type: "AI", defaultAddr: "AIW24", defaultDataType: "WORD", addrPaths: ["o3t/text", "o4t/text"] },
            { portId: "AIW26+", type: "AI", defaultAddr: "AIW26", defaultDataType: "WORD", addrPaths: ["o5t/text", "o6t/text"] },
            { portId: "AIW28+", type: "AI", defaultAddr: "AIW28", defaultDataType: "WORD", addrPaths: ["o10t/text", "o11t/text"] },
            { portId: "AIW30+", type: "AI", defaultAddr: "AIW30", defaultDataType: "WORD", addrPaths: ["o12t/text", "o13t/text"] }
        ]
    }
};


// 1. 转换触点 (单刀双掷 SPDT / Changeover Contact)
// 端口：11 (公共端 COM), 12 (常闭端 NC), 14 (常开端 NO)  
SYMBOL_DEFS.Contact_Changeover = {
    width: 60,
    height: 40,
    color: "#38BDF8",
    markup: [
        { tagName: "line", selector: "leadCom" },     // 左侧公共端引线
        { tagName: "line", selector: "blade" },       // 斜切动触刀 (闭合搭在常闭端)
        { tagName: "path", selector: "ncContact" },   // 上方常闭折角静触头
        { tagName: "line", selector: "noContact" },   // 下方常开静触头
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "comLabel" },
        { tagName: "text", selector: "ncLabel" },
        { tagName: "text", selector: "noLabel" }
    ],
    attrs: c => ({
        // 左侧公共端 COM 进线 (0,25 -> 15,25)
        leadCom: { x1: 0, y1: 25, x2: 15, y2: 25, stroke: c, strokeWidth: 0.5 },

        // 斜动触刀：从 (15,25) 斜拉向上，闭合搭在 (32,15) 处
        blade: { x1: 15, y1: 25, x2: 32, y2: 15, stroke: c, strokeWidth: 0.5 },

        // 上方常闭 NC 静触头：从 (30,10) 直角折下到 (30,15)，再水平引出到右端 (60,10)
        ncContact: { d: "M 30 15 L 30 10 L 60 10", fill: "none", stroke: c, strokeWidth: 0.5 },

        // 下方常开 NO 静触头：水平直引出线 (30,25 -> 60,25)
        noContact: { x1: 30, y1: 25, x2: 60, y2: 25, stroke: c, strokeWidth: 0.5 },

        // 文字标注
        label: { text: "SA", x: 10, y: 10, fill: "#E2E8F0", fontSize: 10, textAnchor: "middle", fontWeight: "bold" },
        comLabel: { text: "11", x: 8, y: 34, fill: "#64748B", fontSize: 7, textAnchor: "middle" },
        ncLabel: { text: "12", x: 52, y: 7, fill: "#64748B", fontSize: 7, textAnchor: "start" },
        noLabel: { text: "14", x: 52, y: 34, fill: "#64748B", fontSize: 7, textAnchor: "start" }
    }),
    ports: [
        { g: "left", ids: ["11"], xs: [0], ys: [25] },
        { g: "right", ids: ["12", "14"], xs: [60, 60], ys: [10, 25] }
    ]
};

// 3. 电笛 / 蜂鸣器 (Horn / Buzzer / HA)
SYMBOL_DEFS.Horn_Sounder = {
    width: 60,
    height: 50,
    color: "#FACC15", // 警示黄
    markup: [
        { tagName: "line", selector: "leadLeft" },    // 左引脚
        { tagName: "line", selector: "leadRight" },   // 右引脚
        { tagName: "rect", selector: "baseBox" },     // 底部扁平矩形发声腔
        { tagName: "polygon", selector: "hornCone" }, // 上部斜角扩散喇叭筒
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 底部两侧进出引线 (水平走线 y=30)
        leadLeft: { x1: 0, y1: 30, x2: 20, y2: 30, stroke: c, strokeWidth: 0.5 },
        leadRight: { x1: 40, y1: 30, x2: 60, y2: 30, stroke: c, strokeWidth: 0.5 },

        // 底部发声腔矩形座 (宽 20, 高 10，位于 x: 20~40, y: 25~35)
        baseBox: { x: 20, y: 25, width: 20, height: 10, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        // ★ 上部扩散喇叭筒 (四边形梯形，带右上斜向开口，与截图完全一致)：
        // 底部两点连接在 (26,25) 和 (34,25)，向外扩散展开，顶口带左低右高的斜切角 (23,10) 到 (38,8)
        hornCone: {
            points: "26,25 23,10 38,8 34,25",
            fill: "none",
            stroke: c,
            strokeWidth: 0.5
        },

        label: { text: "HA", x: 30, y: 46, fill: "#E2E8F0", fontSize: 10, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "电笛", x: 48, y: 20, fill: "#94A3B8", fontSize: 8, textAnchor: "start" }
    }),
    ports: [
        { g: "left", ids: ["1"], xs: [0], ys: [30] },
        { g: "right", ids: ["2"], xs: [60], ys: [30] }
    ]
};


// 接线端子图元 (含端子排代号、端子序号、工艺功能标签定义)
SYMBOL_DEFS.Terminal = {
    width: 20,
    height: 20,
    color: "#38BDF8",
    markup: [
        { tagName: "line", selector: "leadLine" },   // 穿透微引线
        { tagName: "circle", selector: "body" },     // 端子空心圆
        { tagName: "text", selector: "stripTag" },   // 端子排代号 (如 XT)
        { tagName: "text", selector: "label" },      // 端子号 (如 1, 2)
        { tagName: "text", selector: "funcTag" }     // ★ 核心新增：工艺功能标签 (如 压力, 温度)
    ],
    attrs: c => ({
        leadLine: { x1: 10, y1: 0, x2: 10, y2: 20, stroke: c, strokeWidth: 0.5 },
        body: { cx: 10, cy: 10, r: 3.5, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        // 1. 端子排代号 (XT) —— 显示在上方小字
        stripTag: {
            text: "XT",
            refX: 0, refY: 0,
            x: 18, y: 3,
            fill: "#38BDF8",
            fontSize: 7.5,
            fontWeight: "bold",
            textAnchor: "start"
        },
        // 2. 端子序号 (1, 2) —— 显示在右侧
        label: {
            text: "1",
            refX: 0, refY: 0,
            x: 18, y: 12,
            fill: "#E2E8F0",
            fontSize: 9,
            fontWeight: "bold",
            textAnchor: "start"
        },
        // 3. ★ 工艺功能标签 (如: 压力 / 温度 / 流量) —— 醒目青绿色
        funcTag: {
            text: "dddddd",
            refX: 0, refY: 0,
            x: 18, y: 22,
            fill: "#10B981", // 亮绿色工艺功能标识
            fontSize: 8,
            fontFamily: "Arial, sans-serif",
            textAnchor: "start"
        }
    }),
    defaultAttributes: { "端子排": "XT", "功能": "" },
    ports: [
        { g: "top", ids: ["1"], xs: [10], ys: [0] },
        { g: "bottom", ids: ["2"], xs: [10], ys: [20] }
    ]
};


// 1. 一般接地 (GND / Ground)
SYMBOL_DEFS.Ground_General = {
        width: 40,
        height: 40,
        color: "#94A3B8",
        markup: [
            { tagName: "line", selector: "lead" },  // 垂直引入线
            { tagName: "line", selector: "line1" }, // 第 1 长横线 (宽 18)
            { tagName: "line", selector: "line2" }, // 第 2 中横线 (宽 12)
            { tagName: "line", selector: "line3" }, // 第 3 短横线 (宽 6)
            { tagName: "text", selector: "label" }
        ],
        attrs: c => ({
            // 顶部居中引线 (20,0 -> 20,18)
            lead: { x1: 20, y1: 0, x2: 20, y2: 18, stroke: c, strokeWidth: 0.5 },
            // 逐级收缩的 3 条接地横线
            line1: { x1: 11, y1: 18, x2: 29, y2: 18, stroke: c, strokeWidth: 0.5 },
            line2: { x1: 14, y1: 22, x2: 26, y2: 22, stroke: c, strokeWidth: 0.5 },
            line3: { x1: 17, y1: 26, x2: 23, y2: 26, stroke: c, strokeWidth: 0.5 },
            label: { text: "GND", x: 28, y: 14, fill: "#64748B", fontSize: 8, textAnchor: "start" }
        }),
        ports: [
            { g: "top", ids: ["GND"], xs: [20], ys: [0] }
        ]
    };

// 2. 保护接地 (PE / Protective Earth)
SYMBOL_DEFS.Ground_PE = {
    width: 40,
    height: 40,
    color: "#22C55E", // 工业标准安全地线采用明亮黄绿色/保护绿
    markup: [
        { tagName: "line", selector: "lead" },      // 垂直引入线
        { tagName: "circle", selector: "peCircle" },// 外层保护圆圈
        { tagName: "line", selector: "line1" },     // 内部 3 条接地横线
        { tagName: "line", selector: "line2" },
        { tagName: "line", selector: "line3" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 顶部居中引线：从 (20,0) 一直贯通穿过圆顶，直达地线最长横线 (20,24)
        lead: { x1: 20, y1: 0, x2: 20, y2: 24, stroke: c, strokeWidth: 0.5 },
        // 外层保护圆圈 (圆心 20,22, 半径 13)
        peCircle: { cx: 20, cy: 22, r: 13, fill: "none", stroke: c, strokeWidth: 0.5 },
        // 内部三条缩短的接地线
        line1: { x1: 12, y1: 24, x2: 28, y2: 24, stroke: c, strokeWidth: 0.5 },
        line2: { x1: 15, y1: 28, x2: 25, y2: 28, stroke: c, strokeWidth: 0.5 },
        line3: { x1: 18, y1: 31, x2: 22, y2: 31, stroke: c, strokeWidth: 0.5 },
        label: { text: "PE", x: 28, y: 12, fill: "#22C55E", fontSize: 9, textAnchor: "start", fontWeight: "bold" }
    }),
    ports: [
        { g: "top", ids: ["PE"], xs: [20], ys: [0] }
    ]
};

// 3. 接机壳或接底板 (Frame / Chassis Ground)
SYMBOL_DEFS.Ground_Chassis = {
    width: 40,
    height: 40,
    color: "#94A3B8",
    markup: [
        { tagName: "line", selector: "lead" },      // 垂直引入线
        { tagName: "line", selector: "baseLine" },  // 水平基准底板线
        { tagName: "line", selector: "slash1" },    // 45° 斜划线 1
        { tagName: "line", selector: "slash2" },    // 45° 斜划线 2
        { tagName: "line", selector: "slash3" },    // 45° 斜划线 3
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 顶部引线落到水平板中心 (20,0 -> 20,20)
        lead: { x1: 20, y1: 0, x2: 20, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 水平基准线 (宽 24，在 y=20 上)
        baseLine: { x1: 8, y1: 20, x2: 32, y2: 20, stroke: c, strokeWidth: 0.5 },
        // 三条 45° 倾斜阴影短线 (dx = -6, dy = +6)
        slash1: { x1: 14, y1: 20, x2: 8, y2: 26, stroke: c, strokeWidth: 0.5 },
        slash2: { x1: 22, y1: 20, x2: 16, y2: 26, stroke: c, strokeWidth: 0.5 },
        slash3: { x1: 30, y1: 20, x2: 24, y2: 26, stroke: c, strokeWidth: 0.5 },
        label: { text: "FRAME", x: 28, y: 14, fill: "#64748B", fontSize: 7, textAnchor: "start" }
    }),
    ports: [
        { g: "top", ids: ["FRAME"], xs: [20], ys: [0] }
    ]
};

// 旋钮开关 / 选择开关 (Selector Switch / SA)
SYMBOL_DEFS.Switch_Selector = {
    width: 60,
    height: 40,
    color: "#38BDF8",
    markup: [
        { tagName: "line", selector: "leadLeft" },       // 左进线
        { tagName: "line", selector: "blade" },          // 斜拉动触刀
        { tagName: "line", selector: "leadRight" },      // 右出线
        { tagName: "path", selector: "knobHandle" },     // 顶部阶梯形旋钮手柄
        { tagName: "line", selector: "tieRod" },         // 黄色虚线机械联动杆
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 左引线水平引入 (0,25 -> 16,25)
        leadLeft: { x1: 0, y1: 25, x2: 16, y2: 25, stroke: c, strokeWidth: 0.5 },

        // 动触刀：从 (16,25) 向上挑起到 (36,15)
        blade: { x1: 16, y1: 25, x2: 36, y2: 15, stroke: c, strokeWidth: 0.5 },

        // 右静触头出线：从 (34,25) 水平引出到 (60,25)
        leadRight: { x1: 34, y1: 25, x2: 60, y2: 25, stroke: c, strokeWidth: 0.5 },

        // ★ 核心特征：阶梯形旋钮操作把手 (左高立柱 -> 水平转台 -> 右低弯折)：
        // 路径：从 (20,5) 垂直下到 (20,11)，向右横走到 (32,11)，再垂直向下折到 (32,16)
        knobHandle: {
            d: "M 20 5 L 20 11 L 32 11 L 32 16",
            fill: "none",
            stroke: c,
            strokeWidth: 0.5
        },

        // ★ 黄色机械联动虚线杆：从把手水平段中心 (26,11) 垂直直插到动触刀背上 (26,20)
        tieRod: {
            x1: 26,
            y1: 11,
            x2: 26,
            y2: 20,
            stroke: "#FACC15",
            strokeWidth: 0.5,
            strokeDasharray: "2,2"
        },

        // 文字标注
        label: { text: "SA", x: 10, y: 10, fill: "#E2E8F0", fontSize: 10, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "旋钮", x: 48, y: 10, fill: "#94A3B8", fontSize: 8, textAnchor: "start" }
    }),
    ports: [
        { g: "left", ids: ["13"], xs: [0], ys: [25] },
        { g: "right", ids: ["14"], xs: [60], ys: [25] }
    ]
};

// (可选) 垂直走线版旋钮开关 (SA Vertical)
SYMBOL_DEFS.Switch_Selector_V = {
    width: 40,
    height: 60,
    color: "#38BDF8",
    markup: [
        { tagName: "line", selector: "leadTop" },
        { tagName: "line", selector: "blade" },
        { tagName: "line", selector: "leadBottom" },
        { tagName: "path", selector: "knobHandle" },
        { tagName: "line", selector: "tieRod" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }

    ],
    attrs: c => ({
        leadTop: { x1: 20, y1: 0, x2: 20, y2: 18, stroke: c, strokeWidth: 0.5 },
        blade: { x1: 20, y1: 42, x2: 10, y2: 18, stroke: c, strokeWidth: 0.5 },
        leadBottom: { x1: 20, y1: 42, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
        // 侧向旋钮把手。★ Round 10（R10-3）：旧版是个矩形 x 8..14，
        //   而刀片在 y=21..33 这一段是从 x=11.25 斜到 x=16.25 —— 矩形右边缘 14
        //   与刀片轴线没有几何关系，旋钮和刀片看着是"脱开"的。
        //   现按**刀片轴线**定位：矩形左边缘贴在刀片外侧、右边缘压到轴线上，
        //   视觉上旋钮就是夹在刀片上的。
        knobHandle: { d: "M 5 20 L 11 20 L 11 32 L 5 32", fill: "none", stroke: c, strokeWidth: 0.5 },
        // 黄色虚线机械联动杆：把旋钮接到刀片。
        //   ★ 旧版写成 (14,26)→(16,26)，而刀片在 y=26 处位于 x=13.33 ——
        //     联动杆【穿过刀片还多伸 2.7px】，观感就是"联动杆扎穿了触刀"。
        //     现改为 11（旋钮右缘）→ 13（刀片上 y=26 的确切位置）。
        tieRod: { x1: 11, y1: 26, x2: 13, y2: 26, stroke: "#FACC15", strokeWidth: 0.5, strokeDasharray: "2,2" },
        label: { text: "SA", x: 28, y: 25, fill: "#E2E8F0", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
        // ★ 2026-11-14：markup 里声明了 spec，attrs 却漏了它 ⇒ 历史图纸里 spec 没有 fill，
        //   SVG 按默认黑渲染，暗底上就是"黑字贴深底"（用户报障「设备标识符看不清」的同类）。
        spec: { text: "", x: 28, y: 36, fill: "#94A3B8", fontSize: 7, textAnchor: "start" }
    }),
    ports: [
        { g: "top", ids: ["13"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["14"], xs: [20], ys: [60] }
    ]
};

// 1. 电流互感器 (Current Transformer / TA)
SYMBOL_DEFS.Transformer_CT = {
    width: 50,
    height: 60,
    color: "#38BDF8",
    markup: [
        { tagName: "line", selector: "primaryBus" },  // 垂直一次穿心母线
        { tagName: "circle", selector: "coreRing" },  // 互感器圆形铁芯
        { tagName: "line", selector: "secLine" },     // 二次侧引出线
        { tagName: "line", selector: "slash1" },      // 斜划线 1
        { tagName: "line", selector: "slash2" },      // 斜划线 2
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 一次穿心导线：垂直从 (20,0) 贯穿到 (20,60)
        primaryBus: { x1: 20, y1: 0, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },

        // 互感器圆环：圆心位于 (20,25)，半径 11
        coreRing: { cx: 20, cy: 25, r: 11, fill: "none", stroke: c, strokeWidth: 0.5 },

        // 二次侧水平引出线：从圆环右侧 (31,25) 引出到 (50,25)
        secLine: { x1: 31, y1: 25, x2: 50, y2: 25, stroke: c, strokeWidth: 0.5 },

        // 双斜划线 "//"（倾斜 60°，间距 4px，标明两根导线）
        slash1: { x1: 39, y1: 30, x2: 43, y2: 20, stroke: c, strokeWidth: 0.5 },
        slash2: { x1: 44, y1: 30, x2: 48, y2: 20, stroke: c, strokeWidth: 0.5 },

        label: { text: "TA", x: 6, y: 15, fill: "#E2E8F0", fontSize: 10, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "100/5", x: 6, y: 38, fill: "#94A3B8", fontSize: 7, textAnchor: "middle" }
    }),
    ports: [
        // 一次进出母线端口
        { g: "top", ids: ["P1"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["P2"], xs: [20], ys: [60] },
        // 二次侧测量信号引出端
        { g: "right", ids: ["S1/S2"], xs: [50], ys: [25] }
    ]
};

// 1. 避雷器 / 浪涌保护器 (Surge Arrester / SPD / F)
SYMBOL_DEFS.Surge_Arrester = {
    width: 40,
    height: 60,
    color: "#EF4444", // 保护类采用安全警示色/红色
    markup: [
        { tagName: "line", selector: "leadTop" },      // 上进线
        { tagName: "line", selector: "leadBottom" },   // 下出线 (接大地)
        { tagName: "rect", selector: "outerBox" },     // 外层细长矩形
        { tagName: "rect", selector: "valveBlock" },   // 内部实心避雷阀片
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 顶部进线 (中轴 x=20，从 0 到 15)
        leadTop: { x1: 20, y1: 0, x2: 20, y2: 15, stroke: c, strokeWidth: 0.5 },
        // 底部引出接地线 (中轴 x=20，从 45 到 60)
        leadBottom: { x1: 20, y1: 45, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },

        // 细长矩形外壳 (宽 12, 高 30，居中位于 x: 14~26, y: 15~45)
        outerBox: { x: 14, y: 15, width: 12, height: 30, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        // ★ 核心特征：内部下半部实心避雷阀片 (宽 6, 高 14，居中位于 x: 17~23, y: 29~43)
        valveBlock: { x: 17, y: 29, width: 6, height: 14, fill: "#E2E8F0", stroke: "none" },

        label: { text: "SPD", x: 28, y: 25, fill: "#E2E8F0", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "40kA", x: 28, y: 38, fill: "#94A3B8", fontSize: 8, textAnchor: "start" }
    }),
    ports: [
        { g: "top", ids: ["IN"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["PE"], xs: [20], ys: [60] }
    ]
};

// 导线跨越跳线 (Wire_Jumper)
SYMBOL_DEFS.Wire_Jumper = {
    width: 40,
    height: 40,
    color: "#F97316", // 拱桥高亮色
    markup: [
        { tagName: "line", selector: "verticalLine" }, // 垂直直通线
        { tagName: "path", selector: "jumperBridge" }  // 水平跨越拱桥
    ],
    attrs: c => ({
        // 垂直导线：从顶部边界 (20,0) 直通穿透到底部边界 (20,40)
        verticalLine: { x1: 20, y1: 0, x2: 20, y2: 40, stroke: c, strokeWidth: 0.5 },
        // 水平导线跨越拱桥：
        // 从左边界 (0,20) 一直画到拱桥起点 (12,20)，拱起半径 R=8 跨过中线到达 (28,20)，再拉平到右边界 (40,20)！
        jumperBridge: {
            d: "M 0 20 L 12 20 A 8 8 0 0 1 28 20 L 40 20",
            fill: "none",
            stroke: c,
            strokeWidth: 0.5
        }
    }),
    ports: [
        // 上下端点正好在边缘 (20,0) 和 (20,40)
        { g: "top", ids: ["V1"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["V2"], xs: [20], ys: [40] },
        // 左右端点正好在边缘 (0,20) 和 (40,20)
        { g: "left", ids: ["H1"], xs: [0], ys: [20] },
        { g: "right", ids: ["H2"], xs: [40], ys: [20] }
    ]
};

// 2. 电磁阀 (Solenoid Valve / -K4)
SYMBOL_DEFS.Solenoid_Valve = {
    width: 70,
    height: 60,
    color: "#E2E8F0",
    markup: [
        // 左侧驱动线圈 (垂直引线 + 矩形)
        { tagName: "line", selector: "coilIn" },
        { tagName: "rect", selector: "coilBody" },
        { tagName: "line", selector: "coilOut" },
        // 中间虚线机械联动杆
        { tagName: "line", selector: "tieRod" },
        // 右侧流体阀门 (垂直流体管线 + 两个对顶三角形)
        { tagName: "line", selector: "pipeLine" },
        { tagName: "polygon", selector: "valveTop" },
        { tagName: "polygon", selector: "valveBottom" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 线圈上下接线 (中轴 x=20)
        coilIn: { x1: 20, y1: 0, x2: 20, y2: 18, stroke: c, strokeWidth: 0.5 },
        coilBody: { x: 10, y: 18, width: 20, height: 24, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        coilOut: { x1: 20, y1: 42, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },

        // 中间机械联动虚线杆 (从线圈右边缘 30,30 到阀心 46,30)
        tieRod: { x1: 30, y1: 30, x2: 50, y2: 30, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },

        // 阀门流体垂直管道 (中轴 x=52)
        pipeLine: { x1: 52, y1: 10, x2: 52, y2: 50, stroke: c, strokeWidth: 0.5 },
        // 顶部倒三角形 (顶点在 52,30，底边在 y=18，宽 14)
        valveTop: { points: "45,18 59,18 52,30", fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        // 底部正三角形 (顶点在 52,30，底边在 y=42，宽 14)
        valveBottom: { points: "45,42 59,42 52,30", fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        label: { text: "-K4", x: 4, y: 12, fill: "#FACC15", fontSize: 10, textAnchor: "start", fontWeight: "bold" }
    }),
    ports: [
        // 电气线圈控制端 (左侧上下)
        { g: "top", ids: ["A1"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["A2"], xs: [20], ys: [60] },
    ]
};

// 3. 多极插座/插接件 (Receptacle / Socket / -RECEPT1) 
SYMBOL_DEFS.Receptacle_6P = {
    width: 140,
    height: 60,
    color: "#E2E8F0",
    markup: [
        { tagName: "rect", selector: "dashedBox" },   // 外围长方形虚线框
        // 6 组插座触点 (垂直引线 + 下开口圆弧半包围母插孔)
        { tagName: "path", selector: "pin1" }, { tagName: "path", selector: "pin2" }, { tagName: "path", selector: "pin3" },
        { tagName: "path", selector: "pin4" }, { tagName: "path", selector: "pin5" }, { tagName: "path", selector: "pin6" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 外围护套虚线框 (x: 10~130, y: 18~52)
        dashedBox: { x: 10, y: 18, width: 120, height: 34, fill: "none", stroke: c, strokeWidth: 0.5, strokeDasharray: "4,3" },

        // 6 极标准插座母口 (引线由顶部 y=0 垂直进入，底部由半圆弧开口向下收尾)
        pin1: { d: "M 25 0 L 25 36 M 20 42 A 5 5 0 0 1 30 42", fill: "none", stroke: c, strokeWidth: 0.5 },
        pin2: { d: "M 40 0 L 40 36 M 35 42 A 5 5 0 0 1 45 42", fill: "none", stroke: c, strokeWidth: 0.5 },
        pin3: { d: "M 55 0 L 55 36 M 50 42 A 5 5 0 0 1 60 42", fill: "none", stroke: c, strokeWidth: 0.5 },

        pin4: { d: "M 85 0 L 85 36 M 80 42 A 5 5 0 0 1 90 42", fill: "none", stroke: c, strokeWidth: 0.5 },
        pin5: { d: "M 100 0 L 100 36 M 95 42 A 5 5 0 0 1 105 42", fill: "none", stroke: c, strokeWidth: 0.5 },
        pin6: { d: "M 115 0 L 115 36 M 110 42 A 5 5 0 0 1 120 42", fill: "none", stroke: c, strokeWidth: 0.5 },

        label: { text: "-RECEPT1", x: 10, y: 12, fill: "#FACC15", fontSize: 10, textAnchor: "start", fontWeight: "bold" }
    }),
    ports: [
        { g: "top", ids: ["1", "2", "3", "4", "5", "6"], xs: [25, 40, 55, 85, 100, 115], ys: [0, 0, 0, 0, 0, 0] }
    ]
};


// 4. 电缆规格标识符 (Cable Marker / -W1) 
SYMBOL_DEFS.Cable_Marker = {
    width: 40,
    height: 40,
    color: "#FFFFFF",
    markup: [
        { tagName: "line", selector: "slashBar" }, // 加粗斜杠 (粗度 3px)
        { tagName: "line", selector: "crossPin" }, // 细穿刺垂线
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 加粗斜杠 (倾斜 30°，从 10,25 到 30,12)
        slashBar: { x1: 10, y1: 25, x2: 30, y2: 12, stroke: c, strokeWidth: 0.5, strokeLinecap: "round" },
        // 中间穿插的垂直细线 (x=20，从 8 到 28)
        crossPin: { x1: 20, y1: 8, x2: 20, y2: 28, stroke: c, strokeWidth: 0.5 },

        label: { text: "-W1", x: 2, y: 22, fill: "#FACC15", fontSize: 10, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "3x2.5", x: 2, y: 34, fill: "#94A3B8", fontSize: 7, textAnchor: "start" }
    }),
    ports: [
        // 套在导线上时两端可做参考对齐
        { g: "left", ids: ["in"], xs: [0], ys: [20] },
        { g: "right", ids: ["out"], xs: [40], ys: [20] }
    ]
};

// 5. 电压表 (Voltmeter / -P1 / PV) 
SYMBOL_DEFS.Meter_Voltage = {
    width: 40,
    height: 60,
    color: "#E2E8F0",
    markup: [
        { tagName: "line", selector: "leadTop" },
        { tagName: "circle", selector: "meterCircle" },
        { tagName: "line", selector: "leadBottom" },
        { tagName: "text", selector: "vSymbol" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 上进线与下出线 (中轴 x=20)
        leadTop: { x1: 20, y1: 0, x2: 20, y2: 15, stroke: c, strokeWidth: 0.5 },
        leadBottom: { x1: 20, y1: 45, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },

        // 测量表正圆 (圆心 20,30，半径 15)
        meterCircle: { cx: 20, cy: 30, r: 15, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        // 内部核心文字 "V" (垂直水平绝对居中)
        vSymbol: { text: "V", x: 0, y: 0, fill: "#FFFFFF", fontSize: 13, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial" },

        label: { text: "-P1", x: 4, y: 15, fill: "#FACC15", fontSize: 10, textAnchor: "end", fontWeight: "bold" }
    }),
    ports: [
        { g: "top", ids: ["V+"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["V-"], xs: [20], ys: [60] }
    ]
};

// 6. 电流表 (Ammeter / PA)
SYMBOL_DEFS.Meter_Current = {
    width: 40,
    height: 60,
    color: "#E2E8F0",
    markup: [
        { tagName: "line", selector: "leadTop" },
        { tagName: "circle", selector: "meterCircle" },
        { tagName: "line", selector: "leadBottom" },
        { tagName: "text", selector: "aSymbol" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        leadTop: { x1: 20, y1: 0, x2: 20, y2: 15, stroke: c, strokeWidth: 0.5 },
        leadBottom: { x1: 20, y1: 45, x2: 20, y2: 60, stroke: c, strokeWidth: 0.5 },
        meterCircle: { cx: 20, cy: 30, r: 15, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        // 内部核心文字 "A"
        aSymbol: { text: "A", x: 0, y: 0, fill: "#FFFFFF", fontSize: 13, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial" },

        label: { text: "-P2", x: 4, y: 15, fill: "#FACC15", fontSize: 10, textAnchor: "end", fontWeight: "bold" }
    }),
    ports: [
        { g: "top", ids: ["A+"], xs: [20], ys: [0] },
        { g: "bottom", ids: ["A-"], xs: [20], ys: [60] }
    ]
};



// 1. 【原理图电气符号库】接地汇流铜排 (Grounding Busbar Symbol: 140 × 40 px)
SYMBOL_DEFS.Ground_Busbar = {
    width: 160,
    height: 40,
    color: "#22C55E", // 保护地线黄绿/亮绿
    markup: [
        // 1. 铜排加粗导电母线 (从 10,20 到 130,20)
        { tagName: "line", selector: "busLine" },
        // 2. 左端安全保护接地正规圆圈标志 (PE 图标)
        { tagName: "circle", selector: "peCircle" },
        { tagName: "line", selector: "peV" },
        { tagName: "line", selector: "peLine1" },
        { tagName: "line", selector: "peLine2" },
        { tagName: "line", selector: "peLine3" },
        // 3. 铜排上的 6 个等距接线实心小圆点 (螺栓接线点: x=30, 50, 70, 90, 110, 130)
        { tagName: "circle", selector: "bolt0" },
        { tagName: "circle", selector: "bolt1" },
        { tagName: "circle", selector: "bolt2" },
        { tagName: "circle", selector: "bolt3" },
        { tagName: "circle", selector: "bolt4" },
        { tagName: "circle", selector: "bolt5" },
        { tagName: "circle", selector: "bolt6" },
        // 4. 文字标注
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 加粗母线主干 (宽 160px, 线宽 10px，纯正紫铜绿色保护线)
        busLine: { x1: 0, y1: 20, x2: 160, y2: 20, stroke: "#22C55E", strokeWidth: 10 },

        // 左侧保护接地 PE 符号 (圆心 10,20, 半径 9)
        peCircle: { cx: 150, cy: 40, r: 8, fill: "none", stroke: "#22C55E", strokeWidth: 0.5 },
        peV: { x1: 150, y1: 20, x2: 150, y2: 32, stroke: "#22C55E", strokeWidth: 0.5 },
        peLine1: { x1: 145, y1: 40, x2: 155, y2: 40, stroke: "#22C55E", strokeWidth: 0.5 },
        peLine2: { x1: 147, y1: 43, x2: 153, y2: 43, stroke: "#22C55E", strokeWidth: 0.5 },
        peLine3: { x1: 149, y1: 45, x2: 151, y2: 45, stroke: "#22C55E", strokeWidth: 0.5 },

        // 6 个接线螺栓圆点 (半径 4.5px)
        bolt0: { cx: 10, cy: 20, r: 4.5, fill: "#FACC15", stroke: "none" },
        bolt1: { cx: 30, cy: 20, r: 4.5, fill: "#FACC15", stroke: "none" },
        bolt2: { cx: 50, cy: 20, r: 4.5, fill: "#FACC15", stroke: "none" },
        bolt3: { cx: 70, cy: 20, r: 4.5, fill: "#FACC15", stroke: "none" },
        bolt4: { cx: 90, cy: 20, r: 4.5, fill: "#FACC15", stroke: "none" },
        bolt5: { cx: 110, cy: 20, r: 4.5, fill: "#FACC15", stroke: "none" },
        bolt6: { cx: 130, cy: 20, r: 4.5, fill: "#FACC15", stroke: "none" },

        label: { text: "PE_BUS", x: 170, y: 20, fill: "#22C55E", fontSize: 9, textAnchor: "left", fontWeight: "bold" },
        spec: { text: "TMY-25×3", x: 170, y: 30, fill: "#64748B", fontSize: 7.5, textAnchor: "left" }
    }),
    defaultAttributes: { "接地排": "GB/T 14689", "电压": "380V" },

    // 6 个顶部垂直进线引脚 (x=30, 50, 70, 90, 110, 130，y=0)，导线垂直扎入绝无折弯！
    ports: [
        {
            g: "top", ids: ["PE1","PE2", "PE3", "PE4", "PE5", "PE6", "PE7"],
            xs: [10,30, 50, 70, 90, 110, 130], ys: [20,20, 20, 20, 20, 20, 20]
        }
    ]
};




// 1. 【原理图电气符号】2线制温度变送器 (2-Wire Temperature Transmitter / TT)
// 特征：ISA-5.1 标准仪表圆表头 + 阻性探头符号 + 2 根 4~20mA 回路供电引脚 (+, -)

SYMBOL_DEFS.Transmitter_Temp_2Wire = {
    width: 60,
    height: 70,
    color: "#06B6D4", // 模拟量仪表青蓝色
    markup: [
        // 1. 顶部两根回路引出线 (2线制: 正端 + 与 负端 -)
        { tagName: "line", selector: "leadPlus" },
        { tagName: "line", selector: "leadMinus" },

        // 2. 核心仪表表头正圆 (圆心 30, 42, 半径 18)
        { tagName: "circle", selector: "meterCircle" },
        { tagName: "line", selector: "centerDivider" }, // 仪表中间水平分割线

        // 3. 内部仪表位号文字 (上部 TT, 下部 101)
        { tagName: "text", selector: "ttTag" },
        { tagName: "text", selector: "loopTag" },

        // 4. 底部感温探头符号 (带热敏温度阶梯线，探入被测介质)
        { tagName: "line", selector: "probeStem" },
        { tagName: "line", selector: "thermalStep" },
        { tagName: "text", selector: "thetaSymbol" }, // "θ"

        // 5. 极性与信号类型标注
        { tagName: "text", selector: "polPlus" },
        { tagName: "text", selector: "polMinus" },
        { tagName: "text", selector: "signalType" },

        // 6. 元件位号标签
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 顶部两根引脚 (x=20 为正极 +, x=40 为负极 -，引出到 y=0)
        leadPlus: { x1: 20, y1: 0, x2: 20, y2: 24, stroke: c, strokeWidth: 0.5 },
        leadMinus: { x1: 40, y1: 0, x2: 40, y2: 24, stroke: c, strokeWidth: 0.5 },

        // 仪表正圆 (直径 36px)
        meterCircle: { cx: 30, cy: 42, r: 18, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        centerDivider: { x1: 12, y1: 42, x2: 48, y2: 42, stroke: c, strokeWidth: 0.5 },

        // 内部位号：上部 "TT"，下部 "101"
        ttTag: { text: "TT", x: 30, y: 36, fill: "#38BDF8", fontSize: 9, textAnchor: "middle", fontWeight: "bold" },
        loopTag: { text: "101", x: 30, y: 53, fill: "#E2E8F0", fontSize: 8, textAnchor: "middle", fontWeight: "bold" },

        // 底部感温探头 (垂直下探并带有倾斜热敏特征线)
        probeStem: { x1: 30, y1: 60, x2: 30, y2: 70, stroke: c, strokeWidth: 0.5 },
        thermalStep: { x1: 25, y1: 66, x2: 35, y2: 64, stroke: c, strokeWidth: 0.5 },
        thetaSymbol: { text: "θ", x: 23, y: 64, fill: "#FACC15", fontSize: 7, textAnchor: "end" },

        // 极性标注 (+ / -)
        polPlus: { text: "+", x: 16, y: 12, fill: "#EF4444", fontSize: 8, fontWeight: "bold", textAnchor: "end" },
        polMinus: { text: "-", x: 44, y: 12, fill: "#38BDF8", fontSize: 9, fontWeight: "bold", textAnchor: "start" },
        signalType: { text: "4-20mA", x: 30, y: 18, fill: "#64748B", fontSize: 6.5, textAnchor: "middle" },

        label: { text: "TT101", x: 52, y: 32, fill: "#E2E8F0", fontSize: 9, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "PT100 0~150℃", x: 52, y: 44, fill: "#94A3B8", fontSize: 7, textAnchor: "start" }
    }),
    defaultAttributes: {
        "型号": "Rosemount 644 / SBWZ",
        "输入传感器": "Pt100 (三线制/二线制)",
        "输出信号": "4-20mA (二线制回路供电)",
        "供电电源": "12-35VDC (典型 24VDC)",
        "量程范围": "0 ~ 150 ℃"
    },
    ports: [
        // 顶部两根回路导线端口：正极 (24V+) 与 负极 (信号回传 AI)
        { g: "top", ids: ["+", "-"], xs: [20, 40], ys: [0, 0] }
    ]
};



// 1. 可燃气体探测报警器 (Flammable Gas Detector / GD / EX / 0~100% LEL)
// 特征：防爆仪表圆盘 + 内部 "EX / LEL%" 标示 + 底部气体传感探头网格

SYMBOL_DEFS.Gas_Detector_LEL = {
    width: 60,
    height: 70,
    color: "#FACC15", // 警示黄
    markup: [
        // 顶部引脚线 (电源与信号引脚)
        { tagName: "line", selector: "pinLine1" }, { tagName: "line", selector: "pinLine2" },
        // 仪表正圆主体 (圆心 30, 36, 半径 17)
        { tagName: "circle", selector: "bodyCircle" },
        { tagName: "circle", selector: "exBadge" },     // 内部微型防爆 "Ex" 标识
        { tagName: "text", selector: "exText" },
        { tagName: "line", selector: "divLine" },
        { tagName: "text", selector: "mainText" },      // "GD"
        { tagName: "text", selector: "rangeText" },     // "0-100% LEL"
        // 底部气体传感采集头 (带网状防爆金属烧结滤网)
        { tagName: "rect", selector: "sensorSniffer" },
        { tagName: "line", selector: "meshLine1" },
        { tagName: "line", selector: "meshLine2" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 顶部引脚线 (x=20 为电源/信号+, x=40 为公共/信号-)
        pinLine1: { x1: 20, y1: 0, x2: 20, y2: 19, stroke: c, strokeWidth: 0.5 },
        pinLine2: { x1: 40, y1: 0, x2: 40, y2: 19, stroke: c, strokeWidth: 0.5 },

        // 仪表外圆 (直径 34px)
        bodyCircle: { cx: 30, cy: 36, r: 17, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        // 左上方微型防爆标记 "Ex"
        exBadge: { cx: 20, cy: 26, r: 4.5, fill: "#FACC15", stroke: "none" },
        exText: { text: "Ex", x: 20, y: 28.5, fill: "#0A0E1A", fontSize: 5.5, textAnchor: "middle", fontWeight: "bold" },

        divLine: { x1: 15, y1: 36, x2: 45, y2: 36, stroke: "#64748B", strokeWidth: 0.5 },
        mainText: { text: "AIT", x: 34, y: 32, fill: "#38BDF8", fontSize: 8.5, textAnchor: "middle", fontWeight: "bold" },
        rangeText: { text: "LEL %", x: 30, y: 46, fill: "#FACC15", fontSize: 7, textAnchor: "middle", fontWeight: "bold" },

        // 底部金属探头烧结滤网 (x: 23~37, y: 53~68)
        sensorSniffer: { x: 23, y: 53, width: 14, height: 15, fill: "#1E293B", stroke: c, strokeWidth: 0.5, rx: 1 },
        meshLine1: { x1: 23, y1: 58, x2: 37, y2: 58, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },
        meshLine2: { x1: 23, y1: 63, x2: 37, y2: 63, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },

        label: { text: "AIT_101", x: 50, y: 25, fill: "#E2E8F0", fontSize: 9, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "可燃气体 4-20mA", x: 50, y: 38, fill: "#94A3B8", fontSize: 7, textAnchor: "start" }
    }),
    defaultAttributes: { "型号": "GT-CT-100", "气体类型": "可燃气体 (甲烷/烷烃)", "量程": "0~100% LEL", "输出信号": "4-20mA / RS485" },
    ports: [
        { g: "top", ids: ["+", "-"], xs: [20, 40], ys: [0, 0] }
    ]
};


// 2. 硫化氢气体探测器 (Toxic H2S Detector / 0~100 PPM)
// 特征：防爆仪表表头 + 醒目的 "H2S" 化学分子式 + "PPM" 剧毒浓度单位

SYMBOL_DEFS.Gas_Detector_H2S = {
    width: 60,
    height: 70,
    color: "#EF4444", // 毒气警示红
    markup: [
        { tagName: "line", selector: "pinLine1" }, { tagName: "line", selector: "pinLine2" },
        { tagName: "circle", selector: "bodyCircle" },
        { tagName: "line", selector: "divLine" },
        { tagName: "text", selector: "gasFormula" },  // "H2S"
        { tagName: "text", selector: "unitText" },    // "PPM"
        { tagName: "rect", selector: "sensorCell" },  // 电化学传感电极底室
        { tagName: "circle", selector: "chemHole" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        pinLine1: { x1: 20, y1: 0, x2: 20, y2: 19, stroke: c, strokeWidth: 0.5 },
        pinLine2: { x1: 40, y1: 0, x2: 40, y2: 19, stroke: c, strokeWidth: 0.5 },

        bodyCircle: { cx: 30, cy: 36, r: 17, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        divLine: { x1: 15, y1: 36, x2: 45, y2: 36, stroke: "#64748B", strokeWidth: 0.5 },

        // 核心文字：H2S 分子式 (上层) + PPM (下层)
        gasFormula: { text: "H₂S", x: 30, y: 31, fill: "#EF4444", fontSize: 9.5, textAnchor: "middle", fontWeight: "bold" },
        unitText: { text: "PPM", x: 30, y: 47, fill: "#E2E8F0", fontSize: 7.5, textAnchor: "middle", fontWeight: "bold" },

        // 底部电化学探头 (带进气呼吸孔)
        sensorCell: { x: 23, y: 53, width: 14, height: 15, fill: "#1E293B", stroke: c, strokeWidth: 0.5, rx: 2 },
        chemHole: { cx: 30, cy: 60.5, r: 3, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        label: { text: "AIT_102", x: 50, y: 25, fill: "#E2E8F0", fontSize: 9, textAnchor: "start", fontWeight: "bold" },
        spec: { text: "硫化氢 0~50ppm", x: 50, y: 38, fill: "#94A3B8", fontSize: 7, textAnchor: "start" }
    }),
    defaultAttributes: { "型号": "GT-H2S-50", "检测气体": "硫化氢 (H2S)", "量程": "0~50 PPM", "输出": "4-20mA 三线制/二线制" },
    ports: [
        { g: "top", ids: ["+", "-"], xs: [20, 40], ys: [0, 0] }
    ]
};


// 3. 四线制工业变送器 (4-Wire Isolated Transmitter: 80 × 60 px)
// 特征：独立电源输入端 (POWER: L+/M 或 L/N) + 独立信号输出端 (SIGNAL: S+/S-)

SYMBOL_DEFS.Transmitter_4Wire = {
    width: 80,
    height: 60,
    color: "#38BDF8",
    markup: [
        // 1. 隔离外壳主体
        { tagName: "rect", selector: "body" },
        // 2. 中间电气隔离对角虚线 (代表电源与信号完全物理隔离)
        { tagName: "line", selector: "isoLine" },
        // 3. 内部功能文字与分区说明
        { tagName: "text", selector: "pwrZoneTag" },
        { tagName: "text", selector: "sigZoneTag" },
        { tagName: "text", selector: "isoSymbol" }, // 隔离标识
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 机身框 (宽 80, 高 60)
        body: { x: 0, y: 0, width: 80, height: 60, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5, rx: 3 },

        // 中间隔离分割线 (从 40,0 到底部 40,60，带虚线隔离感)
        isoLine: { x1: 40, y1: 5, x2: 40, y2: 55, stroke: "#64748B", strokeWidth: 0.5, strokeDasharray: "3,3" },

        // 左半部：独立供电侧 (POWER 24VDC)
        pwrZoneTag: { text: "POWER\n24VDC", x: 20, y: 28, fill: "#FACC15", fontSize: 6.5, textAnchor: "middle", fontWeight: "bold" },

        // 右半部：独立信号侧 (SIGNAL 4-20mA)
        sigZoneTag: { text: "SIGNAL\n4-20mA", x: 60, y: 28, fill: "#10B981", fontSize: 6.5, textAnchor: "middle", fontWeight: "bold" },

        // 中间电气隔离符号
        isoSymbol: { text: "⏚ 隔离 ⏚", x: 40, y: 55, fill: "#64748B", fontSize: 6, textAnchor: "middle" },

        label: { text: "TT_4W", x: 40, y: 14, fill: "#E2E8F0", fontSize: 10, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "四线制隔离变送器", x: 40, y: 44, fill: "#94A3B8", fontSize: 7, textAnchor: "middle" }
    }),
    defaultAttributes: { "类型": "四线制独立供电型", "供电电源": "24VDC / 220VAC", "信号输出": "4-20mA (隔离有源输出)" },
    ports: [
        // 顶部两组独立端子：
        // 左边接电源：L+ (x=15), M (x=28)
        // 右边接信号：S+ (x=52), S- (x=68)
        { g: "top", ids: ["L+", "M", "S+", "S-"], xs: [15, 30, 50, 70], ys: [0, 0, 0, 0] }
    ]
};




// EPLAN 级「工程标注 / 连接」图元族（电气原理图 + 系统图通用）
//
//   1) Cable_Definition_Line     电缆定义线：一条横向蓝线穿过若干根导线，
//                                系统自动求交、在交点打线色标（BK/BN/GNYE…），
//                                并按相交芯数自动改写规格（3x1.5mm²）。
//   2) Potential_Definition_Point 电位定义点：**EPLAN 原厂 6×6 微型斜划**——
//                                45° 短线（0.5,0.5 → 5.5,5.5），无圆圈，单点吸附在
//                                导线与点阵交点上（用户 2026-10-27 定版，替换旧的"引线+空心圆"）。
//                                电位名/规格挂在斜线右侧，按电位名自动配色。
//   3) Device_Connection_Point   设备连接点：引线 + 空心圆 + 下方 "-U1:1" 标号。
//
//   ★ 三者只管「几何 + 默认文字」；**行为**（求交引擎 / 自动配色 / 划线生成端子排）
//     全在 js/13.systemdef.js 末尾的「EPLAN 穿越相交自动捕获引擎」。
//   ★ Id 已进 __COMMON_SYMBOL_TYPES（三图通用），与 C# ElectricalCatalog._commonTypes 一致。


// 电缆定义线的内部几何常量（13.systemdef.js 的求交引擎读同一份，禁止各写一套）
//   ★ 2026-10 收窄：原 420×56 的节点框"选中时围出一大片空白"（用户反馈）。
//     现在节点框紧贴内容：左 100 是铭牌文字区，右侧蓝线直接顶到框边。
window.CABLE_DEF_LINE_GEOM = {
    nodeWidth: 240,
    nodeHeight: 46,
    textZoneWidth: 100, // 左侧铭牌文字区（文字一律右对齐到这条竖线上）
    lineX1: 100,        // 蓝线起点（本地坐标）
    lineX2: 240,        // 蓝线终点（= 节点宽度，画线生成时按拖拽长度拉伸）
    lineY: 40,          // 蓝线的本地 Y
    markY: 36,          // 线色标文字基线（压在蓝线上方，与 EPLAN 原厂版式一致）
    markSlotCount: 12,  // 最多 12 芯（6*2*1.5mm² = 12 芯，是现有电缆预设里最多的）
};

(function defineCableDefinitionLine() {
    const G = window.CABLE_DEF_LINE_GEOM;

    const markup = [
        // 左侧铭牌区：透明但**可命中** —— 抓住铭牌就能拖动整条电缆定义线
        { tagName: "rect", selector: "textZone" },
        // 蓝线的加宽命中带（可见线只有 2px，手抓不住；与 X6 边 wrap 加宽同一思路）
        { tagName: "line", selector: "cableHit" },
        // 电缆贯穿线本体
        { tagName: "line", selector: "cableLine" },
        // 左上方阶梯式铭牌（-W1 / 3x1.5mm² / 300/500V / 用途）
        { tagName: "text", selector: "tagBmk" },
        { tagName: "text", selector: "tagSpec" },
        { tagName: "text", selector: "tagVoltage" },
        { tagName: "text", selector: "tagDesc" },
    ];
    // 交点线色标槽位（初始全空；由求交引擎按交点从左到右写入 BK/BN/GNYE…）
    for (let i = 1; i <= G.markSlotCount; i += 1) {
        markup.push({ tagName: "text", selector: "colorMark" + i });
    }

    SYMBOL_DEFS.Cable_Definition_Line = {
        width: G.nodeWidth,
        height: G.nodeHeight,
        color: "#2563EB", // EPLAN 标志性电缆深蓝
        markup: markup,
        attrs: () => {
            const a = {
                // ★ fill 必须写 "transparent"（不是 "none"）："none" 不可命中。
                //   再叠 pointerEvents:"all" —— 与"电缆定义（边标签）"同一套保命写法。
                textZone: {
                    refX: 0, refY: 0,
                    x: 0, y: 0, width: G.textZoneWidth, height: G.nodeHeight,
                    fill: "transparent", stroke: "none", pointerEvents: "all",
                },
                cableHit: {
                    refX: 0, refY: 0,
                    x1: G.lineX1, y1: G.lineY, x2: G.lineX2, y2: G.lineY,
                    stroke: "transparent", strokeWidth: 10, fill: "none", pointerEvents: "all",
                },
                cableLine: {
                    refX: 0, refY: 0,
                    x1: G.lineX1, y1: G.lineY, x2: G.lineX2, y2: G.lineY,
                    stroke: "#2563EB", strokeWidth: 0.5, fill: "none",
                },
                // 左侧铭牌：右对齐到蓝线起点（textAnchor:"end"），与截图版式一致
                tagBmk: { refX: 0, refY: 0, x: G.lineX1, y: 9, text: "-W1", fill: "#2563EB", fontSize: 11, fontWeight: "bold", fontFamily: "Arial, sans-serif", textAnchor: "end" },
                tagSpec: { refX: 0, refY: 0, x: G.lineX1, y: 19, text: "3x1.5mm²", fill: "#2563EB", fontSize: 10, fontWeight: "bold", fontFamily: "Arial, sans-serif", textAnchor: "end" },
                tagVoltage: { refX: 0, refY: 0, x: G.lineX1, y: 28, text: "300/500V", fill: "#2563EB", fontSize: 9, fontFamily: "Arial, sans-serif", textAnchor: "end" },
                tagDesc: { refX: 0, refY: 0, x: G.lineX1, y: 38, text: "防爆风机电缆", fill: "#E2E8F0", fontSize: 9, fontFamily: "Arial, sans-serif", textAnchor: "end" },
            };
            for (let i = 1; i <= G.markSlotCount; i += 1) {
                a["colorMark" + i] = {
                    refX: 0, refY: 0,
                    x: G.lineX1, y: G.markY, text: "",
                    fill: "#DC2626", fontSize: 7, fontWeight: "bold",
                    fontFamily: "Arial, sans-serif", textAnchor: "start",
                };
            }
            return a;
        },
        defaultAttributes: {
            "显示设备标识符": "-W1",
            "规格型号": "3x1.5mm²",
            "额定电压": "300/500V",
            "功能文本": "防爆风机电缆",
        },
        // 不声明任何端口：电缆定义线是"标注图元"，不参与电气连接
        ports: [],
    };
})();


// EPLAN 标准电位定义点 (Potential Definition Point: 20 × 20)
//   竖直引线 + 空心圆，圆心正好落在网格点上；右侧展开电位名与"电压 截面"。

// =========================================================================
// EPLAN 原厂标准：微型电位定义点 (Potential Definition Point: 6 × 6 px 紧凑版)
// 特征：完全复刻 EPLAN 截图 —— 45° 斜划线，**无圆圈**，尺寸 6×6，
//       端口中心 (3,3) 直接吸附在导线与点阵的交点上（"直接放置在导线上即可"）。
// ★ 2026-10-27 用户定版，替换旧的 20×20「竖直引线 + 空心圆」版本。
//   · 端口 id = "in"（旧版是 "1"）——历史图纸由 window.__migratePotentialPoints()
//     在 loadDiagram 后原地迁移（含导线 source/target 的 port 引用）；
//   · markup 只有三个 selector，`updatePotentialPoint` 按 slashLine/potName 上色。
// =========================================================================
SYMBOL_DEFS.Potential_Definition_Point = {
    width: 6,
    height: 6,
    // ★ 2026-10-27 用户：黑色在深色画布上看不清 ⇒ 改紫色（电位着色时仍按电位名变色）
    color: "#A855F7",
    ignoreContentScale: true,  // 6×6 太小，统一缩放会把斜线拉变形
    hidePortLabels: true,      // 单吸附点，不显示端子号
    markup: [
        { tagName: "line", selector: "slashLine" },   // 45° 斜划线
        { tagName: "text", selector: "potName" },     // 电位名（+24V / L1 …）
        { tagName: "text", selector: "voltageSpec" }  // 电压等级 + 截面
    ],
    attrs: () => ({
        // ★ 核心 45° 斜划线：从 (0.5,0.5) 划到 (5.5,5.5)，几何中心 (3,3) = 吸附点
        slashLine: {
            x1: 0.5, y1: 0.5,
            x2: 5.5, y2: 5.5,
            stroke: "#A855F7",
            strokeWidth: 0.5,
            strokeLinecap: "round"
        },
        // 电位名：紧凑排在斜线右上侧
        potName: {
            text: "+24V",
            refX: 0, refY: 0,
            x: 8, y: -2,
            fill: "#C084FC",
            fontSize: 8,
            fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "start"
        },
        // 电压等级与截面：排在电位名下方
        voltageSpec: {
            text: "24VDC 1.5mm²",
            refX: 0, refY: 0,
            x: 8, y: 7,
            fill: "#64748B",
            fontSize: 6.5,
            fontFamily: "Arial, sans-serif",
            textAnchor: "start"
        }
    }),
    defaultAttributes: {
        "电位名称": "+24V",
        "电压": "24VDC",
        "截面": "1.5mm²"
    },
    // 单吸附点：中心 (3,3) 直接落在导线与点阵交点上
    ports: [
        { g: "top", ids: ["in"], xs: [3], ys: [3] }
    ]
};


// =========================================================================
// 电位连接点 (Potential Connection Point) —— **旧版 PDP 几何的保留形态**
//   引线 + 空心圆（圆心 (10,15) 锁网格），用户 2026-10-27 定版：
//     · 与 6×6 微型斜划（Potential_Definition_Point）分工不同：
//       斜划 = 贴在导线上的**电位定义**（不打断导线、按几何赋值）；
//       本符号 = **只允许导线端点连接**（从圆心端口拉线，不参与打断/贴线）。
//     · 颜色统一改成紫色（黑色在深色画布上看不清）。
// =========================================================================
SYMBOL_DEFS.Potential_Connection_Point = {
    width: 20,
    height: 20,
    color: "#A855F7",
    markup: [
        { tagName: "line", selector: "stem" },
        { tagName: "circle", selector: "ring" },
        { tagName: "text", selector: "potName" },
        { tagName: "text", selector: "voltageSpec" },
    ],
    attrs: (c) => ({
        // 引线：从框顶 (10,0) 下探到圆环外缘 (10,10)
        stem: { refX: 0, refY: 0, x1: 10, y1: 0, x2: 10, y2: 10, stroke: c, strokeWidth: 0.5, fill: "none" },
        // 圆心 (10,15)、半径 5：10 与 15 都是 5 的倍数，节点吸附后圆心必落在网格点上
        ring: { cx: 10, cy: 15, r: 5, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        potName: { refX: 0, refY: 0, x: 20, y: 9, text: "+24V", fill: "#C084FC", fontSize: 8.5, fontWeight: "bold", fontFamily: "Arial, sans-serif", textAnchor: "start" },
        voltageSpec: { refX: 0, refY: 0, x: 20, y: 18, text: "DC24V 1.5mm²", fill: "#94A3B8", fontSize: 7, fontFamily: "Arial, sans-serif", textAnchor: "start" },
    }),
    defaultAttributes: { "电位名称": "+24V", "电压": "DC24V", "截面": "1.5mm²" },
    // 只提供可吸附磁点，不显示端子号（不产生"一片悬空端子"）
    hidePortLabels: true,
    ports: [
        // 电位连接点 = 圆心 (10,15)：导线端点直接接在这里
        { g: "top", ids: ["1"], xs: [10], ys: [15] },
    ],
};



// EPLAN 标准设备连接点 (Device Connection Point / DCP: 20 × 26)
//   引线 + 空心圆 + 下方居中 -U1:1（黑盒设备的引出脚）。

SYMBOL_DEFS.Device_Connection_Point = {
    width: 20,
    height: 26,
    color: "#2563EB",
    markup: [
        { tagName: "line", selector: "leadLine" },
        { tagName: "circle", selector: "pinCircle" },
        { tagName: "text", selector: "connTag" },
    ],
    attrs: () => ({
        // 引线：框顶 (10,0) → 圆环外缘 (10,6)；框顶即接线点（位置吸附后必在网格点上）
        leadLine: { refX: 0, refY: 0, x1: 10, y1: 0, x2: 10, y2: 6, stroke: "#2563EB", strokeWidth: 0.5, fill: "none" },
        pinCircle: { cx: 10, cy: 10, r: 4, fill: "#0A0E1A", stroke: "#2563EB", strokeWidth: 0.5 },
        connTag: { refX: 0, refY: 0, x: 10, y: 24, text: "-U1:1", fill: "#E2E8F0", fontSize: 8.5, fontWeight: "bold", fontFamily: "Consolas, 'Courier New', monospace", textAnchor: "middle" },
    }),
    defaultAttributes: { "设备标识符": "-U1", "连接点代号": "1", "连接点类型": "常规电气" },
    hidePortLabels: true,
    ports: [
        { g: "top", ids: ["1"], xs: [10], ys: [0] },
    ],
};



// EPLAN 标准黑盒 / 结构盒子 (Black Box / Location Box: 120 × 90 px 默认可缩放)
// 特征：深青色点划线 (Dash-dot) + 内部完全物理穿透 + 左上角设备/位置标识符

SYMBOL_DEFS.BlackBox_Location = {
    width: 120,
    height: 90,
    color: "#00646E", // EPLAN 标志性青绿/深青色
    markup: [
        // 1. 点划线主体外框 (Dash-Dot 线型)
        { tagName: "rect", selector: "body" },
        // 2. 左上角设备标识符 (如 -U1 或 +FIELD)
        { tagName: "text", selector: "label" },
        // 3. 辅助功能描述文本 (如 "现场仪表接线盒")
        { tagName: "text", selector: "descTag" }
    ],
    attrs: c => ({
        // ★ 核心点划线特征：一段长线(12px) + 一点(2px) + 间距，完全还原截图！
        body: {
            refWidth: "100%",
            refHeight: "100%",
            fill: "rgba(0, 100, 110, 0.02)", // 极浅的青绿半透背景
            stroke: "#00646E",
            strokeWidth: 2,
            strokeDasharray: "14,3,2,3", // EPLAN 经典点划线 (Dash-Dot-Dash)
            rx: 2,
            ry: 2,
            style: { pointerEvents: "none" } // ★ 关键：内部完全穿透，绝不拦截内部元件连线与框选！
        },

        // 左上角设备代号：稍微偏出框外上方或左上角内侧
        label: {
            text: "-U1",
            refX: 8,
            refY: 8,
            fill: "#00646E",
            fontSize: 12,
            fontWeight: "bold",
            fontFamily: "Arial, sans-serif",
            textAnchor: "start",
            textVerticalAnchor: "top"
        },

        // 描述文字 (灰色小字)
        descTag: {
            text: "黑盒设备",
            refX: 8,
            refY: 24,
            fill: "#64748B",
            fontSize: 8,
            fontFamily: "Arial, sans-serif",
            textAnchor: "start",
            textVerticalAnchor: "top"
        }
    }),
    defaultAttributes: {
        "设备标识符": "-U1",
        "结构类型": "黑盒 (Black Box)",
        "位置代号": "+FIELD",
        "描述": "现场就地仪表箱"
    },
    ports: [] // 黑盒边缘通过放置 "设备连接点" 实现接线，本体无固定死端口
};



// =========================================================================
// 标准母线连接点 (Busbar Connection Point: 20 × 20 px)
// 特征：垂直引线 + 下方空心正圆 + 横穿圆圈底部的水平母线压线 (纯正工程蓝)
// =========================================================================
SYMBOL_DEFS.Busbar_Connection_Point = {
    width: 20,
    height: 20,
    color: "#0000FF", // 截图同款高饱和度纯正工业蓝
    markup: [
        // 1. 顶部垂直引入导线 (从 10,0 扎入圆圈顶 10,8)
        { tagName: "line", selector: "stem" },
        // 2. 核心空心圆圈 (圆心 10,12, 半径 4)
        { tagName: "circle", selector: "circleRing" },
        // 3. ★ 核心特征：穿透圆圈下部的水平粗割线 (从 4,14 到 16,14)
        { tagName: "line", selector: "crossBar" },
        // 4. 文字标号 (默认在左侧或下方，如 -WE1:1)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 垂直引线 (线宽 1.8px)
        stem: { x1: 10, y1: 0, x2: 10, y2: 8, stroke: "#0000FF", strokeWidth: 0.5 },

        // 空心圆圈 (圆心 10,12，外径 8px，黑色填底保证穿透)
        circleRing: { cx: 10, cy: 12, r: 4, fill: "#0A0E1A", stroke: "#0000FF", strokeWidth: 0.5 },

        // ★ 截图中极具辨识度的穿刺横线：长 12px，线宽 2px，水平横穿圆圈靠下位置
        crossBar: { x1: 4, y1: 12, x2: 16, y2: 12, stroke: "#0000FF", strokeWidth: 0.5, strokeLinecap: "round" },

        label: {
            text: "-WE:1",
            refX: 0, refY: 0,
            x: 22, y: 14,
            fill: "#0000FF",
            fontSize: 8,
            fontWeight: "bold",
            fontFamily: "Arial",
            textAnchor: "start"
        }
    }),
    defaultAttributes: {
        "设备标识符": "-WE",
        "连接点代号": "1",
        "类型": "母线连接点"
    },
    // 单端口：引线顶端 (10,0) 允许导线直接垂直连入，绝无折角！
    ports: [
        { g: "top", ids: ["in"], xs: [10], ys: [0] }
    ]
};


window.SYMBOL_DEFS = SYMBOL_DEFS;