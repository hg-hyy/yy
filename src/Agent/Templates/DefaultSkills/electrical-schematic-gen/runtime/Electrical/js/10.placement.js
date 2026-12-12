
// 工业级：多相中断点 (L1,L2,L3) 等间距阵列放置与端口正交自动连线引擎
//   + 左侧面板选择 中断点 / T 节点后，"按下拖动"连续阵列放置（间距 40）


// 创建指定方向的中断点
//   direction = "bottom"：垂直几何 20×40，in 在顶 (10,0) / out 在底 (10,40)，向下出线
//   direction = "right" ：水平几何 40×20，in 在左 (0,10) / out 在右 (40,10)，向右侧出线
function createInterruptionNodeAt(x, y, phaseName, direction) {
    const def = SYMBOL_DEFS.InterruptionPoint;
    if (!def) return null;
    const dirName = direction === "right" ? "right" : "bottom";
    const dir = (window.INTERRUPTION_DIRECTIONS || {})[dirName];
    if (!dir) return null;

    const attrs = def.attrs(def.color);
    // 几何切换到目标方向（默认 attrs 是 right 方向）
    //   ★ 与符号 markup 对齐：选择器是 stem/arrow（不是旧的 triangle/axis），
    //     字段名是 stemD/arrowD（不是旧的 axisD/triangleD）。
    //     旧写法 attrs.triangle.d = ... 会因 attrs.triangle 未定义直接抛 TypeError，
    //     导致"从面板放置中断点"整条链路失败。
    attrs.arrow.d = dir.arrowD;
    attrs.stem.d = dir.stemD;
    attrs.label.text = phaseName;
    attrs.label.x = dir.label.x;
    attrs.label.y = dir.label.y;
    attrs.label.textAnchor = dir.label.anchor;
    attrs.ref.text = "";
    attrs.ref.x = dir.ref.x;
    attrs.ref.y = dir.ref.y;
    attrs.ref.textAnchor = dir.ref.anchor;

    // 端口定义换成目标方向的自然坐标，再走统一的 buildPortsConfig
    // （dir.ports[0] = in / dir.ports[1] = out；组名任意，中断点统一进 interruption_port 组）
    const dirDef = Object.assign({}, def, {
        symbolType: "InterruptionPoint",
        width: dir.width,
        height: dir.height,
        ports: [
            { g: "in_side", ids: ["in"], xs: [dir.ports[0].x], ys: [dir.ports[0].y] },
            { g: "out_side", ids: ["out"], xs: [dir.ports[1].x], ys: [dir.ports[1].y] },
        ],
    });

    const node = graph.addNode({
        shape: "electrical-symbol",
        x: window.snapToGridStep(x),
        y: window.snapToGridStep(y),
        width: dir.width,
        height: dir.height,
        data: {
            symbolType: "InterruptionPoint",
            direction: dirName,
            label: phaseName,
            attributes: { 电位: phaseName, 关联参考: "" },
        },
        attrs: attrs,
        markup: def.markup,
        ports: buildPortsConfig(dirDef, "InterruptionPoint"),
    });
    return node;
}

// 1. 批量连续放置一组等间距中断点 (如三相 L1, L2, L3)
// startX, startY: 起点坐标
// phaseCount: 相数 (默认 3 相: L1,L2,L3；或 5 线: L1,L2,L3,N,PE)
// spacing: 等间距 (默认 40px = 4 个网格)
// direction: 阵列整体方向 (默认 "bottom" —— 垂直中断点向下出线寻端；
//            传 "right" 则为水平中断点向右寻端，四方向均合法)
window.placeInterruptionPointArray = function (rawX, rawY, phaseCount = 3, spacing = 40, direction = "bottom") {
    if (!graph) return [];

    // 对齐当前网格步长
    const startX = window.snapToGridStep(rawX);
    const startY = window.snapToGridStep(rawY);

    const defaultNames = ["L1", "L2", "L3", "N", "PE"];
    const createdPoints = [];

    for (let i = 0; i < phaseCount; i++) {
        const curX = startX + i * spacing;
        const phaseName = defaultNames[i] || `L${i + 1}`;
        // ★ 显式透传方向：不再隐式依赖 createInterruptionNodeAt 的默认值，
        //   避免以后改默认值时数组与批量连线走向不一致
        const node = createInterruptionNodeAt(curX, startY, phaseName, direction);
        if (node) createdPoints.push(node);
    }

    // ★ 核心自动化：智能空间扫描，检测下方是否有垂直对齐的端口并自动连线
    autoConnectPointsToDownwardComponents(createdPoints);

    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }

    postToHost({
        type: "statusNotice",
        message: `已自动等间距阵列放置 ${createdPoints.length} 组中断点并完成自动寻线！`
    });

    return createdPoints;
};

