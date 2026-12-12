// Electrical X6 Graph Initialization
// 1. 创建 X6.Graph
// 2. 配置网格、缩放、平移、连线规则
// 3. 挂载 Selection / Snapline / Clipboard / History / Export
// 4. 端口配置、SVG/Markup 转换
// 5. 电气元件创建/注册所需的纯定义与辅助函数
// 6. 暴露 window.graph


// ★ 构建标记（铁律21 配套：F12 里 window.EPLAN_JS_BUILD 一眼定版本，杜绝
//   "修复无效"实为跑旧 JS 却无法证实的死循环）。改本文件务必同步改版本号。
window.EPLAN_JS_BUILD = "2026-10-18.3";

// ★ 导线走线（manhattan）统一配置 + 注释图元"不参与避障"治理
// -------------------------------------------------------------------------
//   背景：`{ name:"manhattan", args:{ step:10, padding:15 } }` 曾被手抄在 8 处
//   （1.graph.js / 5.interactions.js / 7.bridge.js / 10.placement.js /
//     13.systemdef.js）—— 每漏改一处就有一类导线走错线，必须收敛成唯一出口。
//
//   ★★ 问题：x6.min.js 的障碍图构建 `Ig.build()` 会把**图中全部节点**当障碍物：
//        t.getNodes().reduce((t,e)=>{
//          const o = !!e.shape && n.excludeShapes.includes(e.shape),   // 按 shape
//                r = i.some(t=>t.id===e.id),                           // excludeTerminals
//                l = n.excludeNodes.some(...),                         // 按 id / cell
//                h = s.includes(e.id);                                 // 源/目标祖先
//          if (e.isVisible() && !(o||r||l||h)) { ...推入障碍格... }
//        })
//      而"电缆定义线 / 电位定义点 / 设备连接点"这三类**注释图元**的存在意义
//      就是"横跨导线找交点"—— 一旦被当成障碍物，它压住的每根导线都会被整条
//      推开绕行（实测绕行 220px），交点消失、功能 100% 失效。
//
//   ★ 为什么不用 `excludeShapes`：全仓有 7+ 处用 `cell.shape === "electrical-symbol"`
//     做"是不是电气元件"的身份判定（导出/宿主同步/命中/Ctrl 多选…），
//     给注释图元单开一个 shape 会连带把它们的宿主同步一起打掉。
//
//    为什么只能靠"包一层 router"注入 `excludeNodes`（这一点踩过坑，务必别改回去）：
//     曾经把 `excludeNodes: window.EPLAN_MANHATTAN_EXCLUDE_NODES` 写进每条边的 args，
//     想靠"数组按引用共享"生效 —— **完全无效**。
//     实测：`edge.getRouter().args.excludeNodes === window.EPLAN_MANHATTAN_EXCLUDE_NODES`
//     恒为 false、且数组长度永远停在建边那一刻（0），导线照样绕行 220px。
//     真因：X6 在建 cell 时把 metadata **深拷贝**进 store，args 层级已经是副本；
//           x6 后面 `Object.keys(t).reduce` 那层"逐键拷引用"是拷**副本的**引用。
//     而 `EdgeView.findRoutePoints()` 是这样取 router 的：
//        const e = this.graph.options.connecting.router || lp.normal;
//        const n = this.cell.getRouter() || e;
//        const r = hp.get(n.name);              // ← 注册表里那个函数
//        i = to(r, this, t, n.args || {}, this); // ← args 在**调用时**才传进去
//     所以唯一可靠的注入点是**注册表里那个函数本身**：把它包一层，
//     在调用时现算 `Object.assign({}, args, { excludeNodes: 当前排除表 })`。
//     注入发生在深拷贝**之后**，因此与引用是否被拷断无关。

window.EPLAN_ANNOTATION_TYPES = {
    Cable_Definition_Line: 1,
    Potential_Definition_Point: 1,
    Potential_Connection_Point: 1,
    Device_Connection_Point: 1,
    // ★ 连接定义点（穿过导线的 45° 斜切线 + 线号文字）：见 2.symboldef.js 的
    //   Connection_Def_Point 与 6.junctions.js 的 autoPlaceConnectionDefinitionPoints。
    //   它与上面三类同属"长在导线上、不打断导线"的注释图元，漏登记就会被当成
    //   20×20 的路由障碍物 ⇒ 导线整条被推开绕行（实测 220~255px），
    //   端口距离越近越明显（用户报障："端口距离很近时为了避让导线标签会弯折导线"）。
    Connection_Def_Point: 1,
};

// ★ "长在导线上"的纯连接几何 —— 一律路由透明（见 __isRoutingTransparentNode 第 5 条）
//   拐角 Corner：画的正是导线自己的 90° 折
//   T 节点 TNode：画的正是三根导线的汇合点
//   导线跨接 Wire_Jumper：画的正是两根导线交叉处的拱桥（水平线必须穿过本体）
//   电缆标记 Cable_Marker：套在导线上的铭牌（穿刺线必须穿过本体）
//   连接分线器 Line_Splitter_T / Line_Splitter_Cross：画的正是导线的分线汇合点
//   跳线 Jumper_Marker_Arrow / 十字接头 Diagonal_Cross_Joint：画在导线上的连接标记
//   电缆屏蔽层 Cable_Shielding：套在电缆外的屏蔽胶囊（导线从内部穿过）
window.WIRE_GEOMETRY_TYPES = {
    Corner: 1,
    TNode: 1,
    TNode_Directional: 1,
    Wire_Jumper: 1,
    Cable_Marker: 1,
    Line_Splitter_T: 1,
    Line_Splitter_Cross: 1,
    Jumper_Marker_Arrow: 1,
    Diagonal_Cross_Joint: 1,
    Cable_Shielding: 1,
};
// 注释图元排除表（由 refreshEplanObstacleExclusions() 原地维护）
window.EPLAN_MANHATTAN_EXCLUDE_NODES = [];

// 唯一出口：所有导线一律用它取 manhattan 参数（禁止再手抄字面量）
// ★★ 导线拐角圆角半径（唯一真源，2026-10-17 用户报障"拐点不是直角"）
//   旧值 4（局部单位）：在 100% 缩放下是 4px 已经很显眼，放大到 6~8 倍时
//   会变成 24~32px 的大圆弧 —— 用户看到的就是"拐点被抹圆了，不是直角"。
//   EPLAN 图纸的导线拐点必须是**直角**，这里收到 0.5（≈ 1/8 线宽的微倒角），
//   100% 下 0.5px 肉眼不可见，800% 下也只有 4px，视觉上就是尖角。
window.WIRE_CORNER_RADIUS = 0.5;

window.manhattanWireArgs = function (extra) {
    return Object.assign({ step: 10, padding: 15 }, extra || {});
};
window.manhattanWireRouter = function (extra) {
    return { name: "manhattan", args: window.manhattanWireArgs(extra) };
};

// ★★ 把 manhattan 路由包装成"顺手注入排除表"的版本。
//   幂等；返回是否安装成功（失败时上层会留痕，不让它静默退化）。
window.__EPLAN_OBSTACLE_ROUTER_INSTALLED = false;
window.installEplanObstacleExclusionRouter = function () {
    const registry = (typeof X6 !== "undefined") && X6.routerRegistry;
    if (!registry || typeof registry.get !== "function" ||
        typeof X6.Graph?.registerRouter !== "function") {
        return false;
    }
    const base = registry.get("manhattan");
    if (typeof base !== "function") return false;
    if (base.__eplanObstacleWrapper) {
        window.__EPLAN_OBSTACLE_ROUTER_INSTALLED = true;
        return true;
    }
    const wrapped = function (points, args, view) {
        // ★ 每次调用现算：只排除"路由透明节点"（图框 / 工程表单 / 背景板件 /
        //   注释图元 / junction-dot）。源/目标元件**保持是障碍物** —— 这样导线
        //   绝不会横穿自己的元件本体。
        const exclude = window.__eplanRoutingExcludeNodes(view || this);
        const merged = Object.assign({}, args || {}, {
            excludeNodes: exclude,
            // ★★ 关键：x6 的 manhattan 在本工程里会**大面积失败**（下方长注释详述），
            //    失败时它默认回落内置 `orth`（**完全不做避障**）→ 导线直穿元件。
            //    这里把回落接管成我们自己的"正交避障路由器"。
            fallbackRouter: window.__eplanSafeRouter,
        });
        // ★★ 吞掉 x6 manhattan 失败时的 console.warn（bundle 实证代码：
        //    `console.warn("Unable to execute manhattan algorithm, use orth instead")`
        //    之后**立即** to(i.fallbackRouter, ...) 调用 —— 就是我们的
        //    __eplanSafeRouter。本工程 manhattan 必败是设计内事实，该警告无信息量；
        //    而 WebView2 开 DevTools 时每秒成百上千条 warn 经 IPC 灌进前端渲染，
        //    足以把主线程拖垮（用户侧"卡死"、headless 无 DevTools 前端复现不出的
        //    真实差异候选）。只吞这一条，其余 warn 原样转发；同时计数到
        //    window.__manhattanFallbackCount 供诊断（Loop 音量/频率证据）。
        const __origWarn = console.warn;
        console.warn = function (msg) {
            if (typeof msg === "string" && msg.indexOf("Unable to execute manhattan") >= 0) {
                window.__manhattanFallbackCount = (window.__manhattanFallbackCount || 0) + 1;
                return;
            }
            return __origWarn.apply(console, arguments);
        };
        try {
            // ★★★ 2026-10-17：让**我们自己的正交路由器直接接管**，而不是等 manhattan 失败。
            //   根因（真实页 dump 实证，edge w6 / 220V 页）：
            //     manhattan 对本工程"端口即线端"的隐形几何符号（junction-dot / T 节点 /
            //     拐角 / 导线跨接 / 中断点）会按"绕开元件盒"处理 —— 它从**端点 cell 的
            //     bbox 外 15px** 取进出点，两个相邻符号本来 10px 直连，被它画成
            //     「上去 20 → 横移 5 → 下来 16」的小回环（渲染长度 97px / 直距 10px，
            //     ratio 9.7）。用户看到的"小卷 / 阶梯 / 绕大半圈 / 拖元件后导线乱飞"
            //     绝大多数出自这一条：manhattan **成功返回**了，所以根本不会走兜底。
            //   我们的 __eplanSafeRouter 是按"端口朝向 + 透明节点排除 + 逐段 L/Z"
            //   构造的，同轴直连还会走直线守卫，正合适做事实主路由。
            //   ★ 保留 manhattan 作为最后的保险：我们完全拿不出 ≥2 点的路线时才回落。
            if (window.__EPLAN_ROUTER_PRIMARY !== false && typeof window.__eplanSafeRouter === "function") {
                // ★ 必须区分"真的算出了路线"和"提前 bail 把原点列原样吐回来"：
                //   bail 时返回的 points 也有 ≥2 个点（[src,...verts,tgt]），
                //   直接采用就会渲染出**斜线段**（点列不是正交的）。用 bailed 计数判别。
                const st = window.__safeRouterStats;
                const b0 = st ? st.bailed : 0;
                const mine = window.__eplanSafeRouter(points, merged, view);
                const bailed = st ? (st.bailed > b0) : false;
                if (!bailed && mine && mine.length >= 2) return mine;
            }
            return base.call(this, points, merged, view);
        } finally {
            console.warn = __origWarn;
        }
    };
    wrapped.__eplanObstacleWrapper = true;
    X6.Graph.registerRouter("manhattan", wrapped, true);
    window.__EPLAN_OBSTACLE_ROUTER_INSTALLED = true;
    return true;
};
window.installEplanObstacleExclusionRouter();

// ★★★ 导线避障的"透明节点"判定 —— 单一真源
//
//   【必须排除的原因】x6.min.js 的障碍图 `Ig.build()` 把**图中每一个可见节点**
//   的 bbox（外扩 padding）都压进障碍格。而本工程的每一页都铺了一张
//   `Sheet_A3_Landscape` 图框（1050×740，`data.isFrame = true`）——
//   它的 bbox 覆盖整张纸面 ⇒ 障碍格把整页盖死 ⇒ A* 无解 ⇒
//   x6 静默回落 `orth`（简单 L/Z 折线，**完全不做避障**）⇒
//   **导线直接穿过元件本体**（用户报障："导线走向存在问题，穿过了元件，
//   这是严重不允许的"）。
//   实测（真实几何复刻 Ig.build 算法，padding=15 / mapGridSize=100）：
//     含图框   → 可通行采样点   0 / 330   ← 整页被封死
//     排除图框 → 可通行采样点 287 / 330   ← 恢复正常
//
//   同理，安装板底板 / 导轨 / 线槽这类"整块背景板件"也会把安装板页封死。
//   而电缆定义线 / 电位定义点 / 设备连接点这三类注释图元的**存在意义**就是
//   "横跨导线找交点"，被当成障碍物时会把每根导线整条推开绕行（实测 220px），
//   交点消失、打标全空。
//
//   ⇒ 以上四类都算"路由透明"，不参与避障；真正的电气元件照旧是障碍物。
window.__isRoutingTransparentNode = function (n) {
    if (!n) return false;
    // 0) 自动汇合点（junction-dot，8×8 装饰圆点）：它**就长在导线交点上**，
    //    当障碍物会把穿过它的每根导线推开、交点消失。由 6.junctions.js 自动增删。
    if (n.shape === "junction-dot") return true;
    const d = (n.getData && n.getData()) || n.data || {};
    // 1) 图框 / 工程表单（整张 A3 纸面，isFrame 由 insertStandardA3Border / insertTableForm 打标）
    if (d.isFrame === true) return true;
    const st = d.symbolType || "";
    if (!st) return false;
    // 2) 图框类符号（老数据可能没带 isFrame）
    if (/^Sheet_/.test(st)) return true;
    if (typeof window.__isTableFormSymbolType === "function" && window.__isTableFormSymbolType(st)) return true;
    // 3) 安装板背景板件（底板 / 导轨 / 线槽 / 门板）
    if (window.BACKGROUND_SYMBOL_TYPES && window.BACKGROUND_SYMBOL_TYPES[st]) return true;
    // 4) 注释图元（电缆定义线 / 电位定义点 / 设备连接点）
    if (window.EPLAN_ANNOTATION_TYPES && window.EPLAN_ANNOTATION_TYPES[st]) return true;
    // 5) ★ 纯连接几何：拐角 / T 节点 / 导线跨接 / 电缆标记
    //    它们的存在意义就是"长在导线上"——拐角画的就是导线的那个 90° 折，
    //    T 节点画的就是三根导线的汇合，导线跨接画的就是两根导线的交叉桥，
    //    电缆标记是套在导线上的铭牌。当障碍物会把导线整条推开、图形自相矛盾。
    if (window.WIRE_GEOMETRY_TYPES && window.WIRE_GEOMETRY_TYPES[st]) return true;
    return false;
};

// 把"路由透明节点"同步进排除表（★ 原地重建：arr.length=0 再 push）
window.refreshEplanObstacleExclusions = function () {
    const arr = window.EPLAN_MANHATTAN_EXCLUDE_NODES;
    if (!arr) return [];
    arr.length = 0;
    let g = window.graph;
    if (!g || typeof g.getNodes !== "function") {
        // 启动极早期（window.graph 还没挂）时退回本作用域里的 graph；
        // 若此刻 graph 仍在 TDZ 中则静默退出，等下一次事件再补。
        try { g = graph; } catch (e) { g = null; }
    }
    if (!g || typeof g.getNodes !== "function") return arr;
    g.getNodes().forEach(function (n) {
        if (window.__isRoutingTransparentNode(n)) arr.push(n);
    });
    return arr;
};

// ★★★ 路由时**现算**的排除表 —— 导线避障的唯一真源
//
//   【为什么不能只在事件里维护一份全局数组】
//   `loadDiagram` → `graph.fromJSON()` 里，cell 的 view 渲染（= 触发路由）发生在
//   `fromJSON` **内部**，而"刷新排除表"挂在它的 `finally` 里 —— 也就是说
//   **首帧路由时排除表还是空的**（或还是上一页的），图框被当成障碍物 ⇒
//   整页被封死 ⇒ A* 无解 ⇒ 回落 orth ⇒ 导线穿元件。
//   实测：同一页同一根线，读全局数组时 15/15 根回落；现算时 0 回落。
//
//   【源/目标元件**不**排除】—— 它们必须留作障碍物，否则 A* 会"抄近路"横穿
//   自己的元件本体（实测：KA1 线圈 A2 端口在元件下边缘，导线却向上穿了整个线圈）。
//   x6 的 manhattan 会因此大面积失败，但失败时由 `__eplanSafeRouter` 接管（见下），
//   所以"不排除源/目标"是安全的。
window.__eplanRoutingExcludeNodes = function (view) {
    const out = [];
    const g = (view && view.graph) || window.graph;
    if (!g || typeof g.getNodes !== "function") return out;
    // 路由透明节点：图框 / 工程表单 / 背景板件 / 注释图元 / junction-dot
    g.getNodes().forEach(function (n) {
        if (window.__isRoutingTransparentNode(n)) out.push(n);
    });
    return out;
};

window.__eplanNodeById = function (g, id) {
    if (!g || !id) return null;
    try {
        return (g.getCellById && g.getCellById(id)) ||
               (g.model && g.model.getCell && g.model.getCell(id)) || null;
    } catch (e) { return null; }
};

