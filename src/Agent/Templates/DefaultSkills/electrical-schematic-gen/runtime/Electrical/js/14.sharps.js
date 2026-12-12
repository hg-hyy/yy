

// 工业级：CAD 自由几何图形绘制引擎 (Line, Rect, Circle)

window.CURRENT_DRAW_TOOL = null; // null | 'line' | 'rect' | 'circle'
window.DRAW_SESSION = null;

// 1. 激活指定绘图工具 (由 WPF Ribbon 或快捷键调用)
window.startDrawPrimitive = function (toolType) {
    window.CURRENT_DRAW_TOOL = toolType;
    const container = document.getElementById("container");
    container.style.cursor = "crosshair"; // 准星鼠标指示

    // 绘制期间暂时屏蔽橡皮筋框选，避免冲突
    const selection = graph.getPlugin('selection');
    if (selection) selection.disableRubberband();

    postToHost({
        type: "statusNotice",
        message: `已进入【绘制${toolType.toUpperCase()}】模式：在画布上按住左键拖拽绘制，按 Esc 键退出`
    });
};

// 2. 取消绘图模式
window.cancelDrawPrimitive = function () {
    window.CURRENT_DRAW_TOOL = null;
    window.DRAW_SESSION = null;
    window.DRAW_LINE_CHAIN_END = null;
    const container = document.getElementById("container");
    container.style.cursor = "default";

    // 恢复橡皮筋框选
    const selection = graph.getPlugin('selection');
    if (selection) selection.enableRubberband();
};

// 按 Esc 键退出绘制模式
window.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && window.CURRENT_DRAW_TOOL) {
        window.cancelDrawPrimitive();
        postToHost({ type: "statusNotice", message: "已退出绘图模式" });
    }
});