// 在当前可视区域中心放置阵列（供 WPF Ribbon「三相进线」按钮调用）
window.placeInterruptionPointArrayAtViewCenter = function (phaseCount = 3, spacing = 40) {
    if (!graph) return [];
    const container = document.getElementById("container");
    const rect = container.getBoundingClientRect();
    const center = graph.clientToLocal(rect.left + rect.width / 2, rect.top + rect.height / 2);
    // 让整组阵列以可视中心为中线
    const totalWidth = (phaseCount - 1) * spacing;
    return window.placeInterruptionPointArray(center.x - totalWidth / 2, center.y - 100, phaseCount, spacing);
};


// ★ 旋转感知的端口几何换算：
//   getPosition() + port.args 只在节点未旋转(angle=0)时等于端口真实位置。
//   走"方向表"旋转的元件（触点/线圈/端子/中断点…）会重建端口，args 是新的；
//   走 X6 原生旋转的元件（按钮/断路器/KT…）angle=90 后端口渲染位置随节点
//   旋转，而 port.args 仍是未旋转的声明值 —— 必须绕节点中心旋回世界坐标，
//   朝向也随之顺时针旋转（up→right→down→left）。

function getPortWorldInfo(node, port) {
    const pos = node.getPosition();
    const size = node.getSize();
    const args = port.args || { x: 0, y: 0 };
    const eps = 0.5;
    let dir = null;
    if (args.x !== undefined) {
        if (args.y <= eps) dir = "up";
        else if (args.y >= size.height - eps) dir = "down";
        else if (args.x <= eps) dir = "left";
        else if (args.x >= size.width - eps) dir = "right";
    }
    // ★ 全面审计修复：中断点端口朝向按"方向语义"判定，不按 args 边缘规则。
    //   中断点几何仅 10×10，端口坐在贯穿直线两端 —— out 口距节点边还有 2.5px
    //   （right: out(7.5,5)），上面的边缘规则对它算出 dir=null。而自动连线的
    //   "目标口必须面向源口"校验对 dir=null 一律放行 ⇒ 右向中断点被 PLC 朝上的
    //   DI 口竖着连上（用户实测截图：中断点方向向右却向下和 PLC 自动连线）。
    //   中断点 in=尾（逆箭头方向）/ out=尖（顺箭头方向），与 args 几何无关，
    //   用户再怎么手调几何都不会再漏朝向。
    if (node.data && node.data.symbolType === "InterruptionPoint" && (port.id === "in" || port.id === "out")) {
        const dname = window.normalizeInterruptionDirection
            ? window.normalizeInterruptionDirection(node.data.direction)
            : "right";
        const ARROW_DIR = { right: "right", bottom: "down", left: "left", top: "up" };
        const BACK_DIR = { right: "left", down: "up", left: "right", up: "down" };
        const arrow = ARROW_DIR[dname] || "right";
        dir = port.id === "out" ? arrow : BACK_DIR[arrow];
    }
    let px = pos.x + args.x;
    let py = pos.y + args.y;

    let angle = 0;
    try { angle = node.getAngle ? node.getAngle() : 0; } catch (err) { angle = 0; }
    angle = ((Number(angle) || 0) % 360 + 360) % 360;
    if (!angle) return { x: px, y: py, dir };

    // 绕节点中心旋转（X6 原生 rotate 中心不动；90° 步进为整数精确解）
    const cx = pos.x + size.width / 2;
    const cy = pos.y + size.height / 2;
    const vx = px - cx, vy = py - cy;
    const rad = angle * Math.PI / 180;
    const cos = Math.cos(rad), sin = Math.sin(rad);
    px = cx + vx * cos - vy * sin;
    py = cy + vx * sin + vy * cos;

    if (dir) {
        const CHAIN = { up: "right", right: "down", down: "left", left: "up" };
        const turns = Math.round(angle / 90) % 4;
        for (let i = 0; i < turns; i++) dir = CHAIN[dir];
    }
    return { x: px, y: py, dir };
}
// 供系统图"设备→控制箱自动连电缆"复用（选最近端口对）
window.getPortWorldInfo = getPortWorldInfo;

