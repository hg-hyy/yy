// ============================================================
// 内置演示工程「电机正反转演示（内置）」生成器
//
//   主题：**三相异步电机正反转控制**
//
//   用户需求逐条落点：
//     · 380V 主电源进线与分配（三相五线，电位定义点接入）      → rev-power
//     · 主回路：两台接触器换相 + 热继电器 + 端子排 + 电机电缆   → rev-main
//     · 控制回路：正转/反转启动 + 自锁 + 互锁 + 停止 + 指示     → rev-ctrl
//     · 安装板 / 前面板 / 端子报表 / 结构 / 系统拓扑             → 报表与布置页
//     · 中断点、继电器必须有关联参考                          → js/16.crossref.js 统一算
//     · 必须使用：端子 / 电位参考点 / 电缆定义 / 中断点 /
//                 导线跨接 / T 节点 / 拐角
//
//   ★★ 导线铁律（2026-10-17 用户新增，必须遵守；2026-10-18 增加适用范围）：
//       ① 两端端口水平/垂直都不对齐 ⇒ 导线自动删除；
//       ② 同轴端口之间必须是直线，任何折点一律清除；
//       ③ 只通过端口自动连接（悬空端删除）；
//       ④ 改变走向只能靠 T 节点 / 拐角 / 条线 / 十字接头 / 连接分线器。
//     ①~④ **只约束电气原理图（schematic）页**。系统电缆连接图（system）页的电缆
//     两端天然不对齐、必须允许正交弯折（Z/L 形显式拐点）—— 只断言悬空/斜线/绕路，
//     不断言对齐（见 INJECT_IRON 的 systemSheet 分支与 rev-topo 页的 -W1）。
//     生成后由浏览器端 __demoCheckIronRules(sheetKind) 逐条断言。
//
//   运行方式：真 Chrome + CDP，逐页 loadDiagram → 施加方向 → 导出 JSON。
//      node build-demo-project-reversing.mjs --diag      只体检蓝图 + R1 报表回填（不出产物）
//      node build-demo-project-reversing.mjs --preview   逐页真渲染 + 越界/压标题栏/孤儿边断言 + 出图
//      node build-demo-project-reversing.mjs             重新生成 Resources/DemoProjectReversing.elecproj
//   ★ 改演示内容请重跑本脚本，不要手改 .elecproj —— 产物由 verify-demo-project-reversing.js 守着。
//   ★ 重跑后必须提交产物（out/*.elecproj 视需要 git add && git commit）：
//     演示数据随仓库 git 管理，"已提交 = 最新"；跑 node verify-demo-in-sync.mjs 核对。
// ============================================================

import { readFileSync, writeFileSync, existsSync, mkdirSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve, basename } from "node:path";
import { createHash } from "node:crypto";
import { spawn } from "node:child_process";
// ★ R1：报表引擎 —— 扫描全工程节点/导线，产出各工程表单的行数据（不硬编码样例）
import { buildReport } from "./report-engine.mjs";
// ── 共享模块（与 build-demo-project 共用，勿在此重复定义）──
import {
    INJECT_BUILDER, INJECT_AUDIT, INJECT_ALIASES,
    toPageSpec, writeRefAlignedNode, applyCrossRefsToPageJson,
    TABLE_FORM_FILES, defaultStructureManager,
} from "./page-builder-inject.js";

const __dirname = dirname(fileURLToPath(import.meta.url));
// ★ 自包含运行时：本文件与 report-engine.mjs / page-builder-inject.js / Electrical/（前端渲染页）
//   同处 skill 的 runtime/ 目录 ⇒ 任意机器拷贝即用，不依赖 TestStudio 仓库。
//   产物目录：SKILL_OUT_DIR 环境变量 > cwd/out（scaffold 生成的脚本会 patch 成固定绝对路径）。
const ELECTRICAL_DIR = resolve(__dirname, "Electrical");
const INDEX_HTML = resolve(ELECTRICAL_DIR, "index.html");
const OUT_DIR = resolve(process.env.SKILL_OUT_DIR || process.cwd(), "out");
const OUT_FILE = resolve(OUT_DIR, "DemoProjectReversing.elecproj");
const PAGE_DUMP = resolve(OUT_DIR, "DemoProjectReversing.pages.json");

const DIAG = process.argv.includes("--diag");
const PREVIEW = process.argv.includes("--preview");

// ── 生成即上线：产物写盘后自动导入产品 Web 画布（2026-10-24 固化进 skill）──
//   默认开启；`--no-import` 或 STUDIO_AUTO_IMPORT=0 关闭；`--api` 覆盖默认地址。
//   失败只告警不改退出码——产品没开是常态，不该阻断出图。
const NO_IMPORT = process.argv.includes("--no-import") || process.env.STUDIO_AUTO_IMPORT === "0";
const ARG_API = (() => { const i = process.argv.indexOf("--api"); return i >= 0 ? process.argv[i + 1] : null; })();
const STUDIO_API = (ARG_API || process.env.STUDIO_API || "http://127.0.0.1:5567").replace(/\/$/, "");

async function autoImportToStudio(file, api) {
    try {
        const st = await fetch(api + "/electrical/status", { signal: AbortSignal.timeout(3000) });
        if (!st.ok) throw new Error("status HTTP " + st.status);
        const status = await st.json();
        if (status.module !== "Electrical") throw new Error("该端口不是 TestStudio 电气模块 API");

        const name = basename(file).replace(/\.(elecproj|json)$/i, "");
        console.log(`\n── 自动导入产品画布（${api}）──`);
        const res = await fetch(api + "/electrical/import", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ path: file, name }),
            signal: AbortSignal.timeout(15000),
        });
        const body = await res.json().catch(() => ({}));
        if (res.ok && body.ok) {
            console.log(`✓ 已导入：「${body.project}」${body.pages} 页 —— 产品左侧「工程页导航器」可见，可继续编辑`);
            console.log(`  Web 查看器：${api}/`);
        } else {
            console.warn(`⚠ 自动导入失败（HTTP ${res.status}）：${body.error || "未知错误"} —— 产物已生成，可手动导入`);
        }
    } catch (e) {
        console.warn(`\n⚠ 跳过自动导入（${api} 不可达）：${e?.message || e}`);
        console.warn(`  产物已生成；启动 TestStudio 后手动导入：node scripts/deliver-to-studio.mjs "${file}"`);
    }
}

const SHOT_DIR = resolve(OUT_DIR, "shots");

const CANDIDATES = [
    ...(process.env.EDGE_PATH ? [process.env.EDGE_PATH] : []),
    ...(process.env.CHROME_PATH ? [process.env.CHROME_PATH] : []),
    "C:/Program Files/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
    "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
    "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
    "/usr/bin/google-chrome",
    "/usr/bin/chromium",
    "/usr/bin/microsoft-edge",
];

function findBrowser() {
    for (const p of CANDIDATES) if (existsSync(p)) return p;
    throw new Error("找不到 Chrome / Edge，无法生成演示工程");
}

const freePort = () => new Promise((res, rej) => {
    import("node:net").then(({ default: net }) => {
        const s = net.createServer();
        s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); });
        s.on("error", rej);
    });
});

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitJson(url, timeoutMs) {
    const deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
        try {
            const r = await fetch(url);
            if (r.ok) return await r.json();
        } catch { /* 还没起来 */ }
        await sleep(120);
    }
    throw new Error("等待 " + url + " 超时");
}

/** 极简 CDP 客户端（WebSocket + 自增 id + 等待响应） */
class Cdp {
    constructor(ws) {
        this.ws = ws; this.id = 0; this.pending = new Map();
        ws.addEventListener("message", (ev) => {
            let msg; try { msg = JSON.parse(ev.data); } catch { return; }
            if (msg.id && this.pending.has(msg.id)) {
                const { res, rej } = this.pending.get(msg.id);
                this.pending.delete(msg.id);
                if (msg.error) rej(new Error(msg.error.message)); else res(msg.result);
            }
        });
    }
    send(method, params = {}, sessionId) {
        const id = ++this.id;
        const payload = { id, method, params };
        if (sessionId) payload.sessionId = sessionId;
        return new Promise((res, rej) => {
            this.pending.set(id, { res, rej });
            this.ws.send(JSON.stringify(payload));
            setTimeout(() => { if (this.pending.has(id)) { this.pending.delete(id); rej(new Error(method + " 超时")); } }, 30000);
        });
    }
}

// ══════════════════════════════════════════════════════════════════════════
//  工程级常量
// ══════════════════════════════════════════════════════════════════════════
const AUTHOR = "演示工程师";
const COMPANY = "自动化工程事业部";
const CREATED = "2026-10-18 09:30:00";

// 工程表单占位符宏的上下文（与前端 15.table.js 的 TABLE_MACRO_LABEL / C# BuildTableMacroContext 对应）
const MACRO_CTX = {
    PROJECT_NAME: "电机正反转演示（内置）",
    PROJECT_NO: "MC-2026-002",
    PROJECT_DESC: "三相电机正反转控制演示工程（内置演示工程）",
    PROJECT_TYPE: "电气设计演示",
    COMPANY: "南京富岛信息工程有限公司",
    MANUFACTURER: "南京富岛信息工程有限公司",
    AUTHOR: "演示工程师",
    PROJECT_MANAGER: "演示工程师",
    INSTALL_SITE: "=MC+MCB 电机控制柜",
    SOURCE_ABBR: "DEMO",
    DATE_CREATE: "2026/10/18",
    DATE_EDIT: "2026/10/18",
    DATE_TODAY: "2026/10/18",
    PAGE_COUNT: "0",   // ★ 由 PAGES.length 反推（见 PAGES 定义之后），不要手改
};

/**
 * ★ R10-2 安装板器件定位：器件竖直中心落在导轨中心线上（DIN 安装画法）。
 *   ⚠ SYM_H / SYM_W 镜像自 3.graphdef.js / 2.symboldef.js 的 SYMBOL_DEFS，
 *     verify-demo-project-reversing.js 有源码级契约断言逐项比对，防止静默漂移。
 */
const RAIL_GROOVE_CY = 17.5;
const SYM_H = {
    Graph_Breaker_3P: 81,
    Graph_Breaker_2P: 81,
    Graph_KM_Contactor: 85,
    Graph_FR_ThermalRelay: 110,
    Graph_Terminal: 42.5,
    Graph_Terminal_PE: 48.6,
};
const SYM_W = {
    Graph_Breaker_3P: 81,
    Graph_Breaker_2P: 54,
    Graph_KM_Contactor: 45,
    Graph_FR_ThermalRelay: 46,
    Graph_Terminal: 6.2,
    Graph_Terminal_PE: 5.2,
};
/** 器件竖直中心对齐导轨中心线 → 返回该器件的 y（左上角） */
const railCenterY = (railY, type) => Math.round((railY + RAIL_GROOVE_CY - SYM_H[type] / 2) * 10) / 10;