// 3. 核心绘图生命周期交互 (按下 -> 拖动预览 -> 松开落位)
(function initPrimitiveDrawing() {
    const container = document.getElementById("container");

    // ★ 绘制模式用"捕获阶段"拦截 mousedown（不再依赖 blank 事件）：
    //   连续绘制时第二笔往往按在上一段直线的磁吸范围内，X6 会判成
    //   "点中边"而不触发 blank:mousedown —— CAD 绘图工具应在捕获层接管。
    container.addEventListener("mousedown", (e) => {
        if (!window.CURRENT_DRAW_TOOL || e.button !== 0) return;
        e.stopPropagation();
        e.preventDefault();

        // 获取经过网格吸附的绝对逻辑坐标
        const p = graph.clientToLocal(e.clientX, e.clientY);
        let startX = window.snapToGridStep(p.x);
        let startY = window.snapToGridStep(p.y);

        // ★ CAD 对象捕捉（端点 / 中点 / 圆心 / 圆周）：优先于网格吸附
        if (typeof getSnapPoint === "function") {
            const snap = getSnapPoint({ x: e.clientX, y: e.clientY });
            if (snap) { startX = snap.x; startY = snap.y; }
        }

        // ★ 连续绘制直线：上一段刚画完（未退出工具）且本次按下点在上一段
        //   末端附近（≤20 逻辑像素）→ 从末端接续画下一段（可任意换方向）；
        //   点在别处 → 另起一条独立直线。Esc / 切工具退出。
        if (window.CURRENT_DRAW_TOOL === 'line' && window.DRAW_LINE_CHAIN_END) {
            const chain = window.DRAW_LINE_CHAIN_END;
            if (Math.hypot(p.x - chain.x, p.y - chain.y) <= 20) {
                startX = chain.x;
                startY = chain.y;
            } else {
                window.DRAW_LINE_CHAIN_END = null;
            }
        }

        window.DRAW_SESSION = {
            tool: window.CURRENT_DRAW_TOOL,
            startX: startX,
            startY: startY,
            tempCell: null
        };
    }, true);

    // 鼠标移动：实时橡皮筋几何预览（捕获阶段，与 mousedown 同源）
    container.addEventListener("mousemove", (e) => {
        if (!window.DRAW_SESSION) return;

        const p = graph.clientToLocal(e.clientX, e.clientY);
        let curX = window.snapToGridStep(p.x);
        let curY = window.snapToGridStep(p.y);

        // ★ CAD 对象捕捉（端点 / 中点 / 圆心 / 圆周）优先于网格，并显示视觉指示器
        let markKind = null;
        if (typeof getSnapPoint === "function") {
            const snap = getSnapPoint({ x: e.clientX, y: e.clientY });
            if (snap) {
                curX = snap.x;
                curY = snap.y;
                markKind = (snap.circleKind === "center" || (snap.type === "edgePoint" && snap.ratio === 0.5) ||
                    snap.polyKind === "mid")
                    ? "center"
                    : (snap.type === "edgePoint" || snap.polyKind === "vertex" || snap.polyKind === "edge") ? "end" : "boundary";
                if (typeof showSnapMark === "function") showSnapMark({ x: curX, y: curY }, markKind);
            } else if (typeof hideSnapMark === "function") {
                hideSnapMark();
            }
        }
        const sess = window.DRAW_SESSION;
        const sx = sess.startX;
        const sy = sess.startY;

        // --- 绘制直线 (Line / Edge) ---
        if (sess.tool === 'line') {
            if (!sess.tempCell) {
                sess.tempCell = graph.addEdge({
                    source: { x: sess.startX, y: sess.startY },
                    target: { x: curX, y: curY },
                    // ★ 直线就是直线：不走 manhattan 正交路由，端点可自由拖拽
                    router: { name: "normal" },
                    connector: { name: "normal" },
                    attrs: {
                        line: { stroke: "#38BDF8", strokeWidth: 0.5, targetMarker: null }
                    },
                    data: { isGeometricPrimitive: true, primitiveType: 'line' }
                });
            } else {
                sess.tempCell.setTarget({ x: curX, y: curY });
            }
        }

        // --- 绘制矩形 (Rectangle) ---
        else if (sess.tool === 'rect') {
            const x = Math.min(sess.startX, curX);
            const y = Math.min(sess.startY, curY);
            const w = Math.max(20, Math.abs(curX - sess.startX));
            const h = Math.max(20, Math.abs(curY - sess.startY));

            if (!sess.tempCell) {
                sess.tempCell = graph.addNode({
                    // 使用 electrical-symbol 基础形状，保证文字与几何统一
                    shape: "electrical-symbol",
                    x: x, y: y, width: w, height: h,
                    zIndex: 5,
                    markup: [
                        { tagName: "rect", selector: "body" },
                        { tagName: "text", selector: "label" } // 官方文本槽位
                    ],
                    attrs: {
                        body: {
                            refWidth: "100%",
                            refHeight: "100%",
                            fill: "rgba(56, 189, 248, 0.05)", // 极浅的蓝底半透
                            stroke: "#38BDF8",
                            strokeWidth: 0.5,
                            rx: 3, ry: 3
                        },
                        // ★ 默认文字：居中或位于左上角标头
                        label: {
                            text: "电源控制箱", // 默认文字，双击可改！
                            refX: 8,
                            refY: 8,
                            fill: "#38BDF8",
                            fontSize: 11,
                            fontFamily: "Arial, sans-serif",
                            fontWeight: "bold",
                            textAnchor: "start",
                            textVerticalAnchor: "top"
                        }
                    },
                    data: {
                        isGeometricPrimitive: true,
                        primitiveType: 'rect',
                        label: "电源控制箱"
                    }
                });
            } else {
                sess.tempCell.setPosition(x, y);
                sess.tempCell.resize(w, h);
            }
        }
        // --- 绘制圆形 (Circle) ---
        else if (sess.tool === 'circle') {
            const gs = window.getGridStep();
            const radius = Math.round(Math.hypot(curX - sess.startX, curY - sess.startY) / gs) * gs;
            const r = Math.max(gs * 2, radius);

            if (!sess.tempCell) {
                sess.tempCell = graph.addNode({
                    shape: "electrical-symbol",
                    x: sess.startX - r,
                    y: sess.startY - r,
                    width: r * 2,
                    height: r * 2,
                    zIndex: 5,
                    markup: [
                        { tagName: "circle", selector: "body" },
                        { tagName: "text", selector: "label" }
                    ],
                    attrs: {
                        body: {
                            cx: r, cy: r, r: r,
                            fill: "rgba(245, 158, 11, 0.05)",
                            stroke: "#F59E0B",
                            strokeWidth: 0.5
                        },
                        // 圆形文本：严格正中心居中
                        label: {
                            text: "仪表1",
                            refX: "50%",
                            refY: "50%",
                            fill: "#F59E0B",
                            fontSize: 11,
                            fontFamily: "Arial, sans-serif",
                            fontWeight: "bold",
                            textAnchor: "middle",
                            textVerticalAnchor: "middle"
                        }
                    },
                    data: {
                        isGeometricPrimitive: true,
                        primitiveType: 'circle',
                        label: "仪表1"
                    }
                });
            } else {
                sess.tempCell.setPosition(sess.startX - r, sess.startY - r);
                sess.tempCell.resize(r * 2, r * 2);
                sess.tempCell.setAttrByPath("body/cx", r);
                sess.tempCell.setAttrByPath("body/cy", r);
                sess.tempCell.setAttrByPath("body/r", r);
            }
        }


        // 2. 椭圆 (Ellipse) —— 腰形孔与非对称开孔

        else if (sess.tool === 'ellipse') {
            const rx = Math.max(10, Math.abs(curX - sx));
            const ry = Math.max(10, Math.abs(curY - sy));

            if (!sess.tempCell) {
                sess.tempCell = graph.addNode({
                    shape: "ellipse",
                    x: sx - rx, y: sy - ry,
                    width: rx * 2, height: ry * 2,
                    zIndex: 5,
                    attrs: {
                        body: { fill: "transparent", stroke: "#38BDF8", strokeWidth: 0.5, rx: rx, ry: ry }
                    },
                    data: { isGeometricPrimitive: true, primitiveType: 'ellipse' }
                });
            } else {
                sess.tempCell.setPosition(sx - rx, sy - ry);
                sess.tempCell.resize(rx * 2, ry * 2);
            }
        }


        // 3. 警示正三角形 (Triangle / 危险与流向标牌)

        else if (sess.tool === 'triangle') {
            const w = Math.max(20, Math.abs(curX - sx));
            const h = Math.max(20, Math.abs(curY - sy));
            const x = Math.min(sx, curX);
            const y = Math.min(sy, curY);

            if (!sess.tempCell) {
                sess.tempCell = graph.addNode({
                    shape: "polygon",
                    x: x, y: y, width: w, height: h,
                    zIndex: 5,
                    attrs: {
                        body: {
                            // 相对百分比构造等腰三角形：(50%, 0%) -> (100%, 100%) -> (0%, 100%)
                            refPoints: "0.5,0 1,1 0,1",
                            fill: "rgba(250, 204, 21, 0.1)", // 浅黄半透填充
                            stroke: "#FACC15",
                            strokeWidth: 0.5
                        }
                    },
                    data: { isGeometricPrimitive: true, primitiveType: 'triangle' }
                });
            } else {
                sess.tempCell.setPosition(x, y);
                sess.tempCell.resize(w, h);
            }
        }


        // 4. 菱形框 (Rhombus / 判定与扩展接口)

        else if (sess.tool === 'rhombus') {
            const w = Math.max(20, Math.abs(curX - sx));
            const h = Math.max(20, Math.abs(curY - sy));
            const x = Math.min(sx, curX);
            const y = Math.min(sy, curY);

            if (!sess.tempCell) {
                sess.tempCell = graph.addNode({
                    shape: "polygon",
                    x: x, y: y, width: w, height: h,
                    zIndex: 5,
                    attrs: {
                        body: {
                            refPoints: "0.5,0 1,0.5 0.5,1 0,0.5", // 菱形四角顶点
                            fill: "transparent",
                            stroke: "#38BDF8",
                            strokeWidth: 0.5
                        }
                    },
                    data: { isGeometricPrimitive: true, primitiveType: 'rhombus' }
                });
            } else {
                sess.tempCell.setPosition(x, y);
                sess.tempCell.resize(w, h);
            }
        }


        // 5. 修订云线 (Revision Cloud) —— 方案变更与图纸审查专用标记       
        else if (sess.tool === 'cloud') {
            const w = Math.max(40, Math.abs(curX - sx));
            const h = Math.max(30, Math.abs(curY - sy));
            const x = Math.min(sx, curX);
            const y = Math.min(sy, curY);

            if (!sess.tempCell) {
                sess.tempCell = graph.addNode({
                    shape: "rect",
                    x: x, y: y, width: w, height: h,
                    zIndex: 5,
                    attrs: {
                        body: {
                            rx: 15, ry: 15, // 借助圆角与波浪边营造云线轮廓
                            stroke: "#EF4444", // 变更云线采用警示红
                            strokeWidth: 0.5,
                            strokeDasharray: "6,3", // 虚线波浪感
                            fill: "rgba(239, 68, 68, 0.05)"
                        }
                    },
                    data: { isGeometricPrimitive: true, primitiveType: 'cloud' }
                });
            } else {
                sess.tempCell.setPosition(x, y);
                sess.tempCell.resize(w, h);
            }
        }

        // 6. 黑盒绘制分支：
        else if (sess.tool === 'blackbox') {
            const x = Math.min(sess.startX, curX);
            const y = Math.min(sess.startY, curY);
            const w = Math.max(30, Math.abs(curX - sess.startX));
            const h = Math.max(30, Math.abs(curY - sess.startY));

            if (!sess.tempCell) {
                sess.tempCell = graph.addNode({
                    shape: "electrical-symbol",
                    x: x, y: y, width: w, height: h,
                    zIndex: 2, // 处于导线与元件之下
                    markup: SYMBOL_DEFS.BlackBox_Location.markup,
                    attrs: SYMBOL_DEFS.BlackBox_Location.attrs("#00646E"),
                    data: {
                        symbolType: "BlackBox_Location",
                        label: "-U1",
                        isBlackBox: true
                    }
                });
            } else {
                sess.tempCell.setPosition(x, y);
                sess.tempCell.resize(w, h);
            }
        }

    }, true);

    // 鼠标松开：完成绘制并自动选中该几何图形
    // （捕获阶段：避免 X6 内部对 mouseup 的 stopPropagation 吞掉收尾）
    window.addEventListener('mouseup', () => {
        if (!window.DRAW_SESSION) return;

        const tool = window.DRAW_SESSION.tool;
        const cell = window.DRAW_SESSION.tempCell;
        window.DRAW_SESSION = null;
        if (typeof hideSnapMark === "function") hideSnapMark();

        if (cell) {
            // ★ CAD 行为：绘制直线后不自动选中 —— 选中态会残留高亮框、
            //   并让"下一笔"的起点拾取变得含糊；矩形/圆等一笔即退出的
            //   图形仍自动选中，方便随即改色/移位。
            if (tool !== 'line') {
                const selection = graph.getPlugin('selection');
                if (selection && selection.select) selection.select(cell);
            }

            postToHost({
                type: "statusNotice",
                message: `几何图形绘制完成！`
            });
        }

        // ★ 直线支持连续绘制：不退出工具，记住末端供下一段接续
        //   （下一笔按在末端附近 20px 内即链式续画，可任意换方向；
        //     按 Esc / 切换工具退出；其他图形仍是一笔一退出）
        if (tool === 'line' && window.CURRENT_DRAW_TOOL === 'line') {
            if (cell) {
                const t = cell.getTarget();
                window.DRAW_LINE_CHAIN_END = (t && typeof t.x === 'number')
                    ? { x: t.x, y: t.y }
                    : null;
            }
            postToHost({
                type: "statusNotice",
                message: "直线绘制完成，可继续拖拽绘制下一段（从上一段末端附近按下可接续）；Esc 退出"
            });
            return;
        }
        window.DRAW_LINE_CHAIN_END = null;

        // 绘制一次后自动退出绘图模式，恢复默认光标
        window.cancelDrawPrimitive();
    }, true);
})();