// 2. 智能寻端对齐并自动生成导线算法 (EPLAN Auto-Connecting)
//    dir = "bottom"：中断点朝下 → 扫描正下方同 X 轴线的端口（从 out 口出线）
//    dir = "top"   ：朝上 → 扫描正上方
//    dir = "right" ：朝右 → 扫描正右侧同 Y 轴线的端口
//    dir = "left"  ：朝左 → 扫描正左侧
//    （旧参 "down"/"side" 仍兼容：down→bottom，side→right）
function findAlignedComponentPort(srcNode, mode) {
    const dirMap = { down: "bottom", side: "right", bottom: "bottom", top: "top", right: "right", left: "left" };
    const dir = dirMap[mode] || "bottom";
    const srcPorts = srcNode.getPorts ? srcNode.getPorts() : [];
    // 出线口恒为尖端口 out（中断点 in=尾 / out=尖端）
    const outPort = srcPorts.find(p => p.id === "out") || srcPorts[srcPorts.length - 1];
    if (!outPort || !outPort.args) return null;
    const srcInfo = getPortWorldInfo(srcNode, outPort);
    const absX = srcInfo.x, absY = srcInfo.y;
    const allNodes = graph.getNodes();
    let best = null;

    allNodes.forEach(otherNode => {
        if (otherNode.id === srcNode.id || otherNode.data?.isFrame) return;
        if (typeof window.isBackgroundSymbol === "function" && window.isBackgroundSymbol(otherNode)) return;

        const ports = otherNode.getPorts ? otherNode.getPorts() : [];
        ports.forEach(port => {
            if (!port.args || port.args.x === undefined) return;
            // ★ 旋转感知：换算被扫元件端口的真实世界坐标（含 angle 旋转）
            const info = getPortWorldInfo(otherNode, port);
            // ★ 全面审计（中断点↔导线轴约束兜底）：候选中断点的轴线必须与
            //   本次寻端方向同轴（水平寻端 → 候选轴 horizontal；垂直寻端 →
            //   vertical）。方向语义(out=箭头方向/in=逆方向)+同轴±4px 已保证
            //   正交，这里再加一道轴闸门，防止端口朝向推导再次失效时漏轴。
            if (otherNode.data && otherNode.data.symbolType === "InterruptionPoint"
                && typeof window.interruptionAxisOf === "function") {
                const needAxis = (dir === "bottom" || dir === "top") ? "vertical" : "horizontal";
                if (window.interruptionAxisOf(otherNode) !== needAxis) return;
            }
            const portAbsX = info.x;
            const portAbsY = info.y;

            let dist = null;
            if (dir === "bottom") {
                // 同垂直轴线 (误差 <= 4px)，且目标口必须朝上（面向中断点出线口）
                if (Math.abs(portAbsX - absX) > 4) return;
                if (info.dir && info.dir !== "up") return;
                dist = portAbsY - absY;
            } else if (dir === "top") {
                if (Math.abs(portAbsX - absX) > 4) return;
                if (info.dir && info.dir !== "down") return;
                dist = absY - portAbsY;
            } else if (dir === "right") {
                // 同水平轴线 (误差 <= 4px)，目标口朝左
                if (Math.abs(portAbsY - absY) > 4) return;
                if (info.dir && info.dir !== "left") return;
                dist = portAbsX - absX;
            } else { // left
                if (Math.abs(portAbsY - absY) > 4) return;
                if (info.dir && info.dir !== "right") return;
                dist = absX - portAbsX;
            }
            if (dist < 5 || dist > 250) return;   // 贴死视为已物理搭接
            if (!best || dist < best.dist) {
                best = { cell: otherNode, portId: port.id, dist, exitPort: outPort.id };
            }
        });
    });

    // ★ 水平方向（right/left）保留旧「side」语义：尾端 in 口也朝反方向寻端
    //   （中断点夹在一段水平走线中间时，来线接 in、去线接 out）
    if (dir === "right" || dir === "left") {
        const inPort = srcPorts.find(p => p.id === "in") || null;
        if (inPort && inPort.args) {
            const inInfo = getPortWorldInfo(srcNode, inPort);
            const wantDir = dir === "right" ? "right" : "left";   // 反方向上的目标口朝向
            const allNodes2 = graph.getNodes();
            let bestIn = null;
            allNodes2.forEach(otherNode => {
                if (otherNode.id === srcNode.id || otherNode.data?.isFrame) return;
                if (typeof window.isBackgroundSymbol === "function" && window.isBackgroundSymbol(otherNode)) return;
                (otherNode.getPorts ? otherNode.getPorts() : []).forEach(port => {
                    if (!port.args || port.args.x === undefined) return;
                    const info = getPortWorldInfo(otherNode, port);
                    // ★ 同 A3：本扫描恒为水平（dir=right/left），候选中断点
                    //   必须同为水平轴
                    if (otherNode.data && otherNode.data.symbolType === "InterruptionPoint"
                        && typeof window.interruptionAxisOf === "function") {
                        if (window.interruptionAxisOf(otherNode) !== "horizontal") return;
                    }
                    let dist = null;
                    if (dir === "right") {
                        // in 口在左侧 → 找左侧面向右的端口
                        if (Math.abs(info.y - inInfo.y) > 4) return;
                        if (info.dir && info.dir !== "right") return;
                        dist = inInfo.x - info.x;
                    } else {
                        // in 口在右侧 → 找右侧面向左的端口
                        if (Math.abs(info.y - inInfo.y) > 4) return;
                        if (info.dir && info.dir !== "left") return;
                        dist = info.x - inInfo.x;
                    }
                    if (dist < 5 || dist > 250) return;
                    if (!bestIn || dist < bestIn.dist) {
                        bestIn = { cell: otherNode, portId: port.id, dist, exitPort: inPort.id };
                    }
                });
            });
            if (bestIn) best = bestIn;
        }
    }

    return best;
}