// -------------------------------------------------------------------------
//  ★★★ `__eplanSafeRouter` —— 正交避障路由器（接管 x6 manhattan 的回落）
//
//  为什么必须有它：x6 的 manhattan 在本工程里**大面积失败**，根因是
//  「起/终候选点被**自身元件**的包围盒吃掉」：
//    · x6 的 `Ig.build()` 本意靠 `getSourceCellId().getAncestors()` 排除源/目标，
//      但本版本 `Cell.getAncestors()` **不含自身** ⇒ 源/目标仍是障碍物；
//    · 端口 bbox 只有 7×7，外扩 padding 后的候选点仍落在**元件自身**的
//      外扩包围盒里 ⇒ `f.filter(isAccessible)` 直接空掉（端口越靠元件内部越明显）；
//    · 即使不空，两端候选也可能被压成**同一个点**，触发 x6 的
//      `equalPoints(f, m)` 守卫 `if (!(E && x) && ...) return` ⇒ 永不返回 ⇒
//      A* 跑满 `maxLoopCount` ⇒ 返回 null ⇒ **静默回落内置 orth（完全不避障）**。
//  实测（380V 页）：15 根线 15 次回落；PLC 页 w3/w4 直接横穿 EM 模块。
//
//  它做什么：给出一条"从端口出体 → 绕开所有元件 → 进目标端口"的正交折线。
//    · 障碍 = 除"路由透明节点"外的**全部**元件（含源/目标本身）；
//    · 端口先沿**最近的元件边界**朝外让开 M，保证不横穿自己的元件本体；
//    · 中间段用"L / Z(竖切) / Z(横切)"穷举候选，取**第一条无碰撞且最短**的。
// -------------------------------------------------------------------------
// 诊断埋点（F12 读 window.__safeRouterStats）：
//   calls  = 接管总次数；bailed = 提前放弃（原样返回点列）次数；
//   totalMs/maxMs = 总耗时/单次最大耗时；slow = 单次 >16ms（掉帧）次数。
//   bailed>0 ⇒ 该边走了"原始点列"路径（可能非正交）——"接入处不是直角"类报障的
//   直接证据；slow 多 ⇒ "卡死"疑似 CPU 打满。改路由逻辑时勿删。
window.__safeRouterStats = { calls: 0, bailed: 0, totalMs: 0, maxMs: 0, slow: 0 };
window.__eplanSafeRouter = function (points, options, view) {
    const __st = window.__safeRouterStats || (window.__safeRouterStats = { calls: 0, bailed: 0, totalMs: 0, maxMs: 0, slow: 0 });
    __st.calls++;
    const __t0 = (typeof performance !== "undefined" && performance.now) ? performance.now() : 0;
    const __done = function () {
        const __dt = ((typeof performance !== "undefined" && performance.now) ? performance.now() : 0) - __t0;
        __st.totalMs += __dt;
        if (__dt > __st.maxMs) __st.maxMs = __dt;
        if (__dt > 16) __st.slow++;
    };
    const edge = (view && view.cell) || null;
    const g = (view && view.graph) || window.graph;
    if (!edge || !g || typeof edge.getSourcePoint !== "function") { __st.bailed++; __done(); return points; }
    let src = null, tgt = null;
    try { src = edge.getSourcePoint(); tgt = edge.getTargetPoint(); } catch (e) { __st.bailed++; __done(); return points; }
    if (!src || !tgt) { __st.bailed++; __done(); return points; }

    const CLR = 6;   // 与元件本体的净空
    const M = CLR + 4;   // 出体余量（★ 必须 > CLR，否则出体点仍落在"外扩后的障碍"里）

    // 1) 障碍：全部非透明元件
    const obs = [];
    g.getNodes().forEach(function (n) {
        if (window.__isRoutingTransparentNode(n)) return;
        const p = n.getPosition(), s = n.getSize();
        if (!p || !s || !s.width || !s.height) return;
        obs.push({ id: n.id, x1: p.x - CLR, y1: p.y - CLR, x2: p.x + s.width + CLR, y2: p.y + s.height + CLR });
    });

    // 2) 端口进出拐点（2026-10-17 重写，修"连接点回勾 + 源/目标点重复插入"）
    //    ★ 旧实现（escape 取"最近边"）两个叠加 bug：
    //      a) x6 传进来的 points 本身就是 [src, ...vertices, tgt]（见 ip()：
    //         逐段 A* 失败时 to(fallbackRouter, this, t, ...) 的 t 就是原点点列），
    //         而组装段把 points 整段当"顶点"拼进 chain → src 在折线中途重复出现、
    //         tgt 被插两次、B 还被排在 tgt 后面；
    //      b) escape 按"距端口最近的边"定出体方向：端口在本体内部且靠近某条边时
    //         （如 PLC IN 口距顶边 10px），横向来线被改成从该边垂直进出 → 先冲过
    //         端口 ~20px 再折回（回勾），且回勾点随后被
    //         materializeWireBendVertices 固化成用户可见可拖的显式顶点
    //         （用户报障"导线扭曲 / 接入处不是直角"的根因之一）。
    //    ★ 新规则：
    //      · 顶点表 = points 过滤掉与 src/tgt 重合的点（两种调用约定统一：
    //        x6  Render 调用 [src,...V,tgt] 丢掉首尾；应用层 __computeWireRoutePoints
    //        调用 [...V] 原样保留）；
    //      · 源侧 A：沿"src→下一航点"的主轴出体（横向出左右边、纵向出上下边），
    //        出体点与端口同轴；
    //      · 目标侧 B：沿"上一航点→tgt"的主轴入体，拐点落在端口的另一个轴上
    //        （横向接近 → B = {tgt.x, 上一航点.y}，最后一段垂直进端口）——
    //        来线方向即进入方向，零回勾。
    const nodeBox = function (nodeId) {
        // ★ 防御 edge-to-edge（导线连导线，合法交互）：source/target cell 可能是
        //   另一条 Edge —— Cell 基类没有 getPosition/getSize（几何方法只在 Node 上），
        //   直接调用即抛 TypeError。Edge 无本体几何 → 返回 null，A/B 退化为端口点。
        const node = window.__eplanNodeById(g, nodeId);
        if (!node || typeof node.getPosition !== "function" || typeof node.getSize !== "function") return null;
        const p = node.getPosition(), s = node.getSize();
        if (!p || !s || !s.width || !s.height) return null;
        return { x1: p.x, y1: p.y, x2: p.x + s.width, y2: p.y + s.height };
    };
    const samePt = function (p, q) {
        return !!p && !!q && Math.abs(p.x - q.x) <= 0.5 && Math.abs(p.y - q.y) <= 0.5;
    };
    const verts = (points || []).filter(function (p) {
        if (!p || typeof p.x !== "number" || typeof p.y !== "number") return false;
        if (!isFinite(p.x) || !isFinite(p.y)) return false;
        return !samePt(p, src) && !samePt(p, tgt);
    });
    const nextPt = verts.length ? verts[0] : tgt;    // 源侧出发方向参考点
    const prevPt = verts.length ? verts[verts.length - 1] : src;   // 目标侧接近方向参考点

    // ★★ 端口朝向优先（2026-10-17，自研路由接管 manhattan 后必须补齐的规则）：
    //   导线进出端口必须**沿端口外法线**（EPLAN：中断点/端子与导线同向）。
    //   旧 escape 只按"来线主轴"定向，遇到"线从正下方来、端口朝左"时
    //   prevPt.x === tgt.x 使 B 退化成端口本身，最后一段变成竖向 →
    //   审图探针报「方向不符 …应为 H 实为 V」（380V 页 6 处）。
    //   getPortWorldInfo 给出的是外法线（中断点按方向语义、普通端口按 args 边），
    //   拿不到（端口在元件内部深处，dir=null）时才退回按来线主轴定向 —— 两套修法共存。
    const AXIS_N = { up: { x: 0, y: -1 }, down: { x: 0, y: 1 }, left: { x: -1, y: 0 }, right: { x: 1, y: 0 } };
    const portNormal = function (cellId, portId) {
        try {
            const node = window.__eplanNodeById(g, cellId);
            if (!node || !portId || typeof node.getPort !== "function") return null;
            const port = node.getPort(portId);
            if (!port || typeof window.getPortWorldInfo !== "function") return null;
            const info = window.getPortWorldInfo(node, port);
            return info && AXIS_N[info.dir] ? AXIS_N[info.dir] : null;
        } catch (e) { return null; }
    };
    let srcPortId = null, tgtPortId = null;
    try {
        const st = edge.getSource && edge.getSource();
        const tt = edge.getTarget && edge.getTarget();
        if (st && st.port) srcPortId = st.port;
        if (tt && tt.port) tgtPortId = tt.port;
    } catch (e) { /* 忽略 */ }

    let A = { x: src.x, y: src.y };
    const sb = nodeBox(edge.getSourceCellId && edge.getSourceCellId());
    const sN = portNormal(edge.getSourceCellId && edge.getSourceCellId(), srcPortId);
    // ★ 沿外法线的"出线段"要够长（PORT_STUB=18）：M(=10) 时 rounded r=4 的圆弧会
    //   吃掉大半个出线段，视觉上"导线贴着端口就拐弯"，审图方向检查也会判成另一轴。
    const PORT_STUB = 18;
    //   ★ 只在"来线确实在端口外侧"时走外法线：来线在端口背后的场合（例如从右侧
    //     接到朝左的端口），沿法线出体会先冲过端口再折回 = 180° 回勾
    //     （probe-interruption-magnet ⑩ 实测 reversals=1）。此时退回按来线主轴定向。
    const outSide = function (n, fromPt) {
        return !!n && ((fromPt.x - src.x) * n.x + (fromPt.y - src.y) * n.y) > 0;
    };
    const outSideT = function (n, fromPt) {
        return !!n && ((fromPt.x - tgt.x) * n.x + (fromPt.y - tgt.y) * n.y) > 0;
    };
    if (sN && outSide(sN, nextPt)) {
        A = { x: src.x + sN.x * PORT_STUB, y: src.y + sN.y * PORT_STUB };
    } else if (sb && src.x >= sb.x1 && src.x <= sb.x2 && src.y >= sb.y1 && src.y <= sb.y2) {
        const dx = nextPt.x - src.x, dy = nextPt.y - src.y;
        if (Math.abs(dx) >= Math.abs(dy)) A = { x: dx >= 0 ? sb.x2 + M : sb.x1 - M, y: src.y };
        else A = { x: src.x, y: dy >= 0 ? sb.y2 + M : sb.y1 - M };
    }
    let B = { x: tgt.x, y: tgt.y };
    const tb = nodeBox(edge.getTargetCellId && edge.getTargetCellId());
    const tN = portNormal(edge.getTargetCellId && edge.getTargetCellId(), tgtPortId);
    if (tN && outSideT(tN, prevPt)) {
        // 终点：来线在端口外侧 → 沿外法线进线（B 落在端口外侧 PORT_STUB 处）
        B = { x: tgt.x + tN.x * PORT_STUB, y: tgt.y + tN.y * PORT_STUB };
    } else if (tb && tgt.x >= tb.x1 && tgt.x <= tb.x2 && tgt.y >= tb.y1 && tgt.y <= tb.y2) {
        const dx = tgt.x - prevPt.x, dy = tgt.y - prevPt.y;
        if (Math.abs(dx) >= Math.abs(dy)) {
            if (Math.abs(tgt.y - prevPt.y) > 0.5) B = { x: tgt.x, y: prevPt.y };  // 横向来线 → 拐点=端口x×来线y
        } else {
            if (Math.abs(tgt.x - prevPt.x) > 0.5) B = { x: prevPt.x, y: tgt.y };  // 纵向来线 → 拐点=来线x×端口y
        }
    }

    // 3) 正交段 × 矩形碰撞
    const segHits = function (x1, y1, x2, y2, r) {
        if (y1 === y2) {
            if (y1 <= r.y1 || y1 >= r.y2) return false;
            return Math.max(x1, x2) > r.x1 && Math.min(x1, x2) < r.x2;
        }
        if (x1 === x2) {
            if (x1 <= r.x1 || x1 >= r.x2) return false;
            return Math.max(y1, y2) > r.y1 && Math.min(y1, y2) < r.y2;
        }
        return false;
    };
    const ok = function (pts) {
        for (let i = 0; i + 1 < pts.length; i++) {
            const a = pts[i], b = pts[i + 1];
            if (a.x !== b.x && a.y !== b.y) return false;      // 必须正交
            for (let j = 0; j < obs.length; j++) {
                if (segHits(a.x, a.y, b.x, b.y, obs[j])) return false;
            }
        }
        return true;
    };
    // ★★ 直连守卫（2026-10-17 修"10px 短线被画成小卷 / 小回环"）：
    //   escape 会在两端各外推 M(=CLR+4=10px) 的出体点。当两端端口本来就同轴
    //   且相距很短（±10~30px，如相邻端子/模块端口）时，A/B 两个外推点会合成
    //   一个矩形回环 —— 实测 220V 页 w6：src(320,140)→tgt(330,140) 直距 10px，
    //   渲染长度 97px（ratio 9.7），画面上就是一个"小卷"。
    //   判据：起止点已同轴 + 直连段不碰"除源/目标自身以外"的任何元件 → 直接直线。
    if (src.x === tgt.x || src.y === tgt.y) {
        const ownIds = [];
        try {
            if (edge.getSourceCellId) ownIds.push(edge.getSourceCellId());
            if (edge.getTargetCellId) ownIds.push(edge.getTargetCellId());
        } catch (e) { /* 忽略 */ }
        // ★★ 铁律 2/4 运行时强制：两端端口同轴时**必须是直线**，不为避障绕行
        //   （绕行会凭空多出 90° 折点，违反"转向只能靠 T 节点/拐角"）。
        //   铁律关闭时（WIRE_IRON_RULES === false）退回旧的"无碰撞才走直线"。
        let straightOk = true;
        if (window.WIRE_IRON_RULES === false) {
            for (let i = 0; i < obs.length; i++) {
                if (ownIds.indexOf(obs[i].id) >= 0) continue;
                if (segHits(src.x, src.y, tgt.x, tgt.y, obs[i])) { straightOk = false; break; }
            }
        }
        if (straightOk) {
            __done();
            return [{ x: src.x, y: src.y }, { x: tgt.x, y: tgt.y }];
        }
    }

    const dist = function (pts) {
        let d = 0;
        for (let i = 0; i + 1 < pts.length; i++) {
            d += Math.abs(pts[i + 1].x - pts[i].x) + Math.abs(pts[i + 1].y - pts[i].y);
        }
        return d;
    };
    // 去掉共线冗余点
    const simplify = function (pts) {
        const out = [pts[0]];
        for (let i = 1; i < pts.length; i++) {
            const p = out[out.length - 1], c = pts[i];
            if (p.x === c.x && p.y === c.y) continue;
            if (out.length >= 2) {
                const q = out[out.length - 2];
                if ((q.x === p.x && p.x === c.x) || (q.y === p.y && p.y === c.y)) { out.pop(); }
            }
            out.push(c);
        }
        return out;
    };

    // ★ 密点合并（去掉"共线冗余点"）：
    //   router 输出里唯一真正的冗余点是「出体点 A 与首个路由点共线」——
    //   simplify 只处理 best 内部，看不到后加的 src/A，这种拐点会：
    //     ① 被 rounded 连接器揉出一段退化贝塞尔（视觉无害）；
    //     ② 更糟的是被 5.interactions.js 的 materializeWireBendVertices
    //        写成**用户可见可拖的拐点手柄**（凭空多一个手柄）。
    //   合并准则（绝不牺牲避障/正交）：尝试丢中间点，丢后整条折线仍满足 ok()
    //   （全正交 + 0 碰撞）才采用；首尾端点永不丢。
    //   ★ 注意：本节**不**负责修"S 弯"——相邻拐点 <2×radius 时 rounded 会把
    //     两段圆弧揉成一条平滑 S 弯（用户报障"接入处不是直角"），那由
    //     installSafeRoundedConnector 在连接器层根治（见下方）。
    const MIN_SEG = 8;   // = 2 × rounded radius(4)
    const deSpacing = function (pts) {
        let out = pts.slice();
        let changed = true;
        while (changed && out.length > 2) {
            changed = false;
            for (let i = 1; i + 1 < out.length; i++) {
                const a = out[i - 1], b = out[i], c = out[i + 1];
                const gap = Math.abs(b.x - a.x) + Math.abs(b.y - a.y)
                          + Math.abs(c.x - b.x) + Math.abs(c.y - b.y);
                if (gap >= MIN_SEG * 2) continue;        // 只处理"密点簇"
                const trial = out.slice(0, i).concat(out.slice(i + 1));
                if (ok(trial)) { out = trial; changed = true; break; }
            }
        }
        return out;
    };

    // 候选切轴全集（每段只按"离本段通道近者优先"取前几条，见 segAxes）
    const uniq = function (a) {
        const s = a.slice().sort(function (p, q) { return p - q; });
        const r = [];
        for (let i = 0; i < s.length; i++) if (!i || s[i] !== s[i - 1]) r.push(s[i]);
        return r;
    };
    const xs = uniq([A.x, B.x].concat(obs.map(function (o) { return o.x1; }), obs.map(function (o) { return o.x2; })));
    const ys = uniq([A.y, B.y].concat(obs.map(function (o) { return o.y1; }), obs.map(function (o) { return o.y2; })));

    // 4) 逐段安全路由：P → Q（含 L / Z 候选 + 保底）
    //    ★★ 这里就是修「导线拖动点 bug」家族三连爆的地方：
    //    x6 的 manhattan 是**逐段 A\***（src → points[0] → … → tgt），任一段无解
    //    即整体委托 fallbackRouter(points, options, view) —— 第一个参数 points
    //    就是 edge.getVertices()（用户显式拐点）。本函数历史上**整个忽略 points**，
    //    按 src/tgt 端点重排 ⇒ 渲染路径与模型拐点彻底分叉：
    //      · 拖导线本体：cell.translate 只平移 vertices，渲染路径纹丝不动
    //        →「移动导线后卡死、导线拖不动」；
    //      · 拐点手柄（x6-edge-tool-vertices）画在**模型顶点**上，渲染导线在别处
    //        →「拖动点（小圆圈）漂在导线外面」；
    //      · 拖元件：vertices 被 translateSelectedNodes 平移，端点也变，
    //        重排结果与旧顶点不一致 →「导线扭曲成阶梯状」。
    //    修法：points = 必经航点，A → V1 → … → Vn → B 逐段各自安全路由，
    //    顶点永远出现在最终路径上（优先级最高：段内无解就退化 L，宁可贴障不丢拐点）。
    //    ★ 候选预算：每段 L×2 + 最多 SEG_AXIS_CANDS 条切轴（离本段通道近者优先），
    //      恒定 6 候选/段 —— 比旧的「2 + 障碍×2 全图候选」更轻，大图多拐点也不会
    //      笛卡尔积爆炸（旧候选预算注释事故的候选轴截断逻辑随之退役）。
    const SEG_AXIS_CANDS = 4;
    const segAxes = function (vals, a, b) {
        if (vals.length <= SEG_AXIS_CANDS) return vals;
        const mid = (a + b) / 2;
        return vals
            .map(function (v) { return { v: v, d: Math.abs(v - mid) }; })
            .sort(function (p, q) { return p.d - q.d; })
            .slice(0, SEG_AXIS_CANDS)
            .sort(function (p, q) { return p.v - q.v; })
            .map(function (e) { return e.v; });
    };
    const segRoute = function (P, Q) {
        if (P.x === Q.x && P.y === Q.y) return [];
        const local = [
            [P, { x: Q.x, y: P.y }, Q],
            [P, { x: P.x, y: Q.y }, Q],
        ];
        // 两个方向都投放切轴候选（P/Q 对齐时退化候选会被 simplify 天然吃掉：
        // mx===P.x 时竖切候选坍缩成 L 候选，不会产生重复拐点）。
        segAxes(xs, P.x, Q.x).forEach(function (mx) {
            local.push([P, { x: mx, y: P.y }, { x: mx, y: Q.y }, Q]);
        });
        segAxes(ys, P.y, Q.y).forEach(function (my) {
            local.push([P, { x: P.x, y: my }, { x: Q.x, y: my }, Q]);
        });
        // ★ 局部计数变量绝不能叫 segHits —— 会遮蔽上面的碰撞函数 segHits()
        let seg = null, segD = Infinity, bestHits = Infinity;
        for (let i = 0; i < local.length; i++) {
            const c = simplify(local[i]);
            let hits = 0;
            for (let k = 0; k + 1 < c.length; k++) {
                for (let j = 0; j < obs.length; j++) {
                    if (segHits(c[k].x, c[k].y, c[k + 1].x, c[k + 1].y, obs[j])) hits++;
                }
            }
            if (hits === 0) {
                const d = dist(c);
                if (d < segD) { segD = d; seg = c; }
            } else if (seg === null && hits < bestHits) {
                bestHits = hits; seg = c;   // 保底：全不通时取碰撞最少的，仍是正交折线
            }
        }
        if (!seg) seg = simplify([P, Q]);   // 极端兜底（理论不可达，cands 必有两条 L）
        if (seg.length <= 2) return [];      // 纯直线段：无中间拐点
        return seg.slice(1, -1);             // 段首尾由外层拼接
    };

    // 5) 组装：src → [A] → 逐段穿过声明顶点 → [B] → tgt
    //    ★ points 里的 src/tgt（x6 Render 调用的首尾）已在上面过滤掉，
    //      这里只把**真正的声明顶点**当必经航点。
    //    ★ 组装抽成 buildRoute(vertList) —— 需要"带着顶点算一遍 / 不带顶点算一遍"
    //      做对比（见下方软拐点重规划）。
    const buildRoute = function (vertList) {
        const chain = [A];
        vertList.forEach(function (p) { chain.push({ x: p.x, y: p.y }); });
        chain.push(B);
        const wps = [chain[0]];
        for (let i = 1; i < chain.length; i++) {
            const p = chain[i], q = wps[wps.length - 1];
            if (p.x === q.x && p.y === q.y) continue;   // 与相邻航点重合的顶点直接丢
            wps.push(p);
        }
        const out = [{ x: src.x, y: src.y }];
        const pushU = function (p) {   // 防重复点（B===tgt / 共线衔接时会首尾相撞）
            const t = out[out.length - 1];
            if (t && t.x === p.x && t.y === p.y) return;
            out.push(p);
        };
        if (A.x !== src.x || A.y !== src.y) pushU(A);
        for (let i = 0; i + 1 < wps.length; i++) {
            const mid = segRoute(wps[i], wps[i + 1]);
            for (let k = 0; k < mid.length; k++) pushU(mid[k]);
            pushU(wps[i + 1]);   // 段终点（显式顶点 V 或出体点 B）必须落在路径上
        }
        pushU({ x: tgt.x, y: tgt.y });
        return out;
    };

    // ★★★ 软拐点重规划（2026-10-17 修"拖动元件后导线乱飞 / 绕大半圈 / 阶梯折"）
    //   背景：成线时 `materializeWireBendVertices` 会把自动路由的折角固化成**显式顶点**
    //   （为了让拐点可拖）。但显式顶点是本工程的"必经航点"（铁律20，修拖线不走直角的代价），
    //   于是元件一移动 / 图纸重开，这些**过期的自动拐点**就把线强行拉去过它们：
    //   用户的现场表现就是"拖完元件导线乱飞、绕大半圈、阶梯状"。
    //   判据：
    //     · manual（`data._hardVertices === true`，用户亲手拖过拐点/插过拐点）→ 绝对尊重；
    //     · 其余（自动固化 / 历史存档里没有标记的）→ 拿"不带顶点"的路线比长度，
    //       **新路线不到旧路线 70%** 才判定旧拐点已彻底失效（用户现场的大回环都是
    //       2.5 倍以上的绕行；阈值放宽到 60% 是为了不误伤"用户故意绕开标题栏"这类
    //       正常手工走向）。采用新路线后把新折角回写成顶点（延后一拍，避免渲染期
    //       改模型触发递归路由；回写后模型与渲染仍一致，拐点手柄不会漂在导线外）。
    const manual = !!(edge.data && edge.data._hardVertices === true);
    let route = buildRoute(verts);
    if (!manual && verts.length) {
        const fresh = buildRoute([]);
        const dHonor = dist(route), dFresh = dist(fresh);
        if (dHonor > 0 && dFresh < dHonor * 0.7) {
            route = fresh;
            const bends = route.slice(1, -1).map(function (p) { return { x: p.x, y: p.y }; });
            if (!edge.__bendResetPending) {
                edge.__bendResetPending = true;
                setTimeout(function () {
                    edge.__bendResetPending = false;
                    try {
                        if (!g.getCellById || g.getCellById(edge.id) !== edge) return;   // 已被删
                        const cur = (edge.getVertices && edge.getVertices()) || [];
                        const same = JSON.stringify(cur.map(function (p) {
                            return { x: Math.round(p.x * 100) / 100, y: Math.round(p.y * 100) / 100 };
                        })) === JSON.stringify(bends);
                        if (same) return;
                        edge.setVertices(bends.map(function (p) { return { x: p.x, y: p.y }; }), { ui: true });
                        const d = edge.getData ? (edge.getData() || {}) : {};
                        if (!d._autoBends && edge.setData) edge.setData(Object.assign({}, d, { _autoBends: true }));
                    } catch (e) { /* 忽略：回写失败不影响渲染 */ }
                }, 0);
            }
        }
    }
    // ★ 出口前统一共线冗余点合并（见 deSpacing 注释：只丢共线点，防生成幽灵手柄）。
    const compacted = deSpacing(route);
    __done();
    return compacted.length >= 2 ? compacted : route;
};

// ★ 磁点元素 → 端口真实世界坐标（铁律校验的唯一取点口径）
//   优先 getPortWorldInfo（含旋转/方向语义），退化用 position + port.args。
window.__eplanPortPos = function (cell, magnetEl) {
    try {
        if (!cell || !magnetEl || typeof cell.getPort !== "function") return null;
        const pid = magnetEl.getAttribute && magnetEl.getAttribute("port");
        if (!pid) return null;
        const port = cell.getPort(pid);
        if (!port) return null;
        if (typeof window.getPortWorldInfo === "function") {
            const info = window.getPortWorldInfo(cell, port);
            if (info && typeof info.x === "number") return { x: info.x, y: info.y };
        }
        const p = cell.getPosition(), a = port.args || {};
        return { x: p.x + (a.x || 0), y: p.y + (a.y || 0) };
    } catch (e) { return null; }
};

//  1. 基础 
const graph = new X6.Graph({
    container: document.getElementById("container"),
    autoResize: true,
    grid: {
        size: 5,
        visible: true,
        type: "doubleMesh",
        args: [
            { color: "#1E293B", thickness: 1 },
            { color: "#334155", thickness: 1, factor: 5 },
        ],
    },
    mousewheel: { enabled: true, zoomAtMousePosition: true, minScale: 0.1, maxScale: 100, factor: 1.1 },
    // 1. 画布平移：明确指定滚轮中键
    panning: {
        enabled: true,
        eventTypes: ["mouseWheelDown"],
    },

    highlighting: {
        // 当连接桩可以被链接时，在连接桩外围渲染一个 1px 宽的红色矩形框
        //   ★ 注意：这个高亮器**已经不再被全图使用**（见 connecting.highlight:false）。
        //     保留配置只为兼容可能的外部调用；真正给用户看的是下面的 magnetAdsorbed
        //     ——"我这一下会吸到哪个口"的单点红圈。
        magnetAvailable: {
            name: 'stroke',
            args: {
                padding: 2,
                attrs: {
                    'stroke-width': 1,
                    stroke: 'red',
                },
            },
        },
        // ★★★ 2026-10-17：「吸附目标」红圈（用户要的就是这个圈）
        //   X6 在 snapArrowhead / arrowheadDragging 里对**当前指着的那个磁点**
        //   施加 magnetAdsorbed 高亮，与 connecting.highlight 无关、恒定生效。
        //   默认色是橙色 #FEB663（看着像"警告"），统一改成本工程的红 #EF4444，
        //   与旧的 available 圈同色同粗细，视觉上就是"红圈套住要吸的口"。
        magnetAdsorbed: {
            name: 'stroke',
            args: {
                padding: 2,
                attrs: {
                    'stroke-width': 1.5,
                    stroke: '#EF4444',
                },
            },
        },
    },

    snapline: { enabled: true, tolerance: 10, sharp: true },

    // ★ Round 11：端口磁点的"移动阈值"。默认 0 = 按下即开始连线（单击端口也成线），
    //   这里要求必须拖动 4px 才认一次"真的要连线"（详见 connecting.allowBlank 注释）。
    magnetThreshold: 4,
    // 单击判定阈值保持 0：单击（无位移）仍然要能选中元件 / 打开属性面板。
    clickThreshold: 0,

    // 注：手绘几何图元与元件的"拖手柄改尺寸"由下方 graph.use(new X6.Transform(...)) 提供，
    // 图元（矩形/圆/椭圆）在 node:change:size 中由 6.junctions.js 的适配器同步内部几何；
    // 电气元件则走统一缩放模型（bindSizeToScale → scaleX/scaleY）。

    // ★ 核心修复：X6 的 View.can(name) 只读取 options.interacting.*，
    // 写在最外层的 edgeLabelMovable 完全无效，导致"导线标签无法拖动"。
    // 这里统一声明，运行时再由 window.setWireLabelDraggable() 动态切换。
    interacting: {
        edgeLabelMovable: true,   // 导线标签允许拖动（Ctrl + L 切换）
        nodeMovable: true,
        // ★★ 铁律 2：导线只允许水平/垂直，**不允许调节位置** ⇒ 禁止拖动导线本体
        //   与端点（否则用户可以把线拖成斜的/自由折线）。
        edgeMovable: false,
        magnetConnectable: true,
        arrowheadMovable: false,
        useEdgeTools: true,
        stopDelegateOnDragging: false,
    },

    connecting: {
        router: window.manhattanWireRouter(),
        connector: { name: "rounded", args: { radius: (window.WIRE_CORNER_RADIUS || 0.5) } },
        allowLoop: false,
        // ★★ 2026-10-17：**关掉 X6 的"全图可用磁点"高亮**（原来 true）。
        //   bundle 实证链路：从端口拉线超过 magnetThreshold（4px）→ startConnectting
        //     → prepareArrowheadDragging → beforeArrowheadDragging
        //       → highlight && highlightAvailableMagnets(state)
        //          遍历 model.getCells() × 每个 cell 的 querySelectorAll("[magnet]")
        //          逐个 validateConnection → 通过就 view.highlight(el, {type:"magnetAvailable"})
        //   本工程的端口全部是 fill:transparent + 大命中圆，所以这一遍会在**全图每个端口**
        //   套一个红圈：用户实测 62 元件 / 334 磁点的页面 = 一次拖线生成 313 个红圈克隆，
        //   满屏"圈圈套端口"（用户报障"端口高亮现象很奇怪"），而且每次 highlight 都要
        //   clone 元素 + getBBox() 强制布局，在 WebView2 上是拖线瞬间的成片卡顿源。
        //   关掉后改为只提示"当前吸附到的那一个口"（highlighting.magnetAdsorbed 红圈，
        //   由 snapArrowhead / arrowheadDragging 恒定施加，与本开关无关）。
        //   ★ 残留兜底见 5.interactions.js 的 window.sweepMagnetHighlights()。
        highlight: false,
        snap: { radius: 20 },

        // 1. ★★ 铁律 3：导线只能通过**端口**自动连接
        //   allowNode / allowEdge 关掉：不允许连到元件外框、也不允许连到导线中段
        //   （悬空端只保留中断点跨页信号，见 allowBlank）。
        allowEdge: false,
        edgeAnchor: {
            name: 'closest'
        },
        allowNode: false,
        anchor: {
            name: 'orth'
        },

        // ★ 连接点落在"锚点"（端口中心 = 引线/直线端点）而不是默认 boundary
        //   （边界）—— 否则导线端点会被推到隐藏端口透明圆 (r=4.5/5) 的边缘，
        //   在中断点 / 端子 / T 节点 / 导线跳线等"端口即线端"的元件上形成可见断缝。
        connectionPoint: {
            name: 'anchor'
        },

    // 2. 允许中断点及尺寸标注悬空拖动
    //   ★ Round 11：allowBlank 从裸 true 收成"只有中断点能悬空收线"。
    //     用户报障「点击端口就会生成一条导线」。裸 true 的后果是：从**任意**端口
    //     拖出、在空白处松手都会留下一条没有端点的导线（单击端口同样留线，
    //     见下方 magnetThreshold 的说明）。EPLAN 语义里只有"中断点"表达
    //     "这根线去别的页继续"，才允许悬空；其余端口松手在空白处必须撤销。
    // ★★★ 2026-10-18（用户铁律）：**不允许任何导线悬空**。
    //   旧实现给中断点开了口子（"跨页信号可以悬空收线"），结果用户能从断点随手
    //   拉出一条没有终点的导线 —— 图面上就是一条断头线，属于废线。
    //   跨页语义由中断点符号本身表达，导线两端仍必须都落在真实端口上。
    allowBlank: () => false,

    // ★ Round 11：端口磁点必须**拖动超过 magnetThreshold px** 才开始连线。
    //   X6 默认 magnetThreshold:0 —— 含义是"mousedown 落在端口磁点上就立刻
    //   startConnectting()"，于是单击端口会先建一条边；松手时若目标还是空白
    //   （旧版 allowBlank:true）这条边就留在画布上 → 用户看到的
    //   「点击端口就生成一条导线」。阈值取 4px：手抖（≤3px）不成线，
    //   正常拖拽（>4px）手感无差。
    //   注意：这必须写在 graph 顶层 options.magnetThreshold，不是 connecting 里。

        validateMagnet({ cell, magnet }) {
            // 如果没有 magnet (比如吸附到了导线 Edge 或者元件几何轮廓)
            if (!magnet) {
                // 如果是导线本身作为连线目标，允许吸附！
                if (cell && cell.isEdge && cell.isEdge()) return true;
                // 如果当前正在拉尺寸标注，允许吸附！
                if (window.CURRENT_DRAW_TOOL === 'dimension') return true;
                return false;
            }

            // 安全防护：确保存在 getAttribute 方法
            if (typeof magnet.getAttribute === 'function') {
                return magnet.getAttribute("magnet") === "true";
            }
            return false;
        },

        validateConnection({ sourceCell, targetCell, sourceMagnet, targetMagnet, edge }) {
            // 情况 A：如果是尺寸标注线，完全放行吸附测距
            if (edge?.data?.isDimension || window.CURRENT_DRAW_TOOL === 'dimension') {
                return true;
            }

            // 情况 B：普通电气导线绝不允许自己连自己
            if (sourceCell === targetCell) return false;

            // ★★★ 铁律（运行时强制）：**端口不对齐就不允许连接**。
            //   两端端口必须在同一水平轴（y 相同）或同一垂直轴（x 相同）上；
            //   否则拖线时不亮高亮、松手也不成线 —— 从源头杜绝"斜线/绕行/L 形导线"，
            //   需要拐弯请在转折处放 T 节点 / 拐角 / 条线 / 十字接头 / 连接分线器。
            //   容差 0.75 图纸单位（与 applyWireIronRules 的判定一致）。
            //   ★ 适用范围仅**电气原理图**（2026-10-18 修正）：系统电缆连接图的两端是
            //     示意图符号（Sys_*），端口天然不对齐，电缆必须允许正交弯折 ——
            //     对齐闸门在系统图整体豁免（走线仍由 manhattan 路由器保证正交）。
            //     判据与 5.interactions.js 的 window.wireIronApplies() 同源。
            if (typeof window.wireIronApplies === "function" ? window.wireIronApplies() : (window.WIRE_IRON_RULES !== false && window.CURRENT_SHEET_KIND !== "system")) {
                if (sourceMagnet && targetMagnet) {
                    const sp0 = window.__eplanPortPos(sourceCell, sourceMagnet);
                    const tp0 = window.__eplanPortPos(targetCell, targetMagnet);
                    if (sp0 && tp0) {
                        const ddx = Math.abs(sp0.x - tp0.x), ddy = Math.abs(sp0.y - tp0.y);
                        if (ddx > 0.75 && ddy > 0.75) return false;
                    }
                }
            }

            // ★ 情况 B2：中断点方向约束（source/target 双侧生效，定义见上方 window.interruptionAxisOf）
            //   水平放置 → 只允许向左右拉出；垂直放置 → 只允许向上下拉出。
            //   远端点 = 对侧元件中心；悬空拖拽时 = 当前落点（edge 的 target/source point）。
            if (typeof window.interruptionAxisOf === "function" && typeof window.interruptionAxisCheck === "function") {
                // ★★★ 2026-10-17：轴向校验的"远端点"必须用**目标端口的真实坐标**，
                //   不能用元件中心。用中心时：PLC 模块 100×30、端口在左上角，中心偏
                //   右下 → 明明端口就在中断点正右方，dx/dy 却被中心算成"斜向"而判非法
                //   ⇒ 拖线时目标不高亮、吸不上；换个元件位置（中心变了）又能吸
                //   （用户报障"无法吸附时，移动几次元件后就可以"）。
                const portPosOf = window.__eplanPortPos;
                const srcAxis = window.interruptionAxisOf(sourceCell);
                if (srcAxis) {
                    let far = portPosOf(targetCell, targetMagnet);
                    try {
                        if (!far && targetCell) {
                            const p = targetCell.getPosition(); const s = targetCell.getSize();
                            far = { x: p.x + s.width / 2, y: p.y + s.height / 2 };
                        } else if (!far && edge?.getTargetPoint) {
                            far = edge.getTargetPoint();
                        }
                    } catch (e) { far = null; }
                    if (!window.interruptionAxisCheck(srcAxis, sourceCell, far)) return false;
                }

                const tgtAxis = window.interruptionAxisOf(targetCell);
                if (tgtAxis) {
                    // 同理：源端点用**源端口真实坐标**，不用源元件中心
                    let srcPt = portPosOf(sourceCell, sourceMagnet);
                    try {
                        if (!srcPt && sourceCell) {
                            const p = sourceCell.getPosition(); const s = sourceCell.getSize();
                            srcPt = { x: p.x + s.width / 2, y: p.y + s.height / 2 };
                        } else if (!srcPt && edge?.getSourcePoint) {
                            srcPt = edge.getSourcePoint();
                        }
                    } catch (e) { srcPt = null; }
                    if (!window.interruptionAxisCheck(tgtAxis, targetCell, srcPt)) return false;
                }
            }

            // 情况 C：释放到空白区域（没有 targetMagnet）—— 一律禁止悬空导线
            if (!targetMagnet) return false;

            // 情况 D：两端都是有效端口
            return true;
        },

        // 3. 普通电气导线创建逻辑
        createEdge() {
            const wireNumber = nextWireNumber();
            // ★ Round 12：走线锁定正交（manhattan + rounded）。
            //   旧的"自由折线"分支可画任意角度直线，是斜线导线的来源，已移除；
            //   方向变化由 T 节点 / 显式拐点表达（见 5.interactions.js 的
            //   materializeWireBendVertices —— 成线时把折角落成显式拐点）。
            return new X6.Shape.Edge({
                router: window.manhattanWireRouter(),
                connector: { name: "rounded", args: { radius: (window.WIRE_CORNER_RADIUS || 0.5) } },
                attrs: {
                    line: {
                        // ★ 默认导线色改为中性工程蓝，把 红/绿/黄/黑/黄绿 让给"电位配色"
                        //   （否则 L1 相的红线与未定义电位的红线完全无法区分）
                        stroke: window.WIRE_DEFAULT_STROKE,
                        strokeWidth: 0.5,
                        targetMarker: null,
                        sourceMarker: null
                    }
                },
                labels: wireLabel(wireNumber),
                data: { wireNumber: wireNumber }
            });
        }
    },
    // 4. 画布缩放范围
    scaling: {
        min: 0.01,
        max: 100,
    },
});