// ★ 手绘几何图元的"拖边改尺寸"适配：
//   Transform 手柄改变外框后，圆/椭圆的绝对半径属性必须跟着重算，
//   否则拉大方框后圆还是原来的 r（矩形用 refWidth 自适应，无需处理）。
graph.on("node:change:size", ({ node }) => {
    try {
        const d = (node.getData && node.getData()) || {};
        if (!d.isGeometricPrimitive) return;
        let size = node.getSize();
        // 圆：强制外框方形（X6 Transform 已是非等比模式），拖任意手柄都得到正圆
        if (d.primitiveType === "circle" && !node._circleSyncing &&
            Math.abs(size.width - size.height) > 0.5) {
            const m = Math.max(size.width, size.height);
            node._circleSyncing = true;
            node.resize(m, m);
            node._circleSyncing = false;
            size = node.getSize();
        }
        if (d.primitiveType === "circle") {
            const r = Math.max(5, Math.min(size.width, size.height) / 2);
            node.setAttrByPath("body/cx", size.width / 2);
            node.setAttrByPath("body/cy", size.height / 2);
            node.setAttrByPath("body/r", r);
        } else if (d.primitiveType === "ellipse") {
            node.setAttrByPath("body/rx", Math.max(5, size.width / 2));
            node.setAttrByPath("body/ry", Math.max(5, size.height / 2));
        }
    } catch (e) { /* 图元属性槽位缺失时忽略 */ }
});



// 工业级：CAD 尺寸标注引擎



const gridSize = () => (typeof window.getGridStep === 'function') ? window.getGridStep() : 5;
const snapG = v => Math.round(v / gridSize()) * gridSize();

// precise=true（按住 Alt）：对象精确吸附；否则：自由点才取整到网格
function getMeasurePoint(clientPt, precise) {
    const s = getSnapPoint(clientPt);          // 沿用之前的对象/导线吸附
    if (!s) return { type: 'free', x: snapG(0), y: snapG(0) };

    // ★ 核心修复（无法自动吸附边）：
    //   当吸附到"元件边界/角点/导线"时，坐标已经是精确落点，
    //   这里绝不能再 snapG() 取整 —— 那会把点从边上挪回网格，导致"吸不上边"。
    //   只有真正的自由点才做网格取整。
    if (s.type === 'node' || s.type === 'edge' || s.type === 'edgePoint') return s;
    if (precise) return s;
    return { type: 'free', x: snapG(s.x), y: snapG(s.y) };
}

// 点到矩形边界的最近点
function nearestOnRect(p, r) {
    const cx = Math.max(r.x, Math.min(p.x, r.x + r.width));
    const cy = Math.max(r.y, Math.min(p.y, r.y + r.height));
    if (cx !== p.x || cy !== p.y) return { x: cx, y: cy };   // 在外部：夹取即边界点
    const dl = p.x - r.x, dr = r.x + r.width - p.x, dt = p.y - r.y, db = r.y + r.height - p.y;
    const m = Math.min(dl, dr, dt, db);
    if (m === dl) return { x: r.x, y: p.y };
    if (m === dr) return { x: r.x + r.width, y: p.y };
    if (m === dt) return { x: p.x, y: r.y };
    return { x: p.x, y: r.y + r.height };
}

// 把吸附结果转成 X6 的 terminal：绑定到 cell，对象移动时标注跟随
function toTerminal(s) {
    if (s.type === 'node' && s.node.getAngle() === 0) {
        // ★ 锚点基准必须与 X6 一致：topLeft 锚点的 dx/dy 是相对
        //   "终端容器元素的渲染 bbox"（view.getBBoxOfElement(container)，
        //   含溢出内容如元件右侧的端子号文字），而不是模型 size。
        //   旧实现用 node.getBBox()（模型框），有溢出内容的元件
        //   （如断路器）尺寸标注端点会偏移溢出量，箭头戳进元件。
        let r = s.node.getBBox();
        try {
            const view = graph.findViewByCell(s.node);
            if (view && typeof view.getBBoxOfElement === "function" && view.container) {
                r = view.getBBoxOfElement(view.container);
            }
        } catch (err) { /* 回退模型框 */ }
        return {
            cell: s.node.id,
            anchor: { name: 'topLeft', args: { dx: s.x - r.x, dy: s.y - r.y } },
            connectionPoint: 'anchor'                       // 不要再往轮廓推
        };
    }
    // 端点/中点捕捉：ratio 锚点绑定到导线/直线（0=起点 0.5=中点 1=终点），
    // 对象移动时标注端点跟随路径 —— CAD 对象标注语义。
    if ((s.type === 'edge' || s.type === 'edgePoint') && typeof s.ratio === 'number') {
        return { cell: s.edge.id, anchor: { name: 'ratio', args: { ratio: s.ratio } } };
    }
    return { x: s.x, y: s.y };                               // 自由点/旋转节点：退回坐标
}