// 为中断点自动接一条到对齐端口的导线，返回是否成功连线
function autoConnectInterruptionPoint(srcNode, mode) {
    if (!srcNode || !srcNode.id) return false;
    const match = findAlignedComponentPort(srcNode, mode || "down");
    if (!match) return false;

    // 出线口 / 目标口已被导线占用则不重复连线（手动挪动中断点时防复连）
    const busyPorts = new Set();
    graph.getEdges().forEach(e => {
        const s = e.getSource ? e.getSource() : {};
        const t = e.getTarget ? e.getTarget() : {};
        if (s && s.cell && s.port) busyPorts.add(s.cell + "|" + s.port);
        if (t && t.cell && t.port) busyPorts.add(t.cell + "|" + t.port);
    });
    if (busyPorts.has(srcNode.id + "|" + match.exitPort)) return false;
    if (busyPorts.has(match.cell.id + "|" + match.portId)) return false;

    const wireNum = nextWireNumber();
    graph.addEdge({
        // ★ 与画布手动连线一致：manhattan + rounded —— 元件拖动后导线
        //   始终保持水平 / 垂直（'normal' 直线在端口错位后会变成斜线）
        router: window.manhattanWireRouter(),
        connector: { name: "rounded", args: { radius: (window.WIRE_CORNER_RADIUS || 0.5) } },
        source: { cell: srcNode.id, port: match.exitPort },
        target: { cell: match.cell.id, port: match.portId },
        zIndex: 10,
        attrs: {
            line: {
                stroke: window.WIRE_DEFAULT_STROKE || "#38BDF8",
                strokeWidth: 0.5,
                targetMarker: null,
                sourceMarker: null
            }
        },
        labels: wireLabel(wireNum),
        data: { wireNumber: wireNum }
    });

    console.log(`[自动连线] 中断点 ${srcNode.data?.label} 自动接通 [${match.cell.data?.label || match.cell.id}:${match.portId}]`);
    return true;
}

// 批量版：按每个中断点自身方向寻端（不再写死 bottom —— 旋转/改向后
//   数组里的中断点可能混有 right/top/left，硬编码会让它们的寻端方向错乱）
function autoConnectPointsToDownwardComponents(interruptionNodes) {
    (interruptionNodes || []).forEach(n => {
        if (!n) return;
        const dir = (typeof window.normalizeInterruptionDirection === "function")
            ? window.normalizeInterruptionDirection(n.data?.direction)
            : (n.data?.direction === "right" ? "right" : "bottom");
        autoConnectInterruptionPoint(n, dir);
    });
}
window.autoConnectInterruptionPoint = autoConnectInterruptionPoint;