// ★ 网格步长（吸附精度）单一真源 —— 全工程只允许从这里取
//
//   历史坑：X6 的 `graph.getGridSize()` 与"画出来的格子大小"是**同一个数**
//   （Grid.update() 里 `width = grid.size * scale`，而 dragNode 吸附也用
//   `graph.getGridSize()`）。但旧代码在多处**硬编码 10**：
//     · toggleCanvasGrid()  / setGridType()  → 悄悄把 size 改成 / 固定在 10
//     · createJunctionDotAt / breakWireWithTNode / 粘贴对齐 / 格兰头沿边吸附
//       → 一律 `Math.round(v/10)*10`
//   于是"默认网格 5"的图纸上，元件按 5 移动、T 节点却落在 10 的倍数上，
//   看起来就是"网格大小和移动距离不匹配"。
//   现在统一走下面两个函数，改网格只改一个地方。

window.DEFAULT_GRID_SIZE = 5;
window.getGridStep = function () {
    try {
        const n = graph && typeof graph.getGridSize === "function" ? Number(graph.getGridSize()) : NaN;
        if (isFinite(n) && n > 0) return n;
    } catch (e) { /* 忽略 */ }
    return window.DEFAULT_GRID_SIZE;
};
// 把任意坐标吸附到当前网格步长的整数倍
window.snapToGridStep = function (v) {
    const s = window.getGridStep();
    return Math.round(Number(v) / s) * s;
};

// ★ 加宽导线的"可点/可双击"命中带
//   X6 默认给每条边渲染一条 stroke:transparent 的 wrap 命中路径，宽度只有 10
//   图形单位。系统图自动适配窗口后常缩到 40%~60%，屏幕上只剩 4~6px，
//   "双击电缆插 T 节点"就变得几乎点不中（用户反馈的直接观感）。
//   这里把命中带加宽到 16 个图形单位（视觉线宽完全不变，只扩大透明命中区）。
try {
    if (X6.Shape && X6.Shape.Edge && typeof X6.Shape.Edge.config === "function") {
        X6.Shape.Edge.config({ attrs: { wrap: { strokeWidth: 16 } } });
    }
} catch (e) {
    console.warn("加宽导线命中带失败:", e);
}

// -------------------------------------------------------------------------
// ★★★ `installSafeRoundedConnector` —— S 弯根治（用户报障"接入处不是直角"）
//
//  【现象】中断点自动连到 PLC 输入模块等场景，导线在接入处不是一个直角，
//          而是一条平滑的 S 弯（截图实证）。
//
//  【根因（bundle 源码实证）】x6 的 rounded 连接器对每个拐点 P 切一段贝塞尔：
//      · 入切点 F = P 沿来段退 min(radius, 来段半长)
//      · 出切点 M = P 沿去段退 min(radius, 去段半长)
//      · 弧 = C (1/3F+2/3P) (1/3M+2/3P) M
//    当**相邻两个拐点** P_i、P_{i+1} 的间距 < 2×radius（本工程 radius=4 → 8px）时，
//    P_i 的出切点与 P_{i+1} 的入切点在共享段上**相互越过**，两段圆弧按切线连续
//    拼成一条 8px 的平滑 S 曲线 —— 而不是两个独立的直角圆角。
//    密点来源：safe router 的候选点是障碍边界（含 CLR=6 外扩），与出体点
//    （M=10）很容易落到 8px 内；manhattan 成功路径、迁移脚本同样可能产出。
//
//  【修法】在连接器层加防融合守卫（覆盖**所有**产线路径，不只是 safe router）：
//    逐拐点算入/出切距；若相邻两拐点的切距之和 ≥ 共享段长（相交或相接），
//    把**两个拐点都改成直角**（切距 0，折线直穿拐点）。单拐点/段长充足时
//    行为与 x6 原版完全一致（同公式同序列化格式）。
//
//  【为什么必须整表替换】工程 8 处 `connector:{name:"rounded"}`（createEdge /
//    placement / systemdef / bridge / 连线默认值）外加存盘 JSON 里加载回来的边，
//    全部走注册表同一个入口；只改创建点漏得掉加载路径。
// -------------------------------------------------------------------------
window.__eplanInstallSafeRoundedConnector = function () {
    const registry = (typeof X6 !== "undefined") && X6.connectorRegistry;
    if (!registry || typeof registry.get !== "function" || typeof registry.register !== "function") {
        return false;
    }
    const base = registry.get("rounded");
    if (typeof base !== "function") return false;
    if (base.__eplanSafeRounded) return true;   // 幂等

    const dist = function (a, b) {
        return Math.sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y));
    };
    const r2 = function (v) { return Math.round(v * 100) / 100; };

    const safe = function (sourcePoint, targetPoint, routePoints, options) {
        const opts = options || {};
        const radius = opts.radius || 10;
        const verts = Array.isArray(routePoints) ? routePoints : [];
        const pts = [sourcePoint].concat(verts, [targetPoint]);
        const n = pts.length;

        // 1) 每个拐点（仅 routePoints，与 x6 原版一致：两端锚点不圆角）的入/出切距
        const cutIn = new Array(n).fill(0);
        const cutOut = new Array(n).fill(0);
        for (let i = 1; i < n - 1; i++) {
            cutIn[i] = Math.min(radius, dist(pts[i - 1], pts[i]) / 2);
            cutOut[i] = Math.min(radius, dist(pts[i], pts[i + 1]) / 2);
        }
        // 2) 防融合：相邻拐点切距和 ≥ 共享段长 → 两个拐点都改直角。
        //    取 ≥ 而非 >：切点恰好相接时两段圆弧仍按切线连续拼成 S，一样要治。
        //    ★ 四个切距全清零（不是只清相撞的两侧）：半个圆角看起来仍像"没走成的
        //      直角"，用户要的是接入处**两个齐全的 90°**（截图实证诉求）。
        //    只减不增，从左到右扫一遍不会漏（后面的判定只受已清零影响而更宽松）。
        for (let i = 1; i < n - 2; i++) {
            if (cutOut[i] + cutIn[i + 1] >= dist(pts[i], pts[i + 1])) {
                cutIn[i] = 0; cutOut[i] = 0;
                cutIn[i + 1] = 0; cutOut[i + 1] = 0;
            }
        }
        // 3) 与 x6 rounded 同公式序列化（切距 0 的拐点直穿成直角，不出贝塞尔）
        let d = "M " + sourcePoint.x + " " + sourcePoint.y;
        for (let i = 1; i < n - 1; i++) {
            const P = pts[i], U = pts[i - 1], D = pts[i + 1];
            const ci = cutIn[i], co = cutOut[i];
            if (ci <= 0 && co <= 0) {
                d += " L " + P.x + " " + P.y;
                continue;
            }
            const dU = dist(U, P) || 1, dD = dist(P, D) || 1;
            const F = { x: P.x + (U.x - P.x) * (ci / dU), y: P.y + (U.y - P.y) * (ci / dU) };
            const M = { x: P.x + (D.x - P.x) * (co / dD), y: P.y + (D.y - P.y) * (co / dD) };
            const b = { x: (F.x + 2 * P.x) / 3, y: (F.y + 2 * P.y) / 3 };
            const y = { x: (M.x + 2 * P.x) / 3, y: (M.y + 2 * P.y) / 3 };
            d += " L " + r2(F.x) + " " + r2(F.y) +
                 " C " + r2(b.x) + " " + r2(b.y) + " " + r2(y.x) + " " + r2(y.y) +
                 " " + r2(M.x) + " " + r2(M.y);
        }
        d += " L " + targetPoint.x + " " + targetPoint.y;
        // findPath 对字符串返回值会走 Vo.parse（实测 bundle：typeof a==="string" → parse）
        return d;
    };
    safe.__eplanSafeRounded = true;
    registry.register("rounded", safe, true);
    return true;
};
window.__eplanInstallSafeRoundedConnector();

// 2. 启用3.x 插件
graph.use(
    new X6.Selection({
        enabled: true,
        multiple: true,
        rubberband: true, // 开启橡皮筋框选
        rubberNode: true, // 允许框选节点
        rubberEdge: true, // 允许框选连线
        modifiers: null,  // 设为 null，左键在空白处直接拖动即可框选，不需要按 Shift/Ctrl
        showNodeSelectionBox: true, // 选中节点显示高亮框
        // ★ 连线不再画"包围盒高亮框"。
        //   需求：选中导线时不要围出一个矩形（矩形是轴线包围盒，与导线实际走向无关，
        //   拐点多的导线会被框成一个和走向毫不相干的大方块，极易误判为导线形状）。
        //   连线的"已选中"反馈改由走线手柄承担：拐点圆点(x6-edge-tool-vertices) +
        //   线段方块(x6-edge-tool-segments)，外加 .x6-edge-selected 类。
        showEdgeSelectionBox: false,
        eventTypes: ["leftMouseDown"],
        filter(cell) {
            // 框选时绝不选图框
            if (cell.isNode() && cell.data?.isFrame) return false;
            // 板件（安装板 / 前面板 / 导轨 / 线槽）也不参与框选：
            // 否则在底板上拖框选元件时会把整块 800×600 的底板一起选中并拖走
            // —— 板件改为"点边框"或"Alt + 单击内部"单独选中（见 5.interactions.js）
            if (cell.isNode() && typeof window.isBackgroundSymbol === "function" && window.isBackgroundSymbol(cell)) {
                return false;
            }
            return true;
        }
    }),
);

// ★★ 拖动元件时同步连接导线的显式顶点（用户报障"拖了一下元件，导线扭曲"）
//
//   现象：未选中元件直接拖动（绝大多数用户的操作），连接的导线顶点**不跟随**，
//         导线从新端口位置画出、旧顶点留在原地 —— 路由器（__eplanSafeRouter
//         现在必须过顶点）把路径硬拉过旧顶点 ⇒ 阶梯状扭曲。
//
//   根因（x6.min.js bundle 实证，不可改 bundle，只能应用层补）：
//     Selection 内部实现 Wb.onNodePositionChanged 的门闸是
//       l = (showNodeSelectionBox !== true || pointerEvents==="none")
//           && !translating && !selection
//     本工程 Selection 配了 showNodeSelectionBox:true ⇒ 第一项恒 false
//     ⇒ l 恒 false ⇒ **单节点拖动（NodeMoving 通道）永远不调 translateSelectedNodes**。
//     X6 的原意是"选中框可交互时，拖动会走 selection translating 通道（mousedown
//     先命中 .x6-widget-selection-box），那里会平移带顶点的边"——但那只在
//     **先点选中再拖**时成立；未选中直拖命中节点本体，走 NodeMoving，顶点掉队。
//
//   判据（只补 NodeMoving 单拖，绝不与 selection translating 双轨重复）：
//     · options.ui 且 options.translateBy === node.id —— NodeMoving 的拖动标记；
//     · options.selection 不存在 —— selection translating 通道（Wb）已平移过，
//       再补一次就是双倍位移。
//     · 只平移「有显式顶点」的连接边：无顶点边靠端口天然跟随，不需要动。
// ★★★ 吸附半径必须是「屏幕恒定容差」（2026-10-17 用户报障：自动吸附时好时坏、
//   缩放/距离影响吸附、移动一下元件又好了）
//   bundle 实证 snapArrowhead：
//     const radius = connecting.snap.radius;
//     views = renderer.findViewsInArea({x:x-radius, ...})     // x,y 是**局部坐标**
//     distance(pointer, magnetBBoxCenter) 也是**局部单位**
//     if (u < radius && validateConnection(...)) → 吸附 + magnetAdsorbed 红圈
//   ⇒ 屏幕上的吸附容差 = radius × zoom。原来写死 20：
//       zoom 0.35 → 只有 7 屏幕像素（几乎吸不上，像是"没反应"）
//       zoom 3    → 60 屏幕像素（离很远就乱吸）
//     这就是"缩放/距离影响吸附"的机制，也是"时好时坏"的主因。
//   修法：按当前缩放换算，保持 ~22 屏幕像素；缩放过猛时夹在 [8,80] 局部单位。
window.SNAP_SCREEN_PX = 22;
window.syncWireSnapRadius = function () {
    try {
        if (!graph || !graph.options || !graph.options.connecting) return;
        const z = (typeof graph.zoom === "function" ? Number(graph.zoom()) : 1) || 1;
        const r = Math.max(8, Math.min(80, window.SNAP_SCREEN_PX / z));
        graph.options.connecting.snap = { radius: r, anchor: "center" };
    } catch (e) { /* 忽略 */ }
};
window.syncWireSnapRadius();
// 缩放 / 平移 / 每次按下鼠标前都同步一次 —— 不依赖具体事件名，绝对拿得到当前 zoom
graph.on("scale", window.syncWireSnapRadius);
graph.on("translate", window.syncWireSnapRadius);
document.addEventListener("mousedown", window.syncWireSnapRadius, true);
window.addEventListener("resize", window.syncWireSnapRadius);

graph.on("node:change:position", ({ node, options }) => {
    if (!options || !options.ui) return;
    if (options.translateBy !== node.id) return;      // 只处理"本节点是被拖主角"
    if (options.selection) return;                    // selection translating 已处理
    let prev = null;
    try { prev = node.previous("position"); } catch (e) { return; }
    if (!prev) return;
    const cur = node.getPosition();
    const dx = cur.x - prev.x, dy = cur.y - prev.y;
    if (!dx && !dy) return;
    let edges = [];
    try { edges = graph.getConnectedEdges(node); } catch (e) { return; }
    edges.forEach(function (edge) {
        try {
            if (!edge.getVertices || !edge.getVertices().length) return;   // 无顶点：端口自然跟随
            // ★★★ 2026-10-17（用户报障"拖动元件导线还是乱飞"）：
            //   旧行为：把连到本节点的导线**所有顶点整体平移** (dx,dy)。
            //   但顶点里绝大多数是 `materializeWireBendVertices` 自动固化的**软拐点**
            //   （只对当时的几何成立）。一端平移、另一端不动时，这些旧拐点会被整体
            //   拖走 → 导线被拽成大回环/阶梯，看起来就是"乱飞"。
            //   新行为：
            //     · 只有用户**亲手拖过/插过**的硬拐点（`_hardVertices`）才跟着平移；
            //     · 软拐点直接清空，交给路由器按新几何重排（清空后是纯动态走线，
            //       渲染出来的折角会在下一拍由 materialize 重新固化为软拐点）。
            const d = (edge.getData && edge.getData()) || {};
            if (d._hardVertices === true) {
                edge.translate(dx, dy, { ui: true, translateBy: node.id });
            } else if (d._autoBends !== false) {
                edge.setVertices([], { ui: true });
            }
        } catch (e) { /* 单边异常不影响其它边 */ }
    });
});

// ★ Selection 插件兼容层（务必保留）
//   本版 X6 的 Selection 实例**只有 clean() / reset()，没有 cleanSelection()**。
//   而工程里 5.interactions.js / 7.bridge.js / 12.rightmenu.js / 13.systemdef.js
//   等处一律写成 `if (sel && sel.cleanSelection) sel.cleanSelection();` —— 判断恒为
//   false，于是"先清空选区再选中/再导出/再删除"全部**静默失效**：
//     · 右键元件旋转   → 旧选区残留，可能连带旋转多个元件
//     · 导出 SVG/PNG   → 蓝框被一起导出
//     · 自动连电缆/放标记 → 新对象是被"追加"到旧选区，而不是唯一选中
//   这里补一个同名别名，让既有调用真正生效（幂等，不影响外部 API）。
(function ensureSelectionCleanAlias() {
    const sel = graph.getPlugin && graph.getPlugin("selection");
    if (!sel) return;
    if (typeof sel.cleanSelection !== "function" && typeof sel.clean === "function") {
        sel.cleanSelection = function (opts) { return this.clean(opts); };
    }
})();

// ★★ 框选命中精确化：导线不再按"包围盒矩形"命中
//   现象：在导线**旁边**（尤其 L 形 / ㄈ 形导线的"空角落"里）拖框选，导线照样被选中，
//         看起来就像导线外面套了一个看不见的矩形阴影。
//   真因：X6 Selection 插件框选连线时走的是 Model.getEdgesInArea()，而 x6.min.js 里
//         它的实现是 `edge.getBBox()` + isIntersectWithRect —— 拿的是导线的**轴对齐包围盒**
//         （一个和走向毫无关系的矩形）：L 形导线的包围盒有一大片空区，框选那片空区也会命中。
//         ★ 更糟的是：对导线而言 X6 的 getBBox() 只按「源点 / 终点 / 拐点」算，
//           **不含 manhattan 路由生成的绕行段**（实测真实路径会跑到 cell 包围盒外面），
//           所以它连"超集"都不是，既会误命中空角落，也会漏掉真实走线经过的地方。
//   修法：对每条导线沿**真实渲染路径**采样（line / wrap 两个 selector 共用同一份 d），
//         逐点 + 逐微小线段与框做相交判定；采样步长 ≤4 个世界单位，
//         误差远小于原来几百像素的包围盒。标签（电缆定义）归属该导线，一并算命中。
//   注：X6 已经关掉了"连线选中框"（showEdgeSelectionBox:false），
//       所以这里修的是**命中判定**，不是删某个 DOM 元素。
(function installPreciseEdgeRubberband() {
    const model = graph.model;
    if (!model || typeof model.getEdgesInArea !== "function") return;

    const originGetEdgesInArea = model.getEdgesInArea.bind(model);

    // 兼容两种调用姿势：getEdgesInArea(x,y,w,h,opts) / getEdgesInArea(rect,opts)
    function toRect(t, e, n, i) {
        if (typeof t === "number") return { x: t, y: e, width: n || 0, height: i || 0 };
        if (t && typeof t.x === "number" && typeof t.y === "number") {
            return { x: t.x, y: t.y, width: t.width || 0, height: t.height || 0 };
        }
        return null;
    }

    function overlaps(bb, r) {
        return !(bb.x > r.x + r.width || bb.x + bb.width < r.x ||
            bb.y > r.y + r.height || bb.y + bb.height < r.y);
    }

    function contains(bb, r) {
        return bb.x >= r.x && bb.y >= r.y &&
            bb.x + bb.width <= r.x + r.width && bb.y + bb.height <= r.y + r.height;
    }

    function viewOf(edge) {
        try {
            return graph.renderer && typeof graph.renderer.findViewByCell === "function"
                ? graph.renderer.findViewByCell(edge)
                : null;
        } catch (err) {
            return null;
        }
    }

    // 拿不到渲染视图 / 路径时的兜底：与原实现一致（包围盒）
    function bboxHitsRect(edge, r, strict) {
        let bb = null;
        try { bb = edge.getBBox(); } catch (err) { bb = null; }
        if (!bb) return false;
        return strict ? contains(bb, r) : overlaps(bb, r);
    }

    // 导线真实走线是否与框相交；strict = 要求整条线都落在框内
    function edgeHitsRect(edge, r, strict) {
        const view = viewOf(edge);
        const path = view && view.container ? view.container.querySelector("path") : null;
        if (!view || !path || typeof path.getTotalLength !== "function" ||
            typeof path.getPointAtLength !== "function") {
            return bboxHitsRect(edge, r, strict);
        }

        // ★ 保守粗筛：整个视图容器的 bbox 才是真实渲染几何的**超集**（含端子、标签）。
        //   只用来快速排除明显不相关的导线，绝不作为命中结论。
        //   （切记别用 edge.getBBox() 粗筛 —— 见文件头注释：它比真实路径还小。）
        let cb = null;
        try { cb = view.container.getBBox(); } catch (err) { cb = null; }
        if (cb && !overlaps(cb, r)) return false;

        let len = 0;
        try { len = path.getTotalLength(); } catch (err) { len = 0; }
        if (!(len > 0)) return bboxHitsRect(edge, r, strict);

        const right = r.x + r.width;
        const bottom = r.y + r.height;
        const segs = Math.max(8, Math.min(400, Math.ceil(len / 4)));
        let allIn = true;
        let hit = false;
        let prev = null;

        for (let k = 0; k <= segs; k += 1) {
            let pt = null;
            try { pt = path.getPointAtLength((len * k) / segs); } catch (err) { pt = null; }
            if (!pt) continue;

            if (pt.x < r.x || pt.x > right || pt.y < r.y || pt.y > bottom) allIn = false;

            if (prev) {
                // 相邻采样点构成的极短线段：包围盒与框相交即认为"穿过框"
                // （步长 ≤4，所以用包围盒代替精确线段-矩形求交，误差可忽略）
                if (Math.min(prev.x, pt.x) <= right && Math.max(prev.x, pt.x) >= r.x &&
                    Math.min(prev.y, pt.y) <= bottom && Math.max(prev.y, pt.y) >= r.y) {
                    hit = true;
                }
            }
            prev = pt;
        }

        // 电缆定义等标签挂在导线上：框到标签同样算框到导线（避免"标签选不中"的回归）
        if (!hit && !strict) {
            const lg = view.container.querySelector(".x6-edge-labels");
            if (lg) {
                let lb = null;
                try { lb = lg.getBBox(); } catch (err) { lb = null; }
                if (lb && overlaps(lb, r)) hit = true;
            }
        }

        return strict ? allIn : hit;
    }

    model.getEdgesInArea = function (t, e, n, i, s) {
        const opts = typeof t === "number" ? s : e;
        const strict = !!(opts && opts.strict);
        const rect = toRect(t, e, n, i);
        if (!rect) return originGetEdgesInArea(t, e, n, i, s);
        return this.getEdges().filter((edge) => edgeHitsRect(edge, rect, strict));
    };

    window.__preciseEdgeRubberband = {
        installed: true,
        edgeHitsRect: edgeHitsRect,
        toRect: toRect,
    };
    console.log("[框选] 已启用导线精确命中（按真实走线路径，不再用包围盒）");
})();
graph.use(
    new X6.Snapline({
        enabled: true,
    }),
);
graph.use(
    new X6.Clipboard({
        enabled: true,
    }),
);
graph.use(
    new X6.History({
        enabled: true,
        // ★ 核心规则 1：忽略临时辅助图元！
        // 汇合小圆点 (junction-dot) 或临时测距标注线绝不压入撤销栈！
        beforeAddCommand(event, args) {
            const cell = args.cell;
            if (cell) {
                // 忽略临时汇合点
                if (cell.shape === 'junction-dot') return false;
                // 忽略图框移动 (图框是锁定的)
                if (cell.data?.isFrame) return false;
                // ★ 忽略待放置幽灵预览的一切操作（落定时不走幽灵，重新创建正式节点）
                if (cell.data?.__ghost) return false;
                // ★ 幽灵自动连线预览边也不进撤销栈（落定转正、取消即清，属瞬态视觉）
                if (cell.data?.__previewEdge) return false;
            }
            // ★ 幽灵创建瞬间 data 尚未打标，用全局标志兜底拦截
            if (window.__ghostSpawning) return false;
            return true;
        },
        // 允许聚合连线微调操作
        stackSize: 50 // 最大支持 50 步撤销
    })
);
graph.use(
    new X6.Transform({
        resizing: {
            // ★ X6 Transform 会把边中点缩放手柄铺在节点包围盒四边中点；
            //   电气符号端口常正好位于这些位置（如 QF 的 1/2 端口），选中后
            //   手柄会盖住 magnet=true 的 SVG 圆，鼠标事件被手柄截获，导线无法
            //   从已选元件端口拖出/接入。电气符号尺寸由 setComponentSize / 缩放命令
            //   调整；Transform 的拖拽缩放仅留给无电气端口的几何图元。
            enabled: (node) => {
                if (node && node.shape === "electrical-symbol" &&
                    typeof node.getPorts === "function" && node.getPorts().length > 0) {
                    return false;
                }
                return true;
            },
            // 取消 300px 上限（大图框/大型元件会被截断）；
            // ★ 非等比缩放：矩形/椭圆等图元要求"直接拉出单条边"，锁比例会让拖边失效。
            //   圆的等比性由 6.junctions.js 的 node:change:size 适配器保证（强制方形）。
            preserveAspectRatio: false,
            minWidth: 10,
            minHeight: 10,
        },
        rotating: {
            enabled: true,
            grid: 90,
        },
    }),
)
graph.use(new X6.Export());


//  元件视觉变换引擎 (整体缩放 / 整体镜像 / 文字恒正) 
//
// 旧实现的三个致命缺陷：
//   1. 直接把 transform 写在 view.container 上 —— 那是 X6 用来摆放节点的矩阵，
//      覆盖它会让元件跳回原点，且下一次 updateTransform 就被冲掉；
//   2. 缩放只对 body 生效，CAD 导入元件根本没有 body 选择器 → 什么都不缩放；
//   3. 镜像只改 body/transform → 看上去"只有端口标签被镜像"。
//
// 新实现：把整个 markup 包进一个统一容器 <g data-selector="contentGroup">，
// 所有整体缩放/镜像只作用在这个容器上，端口层独立计算，文字单独反向补偿。


// 把任意 markup 数组包装进 contentGroup（幂等）
function wrapMarkupWithContentGroup(markup) {
    if (!Array.isArray(markup) || markup.length === 0) return markup;
    if (markup.length === 1 && markup[0] && markup[0].selector === "contentGroup") {
        return markup;
    }
    let body;
    try {
        body = JSON.parse(JSON.stringify(markup));
    } catch (e) {
        body = markup;
    }
    return [{ tagName: "g", selector: "contentGroup", children: body }];
}
window.wrapMarkupWithContentGroup = wrapMarkupWithContentGroup;


//  工程项目「表格符号」注册表（EPLAN 表单 *.f26）
//
//   这是前端唯一真源：符号定义（15.table.js 的 SYMBOL_DEFS.Table_*）、
//   图框/通用符号白名单（5.interactions.js）、符号库排除表（11.shortcuts.js）
//   与 C# 目录（ElectricalCatalog.TableForms）全部以本表为准。
//
//   ★ 必须挂在本文件（最早加载、所有探针页都含它），否则后加载的消费端拿不到。
window.ELECTRICAL_TABLE_FORMS = [
    { symbolType: "Table_Cover",                 id: "F26_001",     file: "F26_001.f26",     name: "封面" },
    { symbolType: "Table_MaterialSpec",          id: "F26_006",     file: "F26_006.f26",     name: "材料规格" },
    { symbolType: "Table_DrawingDirectory",      id: "F06_001",     file: "F06_001.f26",     name: "图纸目录" },
    { symbolType: "Table_StructureOverview",     id: "F24_001",     file: "F24_001.f26",     name: "结构标识符总览" },
    { symbolType: "Table_PartSummary",           id: "F02_001",     file: "F02_001.f26",     name: "部件汇总表" },
    { symbolType: "Table_CableOverview",         id: "F10_003",     file: "F10_003.f26",     name: "电缆总览" },
    { symbolType: "Table_CableDiagram",          id: "F09_002",     file: "F09_002.f26",     name: "电缆图表" },
    { symbolType: "Table_TerminalStripOverview", id: "F14_001",     file: "F14_001.f26",     name: "端子排总览" },
    { symbolType: "Table_TerminalDiagram",       id: "F13_001",     file: "F13_001.f26",     name: "端子图表" }
];