// 取节点真实渲染轮廓（优先 body 元素，其次整个节点容器），转成画布坐标
function getNodeRect(node) {
    const view = graph.findViewByCell(node);
    const el = view?.findOne?.('body') || view?.container;
    if (el?.getBoundingClientRect) {
        const b = el.getBoundingClientRect();
        const tl = graph.clientToLocal(b.left, b.top);
        const br = graph.clientToLocal(b.right, b.bottom);
        return { x: tl.x, y: tl.y, width: br.x - tl.x, height: br.y - tl.y };
    }
    const r = node.getBBox();
    return { x: r.x, y: r.y, width: r.width, height: r.height };
}

// ── 圆 / 椭圆图元几何信息（画布坐标）─────────────────────────────
//   圆图元不参与内容缩放（isContentScalable 排除），body cx/cy/r 即最终渲染值。
function getCircleGeom(node) {
    try {
        const d = (node.getData && node.getData()) || {};
        if (!d.isGeometricPrimitive) return null;
        if (d.primitiveType !== 'circle' && d.primitiveType !== 'ellipse') return null;
        const pos = node.getPosition();
        const size = node.getSize();
        const isCircle = d.primitiveType === 'circle';
        const num = (path, fb) => {
            const v = node.getAttrByPath ? node.getAttrByPath(path) : undefined;
            return Number.isFinite(+v) ? +v : fb;
        };
        const cx = pos.x + num('body/cx', size.width / 2);
        const cy = pos.y + num('body/cy', size.height / 2);
        const rx = num(isCircle ? 'body/r' : 'body/rx', size.width / 2);
        const ry = isCircle ? rx : num('body/ry', size.height / 2);
        if (!(rx > 0 && ry > 0)) return null;
        return { cx, cy, rx, ry, center: { x: cx, y: cy }, node };
    } catch (err) { return null; }
}

// ── 多边形图元几何信息（三角形 / 菱形，画布坐标）─────────────────
//   refPoints 是相对外框的分数坐标，顶点即真实斜边端点。
//   旋转的图元绕外框中心同步旋转（与 SVG rotate 顺时针语义一致）。
function getPolygonGeom(node) {
    try {
        const d = (node.getData && node.getData()) || {};
        if (!d.isGeometricPrimitive) return null;
        if (d.primitiveType !== 'triangle' && d.primitiveType !== 'rhombus') return null;
        const FALLBACK = d.primitiveType === 'triangle'
            ? '0.5,0 1,1 0,1'
            : '0.5,0 1,0.5 0.5,1 0,0.5';
        let raw = null;
        try { raw = node.getAttrByPath ? node.getAttrByPath('body/refPoints') : null; } catch (err) { }
        if (typeof raw !== 'string' || !raw.trim()) raw = FALLBACK;
        const pos = node.getPosition();
        const size = node.getSize();
        const pts = [];
        for (const pair of raw.trim().split(/\s+/)) {
            const seg = pair.split(',');
            const fx = parseFloat(seg[0]), fy = parseFloat(seg[1]);
            if (Number.isFinite(fx) && Number.isFinite(fy)) {
                pts.push({ x: pos.x + fx * size.width, y: pos.y + fy * size.height });
            }
        }
        if (pts.length < 3) return null;
        const angle = (node.getAngle && node.getAngle()) || 0;
        if (angle) {
            const cx = pos.x + size.width / 2, cy = pos.y + size.height / 2;
            const rad = angle * Math.PI / 180;
            const cos = Math.cos(rad), sin = Math.sin(rad);
            for (const pt of pts) {
                const dx = pt.x - cx, dy = pt.y - cy;
                pt.x = cx + dx * cos - dy * sin;
                pt.y = cy + dx * sin + dy * cos;
            }
        }
        return { pts, node };
    } catch (err) { return null; }
}

// 点是否在多边形内部（射线法）
function pointInPolygon(pt, pts) {
    let inside = false;
    for (let i = 0, j = pts.length - 1; i < pts.length; j = i++) {
        const xi = pts[i].x, yi = pts[i].y, xj = pts[j].x, yj = pts[j].y;
        if (((yi > pt.y) !== (yj > pt.y)) &&
            (pt.x < (xj - xi) * (pt.y - yi) / ((yj - yi) || 1e-9) + xi)) inside = !inside;
    }
    return inside;
}

// 点到多边形边界的最近点（逐边取垂足投影的最小值，含斜边）
function nearestOnPolygon(p, pts) {
    let best = null, bd = Infinity;
    for (let i = 0; i < pts.length; i++) {
        const a = pts[i], b = pts[(i + 1) % pts.length];
        const pr = projectPointToLineSegment(p.x, p.y, a.x, a.y, b.x, b.y);
        if (pr.dist < bd) { bd = pr.dist; best = { x: pr.x, y: pr.y }; }
    }
    return best;
}

// 多边形面积（鞋带公式，鼠标落在多个多边形内时选更小的那个）
function polygonArea(pts) {
    let a = 0;
    for (let i = 0, j = pts.length - 1; i < pts.length; j = i++) {
        a += (pts[j].x - pts[i].x) * (pts[j].y + pts[i].y);
    }
    return Math.abs(a / 2);
}

// ── 捕捉指示器（CAD 对象捕捉的视觉反馈）──────────────────────────
let snapMarkEl = null;
function showSnapMark(localPt, kind) {
    try {
        if (!snapMarkEl) {
            snapMarkEl = document.createElement('div');
            snapMarkEl.style.cssText =
                'position:fixed;width:9px;height:9px;margin:-4.5px 0 0 -4.5px;' +
                'border:1.5px solid #FACC15;background:rgba(250,204,21,.28);' +
                'pointer-events:none;z-index:99999;display:none;';
            document.body.appendChild(snapMarkEl);
        }
        const c = graph.localToClient({ x: localPt.x, y: localPt.y });
        snapMarkEl.style.left = c.x + 'px';
        snapMarkEl.style.top = c.y + 'px';
        // 形状区分：圆心/中点 = 圆环，端点/边界 = 方块
        snapMarkEl.style.borderRadius = (kind === 'center' || kind === 'mid') ? '50%' : '2px';
        snapMarkEl.style.display = 'block';
    } catch (err) { /* 坐标换算失败时静默 */ }
}
function hideSnapMark() {
    if (snapMarkEl) snapMarkEl.style.display = 'none';
}