// ★ 旋转中断点后的"越轴导线"清理（Round 12）
//   中断点的导线必须与它当前的轴向一致（水平方向只接左右、垂直方向只接上下）。
//   Tab 旋转改变朝向后，原先挂在 in/out 上的导线可能横在垂直轴向方向上
//   （例：朝下出线接下方元件，旋转成朝右后该线变成横穿）——这种线留着既
//   违反方向约束又挡 auto-connect 重新寻端（out 口被占 → busyPorts 直接返回）。
//   判据：导线远端相对中断点轴线的垂直偏移 > 8px 即判越轴，摘除。
window.dropOffAxisInterruptionWires = function (node) {
    if (!graph || !node || !node.id) return 0;
    const dir = (typeof window.normalizeInterruptionDirection === "function")
        ? window.normalizeInterruptionDirection(node.data?.direction)
        : "right";
    const p = node.getPosition(); const s = node.getSize();
    const cx = p.x + s.width / 2, cy = p.y + s.height / 2;
    const horizontal = (dir === "right" || dir === "left");
    let removed = 0;
    graph.getEdges().forEach(e => {
        try {
            const src = e.getSource ? e.getSource() : {};
            const tgt = e.getTarget ? e.getTarget() : {};
            const mine = (src.cell === node.id || tgt.cell === node.id);
            if (!mine) return;
            if (e.getData && (e.getData() || {}).isDimension) return;
            const far = src.cell === node.id
                ? (e.getTargetPoint ? e.getTargetPoint() : null)
                : (e.getSourcePoint ? e.getSourcePoint() : null);
            if (!far) return;
            const off = horizontal ? Math.abs(far.y - cy) : Math.abs(far.x - cx);
            if (off > 8) {
                graph.removeCell(e);
                removed += 1;
                console.log(`[中断点旋转] 摘除越轴导线 ${e.id}（偏移 ${off.toFixed(1)}px，方向 ${dir}）`);
            }
        } catch (err) { /* 单条失败不阻塞其余 */ }
    });
    return removed;
};


// ★ 通用：任意元件放置后，"端口朝向"轴线上存在对齐端口时自动连线
//   规则：端口贴哪条边就朝哪个方向找；同轴 ±4px、距离 5~250px 取最近者；
//   已被导线占用的端口不再复连；几乎贴合(<5px)视为已物理搭接，不生成导线。