// 表格表单 SymbolType 表（图框类，三图通用）
window.__TABLE_FORM_SYMBOL_TYPES = (function () {
    var map = {};
    window.ELECTRICAL_TABLE_FORMS.forEach(function (f) { map[f.symbolType] = 1; });
    return map;
})();

window.__isTableFormSymbolType = function (type) {
    return !!window.__TABLE_FORM_SYMBOL_TYPES[String(type || "")];
};


// 惰性补齐：给所有符号定义补上 symbolType 字段
//   符号库分散在 2.symboldef.js / 3.graphdef.js / 8.Terminal.js / 9.plc.js，
//   但 buildPortsConfig / 端口分组 / 背景层判定等大量逻辑都依赖 def.symbolType，
//   而各 SYMBOL_DEFS 条目从未写入该字段 → 所有 def.symbolType 判定恒为 false。
//   这里在首次使用时统一补齐（幂等，可重复调用）。

window._symbolTypesStamped = false;
window.stampSymbolTypes = function () {
    try {
        if (typeof SYMBOL_DEFS !== "undefined" && SYMBOL_DEFS) {
            Object.keys(SYMBOL_DEFS).forEach(function (key) {
                const def = SYMBOL_DEFS[key];
                if (def && typeof def === "object" && !def.symbolType) {
                    def.symbolType = key;
                }
            });
        }
    } catch (e) { /* 忽略 */ }
    window._symbolTypesStamped = true;
};

// 拦截所有节点创建入口，保证图元一定带 contentGroup
(function patchAddCellsForContentGroup() {
    const ensure = (cell) => {
        if (!cell) return cell;
        if (cell.isNode && cell.isNode()) {
            const mk = cell.getMarkup ? cell.getMarkup() : null;
            if (mk && mk.length) cell.setMarkup(wrapMarkupWithContentGroup(mk));
        }
        return cell;
    };

    const wrapAdd = (fn) =>
        function (arg, ...rest) {
            if (Array.isArray(arg)) {
                arg = arg.map(ensure);
            } else if (arg && typeof arg === "object" && !arg.isNode) {
                // 通过配置对象创建：把 markup 包进 contentGroup
                // 注意不能用 arg.shape 判断（很多调用省略 shape），用是否有 markup 判断即可
                const looksLikeEdge = arg.shape === "edge" || arg.shape === "dimension-edge" ||
                    (arg.source !== undefined && arg.target !== undefined);
                if (!looksLikeEdge && Array.isArray(arg.markup) && arg.markup.length) {
                    arg = Object.assign({}, arg, {
                        markup: wrapMarkupWithContentGroup(arg.markup),
                    });
                }
            } else {
                ensure(arg);
            }
            return fn.call(graph, arg, ...rest);
        };

    graph.addNode = wrapAdd(graph.addNode);
    graph.addCells = wrapAdd(graph.addCells);
})();

// graph.fromJSON() 直接写模型、不经过 addNode / addCells，
// 所以凡是"加载图纸 / 恢复会话缓存 / 撤销重做"进来的节点都会缺少 contentGroup，
// 导致整体缩放、镜像、旋转对它们不生效。这里在数据入口统一补齐。
(function patchFromJSONForContentGroup() {
    if (typeof graph.fromJSON !== "function") return;

    const ensureCellJson = (c) => {
        if (!c || typeof c !== "object") return c;
        if (!c.shape || c.shape === "edge" || c.shape === "dimension-edge") return c;
        if (!Array.isArray(c.markup) || c.markup.length === 0) return c;

        if (typeof c.setMarkup === "function") {
            // 传入的是真正的 Cell 实例：走模型 API 才能触发重绘
            const cur = c.getMarkup ? c.getMarkup() : null;
            if (!cur || cur.length !== 1 || !cur[0] || cur[0].selector !== "contentGroup") {
                c.setMarkup(wrapMarkupWithContentGroup(c.markup));
            }
            return c;
        }

        // 传入的是普通 JSON 对象
        if (c.markup.length === 1 && c.markup[0] && c.markup[0].selector === "contentGroup") {
            return c;
        }
        c.markup = wrapMarkupWithContentGroup(c.markup);
        return c;
    };

    const originalFromJSON = graph.fromJSON;
    graph.fromJSON = function (data, ...rest) {
        try {
            if (data && Array.isArray(data.cells)) {
                data.cells.forEach(ensureCellJson);
            } else if (Array.isArray(data)) {
                data.forEach(ensureCellJson);
            }
        } catch (e) { /* 补齐失败不阻断加载 */ }

        // 批量加载期间冻结自动层级分配，保证序列化中保存的元件层级被完整还原
        const prevSuppress = window._suppressLayerAutoAssign;
        window._suppressLayerAutoAssign = true;
        try {
            return originalFromJSON.call(graph, data, ...rest);
        } finally {
            window._suppressLayerAutoAssign = prevSuppress;
            // ★ 批量加载进来的注释图元（电缆定义线 / 电位定义点 / 设备连接点）
            //   也要进"不参与导线避障"排除表，否则图纸一打开导线就被它们推开。
            try {
                if (typeof window.refreshEplanObstacleExclusions === "function") {
                    window.refreshEplanObstacleExclusions();
                }
            } catch (e) { /* 排除表同步失败不阻断加载 */ }

            // ★★ 2026-10-28 修「中断点有 2 个圆圈疑似端口」：
            //   fromJSON 直接写模型、**不触发 node:added**，所以 __ensureHitBox 里那段
            //   "给 Corner/TNode/PDP/母线/中断点打 no-port-dot" 的逻辑在加载已有图纸时
            //   从来没跑过 —— 只有新放置的元件才有类。于是打开旧图纸，中断点（10×10，
            //   两端各一个端口吸附点）的两个圆点被电位色一染，就成了两个显眼的圈。
            //   这里在加载完成后统一补一遍（等一帧，确保 view 已渲染、findViewByCell 拿得到）。
            try {
                const ensureAll = function () {
                    try {
                        (graph.getNodes() || []).forEach(function (n) {
                            if (typeof window.__ensureHitBox === "function") window.__ensureHitBox(n);
                        });
                    } catch (e2) { }
                };
                if (typeof window.requestAnimationFrame === "function") {
                    window.requestAnimationFrame(function () { window.setTimeout(ensureAll, 0); });
                } else {
                    window.setTimeout(ensureAll, 0);
                }
            } catch (e) { /* 补打失败不阻断加载 */ }
        }
    };
})();

// 背景层元件（底板 / 导轨 / 线槽）—— 永远沉底且不拦截鼠标
window.BACKGROUND_SYMBOL_TYPES = {
    Panel_Backplate: true,
    Panel_Backplate_600: true,
    Panel_DinRail: true,
    Panel_DinRail_V: true,
    Panel_CableDuct: true,
    Panel_Door: true,
};

// ★ 需求：安装板 / 前面板可设置尺寸。
//   这两类大板件必须能被点选（否则属性面板里改不了宽高），
//   所以它们不套用 pointer-events:none；导轨/线槽仍保持完全穿透，
//   避免小截面件抢鼠标。板件的端口依旧禁止吸附，防止误连。
window.BACKGROUND_SELECTABLE_TYPES = {
    Panel_Backplate: true,
    Panel_Backplate_600: true,
    Panel_Door: true,
    // ★ 需求：导轨 / 线槽可选中移动 —— 与板件同样走"描边可点"模式
    //   （x6-bg-selectable：pointer-events:stroke + Alt+单击内部兜底），
    //   本体细长条，只有描边可点不会遮挡元件操作。
    Panel_DinRail: true,
    Panel_DinRail_V: true,
    Panel_CableDuct: true,
};

// ★ 导轨 / 线槽进一步升级为"整体可点"（x6-bg-body-click）：
//   点条身任意位置都能选中并拖动，不用瞄准描边。
window.BACKGROUND_BODY_SELECTABLE_TYPES = {
    Panel_DinRail: true,
    Panel_DinRail_V: true,
    Panel_CableDuct: true,
};

function isBackgroundSelectable(cell) {
    if (!cell) return false;
    const data = (cell.getData && cell.getData()) || cell.data || {};
    return !!window.BACKGROUND_SELECTABLE_TYPES[data.symbolType];
}
window.isBackgroundSelectable = isBackgroundSelectable;

function isBackgroundSymbol(cell) {
    if (!cell) return false;
    const data = (cell.getData && cell.getData()) || cell.data || {};
    if (data.isFrame) return false;
    if (data.isBackgroundLayer) return true;
    return !!window.BACKGROUND_SYMBOL_TYPES[data.symbolType];
}
window.isBackgroundSymbol = isBackgroundSymbol;

// ★ X6 的 addClass / removeClass 只存在于"视图"（CellView，操作 DOM 容器），
//   Edge/Node 模型上没有这两个方法 —— 模型误用必抛
//   "edge.removeClass is not a function"。
//   所有"给 cell 挂 CSS 类"的需求统一走这里（类挂在视图容器上，
//   与 .x6-edge.wire-potential-dark / .cell-error rect 等后代选择器配套）。
window.setCellViewClass = function (cell, className, on) {
    if (!cell || !className) return;
    try {
        const view = (typeof graph !== "undefined" && graph.findViewByCell)
            ? graph.findViewByCell(cell)
            : null;
        if (!view || typeof view.addClass !== "function") return; // 视图未挂载
        if (on) view.addClass(className);
        else view.removeClass(className);
    } catch (e) { /* 视图异常不阻断业务 */ }
};

// 缩放数据模型的版本号。旧图纸（1）由 setComponentSize 只动外框、不缩放内部图元，
// 会被下面的 ensureNodeBaseData 自动修正为 2。
window.SCALE_MODEL_VERSION = 2;

// 哪些图元**不能**套用"内容整体缩放"：
//   · ignoreContentScale 标记的自适应图元（文本框 rect 用 refWidth/refHeight:100%
//     跟随外框，再叠一层 scale 会变成双重缩放）；
//   · 手绘几何图元（矩形/圆等，body 同样用 refWidth/refHeight/refPoints 自适应外框）；
//   · 图框（尺寸由纸张决定，不允许缩放）。
function isContentScalable(cell) {
    if (!cell) return false;
    const data = (cell.getData && cell.getData()) || cell.data || {};
    if (data.isFrame) return false;
    if (data.isGeometricPrimitive) return false;
    // ★ 系统符号（控制箱等矩形箱体）内容永不缩放：改尺寸 = 直接在宽/高上做加减
    //   （2026-10-23 用户要求：缩放矩阵会累积误差、多箱尺寸不一致；几何直接跟随 cell size，
    //     见 applyNodeVisualTransform 的系统符号几何校准）
    if (data.symbolType && /^Sys_/.test(data.symbolType)) return false;
    const def = SYMBOL_DEFS[data.symbolType];
    if (def && def.ignoreContentScale) return false;
    return true;
}
window.isContentScalable = isContentScalable;


// ★ 统一缩放模型（本文件是唯一权威定义，改动时请同步 5.interactions.js）
//
//   baseWidth / baseHeight = 符号"当前朝向下的固有尺寸"（markup 自己的坐标系），
//                            只在基准化（normalizeComponentScale）或旧数据修复时改写；
//   scaleX / scaleY        = 从基准到当前外框的缩放倍数，**同时**作用于
//                            contentGroup（整幅图形）与每个端口的坐标；
//   外框尺寸恒等于 (baseWidth × scaleX, baseHeight × scaleY)。
//
//   由此得到两个必要性质（也是本次修复的要害）：
//     · 内部图元的间距（例：3P 断路器三相触点 20/60/100、安装板四角安装孔 20/780）
//       随缩放**等比同步**变化 —— 不会出现"外框变了、里面还是原样"的脱节；
//     · "按倍数缩放"与"直接改宽高"走的是同一套数学，可反复叠加而不产生二次变形。

function ensureNodeBaseData(cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return;
    const data = cell.getData() || {};
    const def = SYMBOL_DEFS[data.symbolType];
    const size = cell.getSize();
    const scalable = isContentScalable(cell);
    let changed = false;

    // ---- 1. 旧图纸修复：只动过外框、内部图元没缩放的脏状态 ----
    //      判定依据是 scaleModel 版本号，正常路径永远不会误伤。
    const legacy = Number(data.scaleModel) !== window.SCALE_MODEL_VERSION;
    let baseWidth = Number(data.baseWidth);
    let baseHeight = Number(data.baseHeight);
    let scaleX = Number(data.scaleX);
    let scaleY = Number(data.scaleY);

    if (legacy) {
        const natW = (def && def.width > 0) ? def.width : (baseWidth > 0 ? baseWidth : size.width);
        const natH = (def && def.height > 0) ? def.height : (baseHeight > 0 ? baseHeight : size.height);
        baseWidth = natW;
        baseHeight = natH;
        // 外框 / 基准 反推真实缩放，把历史误差一次性归位
        scaleX = natW > 0 ? size.width / natW : 1;
        scaleY = natH > 0 ? size.height / natH : 1;
        changed = true;
    } else {
        if (!(baseWidth > 0)) { baseWidth = size.width; changed = true; }
        if (!(baseHeight > 0)) { baseHeight = size.height; changed = true; }
        if (!isFinite(scaleX) || scaleX <= 0) {
            const legacyScale = Number(data.currentScale);
            scaleX = (isFinite(legacyScale) && legacyScale > 0) ? legacyScale : 1;
            changed = true;
        }
        if (!isFinite(scaleY) || scaleY <= 0) {
            const legacyScale = Number(data.currentScale);
            scaleY = (isFinite(legacyScale) && legacyScale > 0) ? legacyScale : 1;
            changed = true;
        }
    }

    // 自适应型图元（文本框 / 图框）：内部随外框重排，缩放系数必须锁 1
    if (!scalable) {
        scaleX = 1;
        scaleY = 1;
    }

    if (data.scaleModel !== window.SCALE_MODEL_VERSION) { data.scaleModel = window.SCALE_MODEL_VERSION; changed = true; }
    if (Number(data.baseWidth) !== baseWidth) { data.baseWidth = baseWidth; changed = true; }
    if (Number(data.baseHeight) !== baseHeight) { data.baseHeight = baseHeight; changed = true; }
    if (Number(data.scaleX) !== scaleX) { data.scaleX = scaleX; changed = true; }
    if (Number(data.scaleY) !== scaleY) { data.scaleY = scaleY; changed = true; }
    // currentScale 保留为"等比缩放"的兼容别名（WPF 缩放滑块 / 旧图纸读它）
    if (Number(data.currentScale) !== scaleX) { data.currentScale = scaleX; changed = true; }

    // ---- 2. 基准端口坐标（markup 自身坐标系下的端口位置）----
    if (!data.portBase || legacy) {
        const pb = {};
        (cell.getPorts ? cell.getPorts() : []).forEach((p) => {
            const a = p.args || { x: 0, y: 0 };
            pb[p.id] = { x: (a.x || 0) / (scaleX || 1), y: (a.y || 0) / (scaleY || 1) };
        });
        data.portBase = pb;
        changed = true;
    }

    // 窗口期兼容：统一缩放坐标系后，原来那种"缩放矩阵挂在 body 上"的写法必须清掉
    if (!data.portBaseScaleCleared && data.portBase) { data.portBaseScaleCleared = true; }

    if (typeof data.flipH !== "boolean") { data.flipH = false; changed = true; }
    if (typeof data.flipV !== "boolean") { data.flipV = false; changed = true; }
    if (changed) cell.setData(data);

    // 清理历史版本遗留在 body 上的错误镜像矩阵（会导致"二次镜像"）
    if (data.flipH || data.flipV) {
        try {
            const attrs = cell.getAttrs ? cell.getAttrs() : cell.attrs;
            if (attrs && attrs.body && attrs.body.transform) {
                if (cell.removeAttrByPath) cell.removeAttrByPath("body/transform");
                else cell.attr("body/transform", null);
            }
        } catch (e) { }
    }
}
window.ensureNodeBaseData = ensureNodeBaseData;

function nodeVisualState(cell) {
    const d = cell.getData() || {};
    const legacy = Number(d.currentScale);
    const legacyOk = isFinite(legacy) && legacy > 0;

    let sx = Number(d.scaleX);
    let sy = Number(d.scaleY);
    if (!isFinite(sx) || sx <= 0) sx = legacyOk ? legacy : 1;
    if (!isFinite(sy) || sy <= 0) sy = legacyOk ? legacy : 1;

    // 自适应图元（文本框 / 图框）永不做内容缩放
    let direct = false;
    if (!isContentScalable(cell)) { sx = 1; sy = 1; direct = true; }

    return {
        scaleX: sx,
        scaleY: sy,
        contentDirect: direct,
        // 兼容字段：等比缩放时等于 scaleX
        scale: sx,
        flipH: !!d.flipH,
        flipV: !!d.flipV,
        angle: (typeof cell.getAngle === "function" ? cell.getAngle() : 0) || 0,
    };
}
window.nodeVisualState = nodeVisualState;

// 整体缩放 + 镜像矩阵（作用于 contentGroup；端口层按同一组系数单独换算）
function nodeContentTransformString(cell, st) {
    const sxN = Number(st.scaleX) > 0 ? Number(st.scaleX) : 1;
    const syN = Number(st.scaleY) > 0 ? Number(st.scaleY) : 1;
    if (sxN === 1 && syN === 1 && !st.flipH && !st.flipV) return "";
    const size = cell.getSize();
    // 镜像时以"当前外框尺寸"为轴翻，保证翻完仍然正好落在框里
    const tx = st.flipH ? size.width : 0;
    const ty = st.flipV ? size.height : 0;
    const sx = sxN * (st.flipH ? -1 : 1);
    const sy = syN * (st.flipV ? -1 : 1);
    return `translate(${tx} ${ty}) scale(${sx} ${sy})`;
}

// ---------------------------------------------------------------------------
// 解析节点的 contentGroup 容器（整体缩放 / 镜像的唯一作用目标）
//
// X6 渲染 markup 时会把所有带 selector 的元素（含嵌套子元素）登记进 view.selectors，
// view.findOne(name) 本质上就是查这张表（已核对打包实现：
//   fp(t,e,n){ const v=n[t]; if(v) return {elems:Array.isArray(v)?v:[v]} }
// 注意 markup 里的 selector 不会写成 DOM 属性，所以查表是唯一官方路径）。
// 下面再补两条回退，避免将来 X6 升级或某条克隆/序列化路径丢掉 selectors 时，
// 整体缩放又"静默失效"（这正是最初"只镜像了端口标签"的根因）。
// ---------------------------------------------------------------------------
function resolveContentGroup(view) {
    if (!view || !view.container) return null;
    if (view.__contentGroup && view.__contentGroup.parentNode === view.container) {
        return view.__contentGroup;
    }

    let group = null;

    // 1) 官方路径：selectors 表查询
    try {
        if (typeof view.findOne === "function") group = view.findOne("contentGroup");
        if (!group && view.selectors) group = view.selectors.contentGroup || null;
    } catch (e) { group = null; }

    // 2) DOM 回退：直接子级里第一个非端口 / 非工具栏的 <g>
    if (!group) {
        const kids = view.container.children || [];
        for (let i = 0; i < kids.length; i += 1) {
            const el = kids[i];
            if (!el || String(el.tagName).toLowerCase() !== "g") continue;
            const cls = el.getAttribute("class") || "";
            if (cls.indexOf("x6-port") >= 0 ||
                cls.indexOf("x6-cell-tools") >= 0 ||
                cls.indexOf("x6-node-tools") >= 0) continue;
            group = el;
            break;
        }
    }

    // 3) 仍找不到 → 该节点 markup 未被包过（老数据绕过所有入口），补包一次并重绘；
    //    重绘后 view:render 会再次调用本函数并命中，__contentGroupRetried 防死循环。
    if (!group && !view.__contentGroupRetried) {
        view.__contentGroupRetried = true;
        try {
            const cell = view.cell;
            const mk = cell && typeof cell.getMarkup === "function" ? cell.getMarkup() : null;
            if (mk && mk.length &&
                !(mk.length === 1 && mk[0] && mk[0].selector === "contentGroup")) {
                cell.setMarkup(wrapMarkupWithContentGroup(mk));
                if (typeof window.scheduleNodeVisualRefresh === "function") {
                    window.scheduleNodeVisualRefresh(cell);
                }
            }
        } catch (e) { }
    }

    if (group) view.__contentGroup = group;
    return group;
}
window.resolveContentGroup = resolveContentGroup;

// 让容器内所有 <text> 在缩放/镜像/旋转下永远水平可读
// ★ 注意：符号定义里本就存在带 transform 的文字（例如竖排的 "SITOP PSU2200"），
//   这里必须保留原始 transform，只在其上追加"反向补偿"，不能直接覆盖。
function applyContentTextUpright(group, st) {
    if (!group) return;
    const fx = st.flipH ? -1 : 1;
    const fy = st.flipV ? -1 : 1;
    const texts = group.querySelectorAll("text");
    for (let i = 0; i < texts.length; i += 1) {
        const el = texts[i];
        if (el.__x6BaseTransform === undefined) {
            el.__x6BaseTransform = el.getAttribute("transform") || "";
        }
        const base = el.__x6BaseTransform;
        const tx = parseFloat(el.getAttribute("x")) || 0;
        const ty = parseFloat(el.getAttribute("y")) || 0;
        const parts = [];
        if (fx !== 1 || fy !== 1) {
            parts.push(`translate(${tx} ${ty})`, `scale(${fx} ${fy})`, `translate(${-tx} ${-ty})`);
        }
        if (st.angle) parts.push(`rotate(${-st.angle} ${tx} ${ty})`);
        if (base) parts.unshift(base);
        if (parts.length) el.setAttribute("transform", parts.join(" "));
        else if (el.hasAttribute("transform")) el.removeAttribute("transform");
    }
}

// ★ 线宽【不随元件缩放】：元件内部图形是靠 contentGroup 的 scale 矩阵整幅放大的，
//   而 SVG 的 scale 会把描边一起放大（非等比时浏览器按 sqrt(|sx·sy|) 折算）。
//   这里给每个描边反向除掉同一个系数 → 渲染出来的线宽恒等于符号定义里的值
//   （内置符号定义统一是 0.5；CAD 导入符号由 CadComponentConverter 按图纸
//    几何特征尺度自适应，例如 1200.dwg 是 0.178），元件放大 2 倍线条也不会变粗。
//
//   ★ 基准值只在"首次遇到该 DOM 元素"时抓一次：X6 重绘时按 model 重新写回声明值，
//     而我们从不把补偿值写回 model，所以每次重绘后抓到的依然是不含补偿的干净基准值。
function applyContentStrokeScale(group, st) {
    if (!group) return;
    const sx = Number(st.scaleX) > 0 ? Number(st.scaleX) : 1;
    const sy = Number(st.scaleY) > 0 ? Number(st.scaleY) : 1;
    const s = Math.sqrt(sx * sy);
    const uniform = Math.abs(s - 1) < 1e-4;

    const els = group.querySelectorAll("*");
    for (let i = 0; i < els.length; i += 1) {
        const el = els[i];
        const raw = el.getAttribute("stroke-width");
        if (raw === null) continue;
        if (el.__mfBaseStroke === undefined) el.__mfBaseStroke = parseFloat(raw);
        const base = el.__mfBaseStroke;
        if (!isFinite(base) || base <= 0) continue;

        const want = uniform ? base : Math.round((base / s) * 1000) / 1000;
        if (raw !== String(want)) el.setAttribute("stroke-width", String(want));
    }
}

// 端口标签文字（位于 contentGroup 之外）同样保留其原始 transform
function applyPortTextUpright(el, angle) {
    if (!el) return;
    if (el.__x6BaseTransform === undefined) {
        el.__x6BaseTransform = el.getAttribute("transform") || "";
    }
    const base = el.__x6BaseTransform;
    const parts = [];
    if (base) parts.push(base);
    if (angle) parts.push(`rotate(${-angle})`);
    if (parts.length) el.setAttribute("transform", parts.join(" "));
    else if (el.hasAttribute("transform")) el.removeAttribute("transform");
}

// 应用一次完整的视觉变换（幂等，可重复调用）
function applyNodeVisualTransform(cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return;
    const view = graph.findViewByCell(cell);
    if (!view || !view.container) return;

    const st = nodeVisualState(cell);
    const group = resolveContentGroup(view);
    const str = nodeContentTransformString(cell, st);

    if (group) {
        if (str) group.setAttribute("transform", str);
        else group.removeAttribute("transform");
        applyContentTextUpright(group, st);
        // ★ 线宽不随元件缩放（描边反向补偿）
        applyContentStrokeScale(group, st);
    }

    // 端口文字永远保持水平（位于 contentGroup 之外，不会被整体缩放）
    try {
        if (typeof cell.getPorts === "function") {
            const portTexts = view.container.querySelectorAll("text");
            for (let i = 0; i < portTexts.length; i += 1) {
                const el = portTexts[i];
                if (group && group.contains(el)) continue;
                applyPortTextUpright(el, st.angle);
            }
        }
    } catch (e) { }

    // ★ 端子号避让导线：按"端口方位 + 当前角度"重排端口标签（不压导线，文字可读）
    applyPortLabelPlacement(cell);

    // ★ 端口线颜色（用户在功能区选的六色之一）在每次重绘后重新压上去
    applyPortLineColor(cell);
}
window.applyNodeVisualTransform = applyNodeVisualTransform;

// 因为 X6 的 angle/size 更新可能是异步的，这里做一次"立即 + 下一帧"补偿
function scheduleNodeVisualRefresh(cell) {
    applyNodeVisualTransform(cell);
    if (typeof requestAnimationFrame === "function") {
        requestAnimationFrame(() => applyNodeVisualTransform(cell));
    }
}
window.scheduleNodeVisualRefresh = scheduleNodeVisualRefresh;

// ★★ 2026-11-14 用户定版：分布式 PLC IO 的「连接点代号」贴端口**内侧**第一行
//    —— 输入点端口在顶部 ⇒ 代号在端口下方；输出点端口在底部 ⇒ 代号在端口上方。
//    两条硬规则：
//    ① **代号只画一次**：端口标签（`port.attrs.text`，数据真源）不参与绘制。
//       历史数据里它曾被写进通道地址（9.plc.js 旧 bug 的遗留），画出来就是
//       「-X10 6 被端口圆点咬掉中间 + 右侧 I0.0 + 框内 I0.4」三份文字打架。
//    ② **排版以符号定义为准**：已保存图纸的 attrs 是旧快照（铁律 70/79），
//       pinText 还停在端口圆心上 ⇒ 加载/重绘时按定义归一 x/y（只动排版，不碰内容）。
// ★★★ 2026-11-14 用户定版版面（分布式 PLC IO）。坐标都是**文字中心**（anchor=middle）。
//   数字量（单端口单列）：
//     输入 DI 从上到下：端口(y=10) → 插头号(16.5) → 连接点代号(21.5) → 功能文本(26)
//     输出 DQ 从上到下：功能文本(14) → 连接点代号(18.5) → 插头号(23.5) → 端口(y=30)
//   模拟量（双端口双列 x=30 / x=60，功能文本跨列居中 x=45）：
//     输入 AI 与 DI 同向；插头号两端子**不同**、连接点代号两端子**相同**、功能文本只一个
//     输出 AQ 与 DQ 同向
//   ★ 顺序是用户定的。改任何一行都要同时改 2.symboldef.js 里的默认值 —— 两处不一致时，
//     新放置的元件和"打开旧图后被归一"的元件会长得不一样。
const DISTRIBUTED_IO_LAYOUT = {
    PLC_Distributed_DI: { pin: [30, 16.5], addr: [30, 21.5], func: [30, 26] },
    PLC_Distributed_DQ: { pin: [30, 23.5], addr: [30, 18.5], func: [30, 14] },
    PLC_Distributed_AI: {
        pin: [30, 16.5], pin2: [60, 16.5],
        addr: [30, 21.5], addr2: [60, 21.5],
        func: [45, 26],
    },
    PLC_Distributed_AQ: {
        pin: [30, 23.5], pin2: [60, 23.5],
        addr: [30, 18.5], addr2: [60, 18.5],
        func: [45, 14],
    },
};