// ── 尺寸界线路径（CAD 风格）─────────────────────────────────────
//   P  = 测量点（对象上的真实点），Pp = 尺寸线端点（投影点），off = P - Pp
//   off 较大 → 完整界线：从测量点(留 1.5px 间隙)画到投影点外 3px（超出量）
//   off ≈ 0（端点即测量点）→ 垂直于尺寸线的短界线穿越端点（±4px）
function buildExtPath(P, Pp, off, dirX, dirY) {
    const len = Math.hypot(off.x, off.y);
    const fmt = (v) => Math.round(v * 100) / 100;
    if (len > 2.5) {
        const ux = off.x / len, uy = off.y / len;
        const x1 = P.x + ux * 1.5, y1 = P.y + uy * 1.5;
        const x2 = Pp.x - ux * 3, y2 = Pp.y - uy * 3;
        return `M ${fmt(x1)} ${fmt(y1)} L ${fmt(x2)} ${fmt(y2)}`;
    }
    const L = Math.hypot(dirX, dirY) || 1;
    const px = -dirY / L, py = dirX / L;
    return `M ${fmt(P.x - px * 4)} ${fmt(P.y - py * 4)} L ${fmt(P.x + px * 4)} ${fmt(P.y + py * 4)}`;
}

// ── 边的真实渲染端点（local 坐标）───────────────────────────────
//   ★ getSourcePoint/getTargetPoint 在 anchor 终端下与实际渲染路径不一致
//     （内部用了另一套 bbox 基准），渲染路径才是唯一真相。
function getPathEnds(view) {
    try {
        const el = view && view.container && view.container.querySelector('path');
        if (!el || typeof el.getTotalLength !== 'function') return null;
        const len = el.getTotalLength();
        if (!len) return null;
        const s = el.getPointAtLength(0);
        const t = el.getPointAtLength(len);
        return { a: { x: s.x, y: s.y }, b: { x: t.x, y: t.y } };
    } catch (err) { return null; }
}

function getSnapPoint(clientPt) {
    const p = graph.clientToLocal(clientPt.x, clientPt.y);
    const radius = 15 / graph.zoom();
    let best = null, bestD = radius;
    const consider = (pt, info, bonus = 0) => {
        const d = Math.hypot(pt.x - p.x, pt.y - p.y) - bonus;
        if (d < bestD) { bestD = d; best = { x: pt.x, y: pt.y, ...info }; }
    };

    const allNodes = graph.getNodes().filter(n => {
        const d = n.getData() || {};
        return !d.isFrame && n.shape !== 'junction-dot';
    });
    const circleNodes = [];
    const polyNodes = [];
    const rectNodes = [];
    for (const n of allNodes) {
        if (getCircleGeom(n)) circleNodes.push(n);
        else if (getPolygonGeom(n)) polyNodes.push(n);
        else rectNodes.push(n);
    }
    const edges = graph.getEdges().filter(e => !e.getData()?.isDimension);

    // ── 1. 圆 / 椭圆图元：圆心与圆周捕捉（CAD 圆心捕捉，优先级最高）──
    let circleHit = null;   // 鼠标落在某个圆内部时，兜底强制吸圆周
    for (const node of circleNodes) {
        const g = getCircleGeom(node);
        if (!g) continue;
        // 圆心
        consider(g.center, { type: 'node', node, circleKind: 'center', circleId: node.id }, radius * 0.9);
        // 圆周最近点（沿视线方向的椭圆参数角）
        const ang = Math.atan2((p.y - g.cy) / g.ry, (p.x - g.cx) / g.rx);
        consider({ x: g.cx + g.rx * Math.cos(ang), y: g.cy + g.ry * Math.sin(ang) },
            { type: 'node', node, circleKind: 'boundary', circleId: node.id }, radius * 0.55);
        // 8 个 45° 特征点（象限点优先）
        for (let k = 0; k < 8; k++) {
            const th = k * Math.PI / 4;
            consider({ x: g.cx + g.rx * Math.cos(th), y: g.cy + g.ry * Math.sin(th) },
                { type: 'node', node, circleKind: 'boundary', circleId: node.id }, radius * 0.5);
        }
        const nx = (p.x - g.cx) / g.rx, ny = (p.y - g.cy) / g.ry;
        if (nx * nx + ny * ny < 1 && (!circleHit || g.rx * g.ry < circleHit.rx * circleHit.ry)) circleHit = g;
    }

    // ── 1.5 多边形图元（三角形 / 菱形）：顶点 / 斜边中点 / 斜边垂足捕捉 ──
    //   斜边不在外框角点/边中点上，原 bbox 兜底永远捕不到 —— 按真实多边形几何捕捉。
    let polyHit = null;   // 鼠标落在多边形内部时兜底投影到边线（面积小的优先）
    for (const node of polyNodes) {
        const g = getPolygonGeom(node);
        if (!g) continue;
        const n = g.pts.length;
        for (let i = 0; i < n; i++) {
            const v = g.pts[i];
            const w = g.pts[(i + 1) % n];
            // 顶点（CAD 端点捕捉，斜边端点同样命中）
            consider(v, { type: 'node', node, polyKind: 'vertex' }, radius * 0.9);
            // 边中点（CAD 中点捕捉，含斜边中点）
            consider({ x: (v.x + w.x) / 2, y: (v.y + w.y) / 2 },
                { type: 'node', node, polyKind: 'mid' }, radius * 0.85);
            // 边上最近点（垂足）—— 靠近斜边时沿斜边吸附
            const pr = projectPointToLineSegment(p.x, p.y, v.x, v.y, w.x, w.y);
            consider({ x: pr.x, y: pr.y }, { type: 'node', node, polyKind: 'edge' });
        }
        if (pointInPolygon(p, g.pts) &&
            (!polyHit || polygonArea(g.pts) < polygonArea(polyHit.pts))) polyHit = g;
    }

    // ── 2. 端点 / 中点捕捉（CAD 对象捕捉：导线与几何直线的两端、路径中点）──
    for (const edge of edges) {
        const view = graph.findViewByCell(edge);
        if (!view) continue;
        try {
            const ends = getPathEnds(view);
            if (ends) {
                consider(ends.a, { type: 'edgePoint', edge, ratio: 0 }, radius * 0.9);
                consider(ends.b, { type: 'edgePoint', edge, ratio: 1 }, radius * 0.9);
                consider({ x: (ends.a.x + ends.b.x) / 2, y: (ends.a.y + ends.b.y) / 2 },
                    { type: 'edgePoint', edge, ratio: 0.5 }, radius * 0.85);
            }
        } catch (err) { /* 路径未就绪时跳过 */ }
    }

    // ── 3. 特征未命中时的兜底（原有逻辑：内部节点强制边界 / 角点 / 导线最近点）──
    if (!best) {
        if (circleHit) {
            const g = circleHit;
            const ang = Math.atan2((p.y - g.cy) / g.ry, (p.x - g.cx) / g.rx);
            return { type: 'node', node: g.node, x: g.cx + g.rx * Math.cos(ang), y: g.cy + g.ry * Math.sin(ang), circleKind: 'boundary', circleId: g.node.id };
        }
        // 鼠标在多边形（三角形/菱形）内部 → 吸到真实边线（含斜边），而非外框
        if (polyHit) {
            const q = nearestOnPolygon(p, polyHit.pts);
            if (q) return { type: 'node', node: polyHit.node, x: q.x, y: q.y };
        }
        // 鼠标在某个节点内部 → 强制吸到该节点边界（取面积最小的那个）
        let inside = null;
        for (const node of rectNodes) {
            const r = getNodeRect(node);
            if (p.x > r.x && p.x < r.x + r.width && p.y > r.y && p.y < r.y + r.height) {
                const area = r.width * r.height;
                if (!inside || area < inside.area) inside = { node, r, area };
            }
        }
        if (inside) {
            const q = nearestOnRect(p, inside.r);
            return { type: 'node', node: inside.node, x: q.x, y: q.y };
        }
        // 在节点外部，按半径吸附（角点/中点优先于边界）
        for (const node of rectNodes) {
            const r = getNodeRect(node);
            const mx = r.x + r.width / 2, my = r.y + r.height / 2;
            [[r.x, r.y], [r.x + r.width, r.y], [r.x, r.y + r.height], [r.x + r.width, r.y + r.height],
            [mx, r.y], [mx, r.y + r.height], [r.x, my], [r.x + r.width, my]]
                .forEach(([x, y]) => consider({ x, y }, { type: 'node', node }, radius * 0.5));
            consider(nearestOnRect(p, r), { type: 'node', node });
        }
        for (const edge of edges) {
            const view = graph.findViewByCell(edge);
            if (!view?.getClosestPoint) continue;
            const cp = view.getClosestPoint(p);
            if (cp) consider(cp, { type: 'edge', edge, ratio: view.getClosestPointRatio?.(p) });
        }
    }

    return best ?? { type: 'free', x: window.snapToGridStep(p.x), y: window.snapToGridStep(p.y) };
}