/** 节点简写 → 满血 cell（尺寸/端口由前端 SYMBOL_DEFS 补齐，这里只给位置/位号/属性/方向） */
function n(id, type, x, y, label, attributes, extra) {
    const cell = Object.assign({ id, type, x, y, label, attributes: attributes || null }, extra || {});
    // ★ 拐角（Corner）就是"导线上的一个折点"，必须与导线同色（#38BDF8），
    //   否则蓝导线里夹一截红线（SYMBOL_DEFS 默认红色 = 设计器新放置高亮色）。
    if (type === "Corner") {
        cell.attrs = Object.assign({}, cell.attrs, { cornerLine: { stroke: "#38BDF8" } });
    }
    return cell;
}
/** 导线简写
 *  vertices：本工程**一律 "auto"** —— 拐点按两端端口真实坐标在生成期算出
 *  （所有端口严格同轴 ⇒ 取中点，视觉仍是直线，并进入"锁定走线"）。
 *  ★ 为什么全用 "auto"：导线铁律②要求同轴端口之间必须是一条直线；
 *    交给全局正交路由器会因元件净空折出小台阶（共线/绕路），锁定后可预期、可回归。
 *  potential：导线自己声明的电位（配色种子）—— 只在"被开关切换后仍属同一电位"
 *    且传播链断开的段上声明（见 rev-main 的 PE 段）。
 */
function w(from, fromPort, to, toPort, wireNumber, vertices, potential, spec, usage, noLabel) {
    const cell = { from, fromPort, to, toPort, wireNumber, vertices: vertices || null };
    if (potential) cell.potential = potential;
    // ★ 2026-10-18：系统电缆连接图的电缆标识（铁律5）—— spec/usage 进 data，
    //   构建期 5b 走 setEdgeCableSpec 挂完整标识「W: 规格 (用途)」。
    //   spec 取产品预设清单写法（`5*10mm² (AC380V主电源)`…）。
    if (noLabel) cell.noCableLabel = true;   // 显式不挂电缆标识（主回路三相并行用）
    if (spec) cell.spec = spec;
    if (usage) cell.usage = usage;
    return cell;
}

/** ★ 电缆/导线 L 形走线（2026-10-24 用户定版铁律）：中间落一个 Corner，两段各自同轴。
 *   与原理图同规 —— 换向只发生在 Corner 上，edge 本身永不弯折：
 *     · 拐点坐标显式 ⇒ 走线完全可控；
 *     · 不受 loadDiagram 的 manhattan 归一/路由器重算影响（实测 edge 弯折被降级：473 vs 174）；
 *     · 两段都是同轴直线 ⇒ len = manh，不触发绕路铁律。
 *   Corner 端口随 data.direction 切换（CORNER_DIRECTIONS，2026-10-24 修水合后才正确）：
 *     topLeft=└(top,right)  topRight=┘(top,left)
 *     bottomLeft=┌(right,bottom)  bottomRight=┐(left,top)
 *   @param fromSide/toSide  来源/目标相对拐角的方位（top/bottom/left/right）
 *   @returns { nodes:[Corner], edges:[两段边] } —— PAGES 里 spread：
 *            nodes: [ ..., ...cw.nodes ],  edges: [ ..., ...cw.edges ]
 */
const __CORNER_TABLE = [
    ["top", "right", "topLeft", "1", "2"],
    ["right", "top", "topLeft", "2", "1"],
    ["top", "left", "topRight", "1", "2"],
    ["left", "top", "topRight", "2", "1"],
    ["right", "bottom", "bottomLeft", "1", "2"],
    ["bottom", "right", "bottomLeft", "2", "1"],
];
function wL(fromId, fromPort, toId, toPort, wireNumber, cx, cy, opts) {
    opts = opts || {};
    const cid = opts.cornerId || ("cw_" + fromId + "_" + toId);
    const fs = opts.fromSide || "top", ts = opts.toSide || "right";
    let row = __CORNER_TABLE.find(r => r[0] === fs && r[1] === ts);
    let swap = false;
    if (!row) { row = __CORNER_TABLE.find(r => r[0] === ts && r[1] === fs); swap = !!row; }
    if (!row) {
        // 不支持的 L（如 left→bottom，物理上需要 ┓ 形，Corner 四朝向没有）⇒ 退化为直线并在日志提示
        console.warn("[wL] 不支持的转向组合 " + fs + "->" + ts + "（" + fromId + "→" + toId + "），已退化为直线；请改走 Z 形（两个 Corner）");
        return { nodes: [], edges: [ w(fromId, fromPort, toId, toPort, wireNumber, null, null, opts.spec, opts.usage) ] };
    }
    const [ , , dir, pA, pB ] = row;
    const inPort = swap ? pB : pA, outPort = swap ? pA : pB;
    return {
        nodes: [ n(cid, "Corner", cx, cy, "拐角", null, { dir }) ],
        edges: [
            w(fromId, fromPort, cid, inPort, (wireNumber || "-W") + "-a", null, null, opts.spec, opts.usage),
            w(cid, outPort, toId, toPort, (wireNumber || "-W") + "-b", null, null, opts.spec, opts.usage),
        ],
    };
}

// ── 小工具：电位参考点（6×6 PDP，口 in@(3,3)；helper 平移 +7/+12 使端口落在 x+10, y+15 网格口径）──
const PDP = (id, x, y, pot, voltage, section, color) => n(id, "Potential_Definition_Point", x + 7, y + 12, pot, {
    电位名称: pot, 电压等级: voltage, 导线截面: section, 导线颜色: color,
});

/** 端子（画布上单独放置 → stripTag/funcTag 由 __demoBuildPage 的 3b 同步） */
const XT = (id, x, y, label, strip, func) =>
    n(id, "Terminal", x, y, label, { 端子排: strip, 功能: func }, { attrs: { stripTag: { text: strip } } });

/** 本工程（演示工程 2）的结构管理器 —— = / + / & 三套结构标识符 */
function revStructureManager() {
    const mk = (arr) => arr.map(([Code, Description]) => ({ Code, Description, IsValid: true }));
    return {
        HigherLevelFunctions: mk([
            ["MC", "电机控制"], ["GP", "公用电源"],
        ]),
        MountingLocations: mk([
            ["MCB", "电机控制柜"], ["GPDB", "总配电箱"], ["FIELD", "电机现场"],
        ]),
        DocumentTypes: mk([
            ["Cover", "封面"], ["Contents", "目录"], ["Topology", "拓扑"], ["Plate", "布局"],
            ["Structure", "结构"], ["BOM", "物料清单"], ["Terminals", "端子"], ["Cables", "电缆"],
            ["EFS1", "原理图"],
        ]),
    };
}