// 每类符号的 selector 映射：数字量单值，模拟量双值（连接点代号是 aiw1/aiw2、aqw1/aqw2）
const DISTRIBUTED_IO_SELECTORS = {
    PLC_Distributed_DI: { pin: ["pinText"], addr: ["addrText"], func: "funcText" },
    PLC_Distributed_DQ: { pin: ["pinText"], addr: ["addrText"], func: "funcText" },
    PLC_Distributed_AI: { pin: ["pinText", "pinText2"], addr: ["aiw1", "aiw2"], func: "funcText" },
    PLC_Distributed_AQ: { pin: ["pinText", "pinText2"], addr: ["aqw1", "aqw2"], func: "funcText" },
};

function normalizeDistributedIoLayout(cell, view) {
    if (!cell || !cell.isNode || !cell.isNode()) return;
    const d = (cell.getData && cell.getData()) || {};
    const type = String(d.symbolType || "");
    if (!/^PLC_Distributed_(DI|DQ|AI|AQ)$/.test(type)) return;

    // 端口标签：数据保留（属性弹窗 / 通道寻址照旧读 port.attrs.text），只是不画。
    // ★★ 类挂在容器上、规则写在 canvas.css —— 逐个设 style 只对"当时已经挂上的"元素有效，
    //   新建或异步挂载的端口标签会晚于这次执行（AI/AQ 双端口实测漏两个 → 代号画两遍）。
    if (view && view.container) {
        view.container.classList.add("distributed-io-hide-port-label");
        view.container.querySelectorAll("text.x6-port-label").forEach((el) => {
            el.style.display = "none";
            el.setAttribute("visibility", "hidden");
        });
    }

    // ★ 端口圆半径：符号定义里的 `portCircleR` 是唯一真源（全局 window.PORT_CIRCLE_R
    //   仍是 0.5，其它元件不受影响）。已保存图纸的 `ports.attrs` 是旧快照（铁律 70/79），
    //   加载时必须按定义归一，否则新建的端口是 2、老图里还是 0.5，同一张图两种圆点。
    //   幂等：值已对就 return（`view:render` 每帧都会走到这里）。
    {
        const def = window.SYMBOL_DEFS && window.SYMBOL_DEFS[type];
        const wantR = Number(def && def.portCircleR);
        if (isFinite(wantR) && wantR > 0 && typeof cell.getPorts === "function") {
            (cell.getPorts() || []).forEach((p) => {
                const cur = p.attrs && p.attrs.circle ? Number(p.attrs.circle.r) : NaN;
                if (cur === wantR) return;
                cell.portProp(p.id, "attrs/circle/r", wantR);
            });
        }
    }

    const L = DISTRIBUTED_IO_LAYOUT[type];
    const S = DISTRIBUTED_IO_SELECTORS[type];
    if (!L || !S) return;
    const attrs = (cell.getAttrs && cell.getAttrs()) || {};

    // ② AI/AQ 旧快照迁移：插头号当年拆成两段拼（x10a="-X10" + pin1="4"），
    //    新版是**每端口一行完整写法**（pinText="-X10:4"）。不迁移的话，旧图打开后
    //    插头号整个不见（markup 里那四个 selector 已经删了），只能靠这里补。
    if (S.pin.length === 2) {
        [["x10a", "pin1", S.pin[0]], ["x10b", "pin2", S.pin[1]]].forEach(([oldHead, oldNo, sel]) => {
            const head = String((attrs[oldHead] && attrs[oldHead].text) || "").trim();
            const no = String((attrs[oldNo] && attrs[oldNo].text) || "").trim();
            if (!head || !no) return;
            const cur = String((attrs[sel] && attrs[sel].text) || "").trim();
            if (cur) return;
            const h = head.charAt(0) === "-" ? head : "-" + head;
            cell.setAttrByPath(sel + "/text", h + ":" + no);
        });
    }

    const put = (sel, xy) => {
        if (!sel || !xy) return;
        const a = attrs[sel];
        if (a && Number(a.x) === xy[0] && Number(a.y) === xy[1]
            && a.textAnchor === "middle" && a.textVerticalAnchor === "middle") return;
        cell.setAttrByPath(sel + "/x", xy[0]);
        cell.setAttrByPath(sel + "/y", xy[1]);
        cell.setAttrByPath(sel + "/textAnchor", "middle");
        cell.setAttrByPath(sel + "/textVerticalAnchor", "middle");
    };
    // 注意：`!a` 不再直接 return —— 旧图纸没有 pinText2 这个 attr，必须靠 setAttrByPath 建出来，
    // 否则"模拟量图打开后第二个插头号不显示"。markup 现在有这个 selector，建出来就能画。
    S.pin.forEach((sel, i) => put(sel, i === 0 ? L.pin : L.pin2));
    S.addr.forEach((sel, i) => put(sel, i === 0 ? L.addr : L.addr2));
    put(S.func, L.func);

    // ③ 插头号写法归一：「-X10   6」→「-X10:6」（老快照里用空格分插头号/端子号，
    //    当年是给端口圆点"留孔"用的；现在插头号整行在端口内侧，留孔反而看着散）。
    //    只碰"以 - 开头的两段式"，纯端子号（"4"）和已归一的不动。
    const normPin = (sel) => {
        const a = attrs[sel];
        const t = a && String(a.text || "");
        if (!t) return;
        const m = t.match(/^(\S+?)[\s:]+(\S+)$/);
        if (!m || !/^-/.test(m[1])) return;
        const want = m[1] + ":" + m[2];
        if (t !== want) cell.setAttrByPath(sel + "/text", want);
    };
    S.pin.forEach(normPin);

    // ④ 配色归一（用户 2026-11-14 定版的三色分工）：
    //    插头号灰 / 连接点代号绿 / 功能文本粉。
    //    ★ 老实例的 attrs 里存的是旧色（功能文本 #CBD5E1、DQ 代号 #FACC15），
    //      不归一会同一张图里"新放的粉色、老的是灰白"，看着像两种符号。
    //    ★ 只动 fill，**不碰 text**（文字是用户数据，铁律 70/79 的另一半）。
    //    ★ 走主题基准：浅色主题下写映射色，并在 __themeBaseAttrs 里记深色基准，
    //      否则切一次白底再切回来，颜色就永久变了。
    const putFill = (sel, base) => {
        const a = attrs[sel];
        if (!a || !base) return;
        const light = typeof window.isLightCanvasTheme === "function" && window.isLightCanvasTheme();
        const want = (light && typeof window.resolveThemeColor === "function")
            ? window.resolveThemeColor(base) : base;
        if (String(a.fill || "") === want) {
            if (cell.__themeBaseAttrs && Object.prototype.hasOwnProperty.call(cell.__themeBaseAttrs, sel + "/fill")) {
                cell.__themeBaseAttrs[sel + "/fill"] = base;
            }
            return;
        }
        // 快照不存在时先让主题适配器建全量快照（它读当前 attrs，是唯一可信的基准来源）
        if (!cell.__themeBaseAttrs && typeof window.adaptCellColorsToTheme === "function") {
            try { window.adaptCellColorsToTheme(cell); } catch (e) { }
        }
        cell.setAttrByPath(sel + "/fill", want);
        if (cell.__themeBaseAttrs) cell.__themeBaseAttrs[sel + "/fill"] = base;
    };
    S.pin.forEach((sel) => putFill(sel, "#94A3B8"));
    S.addr.forEach((sel) => putFill(sel, "#10B981"));
    putFill(S.func, "#F472B6");
}
window.__normalizeDistributedIoLayout = normalizeDistributedIoLayout;

// 每次 view 渲染结束时统一套用变换（fromJSON / 新建 / 重绘都会走到这里）
graph.on("view:render", ({ view }) => {
    if (!view || !view.cell || !view.cell.isNode()) return;
    const cell = view.cell;

    const st = nodeVisualState(cell);
    // ★ 系统符号几何校准：内容不缩放，body/label 直接跟随 cell size
    //   （改尺寸/加载旧数据时都走这里，幂等；__geoCache 避免每帧重复写）
    if (st.contentDirect) {
        try {
            const s0 = cell.getSize();
            if (cell.__geoW !== s0.width || cell.__geoH !== s0.height) {
                cell.__geoW = s0.width; cell.__geoH = s0.height;
                const attrs = (cell.getAttrs && cell.getAttrs()) || {};
                if (attrs.body) {
                    cell.attr("body/width", s0.width);
                    cell.attr("body/height", s0.height);
                }
                if (attrs.label) {
                    cell.attr("label/x", Math.round(s0.width / 2 * 100) / 100);
                    cell.attr("label/y", Math.round(s0.height / 2 * 100) / 100);
                }
            }
        } catch (e) { }
    }
    const group = resolveContentGroup(view);
    const str = nodeContentTransformString(cell, st);
    if (group) {
        if (str) group.setAttribute("transform", str);
        else group.removeAttribute("transform");
        applyContentTextUpright(group, st);
        applyContentStrokeScale(group, st);
    }

    // 端口的文字也跟着做抗旋转
    if (st.angle) {
        try {
            const portTexts = view.container.querySelectorAll("text");
            for (let i = 0; i < portTexts.length; i += 1) {
                const el = portTexts[i];
                if (group && group.contains(el)) continue;
                applyPortTextUpright(el, st.angle);
            }
        } catch (e) { }
    }

    // ★ 端子号避让导线：每次渲染都按当前角度纠偏（幂等，方向没变不写回）。
    //   延后到下一帧执行 —— 不要在 view:render 过程中直接 portProp（会重入重绘）。
    if (typeof requestAnimationFrame === "function") {
        requestAnimationFrame(() => applyPortLabelPlacement(cell));
    } else {
        applyPortLabelPlacement(cell);
    }

    // ★ 分布式 PLC IO：连接点代号贴端口内侧（旧快照归一 + 端口标签不重复绘制）
    //   同样延后一帧 —— 归一里会 setAttrByPath，过程中改会重入重绘。
    if (typeof requestAnimationFrame === "function") {
        requestAnimationFrame(() => normalizeDistributedIoLayout(cell, view));
    } else {
        normalizeDistributedIoLayout(cell, view);
    }

    // 背景层（底板/导轨/线槽）：穿透鼠标事件 + 不参与框选
    if (isBackgroundSymbol(cell)) {
        // 安装板 / 前面板需要可点选才能改尺寸 → 只标记为"可选板件"，不套用穿透规则
        if (isBackgroundSelectable(cell)) {
            view.container.classList.add("x6-bg-selectable");
            // ★ 导轨 / 线槽是细长实心条：整体可点（点条身任意位置都能选中拖动）。
            //   与 800×600 底板不同，细条不会形成"整面遮挡"；
            //   底板/柜门仍走 x6-bg-selectable 的"仅描边可点"模式。
            const bd = (cell.getData && cell.getData()) || cell.data || {};
            if (window.BACKGROUND_BODY_SELECTABLE_TYPES[bd.symbolType]) {
                view.container.classList.add("x6-bg-body-click");
            }
        } else {
            view.container.classList.add("x6-bg-layer");
        }
    }
});

// 用户直接拖动缩放手柄时，把"外框尺寸变化"换算回 scaleX / scaleY。
// ★ 关键：宽和高各自独立换算 —— 纵向拖高时纵向的图元间距同样要跟着变，
//   否则动画上就会出现"框拉长了但内部触点还挤在一起"的错位（本次修复点之一）。
(function bindSizeToScale() {
    let syncing = false;
    graph.on("node:change:size", ({ node }) => {
        if (syncing || window._suppressScaleBind) return;
        if (!node || !node.isNode || !node.isNode()) return;
        if (node.data?.isFrame) return;

        const data0 = node.getData() || {};
        if (!(Number(data0.baseWidth) > 0) || !(Number(data0.baseHeight) > 0) ||
            Number(data0.scaleModel) !== window.SCALE_MODEL_VERSION) {
            ensureNodeBaseData(node);
            return;
        }
        if (!isContentScalable(node)) return;   // 文本框一类自身随外框重排，不做缩放补偿

        const size = node.getSize();
        const sx = size.width / data0.baseWidth;
        const sy = size.height / data0.baseHeight;
        if (!isFinite(sx) || !isFinite(sy) || sx <= 0 || sy <= 0) return;

        const prevSx = Number(data0.scaleX) || 1;
        const prevSy = Number(data0.scaleY) || 1;
        if (Math.abs(sx - prevSx) < 0.001 && Math.abs(sy - prevSy) < 0.001) return;

        syncing = true;
        try {
            data0.scaleX = Math.max(0.02, Math.min(50, sx));
            data0.scaleY = Math.max(0.02, Math.min(50, sy));
            data0.currentScale = data0.scaleX;
            node.setData(data0);

            // 端口严格按同一组系数换算，保证始终贴在图形轮廓上
            if (typeof window.syncPortArgsFromBase === "function") {
                window.syncPortArgsFromBase(node);
            } else {
                const pb = data0.portBase || {};
                (node.getPorts ? node.getPorts() : []).forEach((p) => {
                    const base = pb[p.id];
                    if (!base) return;
                    node.portProp(p.id, "args", {
                        x: base.x * data0.scaleX,
                        y: base.y * data0.scaleY,
                    });
                });
            }
        } finally {
            syncing = false;
        }
    });
})();

// 角度变化（Tab / R / 旋转手柄）后同步文字姿态
graph.on("node:change:angle", ({ node }) => scheduleNodeVisualRefresh(node));
graph.on("node:change:size", ({ node }) => scheduleNodeVisualRefresh(node));

// ★ 尺寸变化通用后处理（2026-10-23 用户报障：缩放后格兰头/选中手柄停在旧尺寸）：
//   1) bindSizeToScale 只按 portBase 换算固定端口，动态格兰头不在其中 → 这里按新边长重排四侧；
//   2) X6 Transform 对程序化 resize 不刷新选中手柄 → 重新选中一次让 widget 按新 bbox 重建。
//   延后一帧执行：bindSizeToScale 先跑完（scaleX/scaleY 就绪）再重排。
graph.on("node:change:size", ({ node }) => {
    setTimeout(() => {
        try {
            if (node && node.isNode && node.isNode() && typeof window.relayoutGlandsForNode === "function") {
                window.relayoutGlandsForNode(node);
            }
        } catch (e) { }
        try {
            const sel = (graph.getSelectedCells && graph.getSelectedCells()) || [];
            const hit = sel.find(c => c.id === node.id);
            if (hit && typeof graph.unselect === "function") {
                graph.unselect(node);
                graph.select(node);
            }
        } catch (e) { }
    }, 0);
});


// ★ 换方向类旋转的统一重基准化（端子 / T 节点 / 中断点 / 触点 / 线圈 / 指示灯）
//   换方向会重建几何：新方向的 markup / 端口坐标都是"自然坐标"（基准坐标系），
//   必须把 baseWidth / baseHeight / portBase 重置为新方向固有值，
//   用户已设置的 scaleX / scaleY 原样保留并继续作用在新几何上。
//
//   ★ 期间必须抑制 bindSizeToScale —— 否则 resize 会被误判为用户缩放：
//     例：中断点 40×20 旋转到 20×40，会被反推出 scale(0.5 2)，
//     内容Group 按两轴拉伸后视觉高度变成 40×2 = 80（用户实测的"比例失调"）。

window.rebaseDirectionGeometry = function (cell, cfg, portList) {
    if (!cell || !cell.isNode || !cell.isNode()) return;

    const data0 = cell.getData() || {};
    const isModel2 = Number(data0.scaleModel) === window.SCALE_MODEL_VERSION;
    const rx = Number(data0.scaleX);
    const ry = Number(data0.scaleY);
    const sx = (isModel2 && isFinite(rx) && rx > 0) ? rx : 1;
    const sy = (isModel2 && isFinite(ry) && ry > 0) ? ry : 1;

    window._suppressScaleBind = (window._suppressScaleBind || 0) + 1;
    try {
        cell.resize(Math.round(cfg.width * sx), Math.round(cfg.height * sy));
        const pb = {};
        (portList || []).forEach((p) => { pb[p.id] = { x: p.x, y: p.y }; });
        window.mergeCellData(cell, {
            baseWidth: cfg.width,
            baseHeight: cfg.height,
            portBase: pb,
            scaleX: sx,
            scaleY: sy,
            currentScale: sx,
        });
    } finally {
        window._suppressScaleBind = Math.max(0, (window._suppressScaleBind || 0) - 1);
    }

    // 端口绝对坐标 = 新基准 × 用户缩放（同时刷新端口视觉尺寸）
    if (typeof window.syncPortArgsFromBase === "function") window.syncPortArgsFromBase(cell);
    if (typeof scheduleNodeVisualRefresh === "function") scheduleNodeVisualRefresh(cell);
};

// 方向切换类元件（端子 / T 节点 / 中断点 / 触点 / 线圈 / 指示灯）重建几何后调用它：
// 新几何的端口坐标就是"该朝向下的自然坐标"，于是重新基准化，并把用户先前设定的
// 缩放倍数原样套回去 —— 外框、内部图元、端口三者依旧严格对齐。
window.normalizeComponentScale = function (cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return;
    const data = cell.getData() || {};
    const size = cell.getSize();

    const legacy = Number(data.currentScale);
    let prevSx = Number(data.scaleX);
    let prevSy = Number(data.scaleY);
    if (!isFinite(prevSx) || prevSx <= 0) prevSx = (isFinite(legacy) && legacy > 0) ? legacy : 1;
    if (!isFinite(prevSy) || prevSy <= 0) prevSy = (isFinite(legacy) && legacy > 0) ? legacy : 1;
    if (!isContentScalable(cell)) { prevSx = 1; prevSy = 1; }

    // 重建后端口已是自然坐标 → 除以缩放即得基准坐标
    const pb = {};
    (cell.getPorts ? cell.getPorts() : []).forEach((p) => {
        const a = p.args || { x: 0, y: 0 };
        pb[p.id] = { x: (a.x || 0) / prevSx, y: (a.y || 0) / prevSy };
    });

    data.baseWidth = prevSx > 0 ? size.width / prevSx : size.width;
    data.baseHeight = prevSy > 0 ? size.height / prevSy : size.height;
    data.portBase = pb;
    data.scaleX = 1;
    data.scaleY = 1;
    data.currentScale = 1;
    data.scaleModel = window.SCALE_MODEL_VERSION;
    cell.setData(data);

    if (prevSx !== 1 || prevSy !== 1) {
        data.scaleX = prevSx;
        data.scaleY = prevSy;
        data.currentScale = prevSx;
        cell.setData(data);
        cell.resize(Math.round(data.baseWidth * prevSx), Math.round(data.baseHeight * prevSy));
        if (typeof window.syncPortArgsFromBase === "function") window.syncPortArgsFromBase(cell);
    }
    scheduleNodeVisualRefresh(cell);
};

X6.Graph.registerNode("junction-dot", { inherit: "rect", attrs: { body: { fill: "#38BDF8" } } }, true);


// ★ 旧版中断点原地迁移（新造型：等腰三角形 + 贯穿直线 + 直线两端隐藏端口）
//   识别依据：data._ipVer 版本标记（v4 = 4 方向 + 箭头几何与方向严格一致）
//   迁移保持 cell id 与端口 id "in" 不变 —— 已连导线不会断。
//
//   ★★ v4 修复（2026-10-17 用户报障「中断点拖线不出现红色吸附高亮、吸不上、
//      端口位置不对劲」的根因）：
//      v3 迁移只做两件事 —— 换 markup、按方向表摆端口；**箭头/贯穿线几何却写成
//      `def.attrs()` 的默认值，而那里面写死了 `INTERRUPTION_DIRECTIONS.right`**。
//      于是「Tab 转成向下 → 存盘 → 重开图纸」后：
//          data.direction = "bottom"（轴向 = vertical）
//          端口 in(5,0)/out(5,7.5)（上下两端，正确）
//          箭头 d 却是朝右的几何  ← 用户看到的箭头指向 ≠ 实际连接轴向
//      用户在画布上"沿着箭头"往右拖线 → connecting.validateConnection 的
//      轴向校验（interruptionAxisCheck 按 data.direction=vertical 只放行上下）
//      把沿途所有目标判非法 → highlightAvailableMagnets 一个都不高亮
//      → 既没有红圈、也吸不上。**必须让几何与 data.direction 同源**。
//   判据升级：除版本号，还核对"当前 arrow/stem 是否等于该方向的几何"，
//   已迁移过（_ipVer=3）的错误图纸也能在下次打开时自愈，不必手工重画。
window.migrateInterruptionPoint = function (cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return false;
    const data = cell.getData() || {};
    if (data.symbolType !== "InterruptionPoint") return false;

    const IP_VER = 4;
    const dir = window.normalizeInterruptionDirection
        ? window.normalizeInterruptionDirection(data.direction)
        : "right";
    const cfg = window.INTERRUPTION_DIRECTIONS[dir];
    const def = SYMBOL_DEFS.InterruptionPoint;
    if (!cfg || !def) return false;

    const readAttr = (path) => { try { return cell.getAttrByPath(path); } catch (e) { return undefined; } };
    const geomOk = readAttr("arrow/d") === cfg.arrowD && readAttr("stem/d") === cfg.stemD;
    const ver = Number(data._ipVer) || 0;
    if (ver >= IP_VER && geomOk) return false; // 已是正确状态

    // 轻量修复：markup 已是新版（v3 成功迁移过），只是几何被写错方向。
    //   ★ 这里不能再走 resize/normalizeComponentScale —— 那会把用户缩放重新基准化，
    //     而我们只想改箭头几何，不该动尺寸。
    const lightRepair = ver >= 3;

    if (!lightRepair) {
        // 1. markup 换成"三角形 + 贯穿线"双 path 结构
        try {
            if (typeof cell.setMarkup === "function") cell.setMarkup(def.markup);
            else cell.setProp("markup", def.markup);
        } catch (e) { return false; }

        // 2. 外框与几何（保留用户已设置的电位标签 / 跨页参考文字）
        cell.resize(cfg.width, cfg.height);
        const newAttrs = def.attrs(def.color);
        try {
            const oldLabel = cell.getAttrByPath("label/text");
            const oldRef = cell.getAttrByPath("ref/text");
            if (oldLabel !== undefined && oldLabel !== null && oldLabel !== "") newAttrs.label.text = oldLabel;
            if (oldRef !== undefined && oldRef !== null && oldRef !== "") newAttrs.ref.text = oldRef;
        } catch (e) { /* 旧数据缺槽位时用默认文字 */ }
        cell.setAttrs(newAttrs);
    }

    // ★★ 2b. 几何按【当前方向的几何表】写回 —— 旧版漏了这一步。
    //    文字（label/ref 的 text）一律不动，只搬位置，避免覆盖用户的电位名。
    try {
        cell.setAttrByPath("arrow/d", cfg.arrowD);
        cell.setAttrByPath("stem/d", cfg.stemD);
        if (cfg.label) {
            cell.setAttrByPath("label/x", cfg.label.x);
            cell.setAttrByPath("label/y", cfg.label.y);
            cell.setAttrByPath("label/textAnchor", cfg.label.anchor);
        }
        if (cfg.ref) {
            cell.setAttrByPath("ref/x", cfg.ref.x);
            cell.setAttrByPath("ref/y", cfg.ref.y);
            cell.setAttrByPath("ref/textAnchor", cfg.ref.anchor);
        }
    } catch (e) { console.warn("中断点方向几何写回失败:", e); }

    // 3. 端口：保留 "in"（老导线不断），补 "out"；两个端口都移到贯穿直线两端（隐藏）
    const haveIds = new Set((cell.getPorts ? cell.getPorts() : []).map(p => p.id));
    (cfg.ports || []).forEach(p => {
        if (haveIds.has(p.id)) {
            cell.portProp(p.id, "args", { x: p.x, y: p.y });
            cell.portProp(p.id, "group", "interruption_port");
        } else {
            cell.addPort({ id: p.id, group: "interruption_port", args: { x: p.x, y: p.y } });
        }
    });
    // 旧版没有 out 端口 → 没有任何导线挂在 out 上，无需迁移连接

    window.mergeCellData(cell, { direction: dir, _ipVer: IP_VER });

    // 4. 重新基准化（保留用户既定缩放），刷新汇合点
    if (!lightRepair && typeof window.normalizeComponentScale === "function") window.normalizeComponentScale(cell);
    if (typeof scheduleNodeVisualRefresh === "function") scheduleNodeVisualRefresh(cell);
    return true;
};

// ★ 旧版「尺寸写死」的安装底板 / 门板数据归一（Panel_Backplate / Panel_Door）。
//   背景：新版把 4 角安装孔 / 门锁 / 标题改成**跟随节点尺寸**的相对定位
//         （refDx / refDy + 百分比），旧图纸存盘里却是绝对定位
//         （holeTR.cx:780、lockHole.cy:300、label.x:400）。
//   loadDiagram 的 attrs 合并是「按 selector 浅合并、存盘值优先」→ 旧绝对键会盖住新相对键，
//   两者**叠加**（如 cx:780 + refDx:-20 → 1560）会让角孔直接飞出底板外。
//
//   ★★ 调用时机至关重要：必须在 loadDiagram 的**水合阶段**（graph.fromJSON 之前）
//      就把纯数据修正好。曾经写成「在 forEach 里改 cell 的 attrs（view 已建好）」，
//      结果触发 X6 把该节点的 <g> 重新 appendChild 到画布末尾 ——
//      SVG 里越靠后越在上层，于是**安装底板盖住了整个柜内的器件**
//      （实测：bp1 从 DOM 第 2/17 位被挤到第 17/17 位，宝号层完全不可见）。
//
//   只在符号定义显式声明 `sizeRelativeAttrs: true` 时生效 —— 全仓还有几十个符号
//   用 refX:0/refY:0 做「文字锚回原点」，那是另一套语义，绝不能被这里重置。
//
//   参数：attrs = 待校正的 attrs 对象（就地修改）；def = SYMBOL_DEFS[symbolType]。
//   返回：是否发生了修正。
window.normalizePanelPlateAttrs = function (attrs, def) {
    if (!attrs || typeof attrs !== "object") return false;
    if (!def || !def.sizeRelativeAttrs) return false;

    let base;
    try { base = (typeof def.attrs === "function") ? def.attrs(def.color) : def.attrs; } catch (e) { return false; }
    if (!base) return false;

    // ★ 判据必须看「绝对定位键」而不是「ref 键是否存在」：
    //   水合阶段已经用 `def 默认 → 叠加保存值` 的浅合并把新版的
    //   refDx/refDy 合进了 attrs —— 旧图纸同样会带上 refDx，
    //   只看 ref 键会把旧数据误判成"已是新版"而跳过修正
    //   （实测：标题被顶到右上角、右上/左下两孔飞出板外）。
    const POS_KEYS = ["cx", "cy", "x", "y"];
    let changed = false;
    Object.keys(base).forEach(function (sel) {
        const bv = base[sel];
        if (!bv || typeof bv !== "object" || Array.isArray(bv)) return;
        // 该槽位是否真的与尺寸相关：base 里带了相对定位键（refWidth/refDx/refDy…）
        const relKeys = Object.keys(bv).filter(function (k) { return /^ref[A-Z]/.test(k); });
        if (!relKeys.length) return;
        const sv = attrs[sel];
        if (!sv) return;                            // 槽位缺失 → 合并已按新版补齐
        const stale = POS_KEYS.some(function (k) {
            return sv[k] !== undefined && bv[k] !== undefined && sv[k] !== bv[k];
        })
            // 旧版 plateBody / doorBody 是绝对 width/height，与新版 refWidth/refHeight 并存时
            // X6 的行为不确定 → 同样判为旧残留
            || (bv.refWidth !== undefined && sv.width !== undefined)
            || (bv.refHeight !== undefined && sv.height !== undefined);
        if (!stale) return;                         // 与新版一致，幂等
        attrs[sel] = Object.assign({}, bv);
        changed = true;
    });
    return changed;
};

