// ============================================================
// 17.rulecheck.js —— 电气审查 · 规则引擎（铁律 + 设计规范审查）
//
//   ★ 纯数据检查（不依赖渲染）：用产物自带的 data.portBase（载图水合结果）
//     逐条重算 —— 与审图探针 probe-wire-clearance.mjs / 构建期 __demoCheckIronRules
//     同一套判据，供产品「电气审查」对话框（Ribbon → 电气审查）调用。
//
//   入口：
//     window.ELECTRICAL_RULE_CATALOG          规则目录（id/group/name/desc/fix）
//     window.__electricalRuleCheckPage(
//         pageJsonStr, sheetKind, enabledIdsJson)
//       → JSON 字符串 { findings, stats, pots }
//         findings[]: { rule, severity, target, message, fix }
//         pots: { 电位名: { pdp: 1, ip: 2 } }（供 C# 侧做跨页聚合：
//               IP 成对 / PDP 唯一）
//
//   跨页规则（IP 成对、PDP 唯一）由 C# 侧聚合本函数逐页返回的 pots 实现 ——
//   单页内不做"全工程"判断。
//
//   ⚠ 规则 id 必须与 C# AuditRules.Catalog 一字不差（verify-electrical-ui-contract
//     有源码级断言比对两边 id 集合，防漂移）。
// ============================================================