window.autoConnectComponentPorts = function (node) {
    if (!graph || !node || !node.isNode || !node.isNode()) return 0;
    // ★ 2026-10-28：幽灵预览刷新（__ghostAutoConnect）时放行幽灵节点（临时删 __ghost 不可靠，
    //   setData 后 getData 仍读到旧引用）。预览连线由调用方标记 __previewEdge 并管理生命周期。
    if (node.data?.isFrame) return 0;
    if (node.data?.__ghost && !window.__ghostAutoConnect) return 0;
    // EPLAN 标注 / 连接图元（电缆定义线 / 电位定义点 / 设备连接点）：
    //   它们的端口是"标定位"用的磁点，不是接线口。若参与自动连线，
    //   把电缆定义线放到图纸上就会凭空拉出一条导线来（同轴 250px 内都算命中）。
    if (/^(Cable_Definition_Line|Potential_Definition_Point|Potential_Connection_Point|Device_Connection_Point)$/
        .test(node.data?.symbolType || "")) return 0;
    if (typeof window.isBackgroundSymbol === "function" && window.isBackgroundSymbol(node)) return 0;
    // 中断点走专用的方向性寻端（down/side），这里不重复处理
    if (node.data?.symbolType === "InterruptionPoint") return 0;

    // 已被导线占用的端口集合（避免一口两线 / 重复连线）
    const busyPorts = new Set();
    graph.getEdges().forEach(e => {
        const s = e.getSource ? e.getSource() : {};
        const t = e.getTarget ? e.getTarget() : {};
        if (s && s.cell && s.port) busyPorts.add(s.cell + "|" + s.port);
        if (t && t.cell && t.port) busyPorts.add(t.cell + "|" + t.port);
    });

    const ports = node.getPorts ? node.getPorts() : [];
    const allNodes = graph.getNodes();
    let made = 0;

    ports.forEach(port => {
        if (!port.args || port.args.x === undefined) return;
        if (busyPorts.has(node.id + "|" + port.id)) return;
        // ★ 旋转感知：节点被 Tab 原生旋转(angle≠0)后，port.args 是未旋转声明值，
        //   直接用会算出错误端口位置 —— 必须换算成真实世界坐标 + 真实朝向
        const srcInfo = getPortWorldInfo(node, port);
        const absX = srcInfo.x;
        const absY = srcInfo.y;
        const dir = srcInfo.dir;
        if (!dir) return; // 内部端口不猜方向

        // 沿朝向找最近的对齐端口
        let best = null;
        allNodes.forEach(other => {
            if (other.id === node.id || other.data?.isFrame || other.data?.__ghost) return;
            if (typeof window.isBackgroundSymbol === "function" && window.isBackgroundSymbol(other)) return;
            (other.getPorts ? other.getPorts() : []).forEach(cand => {
                if (!cand.args || cand.args.x === undefined) return;
                if (busyPorts.has(other.id + "|" + cand.id)) return;
                const cInfo = getPortWorldInfo(other, cand);
                // ★ 全面审计（中断点↔导线轴约束兜底）：候选若是中断点，其轴线
                //   必须与本次扫描方向一致 —— 水平扫描只接左/右向中断点，
                //   垂直扫描只接上/下向中断点。朝向校验(cInfo.dir)在端口语义
                //   正常时已隐含此约束；此闸门防御 dir 失效(几何被手改/null)时
                //   再次出现"右向中断点被竖着连上元件端口"的既存缺陷。
                if (other.data && other.data.symbolType === "InterruptionPoint"
                    && typeof window.interruptionAxisOf === "function") {
                    const needAxis = (dir === "up" || dir === "down") ? "vertical" : "horizontal";
                    if (window.interruptionAxisOf(other) !== needAxis) return;
                }
                // ★ 电气方向校验：目标口必须面向源口（扫描方向的反向）——
                //   杜绝把两个都朝下的 out 口接在一起；朝向未知(内部端口)放行
                if (cInfo.dir && (
                    (dir === "up" && cInfo.dir !== "down") ||
                    (dir === "down" && cInfo.dir !== "up") ||
                    (dir === "left" && cInfo.dir !== "right") ||
                    (dir === "right" && cInfo.dir !== "left"))) return;
                const px = cInfo.x;
                const py = cInfo.y;
                let dist = null;
                if (dir === "up" && Math.abs(px - absX) <= 4) dist = absY - py;
                else if (dir === "down" && Math.abs(px - absX) <= 4) dist = py - absY;
                else if (dir === "left" && Math.abs(py - absY) <= 4) dist = absX - px;
                else if (dir === "right" && Math.abs(py - absY) <= 4) dist = px - absX;
                if (dist === null || dist < 5 || dist > 250) return; // 贴死视为已物理搭接
                if (!best || dist < best.dist) best = { cell: other, portId: cand.id, dist };
            });
        });

        if (!best) return;
        const wireNum = nextWireNumber();
        graph.addEdge({
            // ★ manhattan + rounded：与手动连线一致，拖动元件后保持横平竖直
            router: window.manhattanWireRouter(),
            connector: { name: "rounded", args: { radius: (window.WIRE_CORNER_RADIUS || 0.5) } },
            source: { cell: node.id, port: port.id },
            target: { cell: best.cell.id, port: best.portId },
            zIndex: 10,
            attrs: {
                line: {
                    stroke: window.WIRE_DEFAULT_STROKE || "#38BDF8",
                    strokeWidth: 0.5,
                    targetMarker: null,
                    sourceMarker: null
                }
            },
            labels: wireLabel(wireNum),
            data: { wireNumber: wireNum }
        });
        busyPorts.add(node.id + "|" + port.id);
        busyPorts.add(best.cell.id + "|" + best.portId);
        made++;
        console.log(`[自动连线] ${node.data?.label || node.id}:${port.id} ⇢ ${best.cell.data?.label || best.cell.id}:${best.portId}`);
    });

    if (made && typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();
    return made;
};



// 3. 按下拖动连续阵列放置（间距 40）：
//    左侧选择 中断点 / T 节点 进入待放置模式后，在画布上按住左键拖动，
//    每跨过 40px 自动落一个元件；中断点沿拖动方向自动命名 L1,L2,L3,N,PE
//    并对齐下方元件端口自动连线。松开结束本段，模式保持可再次拖动。

(function initDragArrayPlacement() {
    const container = document.getElementById("container");
    const SPACING = 40;
    const PHASE_NAMES = ["L1", "L2", "L3", "N", "PE"];

    let dragState = null; // { type, startX, startY, horizontal, placedCount }

    function pendingType() {
        const t = window._pendingComponentType;
        return (t === "InterruptionPoint" || t === "TNode") ? t : null;
    }

    function placeOneAt(x, y, index) {
        if (dragState.type === "InterruptionPoint") {
            // ★ 横拖 → 垂直中断点（朝下出线，向下寻端连线）
            //   竖拖 → 水平中断点（朝右几何，向左右两侧寻端连线）
            const horizontal = dragState.horizontal;
            const node = createInterruptionNodeAt(
                x, y, PHASE_NAMES[index] || `L${index + 1}`,
                horizontal ? "bottom" : "right");
            if (node) autoConnectInterruptionPoint(node, node.data?.direction || "bottom");
            return node;
        }
        // TNode：直接放一个 T 节点（中心对齐吸附点）
        return window.createJunctionDotAt ? window.createJunctionDotAt(x, y) : null;
    }

    container.addEventListener("mousedown", e => {
        const t = pendingType();
        if (!t || e.button !== 0) return;
        // ★ 2026-10-25 双击优先：双击的第二击不开启拖动阵列会话
        //   （否则"双击导线想放 T 节点"会变成"拖出一串中断点/大箭头"）
        if ((e.detail || 1) >= 2) return;

        const p = graph.clientToLocal(e.clientX, e.clientY);
        dragState = {
            type: t,
            startX: window.snapToGridStep(p.x),
            startY: window.snapToGridStep(p.y),
            horizontal: true,
            placedCount: 0,
        };
        // 捕获阶段拦截，避免触发框选/拖动
        e.preventDefault();
        e.stopPropagation();
    }, true);

    container.addEventListener("mousemove", e => {
        if (!dragState) return;
        const p = graph.clientToLocal(e.clientX, e.clientY);
        const dx = p.x - dragState.startX;
        const dy = p.y - dragState.startY;

        // 拖动距离不足 10px 时未定方向，先不放置（保留单击放置语义）
        if (Math.abs(dx) < 10 && Math.abs(dy) < 10) return;

        // 主轴一旦确定就锁定，保证阵列笔直
        if (dragState.placedCount === 0) {
            dragState.horizontal = Math.abs(dx) >= Math.abs(dy);
            // 拖动阵列开始：撤掉跟随幽灵，避免与阵列件重叠
            if (window.removePlacementGhost) window.removePlacementGhost();
        }

        const along = dragState.horizontal ? dx : dy;
        const targetCount = Math.max(0, Math.round(along / SPACING));

        while (dragState.placedCount < targetCount) {
            const i = dragState.placedCount;
            const px = dragState.horizontal ? dragState.startX + (i + 1) * SPACING * Math.sign(dx) : dragState.startX;
            const py = dragState.horizontal ? dragState.startY : dragState.startY + (i + 1) * SPACING * Math.sign(dy);
            placeOneAt(px, py, i);
            dragState.placedCount++;
        }

        if (dragState.placedCount > 0 && typeof scheduleJunctionUpdate === 'function') {
            scheduleJunctionUpdate();
        }
    }, true);

    function endDrag(e) {
        if (!dragState) return;
        if (dragState.placedCount > 0) {
            // ★ 抑制紧随其后的 click：拖动已经落过元件，单击处理器不再重复放置
            window._suppressNextPlacementClick = true;
            postToHost({
                type: "statusNotice",
                message: `已拖放 ${dragState.placedCount} 个${dragState.type === "TNode" ? "T 节点" : "中断点"}（间距 ${SPACING}px），可继续拖动放置（Esc / 右键退出）`,
            });
        }
        dragState = null;
    }

    container.addEventListener("mouseup", endDrag, true);
    // 鼠标拖出画布也要收尾
    document.addEventListener("mouseup", endDrag, true);
})();

// 4. 在 container 点击或拖放时支持连续等间距放置：
container.addEventListener("click", e => {
    if (window._suppressNextPlacementClick) return; // 拖动阵列刚结束，本次 click 作废
    // 如果用户当前点选了中断点 (InterruptionPoint)
    if (window._pendingComponentType === "InterruptionPoint") {
        const p = graph.clientToLocal(e.clientX, e.clientY);

        // ★ 智能判断：按住 Shift 键点击，一键连续放置 3 相等间距阵列！
        if (e.shiftKey) {
            window.placeInterruptionPointArray(p.x, p.y, 3, 40); // 生成 3 相
            window._pendingComponentType = null;
            container.style.cursor = "default";
            e.stopPropagation();
            return;
        }
    }
});

// 5. 在拖拽 drop 逻辑中加入支持：
container.addEventListener("drop", e => {
    const nodeType = e.dataTransfer.getData("text");
    if (nodeType === "InterruptionPoint" && e.shiftKey) {
        e.preventDefault();
        const p = graph.clientToLocal(e.clientX, e.clientY);
        // 按住 Shift 拖下中断点 -> 直接生成三相 (L1, L2, L3) 40px 等间距并自动连线！
        window.placeInterruptionPointArray(p.x, p.y, 3, 40);
        return;
    }
});


// 6. 手动对齐也能自动连线：放置时自动连线只覆盖"落点即对齐"的场景；
//    把元件拖到对齐位置（松手）或方向键微调对齐后，同样按新位置连线。

window.autoConnectAfterManualAlign = function (node) {
    if (!graph || !node || !node.isNode || !node.isNode()) return 0;
    if (node.data?.isFrame || node.data?.__ghost || node.data?.__ghostSpawning) return 0;
    if (node.shape === "junction-dot") return 0;
    if (typeof window.isBackgroundSymbol === "function" && window.isBackgroundSymbol(node)) return 0;

    // 中断点按自身几何方向走专用寻端（bottom=向下 / top=向上 / right=向右 / left=向左）
    //   ★ Round 12：旧代码只区分 right→side / 其余→down，旋转到 top/left 后
    //     自动连线按错误方向扫描 → "中断点旋转后自动连线失效"。现在按
    //     normalizeInterruptionDirection 归一化后的真实方向寻端。
    if (node.data?.symbolType === "InterruptionPoint") {
        const dir = (typeof window.normalizeInterruptionDirection === "function")
            ? window.normalizeInterruptionDirection(node.data?.direction)
            : (node.data?.direction === "right" ? "right" : "bottom");
        return autoConnectInterruptionPoint(node, dir) ? 1 : 0;
    }
    if (typeof window.autoConnectComponentPorts === "function") {
        return window.autoConnectComponentPorts(node);
    }
    return 0;
};

(function initManualAlignAutoConnect() {
    if (!graph || graph.__manualAlignHooked) return;
    graph.__manualAlignHooked = true;

    // 鼠标拖动元件结束（松手）后按新位置做一次对齐连线
    graph.on("node:moved", ({ node }) => {
        if (node) window.autoConnectAfterManualAlign(node);
    });
})();


// 7. 存量修复：早期自动连线用 'normal' 直线路由，元件挪动后会变成斜线；
//    统一升级为与手动连线一致的 manhattan + rounded（对已是 manhattan 的
//    手动导线是幂等操作，无副作用）。

(function migrateLegacyStraightWires() {
    if (!graph || graph.__wireRouterMigrated) return;
    graph.__wireRouterMigrated = true;

    const upgrade = e => {
        try {
            // ★ 只升级"全局走线模式管理的导线"：尺寸标注线、手画几何图元
            //   （斜线/矩形/圆）有各自的 router:normal 语义，强行套 manhattan
            //   会把斜线掰成直角、破坏测量绑定。判定与 applyWireRoutingToAll
            //   用的是同一个谓词（isGeometricPrimitive / isDimension）。
            if (typeof isRouterManagedEdge === "function" && !isRouterManagedEdge(e)) return;
            // ★ 自由折线模式下放行 normal 路由（这是用户主动切换后新画的斜线），
            //   不能把它当成"存量斜线"强行掰成正交。
            if (window.WIRE_ROUTING && window.WIRE_ROUTING.mode === "normal") return;

            const r = e.getRouter ? e.getRouter() : null;
            const routerName = r ? (typeof r === "string" ? r : r.name) : null;
            if (routerName !== "normal") return;
            e.setRouter(window.manhattanWireRouter());
            const c = e.getConnector ? e.getConnector() : null;
            const connName = c ? (typeof c === "string" ? c : c.name) : null;
            if (!connName || connName === "normal") {
                e.setConnector({ name: "rounded", args: { radius: (window.WIRE_CORNER_RADIUS || 0.5) } });
            }
        } catch (err) { /* 单条失败不阻塞其余 */ }
    };

    // 已在画布上的边 + 之后载入图纸 / 新增的边统一升级（幂等）
    graph.getEdges().forEach(upgrade);
    graph.on("edge:added", ({ edge }) => upgrade(edge));
})();