// 辅助方法：生成标准尺寸标注 Edge 的属性配置 (直连路由，绝不拐弯报错)
function createDimensionEdgeConfig(source, target) {
    return {
        // 明确指定普通直连路由与直连连接器，消除 manhattan 算法警告！
        router: { name: 'normal' },
        connector: { name: 'normal' },
        source: source,
        target: target,
        zIndex: 50,
        // ★ CAD 风格尺寸界线：两条附加细线，几何 d 由 refreshDimensionLabels 维护
        markup: [
            { tagName: 'path', selector: 'wrapper' },
            { tagName: 'path', selector: 'line' },
            { tagName: 'path', selector: 'extSource' },
            { tagName: 'path', selector: 'extTarget' },
        ],
        attrs: {
            // ★ 自定义 markup 时必须显式补回 Edge 默认属性里的 connection 限定符
            //   （实例 attrs 会覆盖类默认值，缺了 connection 路由 d 不会写入，边变空）
            wrapper: {
                connection: true,
                // ★ 自定义 markup 时实例 attrs 会整体替换 Edge 类默认属性，
                //   默认的 fill:'none' 一并丢失；SVG 开放路径 fill 默认为黑，
                //   一旦标注被拖出折点(≥3 点)路径被隐式闭合 → 出现大面积黑色填充。
                fill: 'none',
                stroke: 'transparent',
                strokeWidth: 10,
                strokeLinejoin: 'round'
            },
            line: {
                connection: true,
                fill: 'none',            // ★ 同上：开放路径绝不能吃默认黑色填充
                stroke: '#f838bd',       // 工程标注文档
                strokeWidth: 0.5,
                // 两端标准闭合实心箭头
                // ★ offset: -width/2 —— X6 的 marker 路径先按 bbox 居中再平移 -w/2-offset，
                //   target marker 还会被 rotate(180) 翻转；offset 取默认(或0)时箭尖恰好
                //   越过端点 width/2 戳进元件内部。-w/2 让两端箭尖精确压在测量点上、
                //   箭身全部落在标注线上，不越过元件边界。
                sourceMarker: {
                    name: 'block',
                    width: 6,
                    height: 4,
                    offset: -3
                },
                targetMarker: {
                    name: 'block',
                    width: 6,
                    height: 4,
                    offset: -3
                }
            },
            extSource: {
                fill: 'none',
                stroke: '#f838bd',
                strokeWidth: 0.5,
                d: '',
                'pointer-events': 'none'
            },
            extTarget: {
                fill: 'none',
                stroke: '#f838bd',
                strokeWidth: 0.5,
                d: '',
                'pointer-events': 'none'
            }
        },
        defaultLabel: {
            markup: [
                { tagName: 'rect', selector: 'body' },
                { tagName: 'text', selector: 'label' }
            ],
            attrs: {
                body: {
                    fill: '#0A0E1A',      // 文本底色遮挡尺寸线 (镂空效果)
                    stroke: 'none',
                    rx: 2, ry: 2,
                    refWidth: '100%',
                    refHeight: '100%',
                    refX: -2, refY: -1,
                    refWidth2: 4, refHeight2: 2
                },
                label: {
                    fill: '#FACC15',      // 亮黄醒目尺寸数字
                    fontSize: 10,
                    fontFamily: 'Arial, sans-serif',
                    fontWeight: 'bold',
                    textAnchor: 'middle',
                    textVerticalAnchor: 'middle'
                }
            },
            position: {
                distance: 0.5             // 居中位于尺寸线正中央
            }
        },
        labels: [
            {
                attrs: {
                    label: { text: "测距中..." }
                }
            }
        ],
        data: {
            isDimension: true
        }
    };
}

// 辅助数学：计算点 P(px,py) 到线段 A(x1,y1)-B(x2,y2) 的最近投影点与距离
function projectPointToLineSegment(px, py, x1, y1, x2, y2) {
    const dx = x2 - x1;
    const dy = y2 - y1;
    const lenSq = dx * dx + dy * dy;

    // 如果 A 和 B 重合为一个点
    if (lenSq === 0) {
        return {
            x: x1,
            y: y1,
            dist: Math.hypot(px - x1, py - y1)
        };
    }

    // 向量投影求比例系数 t (参数化方程 0 <= t <= 1)
    let t = ((px - x1) * dx + (py - y1) * dy) / lenSq;
    t = Math.max(0, Math.min(1, t)); // 截断在线段端点之内

    // 投影落点坐标
    const projX = x1 + t * dx;
    const projY = y1 + t * dy;

    return {
        x: projX,
        y: projY,
        dist: Math.hypot(px - projX, py - projY)
    };
}