// ══════════════════════════════════════════════════════════════════════════
//  15 页蓝图
// ══════════════════════════════════════════════════════════════════════════
const PAGES = [

    // ═══════════ 图纸集合（挂在项目根下） ═══════════════════════════════════
    {
        id: "rev-cover", title: "项目封面", docType: "Cover", pageIndex: 1,
        higher: "MC", location: "MCB",
        pageType: "封面", pageDesc: "工程封面扉页", sheetKind: "schematic",
        tableForm: "Table_Cover", nodes: [], edges: [],
    },
    {
        id: "rev-toc", title: "图纸目录", docType: "Contents", pageIndex: 2,
        higher: "MC", location: "MCB",
        pageType: "目录", pageDesc: "图纸目录与工程清单", sheetKind: "schematic",
        tableForm: "Table_DrawingDirectory", nodes: [], edges: [],
    },
    {
        id: "rev-bom", title: "部件汇总表", docType: "BOM", pageIndex: 3,
        higher: "MC", location: "MCB",
        pageType: "报表", pageDesc: "部件汇总表（采购 BOM）", sheetKind: "schematic",
        tableForm: "Table_PartSummary", nodes: [], edges: [],
    },
    {
        id: "rev-mat", title: "材料规格表", docType: "BOM", pageIndex: 4,
        higher: "MC", location: "MCB",
        pageType: "报表", pageDesc: "材料规格清单", sheetKind: "schematic",
        tableForm: "Table_MaterialSpec", nodes: [], edges: [],
    },
    {
        id: "rev-cables", title: "电缆总览", docType: "Cables", pageIndex: 5,
        higher: "MC", location: "MCB",
        pageType: "报表", pageDesc: "电缆总览表", sheetKind: "schematic",
        tableForm: "Table_CableOverview", nodes: [], edges: [],
    },
    {
        id: "rev-cablediag", title: "电缆图表", docType: "Cables", pageIndex: 6,
        higher: "MC", location: "MCB",
        pageType: "报表", pageDesc: "电缆接线图表", sheetKind: "schematic",
        tableForm: "Table_CableDiagram", nodes: [], edges: [],
    },

    // ═══════════ =GP 公用电源 380V：进线与分配 ═══════════════════════════════
    //  三相五线进线 → 电位定义点接入 → 主开关 → 拐角转向 → 水平分配母线 → 中断点出线
    //
    //  ★ 本页是全工程**唯一的电位定义源页**（L1/L2/L3/N/PE 各一个 PDP），
    //    其余图纸一律靠中断点标签（跨页电位）继承，不重复定义。
    //  ★ 零交叉布局：相线竖降 x=290/330/370 只落更低车道；N 竖降 x=180；
    //    PE 竖线 x=60 不遇任何母线；三条母线彼此不相交。
    {
        id: "rev-power", title: "380V 主电源进线与分配", docType: "EFS1",
        higher: "GP", location: "GPDB", pageIndex: 7,
        pageType: "多线原理图 (交互式)", pageDesc: "三相五线进线、电位定义点接入与分配",
        sheetKind: "schematic",
        frame: { title: "380V 主电源进线与分配", description: "三相五线制 / 电位定义点接入 / 分配", docNo: "MC-380-01" },
        nodes: [
            // ── 三相五线电位定义点（总进线入口，全工程唯一）──────────────
            //   端口在圆心 (x+10, y+15) ⇒ 端口列 = 60 / 180 / 290 / 330 / 370，
            //   与下方 QF0N / QF0 的进线端口逐一对齐 → 每根引入线都是纯竖直直线。
            PDP("p_pdp_pe", 50, 100, "PE", "AC380V", "16mm²", "GNYE"),
            PDP("p_pdp_n", 170, 100, "N", "AC380V", "16mm²", "BU"),
            PDP("p_pdp_l1", 280, 100, "L1", "AC380V", "25mm²", "YE"),
            PDP("p_pdp_l2", 320, 100, "L2", "AC380V", "25mm²", "GN"),
            PDP("p_pdp_l3", 360, 100, "L3", "AC380V", "25mm²", "RD"),
            // ── 进线电缆定义线 ───────────────────────────────────────────
            //   ★ 蓝线世界坐标 = [pos.x+100, pos.x+cableLine.x2]（x1 恒为几何常量 100，
            //     只能靠右端拉伸）⇒ 节点 x=65 / width=360 / cableLine.x2=360 时
            //     蓝线恰好横跨 N(180)/L1(290)/L2(330)/L3(370) 四根进线竖线 = 4 芯。
            //     铭牌文字区本地 x 0..100 → 世界 65..165，N 竖线(180)从其右侧掠过。
            n("p_w0", "Cable_Definition_Line", 65, 127, "-W0", {
                显示设备标识符: "-W0", 规格型号: "4x25mm²", 额定电压: "0.6/1kV", 功能文本: "总配电箱进线电缆",
            }, {
                width: 360,
                attrs: { cableLine: { x2: 360 }, cableHit: { x2: 360 } },
            }),
            // ── 主开关 ──────────────────────────────────────────────────
            n("p_qf0n", "Breaker_1P", 160, 190, "QF0N", { 型号: "iC65N-C16", 额定电流: "16A" }),
            // ── 进线端子 XT0（铁律⑪：电缆定义必须与端子配合）──
            XT("p_xt_l1", 280, 140, "1", "XT0", "进线 L1"),
            XT("p_xt_l2", 320, 140, "2", "XT0", "进线 L2"),
            XT("p_xt_l3", 360, 140, "3", "XT0", "进线 L3"),
            XT("p_xt_n", 170, 140, "4", "XT0", "进线 N"),
            n("p_qf0", "Breaker_3P", 270, 190, "QF0", { 型号: "NSX100F", 额定电流: "100A" }),
            // ── 拐角（topLeft：上口进 / 右口出）：相线由竖直转向水平分配母线 ──
            n("p_c_l3", "Corner", 360, 270, "拐角", null, { dir: "topLeft" }),
            n("p_c_l2", "Corner", 320, 330, "拐角", null, { dir: "topLeft" }),
            n("p_c_l1", "Corner", 280, 390, "拐角", null, { dir: "topLeft" }),
            n("p_c_n", "Corner", 170, 450, "拐角", null, { dir: "topLeft" }),
            // ── L1 母线中段 T 节点：分一路控制火线去控制回路页 ──────────
            n("p_t_l1c", "TNode", 760, 390, "T", null, { dir: "bottom" }),
            // ── PE 接地母排（全工程只此一处 PE 母线定义）──────
            n("p_gbb", "Ground_Busbar", 30, 570, "PE 母排", { 接地排: "TMY-25×3", 电压: "380V" }),
            // ── PE 出线拐角（topLeft：上口进 / 右口出）→ 水平走母排下方 ──
            n("p_c_pe", "Corner", 150, 610, "拐角", null, { dir: "topLeft" }),
            // ── 中断点出线（跨页分配）★ 全部 dir=right：与水平母线同向 ──
            //   ★ 中断点几何 10×10：dir=right 的端口轴线在 y+5（in@0,5 / out@7.5,5），
            //     因此节点 y 必须 = 母线 y − 5，端口才正好落在母线直线上。
            n("p_ip_m_l3", "InterruptionPoint", 980, 275, "L3", null, { dir: "right" }),
            n("p_ip_m_l2", "InterruptionPoint", 980, 335, "L2", null, { dir: "right" }),
            n("p_ip_m_l1", "InterruptionPoint", 980, 395, "L1", null, { dir: "right" }),
            // 控制火线：L1 母线 → T 节点下分支 → 竖直下扎 → 中断点（dir=bottom，与竖线同向）
            n("p_ip_c_l1", "InterruptionPoint", 765, 435, "L1", null, { dir: "bottom" }),
            // N 出线（供控制回路页）
            n("p_ip_c_n", "InterruptionPoint", 980, 455, "N", null, { dir: "right" }),
            // PE 出线（供主回路页）：走母排下方 y=620，避开铜条（铜条在世界 y=590）
            n("p_ip_m_pe", "InterruptionPoint", 980, 615, "PE", null, { dir: "right" }),
        ],
        edges: [
            // 电位定义点 → 主开关（逐列纯竖直，零拐点）
            w("p_pdp_l1", "in", "p_xt_l1", "1", "L1", "auto"),
            w("p_xt_l1", "2", "p_qf0", "1", "L1", "auto"),
            w("p_pdp_l2", "in", "p_xt_l2", "1", "L2", "auto"),
            w("p_xt_l2", "2", "p_qf0", "3", "L2", "auto"),
            w("p_pdp_l3", "in", "p_xt_l3", "1", "L3", "auto"),
            w("p_xt_l3", "2", "p_qf0", "5", "L3", "auto"),
            w("p_pdp_n", "in", "p_xt_n", "1", "N", "auto"),
            w("p_xt_n", "2", "p_qf0n", "1", "N", "auto"),
            // PE：电位定义点 → 一路竖直下扎进 PE 母排第 2 个螺栓口
            w("p_pdp_pe", "in", "p_gbb", "PE2", "PE", "auto"),
            // 主开关 → 拐角 → 水平分配母线（L3 最高、L1 最低，互不相交）
            w("p_qf0", "6", "p_c_l3", "1", "L3-a", "auto"),
            w("p_qf0", "4", "p_c_l2", "1", "L2-a", "auto"),
            w("p_qf0", "2", "p_c_l1", "1", "L1-a", "auto"),
            w("p_qf0n", "2", "p_c_n", "1", "N-a", "auto"),
            // 分配母线 → 中断点（水平直线，中断点 dir=right 与走向一致）
            w("p_c_l3", "2", "p_ip_m_l3", "in", "L3-b", "auto"),
            w("p_c_l2", "2", "p_ip_m_l2", "in", "L2-b", "auto"),
            // L1 母线：拐角 → T 节点（贯通 1/2）→ 中断点
            w("p_c_l1", "2", "p_t_l1c", "1", "L1-b", "auto"),
            w("p_t_l1c", "2", "p_ip_m_l1", "in", "L1-c", "auto"),
            // 控制火线分支：T 节点 3 号口（下）→ 竖直 → 中断点 in
            w("p_t_l1c", "3", "p_ip_c_l1", "in", "L1-C", "auto"),
            // N 母线 → 中断点
            w("p_c_n", "2", "p_ip_c_n", "in", "N-b", "auto"),
            // PE 母排 → 出线中断点：PE7(160,590) → 下扎到拐角 → 水平 y=620 → 中断点
            //   （走母排下方：直接水平出线会整段压在铜条上 → 探针判「自穿透」）
            w("p_gbb", "PE7", "p_c_pe", "1", "PE-b", "auto"),
            w("p_c_pe", "2", "p_ip_m_pe", "in", "PE-c", "auto"),
        ],
    },

    // ═══════════ =MC 电机控制 · 主回路 ══════════════════════════════════════
    //  三相进线中断点（KM1 直连 / KM2 交叉换相）→ 接触器主触点 →
    //  U/V/W 水平母排（跨接穿越）→ 热继电器 → 端子排 XT1 → 电机 M1
    //
    //  ★ 正反转接线惯例：KM2 **进线交叉**（L3→KM2.1 / L1→KM2.3），出线直通
    //    ⇒ U/W 两相对调 → 电机反转；KM1 直通 → 正转。
    //  ★ 母排层次（自上而下）：V=315 / U=365 / W=405。
    //    中相 V 不换相（两台接触器都落同一层）；U/W 两层被 KM 输出竖线穿越，
    //    穿越点一律挂「导线跨接」（相交不相连）。
    //  ★ 每层母排末端由拐角收口（规则④），T 节点贯通口 1/2 两端都接线。
    {
        id: "rev-main", title: "电机主回路（正反转）", docType: "EFS1",
        higher: "MC", location: "MCB", pageIndex: 8,
        pageType: "多线原理图 (交互式)", pageDesc: "两台接触器换相、热继电器、端子排与电机电缆",
        sheetKind: "schematic",
        frame: { title: "电机主回路（正反转）", description: "动力回路 / 接触器换相 / 多线原理图", docNo: "MC-MAIN-01" },
        nodes: [
            // ── 进线中断点（来自 380V 页）★ dir=bottom：顶点朝下、与竖线共线 ──
            //   ★ 端口轴线 x+5 必须与 KM 顶口 x 重合 → 出线纯竖直
            n("m_ip_a1", "InterruptionPoint", 350, 40, "L1", null, { dir: "bottom" }),
            n("m_ip_a2", "InterruptionPoint", 390, 40, "L2", null, { dir: "bottom" }),
            n("m_ip_a3", "InterruptionPoint", 430, 40, "L3", null, { dir: "bottom" }),
            // KM2 进线交叉：L3→端口1 / L2→端口2 / L1→端口3
            n("m_ip_b1", "InterruptionPoint", 650, 40, "L3", null, { dir: "bottom" }),
            n("m_ip_b2", "InterruptionPoint", 690, 40, "L2", null, { dir: "bottom" }),
            n("m_ip_b3", "InterruptionPoint", 730, 40, "L1", null, { dir: "bottom" }),
            // PE 进线（柜内接地）
            n("m_ip_pe", "InterruptionPoint", 55, 40, "PE", null, { dir: "bottom" }),
            // ── 接触器主触点 ─────────────────────────────────────────────
            n("m_km1", "KM_Contactor_Main", 335, 225, "KM1", { 型号: "LC1D25", 额定电流: "25A" }),
            n("m_km2", "KM_Contactor_Main", 635, 225, "KM2", { 型号: "LC1D25", 额定电流: "25A" }),
            // ── V 母排（y=315，中相不换相）──────────────────────────────
            n("m_c_v0", "Corner", 280, 305, "拐角", null, { dir: "bottomLeft" }),   // 左端：母线折向下入 FR
            n("m_j_v1", "Wire_Jumper", 335, 295, "跨接"),   // 跨 KM1.T1 竖线（x=355）
            n("m_tV_1", "TNode", 385, 305, "T", null, { dir: "top" }),              // KM1.T2 接入（x=395）
            n("m_j_v2", "Wire_Jumper", 415, 295, "跨接"),   // 跨 KM1.T3 竖线（x=435）
            n("m_j_v3", "Wire_Jumper", 635, 295, "跨接"),   // 跨 KM2.T1 竖线（x=655）
            n("m_tV_2", "TNode", 685, 305, "T", null, { dir: "top" }),              // KM2.T2 接入（x=695）
            n("m_c_v1", "Corner", 715, 305, "拐角", null, { dir: "leftBottom" }),   // 右端收口
            // ── U 母排（y=365，U 相）────────────────────────────────────
            n("m_c_u0", "Corner", 240, 355, "拐角", null, { dir: "bottomLeft" }),   // 左端：折向下入 FR.L1
            n("m_j_frv", "Wire_Jumper", 270, 345, "跨接"),  // 跨 FR.L2 竖线（x=290）
            n("m_tU_1", "TNode", 345, 355, "T", null, { dir: "top" }),              // KM1.T1 接入（x=355）
            n("m_j_u1", "Wire_Jumper", 415, 345, "跨接"),   // 跨 KM1.T3 竖线（x=435）
            n("m_j_u2", "Wire_Jumper", 635, 345, "跨接"),   // 跨 KM2.T1 竖线（x=655）
            n("m_tU_2", "TNode", 725, 355, "T", null, { dir: "top" }),              // KM2.T3 接入（x=735）
            n("m_c_u1", "Corner", 755, 355, "拐角", null, { dir: "leftBottom" }),   // 右端收口
            // ── W 母排（y=405，W 相）────────────────────────────────────
            n("m_c_w0", "Corner", 320, 395, "拐角", null, { dir: "bottomLeft" }),   // 左端：折向下入 FR.L3
            n("m_tW_1", "TNode", 425, 395, "T", null, { dir: "top" }),              // KM1.T3 接入（x=435）
            n("m_tW_2", "TNode", 645, 395, "T", null, { dir: "top" }),              // KM2.T1 接入（x=655）
            n("m_c_w1", "Corner", 675, 395, "拐角", null, { dir: "leftBottom" }),   // 右端收口
            // ── 热继电器 → 端子排 → 电机 ────────────────────────────────
            n("m_fr1", "FR_ThermalRelay", 230, 425, "FR1", { 型号: "JR28-25", 额定电流: "16A" }),
            XT("m_xt1", 240, 490, "1", "XT1", "M1 U 相"),
            XT("m_xt2", 280, 490, "2", "XT1", "M1 V 相"),
            XT("m_xt3", 320, 490, "3", "XT1", "M1 W 相"),
            n("m_m1", "Motor_3P", 250, 530, "M1", { 型号: "Y2-100L1-4", 功率: "2.2kW" }),
            // ── PE 接地母排 + 收口拐角 ─────────────────────────────────
            n("m_gbb", "Ground_Busbar", 180, 600, "PE 母排", { 接地排: "TMY-25×3", 电压: "380V" }),
            n("m_c_pe1", "Corner", 50, 560, "拐角", null, { dir: "topLeft" }),
            n("m_c_pe2", "Corner", 180, 560, "拐角", null, { dir: "leftBottom" }),
            // ── 电机动力电缆定义线（蓝线世界 y=520，跨越 XT→电机三根竖线 = 3 芯）──
            //   ★ PE 单独敷设（电机 PE 直下接地母排），故本电缆为 3 芯。
            n("m_w1", "Cable_Definition_Line", 110, 480, "-W1", {
                显示设备标识符: "-W1", 规格型号: "3x2.5mm²", 额定电压: "0.6/1kV", 功能文本: "电机动力电缆",
            }),
        ],
        edges: [
            // ① 进线中断点 → 接触器主触点（纯竖直直线）
            w("m_ip_a1", "out", "m_km1", "L1", "L1", "auto"),
            w("m_ip_a2", "out", "m_km1", "L2", "L2", "auto"),
            w("m_ip_a3", "out", "m_km1", "L3", "L3", "auto"),
            w("m_ip_b1", "out", "m_km2", "L1", "L3", "auto"),
            w("m_ip_b2", "out", "m_km2", "L2", "L2", "auto"),
            w("m_ip_b3", "out", "m_km2", "L3", "L1", "auto"),
            // ② 接触器输出 → 母排（跨接符号 = 相交不相连）
            //   ★ 中相 V 不换相：KM1.T2 / KM2.T2 直落各自上方的 V 母排 T 节点
            w("m_km1", "T1", "m_j_v1", "V1", "U-a", "auto"),
            w("m_j_v1", "V2", "m_tU_1", "3", "U-b", "auto"),
            w("m_km1", "T2", "m_tV_1", "3", "V-a", "auto"),
            w("m_km1", "T3", "m_j_v2", "V1", "W-a", "auto"),
            w("m_j_v2", "V2", "m_j_u1", "V1", "W-b", "auto"),
            w("m_j_u1", "V2", "m_tW_1", "3", "W-c", "auto"),
            w("m_km2", "T1", "m_j_v3", "V1", "W-d", "auto"),
            w("m_j_v3", "V2", "m_j_u2", "V1", "W-e", "auto"),
            w("m_j_u2", "V2", "m_tW_2", "3", "W-f", "auto"),
            w("m_km2", "T3", "m_tU_2", "3", "U-c", "auto"),
            w("m_km2", "T2", "m_tV_2", "3", "V-b", "auto"),
            // ③ V 母排（y=315）
            w("m_c_v0", "1", "m_j_v1", "H1", "V-1", "auto"),
            w("m_j_v1", "H2", "m_tV_1", "1", "V-2", "auto"),
            w("m_tV_1", "2", "m_j_v2", "H1", "V-3", "auto"),
            w("m_j_v2", "H2", "m_j_v3", "H1", "V-4", "auto"),
            w("m_j_v3", "H2", "m_tV_2", "1", "V-5", "auto"),
            w("m_tV_2", "2", "m_c_v1", "1", "V-6", "auto"),
            // ④ U 母排（y=365）
            w("m_c_u0", "1", "m_j_frv", "H1", "U-1", "auto"),
            w("m_j_frv", "H2", "m_tU_1", "1", "U-2", "auto"),
            w("m_tU_1", "2", "m_j_u1", "H1", "U-3", "auto"),
            w("m_j_u1", "H2", "m_j_u2", "H1", "U-4", "auto"),
            w("m_j_u2", "H2", "m_tU_2", "1", "U-5", "auto"),
            w("m_tU_2", "2", "m_c_u1", "1", "U-6", "auto"),
            // ⑤ W 母排（y=405，零跨接）
            w("m_c_w0", "1", "m_tW_1", "1", "W-1", "auto"),
            w("m_tW_1", "2", "m_tW_2", "1", "W-2", "auto"),
            w("m_tW_2", "2", "m_c_w1", "1", "W-3", "auto"),
            // ⑥ 母排 → 热继电器（V 相经跨接符号的 V 通道穿越 U 母排）
            w("m_fr1", "L1", "m_c_u0", "2", "U-x", "auto"),
            w("m_fr1", "L2", "m_j_frv", "V2", "V-x", "auto"),
            w("m_j_frv", "V1", "m_c_v0", "2", "V-y", "auto"),
            w("m_fr1", "L3", "m_c_w0", "2", "W-x", "auto"),
            // ⑦ FR → 端子排 → 电机
            w("m_fr1", "T1", "m_xt1", "1", "U-t", "auto"),
            w("m_fr1", "T2", "m_xt2", "1", "V-t", "auto"),
            w("m_fr1", "T3", "m_xt3", "1", "W-t", "auto"),
            w("m_xt1", "2", "m_m1", "U", "U-m", "auto"),
            w("m_xt2", "2", "m_m1", "V", "V-m", "auto"),
            w("m_xt3", "2", "m_m1", "W", "W-m", "auto"),
            // ⑧ PE：中断点 → 拐角 → 拐角 → 母排 PE1；电机 PE → 母排 PE6
            //   ★ 母排不是电位穿透件 ⇒ 电机侧那段的电位必须由导线自己声明，
            //     否则整段保持默认蓝（PE 应染黄绿虚线）。
            w("m_ip_pe", "out", "m_c_pe1", "1", "PE-a", "auto"),
            w("m_c_pe1", "2", "m_c_pe2", "1", "PE-b", "auto"),
            w("m_c_pe2", "2", "m_gbb", "PE1", "PE-c", "auto"),
            w("m_m1", "PE", "m_gbb", "PE6", "PE-d", "auto", "PE"),
        ],
    },

    // ═══════════ =MC 电机控制 · 控制回路 ════════════════════════════════════
    //  L(控制+) → QF2 双极 → SB3 停止(NC) → FR1 常闭(95-96) → 控制+ 母线
    //  支路 A 正转：SB1(NO) ∥ KM1 常开(51-52) → KM2 常闭(53-54) → KM1 线圈 → N
    //  支路 B 反转：SB2(NO) ∥ KM2 常开(51-52) → KM1 常闭(53-54) → KM2 线圈 → N
    //  支路 C/D 指示：KM 第二常开(61-62) → 指示灯 → N
    //  N ← QF2 ← 端子 XT2 ← 380V 页 N 中断点（竖线全程下绕，跨控制+ 母线用跨接）
    //
    //  ★ 控制线编号按 IEC 惯例：L 侧 1/3/5/7，支路 9/11/13（正转）、19/21/23（反转）、
    //    31/33 与 41/43（指示），N 侧 2/0。
    {
        id: "rev-ctrl", title: "电机控制回路", docType: "EFS1",
        higher: "MC", location: "MCB", pageIndex: 9,
        pageType: "多线原理图 (交互式)", pageDesc: "正反转启动、自锁、互锁、停止与指示回路",
        sheetKind: "schematic",
        frame: { title: "电机控制回路", description: "220V 控制回路 / 正反转互锁", docNo: "MC-CTRL-01" },
        nodes: [
            // ── 左侧电源列（L 在 x=90，N 在 x=130）─────────────────────
            n("c_ip_l", "InterruptionPoint", 85, 40, "L1", null, { dir: "bottom" }),
            n("c_ip_n", "InterruptionPoint", 125, 40, "N", null, { dir: "bottom" }),
            XT("c_xt_l", 80, 70, "1", "XT2", "控制电源 L"),
            XT("c_xt_n", 120, 70, "2", "XT2", "控制电源 N"),
            n("c_qf2", "Breaker_2P", 70, 110, "QF2", { 型号: "iC65N-C10", 额定电流: "10A" }),
            n("c_sb3", "Button_NC", 70, 185, "SB3", { 型号: "LA38-11Z", 功能: "停止" }),
            n("c_fr1c", "FR_Contact_NC", 60, 265, "FR1", { 型号: "JR28-25", 触点: "95-96 NC" }),
            // ── 控制+ 母线左端拐角（topLeft：上口进 / 右口出）────────────
            n("c_c_fr", "Corner", 80, 335, "拐角", null, { dir: "topLeft" }),
            // ── N 线下绕跨接（竖线 x=130 穿越控制+ 母线 y=345）───────────
            //   ★ Wire_Jumper 的 H 通道在 y+20 ⇒ 节点 y = 母线高 − 20 = 325
            n("c_j_n", "Wire_Jumper", 110, 325, "跨接"),
            // ── 支路 A 正转（colX=380，自锁触点列 auxX=310）──────────────
            n("c_tA0", "TNode", 300, 335, "T", null, { dir: "bottom" }),
            n("c_km1a", "KM_Aux_LADN02", 295, 375, "KM1", { 型号: "LADN02" }),
            n("c_tB0", "TNode", 370, 335, "T", null, { dir: "bottom" }),
            n("c_sb1", "Button_NO", 350, 375, "SB1", { 型号: "LA38-11N", 功能: "正转启动" }),
            n("c_cA", "Corner", 300, 455, "拐角", null, { dir: "topLeft" }),
            // 接合 T 节点（left：上口进按钮列 / 左口进自锁列 / 下口出互锁）
            n("c_tJ", "TNode", 370, 455, "T", null, { dir: "left" }),
            n("c_km2nc", "KM_Aux_LADN11", 365, 485, "KM2", { 型号: "LADN11" }),
            n("c_km1c", "KM_Contactor_Coil", 360, 555, "KM1", { 型号: "LC1D25", 线圈电压: "AC220V" }),
            n("c_tN", "TNode", 370, 615, "T", null, { dir: "top" }),
            // ── 支路 B 反转（整体 +200）────────────────────────────────
            n("c_tA2", "TNode", 500, 335, "T", null, { dir: "bottom" }),
            n("c_km2a", "KM_Aux_LADN02", 495, 375, "KM2", { 型号: "LADN02" }),
            n("c_tB2", "TNode", 570, 335, "T", null, { dir: "bottom" }),
            n("c_sb2", "Button_NO", 550, 375, "SB2", { 型号: "LA38-11N", 功能: "反转启动" }),
            n("c_cB", "Corner", 500, 455, "拐角", null, { dir: "topLeft" }),
            n("c_tJ2", "TNode", 570, 455, "T", null, { dir: "left" }),
            n("c_km1nc", "KM_Aux_LADN11", 565, 485, "KM1", { 型号: "LADN11" }),
            n("c_km2c", "KM_Contactor_Coil", 560, 555, "KM2", { 型号: "LC1D25", 线圈电压: "AC220V" }),
            n("c_tN2", "TNode", 570, 615, "T", null, { dir: "top" }),
            // ── 支路 C 正转指示（KM1 第二常开 61-62 → HL1）──────────────
            n("c_tC0", "TNode", 700, 335, "T", null, { dir: "bottom" }),
            n("c_km1a2", "KM_Aux_LADN02", 695, 375, "KM1", { 型号: "LADN02" }),
            n("c_hl1", "PilotLight_Green", 690, 455, "HL1", { 型号: "AD16-22GN", 颜色: "绿色", 工作电压: "AC220V" }),
            n("c_tN3", "TNode", 700, 615, "T", null, { dir: "top" }),
            // ── 支路 D 反转指示（KM2 第二常开 61-62 → HL2）──────────────
            n("c_tD0", "TNode", 840, 335, "T", null, { dir: "bottom" }),
            n("c_km2a2", "KM_Aux_LADN02", 835, 375, "KM2", { 型号: "LADN02" }),
            n("c_hl2", "PilotLight_Yellow", 830, 455, "HL2", { 型号: "AD16-22YE", 颜色: "黄色", 工作电压: "AC220V" }),
            n("c_tN4", "TNode", 840, 615, "T", null, { dir: "top" }),
            // ── 母线末端收口拐角 ───────────────────────────────────────
            n("c_cEnd", "Corner", 870, 335, "拐角", null, { dir: "leftBottom" }),
            n("c_cNEnd", "Corner", 870, 615, "拐角", null, { dir: "leftBottom" }),
            // ── N 线下绕末端拐角（topLeft：上口进 / 右口出）──────────────
            n("c_c_n3", "Corner", 120, 615, "拐角", null, { dir: "topLeft" }),
        ],
        edges: [
            // ① L 列：中断点 → 端子 → QF2.1
            w("c_ip_l", "out", "c_xt_l", "1", "1", "auto"),
            w("c_xt_l", "2", "c_qf2", "1", "1", "auto"),
            // ② N 列：中断点 → 端子 → QF2.3
            w("c_ip_n", "out", "c_xt_n", "1", "2", "auto"),
            w("c_xt_n", "2", "c_qf2", "3", "2", "auto"),
            // ③ L 列下行：QF2.2 → SB3 → FR1 常闭 → 拐角 → 控制+ 母线
            w("c_qf2", "2", "c_sb3", "11", "3", "auto"),
            w("c_sb3", "12", "c_fr1c", "95", "5", "auto"),
            w("c_fr1c", "96", "c_c_fr", "1", "7", "auto"),
            // ④ 控制+ 母线（y=345）：N 竖线穿越处由跨接符号打断
            w("c_c_fr", "2", "c_j_n", "H1", "7", "auto"),
            w("c_j_n", "H2", "c_tA0", "1", "7", "auto"),
            w("c_tA0", "2", "c_tB0", "1", "7", "auto"),
            w("c_tB0", "2", "c_tA2", "1", "7", "auto"),
            w("c_tA2", "2", "c_tB2", "1", "7", "auto"),
            w("c_tB2", "2", "c_tC0", "1", "7", "auto"),
            w("c_tC0", "2", "c_tD0", "1", "7", "auto"),
            w("c_tD0", "2", "c_cEnd", "1", "7", "auto"),
            // ⑤ N 线下绕：QF2.4 → 跨接 V 通道 → 拐角 → N 母线
            w("c_qf2", "4", "c_j_n", "V1", "2", "auto"),
            w("c_j_n", "V2", "c_c_n3", "1", "0", "auto"),
            // ⑥ N 母线（y=625）
            w("c_c_n3", "2", "c_tN", "1", "0", "auto"),
            w("c_tN", "2", "c_tN2", "1", "0", "auto"),
            w("c_tN2", "2", "c_tN3", "1", "0", "auto"),
            w("c_tN3", "2", "c_tN4", "1", "0", "auto"),
            w("c_tN4", "2", "c_cNEnd", "1", "0", "auto"),
            // ⑦ 支路 A：自锁触点列 + 启动按钮列 → 接合 T 节点 → 互锁 → 线圈 → N
            w("c_tA0", "3", "c_km1a", "51", "7", "auto", "L1"),
            w("c_km1a", "52", "c_cA", "1", "9", "auto", "L1"),
            w("c_cA", "2", "c_tJ", "3", "9", "auto", "L1"),
            w("c_tB0", "3", "c_sb1", "13", "7", "auto"),
            w("c_sb1", "14", "c_tJ", "1", "11", "auto", "L1"),
            w("c_tJ", "2", "c_km2nc", "53", "11", "auto", "L1"),
            w("c_km2nc", "54", "c_km1c", "A1", "13", "auto", "L1"),
            w("c_km1c", "A2", "c_tN", "3", "0", "auto", "N"),
            // ⑧ 支路 B（反转）
            w("c_tA2", "3", "c_km2a", "51", "7", "auto", "L1"),
            w("c_km2a", "52", "c_cB", "1", "19", "auto", "L1"),
            w("c_cB", "2", "c_tJ2", "3", "19", "auto", "L1"),
            w("c_tB2", "3", "c_sb2", "13", "7", "auto"),
            w("c_sb2", "14", "c_tJ2", "1", "21", "auto", "L1"),
            w("c_tJ2", "2", "c_km1nc", "53", "21", "auto", "L1"),
            w("c_km1nc", "54", "c_km2c", "A1", "23", "auto", "L1"),
            w("c_km2c", "A2", "c_tN2", "3", "0", "auto", "N"),
            // ⑨ 支路 C 正转指示
            w("c_tC0", "3", "c_km1a2", "51", "7", "auto"),
            w("c_km1a2", "52", "c_hl1", "X1", "31", "auto", "L1"),
            w("c_hl1", "X2", "c_tN3", "3", "0", "auto", "N"),
            // ⑩ 支路 D 反转指示
            w("c_tD0", "3", "c_km2a2", "51", "7", "auto"),
            w("c_km2a2", "52", "c_hl2", "X1", "41", "auto", "L1"),
            w("c_hl2", "X2", "c_tN4", "3", "0", "auto", "N"),
        ],
    },

    // ═══════════ =MC 电机控制 · 安装板布置 ══════════════════════════════════
    //  柜内安装底板 920×540：上线槽 → 主导轨（QF0 / QF2 / KM1 / KM2 / FR1）
    //  → 下线槽 → 端子导轨（XT1:1/2/3 + XT2:1/2）
    {
        id: "rev-install", title: "电机控制柜安装板布置", docType: "Plate",
        higher: "MC", location: "MCB", pageIndex: 10,
        pageType: "安装板布局", pageDesc: "控制柜内器件物理布置图（柜内安装底板）", sheetKind: "graphic",
        frame: { title: "电机控制柜安装板布置", description: "2D 安装板布局 / 柜内安装底板", docNo: "MC-PL-01" },
        nodes: [
            // 底板：x 70..990 / y 70..610（图框可用区 x35..1030 / y36..640）
            n("bp1", "Panel_Backplate", 70, 70, "柜内安装底板", null, { width: 920, height: 540 }),
            // 上线槽 + 主导轨（器件竖直中心骑跨导轨中心线 y=202.5）
            n("cd1", "Panel_CableDuct", 180, 95, "线槽"),
            n("dr1", "Panel_DinRail", 180, 185, "导轨"),
            n("g_qf0", "Graph_Breaker_3P", 215, railCenterY(185, "Graph_Breaker_3P"), "QF0", { 型号: "NSX100F" }),
            n("g_qf2", "Graph_Breaker_2P", 335, railCenterY(185, "Graph_Breaker_2P"), "QF2", { 型号: "iC65N-C10" }),
            n("g_km1", "Graph_KM_Contactor", 425, railCenterY(185, "Graph_KM_Contactor"), "KM1", { 型号: "LC1D25" }),
            n("g_km2", "Graph_KM_Contactor", 495, railCenterY(185, "Graph_KM_Contactor"), "KM2", { 型号: "LC1D25" }),
            n("g_fr1", "Graph_FR_ThermalRelay", 575, railCenterY(185, "Graph_FR_ThermalRelay"), "FR1", { 型号: "JR28-25" }),
            // 下线槽 + 端子导轨（端子排独立成排）
            n("cd2", "Panel_CableDuct", 180, 430, "线槽"),
            n("dr2", "Panel_DinRail", 180, 505, "导轨"),
            n("g_xt11", "Graph_Terminal", 300, railCenterY(505, "Graph_Terminal"), "XT1:1", null),
            n("g_xt12", "Graph_Terminal", 320, railCenterY(505, "Graph_Terminal"), "XT1:2", null),
            n("g_xt13", "Graph_Terminal", 340, railCenterY(505, "Graph_Terminal"), "XT1:3", null),
            n("g_xt21", "Graph_Terminal", 400, railCenterY(505, "Graph_Terminal"), "XT2:1", null),
            n("g_xt22", "Graph_Terminal", 420, railCenterY(505, "Graph_Terminal"), "XT2:2", null),
        ],
        edges: [],
    },

    // ═══════════ =MC 电机控制 · 前面板布置 ══════════════════════════════════
    //  门板 800×520：上排指示灯（HL1 正转 / HL2 反转），下排按钮（SB1/SB2/SB3）
    {
        id: "rev-door", title: "电机控制柜前面板布置", docType: "Plate",
        higher: "MC", location: "MCB", pageIndex: 11,
        pageType: "安装板布局", pageDesc: "控制柜门板操作件布置图（前面板）", sheetKind: "graphic",
        frame: { title: "电机控制柜前面板布置", description: "2D 安装板布局 / 前面板（门板）", docNo: "MC-PL-02" },
        nodes: [
            n("door1", "Panel_Door", 100, 40, "控制柜前面板", null, { width: 800, height: 520 }),
            // 上排：正转 / 反转指示灯
            n("g_hl1", "Graph_PilotLight_Green", 250, 160, "HL1", { 颜色: "绿色", 功能: "正转指示" }),
            n("g_hl2", "Graph_PilotLight_Yellow", 330, 160, "HL2", { 颜色: "黄色", 功能: "反转指示" }),
            // 下排：正转启动 / 反转启动 / 停止
            n("g_sb1", "Graph_Button_NO", 230, 330, "SB1", { 功能: "正转启动" }),
            n("g_sb2", "Graph_Button_NO", 310, 330, "SB2", { 功能: "反转启动" }),
            n("g_sb3", "Graph_Button_NC", 390, 330, "SB3", { 功能: "停止" }),
        ],
        edges: [],
    },

    // ═══════════ 端子 / 结构报表 ═══════════════════════════════════════════
    {
        id: "rev-terminals", title: "端子排总览", docType: "Terminals",
        higher: "MC", location: "MCB", pageIndex: 12,
        pageType: "报表", pageDesc: "端子排总览表", sheetKind: "schematic",
        tableForm: "Table_TerminalStripOverview", nodes: [], edges: [],
    },
    {
        id: "rev-termdiag", title: "端子图表", docType: "Terminals",
        higher: "MC", location: "MCB", pageIndex: 13,
        pageType: "报表", pageDesc: "端子接线图表", sheetKind: "schematic",
        tableForm: "Table_TerminalDiagram", nodes: [], edges: [],
    },
    {
        id: "rev-struct", title: "结构标识符总览", docType: "Structure",
        higher: "MC", location: "MCB", pageIndex: 14,
        pageType: "报表", pageDesc: "= / + / & 结构标识符总览", sheetKind: "schematic",
        tableForm: "Table_StructureOverview", nodes: [], edges: [],
    },

    // ═══════════ =MC 电机控制 · 系统拓扑 ════════════════════════════════════
    //  总配电箱 (+GPDB) ──W0──▶ 电机控制柜 (+MCB) ──W1──▶ 现场电机 M1
    //  ★ 2026-10-18：-W1 示范**系统电缆连接图的合法弯折电缆** —— 现场电机刻意不放在
    //    控制柜底口正下方（两端端口两个方向都不对齐），电缆走 Z 形正交折线。
    //    系统图豁免"端口对齐"铁律（铁律只约束电气原理图），弯折由显式拐点表达。
    {
        id: "rev-topo", title: "电机正反转系统电缆连接图", docType: "Topology",
        higher: "MC", location: "FIELD", pageIndex: 15,
        pageType: "系统图", pageDesc: "全系统电缆拓扑：总配电箱 / 电机控制柜 + 现场电机",
        sheetKind: "system",
        frame: { title: "电机正反转系统电缆连接图", description: "系统拓扑 / 电缆连接", docNo: "MC-SYS-01" },
        nodes: [
            n("s_gpdb", "Sys_Cabinet", 60, 110, "总配电箱 +GPDB"),
            n("s_cab", "Sys_Cabinet", 400, 110, "电机控制柜 +MCB"),
            n("s_m1", "Sys_Ex_Fan_Motor", 560, 330, "M1 电机 2.2kW", { 型号: "Y2-100L1-4", 功率: "2.2kW" }),
            n("s_tn1", "TextNote", 60, 470, "电源：总配电箱 (+GPDB) 引入 380V 三相五线电源，经 -W0 电缆接入电机控制柜 (+MCB) 总开关 QF0；控制电源取 L1/N 经 QF2 保护。", null, { width: 400, height: 70 }),
            n("s_tn2", "TextNote", 520, 470, "现场：控制柜底部 C3 口经 -W1 电缆 (4x2.5mm²) 接至现场电机 M1；柜内 KM1/KM2 为正反转接触器，经 FR1 热继电器与 XT1 端子排向电机供电。", null, { width: 400, height: 70 }),
        ],
        edges: [
            // 箱间电源电缆：左口 C8(280,148) → 右口 C7(400,148)（等高直线）
            //   ★ 铁律5：系统图每根电缆必须挂电缆标识（spec 取预设清单写法 + usage）
            w("s_gpdb", "C8", "s_cab", "C7", "-W0", "auto", null,
              "5*10mm² (AC380V主电源)", "主电源进线"),
            // 现场电机电缆：控制柜底口 C3(490,186) → 电机顶口 cableIn(590,330)。
            //   两端刻意不对齐（dx=100 / dy=144）→ Z 形正交折线（系统图合法弯折）：
            //   先下到 y=258（离柜底 72px），再右到 x=590，最后垂直进电机顶口。
            w("s_cab", "C3", "s_m1", "cableIn", "-W1", [[490, 258], [590, 258]], null,
              "5*2.5mm² (电机动力)", "现场电机动力"),
        ],
    },
];