// 通用电气图元基类
X6.Graph.registerNode(
    "electrical-symbol",
    {
        inherit: "rect",
        attrs: {
            body: {
                fill: "transparent",
                stroke: "none"
            },
            text: {
                refX: 0,
                refY: 0,
                textAnchor: "start",
                textVerticalAnchor: "top"
            },
            label: {
                refX: 0,
                refY: 0
            },
            spec: {
                refX: 0,
                refY: 0
            }
        },
    },
    true // 强制覆盖注册
);


// 图层标准层级
window.CAD_LAYERS = {
    FRAME: -999,       // 最底层：A3 图框、标题栏、纸张底衬
    BACKGROUND: -500,  // 2D 安装板硬件层：底板、DIN 导轨、线槽（不参与框选）
    WIRES: 10,         // 次底层：动力回路导线、控制线
    JUNCTION: 20,      // 中间层：T 型汇合打点圆点
    COMPONENTS: 100,   // 上层：断路器、接触器、继电器等电气元件（新放置的永远在最上）
    ANNOTATION: 200,   // 最顶层：悬浮说明卡片、临时高亮红框
    LAYER_MAX: 900,    // 普通元件层级上限，保证永远低于汇合点(1000)
};


// 导线默认颜色
// 未定义电位的导线一律使用中性工程蓝；红/绿/黄/黑/黄绿 全部留给电位配色，
// 否则 "L1 相红线" 与 "未定义红线" 无法区分。

window.WIRE_DEFAULT_STROKE = "#38BDF8";

// 电位配色表（用户需求 · Round 5 修订）：
//   三相（L1/L2/L3）→ 黄 / 绿 / 红   ★ 中国/EPLAN 惯用序，**不是** IEC 的红绿黄
//   单相（L/N + PE）→ 红 / 黑 / 黄绿虚线
//   · N 为蓝色（#2563EB）：黑色在深色画布上完全看不见（Round 6 需求 4 改蓝）；
//   · PE 为**黄绿虚线**（dash 字段 → paintWirePotential 写 line/strokeDasharray）。
window.POTENTIAL_COLORS = {
    NONE: { label: "未定义", stroke: window.WIRE_DEFAULT_STROKE, dark: false },
    L1: { label: "L1 相", stroke: "#EAB308", dark: false },      // 黄
    L2: { label: "L2 相", stroke: "#22C55E", dark: false },      // 绿
    L3: { label: "L3 相", stroke: "#EF4444", dark: false },      // 红
    L: { label: "L 火线", stroke: "#EF4444", dark: false },
    // ★ Round 6 需求 4：「N 线使用蓝色，在黑色背景下看不清」——
    //   IEC 60446 规定中性导线为蓝色（BU），且画布是深色底（#0A0E1A），
    //   纯黑 #000000 与背景融为一体 → 改为高对比的宝蓝 #2563EB，
    //   既符合"中性线=蓝"的规范色码，又能与默认导线蓝 #38BDF8 明确区分。
    N: { label: "N 零线", stroke: "#2563EB", dark: false },
    PE: { label: "PE 接地", stroke: "#A3E635", dark: false, dash: "6,4" }, // 黄绿虚线
};

// ★ 直流电位补充配色（Round 5）：
//   POTENTIAL_COLORS 只收录"交流相位"（L1/L2/L3/L/N/PE），直流分配页（24V / 0V 母线）
//   的电位名不在这张表里。此前它们落到 normalizePotential 的 "NONE" 分支 →
//   电位定义点既不按电位配色、导线也不着色（"总进线用了电位定义点却看不出颜色"）。
//   这里单列一表，结构与交流表同构（label / stroke / dark），
//   由 getPotentialStroke / potentialThemeColor / normalizePotential 一并查询。
window.POTENTIAL_DC_COLORS = {
    "+24V": { label: "+24V 正极", stroke: "#EF4444", dark: false },  // 红
    "0V": { label: "0V 负极", stroke: "#06B6D4", dark: false },      // 青
};

// 电位优先级：一根导线同时连到多种电位端子时，按此顺序裁定（PE 最高，保证接地不被相线覆盖）
window.POTENTIAL_PRIORITY = ["PE", "N", "L3", "L2", "L1", "L", "0V", "+24V"];

// 可选电位清单，供 WPF 下拉框使用
window.POTENTIAL_OPTIONS = [
    { value: "NONE", label: "未定义" },
    { value: "L1", label: "L1 相（黄）" },
    { value: "L2", label: "L2 相（绿）" },
    { value: "L3", label: "L3 相（红）" },
    { value: "L", label: "L 火线（红）" },
    { value: "N", label: "N 零线（蓝）" },
    { value: "PE", label: "PE 接地（黄绿虚线）" },
    { value: "+24V", label: "+24V 正极（红）" },
    { value: "0V", label: "0V 负极（青）" },
];

// 统一电位色查询：交流表 → 直流补充表 → 默认工程蓝
window.getPotentialStroke = function (potential) {
    const key = String(potential || "NONE").toUpperCase();
    const item = window.POTENTIAL_COLORS[key] || window.POTENTIAL_DC_COLORS[key];
    return item ? item.stroke : window.WIRE_DEFAULT_STROKE;
};

// 电位显示名（用于端子上的小标签）
window.getPotentialLabel = function (potential) {
    const key = String(potential || "NONE").toUpperCase();
    if (key === "NONE") return "";
    const item = window.POTENTIAL_COLORS[key] || window.POTENTIAL_DC_COLORS[key];
    return item ? item.label.split(" ")[0] : key;
};



// ★ 安全写回工具：X6 的 cell.setData(obj) 是"整体替换"而不是"合并"。
//
//   踩过的坑：cell.setData({ label: "FR2" }) 会把 symbolType / attributes /
//   strip / number / potential / baseWidth 等全部抹掉 ——
//   元件"改一次位号或按一次 Tab 旋转就失去身份"，进而导致：
//     · 端子丢掉 symbolType:Terminal → 电位配色、批量分配全部失效
//     · 元件丢掉 baseWidth → 缩放失控、端口错位
//     · 存盘后 markup 无法水合
//   所以：凡是"只改 data 里的某几个字段"，一律走 mergeCellData。

window.mergeCellData = function (cell, patch) {
    if (!cell || typeof cell.getData !== "function") return null;

    const data = cell.getData() || {};
    let changed = false;
    Object.keys(patch || {}).forEach((k) => {
        if (data[k] !== patch[k]) { data[k] = patch[k]; changed = true; }
    });

    if (changed) cell.setData(data);
    return data;
};


// 背景层元件自增序号（保持同层内的先后顺序）
window._bgLayerSeq = 0;
// 加载图纸期间冻结自动层级分配，保证用户手工调整过的层级不被覆盖
window._suppressLayerAutoAssign = false;

// 下一个可用的"普通元件"层级：永远大于现有元件，实现"新放置的浮在最上层"
window.nextComponentZIndex = function () {
    let maxZ = window.CAD_LAYERS.COMPONENTS - 1;
    graph.getNodes().forEach((n) => {
        const z = n.getZIndex();
        if (typeof z === "number" && isFinite(z) &&
            z >= window.CAD_LAYERS.COMPONENTS && z < window.CAD_LAYERS.LAYER_MAX) {
            maxZ = Math.max(maxZ, z);
        }
    });
    return Math.min(window.CAD_LAYERS.LAYER_MAX, maxZ + 1);
};

// 统一获取当前选中的图元集合。
// X6 3.x 的选区 API 挂在 selection 插件上，graph 本身不保证有 getSelectedCells，
// 这里做多路兜底，避免因版本差异导致"层级调整 / Tab 旋转"对多选失效。
window.getSelectedNodeCells = function (nodesOnly) {
    const wantNodesOnly = nodesOnly !== false;
    const pick = (list) => {
        const arr = Array.isArray(list) ? list : (list && typeof list.toArray === "function" ? list.toArray() : []);
        return wantNodesOnly ? arr.filter((c) => c && c.isNode && c.isNode()) : arr.filter(Boolean);
    };

    try {
        const sel = graph.getPlugin && graph.getPlugin("selection");
        if (sel) {
            if (typeof sel.getSelectedCells === "function") {
                const got = pick(sel.getSelectedCells());
                if (got.length) return got;
            }
            // 兼容内部实现：选择集就是一个 X6 Collection
            if (sel.selectionImpl && typeof sel.selectionImpl.getCells === "function") {
                const got = pick(sel.selectionImpl.getCells());
                if (got.length) return got;
            }
        }
    } catch (e) { /* 忽略 */ }

    try {
        if (typeof graph.getSelectedCells === "function") {
            const got = pick(graph.getSelectedCells());
            if (got.length) return got;
        }
    } catch (e) { /* 忽略 */ }

    return [];
};


// C# 启动 WebView2 导航完成后调用一次，把内置+自定义模板统一下发，解析并缓存 JSON markup 
window.loadSymbolLibrary = function(templatesJson) {
    let templates;
    try {
        templates = JSON.parse(templatesJson);
    } catch (err) {
        console.error("loadSymbolLibrary JSON 解析失败:", err, templatesJson);
        return;
    }

    templates.forEach(t => {
        if (t.svgMarkup && t.svgMarkup.trim()) {
            // 有 SVG：CAD 导入元件，走绝对坐标端口
            const jsonMarkup = svgStringToJsonMarkup(t.svgMarkup);
            if (!jsonMarkup) {
                console.warn("元件跳过（markup 解析失败）:", t.id);
                return;
            }
            window.SYMBOL_DEFS[t.id] = {
                width: t.width,
                height: t.height,
                color: t.color || "#3B82F6",
                custom: true,
                markup: jsonMarkup,
                pins: (t.ports || []).map(p => ({ id: p.id, x: p.x, y: p.y })),
                attributes: t.attributes || {}, // ← 新增
                textScale: t.textScale ?? 1, // 新增
            };
        } else {
            // 没有 SVG：手动创建 / 外部导入的简化元件，走通用矩形渲染
            const bySide = { top: [], bottom: [], left: [], right: [] };
            (t.ports || []).forEach(p => {
                const side = ["top", "bottom", "left", "right"].includes(p.group) ? p.group : "bottom";
                bySide[side].push(p.id);
            });

            window.SYMBOL_DEFS[t.id] = {
                width: t.width || 100,
                height: t.height || 60,
                color: t.color || "#3B82F6",
                manual: true,
                label: t.name,
                portsBySide: bySide,
            };
        }
    });
};


// ★★ 符号库「JSON 驱动」共享状态 —— 唯一真源在宿主（Components/library.manifest.json）
//
//   背景：符号库对话框（11.shortcuts.js）的 NAME_MAP / GRAPH_NAME_MAP / KIND_TABS /
//         CATEGORY_ORDER，以及 2D 机柜布局的 PANEL_DEVICE_MAP，原先全部硬编码在 JS 里；
//         新增一个元件就必须回来改前端。现在宿主把清单整份下发，
//         前端只保留"内置默认值"作为兜底，清单里有什么就用什么。
//
//   本对象**必须定义在 1.graph.js**（最早加载，所有探针页都包含它）：
//     · 11.shortcuts.js（清单消费方，最晚一个消费）
//     · 5.interactions.js（__symbolKindOf / PANEL_DEVICE_MAP）
//   都只需要在运行时读它，于是不依赖脚本加载顺序。

window.SYMBOL_LIBRARY_STATE = {
    kindTabs: null,        // [{kind,glyph,title}] or null = 用内置默认
    categoryOrder: null,   // [string] or null = 用内置默认
    kindOverrides: {},     // id -> "schematic|graphic|system"（最高优先级，覆盖 Id 前缀规则）
    symbolMeta: {},        // id -> {name, category, kind}
    panelDeviceMap: {},    // id -> {def, rail, device, strip}
    cablePresets: null,    // [string]
};

// 由 11.shortcuts.js 的符号库对话框注册：清单更新后立即重绘已打开的对话框
window.__refreshSymbolLibraryDialog = null;

/**
 * 宿主下发符号库清单（Components/library.manifest.json）。
 * 整份替换（不是增量合并）—— 宿主侧才是真源，前端不做二次推断。
 */
window.applySymbolManifest = function (manifestJson) {
    var m = manifestJson;
    if (typeof m === "string") {
        try { m = JSON.parse(m); } catch (err) {
            console.error("applySymbolManifest JSON 解析失败:", err);
            return null;
        }
    }
    if (!m || typeof m !== "object") return null;

    var st = window.SYMBOL_LIBRARY_STATE;

    if (Array.isArray(m.kindTabs) && m.kindTabs.length) {
        st.kindTabs = m.kindTabs.filter(function (t) { return t && t.kind; });
    }
    if (Array.isArray(m.categoryOrder) && m.categoryOrder.length) {
        st.categoryOrder = m.categoryOrder.slice();
    }

    // 符号元数据 + 种类覆盖（整份替换）
    var meta = {};
    var kinds = {};
    var list = Array.isArray(m.symbols) ? m.symbols : [];
    list.forEach(function (s) {
        if (!s || !s.id) return;
        meta[s.id] = { name: s.name || "", category: s.category || "", kind: s.kind || "" };
        if (s.kind) kinds[s.id] = s.kind;
    });
    st.symbolMeta = meta;
    st.kindOverrides = kinds;

    // 2D 机柜布局映射（整份替换；前端内置表只作兜底）
    var pdm = {};
    if (m.panelDeviceMap && typeof m.panelDeviceMap === "object") {
        Object.keys(m.panelDeviceMap).forEach(function (k) {
            var v = m.panelDeviceMap[k];
            if (!v || !v.def) return;
            pdm[k] = { def: v.def, rail: v.rail || 0, device: !!v.device, strip: !!v.strip };
        });
    }
    st.panelDeviceMap = pdm;

    if (Array.isArray(m.cablePresets) && m.cablePresets.length) {
        st.cablePresets = m.cablePresets.slice();
        // 电缆规格候选以清单为准（宿主 UI 上的可编辑列表随后会再覆盖一次，顺序保证一致）
        if (typeof window.setCablePresets === "function") window.setCablePresets(st.cablePresets);
    }

    if (typeof window.__refreshSymbolLibraryDialog === "function") {
        try { window.__refreshSymbolLibraryDialog(); } catch (err) { /* 对话框未打开 */ }
    }

    var result = {
        kindTabs: st.kindTabs ? st.kindTabs.length : 0,
        categoryOrder: st.categoryOrder ? st.categoryOrder.length : 0,
        symbols: list.length,
        kindOverrides: Object.keys(kinds).length,
        panelDeviceMap: Object.keys(pdm).length
    };
    console.log("[符号库清单] 已应用:", result);
    return result;
};

/**
 * 原理图符号 Id → 2D 物理器件映射 {def, rail, device, strip}。
 *   ★ 宿主符号库清单（JSON）优先；前端内置 PANEL_DEVICE_MAP 兜底（保证离线/未下发时行为不变）。
 *   返回 null = 该符号没有物理对应物（电机/导线/标注等），不参与 2D 布局生成。
 */
window.getPanelDeviceMapping = function (symbolType) {
    var id = String(symbolType || "");
    if (!id) return null;

    var st = window.SYMBOL_LIBRARY_STATE;
    if (st && st.panelDeviceMap && Object.prototype.hasOwnProperty.call(st.panelDeviceMap, id)) {
        return st.panelDeviceMap[id];
    }
    var base = window.PANEL_DEVICE_MAP;
    return (base && base[id]) ? base[id] : null;
};


// ★ 端口端子号（端口标签）排版规则 —— 唯一权威定义
//
//   ── 标准元件（断路器 / 触点 / 线圈 / 端子…）──────────────────────────
//     端子号**绝不允许压住导线**，一律"垂直于引线"让开：
//       · 引线在世界坐标里竖直 → 端子号整段落在导线【右侧】，向右延伸
//       · 引线在世界坐标里水平 → 端子号落在导线【上方】，沿端口轴居中
//
//   ── 矩形元件（PLC / 变频器 / 手动创建 / GenericCustom）──────────────
//     矩形框线就是"边线"，端子号必须落在【框内】并与端口轴对齐（居中）：
//       世界顶边端口 → 正下方居中    世界底边端口 → 正上方居中
//       世界左边端口 → 正右方        世界右边端口 → 正左方
//
//   ★ 关键机制（踩过两次坑，改这里之前务必看懂）：
//     X6 端口标签的变换链是
//         world = R(节点角度) ∘ [ translate(px,py) ∘ rotate(-节点角度) ]
//     其中 rotate(-节点角度) 是本文件 applyPortTextUpright() 追加的"文字摆正"。
//     两者相消后可得一条极有用的结论：
//         ★ 文字在世界坐标里的最终位置 = 锚点 + 文字自己的本地偏移
//     于是：
//       1) 文字【延伸到哪边】只由 text-anchor 决定，与节点角度无关：
//            start → 自锚点向世界 +x 延伸     end → 向世界 -x 延伸
//            middle → 以锚点为中心（旋转不变，最稳）
//       2) 锚点 = R(角度)·(px,py) + 端口，所以"想要的世界偏移"必须按角度反推：
//            (px,py) = R(-角度) · 世界偏移
//     ⚠ 只反推偏移、却沿用方向名带来的默认 text-anchor，就会连环踩坑：
//        · 180°：偏移已摆到右侧，但 end 锚点让文字【反向延伸】，整段压回端口圆
//                （实测 tL-cx 只剩 1.11，端口半径 3.5 → 明显压端子）
//        · 270°：偏移已摆到右侧，但 middle 锚点让文字【骑在偏移线上】，横向压圆
//     所以这里**按"文字该往哪边延伸"挑预设**，而不是按方向名照搬：
//        向右延伸 → 预设 right(start)   向左延伸 → 预设 left(end)
//        轴向居中 → 预设 top / bottom(middle)
//     挑选依据一律是"世界方位"（世界顶/底边＝引线竖直），四种角度表现才一致。
//
//   X6 内置端口标签布局（ug）：
//     right→x:+15 / start    top→（无 y 垫）/ middle
//     left →x:-15 / end      bottom→y:.6em / middle
//   传 label.position.args={x,y} 即可覆盖内置间距（args 优先于基准值）。

window.PORT_LABEL_GAP = 6;      // 标准元件·引线竖直：端子号起点与端口圆心净距
window.PORT_LABEL_GAP_H = 8;    // 标准元件·引线水平：端口圆心到文字底边的净距（含半高）
window.MODULE_LABEL_GAP = 10;   // 矩形元件·顶/底边：端子号与端口圆心净距（文字整段跨在偏移线上，需含半高）
window.MODULE_LABEL_GAP_SIDE = 6; // 矩形元件·左/右边：端子号自端口向框内延伸的起点净距

// 方向 → 偏移量。
// ★ 必须把 x / y 两个分量都写全：X6 解析端口标签时会把
//   "端口组 label.position.args" 与 "端口自身 label.position.args" 做**深合并**，
//   只写一个分量会被旧值残留污染（实测"90° 标签跑到下方"就是这个坑）。
window.PORT_LABEL_ARGS = {
    right: g => ({ x: g, y: 0 }),
    left: g => ({ x: -g, y: 0 }),
    top: g => ({ x: 0, y: -g }),
    bottom: g => ({ x: 0, y: g }),
};

// 矩形元件：端口本地方位 → 预设名（0° 的静态默认；实际由 applyPortLabelPlacement 按角度纠偏）
window.MODULE_PORT_LABEL = { top: "bottom", bottom: "top", left: "right", right: "left" };

// 顺时针旋转一个方位（按 90° 步进）
const PORT_EDGE_CW = { top: "right", right: "bottom", bottom: "left", left: "top" };
function rotatePortEdge(edge, quarters, table) {
    let e = edge;
    const q = ((Math.round(quarters) % 4) + 4) % 4;
    for (let i = 0; i < q; i += 1) e = table[e];
    return e;
}

// 世界向量 → 本地向量（R(-角度)）；q = 节点角度 / 90
function worldVecToLocal(x, y, quarters) {
    const q = ((Math.round(quarters) % 4) + 4) % 4;
    if (q === 0) return { x: x, y: y };
    if (q === 1) return { x: y, y: -x };
    if (q === 2) return { x: -x, y: -y };
    return { x: -y, y: x };
}


// ★ 矩形元件判定：本体是一条铺满节点的 rect（模块框），端口就贴在框线上。
//   这类元件的端子号必须朝【框内】—— 落在框外会被框线 / 导线切成两半。

function isRectBodySymbol(type) {
    const def = window.SYMBOL_DEFS && window.SYMBOL_DEFS[type];
    if (!def) return false;
    if (def.__rectBody !== undefined) return def.__rectBody;
    let res = false;
    try {
        const hasRect = (def.markup || []).some(m =>
            m.tagName === "rect" && (m.selector === "body" || m.selector === "bg"));
        if (hasRect) {
            const at = (typeof def.attrs === "function") ? (def.attrs(def.color) || {}) : (def.attrs || {});
            const body = at.body || at.bg || {};
            const W = Number(def.width) || 0;
            const H = Number(def.height) || 0;
            res = W > 0 && H > 0 && Number(body.width) >= W * 0.85 && Number(body.height) >= H * 0.85;
        }
    } catch (e) { res = false; }
    def.__rectBody = res;
    return res;
}
window.isRectBodySymbol = isRectBodySymbol;

function isRectElement(cell, data) {
    const d = data || (cell && cell.getData && cell.getData()) || {};
    if (d.symbolType === "GenericCustom") return true;
    if (isRectBodySymbol(d.symbolType)) return true;
    return cellHasRectShell(cell);
}
window.isRectElement = isRectElement;

// 运行时兜底：有些矩形元件的本体不是 rect，而是一条画满节点的 path 外框
//   （例：PLC_CPU_SR30 的 `border` path）。用渲染后的本体 bbox 与节点尺寸比对，
//   覆盖 ≥85% 就算"矩形元件"。
//   ★ 缓存只认"已经渲染出子节点"的那一次结果：view:render 最早几帧 DOM 还没铺开，
//     那时算出来的 false 是假阴性，缓存住就会让整个元件永远走错规则。
const RECT_SHELL_SELECTORS = ["body", "bg", "border", "frame", "shell", "panel"];
function cellHasRectShell(cell) {
    if (!cell || !cell.getSize) return false;
    let size = null;
    try { size = cell.getSize(); } catch (e) { return false; }
    if (!size || !size.width || !size.height) return false;
    const key = Math.round(size.width) + "x" + Math.round(size.height);
    if (cell.__rectShellKey === key) return cell.__rectShellRes;

    let res = false;
    const view = (typeof graph !== "undefined" && graph.findViewByCell) ? graph.findViewByCell(cell) : null;
    const rendered = !!(view && view.container && view.container.childElementCount > 0);
    if (view && view.findOne) {
        for (let i = 0; i < RECT_SHELL_SELECTORS.length && !res; i += 1) {
            let el = null;
            try { el = view.findOne(RECT_SHELL_SELECTORS[i]); } catch (e) { el = null; }
            if (!el || typeof el.getBBox !== "function") continue;
            const tag = String(el.tagName || "").toLowerCase();
            // 只认"方框类"图元，圆形本体的元件（电机等）不能误判成矩形元件
            if (tag !== "rect" && tag !== "path") continue;
            let bb = null;
            try { bb = el.getBBox(); } catch (e) { bb = null; }
            if (!bb || !bb.width || !bb.height) continue;
            res = bb.width >= size.width * 0.85 && bb.height >= size.height * 0.85;
        }
    }
    // ★ 只缓存"已渲染完成"的那一次；否则会把 view:render 首帧的假阴性钉死
    if (res || rendered) {
        cell.__rectShellKey = key;
        cell.__rectShellRes = res;
    }
    return res;
}
window.cellHasRectShell = cellHasRectShell;

// 由端口分组名 / 端口坐标，判断该端口处在元件的哪条边上（本地方位）
function portLocalEdge(cell, port) {
    const g = String((port && port.group) || "");
    let m = /^(top|bottom|left|right)_port$/.exec(g);
    if (m) return m[1];
    // 矩形元件端口组（mod_*）同样参与排版纠偏
    m = /^mod_(top|bottom|left|right)$/.exec(g);
    if (m) return m[1];
    // 辅助连接件（端子 / T 节点 / 中断点 / 跨接件）：没有排版规则
    if (g === "aux_port" || g === "interruption_port") return null;
    if (g === "abs") {
        // CAD 导入元件：按端口坐标找最近的一条边
        let size = { width: 0, height: 0 };
        try { size = cell.getSize(); } catch (e) { return null; }
        const a = (port && port.args) || {};
        const x = Number(a.x) || 0;
        const y = Number(a.y) || 0;
        const d = {
            top: Math.abs(y),
            bottom: Math.abs(size.height - y),
            left: Math.abs(x),
            right: Math.abs(size.width - x),
        };
        let best = "top";
        ["top", "bottom", "left", "right"].forEach(k => { if (d[k] < d[best]) best = k; });
        return best;
    }
    return null;
}

// ── 矩形元件端子号的"沿边让位"几何 ─────────────────────────────────────────
// 矩形元件的端子号虽然朝框内排版，但模块四角常常同时有【两条边】的端口：
//   · 左/右边端子号是横向文字 → 会被【顶/底边贴角的端口圆】从上方/下方压住
//   · 顶/底边端子号是居中文字 → 会被【左/右边贴角的端口圆】从侧面压住
// 压住的量只有几像素，但端口圆是实心白底，会实实在在挖掉字角，肉眼能看出。
//
// 让位规则：端子号只允许【沿它自己所在的那条边滑动】，滑到离框的两个邻边都有
//   MODULE_LABEL_MARGIN 净距为止。端口圆心就落在框边上、向内鼓出一个半径，
//   所以净距取「端口半径 + 判定余量」正好能把贴角的那颗圆让开。
//   ★ 只沿边滑动、不改变"垂直于边的偏移"，因此
//       顶/底边端子号依然水平居中、左/右边端子号依然贴端口起排，
//     只是离角太近时整体内移几个像素（实测内移量 ≤ 4px，肉眼几乎无感）。
window.MODULE_LABEL_MARGIN = 4.5;   // = 端口圆半径 4 + 判定余量 0.5（随元件缩放会同步放大，见 portVisualScale）
window.MODULE_LABEL_FONT = 3.5;     // 矩形元件端子号字号（与 makePortGroup 保持一致）
window.PORT_LABEL_FONT = 3.5;       // 端口标签默认字号（需求：所有端口标签默认 3.5）
// ★ 端口圆半径的**唯一真源**（普通元件 top/bottom/left/right_port 与矩形元件 mod_* 共用）。
//   旧实现：矩形元件读本常量(=4)，普通元件却在 buildPortsConfig 里硬编码 3.5 ——
//   两套值不一致，且直径达端子号字高（3.5）的 2 倍，两个近距离端口会叠成一团、
//   把元件位号（如 U1）整块盖住。用户需求："端口直径太大，允许统一修改端口大小"。
window.PORT_CIRCLE_R = 0.5;
// ★★ 符号级覆盖：符号定义里写 `portCircleR`（如 PLC_Distributed_DI/DQ/AI/AQ = 2）
//   即可只放大该符号的端口圆，全局默认不受影响。三处配合，缺一不可：
//   ① buildPortsConfig 把它写进**端口级** `attrs.circle.r`（端口级覆盖组配置）；
//   ② normalizeDistributedIoLayout 在 `view:render` 后按定义归一旧快照（铁律 70/79）；
//   ③ applyPortVisualScale / setPortCircleRadius 主动跳过这些符号，防两套算法互踩。
// 统一调整入口：改值 + 全图端口即时重绘（宿主 / 属性面板 / 控制台均可调用）。
window.setPortCircleRadius = function (r) {
    const v = Number(r);
    if (!isFinite(v) || v <= 0) return window.PORT_CIRCLE_R;
    window.PORT_CIRCLE_R = v;
    const g = window.graph;
    if (g && typeof g.getNodes === "function") {
        g.getNodes().forEach(function (n) {
            if (!n || typeof n.getPorts !== "function") return;
            // ★ 声明了符号级 `portCircleR` 的元件不归全局值管（分布式 PLC IO 等）：
            //   跳过它们，否则"统一改半径"会把符号自己定的大小冲掉。
            const d = (n.getData && n.getData()) || {};
            const def = window.SYMBOL_DEFS && window.SYMBOL_DEFS[d.symbolType];
            const own = Number(def && def.portCircleR);
            if (isFinite(own) && own > 0) return;
            (n.getPorts() || []).forEach(function (p) {
                try { n.portProp(p.id, "attrs/circle/r", v); } catch (e) { /* 忽略 */ }
            });
        });
    }
    return v;
};
// 左/右边端子号用的是带 y=".3em" 的 start/end 预设 → 文字中心比端口中心高约 0.14em
const LABEL_SIDE_LIFT = 0.14;