// 核心吸附搜索：遍历全图导线，找到最近的垂足投影点
function getClosestPointOnWires(clientPoint) {
    const localPt = graph.clientToLocal(clientPoint.x, clientPoint.y);
    const scale = graph.zoom();
    let minDistance = 25 / scale;        // 吸附半径按屏幕像素换算
    let best = null;

    for (const edge of graph.getEdges()) {
        if (edge.getData()?.isDimension) continue;
        const view = graph.findViewByCell(edge);
        if (!view || !view.getClosestPoint) continue;

        const p = view.getClosestPoint(localPt);   // 基于路由后的真实路径
        if (!p) continue;
        const d = Math.hypot(p.x - localPt.x, p.y - localPt.y);
        if (d < minDistance) {
            minDistance = d;
            best = { x: Math.round(p.x), y: Math.round(p.y), edge };
        }
    }
    if (best) return best;

    return {
        x: window.snapToGridStep(localPt.x),
        y: window.snapToGridStep(localPt.y),
    };
}

// 标注模式下的鼠标移动监听
window.startDrawDimension = function () {
    const container = document.getElementById("container");
    container.style.cursor = "crosshair";
    window.CURRENT_DRAW_TOOL = "dimension";

    let session = null;

    const finish = (cancel = false) => {
        window.removeEventListener("mousemove", onMove, true);
        window.removeEventListener("mouseup", onUp, true);
        window.removeEventListener("keydown", onKey, true);
        container.removeEventListener("mousedown", onDown, true);
        window.CURRENT_DRAW_TOOL = null;
        container.style.cursor = "default";
        hideSnapMark();

        if (session?.tempEdge) {
            if (cancel) {
                // Esc 取消：丢弃未完成的标注线，避免残留"幽灵"标注
                try { graph.removeCell(session.tempEdge); } catch (e) { }
                postToHost({ type: "statusNotice", message: "已取消尺寸标注" });
            } else {
                try { graph.getPlugin("selection")?.select(session.tempEdge); } catch (e) { }
                window.lastSelectedCell = session.tempEdge;
                postToHost({ type: "statusNotice", message: "尺寸标注已生成" });
            }
        }
        session = null;
    };

    // ★ 修复监听器泄漏：Esc 必须能真正结束本次标注会话
    const onKey = (e) => {
        if (e.key === "Escape") {
            e.preventDefault();
            e.stopPropagation();
            finish(true);
        }
    };

    const onDown = (e) => {
        if (e.button !== 0) return;
        e.stopPropagation(); e.preventDefault();
        const s0 = getMeasurePoint({ x: e.clientX, y: e.clientY }, e.altKey);
        // 标注模式：起点=圆心 → 半径；起点=圆周 → 直径；Alt = 自由测量（跳过圆模式）
        session = {
            start: s0,
            tempEdge: null,
            dimMode: (!e.altKey && s0.circleKind === 'center') ? 'radius'
                : (!e.altKey && s0.circleKind === 'boundary') ? 'diameter'
                    : 'linear',
        };
        window.addEventListener("mousemove", onMove, true);
        window.addEventListener("mouseup", onUp, true);
    };

    // 统一落盘：创建/更新临时标注边 + 文字 + dim 元数据
    const applyDim = (startTerminal, endTerminal, text, dist, dim) => {
        if (!session.tempEdge) {
            const cfg = createDimensionEdgeConfig(startTerminal, endTerminal);
            cfg.zIndex = 100;
            session.tempEdge = graph.addEdge(cfg);
        } else {
            session.tempEdge.setSource(startTerminal);
            session.tempEdge.setTarget(endTerminal);
        }
        session.tempEdge.setLabels([{ attrs: { label: { text } } }]);
        session.tempEdge.setData({
            ...(session.tempEdge.getData() || {}),
            isDimension: true, measuredDistance: dist, customText: text, dim,
        });
    };

    const onMove = (e) => {
        if (!session) return;
        if (e.buttons === 0) { finish(); return; }

        const s = session.start;
        const c = getMeasurePoint({ x: e.clientX, y: e.clientY }, e.altKey);
        // 捕捉指示器：圆心/中点=圆环，端点/圆周=方块
        const markKind = c.circleKind === 'center' ? 'center'
            : c.circleKind === 'boundary' ? 'boundary'
                : (c.type === 'edgePoint' && c.ratio === 0.5) ? 'mid'
                    : (c.type === 'edgePoint') ? 'endpoint'
                        : c.polyKind === 'mid' ? 'mid'
                            : (c.polyKind === 'vertex' || c.polyKind === 'edge') ? 'endpoint' : null;
        if (markKind) showSnapMark(c, markKind); else hideSnapMark();

        // ── 圆标注：半径（起点=圆心，随光标旋转）/ 直径（起点=圆周，对径点旋转）──
        if (session.dimMode === 'radius' || session.dimMode === 'diameter') {
            const g = getCircleGeom(s.node);
            if (g) {
                const ang = Math.atan2(c.y - g.cy, c.x - g.cx);
                const bp = { x: g.cx + g.rx * Math.cos(ang), y: g.cy + g.ry * Math.sin(ang) };
                if (session.dimMode === 'radius') {
                    applyDim(
                        toTerminal({ type: 'node', node: s.node, x: g.cx, y: g.cy }),
                        toTerminal({ type: 'node', node: s.node, x: bp.x, y: bp.y }),
                        `R ${Math.round(g.rx)} mm`, Math.round(g.rx),
                        { kind: 'radius', circleId: s.node.id });
                } else {
                    const ep = { x: 2 * g.cx - bp.x, y: 2 * g.cy - bp.y };
                    applyDim(
                        toTerminal({ type: 'node', node: s.node, x: bp.x, y: bp.y }),
                        toTerminal({ type: 'node', node: s.node, x: ep.x, y: ep.y }),
                        `Ø ${Math.round(2 * g.rx)} mm`, Math.round(2 * g.rx),
                        { kind: 'diameter', circleId: s.node.id });
                }
                return;
            }
            session.dimMode = 'linear';   // 圆已不存在等异常 → 退回线性
        }

        // ── 线性标注（含 CAD 尺寸界线）──
        //   绑定端停在测量点（界线为穿越端点的短界线）；
        //   自由端沿尺寸线轴投影到对侧（对侧也自由时以起点为基准），
        //   测量点 → 投影点之间画出完整尺寸界线。
        const startBound = !!(s.node || s.edge);
        const endBound = !!(c.node || c.edge);
        const horizontal = Math.abs(c.x - s.x) >= Math.abs(c.y - s.y);

        const projectFree = (P, base) => horizontal ? { x: P.x, y: base.y } : { x: base.x, y: P.y };
        // 起点：绑定 → 原点；自由 → 投影到（终点绑定 ? 终点 : 起点）的轴线上
        const Sp = startBound ? { x: s.x, y: s.y }
            : projectFree(s, endBound ? c : s);
        // 终点：绑定 → 原点；自由 → 投影到起点轴线上
        const Tp = endBound ? { x: c.x, y: c.y } : projectFree(c, s);

        const startTerminal = startBound ? toTerminal(s) : { x: Sp.x, y: Sp.y };
        const endTerminal = endBound ? toTerminal(c) : { x: Tp.x, y: Tp.y };
        const offSource = { x: s.x - Sp.x, y: s.y - Sp.y };
        const offTarget = { x: c.x - Tp.x, y: c.y - Tp.y };
        const dist = Math.round(horizontal ? Math.abs(c.x - s.x) : Math.abs(c.y - s.y));

        applyDim(startTerminal, endTerminal, `${dist} mm`, dist,
            { kind: 'linear', horizontal, offSource, offTarget });
    };
    const onUp = (e) => {
        e.stopPropagation();
        finish();
    };

    container.addEventListener("mousedown", onDown, true);
    window.addEventListener("keydown", onKey, true);
};