// ★ 宏 PAGE_COUNT 必须与蓝图页数联动（封面"共 N 页"要对得上）。
MACRO_CTX.PAGE_COUNT = String(PAGES.length);

// ★ 页号改为**全工程唯一流水号**（1..N，按蓝图顺序）—— 页标识唯一，
//   标题栏「第 N 页 / 共 M 页」自洽，跨页关联参考 /8.x 真正指向别的页。
PAGES.forEach(function (p, i) { p.pageIndex = i + 1; });

// ══════════════════════════════════════════════════════════════════════════
//  注入到页面的「导线铁律」校验器（浏览器端）
// ══════════════════════════════════════════════════════════════════════════
//   对每条导线断言：
//     ① 两端端口水平/垂直至少一个方向对齐（|dx|≤0.75 或 |dy|≤0.75）；
//     ② 渲染路径逐段正交（无斜线）；
//     ③ 所有点落在端口主轴上（同轴 ⇒ 无偏离主轴的折点）；
//     ④ 渲染路径总长 ≈ 曼哈顿距离（无绕路）。
export const INJECT_IRON = `
window.__demoCheckIronRules = function (sheetKind) {
  var out = { ok: true, edges: 0, bad: [] };
  var TOL = 0.75;
  // ★ 系统电缆连接图（2026-10-18 范围修正）：电缆两端天然不对齐、必须正交弯折，
  //   铁律①（不对齐即删）/ 顶点偏离主轴 只约束电气原理图；系统页仍断言：
  //   悬空端 / 无斜线 / 无绕路（正交折线的长度恒等于曼哈顿距离）。
  var systemSheet = sheetKind === "system";
  // ★ 铁律⑦（2026-10-26 用户报障"严重违反铁律"）：图纸类型 ↔ 电缆符号双向互斥。
  //   原理图（schematic）表达电缆**只能**用 Cable_Definition_Line（电缆定义线）；
  //   Cable_Marker（电缆标记/电缆标签）**仅限**系统电缆连接图（system）。
  (graph.getNodes() || []).forEach(function (n) {
    var t = String(((n.getData && n.getData()) || {}).symbolType || "");
    if (systemSheet && t === "Cable_Definition_Line")
      out.bad.push("铁律⑦: 系统图禁止电缆定义线，只能用 Cable_Marker（" + n.id + "）");
    if (!systemSheet && t === "Cable_Marker")
      out.bad.push("铁律⑦: 原理图禁止电缆标记，只能用 Cable_Definition_Line（" + n.id + "）");
  });
  if (out.bad.length) out.ok = false;
  // ★ 铁律⑪（2026-10-26 用户定版）：原理图导线禁电缆标记（只用线号）；
  //   电缆定义（Cable_Definition_Line）必须"端子 ↔ 现场设备"之间，且经端子出柜。
  (graph.getEdges() || []).forEach(function (e) {
    if (systemSheet) return;
    var d = (e.getData && e.getData()) || {};
    if (d.cableSpec || d.cableUsage || d.isIndustrialCable)
      out.bad.push("铁律⑪: 原理图导线禁电缆标记数据（cableSpec/cableUsage），只用线号（" + e.id + "）");
  });
  if (!systemSheet) {
    var types = (graph.getNodes() || []).map(function (n) {
      return String(((n.getData && n.getData()) || {}).symbolType || "");
    });
    var hasFieldDev = types.some(function (t) { return /Motor|Sys_Ex|Pump/i.test(t); });
    var hasCblDef = types.indexOf("Cable_Definition_Line") >= 0;
    var hasTerm = types.indexOf("Terminal") >= 0;
    if (hasFieldDev && !hasCblDef)
      out.bad.push("铁律⑪: 原理图含现场设备（电机等）必须有电缆定义线（Cable_Definition_Line）");
    if (hasCblDef && !hasTerm)
      out.bad.push("铁律⑪: 电缆定义线必须与端子（Terminal）配合，电缆经端子出柜");
  }
  if (out.bad.length) out.ok = false;


  function portPos(cellId, portId) {
    try {
      var cell = graph.getCellById(cellId);
      if (!cell || !cell.getPort || !portId) return null;
      var port = cell.getPort(portId);
      if (!port) return null;
      if (typeof window.getPortWorldInfo === "function") {
        var info = window.getPortWorldInfo(cell, port);
        if (info && typeof info.x === "number") return { x: info.x, y: info.y };
      }
      var p = cell.getPosition(), a = port.args || {};
      return { x: p.x + (a.x || 0), y: p.y + (a.y || 0) };
    } catch (e) { return null; }
  }
  function rendered(e) {
    var pts = [];
    try {
      var view = graph.findViewByCell ? graph.findViewByCell(e) : null;
      if (view && view.container) {
        var paths = view.container.querySelectorAll("path");
        var vis = paths.length > 1 ? paths[paths.length - 1] : paths[0];
        if (vis) {
          var cmds = String(vis.getAttribute("d") || "").match(/[a-zA-Z][^a-zA-Z]*/g) || [];
          cmds.forEach(function (c) {
            var op = c[0];
            var nums = (c.slice(1).match(/-?\\d*\\.?\\d+(?:e[-+]?\\d+)?/gi) || []).map(Number);
            if (op === "M" || op === "L") { for (var i = 0; i + 1 < nums.length; i += 2) pts.push({ x: nums[i], y: nums[i + 1] }); }
            else if (op === "A" && nums.length >= 7) pts.push({ x: nums[5], y: nums[6] });
            else if (op === "C" && nums.length >= 6) pts.push({ x: nums[4], y: nums[5] });
            else if (op === "Q" && nums.length >= 4) pts.push({ x: nums[2], y: nums[3] });
          });
        }
      }
    } catch (err) { /* 退回模型点 */ }
    if (pts.length < 2) {
      pts = [e.getSourcePoint()].concat((e.getVertices && e.getVertices()) || []).concat([e.getTargetPoint()]);
    }
    var uniq = [];
    pts.forEach(function (p) {
      var q = uniq[uniq.length - 1];
      if (q && Math.abs(q.x - p.x) < 0.5 && Math.abs(q.y - p.y) < 0.5) return;
      uniq.push(p);
    });
    return uniq;
  }
  graph.getEdges().forEach(function (e) {
    var d = (e.getData && e.getData()) || {};
    if (d.isDimension || d.isGeometricPrimitive || d.isTerminalJumper) return;
    out.edges++;
    var s = e.getSource ? e.getSource() : {};
    var t = e.getTarget ? e.getTarget() : {};
    var tag = e.id + (d.wireNumber ? "[" + d.wireNumber + "]" : "");
    if (!s || !t || !s.cell || !t.cell) { out.bad.push(tag + " 悬空端（铁律③）"); return; }
    // ★ 铁律5（2026-10-18）：系统页每根电缆必须挂完整电缆标识（含 ":" 与规格），
    //   只有线号码 = 标识缺失（用户报障"系统电缆图没有电缆标识"）。
    if (systemSheet) {
      var lbs = e.getLabels ? e.getLabels() : [];
      var lbText = (lbs[0] && lbs[0].attrs && lbs[0].attrs.label) ? String(lbs[0].attrs.label.text || "") : "";
      if (lbText.indexOf(":") < 0 || !/(mm²|mm2|\\*)/.test(lbText)) {
        out.bad.push(tag + " 电缆标识缺失（标签=\\"" + (lbText || "(空)") + "\\"，应形如 W1: 5*2.5mm² (用途)）");
        return;
      }
    }
    var sp = portPos(s.cell, s.port), tp = portPos(t.cell, t.port);
    if (!sp || !tp) { out.bad.push(tag + " 端口不存在 " + s.cell + ":" + s.port + " → " + t.cell + ":" + t.port); return; }
    var dx = Math.abs(sp.x - tp.x), dy = Math.abs(sp.y - tp.y);
    if (dx > TOL && dy > TOL) {
      // 系统图的电缆天然不对齐（合法，继续查正交/绕路）；原理图不对齐即违规
      if (!systemSheet) {
        out.bad.push(tag + " 端口不对齐 dx=" + dx.toFixed(2) + " dy=" + dy.toFixed(2) + "（铁律①，会被自动删除）");
        return;
      }
    }
    var pts = rendered(e);
    if (pts.length < 2) { out.bad.push(tag + " 取不到渲染路径"); return; }
    var sameX = dx <= TOL, sameY = dy <= TOL;
    var len = 0;
    for (var i = 1; i < pts.length; i++) {
      var a = pts[i - 1], b = pts[i];
      if (Math.abs(a.x - b.x) > TOL && Math.abs(a.y - b.y) > TOL) {
        out.bad.push(tag + " 斜线段 (" + Math.round(a.x) + "," + Math.round(a.y) + ")→(" + Math.round(b.x) + "," + Math.round(b.y) + ")（铁律②）");
        return;
      }
      len += Math.abs(b.x - a.x) + Math.abs(b.y - a.y);
      if (sameX && Math.abs(b.x - sp.x) > TOL) { out.bad.push(tag + " 顶点偏离主轴 x=" + Math.round(b.x) + "（应为 " + Math.round(sp.x) + "）（铁律②）"); return; }
      if (sameY && Math.abs(b.y - sp.y) > TOL) { out.bad.push(tag + " 顶点偏离主轴 y=" + Math.round(b.y) + "（应为 " + Math.round(sp.y) + "）（铁律②）"); return; }
    }
    var manh = Math.abs(tp.x - sp.x) + Math.abs(tp.y - sp.y);
    if (len > manh + TOL) out.bad.push(tag + " 绕路 len=" + len.toFixed(1) + " > manh=" + manh.toFixed(1));
  });
  if (out.bad.length) out.ok = false;
  return out;
};
`;