// 端子号尺寸：优先量【真实渲染出来的 <text>】（字体、字距与最终呈现完全一致），
//   首帧 DOM 未就绪量不到时退回按字号粗估（估宽偏保守，只会让让位早一点发生）。
//   同一个文字尺寸只量一次，缓存复用；粗估值不入缓存，等 DOM 就绪后自然被真实值顶替。
const __portLabelSize = new Map();
function portLabelSizeFromDom(cell) {
    const out = new Map();
    try {
        const view = graph.findViewByCell ? graph.findViewByCell(cell) : null;
        const cont = view && view.container;
        if (!cont) return out;
        const z = (typeof graph.zoom === "function" ? graph.zoom() : 1) || 1;
        cont.querySelectorAll(".x6-port text").forEach(el => {
            const t = el.textContent || "";
            if (!t || out.has(t)) return;
            const r = el.getBoundingClientRect ? el.getBoundingClientRect() : null;
            if (r && r.width > 0 && r.height > 0) out.set(t, { w: r.width / z, h: r.height / z });
        });
    } catch (e) { /* 首帧 DOM 未就绪 → 返回空表 */ }
    return out;
}
function portLabelSize(text, domSize) {
    const t = String(text == null ? "" : text);
    const key = window.MODULE_LABEL_FONT + "|" + t;
    const cached = __portLabelSize.get(key);
    if (cached) return cached;
    const measured = domSize && domSize.get(t);
    if (measured) {
        __portLabelSize.set(key, measured);
        return measured;
    }
    const fs = window.MODULE_LABEL_FONT;
    return { w: 0.62 * fs * t.length, h: 1.35 * fs };
}
function portLabelText(p) {
    const at = (p && p.attrs && p.attrs.text) || null;
    if (at && at.text) return at.text;
    return (p && p.id) || "";
}

// 节点的【世界】包围盒。
//   ★ 不要用 cell.getBBox()：X6 返回的是【未旋转】的本地矩形，90°/270° 时长宽不会互换。
//     而"端子号离框的哪条边有多远"必须按旋转后的世界框来算。
//     节点是绕自身 box 中心旋转的 → 中心不变，奇数次 90° 时长宽互换。
function nodeWorldBox(cell) {
    try {
        const pos = cell.getPosition();
        const sz = cell.getSize();
        if (!pos || !sz || !sz.width || !sz.height) return null;
        const q = ((Math.round(((cell.getAngle ? cell.getAngle() : 0) || 0) / 90) % 4) + 4) % 4;
        const odd = (q % 2) !== 0;
        const w = odd ? sz.height : sz.width;
        const h = odd ? sz.width : sz.height;
        const cx = pos.x + sz.width / 2;
        const cy = pos.y + sz.height / 2;
        return { x: cx - w / 2, y: cy - h / 2, width: w, height: h };
    } catch (e) { return null; }
}

// 端口圆心的世界坐标。
//   ★ 千万不要读 port.args 当位置：symboldef 里的 ports[].xs/ys 只是【声明值】，
//     X6 的端口组会把组内端口沿该边【均布】（首尾各留半个间距），渲染出来并不等于 args。
//     例：VF 顶部声明 x=30/70/110/150，实际落在 23/68/113/158。
//   这里把端口圆的屏幕中心用 clientToGraph 换算回世界坐标 —— 端口位置不随端子号
//   排版改变，量出来是稳定的，因此"沿边让位"的结果可复现、不会来回抖。
// 屏幕坐标（CSS px，getBoundingClientRect 那一套）→ 图/世界坐标。
//   ★ 用画布 viewport 的 getScreenCTM() 求逆，而不是 graph.clientToGraph：
//     后者在画布被缩放/平移过之后和 model 坐标对不上（实测 zoom=4 时偏差上千像素），
//     会把端子号整体甩到画布外面去。getScreenCTM 与 getBoundingClientRect 同源，
//     带 DPR、缩放、平移都自洽。
function worldFromClient(x, y) {
    try {
        const cont = graph.container;
        const svg = cont && cont.querySelector ? cont.querySelector("svg.x6-graph-svg") : null;
        const vp = svg && svg.querySelector ? svg.querySelector(".x6-graph-svg-viewport") : null;
        const el = vp || svg;
        if (!el || typeof el.getScreenCTM !== "function") return null;
        const ctm = el.getScreenCTM();
        if (!ctm || typeof ctm.inverse !== "function") return null;
        const p = new DOMPoint(x, y).matrixTransform(ctm.inverse());
        if (!p || !isFinite(p.x) || !isFinite(p.y)) return null;
        return { x: p.x, y: p.y };
    } catch (e) { return null; }
}

function portCentersFromDom(cell) {
    const out = new Map();
    try {
        const view = graph.findViewByCell ? graph.findViewByCell(cell) : null;
        const cont = view && view.container;
        if (!cont) return out;
        cont.querySelectorAll(".x6-port").forEach(el => {
            const cir = el.querySelector("circle");
            if (!cir) return;
            // X6 把端口 id 写在【内层 circle】的 port 属性上
            const id = cir.getAttribute("port") || el.getAttribute("port") || "";
            if (!id || out.has(id)) return;
            const r = cir.getBoundingClientRect ? cir.getBoundingClientRect() : null;
            if (!r || !r.width) return;
            const p = worldFromClient(r.left + r.width / 2, r.top + r.height / 2);
            if (p) out.set(id, { cx: p.x, cy: p.y });
        });
    } catch (e) { /* 首帧 DOM 未就绪 → 返回空表（下一帧 view:render 会再来） */ }
    return out;
}

// 依据"端口方位 + 节点角度"重算端子号布局。
//   预设名按"文字该往哪边延伸"挑（见文件头的机制说明），偏移量按角度反推成世界方向。
//   幂等：目标与现状一致就不写回，避免 portProp 触发无意义的重绘循环。

// ★ 端口视觉缩放系数（与 5.interactions.js 的 applyPortVisualScale 同一套算法）
//   元件放大时：端口圆半径 r、端子号字号 fontSize 都乘这个系数（字号"随元件缩放"）；
//   而端子号离端口的净距、让位余量必须【跟着一起放大】，
//   否则元件放大 2 倍后半径变 8、间距还是 6 → 端子号又被端口圆压住（第 2 轮修过的老问题）。

function portVisualScale(cell) {
    if (!cell) return 1;
    if (typeof isContentScalable === "function" && !isContentScalable(cell)) return 1;
    const d = (cell.getData && cell.getData()) || {};
    const legacy = Number(d.currentScale);
    const ok = isFinite(legacy) && legacy > 0;
    let sx = Number(d.scaleX);
    let sy = Number(d.scaleY);
    if (!isFinite(sx) || sx <= 0) sx = ok ? legacy : 1;
    if (!isFinite(sy) || sy <= 0) sy = ok ? legacy : 1;
    return (sx + sy) / 2;
}
window.portVisualScale = portVisualScale;

function applyPortLabelPlacement(cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return;

    let ports = [];
    try { ports = cell.getPorts ? (cell.getPorts() || []) : []; } catch (e) { return; }
    if (!ports.length) return;

    const inside = isRectElement(cell);
    const angle = (typeof cell.getAngle === "function" ? cell.getAngle() : 0) || 0;
    const q = angle / 90;

    // 所有间距都乘上端口视觉缩放系数（基准值 = scale 1 时调好的手感）
    const vs = portVisualScale(cell);
    const gapStd = window.PORT_LABEL_GAP * vs;
    const gapStdH = window.PORT_LABEL_GAP_H * vs;
    const gapMod = window.MODULE_LABEL_GAP * vs;
    const gapModSide = window.MODULE_LABEL_GAP_SIDE * vs;
    const effFont = window.MODULE_LABEL_FONT * vs;
    const margin = Math.max(2, window.PORT_CIRCLE_R * vs) + 0.5;

    // 矩形元件的"沿边让位"要用到框的世界 bbox 与端子号实测尺寸
    let box = null, domSize = null, portCenters = null;
    if (inside) {
        box = nodeWorldBox(cell);
        if (box && box.width > 0 && box.height > 0) {
            domSize = portLabelSizeFromDom(cell);
            portCenters = portCentersFromDom(cell);
        } else {
            box = null;
        }
    }

    ports.forEach(p => {
        const localEdge = portLocalEdge(cell, p);
        if (!localEdge) return;
        // 该端口在世界坐标里的方位 → 决定引线是竖直还是水平
        const worldEdge = rotatePortEdge(localEdge, q, PORT_EDGE_CW);

        let preset, wx, wy;
        if (inside) {
            // 矩形元件：朝框内、沿端口轴对齐
            //   · 顶/底边（文字整段骑在偏移线上）用"轴向居中"预设，间距要含文字半高
            //   · 左/右边（文字自端口向框内延伸）用 start/end 预设，间距只需让开端口中圆
            //     —— 这里刻意取得小（6），因为长端子号在窄模块里容易横向撞到角上的端口
            if (worldEdge === "top") { preset = "bottom"; wx = 0; wy = gapMod; }
            else if (worldEdge === "bottom") { preset = "top"; wx = 0; wy = -gapMod; }
            else if (worldEdge === "left") { preset = "right"; wx = gapModSide; wy = 0; }
            else { preset = "left"; wx = -gapModSide; wy = 0; }

            // ★ 沿边让位：端子号戳进邻边那颗"贴角端口圆"时，沿自己所在的边滑开
            const pc = portCenters && portCenters.get(p.id);
            // ★ 护栏：量到的端口中心必须落在框边上（端口本来就在框线上）。
            //   一旦坐标系换算错位（缩放 / DPR 出岔子），量出来的点会飞到框外很远，
            //   此时宁可不让位，也绝不能把端子号甩出画布。
            const bx = box && box.width > 0 ? box : null;
            const pcOnBox = !!(bx && pc)
                && pc.cx >= bx.x - 8 && pc.cx <= bx.x + bx.width + 8
                && pc.cy >= bx.y - 8 && pc.cy <= bx.y + bx.height + 8;
            if (bx && pcOnBox) {
                const size = portLabelSize(portLabelText(p), domSize);
                const M = margin;
                const hw = size.w / 2;
                const hh = size.h / 2;
                const boxL = bx.x + M, boxR = bx.x + bx.width - M;
                const boxT = bx.y + M, boxB = bx.y + bx.height - M;
                if (worldEdge === "top" || worldEdge === "bottom") {
                    // 顶/底边：文字沿端口轴水平居中 → 保持居中优先，沿世界 x 滑动让位
                    const l = pc.cx + wx - hw;
                    if (l < boxL) wx += boxL - l;
                    else if (l + hw * 2 > boxR) wx += boxR - (l + hw * 2);
                } else {
                    // 左/右边：文字自端口向框内延伸、垂直居中 → 沿世界 y 滑动让位
                    const lift = LABEL_SIDE_LIFT * effFont;
                    const t = pc.cy + wy - lift - hh;
                    if (t < boxT) wy += boxT - t;
                    else if (t + hh * 2 > boxB) wy += boxB - (t + hh * 2);
                    // 再沿世界 x 兜底：长端子号在窄模块里别顶出对边
                    const l = preset === "right" ? pc.cx + wx : pc.cx + wx - size.w;
                    if (l < boxL) wx += boxL - l;
                    else if (l + size.w > boxR) wx += boxR - (l + size.w);
                }
            }
        } else if (worldEdge === "top" || worldEdge === "bottom") {
            // 标准元件·引线竖直 → 端子号整段落在导线右侧（向右延伸，不压线）
            preset = "right"; wx = gapStd; wy = 0;
        } else {
            // 标准元件·引线水平 → 端子号落在导线上方并沿端口轴居中
            preset = "top"; wx = 0; wy = -gapStdH;
        }

        // ★ "世界偏移" → "本地偏移"（标签偏移会随节点角度一起转）
        const lo = worldVecToLocal(wx, wy, q);
        const cur = p.label && p.label.position;
        const ca = (cur && cur.args) || {};
        if (cur && cur.name === preset && Number(ca.x) === lo.x && Number(ca.y) === lo.y) return;
        try {
            cell.portProp(p.id, "label", {
                position: { name: preset, args: { x: lo.x, y: lo.y } },
            });
        } catch (e) { /* 老图元没有 label 槽位时忽略 */ }
    });
}
window.applyPortLabelPlacement = applyPortLabelPlacement;

// 统一刷新节点的端口排版（角度/尺寸/镜像变化后都要走一次）
function refreshPortLabelPlacement(cell) {
    applyPortLabelPlacement(cell);
    if (typeof requestAnimationFrame === "function") {
        requestAnimationFrame(() => applyPortLabelPlacement(cell));
    }
}
window.refreshPortLabelPlacement = refreshPortLabelPlacement;


// ★ 端口线颜色（需求：红 / 蓝 / 绿 / 橙 / 紫 / 黄 六色可改）
//
//   作用范围 = 【选中的元件】：
//     · 颜色写进单元数据 data.portLineColor → 随图纸 JSON 一起保存；
//     · 端口自己的 attrs/circle/stroke 是"逐端口覆盖"，端口组里声明的颜色不受影响；
//     · 选"默认色"时把【端口组里声明的颜色】原样写回去 ——
//       不能把属性删掉：删掉后 X6 会按缺省值渲染，端口圈直接消失。

window.PORT_LINE_COLORS = [
    { key: "red", label: "红", value: "#EF4444" },
    { key: "blue", label: "蓝", value: "#3B82F6" },
    { key: "green", label: "绿", value: "#22C55E" },
    { key: "orange", label: "橙", value: "#F97316" },
    { key: "purple", label: "紫", value: "#A855F7" },
    { key: "yellow", label: "黄", value: "#EAB308" },
];

// 端口组里声明的颜色（= 符号自带的"默认色"）
function portGroupStroke(cell, port) {
    let stroke = "#94A3B8";
    try {
        const groups = (cell.prop && cell.prop("ports/groups")) || {};
        const g = groups[port.group] || {};
        const s = g.attrs && g.attrs.circle ? g.attrs.circle.stroke : null;
        if (typeof s === "string" && s) stroke = s;
    } catch (e) { /* 端口组缺失时用兜底色 */ }
    return stroke;
}

function applyPortLineColor(cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return;
    const data = (cell.getData && cell.getData()) || {};
    const want = (typeof data.portLineColor === "string" && data.portLineColor) ? data.portLineColor : "";
    let ports = [];
    try { ports = cell.getPorts ? (cell.getPorts() || []) : []; } catch (e) { return; }

    ports.forEach(p => {
        const target = want || portGroupStroke(cell, p);
        const cur = p.attrs && p.attrs.circle ? p.attrs.circle.stroke : undefined;
        if (cur === target) return;
        try { cell.portProp(p.id, "attrs/circle/stroke", target); } catch (e) { }
    });
}
window.applyPortLineColor = applyPortLineColor;

// 给选中元件换端口线颜色；color 传 "" / null 表示恢复符号默认色
window.setPortLineColorToSelection = function (color) {
    const hex = (typeof color === "string" && color) ? color : "";
    const nodes = (typeof window.getSelectedNodeCells === "function")
        ? (window.getSelectedNodeCells(true) || [])
        : [];
    if (!nodes.length) {
        return { ok: false, count: 0, message: "请先选中要改端口线颜色的元件" };
    }
    nodes.forEach(cell => {
        const data = (cell.getData && cell.getData()) || {};
        if ((data.portLineColor || "") !== hex && typeof window.mergeCellData === "function") {
            window.mergeCellData(cell, { portLineColor: hex });
        }
        applyPortLineColor(cell);
    });
    const name = (window.PORT_LINE_COLORS.find(c => c.value === hex) || {}).label || "";
    return {
        ok: true,
        count: nodes.length,
        message: hex
            ? ("已把 " + nodes.length + " 个元件的端口线改为" + name + "色")
            : ("已把 " + nodes.length + " 个元件的端口线恢复为默认色"),
    };
};


// ★ 矩形模块端口标签升级（老图纸原地迁移）
//   老版本模块端口：组名 top/bottom/left/right + "标签甩在端口外侧、还带 dx:8"，
//   表现为端子号飘到模块外面甚至压在导线上。
//   新规则：标签一律朝模块内侧、沿端口轴向居中（顶→正下 / 底→正上 / 左→正右 / 右→正左）。
//   就地改端口组（保留原圆点颜色），不碰任何端口坐标 → 老导线一根都不断。

window.migrateModulePortLabels = function (cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return false;
    const data = (cell.getData && cell.getData()) || {};
    if (data.symbolType !== "GenericCustom") return false;

    const SIDES = ["top", "bottom", "left", "right"];
    let changed = false;

    (cell.getPorts ? cell.getPorts() : []).forEach(p => {
        const g = String(p.group || "");
        const side = g.indexOf("mod_") === 0 ? g.slice(4) : g;
        if (SIDES.indexOf(side) < 0) return;
        const dir = window.MODULE_PORT_LABEL[side];
        const wantGroup = "mod_" + side;
        if (g !== wantGroup) { cell.portProp(p.id, "group", wantGroup); changed = true; }
        const cur = p.label && p.label.position;
        if (!cur || cur.name !== dir) {
            cell.portProp(p.id, "label", {
                position: { name: dir, args: window.PORT_LABEL_ARGS[dir](window.MODULE_LABEL_GAP) },
            });
            changed = true;
        }
        // 清掉老组配置里那个把端子号推向外侧的 dx: 8（端口级 attrs 覆盖组配置）
        const tdx = p.attrs && p.attrs.text && p.attrs.text.dx;
        if (tdx) { cell.portProp(p.id, "attrs/text/dx", 0); changed = true; }
    });

    if (!changed) return false;

    // 端口组同步升级：保留原圆点颜色，换成"朝内侧"的标签规则，清掉旧的 dx/dy 偏移
    try {
        const groups = JSON.parse(JSON.stringify(cell.prop("ports/groups") || {}));
        SIDES.forEach(side => {
            const old = groups[side] || groups["mod_" + side] || {};
            const stroke = (old.attrs && old.attrs.circle && old.attrs.circle.stroke) || data.color || "#94A3B8";
            const next = makePortGroup(side, stroke);
            next.position = (old.position && old.position.name) || (typeof old.position === "string" ? old.position : side) || side;
            groups["mod_" + side] = next;
            delete groups[side];
        });
        cell.prop("ports/groups", groups);
    } catch (e) { /* 组结构异常时只保留端口级覆盖（兜底已足够） */ }

    return true;
};

// CAD 导入元件（绝对坐标端口）——
// ★ 端子号按"端口所在边"决定避让方向：顶/底边端口 → 引线右侧；左/右边端口 → 引线上方
function buildAbsolutePortsConfig(def) {
    const W = Number(def.width) || 0;
    const H = Number(def.height) || 0;
    return {
        groups: {
            abs: {
                position: "absolute",
                attrs: {
                    circle: { r: window.PORT_CIRCLE_R, magnet: true, stroke: def.color, strokeWidth: 0.5, fill: "transparent" },
                    text: { fontSize: window.PORT_LABEL_FONT, fill: "#94A3B8" },
                },
            },
        },
        items: (def.pins || []).map(p => {
            const d = {
                top: Math.abs(Number(p.y) || 0),
                bottom: Math.abs(H - (Number(p.y) || 0)),
                left: Math.abs(Number(p.x) || 0),
                right: Math.abs(W - (Number(p.x) || 0)),
            };
            let edge = "top";
            ["top", "bottom", "left", "right"].forEach(k => { if (d[k] < d[edge]) edge = k; });
            // 与 applyPortLabelPlacement() 的标准元件规则保持一致：
            //   引线竖直（顶/底边）→ 端子号整段落在导线右侧；引线水平（左/右边）→ 落在导线上方居中
            const vertical = (edge === "top" || edge === "bottom");
            const preset = vertical ? "right" : "top";
            const gap = vertical ? window.PORT_LABEL_GAP : window.PORT_LABEL_GAP_H;
            return {
                id: p.id,
                group: "abs",
                args: { x: p.x, y: p.y },
                attrs: { text: { text: p.id } },
                label: {
                    position: {
                        name: preset,
                        args: window.PORT_LABEL_ARGS[preset](gap),
                    },
                },
            };
        }),
    };
}

// 通用矩形元件（AI 临时生成 GenericCustom / 手动创建的元件）
// ★ 端子号放在模块内侧、沿端口轴向居中（顶→正下、底→正上、左→正右、右→正左）
function buildSidePortsConfig(def) {
    const groups = {
        mod_top: makePortGroup("top", def.color),
        mod_bottom: makePortGroup("bottom", def.color),
        mod_left: makePortGroup("left", def.color),
        mod_right: makePortGroup("right", def.color),
    };
    const groupName = {
        top: "mod_top",
        bottom: "mod_bottom",
        left: "mod_left",
        right: "mod_right",
    };
    const items = [];
    ["top", "bottom", "left", "right"].forEach(side => {
        const ids = def.portsBySide[side] || [];
        // ★ 这类元件没有声明坐标 → 按边等分合成，并吸附到 10 的倍数（需求：网格对齐）
        const along = synthEdgeCoords(side, ids.length, def);
        const vertical = (side === "left" || side === "right");
        ids.forEach((id, i) => {
            const v = along[Math.min(i, along.length - 1)];
            items.push({
                group: groupName[side],
                id,
                args: vertical
                    ? { x: side === "left" ? 0 : (Number(def.width) || 100), y: v }
                    : { x: v, y: side === "top" ? 0 : (Number(def.height) || 60) },
                attrs: { text: { text: id } },
            });
        });
    });
    return { groups, items };
}

// ★ 端口坐标必须落在当前网格步长的整数倍上（需求：网格对齐）。
//   只吸附【沿边方向】的坐标；垂直方向是"端口贴在框线上"的语义
//   （0 / width / height），必须原样保留，绝不能一起吸附。
function snap10(v) {
    const n = Number(v);
    if (!isFinite(n)) return NaN;
    return window.snapToGridStep(n);
}

// 没有声明坐标时（手动创建 / AI 生成的矩形模块）：把 count 个端口沿边等分，
// 吸附到 10 的倍数并居中；吸附后若撞在一起就依次向后推开，最后整体回退避免顶到角。
function synthEdgeCoords(edge, count, def) {
    const vertical = (edge === "left" || edge === "right");
    const L = Number(vertical ? def.height : def.width) || 100;
    const lo = 10;
    const hi = Math.max(lo, L - 10);
    const n = Math.max(1, Number(count) || 1);
    const vals = [];
    for (let i = 0; i < n; i += 1) {
        vals.push(Math.min(hi, Math.max(lo, snap10((L * (i + 1)) / (n + 1)))));
    }
    for (let i = 1; i < vals.length; i += 1) {
        if (vals[i] <= vals[i - 1]) vals[i] = vals[i - 1] + 10;
    }
    const over = vals.length ? vals[vals.length - 1] - hi : 0;
    if (over > 0) { for (let i = 0; i < vals.length; i += 1) vals[i] -= over; }
    return vals;
}

// 矩形模块端口的最终绝对坐标（声明值优先，缺失则按边等分合成）
function rectPortCoord(p, i, index, count, def) {
    const edge = ["top", "bottom", "left", "right"].indexOf(p.g) >= 0 ? p.g : "bottom";
    const vertical = (edge === "left" || edge === "right");
    const declared = Number((vertical ? p.ys : p.xs)?.[i]);
    let along;
    if (isFinite(declared)) {
        along = snap10(declared);
    } else {
        const list = synthEdgeCoords(edge, count, def);
        along = list[Math.min(index, list.length - 1)];
    }
    const across = Number((vertical ? p.xs : p.ys)?.[i]);
    if (vertical) {
        return {
            x: isFinite(across) ? across : (edge === "left" ? 0 : (Number(def.width) || 0)),
            y: along,
        };
    }
    return {
        x: along,
        y: isFinite(across) ? across : (edge === "top" ? 0 : (Number(def.height) || 0)),
    };
}

// 模块端口组：position 决定端口沿哪条边排布；label.position 决定端子号朝内侧避让
function makePortGroup(side, color) {
    const dir = window.MODULE_PORT_LABEL[side] || "bottom";
    // 顶/底边：端子号整段骑在偏移线上（middle 锚点），间距要含文字半高 → MODULE_LABEL_GAP
    // 左/右边：端子号自端口向框内延伸（start/end 锚点），间距只需让开端口圆
    //          → 刻意取小（MODULE_LABEL_GAP_SIDE），否则长端子号在窄模块里会横向撞到角上的端口圆
    const gap = (side === "left" || side === "right")
        ? window.MODULE_LABEL_GAP_SIDE
        : window.MODULE_LABEL_GAP;
    return {
        //  必须是 "absolute"，绝不能写 side（top/bottom/left/right）！
        //   X6 对"带几何 position 的端口组"会把端口【沿那条边重新均布】，
        //   端口自己声明的 args.x / args.y 被整条丢掉 ——
        //   实测 VF 明明声明 30/70/110/150，渲染出来却是 23/68/113/158，
        //   这就是"PLC / VF 端口没对齐网格"的真正原因。
        position: "absolute",
        label: {
            position: {
                name: dir,
                args: window.PORT_LABEL_ARGS[dir](gap),
            },
        },
        attrs: {
            // ★ 端口内部透明（只留一圈描边）：transparent 保留了命中面积，
            //   导线吸附 / 拉线的手感不受影响。
            //   ★★ 命中半径必须与 PORT_CIRCLE_R 解耦（修 2026-10-17 回归，同中断点组）：
            //      PORT_CIRCLE_R 是"视觉端口圆"半径（用户按审美设 0.5）；但本组的圆
            //      同时是拉线吸附的命中区（fill:transparent 不可见）——r=0.5 时目标
            //      侧命中区只有 1px，"从中断点拉线到元件端口无法自动吸附"。
            //      取两者较大值（与 aux_port 的 transparentCircle 4.5 对齐）。
            circle: { r: Math.max(window.PORT_CIRCLE_R, 4.5), magnet: true, stroke: color, strokeWidth: 0.5, fill: "transparent" },
            // 不再写 dx / textAnchor：方向与锚点完全由 label.position 的布局决定
            text: { fontSize: window.PORT_LABEL_FONT, fill: "#94A3B8" },
        },
    };
}