function refreshDimensionLabels() {
    graph.getEdges().filter(e => e.getData()?.isDimension).forEach(e => {
        const data = e.getData() || {};
        const dim = data.dim;
        // ★ 读渲染路径的真实端点（getSourcePoint/getTargetPoint 在 anchor
        //   终端下与实际渲染路径不一致，会导致距离数值错误）
        const ends = getPathEnds(graph.findViewByCell(e));
        if (!ends) return;
        const a = ends.a, b = ends.b;
        let text = null, dist = null;

        if (dim && (dim.kind === 'radius' || dim.kind === 'diameter')) {
            // 圆标注：数值直接取圆几何（缩放后自动跟随）
            const node = dim.circleId ? graph.getCellById(dim.circleId) : null;
            const g = node && getCircleGeom(node);
            if (!g) return;
            dist = dim.kind === 'radius' ? Math.round(g.rx) : Math.round(2 * g.rx);
            text = (dim.kind === 'radius' ? 'R ' : 'Ø ') + dist + ' mm';
            e.setAttrByPath('extSource/d', '');
            e.setAttrByPath('extTarget/d', '');
        } else if (dim && dim.kind === 'linear') {
            // 线性标注：测量点 = 端点 + 偏移；界线几何随端点实时重建
            const offS = dim.offSource || { x: 0, y: 0 };
            const offT = dim.offTarget || { x: 0, y: 0 };
            const A = { x: a.x + offS.x, y: a.y + offS.y };
            const B = { x: b.x + offT.x, y: b.y + offT.y };
            dist = Math.round(dim.horizontal ? Math.abs(B.x - A.x) : Math.abs(B.y - A.y));
            text = `${dist} mm`;
            e.setAttrByPath('extSource/d', buildExtPath(A, a, offS, b.x - a.x, b.y - a.y));
            e.setAttrByPath('extTarget/d', buildExtPath(B, b, offT, b.x - a.x, b.y - a.y));
        } else {
            // 旧版标注（无 dim 元数据）：保持原端点距语义
            dist = Math.round(Math.hypot(a.x - b.x, a.y - b.y));
            text = `${dist} mm`;
        }

        // 用户双击改过文字的标注不再被自动覆盖
        if (!data.dimTextLocked) {
            e.setLabels([{ attrs: { label: { text } } }]);
            e.setData({ ...e.getData(), measuredDistance: dist, customText: text });
        }
    });
}

// ★ 距离实时更新（事件覆盖要全，漏一个就是"数值 frozen"）：
//   cell:change:position —— 节点/圆平移；
//   cell:change:size     —— 元件/圆缩放；
//   edge:change:vertices —— 导线拐点/线段拖动；
//   edge:change:source/target —— ★直线图元被整体拖动时，X6 平移的是
//     自由端点（不改 position、常无 vertices），漏听就是截图里
//     "箭头跟线走了、144 mm 永远不变"的根因。
//   双 rAF：先等 X6 把依赖边的渲染批量提交完，再读 DOM 路径端点。
function scheduleDimRefresh() {
    requestAnimationFrame(() => requestAnimationFrame(refreshDimensionLabels));
}
graph.on('cell:change:position', scheduleDimRefresh);
graph.on('cell:change:size', scheduleDimRefresh);
graph.on('edge:change:vertices', scheduleDimRefresh);
graph.on('edge:change:source', scheduleDimRefresh);
graph.on('edge:change:target', scheduleDimRefresh);


// 监听标注完成：自动提取 Edge-Anchor 真实吸附坐标并换算工程尺寸 (mm)
graph.on('edge:connected', ({ edge }) => {
    // ★ 核心修复：通过 data.isDimension 判定是否为尺寸标注线
    if (!edge.data?.isDimension) {
        // 如果是普通导线，调用原有的 T 节点计算
        if (typeof scheduleJunctionUpdate === 'function') {
            scheduleJunctionUpdate();
        }
        return;
    }

    // ★ 新版标注（带 dim 元数据）：几何与文字在拖拽中已实时定形
    //   （正交投影 / 尺寸界线 / 圆半径直径），旧的正交锁定会把带偏移的
    //   自由端强行拉回起点轴线，破坏尺寸界线 —— 直接跳过。
    if (edge.getData()?.dim?.kind) return;

    // 延时 30ms 确保 X6 完成最近点 closest 锚点投影计算
    setTimeout(() => {
        const sourcePt = edge.getSourcePoint();
        const targetPt = edge.getTargetPoint();

        const dx = Math.abs(targetPt.x - sourcePt.x);
        const dy = Math.abs(targetPt.y - sourcePt.y);

        // 自动正交判断：水平测距 vs 垂直测距
        const isHorizontal = dx >= dy;
        const actualDistance = Math.round(isHorizontal ? dx : dy);
        const dimText = `${actualDistance} mm`;

        // ★ 规范化：锁定为完全水平或垂直的工程尺寸线。
        //   但如果该端点已绑定到元件（anchor 吸附），则保留绑定，
        //   否则会把"边吸附"退化成自由点，元件一移动标注就脱离。
        const targetBound = !!(edge.getTargetCell && edge.getTargetCell());
        const sourceBound = !!(edge.getSourceCell && edge.getSourceCell());
        if (!targetBound) {
            if (isHorizontal) edge.setTarget({ x: targetPt.x, y: sourcePt.y });
            else edge.setTarget({ x: sourcePt.x, y: targetPt.y });
        } else if (sourceBound) {
            // 两端都绑定：保持原样，仅刷新数值
        } else if (isHorizontal) {
            edge.setSource({ x: sourcePt.x, y: targetPt.y });
        } else {
            edge.setSource({ x: targetPt.x, y: sourcePt.y });
        }

        // 刷新工程尺寸数字（合并写回，避免整体替换丢掉其它字段）
        edge.setData({ ...(edge.getData() || {}), isDimension: true, measuredDistance: actualDistance, customText: dimText });
        edge.setLabels([
            {
                attrs: {
                    label: { text: dimText }
                }
            }
        ]);

        postToHost({
            type: "statusNotice",
            message: `尺寸标注已成功吸附完成：${dimText} (双击尺寸数字可追加公差)`
        });
    }, 40);
});