(function () {
    "use strict";

    var TOL = 0.75;                      // 与 WIRE_IRON_ALIGN_TOL 一致
    var FRAME_W = 1050, FRAME_H = 740;   // A3_Landscape
    var TITLE_TOP = 640;                 // 标题栏顶（图元底边硬约束）

    // 审图探针同款透明符号（导线允许穿过的连接类/标注类符号）
    var TRANSPARENT = [
        "Corner", "TNode", "Wire_Jumper", "Line_Splitter_T", "Line_Splitter_Cross",
        "Cable_Marker", "Jumper_Marker_Arrow", "Diagonal_Cross_Joint", "Cable_Shielding",
        "Cable_Definition_Line", "Potential_Definition_Point", "Potential_Connection_Point",
        "Device_Connection_Point", "Connection_Def_Point", "InterruptionPoint", "PDP",
    ];
    var FRAME_TYPES = { A3_Landscape: 1, Sheet_A3_Landscape: 1, Project_Cover: 1, Directory_Page: 1, A4_Landscape: 1, A2_Landscape: 1 };

    // ── 规则目录（id 与 C# ElectricalAuditRules.Catalog 一字不差）──
    var CATALOG = [
        { id: "iron1", group: "导线铁律", name: "铁律① 端口对齐", desc: "每条导线两端端口必须同 x 或同 y（容差 0.75），不同轴的导线会被自动删除。", fix: "把器件挪到同一端口列（节点 x = 目标端口 x − 端口局部坐标），或改经拐角/T 节点换向。" },
        { id: "iron2", group: "导线铁律", name: "铁律② 同轴直线", desc: "同轴端口之间必须是直线：顶点偏离主轴、斜线段、绕路（len > 曼哈顿距离）都不合规。", fix: "删除多余顶点/顶点回主轴；换向只能经 Corner/TNode；绕路改布局缩短走线。" },
        { id: "iron3", group: "导线铁律", name: "铁律③ 悬空端", desc: "导线两端必须都落在元件端口上（悬空端会被自动删除）。", fix: "把悬空端吸附到元件端口；确认不了就删掉这段导线重连。" },
        { id: "busend", group: "导线铁律", name: "母排末端收口（2026-10-31 新规）", desc: "母排末端必须拐角收口（末分支挂 Corner 的 2 号口）；禁止 T 节点贯通口直连出线 IP 的尾巴，禁止只接一端的 T 节点。", fix: "把末端 TNode 换成 Corner（leftBottom/bottomRight），末分支挂 2 号口；删除出线 IP（跨页衔接由进线侧 IP 承担）。" },
        { id: "nowj", group: "导线铁律", name: "禁用导线跨接（2026-10-31 新规）", desc: "原理图禁止 Wire_Jumper 跨接：同电位分接一律 T 节点（四向），异电位需要穿越时改布局避开。", fix: "删除 Wire_Jumper：同电位改放 T 节点；异电位把其中一根线改车道（错开 y/x）或挪器件消除交叉。" },
        { id: "fanout", group: "连接规则", name: "端口扇出 ≤ 2", desc: "一个端口最多挂 2 根导线；再多必须经端子或 T 节点分接。", fix: "在超载端口串一个端子（Terminal）或 T 节点，把分支下移。" },
        { id: "dangling", group: "连接规则", name: "端子两端接线", desc: "端子（Terminal）的 1/2 两个口都必须接导线（探针硬规则）。", fix: "补齐端子另一端接线；确认不用的空端子直接删除。" },
        { id: "cablemutex", group: "电缆规则", name: "图纸类型↔电缆符号互斥（铁律⑦/⑫）", desc: "原理图禁 Cable_Marker、导线禁带电缆规格数据（cableSpec/cableUsage）；系统图禁 Cable_Definition_Line。", fix: "原理图表达电缆用 Cable_Definition_Line（电缆定义线）；系统图电缆标识写在电缆边上（规格+用途）。" },
        { id: "cableterm", group: "电缆规则", name: "电缆定义须经端子（铁律⑧）", desc: "原理图含电缆定义线或现场设备（电机等）时，本页必须有端子（Terminal）——电缆拓扑：柜内 → 端子 → 电缆定义 → 现场设备。", fix: "在柜内与现场设备之间加端子排（XT），并把电缆定义线放在端子与现场设备之间。" },
        { id: "cablecore", group: "电缆规则", name: "电缆芯数与规格一致", desc: "电缆定义线标注的芯数（Nx截面）不得少于其实际穿过的导线数。", fix: "调整电缆定义线蓝线长度只罩本电缆的导线，或把规格型号改成 Nx截面（N=实际芯数）。" },
        { id: "pdp", group: "电位规则", name: "电位定义点唯一（跨页）", desc: "每个电位全工程只允许一个电位定义点（PDP），其余页靠中断点继承。", fix: "删除多余的电位定义点，只保留电位产生页（如电源进线页）的那一个。" },
        { id: "ippair", group: "电位规则", name: "中断点成对（跨页）", desc: "同一电位的跨页中断点全工程 ≥2：只有 1 只 = 指向不存在的页。", fix: "在对侧页补同电位中断点，或删除孤立中断点。" },
        { id: "short", group: "电位规则", name: "短路 / 同网异电位", desc: "经导线直连的同一网络中不允许出现两种电位定义（如 L1 与 N 直连）。", fix: "检查是否误连不同母排；需要隔离的位置改经开关/触点/端子。" },
        { id: "direction", group: "符号规则", name: "方向敏感符号图形/端口同源", desc: "TNode/Terminal/Corner 的图形与端口必须与 data.direction 一致（dir=top 的 T 分支必须朝上）。", fix: "重开图纸（载图水合自动修正）；仍不符则选中该符号按 Tab 重新转到目标方向。" },
        { id: "frame", group: "图面规则", name: "原理图页须有图框", desc: "schematic 绘图页必须插入 A3 图框（纯报表页除外）。", fix: "在绘图菜单插入 A3_Landscape 图框（插在 0,0）。" },
        { id: "overrun", group: "图面规则", name: "越界 / 压标题栏", desc: "图元不得越出图框（0..1050 × 0..740），底边不得压标题栏（y ≤ 640）。", fix: "把越界图元移回绘图区（实践值 x 35..1030 / y 36..640）。" },
        { id: "overlap", group: "图面规则", name: "导线穿元件", desc: "导线路径不得穿过非透明元件盒（连接类/标注类透明符号除外；端头 20px 内豁免）。", fix: "导线改车道绕开元件，或把障碍元件挪位；确需交叉处改经 T 节点/端子（同电位）。" },
    ];

    window.ELECTRICAL_RULE_CATALOG = CATALOG;

    // ── 工具 ──
    function num(v) { return typeof v === "number" && isFinite(v) ? v : 0; }
    function rectOf(n) {
        var p = n.position || {}, s = n.size || {};
        return { x: num(p.x), y: num(p.y), w: num(s.width) || 20, h: num(s.height) || 20 };
    }
    function portPos(n, portId) {
        var pb = (n.data && n.data.portBase) || {};
        var b = pb[portId];
        if (!b) return null;
        return { x: num(n.position && n.position.x) + num(b.x), y: num(n.position && n.position.y) + num(b.y) };
    }
    function segRectHit(a, b, r) {
        // 轴线段与矩形相交（铁律合规图里导线段都是轴对齐的）
        var minX = Math.min(a.x, b.x) + 0.5, maxX = Math.max(a.x, b.x) - 0.5;
        var minY = Math.min(a.y, b.y) + 0.5, maxY = Math.max(a.y, b.y) - 0.5;
        var rx2 = r.x + r.w, ry2 = r.y + r.h;
        return minX <= rx2 && maxX >= r.x && minY <= ry2 && maxY >= r.y;
    }
    function potOf(d, attrs) {
        return String((d && (d.potentialName || (d.attributes || {})["电位名称"])) || "").trim();
    }

    // ── 主入口：单页纯数据检查 ──
    window.__electricalRuleCheckPage = function (pageJsonStr, sheetKind, enabledIdsJson) {
        var findings = [];
        var enabled = {};
        try { (JSON.parse(enabledIdsJson || "[]") || []).forEach(function (id) { enabled[id] = true; }); } catch (e) { }
        function on(id) { return !!enabled[id]; }
        function add(rule, severity, target, message) {
            var def = null;
            for (var i = 0; i < CATALOG.length; i++) if (CATALOG[i].id === rule) def = CATALOG[i];
            findings.push({
                rule: rule, ruleName: def ? def.name : rule, severity: severity || "错误",
                target: target || "", message: message || "", fix: def ? def.fix : "",
            });
        }

        var cells = [];
        try { cells = (JSON.parse(pageJsonStr || "{}").cells) || []; } catch (e) { }
        var sheetKindStr = String(sheetKind || "schematic");
        var isSystem = sheetKindStr === "system";

        var nodes = {}, edges = [];
        cells.forEach(function (c) {
            if (c.shape === "edge") edges.push(c);
            else nodes[c.id] = c;
        });

        // 端口挂线数（扇出/悬空/末端判断）
        var portDeg = {};   // key: cellId|portId → count
        function deg(cellId, portId) { return portDeg[cellId + "|" + portId] || 0; }

        var pots = {};      // 电位名 → { pdp: n, ip: n }
        var hasFrame = false, hasCableDef = false, hasTerm = false, hasFieldDev = false;

        var nodeList = [];
        for (var id in nodes) if (Object.prototype.hasOwnProperty.call(nodes, id)) nodeList.push(nodes[id]);
        nodeList.forEach(function (n) {
            var d = n.data || {};
            var st = String(d.symbolType || "");
            var r = rectOf(n);
            if (FRAME_TYPES[st]) { hasFrame = true; return; }
            if (st === "Terminal") hasTerm = true;
            if (st === "Cable_Definition_Line") hasCableDef = true;
            if (/Motor|Sys_Ex|Pump/i.test(st)) hasFieldDev = true;

            // 电位聚合（跨页规则在 C# 侧判）
            if (st === "Potential_Definition_Point") {
                var pn = potOf(d);
                if (pn) { (pots[pn] = pots[pn] || { pdp: 0, ip: 0 }).pdp++; }
            }
            if (st === "InterruptionPoint") {
                var ipName = String(d.label || "").trim();
                if (ipName) { (pots[ipName] = pots[ipName] || { pdp: 0, ip: 0 }).ip++; }
            }

            // nowj：原理图禁 Wire_Jumper
            if (on("nowj") && !isSystem && st === "Wire_Jumper") {
                add("nowj", "错误", String(d.label || n.id), "原理图使用了导线跨接（Wire_Jumper）——2026-10-31 起废止");
            }
            // cablemutex：原理图禁 Cable_Marker
            if (on("cablemutex") && !isSystem && st === "Cable_Marker") {
                add("cablemutex", "错误", String(d.label || n.id), "原理图使用了电缆标记（Cable_Marker）——只能用电缆定义线");
            }
            if (on("cablemutex") && isSystem && st === "Cable_Definition_Line") {
                add("cablemutex", "错误", String(d.label || n.id), "系统图使用了电缆定义线——电缆标识应写在电缆边上（规格+用途）");
            }
            // direction：TNode 图形/端口 vs direction
            if (on("direction") && (st === "TNode" || st === "Terminal" || st === "Corner")) {
                var tbl = st === "TNode" ? (window.TNODE_DIRECTIONS || null)
                    : st === "Terminal" ? (window.TERMINAL_DIRECTIONS || null)
                    : (window.CORNER_DIRECTIONS || null);
                var dir = d.direction;
                if (tbl && dir && tbl[dir]) {
                    var cfg = tbl[dir];
                    if (st === "TNode" && cfg.linesD) {
                        var gotLines = n.attrs && n.attrs.lines && n.attrs.lines.d;
                        if (gotLines && gotLines !== cfg.linesD) {
                            add("direction", "错误", n.id, "T 节点方向 " + dir + " 但图形停在默认形态（水合未生效）");
                        }
                    }
                    var pb = d.portBase || {};
                    (cfg.ports || []).forEach(function (p) {
                        var got = pb[p.id];
                        if (got && (Math.abs(num(got.x) - p.x) > TOL || Math.abs(num(got.y) - p.y) > TOL)) {
                            add("direction", "错误", n.id, st + " 方向 " + dir + " 但端口 " + p.id + " 停在 (" + got.x + "," + got.y + ")，应为 (" + p.x + "," + p.y + ")");
                        }
                    });
                }
            }
            // overrun：越界/压标题栏（报表 Table_* 表单豁免——表单页本来就占满图框）
            if (on("overrun") && !isSystem && st.indexOf("Table_") !== 0) {
                if (r.x < -1 || r.y < -1 || r.x + r.w > FRAME_W + 1 || r.y + r.h > FRAME_H + 1) {
                    add("overrun", "错误", String(d.label || n.id), "图元越出图框（bbox " + Math.round(r.x) + "," + Math.round(r.y) + " ~ " + Math.round(r.x + r.w) + "," + Math.round(r.y + r.h) + "）");
                } else if (r.y + r.h > TITLE_TOP + 1) {
                    add("overrun", "错误", String(d.label || n.id), "图元底边 " + Math.round(r.y + r.h) + " 压过标题栏顶（" + TITLE_TOP + "）");
                }
            }
        });

        // frame：原理图页须有图框（有其它图元的绘图页才查）
        if (on("frame") && !isSystem && hasFrame === false && (nodeList.length > 3)) {
            add("frame", "警告", "", "原理图页没有插入 A3 图框");
        }
        // cableterm：电缆定义/现场设备须经端子
        if (on("cableterm") && !isSystem && (hasCableDef || hasFieldDev) && !hasTerm) {
            add("cableterm", "错误", "", hasFieldDev && !hasCableDef
                ? "页面含现场设备但缺电缆定义线（Cable_Definition_Line）"
                : "电缆定义线必须与端子（Terminal）配合——电缆经端子出柜");
        }

        // 端口度统计
        edges.forEach(function (e) {
            var s = e.source || {}, t = e.target || {};
            if (s.cell && s.port) portDeg[s.cell + "|" + s.port] = (portDeg[s.cell + "|" + s.port] || 0) + 1;
            if (t.cell && t.port) portDeg[t.cell + "|" + t.port] = (portDeg[t.cell + "|" + t.port] || 0) + 1;
        });

        // ── 逐边检查（铁律①②③ / 扇出在端口侧）──
        // 网并查集（短路检查）：以【端口】为节点 —— 导线把两端端口并入同一网；
        // 只有「贯通类」连接符号（IP/端子/T/拐角/分线器）才把自身多个端口导通，
        // 普通器件（QF/KM/灯…）两侧端口分属不同网。Wire_Jumper 按通道（V*/H*）分组导通。
        var CONDUCT_THROUGH = { InterruptionPoint: 1, Terminal: 1, TNode: 1, Corner: 1, Line_Splitter_T: 1, Line_Splitter_Cross: 1, Potential_Definition_Point: 1, Potential_Connection_Point: 1 };
        var parent = {};
        function pkey(cellId, portId) { return cellId + '|' + portId; }
        function find(x) { while (parent[x] !== x) parent[x] = parent[parent[x]], x = parent[x]; return x; }
        function union(a, b) { a = find(a); b = find(b); if (a !== b) parent[a] = b; }
        nodeList.forEach(function (n) {
            var d = n.data || {}, st = String(d.symbolType || "");
            var pb = d.portBase || {};
            for (var pk in pb) {
                if (!Object.prototype.hasOwnProperty.call(pb, pk)) continue;
                parent[pkey(n.id, pk)] = pkey(n.id, pk);
            }
            if (CONDUCT_THROUGH[st]) {
                var ids = Object.keys(pb);
                for (var i = 1; i < ids.length; i++) union(pkey(n.id, ids[0]), pkey(n.id, ids[i]));
            } else if (st === "Wire_Jumper") {
                var vh = { V: [], H: [] };
                for (var k in pb) { if (Object.prototype.hasOwnProperty.call(pb, k)) (k.charAt(0) === 'V' ? vh.V : vh.H).push(k); }
                for (var j = 1; j < vh.V.length; j++) union(pkey(n.id, vh.V[0]), pkey(n.id, vh.V[j]));
                for (var j2 = 1; j2 < vh.H.length; j2++) union(pkey(n.id, vh.H[0]), pkey(n.id, vh.H[j2]));
            }
        });
        var netPot = {};    // netRoot → { "L1": 1, ... }（IP 标签 / PDP 名 / 导线声明电位）
        function markPot(cellId, portId, pot) {
            if (!pot) return;
            var r = find(pkey(cellId, portId || ''));
            (netPot[r] = netPot[r] || {})[pot] = 1;
        }

        edges.forEach(function (e) {
            var d = e.data || {};
            var s = e.source || {}, t = e.target || {};
            var tag = (d.wireNumber ? "[" + d.wireNumber + "] " : "") + (e.id || "");
            if (d.isDimension || d.isGeometricPrimitive || d.isTerminalJumper) return;

            // cablemutex：导线禁电缆数据（原理图）
            if (on("cablemutex") && !isSystem && (d.cableSpec || d.cableUsage || d.isIndustrialCable)) {
                add("cablemutex", "错误", tag, "原理图导线带电缆标记数据（cableSpec/cableUsage）——只能用线号");
            }

            var sCell = nodes[s.cell], tCell = nodes[t.cell];
            if (!sCell || !tCell) {
                if (on("iron3") && !isSystem) add("iron3", "错误", tag, "导线端点没有落在元件端口上（悬空端）");
                return;
            }
            var sp = portPos(sCell, s.port), tp = portPos(tCell, t.port);
            if (!sp || !tp) {
                if (on("iron1") && !isSystem) add("iron1", "错误", tag, "端口缺失 portBase（" + (s.port || "?") + " → " + (t.port || "?") + "）");
                return;
            }
            union(pkey(s.cell, s.port), pkey(t.cell, t.port));
            // 电位注入（只有这些来源才是电位定义）：IP 标签 / PDP 名 / 接地母排=PE / 导线声明电位
            function potInject(cell, port) {
                var dd = cell.data || {}, stt = String(dd.symbolType || "");
                if (stt === "InterruptionPoint") markPot(cell.id, port, String(dd.label || "").trim());
                else if (stt === "Potential_Definition_Point" || stt === "Potential_Connection_Point") markPot(cell.id, port, potOf(dd, cell.attributes));
                else if (stt === "Ground_Busbar") markPot(cell.id, port, "PE");
                else if (stt === "Ground_PE") markPot(cell.id, port, "PE");
            }
            potInject(sCell, s.port);
            potInject(tCell, t.port);
            if (d.potential) { markPot(s.cell, s.port, String(d.potential)); markPot(t.cell, t.port, String(d.potential)); }

            var dx = Math.abs(sp.x - tp.x), dy = Math.abs(sp.y - tp.y);
            if (!isSystem) {
                if (on("iron1") && dx > TOL && dy > TOL) {
                    add("iron1", "错误", tag, "端口不对齐 dx=" + dx.toFixed(1) + " dy=" + dy.toFixed(1) + "（导线会被自动删除）");
                    return;
                }
                var verts = e.vertices || [];
                var pts = [sp].concat(verts, [tp]);
                if (on("iron2")) {
                    var len = 0, prev = sp, bad = null;
                    for (var i = 1; i < pts.length; i++) {
                        var a = prev, b = pts[i];
                        if (Math.abs(a.x - b.x) > TOL && Math.abs(a.y - b.y) > TOL) bad = bad || ("斜线段 (" + Math.round(a.x) + "," + Math.round(a.y) + ")→(" + Math.round(b.x) + "," + Math.round(b.y) + ")");
                        len += Math.abs(b.x - a.x) + Math.abs(b.y - a.y);
                        prev = b;
                    }
                    var manh = dx + dy;
                    if (bad) add("iron2", "错误", tag, bad);
                    else if (len > manh + TOL) add("iron2", "错误", tag, "绕路 len=" + len.toFixed(1) + " > 曼哈顿距离 " + manh.toFixed(1));
                }
            }
            // overlap：导线穿元件（轴线段 × 不透明 bbox，端头 20px 豁免）
            if (on("overlap") && !isSystem) {
                var pts2 = [sp].concat(e.vertices || [], [tp]);
                for (var k = 0; k < pts2.length - 1; k++) {
                    var A = pts2[k], B = pts2[k + 1];
                    for (var nid in nodes) {
                        if (!Object.prototype.hasOwnProperty.call(nodes, nid)) continue;
                        if (nid === s.cell || nid === t.cell) continue;
                        var nd = nodes[nid], ndd = nd.data || {};
                        var stn = String(ndd.symbolType || "");
                        if (TRANSPARENT.indexOf(stn) >= 0 || FRAME_TYPES[stn]) continue;
                        var rr = rectOf(nd);
                        if (segRectHit(A, B, rr)) {
                            add("overlap", "错误", (d.wireNumber ? "[" + d.wireNumber + "] " : "") + (e.id || ""), "导线穿过 " + (ndd.label || stn) + "（" + stn + "）");
                            break;
                        }
                    }
                }
            }
        });

        // 扇出 / 悬空端子 / 母排末端（端口侧检查）
        nodeList.forEach(function (n) {
            var d = n.data || {}, st = String(d.symbolType || "");
            if (st === "Terminal" && on("dangling")) {
                if (deg(n.id, "1") === 0 || deg(n.id, "2") === 0) {
                    add("dangling", "错误", String(d.label || n.id), "端子有一端没接线（悬空端子）");
                }
            }
            if (st === "TNode") {
                if (on("fanout") && (deg(n.id, "1") === 0 || deg(n.id, "2") === 0)) {
                    add("busend", "错误", n.id, "T 节点贯通口（1/2）有空端——母排末端未收口");
                }
                if (on("busend")) {
                    // 尾巴形态：贯通口 2 直连中断点（且本节点带分支口 3 接线）
                    edges.forEach(function (e) {
                        var s = e.source || {}, t = e.target || {};
                        var other = null;
                        if (s.cell === n.id && s.port === "2" && t.cell) other = nodes[t.cell];
                        else if (t.cell === n.id && t.port === "2" && s.cell) other = nodes[s.cell];
                        if (other && ((other.data || {}).symbolType) === "InterruptionPoint" && deg(n.id, "3") > 0) {
                            add("busend", "警告", n.id, "母排末端出现「T 节点 + 出线 IP」尾巴——2026-10-31 起应改为末端拐角收口（末分支挂 Corner 2 号口）");
                        }
                    });
                }
            }
            if (on("fanout") && st !== "Ground_Busbar") {
                // 普通端口扇出 >2（母排螺栓口除外）
                var pbk = d.portBase || {};
                for (var pk in pbk) {
                    if (Object.prototype.hasOwnProperty.call(pbk, pk) && deg(n.id, pk) > 2) {
                        add("fanout", "错误", String(d.label || n.id), "端口 " + pk + " 挂了 " + deg(n.id, pk) + " 根导线（>2）");
                    }
                }
            }
        });

        // 短路：同网异电位
        if (on("short")) {
            var seen = {};
            for (var root in netPot) {
                if (!Object.prototype.hasOwnProperty.call(netPot, root)) continue;
                var names = Object.keys(netPot[root]);
                if (names.length > 1) {
                    seen[names.slice().sort().join("+")] = names;
                }
            }
            for (var key in seen) {
                if (Object.prototype.hasOwnProperty.call(seen, key)) {
                    add("short", "错误", key, "同一网络出现多种电位定义：" + seen[key].join(" ↔ ") + "（疑似短路）");
                }
            }
        }

        // 电缆芯数：定义线标注芯数 ≥ 实际穿过导线数
        if (on("cablecore") && !isSystem) {
            nodeList.forEach(function (n) {
                var d = n.data || {};
                if (String(d.symbolType || "") !== "Cable_Definition_Line") return;
                var r = rectOf(n);
                var lineY = r.y + 40;
                var x1 = r.x + 100;
                var x2 = r.x + ((n.attrs && n.attrs.cableLine && num(n.attrs.cableLine.x2)) || num(n.size && n.size.width) || 240);
                var cross = 0;
                edges.forEach(function (e) {
                    var s = e.source || {}, t = e.target || {};
                    var sCell = nodes[s.cell], tCell = nodes[t.cell];
                    if (!sCell || !tCell) return;
                    var sp2 = portPos(sCell, s.port), tp2 = portPos(tCell, t.port);
                    if (!sp2 || !tp2) return;
                    var pts = [sp2].concat(e.vertices || [], [tp2]);
                    for (var i = 1; i < pts.length; i++) {
                        var a = pts[i - 1], b = pts[i];
                        // 竖直段跨越 lineY 且 x 落在蓝线区间
                        if (Math.abs(a.x - b.x) <= TOL &&
                            ((a.y - lineY) * (b.y - lineY) <= 0) &&
                            a.x >= x1 - TOL && a.x <= x2 + TOL) { cross++; break; }
                    }
                });
                var spec = String((d.attributes || {})["规格型号"] || "");
                var m = /^(\d+)\s*[x×*]/.exec(spec);
                var declared = m ? parseInt(m[1], 10) : 0;
                if (declared > 0 && cross > declared) {
                    add("cablecore", "错误", String(d.label || n.id), "电缆标注 " + declared + " 芯，实际穿过 " + cross + " 根导线");
                }
            });
        }

        return JSON.stringify({
            page: sheetKindStr,
            findings: findings,
            stats: { nodes: nodeList.length, edges: edges.length },
            pots: pots,
        });
    };
})();