/**
 * ★ R1 报表引擎桥接：把「第一遍真渲染得到的逐页 cell 集」交给 report-engine，
 *   产出 { perPage: { [pageId]: { tables, macros, formAttrs } }, stats }。
 */
async function computeReportTables(ev, built) {
    const raw = await ev(`JSON.stringify(window.__symbolNameFallback || {})`);
    const fb = JSON.parse(raw || "{}");
    const symbolNames = {};
    Object.keys(fb).forEach((k) => { symbolNames[k] = (fb[k] && fb[k].name) || k; });

    const reportPages = built.map(({ p, res }) => {
        let cells = [];
        try { cells = JSON.parse(res.json).cells || []; } catch { /* 解析失败按空页处理 */ }
        return {
            id: p.id, title: p.title,
            higher: p.higher || "MC", location: p.location || "MCB",
            docType: p.docType || "EFS1", pageIndex: p.pageIndex || 1,
            pageDesc: p.pageDesc || "", form: p.tableForm || "",
            cells,
        };
    });

    return buildReport(reportPages, {
        macros: MACRO_CTX,
        structureManager: revStructureManager(),
        symbolNames,
    });
}

async function main() {
    if (!existsSync(INDEX_HTML)) { console.error("找不到 " + INDEX_HTML); process.exit(2); }

    const browser = findBrowser();
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "rev-build-" + Date.now());
    const W = 1600, H = 1000;

    const child = spawn(browser, [
        "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
        "--disable-extensions", "--allow-file-access-from-files",
        `--window-size=${W},${H}`,
        "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
    ], { stdio: "ignore" });

    let ws;
    try {
        const version = await waitJson(`http://127.0.0.1:${port}/json/version`, 30000);
        ws = new WebSocket(version.webSocketDebuggerUrl);
        await new Promise((res, rej) => {
            ws.addEventListener("open", res, { once: true });
            ws.addEventListener("error", rej, { once: true });
        });
        const cdp = new Cdp(ws);
        const { targetId } = await cdp.send("Target.createTarget", { url: "file:///" + INDEX_HTML.replace(/\\/g, "/") });
        const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
        await cdp.send("Runtime.enable", {}, sessionId);
        await cdp.send("Page.enable", {}, sessionId);
        await cdp.send("Emulation.setDeviceMetricsOverride", { width: W, height: H, deviceScaleFactor: 1, mobile: false }, sessionId);

        const ev = async (expr) => {
            const r = await cdp.send("Runtime.evaluate", { expression: expr, returnByValue: true, awaitPromise: true }, sessionId);
            if (r && r.exceptionDetails) throw new Error(r.exceptionDetails.text + " :: " + (r.exceptionDetails.exception && r.exceptionDetails.exception.description));
            return r?.result?.value;
        };

        const deadline = Date.now() + 45000;
        let ready = false;
        while (Date.now() < deadline) {
            await sleep(250);
            if (await ev("!!(window.graph && window.SYMBOL_DEFS && window.exportDiagramSync)")) { ready = true; break; }
        }
        if (!ready) { console.error("前端未就绪:\n" + await ev("document.body.innerText.slice(0,500)")); process.exitCode = 3; return; }

        const symbolCount = await ev("Object.keys(window.SYMBOL_DEFS).length");
        const hasXref = await ev("!!(window.EPLAN_XREF && window.EPLAN_XREF.buildIndex)");
        const ironOn = await ev("window.WIRE_IRON_RULES !== false");
        console.log(`前端就绪：SYMBOL_DEFS ${symbolCount} 项，关联参考引擎 ${hasXref ? "已加载" : "缺失 ✗"}，导线铁律 ${ironOn ? "开启" : "关闭 ✗"}`);

        await ev(INJECT_BUILDER);
        await ev(INJECT_AUDIT);
        await ev(INJECT_IRON);
        await ev(INJECT_ALIASES);

        // ── 体检：符号白名单 ─────────────────────────────────────────────
        const diag = await ev(`(function(){
          var r = { unknownSymbols: [], tableForms: [] };
          ${JSON.stringify(PAGES.map((p) => (p.nodes || []).map((x) => x.type)))}
            .forEach(function(list){ list.forEach(function(t){ if(!window.SYMBOL_DEFS[t] && r.unknownSymbols.indexOf(t)<0) r.unknownSymbols.push(t); }); });
          r.tableForms = (window.ELECTRICAL_TABLE_FORMS||[]).map(function(f){return f.symbolType;});
          return r;
        })()`);

        console.log("\n── 体检 ──");
        console.log("未定义符号:", diag.unknownSymbols.length ? diag.unknownSymbols.join(", ") : "无 ✔");
        console.log("表格表单:", diag.tableForms.join(", "));
        if (diag.unknownSymbols.length) { console.error("蓝图引用了未定义符号，终止"); process.exitCode = 2; return; }

        // ── --diag：逐页真渲染 + 全量结构断言（不出产物）────────────────
        if (DIAG) {
            const built = [];
            for (const p of PAGES) {
                const res = await ev(`window.__demoBuildPage(${JSON.stringify(toPageSpec(p, { author: AUTHOR, company: COMPANY, created: CREATED, projectNo: MACRO_CTX.PROJECT_NO, pageCount: PAGES.length, macros: MACRO_CTX }))})`);
                built.push({ p, res });
            }
            // 报表引擎（R1）：扫描全工程 → 逐页回填，再重生成受影响的页
            let report = null;
            try {
                report = await computeReportTables(ev, built.filter((b) => b.res && b.res.ok));
                console.log("\n── 报表引擎（R1）──");
                console.log("图纸目录 " + report.stats.rows.图纸目录 + " 行 / 结构标识符总览 " + report.stats.rows.结构标识符总览
                    + " 行 / 部件汇总表 " + report.stats.rows.部件汇总表 + " 类 → " + report.stats.bomPages + " 页");
                console.log("电缆总览 " + report.stats.rows.电缆总览 + " 根 / 电缆图表 " + report.stats.rows.电缆图表
                    + " 行 / 端子排总览 " + report.stats.rows.端子排总览 + " 排 / 端子图表 " + report.stats.rows.端子图表 + " 行");
                for (const c of report.stats.cables) {
                    console.log(`  ${c.name}  ${c.spec}  ${c.cores} 芯  从 ${c.from.join("/") || "-"} 至 ${c.to.join("/") || "-"}  @${c.page}`);
                }
                for (const s of report.stats.strips) console.log(`  端子排 ${s.name}  ${s.n} 只  ${s.func}`);
                for (const b of built) {
                    const r = report.perPage[b.p.id];
                    if (!r || !b.res || !b.res.ok) continue;
                    b.p.__reportTables = r.tables || null;
                    b.p.__reportMacros = r.macros || null;
                    if (r.formAttrs) b.p.formAttrs = Object.assign({}, b.p.formAttrs, r.formAttrs);
                    b.res = await ev(`window.__demoBuildPage(${JSON.stringify(toPageSpec(b.p, { author: AUTHOR, company: COMPANY, created: CREATED, projectNo: MACRO_CTX.PROJECT_NO, pageCount: PAGES.length, macros: MACRO_CTX }))})`);
                }
            } catch (e) { console.error("报表引擎失败: " + (e && e.message || e)); process.exitCode = 5; }

            // 第二遍：逐页审计 + 导线铁律断言
            let bad = 0, totalNodes = 0, totalEdges = 0, ironBad = 0;
            for (const { p, res } of built) {
                const genErr = (res && res.errors) || [];
                if (!res || !res.ok) { bad++; console.error(`✗ ${String(p.title).padEnd(26, " ")} 生成失败: ${genErr.join("; ")}`); continue; }
                const audit = await ev(`window.__demoAuditPage(${JSON.stringify(res.json)})`);
                totalNodes += audit.nodes; totalEdges += audit.edges;
                const all = genErr.concat(audit.errors);
                // 导线铁律：重新载入该页 → 等渲染落定 → 逐条断言
                //   ★ 先下发图纸类型再载入（与产品 SwitchToTab 同序）：系统页的电缆
                //     允许正交弯折，铁律断言按页型分流（__demoCheckIronRules(sheetKind)）。
                await ev(`window.setSheetKind(${JSON.stringify(p.sheetKind || "schematic")})`);
                await ev(`window.loadDiagram(${JSON.stringify(res.json)})`);
                await sleep(400);
                const iron = await ev(`window.__demoCheckIronRules(${JSON.stringify(p.sheetKind || "schematic")})`);
                if (!iron || !iron.ok) {
                    ironBad += (iron && iron.bad || []).length;
                    (iron && iron.bad || []).slice(0, 6).forEach((b) => console.log(`      ⚡ ${p.title}: ${b}`));
                    all.push("导线铁律 ✗" + (iron && iron.bad || []).length + " 条");
                }
                const flag = all.length === 0 ? "✓" : "✗";
                if (all.length) bad++;
                console.log(`${flag} ${String(p.title).padEnd(26, " ")} nodes=${String(audit.nodes).padStart(3)} edges=${String(audit.edges).padStart(3)} 越界:${audit.outside} 压标题栏:${audit.titleBlockHit} 孤儿边:${audit.dangling} 铁律:${iron && iron.ok ? "OK" : "✗"} ${all.slice(0, 4).join("; ")}`);
            }
            console.log(`\n--diag：${PAGES.length} 页 / ${totalNodes} 节点 / ${totalEdges} 连线，异常 ${bad} 页，铁律违规 ${ironBad} 条（未写产物）。`);
            if (bad) process.exitCode = 1;
            return;
        }

        // ── --preview：只体检已生成的 .elecproj ─────────────────────────
        if (PREVIEW) {
            if (!existsSync(OUT_FILE)) { console.error("没有 " + OUT_FILE + "，先跑一次生成。"); process.exitCode = 2; return; }
            mkdirSync(SHOT_DIR, { recursive: true });
            const project = JSON.parse(readFileSync(OUT_FILE, "utf8"));
            let bad = 0;
            for (const page of project.Pages) {
                const audit = await ev(`window.__demoAuditPage(${JSON.stringify(page.JsonContent)})`);
                await ev(`window.setSheetKind(${JSON.stringify(page.SheetKind || "schematic")})`);
                await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
                await sleep(400);
                const iron = await ev(`window.__demoCheckIronRules(${JSON.stringify(page.SheetKind || "schematic")})`);
                const errs = (audit.errors || []).concat((iron && !iron.ok) ? ["导线铁律 ✗" + iron.bad.length] : []);
                const flag = (errs.length === 0) ? "✓" : "✗";
                if (errs.length) { bad++; errs.slice(0, 3).forEach((e) => console.log("      · " + e)); }
                console.log(`${flag} ${String(page.Title).padEnd(26, " ")} nodes=${String(audit.nodes).padStart(2)} edges=${String(audit.edges).padStart(2)} 越界:${audit.outside} 压标题栏:${audit.titleBlockHit} 孤儿边:${audit.dangling} 铁律:${iron && iron.ok ? "OK" : "✗"}`);
                const shot = await cdp.send("Page.captureScreenshot", { format: "png" }, sessionId);
                writeFileSync(resolve(SHOT_DIR, `rev-${page.Id.replace(/^rev-/, "")}.png`), Buffer.from(shot.data, "base64"));
            }
            console.log(`\n预览出图 → ${SHOT_DIR}/rev-*.png ；异常页 ${bad} 个`);
            if (bad) process.exitCode = 1;
            return;
        }

        // ── 逐页生成（第一遍：按蓝图真渲染）──────────────────────────────
        const built = [];
        let failed = 0;
        for (const p of PAGES) {
            const res = await ev(`window.__demoBuildPage(${JSON.stringify(toPageSpec(p, { author: AUTHOR, company: COMPANY, created: CREATED, projectNo: MACRO_CTX.PROJECT_NO, pageCount: PAGES.length, macros: MACRO_CTX }))})`);
            built.push({ p, res });
            if (!res || !res.ok) {
                failed++;
                console.error(`✗ ${p.title} —— ${(res && res.errors || []).join("; ")}`);
            }
        }

        // ── R1 报表引擎：扫描全工程节点 / 导线 → 逐页回填工程表单 ──────────
        console.log("\n── 报表引擎（R1）──");
        let report = null;
        try {
            report = await computeReportTables(ev, built.filter((b) => b.res && b.res.ok));
            console.log(`图纸目录 ${report.stats.rows.图纸目录} 行 / 结构标识符总览 ${report.stats.rows.结构标识符总览} 行`
                + ` / 部件汇总表 ${report.stats.rows.部件汇总表} 类 → ${report.stats.bomPages} 页`);
            console.log(`电缆总览 ${report.stats.rows.电缆总览} 根 / 电缆图表 ${report.stats.rows.电缆图表} 行`
                + ` / 端子排总览 ${report.stats.rows.端子排总览} 排 / 端子图表 ${report.stats.rows.端子图表} 行`);
            for (const c of report.stats.cables) {
                console.log(`  ${c.name}  ${c.spec}  ${c.cores} 芯  从 ${c.from.join("/") || "-"} 至 ${c.to.join("/") || "-"}  @${c.page}`);
            }
            for (const s of report.stats.strips) console.log(`  端子排 ${s.name}  ${s.n} 只  ${s.func}`);
            // 第二遍：把报表行数据 / 逐页宏 / 续页标题回填到对应页
            for (const b of built) {
                if (!b.res || !b.res.ok) continue;
                const r = report.perPage[b.p.id];
                if (!r) continue;
                b.p.__reportTables = r.tables || null;
                b.p.__reportMacros = r.macros || null;
                if (r.formAttrs) b.p.formAttrs = Object.assign({}, b.p.formAttrs, r.formAttrs);
                b.res = await ev(`window.__demoBuildPage(${JSON.stringify(toPageSpec(b.p, { author: AUTHOR, company: COMPANY, created: CREATED, projectNo: MACRO_CTX.PROJECT_NO, pageCount: PAGES.length, macros: MACRO_CTX }))})`);
                if (!b.res || !b.res.ok) {
                    failed++;
                    console.error(`✗ 报表回填失败 ${b.p.title} —— ${(b.res && b.res.errors || []).join("; ")}`);
                }
            }
        } catch (e) {
            console.error("报表引擎失败: " + (e && e.message || e));
            process.exitCode = 5;
        }

        // ── 汇总产物页（第二遍结果为准）──────────────────────────────────
        const pages = [];
        for (const { p, res } of built) {
            if (!res || !res.ok) continue;
            if (res.errors && res.errors.length) console.warn(`  ⚠ ${p.title}: ${res.errors.join("; ")}`);
            const json = res.json;
            let parsed = null;
            try { parsed = JSON.parse(json); } catch { /* ignore */ }
            const cellCount = parsed && parsed.cells ? parsed.cells.length : 0;
            console.log(`✓ ${String(p.title).padEnd(26, " ")} cells=${String(cellCount).padStart(3)} nodes=${res.nodes} edges=${res.edges}`);

            pages.push({
                id: p.id,
                title: p.title,
                higher: p.higher || "MC",
                location: p.location || "MCB",
                docType: p.docType || "EFS1",
                pageIndex: p.pageIndex || 1,
                sheetKind: p.sheetKind || "schematic",
                pageType: p.pageType || "多线原理图 (交互式)",
                pageDesc: p.pageDesc || "原理图",
                tableForm: p.tableForm || "",
                json,
            });
        }

        // ── 关联参考：全工程统一计算后逐页回写 ───────────────────────────
        console.log("\n── 关联参考 ──");
        const xrefPayload = JSON.stringify(pages.map((p) => ({ id: p.id, pageIndex: p.pageIndex, json: p.json })));
        const xrefRaw = await ev(`window.computeProjectCrossRefs(${JSON.stringify(xrefPayload)})`);
        let xref = null;
        try { xref = JSON.parse(xrefRaw); } catch { /* ignore */ }
        if (!xref || !xref.ok) {
            console.error("关联参考计算失败:", xrefRaw);
            process.exitCode = 4;
        } else {
            console.log(`算出 ${xref.count} 处参考（中断点 → ref / 继电器·接触器·热继电器 → xref）`);
            let patched = 0;
            for (const p of pages) {
                const refs = xref.pages[p.id] || {};
                const before = p.json;
                p.json = applyCrossRefsToPageJson(p.json, refs);
                if (p.json !== before) patched++;
            }
            console.log(`已回写 ${patched} 页`);
        }

        // ── ★★ 导线铁律终检（写产物前最后一道闸）────────────────────────
        console.log("\n── 导线铁律终检 ──");
        let ironTotal = 0, ironFail = 0;
        for (const p of pages) {
            await ev(`window.setSheetKind(${JSON.stringify(p.sheetKind || "schematic")})`);
            await ev(`window.loadDiagram(${JSON.stringify(p.json)})`);
            await sleep(350);
            const iron = await ev(`window.__demoCheckIronRules(${JSON.stringify(p.sheetKind || "schematic")})`);
            ironTotal += (iron && iron.bad || []).length;
            if (!iron || !iron.ok) {
                ironFail++;
                (iron.bad || []).slice(0, 8).forEach((b) => console.log(`      ⚡ ${p.title}: ${b}`));
                console.log(`✗ ${String(p.title).padEnd(26, " ")} 铁律违规 ${iron.bad.length} 条`);
            } else {
                console.log(`✓ ${String(p.title).padEnd(26, " ")} ${iron.edges} 条导线全部同轴共线`);
            }
        }
        if (ironFail) {
            console.error(`导线铁律终检失败：${ironFail} 页 / ${ironTotal} 条违规 —— 终止写产物`);
            process.exitCode = 6;
            return;
        }

        const outPages = pages.map((p) => ({
            Id: p.id,
            Title: p.title,
            FilePath: null,
            PageName: p.title,
            SheetKind: p.sheetKind,
            JsonContent: p.json,
            Metadata: {
                title: p.title, author: AUTHOR, company: COMPANY,
                createTime: CREATED, updateTime: CREATED,
                description: p.pageDesc, sheetKind: p.sheetKind,
            },
            IsDirty: false,
            IsSelected: false,
            HigherLevel: p.higher,
            Location: p.location,
            DocType: p.docType,
            PageIndex: p.pageIndex,
            PageType: p.pageType,
            PageDescription: p.pageDesc,
            FrameName: p.tableForm ? "无图框" : "A3_Landscape",
            Scale: "1:1",
            GridSize: "4.00 mm",
            Industry: "电气工程",
            TableFormName: p.tableForm,
            TableFormFile: p.tableForm ? (TABLE_FORM_FILES[p.tableForm] || "") : "",
        }));

        const project = {
            Id: "demoprojectrev0000000000000002",
            ProjectName: "电机正反转演示（内置）",
            ProjectFilePath: null,
            Pages: outPages,
            StructureManager: revStructureManager(),
            ProjectProperties: [],
            IsExpanded: true,
            IsClosed: false,
            IsBuiltIn: true,
        };

        mkdirSync(OUT_DIR, { recursive: true });
        writeFileSync(OUT_FILE, JSON.stringify(project, null, 2), "utf8");
        writeFileSync(PAGE_DUMP, JSON.stringify(outPages.map((p) => ({
            id: p.Id, title: p.Title, doc: p.DocType,
            cells: JSON.parse(p.JsonContent).cells.length,
            md5: createHash("md5").update(p.JsonContent).digest("hex").slice(0, 12),
        })), null, 2), "utf8");

        const kb = (readFileSync(OUT_FILE).length / 1024).toFixed(1);
        console.log(`\n电机正反转演示工程：${outPages.length} 页，${failed} 页失败 → ${OUT_FILE} (${kb} KB)`);

        // ★ 生成即上线（2026-10-24）：产物写盘成功后自动导入产品 Web 画布。
        //   仅在全页成功时导入（failed=0），避免把半成品推上画布；失败只告警不改退出码。
        if (!failed && !NO_IMPORT) {
            await autoImportToStudio(OUT_FILE, STUDIO_API);
        } else if (NO_IMPORT) {
            console.log("（--no-import / STUDIO_AUTO_IMPORT=0：跳过自动导入）");
        }

        if (failed) process.exitCode = 1;
    } finally {
        try { ws && ws.close(); } catch { /* ignore */ }
        try { child.kill(); } catch { /* ignore */ }
        // ★ 必须回收 Chrome 临时 profile（每次约 57MB，反复跑会塞满系统盘）
        for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
    }
}

main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