// 端口配置：明确顶部端口文字朝下(bottom)、底部端口文字朝上(top) 
function buildPortsConfig(def, explicitType) {
    // 确保所有符号定义都带 symbolType（符号库分散在 2/3/8/9 多个文件中，
    // 无法在单个文件加载时统一处理，这里在首次使用时惰性补齐）
    if (typeof window.stampSymbolTypes === "function") window.stampSymbolTypes();

    const typeName = explicitType || def.symbolType || "";

    // 中断点：需要"看得见、抓得住"的引出桩，否则无法直接拉出导线
    const isInterruption = def.grabPort === true || typeName === "InterruptionPoint";

    // ★ 核心判断：辅助连接件（小尺寸/中断点/跨接件/T 节点/端子/显式隐藏标签）
    const isAux = !isInterruption && ((def.width <= 20 && def.height <= 20) ||
        typeName === "Wire_Jumper" ||
        typeName === "TNode" ||
        typeName === "Diagonal_Cross_Joint" || // ★ 对角接头
        typeName === "Line_Splitter_T" ||     // ★ T型分线器
        typeName === "Line_Splitter_Cross" || // ★ 十字分线器
        typeName === "Terminal" ||
        def.hidePortLabels === true);

    // ★ 矩形元件（PLC / 变频器 / 软启动器…）：本体是一条铺满节点的 rect 框，
    //   端口就贴在框线上 → 端子号必须朝【框内】，否则会被框线切成两半。
    const isRectModule = !isAux && !isInterruption && isRectBodySymbol(typeName);
    const portGroupName = (side) => (isRectModule ? `mod_${side}` : `${side}_port`);

    // r 从 1 放大到 4.5：完全透明但命中面积足够，导线吸附不再"抓不住"
    const transparentCircle = {
        r: 4.5,
        magnet: true,
        stroke: "none",
        fill: "transparent",
    };

    return {
        groups: {
            // 辅助连接件专用无缝透明端口组
            aux_port: {
                position: 'absolute',
                attrs: {
                    circle: transparentCircle,
                    text: { text: "", fontSize: window.PORT_LABEL_FONT }
                }
            },

            // ★ 中断点专用引出桩：默认完全隐藏在三角形内部，但命中半径足够
            //   可以从这里直接拉出导线；悬停时通过 CSS (.x6-interruption:hover) 淡显
            //   ★★ 命中半径必须与 PORT_CIRCLE_R 解耦（修 2026-10-17 回归）：
            //      PORT_CIRCLE_R 是"视觉端口圆"半径，用户按审美调到 0.5（原 2.5 嫌大）；
            //      但本组的圆是**拉线的唯一命中区**（端口圆 fill:transparent + stroke:none
            //      不可见，用户只能盲瞄箭头尖）。ea83e6d 曾把它改成跟随 PORT_CIRCLE_R
            //      → 命中区缩成 1px → "从中断点手动连元件无法自动吸附"（CDP 实证：
            //      瞄准偏差 4px 即完全脱靶，连连线起点都摸不到）。取两者较大值。
            interruption_port: {
                position: 'absolute',
                attrs: {
                    circle: {
                        r: Math.max(window.PORT_CIRCLE_R, 5),
                        magnet: true,
                        stroke: "none",
                        fill: "transparent",
                    },
                    text: { text: "", fontSize: window.PORT_LABEL_FONT }
                }
            },

            // ★ 防御性配置：将没有带 _port 后缀的原始方向名也设为透明，彻底防止 X6 兜底大白圆
            top: { position: 'absolute', attrs: { circle: transparentCircle, text: { text: "", fontSize: window.PORT_LABEL_FONT } } },
            bottom: { position: 'absolute', attrs: { circle: transparentCircle, text: { text: "", fontSize: window.PORT_LABEL_FONT } } },
            left: { position: 'absolute', attrs: { circle: transparentCircle, text: { text: "", fontSize: window.PORT_LABEL_FONT } } },
            right: { position: 'absolute', attrs: { circle: transparentCircle, text: { text: "", fontSize: window.PORT_LABEL_FONT } } },

            // 普通器件端口 (保持原有规则)
            // ★ 端子号避让导线：世界顶/底边端口（引线竖直）→ 标签整段落在导线右侧；
            //   世界左/右边端口（引线水平）→ 标签落在导线上方并沿端口轴居中。
            //   这里给的是 0° 时的本地方向，实际角度由 applyPortLabelPlacement() 动态纠偏。
            top_port: {
                position: 'absolute',
                label: { position: { name: 'right', args: window.PORT_LABEL_ARGS.right(window.PORT_LABEL_GAP) } },
                attrs: {
                    circle: { r: window.PORT_CIRCLE_R, magnet: true, stroke: def.color, strokeWidth: 0.5, fill: "transparent" },
                    text: { fontSize: 3.5, fill: "#94A3B8" }
                }
            },
            bottom_port: {
                position: 'absolute',
                label: { position: { name: 'right', args: window.PORT_LABEL_ARGS.right(window.PORT_LABEL_GAP) } },
                attrs: {
                    circle: { r: window.PORT_CIRCLE_R, magnet: true, stroke: def.color, strokeWidth: 0.5, fill: "transparent" },
                    text: { fontSize: 3.5, fill: "#94A3B8" }
                }
            },
            left_port: {
                position: 'absolute',
                label: { position: { name: 'top', args: window.PORT_LABEL_ARGS.top(window.PORT_LABEL_GAP_H) } },
                attrs: {
                    circle: { r: window.PORT_CIRCLE_R, magnet: true, stroke: def.color, strokeWidth: 0.5, fill: "transparent" },
                    text: { fontSize: 3.5, fill: "#94A3B8" }
                }
            },
            right_port: {
                position: 'absolute',
                label: { position: { name: 'top', args: window.PORT_LABEL_ARGS.top(window.PORT_LABEL_GAP_H) } },
                attrs: {
                    circle: { r: window.PORT_CIRCLE_R, magnet: true, stroke: def.color, strokeWidth: 0.5, fill: "transparent" },
                    text: { fontSize: 3.5, fill: "#94A3B8" }
                }
            },

            // ★ 矩形元件端口组（mod_*）：端子号落在框内、沿端口轴对齐。
            //   同样是 0° 的静态默认，实际角度由 applyPortLabelPlacement() 纠偏。
            mod_top: makePortGroup('top', def.color),
            mod_bottom: makePortGroup('bottom', def.color),
            mod_left: makePortGroup('left', def.color),
            mod_right: makePortGroup('right', def.color),

            // ★ 系统图「格兰头 / 电缆进线口」端口组：
            //   可见小圆环（电缆进线口），但**不显示端子号**（text 恒为空）。
            //   由 5.interactions.js 的 addGlandPortToCell() 动态追加到控制箱等
            //   系统示意图符号上（属性面板 / Ribbon「放置端口」）。
            //   ——系统符号本体走 aux_port（隐藏吸附口），这个组专门给"看得见"的格兰头。
            sys_gland: {
                position: 'absolute',
                attrs: {
                    circle: {
                        r: (window.SYS_GLAND_R || 4),
                        magnet: true,
                        stroke: (window.SYS_GLAND_STROKE || "#FACC15"),
                        strokeWidth: 0.5,
                        fill: "transparent",
                    },
                    text: { text: "", fontSize: 3.5, fill: "#94A3B8" },
                },
            },
        },
        items: (() => {
            const items = [];
            // 矩形模块：先按边统计端口总数（合成坐标时用来等分），再逐端口算绝对坐标
            const sideTotal = {};
            const sideIndex = {};
            // ★ 符号级端口半径（def.portCircleR）：端口级 attrs 会覆盖组配置，
            //   所以全局真源 window.PORT_CIRCLE_R 保持不动，只有声明了本字段的符号
            //   （目前是分布式 PLC IO 的 DI/DQ/AI/AQ）端口才放大。
            const defPortR = Number(def.portCircleR);
            const hasDefPortR = isFinite(defPortR) && defPortR > 0;
            if (isRectModule) {
                (def.ports || []).forEach(p => {
                    sideTotal[p.g] = (sideTotal[p.g] || 0) + ((p.ids || []).length);
                });
            }

            (def.ports || []).forEach(p => {
                const groupName = isInterruption
                    ? "interruption_port"
                    : (isAux ? "aux_port" : portGroupName(p.g));
                const hideText = isAux || isInterruption || def.hidePortLabels === true;

                p.ids.forEach((id, i) => {
                    let x, y;
                    if (isRectModule) {
                        // ★ 矩形模块：绝对坐标 + 10 的倍数（需求：端口坐标必须网格对齐）
                        const k = sideIndex[p.g] || 0;
                        sideIndex[p.g] = k + 1;
                        const c = rectPortCoord(p, i, k, sideTotal[p.g] || 1, def);
                        x = c.x;
                        y = c.y;
                    } else {
                        x = p.xs ? p.xs[i] : (p.g === "left" ? 0 : p.g === "right" ? def.width : (i + 1) * 20);
                        y = p.ys ? p.ys[i] : (p.g === "top" ? 0 : p.g === "bottom" ? def.height : def.height / 2);
                    }

                    const attrs = { text: { text: hideText ? "" : id } };
                    if (hasDefPortR) attrs.circle = { r: defPortR };
                    items.push({
                        id,
                        group: groupName,
                        args: { x, y },
                        attrs: attrs
                    });
                });
            });
            return items;
        })()
    };
}

// 递归地把 fill/stroke 里的 currentColor 替换成具体颜色，
function resolveCurrentColor(node, strokeColor, textColor) {
    const attrs = { ...(node.attrs || {}) };
    const isAnnotation = attrs["data-role"] === "annotation" || node.tagName === "tspan";
    if (attrs.fill === "currentColor") attrs.fill = isAnnotation ? textColor : strokeColor;
    if (attrs.stroke === "currentColor") attrs.stroke = strokeColor;

    const result = { ...node, attrs };
    if (node.children && node.children.length) {
        result.children = node.children.map(c => resolveCurrentColor(c, strokeColor, textColor));
    }
    return result;
}

// 收集 CAD markup 里每段 <text>（cadtextN 选择器，由 7.bridge.js 的
// svgStringToJsonMarkup 打上）的最终文字样式，回填为节点级 attrs——抵消 X6 基础
// 配置 attrs.text 的全局覆盖（fontSize:14 / fill:#000 / Arial / textAnchor:middle
// 会按标签名命中所有 <text> 并逐属性覆盖 markup 值，详见 7.bridge.js cadtextN 注释）。
// 只搬 X6 会覆盖的四类属性：fontSize / fill / fontFamily / textAnchor；
// x/y、dominant-baseline、旋转 transform 等 markup 属性 X6 不碰，无需回填。
// 注意：必须在 resolveCurrentColor + scaleFontSize 之后调用，拿到的才是最终值。
function collectCadTextAttrs(markup) {
    const out = {};
    const walk = (nodes) => {
        (nodes || []).forEach(n => {
            if (n.selector && /^cadtext\d+$/.test(n.selector) && n.attrs) {
                const a = n.attrs;
                const item = {};
                if (a["font-size"] != null) item.fontSize = a["font-size"];
                if (a.fill != null) item.fill = a.fill;
                if (a["font-family"] != null) item.fontFamily = a["font-family"];
                if (a["text-anchor"] != null) item.textAnchor = a["text-anchor"];
                if (Object.keys(item).length) out[n.selector] = item;
            }
            if (n.children) walk(n.children);
        });
    };
    walk(markup);
    return out;
}

// 多属性智能组合摘要 
function formatSpecSummary(attributes) {
    if (!attributes || Object.keys(attributes).length === 0) return "";

    const parts = [];

    // 1. 先放核心“型号”
    const model = attributes["型号"] || attributes["MODEL"];
    if (model) parts.push(model);

    // ★ 2026-10-27 用户定版：**连接点代号只属于端口标签**（端口旁边那两个 A1/A2），
    //   不属于"描述/规格"文字。旧实现把 attributes 全量拼进 spec ⇒ A1¶A2 跑到元件下方的
    //   描述文字里，与端口旁的标签重复显示。这里显式排除（键名兼容中英两种写法）。
    const SKIP_KEYS = new Set(["型号", "MODEL", "连接点代号", "ConnectionPoint", "TerminalDesignation"]);

    // 2. 依次把其他所有非空属性都拼接进来 (如 "16A", "10V" 等)
    for (const [key, val] of Object.entries(attributes)) {
        if (!val || val.trim() === "") continue;
        if (SKIP_KEYS.has(key)) continue; // 已经处理过 / 不属于描述

        // 如果值里已经带了单位（如 16A, 220V），直接展示值；否则展示 "键:值" (如 "电压:10V")
        if (/[a-zA-Z\u4e00-\u9fa5]/.test(val) && !/\d+$/.test(val)) {
            parts.push(val);
        } else {
            parts.push(`${key}:${val}`);
        }
    }

    // 用空格组合（如果属性超过 3 个，可以改成带有换行）
    return parts.join("  ");
}

// 创建元器件
function createComponentAt(type, x, y) {
    const def = SYMBOL_DEFS[type];
    if (!def) {
        console.warn("未找到元件定义:", type);
        return;
    }

    // ★ 2026-10-27：电位定义点只有 6×6，但吸附点必须落在**网格交点**上
    //   （否则中心 = 网格+3，永远对不齐点阵）⇒ 吸"中心"，不是吸左上角。
    const isPdpAbs = type === "Potential_Definition_Point";
    const snappedX = isPdpAbs
        ? (window.snapToGridStep(x) - def.width / 2)
        : window.snapToGridStep(x - def.width / 2);
    const snappedY = isPdpAbs
        ? (window.snapToGridStep(y) - def.height / 2)
        : window.snapToGridStep(y - def.height / 2);

    const designator = getNextDesignator(type, def.manual ? def.label : null);
    const initialAttrs = JSON.parse(JSON.stringify(def.defaultAttributes || def.attributes || {}));
    const specText = typeof formatSpecSummary === 'function' ? formatSpecSummary(initialAttrs) : "";

    // 通用手动矩形元件
    if (def.manual) {
        const manualNode = addGenericNode(def, x, y);
        if (typeof window.autoConnectComponentPorts === 'function' && !window.__suppressPlacementAutoConnect) {
            window.autoConnectComponentPorts(manualNode);
        }
        return manualNode;
    }

    // 自定义 (CAD 导入) 元件
    if (def.custom) {
        let coloredMarkup = def.markup.map(node => resolveCurrentColor(node, def.color, def.textColor || "#94A3B8"));
        coloredMarkup = coloredMarkup.map(node => scaleFontSize(node, def.textScale || 1));

        const attrText = Object.entries(def.attributes || {})
            .map(([k, v]) => `${k}: ${v}`)
            .join("\n");
        const markupWithTitle = attrText ? [{ tagName: "title", textContent: attrText }, ...coloredMarkup] : coloredMarkup;

        // ★ CAD 文字样式回填（2026-10-15 修复"文字被 X6 全局 attrs.text 覆盖"）：
        //   svgStringToJsonMarkup 已给每段 <text> 打上 cadtextN 选择器；X6 基础配置
        //   attrs.text（fontSize:14/fill:#000000/Arial/textAnchor:middle）会按标签名
        //   覆盖所有 <text> 的 markup 属性。特定选择器的 attrs 后应用且逐属性取胜，
        //   这里把 resolveCurrentColor/scaleFontSize 之后的最终字号/填充/字体/锚点
        //   收集成节点级 attrs，CAD 文字才按转换器计算的样式渲染（否则稀疏图纸
        //   3.5px 保底变 14px、当前色变黑、长标题溢出节点框）。
        const cadTextAttrs = collectCadTextAttrs(markupWithTitle);

        const cellNode = graph.addNode({
            shape: "electrical-symbol",
            x: snappedX,
            y: snappedY,
            width: def.width,
            height: def.height,
            data: {
                symbolType: type,
                label: designator,
                attributes: def.attributes || {}
            },
            attrs: cadTextAttrs,
            markup: markupWithTitle,
            ports: buildAbsolutePortsConfig(def),
        });

        if (typeof applyTextScale === 'function') {
            applyTextScale(cellNode, def.textScale);
        }
        if (typeof window.autoConnectComponentPorts === 'function' && !window.__suppressPlacementAutoConnect) {
            window.autoConnectComponentPorts(cellNode);
        }
        return cellNode;
    }

    // 标准内置元件分支
    let attrs = {};
    if (typeof def.attrs === 'function') {
        attrs = def.attrs(def.color);
    } else if (def.attrs && typeof def.attrs === 'object') {
        attrs = JSON.parse(JSON.stringify(def.attrs));
    }

    // ★ 文本节点/说明文本没有"位号"概念：它的 label 就是正文内容本身。
    //   历史代码把 designator(如 NOTE1) 写进 label，导致双击编辑时输入框里
    //   预填的是位号而不是用户看到的正文 —— 这里对文本类元件跳过位号注入。
    const isTextLike = type === "TextNote";
    // ★ 2026-10-27：电位定义点同理 —— **它也没有位号，label 就是电位名**（铁律 59）。
    //   新符号 6×6 微型斜划的 defaultAttributes["电位名称"] 即初始电位名。
    const isPdpType = /^Potential_(Definition|Connection)_Point$/.test(type);
    const pdpName = isPdpType
        ? (String(initialAttrs["电位名称"] || (attrs.potName && attrs.potName.text) || "+24V").trim() || "+24V")
        : "";
    if (isPdpType && attrs.potName) attrs.potName.text = pdpName;
    const initialText = (attrs.label && attrs.label.text) || "";
    if (attrs.label && !isTextLike) attrs.label.text = designator;
    if (attrs.spec) attrs.spec.text = specText;

    const nodeConfig = {
        shape: "electrical-symbol",
        x: snappedX,
        y: snappedY,
        width: def.width,
        height: def.height,
        data: {
            symbolType: type,
            // 文本类元件的 data.label 与画面正文保持同一份内容（单一数据源）
            label: isTextLike ? initialText : (isPdpType ? pdpName : designator),
            // ★ PDP 的电位名必须同时落 data.potentialName（8.Terminal.js 导线电位播种的真源）
            potentialName: isPdpType ? pdpName : undefined,
            // 显式标记，避免历史图纸里 data.label 被写成位号后无法识别文本节点
            isTextNote: isTextLike || undefined,
            attributes: initialAttrs,
            // ★ 方向类符号（中断点 / T 节点 / 分线器 T/十字 / 跳线 / 十字接头…）：
            //   落图即写入 def 声明的缺省朝向，Tab 旋转在此基础上循环，
            //   属性面板也能直接读到当前朝向。
            direction: def.defaultDirection || undefined,
        },
        attrs: attrs,
        markup: def.markup,
        ports: buildPortsConfig ? buildPortsConfig(def, type) : [],
        tools: def.tools || []
    };

    const createdNode = graph.addNode(nodeConfig);

    // ★ 2026-10-28 地基：分布式 PLC IO（DI/DQ/AI/AQ）放置时自动编号连接点代号 + 地址。
    //   连接点代号 = 端口标签（方案 A 定版）：X10:1 / X10:2 …（按同类型已有实例递增，可改）；
    //   地址：DI 从 I0.0、DQ 从 Q0.0 递增（分段，可改）。通讯用地址，不用连接点代号。
    if (/^PLC_Distributed_(DI|DQ|AI|AQ)$/.test(type)) {
        try { window.__autoNumberDistributedIo(createdNode, type); } catch (e) { }
    }

    // ★ 2026-10-27：连接件（T 节点 / 端子 / 拐角 / 跳线 / 十字接头 / 分线器 / 电位定义点）
    //   直接放在导线上 → **打断导线并自动接进去**（两段分别接到主线两端端口；
    //   单端口元件如 6×6 电位定义点 → 两段接同一端口）。不是"浮在线上"的假连接。
    if (typeof window.attachInlineSymbolToWire === "function") {
        try {
            const inline = window.attachInlineSymbolToWire(createdNode, { tol: 12 });
            if (inline && typeof postToHost === "function") {
                postToHost({
                    type: "statusNotice",
                    message: "已打断导线并接入（两段接到端口 " + inline.portMin + " / " + inline.portMax + "）"
                });
            }
        } catch (e) { }
    }

    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }

    // ★ 端口对齐自动连线（幽灵预览创建期间抑制，落定时统一执行）
    if (typeof window.autoConnectComponentPorts === 'function' && !window.__suppressPlacementAutoConnect) {
        window.autoConnectComponentPorts(createdNode);
    }

    return createdNode;
}

// 文字缩放
function applyTextScale(node, scale) {
    const view = graph.findViewByCell(node);
    if (view && view.container) {
        view.container.style.setProperty("--dxf-text-scale", scale ?? 1);
    }
}

// 元件导出
window.exportComponentSpecs = function() {
    const out = [];
    for (const [type, def] of Object.entries(SYMBOL_DEFS)) {
        const ports = [];
        const push = (id, group) => {
            if (id == null) return;
            id = String(id);
            if (ports.some(p => p.id === id)) return;
            // 可选：在 SYMBOL_DEFS 里加 portRoles: { A1: "线圈+", A2: "线圈-" }，AI 会看到端子含义
            ports.push({ id, group: group || "", role: (def.portRoles && def.portRoles[id]) || "" });
        };
        for (const p of (def.ports || [])) {
            if (Array.isArray(p.ids)) p.ids.forEach(id => push(id, p.g || p.group));
            else push(p.id, p.g || p.group);
        }
        out.push({ type, ports });
    }
    return JSON.stringify(out);
};


// =========================================================================
// 符号 8 大变量 (Variant A ~ H) 文字与参考排版矩阵
// =========================================================================
window.SYMBOL_VARIANTS_MAP = {
    // 变量 A (默认): 代号在正上方，参考在正下方
    "变量 A": {
        label: { x: 10, y: -4, anchor: "middle" },
        ref: { x: 10, y: 24, anchor: "middle" }
    },
    // 变量 B: 上下对调 (代号在下方，参考在上方)
    "变量 B": {
        label: { x: 10, y: 24, anchor: "middle" },
        ref: { x: 10, y: -4, anchor: "middle" }
    },
    // 变量 C: 全部靠左侧纵向排布 (避让右侧连线)
    "变量 C": {
        label: { x: -4, y: 6, anchor: "end" },
        ref: { x: -4, y: 16, anchor: "end" }
    },
    // 变量 D: 全部靠右侧纵向排布 (避让左侧连线)
    "变量 D": {
        label: { x: 24, y: 6, anchor: "start" },
        ref: { x: 24, y: 16, anchor: "start" }
    },
    // ★★★ 变量 E (截图选中项): 紧贴尖端水平排布 (代号在尖端上方，参考在尖端平齐) ★★★
    "变量 E": {
        label: { x: 18, y: 2, anchor: "start" },
        ref: { x: 22, y: 12, anchor: "start" }
    },
    // 变量 F: 倾斜 45° 紧凑角落排布
    "变量 F": {
        label: { x: 16, y: -3, anchor: "start" },
        ref: { x: 16, y: 22, anchor: "start" }
    },
    // 变量 G: 居中堆叠 (适用于单线图)
    "变量 G": {
        label: { x: 10, y: -6, anchor: "middle" },
        ref: { x: 10, y: -14, anchor: "middle" }
    },
    // 变量 H: 极简模式 (仅显示参考或代号)
    "变量 H": {
        label: { x: 12, y: 0, anchor: "start" },
        ref: { x: 12, y: 18, anchor: "start" }
    }
};

// =========================================================================
// 核心动力：根据选中的变量名称 (A ~ H) 重排图元文字
//   ★ 只动「设备标识符 (label)」与「关联参考 (ref)」的排版位置 / 对齐，
//     **绝不改变图元方向**（方向由旋转角决定，与变量解耦）。
//   ★ 以「变量 A」为**基准做相对位移**，而不是套用绝对坐标：
//     符号尺寸差异极大（10×10 的触点 vs 20×20 的分线器 vs 100×46 的电缆定义线），
//     绝对坐标会把文字扔到莫名其妙的位置。公式：
//         新坐标 = 符号快照坐标 + (目标变量坐标 − 变量A坐标)
//     ⇒ 选「变量 A」位移恒为 0，等于原厂默认排版一字不动。
//   ★ 同时写 attrs 与 data.textLayouts：前者是符号默认排版通道，后者是「显示」Tab
//     自定义排版通道（有 textLayouts 时优先）。只写一个会出现"改了没反应"。
//   ★ data 一律合并写回（mergeCellData），整体 setData 会把 symbolType / attributes 抹掉。
// =========================================================================
window.applySymbolVariant = function (cellId, variantName = "变量 A") {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, message: "未找到图元" };

    const name = window.SYMBOL_VARIANTS_MAP[variantName] ? variantName : "变量 A";
    const layout = window.SYMBOL_VARIANTS_MAP[name];
    const BASE = window.SYMBOL_VARIANTS_MAP["变量 A"];

    // 1. 持久化当前变量名到 node.data（随图纸 JSON 存档，重开图纸自动恢复）
    const data = cell.getData() || {};
    const merge = (patch) => {
        if (typeof window.mergeCellData === "function") window.mergeCellData(cell, patch);
        else cell.setData(Object.assign({}, cell.getData() || {}, patch));
    };
    merge({ currentVariant: name });

    // 2. 只对**确实声明过该 selector** 的图元动手脚。
    //    X6 的 setAttrByPath 会为不存在的路径凭空造 attr，虽不可见但污染数据。
    const attrs = (typeof cell.getAttrs === "function" ? cell.getAttrs() : cell.attrs) || {};
    const hasLabel = !!attrs.label;
    const hasRef = !!attrs.ref;

    // 2a. 首次应用时给符号拍一张「原厂排版快照」（变量 A 就恢复到这里）
    let base = data.variantBase;
    if (!base && hasLabel) {
        base = {
            label: { x: Number(attrs.label.x) || 0, y: Number(attrs.label.y) || 0 },
            ref: hasRef ? { x: Number(attrs.ref.x) || 0, y: Number(attrs.ref.y) || 0 } : null
        };
        merge({ variantBase: base });
    }
    base = base || { label: { x: 0, y: 0 }, ref: null };

    const labelPos = {
        x: base.label.x + (layout.label.x - BASE.label.x),
        y: base.label.y + (layout.label.y - BASE.label.y)
    };
    const refPos = base.ref
        ? {
            x: base.ref.x + (layout.ref.x - BASE.ref.x),
            y: base.ref.y + (layout.ref.y - BASE.ref.y)
        }
        : null;

    if (hasLabel) {
        cell.setAttrByPath("label/x", labelPos.x);
        cell.setAttrByPath("label/y", labelPos.y);
        cell.setAttrByPath("label/textAnchor", layout.label.anchor);
    }
    if (hasRef && refPos) {
        cell.setAttrByPath("ref/x", refPos.x);
        cell.setAttrByPath("ref/y", refPos.y);
        cell.setAttrByPath("ref/textAnchor", layout.ref.anchor);
    }

    // 3. 自定义排版通道（data.textLayouts）优先级高于 attrs —— 属性对话框「显示」Tab
    //    写过排版的话必须同步覆盖 x/y，否则变量切换看起来"没反应"。
    //    只覆盖坐标，保留用户设过的颜色 / 字号。
    const tl = data.textLayouts;
    if (tl && typeof tl === "object") {
        const patch = {};
        if (hasLabel && tl.label) patch.label = Object.assign({}, tl.label, { x: labelPos.x, y: labelPos.y });
        if (hasRef && refPos && tl.spec) patch.spec = Object.assign({}, tl.spec, { x: refPos.x, y: refPos.y });
        if (Object.keys(patch).length > 0) merge({ textLayouts: Object.assign({}, tl, patch) });
    }

    if (typeof scheduleNodeVisualRefresh === "function") {
        try { scheduleNodeVisualRefresh(cell); } catch (e) { /* 部分自定义 shape 不支持 */ }
    }

    return { ok: true, variant: name, hasLabel: hasLabel, hasRef: hasRef };
};

// 读取图元当前的符号变量名（供属性对话框开窗回显；从未设置过返回空串 = 原厂默认排版）
window.getCellVariant = function (cellId) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return "";
    return (cell.getData() || {}).currentVariant || "";
};

// 键盘监听：按 Shift + Tab 快速在变量 A ~ H 之间轮转切换排版！
window.addEventListener('keydown', (e) => {
    const activeTag = document.activeElement ? document.activeElement.tagName.toLowerCase() : "";
    if (activeTag === "input" || activeTag === "textarea") return;

    if (e.key === "Tab" && e.shiftKey && window.lastSelectedCell && window.lastSelectedCell.isNode()) {
        e.preventDefault();
        const cell = window.lastSelectedCell;
        const variants = ["变量 A", "变量 B", "变量 C", "变量 D", "变量 E", "变量 F", "变量 G", "变量 H"];
        const curV = cell.getData()?.currentVariant || "变量 A";
        const nextV = variants[(variants.indexOf(curV) + 1) % variants.length];

        window.applySymbolVariant(cell.id, nextV);
        if (typeof postToHost === "function") {
            postToHost({ type: "statusNotice", message: `当前符号排版已切换为: ${nextV}` });
        }
    }
});

// 对外暴露图纸实例，供其他模块/WPF Bridge 使用
window.graph = graph;
