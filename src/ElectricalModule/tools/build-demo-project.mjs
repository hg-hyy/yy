// ============================================================
// 内置演示工程「演示项目（内置）」生成器
//
//   主题：**PLC 恒压供水控制系统**
//
//   用户需求（Round 3）逐条落点：
//     · 380V 主电源原理图 —— 三相五线（L1/L2/L3/N/PE），
//       **用「电位参考点」接入**，再向下分配                       → 380V 主电源进线与分配
//     · 220V 电源分配原理图                                       → 220V 电源分配
//     · 24V 电源分配原理图                                        → 24V 电源分配
//     · PLC 总览图                                                → PLC 硬件总览
//     · 分布式点位：数字量输入 / 输出 / 模拟量输入 / 输出          → DI / DQ / AI / AQ 四页
//     · 中断点、继电器必须有关联参考                              → 由 js/16.crossref.js 统一算
//     · 必须使用：端子 / 电位参考点 / 电缆定义 / 中断点 /
//                 导线跨接 / T 节点 / 拐角
//
//   运行方式：真 Chrome + CDP，逐页 loadDiagram → 施加方向 → 导出 JSON。
//      node build-demo-project.mjs --diag      只体检 25 页蓝图 + R1 报表回填（不出产物）
//      node build-demo-project.mjs --preview   逐页真渲染 + 越界/压标题栏/孤儿边断言 + 出图
//      node build-demo-project.mjs             重新生成 Resources/DemoProject.elecproj
//   ★ 改演示内容请重跑本脚本，不要手改 .elecproj —— 产物由 verify-demo-project.js 守着。
//   ★ 重跑后必须提交产物（git add src/ElectricalModule/Resources && git commit）：
//     演示数据随仓库 git 管理，"已提交 = 最新"；跑 node verify-demo-in-sync.mjs 核对。
// ============================================================

import { readFileSync, writeFileSync, existsSync, mkdirSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import { createHash } from "node:crypto";
import { spawn } from "node:child_process";
// ★ R1：报表引擎 —— 扫描全工程节点/导线，产出各工程表单的行数据（不硬编码样例）
import { buildReport } from "./report-engine.mjs";
// ── 共享模块（build-demo-project 与 gen-electrical-dwg 共用，勿在此重复定义）──
import {
    INJECT_BUILDER, INJECT_AUDIT, INJECT_ALIASES,
    toPageSpec, writeRefAlignedNode, applyCrossRefsToPageJson,
    TABLE_FORM_FILES, defaultStructureManager,
} from "./page-builder-inject.js";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const INDEX_HTML = resolve(ELECTRICAL_DIR, "index.html");
const OUT_DIR = resolve(__dirname, "../../ElectricalModule/Resources");
const OUT_FILE = resolve(OUT_DIR, "DemoProject.elecproj");
const PAGE_DUMP = resolve(OUT_DIR, "DemoProject.pages.json");

const DIAG = process.argv.includes("--diag");
const PREVIEW = process.argv.includes("--preview");
const SHOT_DIR = resolve(__dirname, "shots");

const CANDIDATES = [
    "C:/Program Files/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
    "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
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
const CREATED = "2026-10-12 09:30:00";

// 工程表单占位符宏的上下文（与前端 15.table.js 的 TABLE_MACRO_LABEL / C# BuildTableMacroContext 对应）
const MACRO_CTX = {
    PROJECT_NAME: "PLC 恒压供水控制系统",
    PROJECT_NO: "HYS-2026-001",
    PROJECT_DESC: "PLC 恒压供水控制系统（内置演示工程）",
    PROJECT_TYPE: "电气设计演示",
    COMPANY: "南京富岛信息工程有限公司",
    MANUFACTURER: "南京富岛信息工程有限公司",
    AUTHOR: "演示工程师",
    PROJECT_MANAGER: "演示工程师",
    INSTALL_SITE: "=SYS+PUMP 泵房",
    SOURCE_ABBR: "DEMO",
    DATE_CREATE: "2026/10/12",
    DATE_EDIT: "2026/10/12",
    DATE_TODAY: "2026/10/12",
    PAGE_COUNT: "0",   // ★ 由 PAGES.length 反推（见 PAGES 定义之后），不要手改
};

/**
 * ★ Round 10（R10-2）：安装板器件定位 —— 「元件必须中心放置在导轨中心，原件必须放在导轨上」。
 *
 *   旧版把器件**顶边**对齐导轨顶边，器件整体吊在导轨下方（R7/R8 只修了"吊太多"），
 *   用户明确要求改成 DIN 安装的实物画法：**器件竖直中心落在导轨中心线上**，
 *   导轨从器件背部卡口穿过。导轨本体 35mm，卡口凹槽集中在中部，
 *   故取 RAIL_GROOVE_CY = 17.5（= height / 2）作为"导轨中心线"。
 *
 *   ⚠ SYM_H 里这些尺寸镜像自 3.graphdef.js / 2.symboldef.js 的 SYMBOL_DEFS，
 *     verify-demo-project.js 有源码级契约断言逐项比对，防止静默漂移。
 */
const RAIL_GROOVE_CY = 17.5;
const SYM_H = {
    Graph_Breaker_3P: 81,
    Graph_Breaker_2P: 81,
    Graph_PowerSupply_SITOP: 123,
    Graph_PLC_ST40: 100,
    Graph_KM_Contactor: 85,
    Graph_FR_ThermalRelay: 110,
    Graph_Terminal: 42.5,
    Graph_Terminal_PE: 48.6,
};
const SYM_W = {
    Graph_Breaker_3P: 81,
    Graph_Breaker_2P: 54,
    Graph_PowerSupply_SITOP: 56,
    Graph_PLC_ST40: 125,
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
    // ★ 拐角（Corner）就是"导线上的一个折点"，必须与导线同色。SYMBOL_DEFS 里 Corner
    //   默认是红色（设计器用来高亮新放下的图元），直接落图会出现"蓝导线里夹一截红线"
    //   的观感问题 → 这里统一刷成导线蓝（#38BDF8，与 1.graph.js 的导线默认色一致）。
    if (type === "Corner") {
        cell.attrs = Object.assign({}, cell.attrs, { cornerLine: { stroke: "#38BDF8" } });
    }
    return cell;
}
/** 导线简写
 *  vertices 三种写法：
 *    · null / 省略  —— 交给全局正交路由器自行避障（默认）。
 *    · [[x,y], …]   —— **显式折线**：严格穿过这些点（router=normal + manualRouting）。
 *    · "auto"       —— **自动正交折线**：拐点按两端端口的真实坐标在生成期算出来
 *                      （同轴 → 取中点保持直线；异轴 → 取一个 L 折点）。
 *
 *  ★ 为什么需要 "auto"：本工程的正交路由器会给**每一个**元件让出净空
 *    （`__eplanSafeRouter` 的 CLR=6 / 出体余量 M=10），于是元件之间十几像素的
 *    短连接会被折出一个小台阶；同一条通道上多根导线各折一下 → 线段重叠
 *    （用户报障的"导线共线"）。把这类线改成"锁定走线"后路径可预期、可回归。
 *
 *  ★ Round 10（R10-5）新增第 7 个参数 potential：**导线自己声明的电位**。
 *    用户报障"导线颜色为何变化 2 次"——根因是电位配色只从「电位定义点 / 中断点 /
 *    端子」等**节点**取种子，再沿 POTENTIAL_PASSTHROUGH_TYPES 白名单传播。
 *    于是「+24V → 触点 → 线圈」这条支路里，触点输出端到线圈输入端那一段
 *    落在传播链之外（触点、线圈都是电位分界），保持默认天蓝 #38BDF8，
 *    整条支路就成了 红 → 蓝 → 青 的"变两次色"观感。
 *    真实设备里这段就是"被开关切换的 +24V"，属于 +24V 电位 —— 让导线可以
 *    自己声明电位（种子），颜色就不再断在器件边界上。
 */
function w(from, fromPort, to, toPort, wireNumber, vertices, potential, spec, usage) {
    const cell = { from, fromPort, to, toPort, wireNumber, vertices: vertices || null };
    if (potential) cell.potential = potential;
    // ★ 2026-10-18：系统电缆连接图的电缆标识（铁律5）—— spec/usage 进 data，
    //   构建期 5b 走 setEdgeCableSpec 挂完整标识「W: 规格 (用途)」。
    //   spec 取产品预设清单写法（`5*10mm² (AC380V主电源)`…）。
    if (spec) cell.spec = spec;
    if (usage) cell.usage = usage;
    return cell;
}

// ── 小工具：电位参考点 ─────────────────────────────────────────────────────
//   端口在圆心： (x+10, y+15)
const PDP = (id, x, y, pot, voltage, section, color) => n(id, "Potential_Definition_Point", x, y, pot, {
    电位名称: pot, 电压等级: voltage, 导线截面: section, 导线颜色: color,
});

// ★ Round 7：PLC 模拟量输入页整体偏移助手。
//   该页内容原占 x50..970 / y45..440，而图框可用绘图区是 x35..1030 / y36..660
//   （标题栏顶 y=660）—— 上边距只剩 9px、下边距却空 220px、右边距 70px 而左边距 15px，
//   整页挤在图纸左上角（用户报障："整体绘制区域太靠左上"）。
//   这里统一平移 (dx,dy) 使上下左右边距均衡（≈115 / ≈115 / 40 / 35）。
const AI_SHIFT = { dx: 25, dy: 105 };
function an(id, type, x, y, label, attributes, extra) {
    return n(id, type, x + AI_SHIFT.dx, y + AI_SHIFT.dy, label, attributes, extra);
}

// ══════════════════════════════════════════════════════════════════════════
//   25 页蓝图（R1 起：部件汇总表超 23 行时自动拆「续页」；R11 起：PLC AI 输入拆页）
// ══════════════════════════════════════════════════════════════════════════
const PAGES = [

    // ═══════════ 图纸集合（挂在项目根下） ═══════════════════════════════════
    {
        id: "demo-cover", title: "项目封面", docType: "Cover", pageIndex: 1,
        pageType: "封面", pageDesc: "工程封面扉页", sheetKind: "schematic",
        tableForm: "Table_Cover", nodes: [], edges: [],
    },
    {
        id: "demo-toc", title: "图纸目录", docType: "Contents", pageIndex: 2,
        pageType: "目录", pageDesc: "图纸目录与工程清单", sheetKind: "schematic",
        tableForm: "Table_DrawingDirectory", nodes: [], edges: [],
    },
    {
        id: "demo-bom", title: "部件汇总表", docType: "BOM", pageIndex: 3,
        pageType: "报表", pageDesc: "部件汇总表（采购 BOM）", sheetKind: "schematic",
        tableForm: "Table_PartSummary", nodes: [], edges: [],
    },
    {
        // ★ R1：器件类别超出 A3 单页 23 行容量时，报表引擎把余量**续排到同表单页**
        //   （EPLAN 的续页做法：再落一张 F02_001，只有表单标题与行数据不同）。
        //   两页由 report-engine.mjs 逐页下发各自的 rows，不共用同一份载荷。
        id: "demo-bom2", title: "部件汇总表（续）", docType: "BOM", pageIndex: 4,
        pageType: "报表", pageDesc: "部件汇总表（续页）", sheetKind: "schematic",
        tableForm: "Table_PartSummary", nodes: [], edges: [],
    },
    {
        id: "demo-mat", title: "材料规格表", docType: "BOM", pageIndex: 5,
        pageType: "报表", pageDesc: "材料规格清单", sheetKind: "schematic",
        tableForm: "Table_MaterialSpec", nodes: [], edges: [],
    },
    {
        id: "demo-cables", title: "电缆总览", docType: "Cables", pageIndex: 6,
        pageType: "报表", pageDesc: "电缆总览表", sheetKind: "schematic",
        tableForm: "Table_CableOverview", nodes: [], edges: [],
    },
    {
        id: "demo-cablediag", title: "电缆图表", docType: "Cables", pageIndex: 7,
        pageType: "报表", pageDesc: "电缆接线图表", sheetKind: "schematic",
        tableForm: "Table_CableDiagram", nodes: [], edges: [],
    },

    // ═══════════ =GP 公用电源 380V ══════════════════════════════════════════
    //  三相五线进线 → 电位定义点接入 → 主开关 → 拐角转向 → 水平分配母线 → 中断点出线
    //
    //  ★ Round 6 需求 2：旧版三处硬伤，本版全部修掉。
    //    ① **顶部太靠上、版面浪费**：5 个电位定义点挤在 y=40 一行，下半页大片留白。
    //       新版把进线区下移到 y=100，主开关 y=190，四条分配母线按
    //       y=280 / 350 / 420 / 490 等距铺开，PE 母排落到 y=570，
    //       整页纵向利用率从 55% 提到 90%（最下沿 y=620，图框标题栏顶 y=640）。
    //    ② **中断点方向与导线不一致**：旧版给每个中断点先拐个弯再竖直下扎
    //       （dir=bottom），可分配母线明明是**水平**的 —— 方向与走向矛盾。
    //       新版中断点一律 **dir=right**（顶点朝右、水平贯穿），直接落在水平
    //       母线末端，不再需要"拐角 + 竖降"那一段废线，正好也腾出了纵向空间。
    //    ③ **总进线不需要电缆定义**：删掉旧版跨在进线上的 -W1 电缆定义线
    //       （主进线电缆属于外部进线，本页只画"电位接入 + 分配"）。
    //
    //  ★ Round 6 需求 6/7：本页是**唯一的电位定义源页** ——
    //    L1/L2/L3/N/PE 五个电位只在本页各定义一个 PDP，其余图纸一律靠
    //    中断点标签（跨页电位）继承，不再重复定义。
    //
    //  ★ 零交叉布局：相线竖降段 x=290/330/370，横向母线起点 x=300/340/380，
    //    「左列竖降只落更低的车道」⇒ 三条母线彼此不相交；PE 走最左侧 x=60，
    //    与任何母线都不相遇。
    {
        id: "demo-gp-380v", title: "380V 主电源进线与分配", docType: "EFS1",
        higher: "GP", location: "GPDB", pageIndex: 1,
        pageType: "多线原理图 (交互式)", pageDesc: "三相五线进线、电位定义点接入与分配",
        sheetKind: "schematic",
        frame: { title: "380V 主电源进线与分配", description: "三相五线制 / 电位定义点接入 / 分配", docNo: "HYS-380-01" },
        nodes: [
            // ── 三相五线电位定义点（总进线入口，全工程唯一）──────────────
            //   端口在圆心 (x+10, y+15) ⇒ 端口列 = 60 / 180 / 290 / 330 / 370，
            //   与下方 QF1N / QF1 的进线端口逐一对齐 → 每根引入线都是纯竖直直线。
            PDP("g_pdp_pe", 50, 100, "PE", "AC380V", "16mm²", "GNYE"),
            PDP("g_pdp_n", 170, 100, "N", "AC380V", "16mm²", "BU"),
            PDP("g_pdp_l1", 280, 100, "L1", "AC380V", "25mm²", "YE"),
            PDP("g_pdp_l2", 320, 100, "L2", "AC380V", "25mm²", "GN"),
            PDP("g_pdp_l3", 360, 100, "L3", "AC380V", "25mm²", "RD"),
            // ── 主开关 ──────────────────────────────────────────────────
            n("g_qf1n", "Breaker_1P", 160, 190, "QF1N", { 型号: "iC65N-C16", 额定电流: "16A" }),
            n("g_qf1", "Breaker_3P", 270, 190, "QF1", { 型号: "NSX100F", 额定电流: "100A" }),
            // ── 拐角（topLeft：上口进 / 右口出）：相线由竖直转向水平分配母线 ──
            n("g_c_l3", "Corner", 360, 270, "拐角", null, { dir: "topLeft" }),
            n("g_c_l2", "Corner", 320, 340, "拐角", null, { dir: "topLeft" }),
            n("g_c_l1", "Corner", 280, 410, "拐角", null, { dir: "topLeft" }),
            // ── N 分配：拐角转向 + T 节点分第二路 ───────────────────────
            n("g_c_n", "Corner", 170, 480, "拐角", null, { dir: "topLeft" }),
            n("g_tn_n", "TNode", 600, 480, "T", null, { dir: "bottom" }),
            n("g_c_n2", "Corner", 600, 535, "拐角", null, { dir: "topLeft" }),
            // ── PE 接地母排（★ 需求 3：全工程只此一处 PE 母线定义）──────
            n("g_gbb", "Ground_Busbar", 30, 570, "PE 母排", { 接地排: "GB/T 14689", 电压: "380V" }),
            // ── 中断点出线（跨页分配）★ 全部 dir=right：与水平母线同向 ──
            //   ★ 新中断点几何 10×10：dir=right 的端口轴线在 y+5（in@0,5 / out@7.5,5），
            //     因此节点 y 必须 = 母线 y − 5，端口才正好落在母线直线上（否则路由器
            //     会在端口处折一个小台阶 → 探针判「方向不符」）。
            n("g_ip_l3", "InterruptionPoint", 980, 275, "L3", null, { dir: "right" }),
            n("g_ip_l2", "InterruptionPoint", 980, 345, "L2", null, { dir: "right" }),
            n("g_ip_l1", "InterruptionPoint", 980, 415, "L1", null, { dir: "right" }),
            n("g_ip_n1", "InterruptionPoint", 980, 485, "N", null, { dir: "right" }),
            n("g_ip_n2", "InterruptionPoint", 980, 540, "N", null, { dir: "right" }),
            // PE 出线：★ 必须**先竖直离开铜排再水平走**。若直接水平出线，导线会
            //   整段压在母排铜条（y=590，10px 粗）上 → 探针判「自穿透」。
            //   ★ Round 10（R10-1）：改走母排**下方**（y=630）——
            //     旧版紧贴铜排上沿走 y=560，中断点 y=555 与上一行 g_ip_n2（y=540）
            //     只差 15px：N2 的参考文字基线 y=552 与 PE 的电位名基线 y=551 几乎重叠，
            //     屏幕上就读成"PE 的关联参考是 N 那一串"（用户报障"中断点关联参考错误"）。
            //     同时母排端口 PE7 的真实位置是 (160,590)（top 组 y+20），旧路径
            //     [[160,560]] 反而是先往上抬 30px 再横走，纯属多绕。
            n("g_ip_pe", "InterruptionPoint", 980, 625, "PE", null, { dir: "right" }),
        ],
        edges: [
            // 电位定义点 → 主开关（逐列纯竖直，零拐点）
            w("g_pdp_l1", "1", "g_qf1", "1", "L1", "auto"),
            w("g_pdp_l2", "1", "g_qf1", "3", "L2", "auto"),
            w("g_pdp_l3", "1", "g_qf1", "5", "L3", "auto"),
            w("g_pdp_n", "1", "g_qf1n", "1", "N", "auto"),
            // PE：电位定义点 → 一路竖直下扎进 PE 母排第 2 个螺栓口
            w("g_pdp_pe", "1", "g_gbb", "PE2", "PE", "auto"),
            // 主开关 → 拐角 → 水平分配母线（L3 最高、L1 最低，互不相交）
            w("g_qf1", "6", "g_c_l3", "1", "L3", "auto"),
            w("g_qf1", "4", "g_c_l2", "1", "L2", "auto"),
            w("g_qf1", "2", "g_c_l1", "1", "L1", "auto"),
            w("g_qf1n", "2", "g_c_n", "1", "N", "auto"),
            // 分配母线 → 中断点（水平直线，中断点 dir=right 与走向一致）
            w("g_c_l3", "2", "g_ip_l3", "in", "L3-1", "auto"),
            w("g_c_l2", "2", "g_ip_l2", "in", "L2-1", "auto"),
            w("g_c_l1", "2", "g_ip_l1", "in", "L1-1", "auto"),
            w("g_c_n", "2", "g_tn_n", "1", "N-1", "auto"),
            w("g_tn_n", "2", "g_ip_n1", "in", "N-2", "auto"),
            // N 第二路：T 节点下分支 → 拐角 → 水平 → 中断点
            w("g_tn_n", "3", "g_c_n2", "1", "N-3", "auto"),
            w("g_c_n2", "2", "g_ip_n2", "in", "N-4", "auto"),
            // PE 母排 → 出线中断点：PE7 端口 (160,590) → 下扎到 y=630 → 水平到中断点
            //   （走母排下方，既避开铜条又给中断点标注留出纵向空间 —— 见 g_ip_pe 注释）
            w("g_gbb", "PE7", "g_ip_pe", "in", "PE-1", [[160, 630]]),
        ],
    },

    // ═══════════ =UP 仪表电源 220V ═════════════════════════════════════════
    //  中断点进线 → L/N 母线（末端电位参考点）→ T 节点四路分支
    //  每路：导线跨接（L 竖线跨越 N 母线）→ 双极断路器 → 端子排 → 中断点出线
    {
        id: "demo-up-220v", title: "220V 电源分配", docType: "EFS1",
        higher: "UP", location: "UPDB", pageIndex: 1,
        pageType: "多线原理图 (交互式)", pageDesc: "220V 仪表电源分配、端子排与出线",
        sheetKind: "schematic",
        frame: { title: "220V 电源分配", description: "仪表电源 / 分配母线与端子排", docNo: "HYS-220-01" },
        nodes: [
            // ── 进线中断点（来自 380V 页）★ Round 7：全部与导线共线 ──
            //   ★ 列位编排（避免任何交叉）：
            //     PE 走最左 x=25/30（竖直下扎到接地端子收口，其导线本就是竖直 → dir=bottom）
            //     L1 进线在母线左端 x=40/47.5 → 水平母线 y=100（dir=right，与母线共线）
            //     N  进线在母线左端 x=40/47.5 → 水平母线 y=140（dir=right，与母线共线）
            ...ipFeedH("u_ip_l", 40, 100, "L1", "u_tn_l1", "1", "L1"),
            ...ipFeedH("u_ip_n", 40, 140, "N", "u_wj1", "H1", "N"),
            // ── PE：进线中断点 → 接地端子（★ Round 6 需求 3：
            //    全工程只有 380V 页定义 PE 母排，其余图纸一律用接地端子收口）──
            //   PE 的导线是"竖直向下 → 接地端子"，故中断点用 dir=bottom（同样共线）。
            n("u_ip_pe", "InterruptionPoint", 25, 175, "PE", null, { dir: "bottom" }),
            n("u_gpe", "Ground_PE", 10, 220, "PE"),
            // ── ★ Round 6 需求 6：本页不再放电位定义点 ──────────────────
            //    旧版在 L1/N 母线末端各放一个 PDP、PE 链路上再放一个 ——
            //    但 220V 取自 380V 的 L1/N，电位已经在 380V 页定义过了，
            //    "两个中断点之间"再定义一次纯属冗余（而且旧版 u_pdp_l 电位名
            //    写成 "L1"、u_pdp_n 写成 "N"，与母线电位重复）。
            //    删除后：L1/N 母线电位由进线中断点的 label 继承 →
            //    整条 L1 母线 + 四条分支自动染成 **L1 黄**（需求 5）。
            // ── 四路分支 ───────────────────────────────────────────────
            ...make220Branch(1, 300, "PLC 控制电源"),
            ...make220Branch(2, 480, "24V 开关电源"),
            ...make220Branch(3, 660, "仪表变送器电源"),
            ...make220Branch(4, 840, "柜内照明与插座", true),
        ],
        edges: [
            // L1 母线（T 节点与分支共用，保证连通）—— 末端由拐角收口（规则④）
            ...busEdges("u_tn_l1", "2", "u_cl4", "1",
                ["u_tn_l2", "u_tn_l3"], "L1"),
            // N 母线：进线跨接 u_wj1 的 H 通道 → 第一个 T 节点
            //   ★ 此前漏了这一段，N 分配母线实际是悬空的（只靠中断点标签"看起来"连通）
            w("u_wj1", "H2", "u_tn_n1", "1", "N-0", "auto"),
            // N 母线：L1 分支竖线跨越处串入「导线跨接」—— 末端由拐角收口（规则④）
            ...busEdges("u_tn_n1", "2", "u_wj4", "H1",
                ["u_tn_n2", "u_tn_n3"], "N",
                ["u_wj2", "u_wj3"]),
            w("u_wj4", "H2", "u_cn4", "1", "N-4", "auto"),
            // PE：进线中断点 → 接地端子（收口）
            w("u_ip_pe", "out", "u_gpe", "PE", "PE", "auto"),
            // 分支接线
            ...branchEdges220(1, 300), ...branchEdges220(2, 480),
            ...branchEdges220(3, 660), ...branchEdges220(4, 840, true),
        ],
    },

    // ═══════════ =SYS 主控系统 · 24V 电源分配 ══════════════════════════════
    {
        id: "demo-sys-24v", title: "24V 电源分配", docType: "EFS1",
        higher: "SYS", location: "ACB", pageIndex: 1,
        pageType: "多线原理图 (交互式)", pageDesc: "开关电源、24V 分配母线与出线",
        sheetKind: "schematic",
        frame: { title: "24V 电源分配", description: "DC24V 电源 / 分配母线与端子", docNo: "HYS-24V-01" },
        nodes: [
            // ── 进线中断点：顶点朝下（20×40），出线口朝下 → 与开关电源 L/N/PE 端子逐一对齐，
            //    三根线各自一条直线下来，不折、不穿、不叠（原先顶点朝右时，
            //    三根线都从同一列 x 出线再横折，必然互相压线）。
            n("v_ip_l", "InterruptionPoint", 85, 60, "L1", null, { dir: "bottom" }),
            n("v_ip_n", "InterruptionPoint", 115, 60, "N", null, { dir: "bottom" }),
            n("v_ip_pe", "InterruptionPoint", 145, 60, "PE", null, { dir: "bottom" }),
            n("v_ps", "PowerSupply_24V", 60, 180, "PS1", { 型号: "S8VK-C12024", 输入: "AC220V", 输出: "DC24V 5A" }),
            // ── 24V 分配母线：电位定义点（PDP）只能在**电位起点**，
            //    母线远端一律用「拐角」收口（★ Round 10 / R10-4 用户报障：
            //    「电位标识错误使用，此时已经是电位终点应该使用拐点结束。电位定义只能在开始！」）
            //    旧版把 PDP 放在母线右端 x=950 —— 那是整条母线的**终点**，
            //    EPLAN 规范里终点只能用电位载体/拐点收口，PDP 专用于"电位在哪定义"。
            //    现在 +24V / 0V 都改成：电源输出口 → PDP（起点）→ 拐角 → 跨接 → 母线 → 拐角收口。
            //    ★ PDP 只有**一个端口**（圆心 x+10,y+15，"导线穿过空心圆即为电位赋予"），
            //      所以链路上前后两根导线都接端口 "1" —— 这正是"电位定义点落在导线中段"
            //      的画法；早先误写成不存在的端口 "2"，端点落到符号包围盒中心，
            //      与上一根导线重叠 10px（探针判「共线」），且电气上靠包围盒兜底连通。
            n("v_c24", "Corner", 70, 310, "拐角"),
            n("v_c24e", "Corner", 940, 310, "拐角", null, { dir: "leftBottom" }),
            n("v_c0v", "Corner", 130, 510, "拐角"),
            n("v_c0ve", "Corner", 940, 510, "拐角", null, { dir: "leftBottom" }),
            // ── 导线跨接：0V 引线竖线跨越 +24V 母线 ──
            n("v_wj", "Wire_Jumper", 120, 300, "导线跨接"),
            // PDP 紧贴电源输出口（PowerSupply_24V 底边 y=260，+24V_1 在 x=80 / 0V_1 在 x=140）
            PDP("v_pdp_24", 70, 270, "+24V", "DC24V", "1.5mm²", "RD"),
            PDP("v_pdp_0v", 130, 270, "0V", "DC0V", "1.5mm²", "BU"),
            // ── 四路 24V 分支 ──
            ...make24Branch(1, 300),
            ...make24Branch(2, 480),
            ...make24Branch(3, 660),
            ...make24Branch(4, 840),
        ],
        edges: [
            w("v_ip_l", "out", "v_ps", "L", "L", "auto"),
            w("v_ip_n", "out", "v_ps", "N", "N", "auto"),
            w("v_ip_pe", "out", "v_ps", "PE", "PE", "auto"),
            // +24V：电源输出口 → **PDP（电位起点）** → 拐角 → 跨接 H 通道 → 母线 → 拐角收口
            //   ★ PDP 端口只有 "1"（圆心），前后两段都接它（导线穿过空心圆）
            w("v_ps", "+24V_1", "v_pdp_24", "1", "P24", "auto"),
            w("v_pdp_24", "1", "v_c24", "1", "P24a", "auto"),
            w("v_c24", "2", "v_wj", "H1", "P24b", "auto"),
            ...busEdges("v_wj", "H2", "v_c24e", "1",
                ["v_tn_p1", "v_tn_p2", "v_tn_p3", "v_tn_p4"], "P24"),
            // 0V：电源输出口 → **PDP（电位起点）** → 跨接 V 通道（竖线穿过 +24V 母线）
            //     → 拐角 → 母线 → 拐角收口
            w("v_ps", "0V_1", "v_pdp_0v", "1", "N24", "auto"),
            w("v_pdp_0v", "1", "v_wj", "V1", "N24b", "auto"),
            w("v_wj", "V2", "v_c0v", "1", "N24a", "auto"),
            ...busEdges("v_c0v", "2", "v_c0ve", "1",
                ["v_tn_01", "v_tn_02", "v_tn_03", "v_tn_04"], "N24"),
            // 分支
            ...branchEdges24(1, 300), ...branchEdges24(2, 480),
            ...branchEdges24(3, 660), ...branchEdges24(4, 840),
        ],
    },

    // ═══════════ =SYS 主控系统 · 水泵主回路 ════════════════════════════════
    {
        id: "demo-pump-main", title: "水泵主回路与热保护", docType: "EFS1",
        higher: "SYS", location: "PUMP", pageIndex: 1,
        pageType: "多线原理图 (交互式)", pageDesc: "两台水泵主回路、热继电器与电缆定义",
        sheetKind: "schematic",
        frame: { title: "水泵主回路与热保护", description: "动力回路 / 多线原理图", docNo: "HYS-PUMP-01" },
        nodes: [
            // 泵 1（★ 中断点端口轴线 x+5 必须与 KM 的 L1/L2/L3 端口 x 重合）
            n("m1_ip_l1", "InterruptionPoint", 215, 40, "L1", null, { dir: "bottom" }),
            n("m1_ip_l2", "InterruptionPoint", 255, 40, "L2", null, { dir: "bottom" }),
            n("m1_ip_l3", "InterruptionPoint", 295, 40, "L3", null, { dir: "bottom" }),
            // ★ Round 6 需求 6：本页 L1/L2/L3 全部由「跨页中断点」引入，
            //   电位已在 380V 页定义过 → 这里不再重复放电位定义点，
            //   导线颜色直接从中断点的 label 继承（L1 黄 / L2 绿 / L3 红）。
            n("m1_km", "KM_Contactor_Main", 200, 130, "KM1", { 型号: "CJX2-1810", 额定电流: "18A" }),
            n("m1_fr", "FR_ThermalRelay", 200, 240, "FR1", { 型号: "JR28-25", 额定电流: "16A" }),
            // ★ 需求 9：控制柜 → 现场必须经端子，再用电缆连接（端子排 XT3，3 相 + PE 各一）
            n("m1_xt1", "Terminal", 210, 330, "1", { 端子排: "XT3", 功能: "M1 U 相" }, { attrs: { stripTag: { text: "XT3" } } }),
            n("m1_xt2", "Terminal", 250, 330, "2", { 端子排: "XT3", 功能: "M1 V 相" }, { attrs: { stripTag: { text: "XT3" } } }),
            n("m1_xt3", "Terminal", 290, 330, "3", { 端子排: "XT3", 功能: "M1 W 相" }, { attrs: { stripTag: { text: "XT3" } } }),
            n("m1_xt4", "Terminal", 250, 480, "4", { 端子排: "XT3", 功能: "M1 PE" }, { attrs: { stripTag: { text: "XT3" } } }),
            n("m1_motor", "Motor_3P", 220, 400, "M1", { 型号: "Y2-100L1-4", 功率: "2.2kW" }),
            // ★ Round 6 需求 3：现场侧 PE 收口一律用接地端子（母排定义只在 380V 页）
            n("m1_pe", "Ground_PE", 240, 530, "PE"),
            n("m1_cbl", "Cable_Definition_Line", 100, 280, "-W2", {
                显示设备标识符: "-W2", 规格型号: "4x2.5mm²", 额定电压: "0.6/1kV", 功能文本: "1# 水泵动力电缆",
            }),
            // 泵 2
            n("m2_ip_l1", "InterruptionPoint", 575, 40, "L1", null, { dir: "bottom" }),
            n("m2_ip_l2", "InterruptionPoint", 615, 40, "L2", null, { dir: "bottom" }),
            n("m2_ip_l3", "InterruptionPoint", 655, 40, "L3", null, { dir: "bottom" }),
            n("m2_km", "KM_Contactor_Main", 560, 130, "KM2", { 型号: "CJX2-1810", 额定电流: "18A" }),
            n("m2_fr", "FR_ThermalRelay", 560, 240, "FR2", { 型号: "JR28-25", 额定电流: "16A" }),
            n("m2_xt1", "Terminal", 570, 330, "1", { 端子排: "XT4", 功能: "M2 U 相" }, { attrs: { stripTag: { text: "XT4" } } }),
            n("m2_xt2", "Terminal", 610, 330, "2", { 端子排: "XT4", 功能: "M2 V 相" }, { attrs: { stripTag: { text: "XT4" } } }),
            n("m2_xt3", "Terminal", 650, 330, "3", { 端子排: "XT4", 功能: "M2 W 相" }, { attrs: { stripTag: { text: "XT4" } } }),
            n("m2_xt4", "Terminal", 610, 480, "4", { 端子排: "XT4", 功能: "M2 PE" }, { attrs: { stripTag: { text: "XT4" } } }),
            n("m2_motor", "Motor_3P", 580, 400, "M2", { 型号: "Y2-100L1-4", 功率: "2.2kW" }),
            n("m2_pe", "Ground_PE", 600, 530, "PE"),
            n("m2_cbl", "Cable_Definition_Line", 460, 280, "-W3", {
                显示设备标识符: "-W3", 规格型号: "4x2.5mm²", 额定电压: "0.6/1kV", 功能文本: "2# 水泵动力电缆",
            }),
            // 热继电器辅助触点（关联参考演示：FR1/FR2 的 95-96 / 97-98 在此页）
            n("m1_fr_nc", "FR_Contact_NC", 380, 240, "FR1", null),
            n("m2_fr_no", "FR_Contact_NO", 760, 240, "FR2", null),
        ],
        edges: [
            // 泵 1：中断点 → KM → FR → 端子 → 电缆 → 电机
            w("m1_ip_l1", "out", "m1_km", "L1", "L1", "auto"),
            w("m1_ip_l2", "out", "m1_km", "L2", "L2", "auto"),
            w("m1_ip_l3", "out", "m1_km", "L3", "L3", "auto"),
            w("m1_km", "T1", "m1_fr", "L1", "A111", "auto"),
            w("m1_km", "T2", "m1_fr", "L2", "A112", "auto"),
            w("m1_km", "T3", "m1_fr", "L3", "A113", "auto"),
            w("m1_fr", "T1", "m1_xt1", "1", "A121", "auto"),
            w("m1_xt1", "2", "m1_motor", "U", "A121", "auto"),
            w("m1_fr", "T2", "m1_xt2", "1", "A122", "auto"),
            w("m1_xt2", "2", "m1_motor", "V", "A122", "auto"),
            w("m1_fr", "T3", "m1_xt3", "1", "A123", "auto"),
            w("m1_xt3", "2", "m1_motor", "W", "A123", "auto"),
            w("m1_motor", "PE", "m1_xt4", "1", "PE02", "auto"),
            w("m1_xt4", "2", "m1_pe", "PE", "PE02", "auto"),
            // 泵 2
            w("m2_ip_l1", "out", "m2_km", "L1", "L1", "auto"),
            w("m2_ip_l2", "out", "m2_km", "L2", "L2", "auto"),
            w("m2_ip_l3", "out", "m2_km", "L3", "L3", "auto"),
            w("m2_km", "T1", "m2_fr", "L1", "A211", "auto"),
            w("m2_km", "T2", "m2_fr", "L2", "A212", "auto"),
            w("m2_km", "T3", "m2_fr", "L3", "A213", "auto"),
            w("m2_fr", "T1", "m2_xt1", "1", "A221", "auto"),
            w("m2_xt1", "2", "m2_motor", "U", "A221", "auto"),
            w("m2_fr", "T2", "m2_xt2", "1", "A222", "auto"),
            w("m2_xt2", "2", "m2_motor", "V", "A222", "auto"),
            w("m2_fr", "T3", "m2_xt3", "1", "A223", "auto"),
            w("m2_xt3", "2", "m2_motor", "W", "A223", "auto"),
            w("m2_motor", "PE", "m2_xt4", "1", "PE03", "auto"),
            w("m2_xt4", "2", "m2_pe", "PE", "PE03", "auto"),
        ],
    },

    // ═══════════ =SYS 主控系统 · 控制回路 ══════════════════════════════════
    {
        id: "demo-ctrl-loop", title: "控制回路与继电器", docType: "EFS1",
        higher: "SYS", location: "ACB", pageIndex: 2,
        pageType: "多线原理图 (交互式)", pageDesc: "24V 控制回路、中间继电器与接触器线圈",
        sheetKind: "schematic",
        frame: { title: "控制回路与继电器", description: "控制回路 / 继电器与接触器线圈", docNo: "HYS-CTRL-01" },
        nodes: [
            // ── 电源引入：中断点（顶部垂直向下）→ 端子 → 拐角 ──
            //    ★ 规则：同电位挂**同一根母线**（T 节点分接），不再从一个端子端口拉 4 根线。
            //    ★ Round 6 需求 6：+24V 已在 24V 页定义过 → 本页不再放电位定义点，
            //      中断点直接落到端子上（少一个 PDP，两段导线合成一段纯竖直直线）。
            //   ★ 中断点端口轴线 x+5 必须与端子 1 号端口 (x+10) 重合 → 进线纯竖直
            n("k_ip_24", "InterruptionPoint", 105, 20, "+24V", null, { dir: "bottom" }),
            n("k_xt1", "Terminal", 100, 110, "1", { 端子排: "XT1", 功能: "控制电源 +24V" }, { attrs: { stripTag: { text: "XT1" } } }),
            n("k_c24", "Corner", 100, 150, "拐角", null, { dir: "topLeft" }),
            n("k_ip_0v", "InterruptionPoint", 105, 180, "0V", null, { dir: "bottom" }),
            n("k_xt2", "Terminal", 100, 230, "2", { 端子排: "XT1", 功能: "控制电源 0V" }, { attrs: { stripTag: { text: "XT1" } } }),
            n("k_c0v", "Corner", 100, 430, "拐角", null, { dir: "topLeft" }),
            // ── +24V 母线（y=160）：T 节点 dir=bottom ⇒ 分支口朝下；末端拐角 ──
            n("k_t24_1", "TNode", 270, 150, "T", null, { dir: "bottom" }),
            n("k_t24_2", "TNode", 390, 150, "T", null, { dir: "bottom" }),
            n("k_t24_3", "TNode", 550, 150, "T", null, { dir: "bottom" }),
            n("k_t24_4", "TNode", 670, 150, "T", null, { dir: "bottom" }),
            n("k_c24e", "Corner", 830, 150, "拐角", null, { dir: "leftBottom" }),
            // ── 0V 母线（y=440）：T 节点 dir=top ⇒ 分支口朝上；末端拐角 ──
            n("k_t0_1", "TNode", 270, 430, "T", null, { dir: "top" }),
            n("k_t0_2", "TNode", 390, 430, "T", null, { dir: "top" }),
            n("k_t0_3", "TNode", 550, 430, "T", null, { dir: "top" }),
            n("k_t0_4", "TNode", 670, 430, "T", null, { dir: "top" }),
            n("k_c0ve", "Corner", 910, 430, "拐角", null, { dir: "bottomRight" }),
            // ── 泵 1 支路：KA1 触点 → KM1 线圈；指示灯独立一路 ──
            n("k_ka1", "KA_Contact_NO", 260, 220, "KA1"),
            n("k_km1", "KM_Contactor_Coil", 260, 300, "KM1", { 型号: "LC1D25", 线圈电压: "AC220V" }),
            n("k_hl1", "PilotLight_Green", 380, 220, "HL1", { 颜色: "绿色", 工作电压: "DC24V" }),
            // ── 泵 2 支路 ──
            n("k_ka2", "KA_Contact_NO", 540, 220, "KA2"),
            n("k_km2", "KM_Contactor_Coil", 540, 300, "KM2", { 型号: "LC1D25", 线圈电压: "AC220V" }),
            n("k_hl2", "PilotLight_Yellow", 660, 220, "HL2", { 颜色: "黄色", 工作电压: "DC24V" }),
            // ── 报警支路：KA3 触点 → 声光报警（喇叭左右端口，故水平进线）──
            n("k_ka3", "KA_Contact_NO", 820, 220, "KA3"),
            n("k_ha", "Horn_Sounder", 860, 300, "HA1", { 型号: "AD16-22SM", 电压: "DC24V" }),
        ],
        edges: [
            // 电源引入链（全部沿端口轴向：中断点 right 出 → 端子 vertical 穿过 → 拐角转 90°）
            w("k_ip_24", "out", "k_xt1", "1", "P24-1", "auto"),
            w("k_xt1", "2", "k_c24", "1", "P24-3", "auto"),
            w("k_ip_0v", "out", "k_xt2", "1", "N24-1", "auto"),
            w("k_xt2", "2", "k_c0v", "1", "N24-2", "auto"),
            // +24V 母线：拐角 → T 节点逐级右行 → 末端拐角
            ...busEdges("k_c24", "2", "k_c24e", "1",
                ["k_t24_1", "k_t24_2", "k_t24_3", "k_t24_4"], "P24"),
            // 0V 母线：拐角 → T 节点逐级右行 → 末端拐角
            ...busEdges("k_c0v", "2", "k_c0ve", "1",
                ["k_t0_1", "k_t0_2", "k_t0_3", "k_t0_4"], "N24"),
            // 泵 1：+24V T 节点 → 触点 → 线圈 → 0V T 节点；指示灯同电位另起一路
            w("k_t24_1", "3", "k_ka1", "13", "C101", "auto"),
            w("k_ka1", "14", "k_km1", "A1", "C102", "auto", "+24V"),
            w("k_km1", "A2", "k_t0_1", "3", "N01", "auto"),
            w("k_t24_2", "3", "k_hl1", "X1", "C103", "auto"),
            w("k_hl1", "X2", "k_t0_2", "3", "N02", "auto"),
            // 泵 2
            w("k_t24_3", "3", "k_ka2", "13", "C201", "auto"),
            w("k_ka2", "14", "k_km2", "A1", "C202", "auto", "+24V"),
            w("k_km2", "A2", "k_t0_3", "3", "N03", "auto"),
            w("k_t24_4", "3", "k_hl2", "X1", "C203", "auto"),
            w("k_hl2", "X2", "k_t0_4", "3", "N04", "auto"),
            // 报警：触点竖下 → 水平进喇叭 → 竖下回 0V 母线末端拐角
            w("k_c24e", "2", "k_ka3", "13", "C301", "auto"),
            w("k_ka3", "14", "k_ha", "1", "C302", [[840, 330]], "+24V"),
            w("k_ha", "2", "k_c0ve", "2", "N05", "auto"),
        ],
    },

    // ═══════════ =SYS 主控系统 · PLC 硬件总览 ══════════════════════════════
    {
        id: "demo-plc-overview", title: "PLC 硬件总览", docType: "EFA1",
        higher: "SYS", location: "ACB", pageIndex: 1,
        pageType: "PLC 总览", pageDesc: "PLC 机架、电源模块与本机扩展模块总览",
        sheetKind: "schematic",
        frame: { title: "PLC 硬件总览", description: "PLC 机架 / 电源模块 / 本机扩展模块", docNo: "HYS-PLC-01" },
        //  ★ Round 4 需求：「元件必须形成回路，不允许导线共线」+ 两条补充规则。
        //    旧版两处硬伤：
        //      ① **同一端口挂两根线**（PS1 的 L+ / M 既进 +24V/0V，又出线去 CPU）——
        //         两根线从同一个顶端口出发，几何上必然有一段重叠 → 共线 9 处；
        //      ② 全页交给 manhattan 路由器（为每个元件让净空），短连接被折出小台阶，
        //         多条台阶落在同一列 x=290 上 → 又是共线。
        //  ★ Round 5 需求 8：「PLC 硬件总览中，竟然有分布式 PLC 输入、输出点」——
        //    旧版在机架右侧摆了 DI-1 / DQ-1 / AI-1 / AQ-1 四个 **PLC_Distributed_\***
        //    模块（SYMBOL_DEFS 里 plcConfig.isDistributed = true），可本页是**单机架总览**，
        //    不该出现分布式从站 → 四个模块整体移除，只保留 CPU + 本机扩展模块（EM-1）。
        //  ★ Round 6 需求 6：「电位定义只在总进线入口使用，两个中断点之间不需要」。
        //    本页是 **总览页**（电位的延续页，不是产生页）→ 4 个电位定义点（PDP）全部删除，
        //    进线电位一律由「跨页中断点 label」承载（+24V / 0V / L1 / N 直接写在中断点上），
        //    导线配色仍由 applyPotentialColors 从中断点 label 播种，颜色不变。
        //    ★ 全工程 PDP 归属（与 verify-demo-project.js / probe 的规则一致）：
        //      · L1/L2/L3/N/PE → 只在「380V 主电源进线与分配」页定义（交流产生处）；
        //      · +24V/0V      → 只在「24V 电源分配」页定义（直流产生处）；
        //      · 其余页（含本页与 4 张分布式 I/O 页）一律 0 个 PDP。
        //    新版硬规则（与全工程其余页一致）：
        //      ① **一个端口最多挂两根线**：每根进线各占一个端口，不叠加；
        //      ② **端口方向 ↔ 导线走向一致**：中断点全部 dir=bottom（垂直出线）、
        //         PS1 顶端口垂直进线、CPU 左侧 L/N 水平进线 —— 见下方各线的端点段；
        //      ③ **全页锁定正交走线**：每根线给出显式折点，路径可预期、可回归，
        //         拐点全部落在「元件与元件之间的空档」里，不穿本体、互不共线。
        //   ★ 中断点端口轴线在 x+5 ⇒ 节点 x = 目标端口 x − 5（70/100/210/250）。
        nodes: [
            // ── +24V / 0V 进线（跨页中断点：在顶部、垂直向下）──
            //   ★ 相邻中断点**错行**摆放（+24V@y40 / 0V@y20、L1@y40 / N@y20），
            //     否则两枚中断点的 label + 跨页参考文字会挤在同一行互相压字。
            n("p_ip_24", "InterruptionPoint", 65, 40, "+24V", null, { dir: "bottom" }),
            n("p_ip_0v", "InterruptionPoint", 95, 20, "0V", null, { dir: "bottom" }),
            n("p_pwr", "PLC_Power", 60, 180, "PS1", { 型号: "PM207 24V/3A" }),
            // ── AC 供电进线：L1 / N（跨页中断点：在顶部、垂直向下）──
            n("p_ip_l", "InterruptionPoint", 205, 40, "L1", null, { dir: "bottom" }),
            // ★ 2026-10-18：N 从 x=245 移到 x=175 —— 原 x=250 的竖线正好横穿 L1 的
            //   水平段（y=420, x 220..310）形成裸交叉；移到 x=175 后两路完全错开。
            n("p_ip_n", "InterruptionPoint", 175, 20, "N", null, { dir: "bottom" }),
            // ── 机架：CPU + 本机扩展模块（★ 需求 8：不得出现「分布式」IO 模块）──
            n("p_cpu", "PLC_CPU_SR30", 300, 240, "PLC1", { 型号: "6ES7288-1SR30-0AA1" }),
            n("p_em", "PLC_EM_AE08", 460, 240, "EM-1", { 型号: "6ES7288-3AE08-0AA0" }),
            // ── L1 / N 进线拐角（topLeft：上口进 / 右口出）──
            //   ★ 2026-10-18 修"点开演示就删线"：CPU 是 100×220 高模块，L/N 端口在
            //     模块左下角 (310,420)/(310,430)。旧蓝图用单根 L 形折线直连（端口
            //     两轴都不对齐）——违反原理图"端口不对齐"铁律，产品里一次 mouseup 就被
            //     applyWireIronRules 删掉（已实证）。改走 EPLAN 正规画法：竖直下扎 →
            //     拐角换向 → 水平进端口，两段各自同轴；竖段走在 CPU 左侧（x=210/180），
            //     横段贴 y=420/430 错开 10px 不共线，全程零交叉。
            n("p_c_l1", "Corner", 200, 410, "拐角", null, { dir: "topLeft" }),
            n("p_c_n", "Corner", 170, 420, "拐角", null, { dir: "topLeft" }),
        ],
        edges: [
            // ① +24V / 0V：中断点 → PS1 顶端口。x=70 / x=100 两列各自纯竖直，
            //    全程零拐点、零交叉（PDP 已按要求 6 删除，电位由中断点 label 承载）。
            w("p_ip_24", "out", "p_pwr", "L+", "P24", "auto"),
            w("p_ip_0v", "out", "p_pwr", "M", "0V", "auto"),
            // ② L1 / N：中断点 → 拐角（纯竖直）→ CPU 左侧 L/N 端口（纯水平）。
            //    拐角弯折的线段按本工程惯例取后缀线号（L1 → L1-a，同 rev-power 母线链）。
            w("p_ip_l", "out", "p_c_l1", "1", "L1", "auto"),
            w("p_c_l1", "2", "p_cpu", "L", "L1-a", "auto"),
            w("p_ip_n", "out", "p_c_n", "1", "N", "auto"),
            w("p_c_n", "2", "p_cpu", "N", "N-a", "auto"),
            // ③ 背板总线：CPU 右侧 1L → EM 左侧 L（两者相对高度同为 +40 → 纯水平直线）
            w("p_cpu", "1L", "p_em", "L", "BUS-1", "auto", "+24V"),
        ],
    },

    // ═══════════ =SYS 主控系统 · PLC 数字量输入 ════════════════════════════
    //  ★ Round 6 需求 D「分布式 PLC 输入输出点」重写（参考用户截图的新画法）：
    //     · 顶部 **电网**：进线中断点 → T 节点母线 → 末端中断点（中断点成对出现）；
    //     · 中部：按钮 / 选择开关经 T 节点下分支挂在电网上，每台器件独占一条竖直支线；
    //     · 下部：分布式 DI 输入点（洋红虚线框），信号线与开关底端口同一竖线直落；
    //     · 最底下：文本说明。
    //   中断点 dir=right（端口轴线在 y+5）⇒ 节点 y = 母线 y − 5 = 85。
    {
        id: "demo-plc-di", title: "PLC 数字量输入接线图", docType: "EFS1",
        higher: "SYS", location: "ACB", pageIndex: 3,
        pageType: "多线原理图 (交互式)", pageDesc: "按钮 / 液位开关到分布式 PLC 数字量输入点",
        sheetKind: "schematic",
        frame: { title: "PLC 数字量输入接线图", description: "数字量输入 / 多线原理图", docNo: "HYS-DI-01" },
        nodes: [
            // ── 顶部 +24V 电网 ──
            n("d_ip24_in", "InterruptionPoint", 50, 85, "+24V", null, { dir: "right" }),
            n("d_t1", "TNode", 160, 80, "T"),
            n("d_t2", "TNode", 360, 80, "T"),
            n("d_t3", "TNode", 560, 80, "T"),
            n("d_t4", "TNode", 760, 80, "T"),
            n("d_ip24_out", "InterruptionPoint", 960, 85, "+24V", null, { dir: "right" }),
            // ── 现场开关（顶端口 13/11 进电网支线，底端口 14/12 出信号）──
            n("d_sb1", "Button_NO", 140, 130, "SB1", { 功能: "泵房启动" }),
            n("d_sb2", "Button_NC", 350, 130, "SB2", { 功能: "泵房停止" }),
            n("d_sl1", "Switch_Selector_V", 550, 130, "SL1", { 功能: "水池液位低" }),
            n("d_sl2", "Switch_Selector_V", 750, 130, "SL2", { 功能: "水池液位高" }),
            // ── 分布式 DI 输入点（IN 端口在本体顶部下方 10px，信号自上向下接入）──
            n("d_di1", "PLC_Distributed_DI", 140, 260, "-A1/11.1", { 功能: "SB1 启动", 地址: "I0.0" }),
            n("d_di2", "PLC_Distributed_DI", 340, 260, "-A1/11.2", { 功能: "SB2 停止", 地址: "I0.1" }),
            n("d_di3", "PLC_Distributed_DI", 540, 260, "-A1/11.3", { 功能: "SL1 液位低", 地址: "I0.2" }),
            n("d_di4", "PLC_Distributed_DI", 740, 260, "-A1/11.4", { 功能: "SL2 液位高", 地址: "I0.3" }),
            // ── 最底下：文本说明 ──
            n("d_tn1", "TextNote", 60, 350, "电网：+24V 由 24V 电源分配页经左侧中断点引入，右侧中断点引至下一页，中断点成对出现", null, { width: 300, height: 60 }),
            n("d_tn2", "TextNote", 400, 350, "挂载：每台现场开关经 T 节点下分支独占一条 +24V 竖直支线，互不共线、互不串联", null, { width: 300, height: 60 }),
            n("d_tn3", "TextNote", 60, 420, "信号：开关底端口与分布式 DI 输入点同一竖线直落，零交叉、零绕行", null, { width: 300, height: 60 }),
            n("d_tn4", "TextNote", 400, 420, "分布式 DI 就近安装于泵房现场（-X10 插头转接），柜内只留 24V 电网与通信电缆", null, { width: 300, height: 60 }),
        ],
        edges: [
            // ① +24V 电网：中断点 → T 节点逐级右行 → 末端中断点（水平直线段）
            w("d_ip24_in", "out", "d_t1", "1", "P24-1", "auto"),
            w("d_t1", "2", "d_t2", "1", "P24-2", "auto"),
            w("d_t2", "2", "d_t3", "1", "P24-3", "auto"),
            w("d_t3", "2", "d_t4", "1", "P24-4", "auto"),
            w("d_t4", "2", "d_ip24_out", "in", "P24-5", "auto"),
            // ② 电网 → 每台开关一条独立竖直支线（T 节点下分支口）
            w("d_t1", "3", "d_sb1", "13", "P24-SB1", "auto"),
            w("d_t2", "3", "d_sb2", "11", "P24-SB2", "auto"),
            w("d_t3", "3", "d_sl1", "13", "P24-SL1", "auto"),
            w("d_t4", "3", "d_sl2", "13", "P24-SL2", "auto"),
            // ③ 开关 → 分布式 DI 输入点（竖直直线，一一对应）
            w("d_sb1", "14", "d_di1", "IN", "I0.0", "auto", "+24V"),
            w("d_sb2", "12", "d_di2", "IN", "I0.1", "auto", "+24V"),
            w("d_sl1", "14", "d_di3", "IN", "I0.2", "auto", "+24V"),
            w("d_sl2", "14", "d_di4", "IN", "I0.3", "auto", "+24V"),
        ],
    },

    // ═══════════ =SYS 主控系统 · PLC 数字量输出 ════════════════════════════
    //  ★ Round 8 报障「PLC 输出不正确：PLC 输出是 24V，另一条回路电位应该是 0V」——
    //    旧版把负载**供电侧**当成了 +24V（顶部母线 +24V → A1），回线（A2 → DQ OUT）无电位。
    //    那等于把模块画成"下拉到 0V 的漏型输出"，与用户"输出是 24V"的表述矛盾。
    //    改为**源型输出（sourcing）**：
    //     · 顶部母线 = **0V**（负载公共回线，中断点成对）→ T 节点下分支 → 负载 A1；
    //     · 负载 A2 经「拐角 → 拐角」折回，由下向上接入分布式 DQ 输出点 OUT；
    //     · 每条输出支线上挂一只 **+24V 中断点**（dir=bottom，串在 A2 与拐角之间的竖直段上）
    //       —— 模块输出端 = +24V；
    //     · 回路：0V → A1 → 线圈 → A2 →（+24V 载体）→ OUT，线圈两端即 0V / +24V。
    //     · 最底下：文本说明。
    {
        id: "demo-plc-dq", title: "PLC 数字量输出接线图", docType: "EFS1",
        higher: "SYS", location: "ACB", pageIndex: 4,
        pageType: "多线原理图 (交互式)", pageDesc: "分布式 PLC 数字量输出点到中间继电器与指示灯",
        sheetKind: "schematic",
        frame: { title: "PLC 数字量输出接线图", description: "数字量输出 / 多线原理图", docNo: "HYS-DQ-01" },
        nodes: [
            // ── 顶部 0V 电网（负载公共回线）──
            n("q_ip0v_in", "InterruptionPoint", 50, 85, "0V", null, { dir: "right" }),
            n("q_t1", "TNode", 160, 80, "T"),
            n("q_t2", "TNode", 360, 80, "T"),
            n("q_t3", "TNode", 560, 80, "T"),
            n("q_t4", "TNode", 760, 80, "T"),
            n("q_ip0v_out", "InterruptionPoint", 960, 85, "0V", null, { dir: "right" }),
            // ── 输出负载：A1 挂在电网上，A2 折回模块 OUT ──
            n("q_ka1", "KA_Relay_Coil", 150, 150, "KA1", { 型号: "MY4N-J", 线圈电压: "DC24V", 功能: "1# 泵主回路" }),
            n("q_ka2", "KA_Relay_Coil", 350, 150, "KA2", { 型号: "MY4N-J", 线圈电压: "DC24V", 功能: "2# 泵主回路" }),
            n("q_ka3", "KA_Relay_Coil", 550, 150, "KA3", { 型号: "MY4N-J", 线圈电压: "DC24V", 功能: "变频/工频切换" }),
            n("q_hl3", "PilotLight_Red", 750, 150, "HL3", { 颜色: "红色", 工作电压: "DC24V", 功能: "系统运行指示" }),
            // ── 回线拐角（上→右）+（左→上），把 A2 折回模块 OUT 的下方 ──
            //   ★ Round 8：整体下移 15px（300→315），给 +24V 中断点的跨页参考串让净空
            //     （参考串约 12 个 token、宽 ~150px，压在模块框上会糊成一片）。
            n("q_cn1", "Corner", 160, 315, "拐角", null, { dir: "topLeft" }),
            n("q_cn2", "Corner", 200, 315, "拐角", null, { dir: "bottomRight" }),
            n("q_cn3", "Corner", 360, 315, "拐角", null, { dir: "topLeft" }),
            n("q_cn4", "Corner", 400, 315, "拐角", null, { dir: "bottomRight" }),
            n("q_cn5", "Corner", 560, 315, "拐角", null, { dir: "topLeft" }),
            n("q_cn6", "Corner", 600, 315, "拐角", null, { dir: "bottomRight" }),
            n("q_cn7", "Corner", 760, 315, "拐角", null, { dir: "topLeft" }),
            n("q_cn8", "Corner", 800, 315, "拐角", null, { dir: "bottomRight" }),
            // ── 分布式 DQ 输出点（OUT 端口在本体底部，自下进线）──
            n("q_dq1", "PLC_Distributed_DQ", 180, 265, "-A1/12.1", { 功能: "KA1 驱动", 地址: "Q0.0" }),
            n("q_dq2", "PLC_Distributed_DQ", 380, 265, "-A1/12.2", { 功能: "KA2 驱动", 地址: "Q0.1" }),
            n("q_dq3", "PLC_Distributed_DQ", 580, 265, "-A1/12.3", { 功能: "KA3 驱动", 地址: "Q0.2" }),
            n("q_dq4", "PLC_Distributed_DQ", 780, 265, "-A1/12.4", { 功能: "HL3 驱动", 地址: "Q0.3" }),
            // ── 输出支线 +24V 电位载体（模块输出端 = +24V）──
            //   ★ dir=bottom（垂直轴向）⇒ 端口在 (x+5, y) / (x+5, y+7.5)；
            //     节点 x 取「A2 竖线 x − 5」= 负载 x + 15，使 in/out 与 A2 竖线严格共线。
            //     y=230：在负载 A2(210) 与模块顶边(265) 之间，参考串落在 y≈238..246 的空档。
            n("q_ip24_1", "InterruptionPoint", 165, 230, "+24V", null, { dir: "bottom" }),
            n("q_ip24_2", "InterruptionPoint", 365, 230, "+24V", null, { dir: "bottom" }),
            n("q_ip24_3", "InterruptionPoint", 565, 230, "+24V", null, { dir: "bottom" }),
            n("q_ip24_4", "InterruptionPoint", 765, 230, "+24V", null, { dir: "bottom" }),
            // ── 最底下：文本说明 ──
            n("q_tn1", "TextNote", 60, 350, "电网：0V 由 24V 电源分配页经左侧中断点引入，右侧中断点引至下一页，中断点成对出现", null, { width: 300, height: 60 }),
            n("q_tn2", "TextNote", 400, 350, "挂载：每只负载经 T 节点下分支独占一条 0V 竖直支线，A1 接公共回线", null, { width: 300, height: 60 }),
            n("q_tn3", "TextNote", 60, 420, "输出：负载 A2 经两只拐角折回，由下向上接入分布式 DQ 输出点 OUT（支线上挂 +24V 中断点）", null, { width: 300, height: 60 }),
            n("q_tn4", "TextNote", 400, 420, "回路：0V → A1 → 线圈 → A2 → OUT(+24V)，源型输出逐点独立不串联", null, { width: 300, height: 60 }),
        ],
        edges: [
            // ① 0V 电网
            w("q_ip0v_in", "out", "q_t1", "1", "N-1", "auto"),
            w("q_t1", "2", "q_t2", "1", "N-2", "auto"),
            w("q_t2", "2", "q_t3", "1", "N-3", "auto"),
            w("q_t3", "2", "q_t4", "1", "N-4", "auto"),
            w("q_t4", "2", "q_ip0v_out", "in", "N-5", "auto"),
            // ② 电网 → 每只负载 A1（独立竖直支线）
            w("q_t1", "3", "q_ka1", "A1", "N-KA1", "auto"),
            w("q_t2", "3", "q_ka2", "A1", "N-KA2", "auto"),
            w("q_t3", "3", "q_ka3", "A1", "N-KA3", "auto"),
            w("q_t4", "3", "q_hl3", "X1", "N-HL3", "auto"),
            // ③ 负载 A2 →（+24V 载体）→ 拐角 → 拐角 → 模块 OUT（由下向上进线）
            w("q_ka1", "A2", "q_ip24_1", "in", "Q0.0", "auto"),
            w("q_ip24_1", "out", "q_cn1", "1", "Q0.0b", "auto"),
            w("q_cn1", "2", "q_cn2", "1", "Q0.0a", "auto"),
            w("q_cn2", "2", "q_dq1", "OUT", "Q0.0c", "auto"),
            w("q_ka2", "A2", "q_ip24_2", "in", "Q0.1", "auto"),
            w("q_ip24_2", "out", "q_cn3", "1", "Q0.1b", "auto"),
            w("q_cn3", "2", "q_cn4", "1", "Q0.1a", "auto"),
            w("q_cn4", "2", "q_dq2", "OUT", "Q0.1c", "auto"),
            w("q_ka3", "A2", "q_ip24_3", "in", "Q0.2", "auto"),
            w("q_ip24_3", "out", "q_cn5", "1", "Q0.2b", "auto"),
            w("q_cn5", "2", "q_cn6", "1", "Q0.2a", "auto"),
            w("q_cn6", "2", "q_dq3", "OUT", "Q0.2c", "auto"),
            w("q_hl3", "X2", "q_ip24_4", "in", "Q0.3", "auto"),
            w("q_ip24_4", "out", "q_cn7", "1", "Q0.3b", "auto"),
            w("q_cn7", "2", "q_cn8", "1", "Q0.3a", "auto"),
            w("q_cn8", "2", "q_dq4", "OUT", "Q0.3c", "auto"),
        ],
    },

    // ═══════════ =SYS 主控系统 · PLC 模拟量输入 ════════════════════════════
    //  ★ Round 6 同款画法：
    //     · 顶部两根电网（0V 在上、+24V 在下），均以中断点成对引入；
    //     · 每台变送器 L+ 接 +24V 下分支、M 回 0V 下分支，各走独立竖直支线
    //       （M 竖线穿过 +24V 母线属异电位交叉，EPLAN 常规画法，探针放行）；
    //     · 信号 S+/S- 各经两只拐角转向后自上向下接入分布式 AI 端口 4 / 端口 5；
    //     · 最底下：文本说明。
    {
        id: "demo-plc-ai", title: "PLC 模拟量输入接线图", docType: "EFS1",
        higher: "SYS", location: "ACB", pageIndex: 5,
        pageType: "多线原理图 (交互式)", pageDesc: "压力 / 流量 / 液位变送器到分布式 PLC 模拟量输入点",
        sheetKind: "schematic",
        frame: { title: "PLC 模拟量输入接线图", description: "模拟量输入 / 多线原理图", docNo: "HYS-AI-01" },
        nodes: [
            // ── 0V 电网（上）──
            an("a_ip0v_in", "InterruptionPoint", 50, 45, "0V", null, { dir: "right" }),
            an("a_tn1", "TNode", 138, 40, "T"),
            an("a_tn2", "TNode", 338, 40, "T"),
            an("a_tn3", "TNode", 538, 40, "T"),
            an("a_tn4", "TNode", 738, 40, "T"),
            an("a_ip0v_out", "InterruptionPoint", 960, 45, "0V", null, { dir: "right" }),
            // ── +24V 电网（下）──
            an("a_ip24_in", "InterruptionPoint", 50, 105, "+24V", null, { dir: "right" }),
            an("a_tp1", "TNode", 125, 100, "T"),
            an("a_tp2", "TNode", 325, 100, "T"),
            an("a_tp3", "TNode", 525, 100, "T"),
            an("a_tp4", "TNode", 725, 100, "T"),
            an("a_ip24_out", "InterruptionPoint", 960, 105, "+24V", null, { dir: "right" }),
            // ── 现场变送器（L+ / M / S+ / S- 四个端口全在顶部）──
            an("a_pt1", "Transmitter_4Wire", 120, 170, "PT1", { 功能: "出口压力", 信号输出: "4-20mA", 供电: "DC24V 四线制" }),
            an("a_pt2", "Transmitter_4Wire", 320, 170, "PT2", { 功能: "管网压力", 信号输出: "4-20mA", 供电: "DC24V 四线制" }),
            an("a_ft1", "Transmitter_4Wire", 520, 170, "FT1", { 功能: "瞬时流量", 信号输出: "4-20mA", 供电: "DC24V 四线制" }),
            an("a_lt1", "Transmitter_4Wire", 720, 170, "LT1", { 功能: "水池液位", 信号输出: "4-20mA", 供电: "DC24V 四线制" }),
            // ── 信号回路由锁定正交走线分层：S+ 上层、S- 下绕，避免在端口间交叉 ──
            //   正负端的起点与 AI 输入端口保持同序；S- 从变送器下绕到 y=320，
            //   不再把 S- 端口的向上引线穿过 S+ 横线（旧图每通道都形成一次视觉交叉）。
            // ── 分布式 AI 输入点（端口 4 / 5）──
            an("a_ai1", "PLC_Distributed_AI", 230, 190, "-A2/13.1", { 功能: "出口压力 AI", 地址: "AIW16" }),
            an("a_ai2", "PLC_Distributed_AI", 430, 190, "-A2/13.2", { 功能: "管网压力 AI", 地址: "AIW18" }),
            an("a_ai3", "PLC_Distributed_AI", 630, 190, "-A2/13.3", { 功能: "瞬时流量 AI", 地址: "AIW20" }),
            an("a_ai4", "PLC_Distributed_AI", 830, 190, "-A2/13.4", { 功能: "水池液位 AI", 地址: "AIW22" }),
            // ── 最底下：文本说明 ──
            an("a_note1", "TextNote", 60, 300, "电网：0V 与 +24V 两根电网上下平行，均以左右两只中断点成对引入、成对引出", null, { width: 300, height: 60 }),
            an("a_note2", "TextNote", 400, 300, "挂载：每台变送器 L+ 接 +24V 下分支、M 回 0V 下分支，各走独立竖直支线", null, { width: 300, height: 60 }),
            an("a_note3", "TextNote", 60, 380, "信号：S+ / S- 各经两只拐角转向后自上向下接入分布式 AI 端口 4 / 端口 5", null, { width: 300, height: 60 }),
            an("a_note4", "TextNote", 400, 380, "变送器一律四线制：L+ / M 供电，S+ / S- 构成信号回路；跨页电位由中断点与对页配对", null, { width: 300, height: 60 }),
        ],
        edges: [
            // ① 0V 电网
            w("a_ip0v_in", "out", "a_tn1", "1", "N24-1", "auto"),
            w("a_tn1", "2", "a_tn2", "1", "N24-2", "auto"),
            w("a_tn2", "2", "a_tn3", "1", "N24-3", "auto"),
            w("a_tn3", "2", "a_tn4", "1", "N24-4", "auto"),
            w("a_tn4", "2", "a_ip0v_out", "in", "N24-5", "auto"),
            // ② +24V 电网
            w("a_ip24_in", "out", "a_tp1", "1", "P24-1", "auto"),
            w("a_tp1", "2", "a_tp2", "1", "P24-2", "auto"),
            w("a_tp2", "2", "a_tp3", "1", "P24-3", "auto"),
            w("a_tp3", "2", "a_tp4", "1", "P24-4", "auto"),
            w("a_tp4", "2", "a_ip24_out", "in", "P24-5", "auto"),
            // ③ +24V → 变送器 L+（独立竖直支线）
            w("a_tp1", "3", "a_pt1", "L+", "P24-PT1", "auto"),
            w("a_tp2", "3", "a_pt2", "L+", "P24-PT2", "auto"),
            w("a_tp3", "3", "a_ft1", "L+", "P24-FT1", "auto"),
            w("a_tp4", "3", "a_lt1", "L+", "P24-LT1", "auto"),
            // ④ 变送器 M → 0V 电网（独立竖直支线，穿 +24V 母线为异电位交叉）
            w("a_tn1", "3", "a_pt1", "M", "N-PT1", "auto"),
            w("a_tn2", "3", "a_pt2", "M", "N-PT2", "auto"),
            w("a_tn3", "3", "a_ft1", "M", "N-FT1", "auto"),
            w("a_tn4", "3", "a_lt1", "M", "N-LT1", "auto"),
            // ⑤ 模拟量信号：从顶部端口先垂直向外抬高，再斜接 AI 端口，避开元件本体。
            //   每一对按端口左右顺序保持平行，不用额外横向折返，四通道拓扑一致。
            w("a_pt1", "S+", "a_ai1", "4", "AI1+", [[197, 260]]),
            w("a_pt1", "S-", "a_ai1", "5", "AI1-", [[213, 260]]),
            w("a_pt2", "S+", "a_ai2", "4", "AI2+", [[397, 260]]),
            w("a_pt2", "S-", "a_ai2", "5", "AI2-", [[413, 260]]),
            w("a_ft1", "S+", "a_ai3", "4", "AI3+", [[597, 260]]),
            w("a_ft1", "S-", "a_ai3", "5", "AI3-", [[613, 260]]),
            w("a_lt1", "S+", "a_ai4", "4", "AI4+", [[797, 260]]),
            w("a_lt1", "S-", "a_ai4", "5", "AI4-", [[813, 260]]),
        ],
    },

    // ═══════════ =SYS 主控系统 · PLC 模拟量输出 ════════════════════════════
    //  ★ Round 6 同款画法：
    //     · 顶部 +24V 电网（中断点成对）→ T 节点下分支 → 变频器控制电源；
    //     · 分布式 AQ 输出点的端口 4 / 5 在本体底部上方 10px，导线自下出线，
    //       经拐角转向后水平接入负载；
    //     · 通道 1 → 变频器 AI1 频率给定 / COM；通道 2 → 电磁阀线圈 A1 / A2；
    //     · 最底下：文本说明。
    {
        id: "demo-plc-aq", title: "PLC 模拟量输出接线图", docType: "EFS1",
        higher: "SYS", location: "ACB", pageIndex: 6,
        pageType: "多线原理图 (交互式)", pageDesc: "分布式 PLC 模拟量输出点到变频器频率给定与电磁阀",
        sheetKind: "schematic",
        frame: { title: "PLC 模拟量输出接线图", description: "模拟量输出 / 多线原理图", docNo: "HYS-AQ-01" },
        nodes: [
            // ── 顶部 +24V 电网 ──
            n("o_ip24_in", "InterruptionPoint", 50, 35, "+24V", null, { dir: "right" }),
            n("o_t24", "TNode", 230, 30, "T"),
            n("o_ip24_out", "InterruptionPoint", 960, 35, "+24V", null, { dir: "right" }),
            // ── 分布式 AQ 输出点（端口 4 / 5 在本体底部上方 10px，自下出线）──
            n("o_aq1", "PLC_Distributed_AQ", 120, 80, "-A3/14.1", { 功能: "频率给定", 地址: "AQW16" }),
            n("o_aq2", "PLC_Distributed_AQ", 420, 80, "-A3/14.2", { 功能: "阀位给定", 地址: "AQW18" }),
            // ── 负载：变频器 / 电磁阀 ──
            n("o_vf1", "VF", 240, 240, "VF1", { 型号: "ACS510-01-031A-4", 额定功率: "15kW" }),
            n("o_ev1", "Solenoid_Valve", 620, 240, "EV1", { 型号: "2W-160-15", 电压: "DC24V" }),
            // ── 信号转向拐角 ──
            n("o_cn1", "Corner", 140, 340, "拐角", null, { dir: "topLeft" }),
            n("o_cn2", "Corner", 170, 320, "拐角", null, { dir: "topLeft" }),
            n("o_cn3", "Corner", 440, 230, "拐角", null, { dir: "topLeft" }),
            n("o_cn4", "Corner", 630, 310, "拐角", null, { dir: "bottomRight" }),
            // ── 最底下：文本说明 ──
            n("o_tn1", "TextNote", 60, 420, "电网：+24V 由 24V 电源分配页经左侧中断点引入，右侧中断点引至下一页，中断点成对出现", null, { width: 300, height: 60 }),
            n("o_tn2", "TextNote", 400, 420, "供电：T 节点下分支独占一条竖直支线，给变频器控制电源 +24V", null, { width: 300, height: 60 }),
            n("o_tn3", "TextNote", 60, 490, "通道 1：AQ 端口 4 → 变频器 AI1（频率给定），端口 5 → COM（回路负极）", null, { width: 300, height: 60 }),
            n("o_tn4", "TextNote", 400, 490, "通道 2：AQ 端口 4 → 电磁阀线圈 A1，端口 5 → A2，模拟量回路经负载闭合", null, { width: 300, height: 60 }),
        ],
        edges: [
            // ① +24V 电网 → T 节点 → 变频器控制电源
            w("o_ip24_in", "out", "o_t24", "1", "P24-1", "auto"),
            w("o_t24", "2", "o_ip24_out", "in", "P24-2", "auto"),
            w("o_t24", "3", "o_vf1", "+24V", "P24-VF", "auto"),
            // ② 通道 1：AQ1 端口 4 / 5 → 变频器 AI1 / COM（各经拐角转向）
            w("o_aq1", "4", "o_cn1", "1", "AQ1+", "auto"),
            w("o_cn1", "2", "o_vf1", "AI1", "AQ1+a", "auto"),
            w("o_aq1", "5", "o_cn2", "1", "AQ1-", "auto"),
            w("o_cn2", "2", "o_vf1", "COM", "AQ1-a", "auto"),
            // ③ 通道 2：AQ2 端口 4 / 5 → 电磁阀 A1 / A2
            w("o_aq2", "4", "o_cn3", "1", "AQ2+", "auto"),
            w("o_cn3", "2", "o_ev1", "A1", "AQ2+a", "auto"),
            w("o_aq2", "5", "o_cn4", "1", "AQ2-", [[480, 320]]),
            w("o_cn4", "2", "o_ev1", "A2", "AQ2-b", "auto"),
        ],
    },

    // ═══════════ 安装板布局（★ Round 6 需求 8：拆成两页）══════════════════════
    //   旧版把「柜内安装底板」与「前面板（门板）」叠在同一页的上下两个区域 ——
    //   虽然不压盖，但一张图纸里混了**两个物理平面**，读图时容易误判器件到底装在哪。
    //   拆页后每张图纸只表达一个安装面：
    //     · 本页          = 柜内安装底板（Panel_Backplate 800×420）：QF / PS / PLC / KM / FR / 端子 / 导轨 / 线槽
    //     · demo-panel-door = 控制柜前面板（Panel_Door 800×520）：HL / SB / SA / XS 门板操作件
    //   Panel_Backplate / Panel_Door 的本体都跟随节点尺寸（refWidth/refHeight），
    //   因此可以按页面需要给任意宽高。
    {
        id: "demo-panel-acb", title: "恒压供水控制柜安装板布置", docType: "Plate",
        higher: "SYS", location: "ACB", pageIndex: 7,
        pageType: "安装板布局", pageDesc: "控制柜内器件物理布置图（柜内安装底板）", sheetKind: "graphic",
        frame: { title: "恒压供水控制柜安装板布置", description: "2D 安装板布局 / 柜内安装底板", docNo: "HYS-PL-01" },
        nodes: [
            // ── 柜内安装底板 920×540 ──
            //   ★ Round 8：用户报障「控制柜安装底板位置太靠上」——
            //     旧版底板 y=40（顶边距图框内框只剩 20px），且整体压在图纸上半部。
            //     现按图框**可用绘图区**（内框 x 35..1030 / y 20..660，标题栏顶 y=660）
            //     把底板摆正：y 70..610，上下留边各 50px；x 70..990，左右留边 35/40px。
            n("bp1", "Panel_Backplate", 70, 70, "柜内安装底板", null, { width: 920, height: 540 }),
            // ★ Round 7：导轨离线槽太近 —— 旧版线槽 y=60..100、导轨 y=105..140，
            //   间隙只有 5px，两根挤在一起；现固定为 **50px 间隙**。
            //   ★ Round 10（R10-2）：线槽再上移到 y=95 —— 器件改为"竖直中心骑跨导轨"后，
            //     最高的 PS1（高 123）会向上探出 61.5px（141..264），线槽必须在 141 之前收口，
            //     否则器件会压在线槽上。
            n("cd1", "Panel_CableDuct", 180, 95, "线槽"),
            n("dr1", "Panel_DinRail", 180, 185, "导轨"),
            // ★ Round 10（R10-2）：用户报障「元件必须中心放置在导轨中心，原件必须放在导轨上」。
            //   旧版器件顶边对齐导轨顶边(=185)，整体吊在导轨下方；现统一改成
            //   **器件竖直中心 = 导轨中心线（y=202.5）**，导轨从器件背部卡口穿过。
            //   同时 R7/R8 只把 QF/PS/PLC/KM 放上导轨，FR1/FR2 仍吊在导轨下方 100px 处，
            //   本页 8 个器件全部落轨，并沿导轨均布不重叠（导轨 180..880）。
            n("g_qf1", "Graph_Breaker_3P", 200, railCenterY(185, "Graph_Breaker_3P"), "QF1", { 型号: "NSX100F" }),
            n("g_qf2", "Graph_Breaker_2P", 304, railCenterY(185, "Graph_Breaker_2P"), "QF2", { 型号: "iC65N-C16" }),
            n("g_ps", "Graph_PowerSupply_SITOP", 381, railCenterY(185, "Graph_PowerSupply_SITOP"), "PS1", { 型号: "S8VK-C12024" }),
            n("g_plc", "Graph_PLC_ST40", 460, railCenterY(185, "Graph_PLC_ST40"), "PLC1", { 型号: "S7-200 SMART" }),
            n("g_km1", "Graph_KM_Contactor", 608, railCenterY(185, "Graph_KM_Contactor"), "KM1", { 型号: "LC1D25" }),
            n("g_km2", "Graph_KM_Contactor", 676, railCenterY(185, "Graph_KM_Contactor"), "KM2", { 型号: "LC1D25" }),
            // 热继电器：与接触器并排同轨安装（★ 旧版吊在导轨下方 y=285，完全不在导轨上）
            n("g_fr1", "Graph_FR_ThermalRelay", 744, railCenterY(185, "Graph_FR_ThermalRelay"), "FR1", { 型号: "JR28-25" }),
            n("g_fr2", "Graph_FR_ThermalRelay", 813, railCenterY(185, "Graph_FR_ThermalRelay"), "FR2", { 型号: "JR28-25" }),
            // 第二根线槽 + 导轨：端子排独立成排（★ 旧版端子塞在接触器身上、x 完全重叠，
            //   既看不见也不符合"端子排自成一段导轨"的实物画法）
            n("cd2", "Panel_CableDuct", 180, 430, "线槽"),
            n("dr2", "Panel_DinRail", 180, 505, "导轨"),
            n("g_xt1", "Graph_Terminal", 300, railCenterY(505, "Graph_Terminal"), "XT1", null),
            n("g_xt2", "Graph_Terminal", 320, railCenterY(505, "Graph_Terminal"), "XT2", null),
            n("g_xt3", "Graph_Terminal_PE", 340, railCenterY(505, "Graph_Terminal_PE"), "PE", null),
        ],
        edges: [],
    },
    {
        id: "demo-panel-door", title: "恒压供水控制柜前面板布置", docType: "Plate",
        higher: "SYS", location: "ACB", pageIndex: 8,
        pageType: "安装板布局", pageDesc: "控制柜门板操作件布置图（前面板）", sheetKind: "graphic",
        frame: { title: "恒压供水控制柜前面板布置", description: "2D 安装板布局 / 前面板（门板）", docNo: "HYS-PL-02" },
        //  ★ 门板（Panel_Door 800×520）：指示灯 HL 一排、按钮/旋钮/插座 SB/SA/XS 一排。
        //    这些是**面板操作件**，物理上装在柜门上，绝不能和柜内元件混画在安装底板上。
        nodes: [
            n("door1", "Panel_Door", 100, 40, "控制柜前面板", null, { width: 800, height: 520 }),
            // 上排：运行 / 备用 / 报警指示灯
            n("g_hl1", "Graph_PilotLight_Green", 250, 160, "HL1", { 颜色: "绿色", 功能: "运行" }),
            n("g_hl2", "Graph_PilotLight_Yellow", 330, 160, "HL2", { 颜色: "黄色", 功能: "备用" }),
            n("g_hl3", "Graph_PilotLight_Red", 410, 160, "HL3", { 颜色: "红色", 功能: "报警" }),
            // 下排：启动 / 停止 / 手自动旋钮 / 检修插座
            n("g_sb1", "Graph_Button_NO", 230, 330, "SB1", { 功能: "1# 泵启动" }),
            n("g_sb2", "Graph_Button_NC", 310, 330, "SB2", { 功能: "2# 泵启动" }),
            n("g_sa1", "Graph_Switch_Selector", 390, 330, "SA1", { 功能: "手 / 自动" }),
            n("g_socket", "Graph_Socket", 490, 330, "XS1", { 功能: "检修插座" }),
        ],
        edges: [],
    },
    {
        id: "demo-panel-pump", title: "泵房现场安装板布置", docType: "Plate",
        higher: "SYS", location: "PUMP", pageIndex: 2,
        pageType: "安装板布局", pageDesc: "泵房现场操作柱与仪表布置图", sheetKind: "graphic",
        frame: { title: "泵房现场安装板布置", description: "2D 安装板布局 / 现场器件", docNo: "HYS-PL-03" },
        nodes: [
            n("bp2", "Panel_Backplate", 100, 40, "现场操作柱底板"),
            n("cd3", "Panel_CableDuct", 140, 90, "线槽"),
            n("cd4", "Panel_CableDuct", 140, 540, "线槽"),
            n("dr3", "Panel_DinRail", 140, 180, "导轨"),
            n("ph1", "Physical_Transmitter_Temp", 200, 430, "PT1", { 型号: "4-20mA 压力变送器" }),
            n("ph2", "Physical_Transmitter_Temp", 300, 430, "PT2", { 型号: "4-20mA 压力变送器" }),
            n("ph3", "Physical_Transmitter_Temp", 400, 430, "FT1", { 型号: "4-20mA 流量计" }),
            // ★ R9：安装板布置页是**实物平面图**，只能用 Physical_* 物理件，
            //   不得出现 Graph_* 图形符号（那是原理图/操作面板用的符号，不是实物）。
            n("psw1", "Physical_Switch_Selector", 496, 428, "SA1", { 档位: "就地/远控" }),
            n("pbt1", "Physical_Button_EStop", 584, 428, "SB0", null),
            n("pgm1", "Physical_Breaker_1P", 656, 164, "QF11", null),
            n("pgm2", "Physical_Breaker_1P", 716, 164, "QF12", null),
        ],
        edges: [],
    },

    // ═══════════ 端子 / 结构报表 ═══════════════════════════════════════════
    {
        id: "demo-sys-term", title: "端子排总览", docType: "Terminals",
        higher: "SYS", location: "ACB", pageIndex: 8,
        pageType: "报表", pageDesc: "端子排总览表", sheetKind: "schematic",
        tableForm: "Table_TerminalStripOverview", nodes: [], edges: [],
    },
    {
        id: "demo-sys-termdiag", title: "端子图表", docType: "Terminals",
        higher: "SYS", location: "ACB", pageIndex: 9,
        pageType: "报表", pageDesc: "端子接线图表", sheetKind: "schematic",
        tableForm: "Table_TerminalDiagram", nodes: [], edges: [],
    },
    {
        id: "demo-sys-struct", title: "结构标识符总览", docType: "Structure",
        higher: "SYS", location: "ACB", pageIndex: 10,
        pageType: "报表", pageDesc: "= / + / & 结构标识符总览", sheetKind: "schematic",
        tableForm: "Table_StructureOverview", nodes: [], edges: [],
    },

    // ═══════════ 系统图 ═════════════════════════════════════════════════════
    {
        id: "demo-sys-topo", title: "恒压供水系统电缆连接图", docType: "Topology",
        higher: "SYS", location: "PUMP", pageIndex: 3,
        pageType: "系统图", pageDesc: "全系统电缆拓扑：公共电源配电箱 / 仪表电源配电箱 / 恒压供水控制柜 + 现场设备",
        sheetKind: "system",
        frame: { title: "恒压供水系统电缆连接图", description: "系统拓扑 / 电缆连接", docNo: "HYS-SYS-01" },
        nodes: [
            // ── 三面箱柜 ★ Round 8 ──
            //   用户报障：「缺少公共电源配电箱、仪表电源配电箱、恒压供水控制柜相互之间的
            //   电缆连接关系，这是系统总的电缆图，要包含所有的控制箱、柜」。
            //   旧版只有控制柜一台（现场设备挂在它下面），箱柜之间的电源电缆无从表达。
            //   现按工程的三个位置代号补齐：+GPDB 公共电源配电箱 / +UPDB 仪表电源配电箱
            //   （结构管理器里 =GP+GPDB / =UP+UPDB，见 StructureManager）。
            n("s_gpdb", "Sys_Cabinet", 60, 110, "公共电源配电箱 +GPDB"),
            n("s_cab", "Sys_Cabinet", 400, 110, "恒压供水控制柜 +ACB"),
            n("s_updb", "Sys_Cabinet", 740, 110, "仪表电源配电箱 +UPDB"),
            n("s_p1", "Sys_Pump_Booster", 100, 330, "P1 1#水泵", { 型号: "CDL8-80" }),
            n("s_p2", "Sys_Pump_Booster", 220, 330, "P2 2#水泵", { 型号: "CDL8-80" }),
            n("s_sensor", "Sys_Sensor", 360, 340, "PT1 压力变送器", { 型号: "4-20mA" }),
            n("s_valve", "Sys_Valve", 480, 340, "EV1 调节阀", null),
            n("s_fan", "Sys_Ex_Fan_Motor", 600, 350, "EF-1 排风扇", { 功率: "0.37kW" }),
            n("s_light", "Sys_Lighting_Lamp", 720, 340, "EL-1 照明", null),
            n("s_alarm", "Sys_Alarm_SoundLight", 840, 340, "HA-1 声光报警", null),
            // ── 底部说明 ──
            n("s_tn1", "TextNote", 60, 470, "箱柜：公共电源配电箱 (+GPDB) 引入 380V 主电源并分配；仪表电源配电箱 (+UPDB) 提供 220V 仪表电源；两者分别经 -W1 / -W4 电缆接入恒压供水控制柜 (+ACB)。", null, { width: 400, height: 70 }),
            n("s_tn2", "TextNote", 520, 470, "现场：控制柜底部一排格兰头 (C1..C6, C9) 各引一根现场电缆至水泵 / 变送器 / 调节阀 / 排风扇 / 照明 / 声光报警，箱柜之间与现场电缆互不共线。", null, { width: 400, height: 70 }),
        ],
        edges: [
            // ── ① 箱柜之间的电源电缆（系统总电缆图的核心）──
            //   · -W1：公共电源配电箱 右口 C8 → 控制柜 左口 C7（380V 主电源）
            //   · -W4：仪表电源配电箱 左口 C7 → 控制柜 右口 C8（220V 仪表电源）
            //   两台箱子的左/右口与柜体的左/右口等高（都在 y=148），且柜间留了 120px 空档，
            //   电缆是一条笔直的水平线，不与任何现场电缆交叉。
            //   ★ 2026-10-18（铁律5）：系统图每根电缆挂电缆标识（spec 预设清单写法 + usage）。
            w("s_gpdb", "C8", "s_cab", "C7", "-W1", "auto", null,
              "5*10mm² (AC380V主电源)", "主电源进线"),
            w("s_updb", "C7", "s_cab", "C8", "-W4", "auto", null,
              "3*6mm² (仪表电源)", "仪表电源"),
            // ── ② 现场设备电缆 ──
            //   ★ 每根电缆走**自己的通道**（锁定折线），互不共线、互不交叉。
            //     控制箱底部 C1..C6 + C9 是一排电缆进线口（见 js/13.systemdef.js 的 PLAN），
            //     左/右 C7/C8 已让给箱间电缆。设备按 x 递增依次接到 C1→C6→C9，
            //     每根线「先竖 → 再横（各自 y 车道）→ 再竖」，车道排序经过平面性推导：
            //       · 左侧三台（p1/p2/PT1）车道自上而下 210/225/240；
            //       · 右侧三台（EF-1/EL-1/HA-1）车道自下而上 300/290/280；
            //       · 阀（底端口）绕到 C4，经下方 y=455 的空档上行。
            //     任何横段都不会切到别人的竖段（1px 以上）—— 探针 probe-wire-clearance 守这条。
            //   ★ 2026-10-18（铁律5）：每根现场电缆都挂电缆标识（spec/usage）。
            //     W20/W21 水泵动力、W22 压力信号、W23 调节阀、W24 排风扇、W25 照明、W26 声光报警。
            w("s_p1", "cableIn", "s_cab", "C1", "W20", [[125, 210], [430, 210]], null,
              "5*2.5mm² (电机动力)", "1#水泵动力"),
            w("s_p2", "cableIn", "s_cab", "C2", "W21", [[245, 225], [460, 225]], null,
              "5*2.5mm² (电机动力)", "2#水泵动力"),
            w("s_sensor", "cableIn", "s_cab", "C3", "W22", [[375, 240], [490, 240]], null,
              "2*1.5mm² (流量信号 4-20mA)", "压力变送器信号"),
            w("s_valve", "cableIn", "s_cab", "C4", "W23", [[500, 455], [530, 455]], null,
              "2*2*1.5mm² (电磁阀/报警信号)", "调节阀控制"),
            w("s_fan", "cableIn", "s_cab", "C5", "W24", [[630, 300], [560, 300]], null,
              "3*2.5mm² (照明/加热)", "排风扇动力"),
            w("s_light", "cableIn", "s_cab", "C6", "W25", [[735, 290], [590, 290]], null,
              "3*2.5mm² (照明/加热)", "照明回路"),
            w("s_alarm", "IN+", "s_cab", "C9", "W26", [[865, 280], [600, 280]], null,
              "2*2*1.5mm² (电磁阀/报警信号)", "声光报警信号"),
        ],
    },
 ];

// Round 11：PLC 模拟量输入拆成两张连续图纸，每页 2 个通道。
//   原单页同时放 4 个变送器、4 个 AI 点、两条电源母线和 42 根线，横向过密；
//   拆页后每页只保留本页两个通道的供电分支/信号线，母线入口出口各自成对，
//   通道号与 AI 地址保持原样，页间电位由 +24V / 0V 中断点关联。
(function splitPlcAnalogInputPage() {
    const index = PAGES.findIndex((p) => p.id === "demo-plc-ai");
    if (index < 0) throw new Error("缺少 PLC 模拟量输入页蓝图，无法拆页");
    const base = PAGES[index];
    const channelNodes = {
        1: ["a_pt1", "a_ai1", "a_tn1", "a_tp1"],
        2: ["a_pt2", "a_ai2", "a_tn2", "a_tp2"],
        3: ["a_ft1", "a_ai3", "a_tn3", "a_tp3"],
        4: ["a_lt1", "a_ai4", "a_tn4", "a_tp4"],
    };
    function makeSheet(nums, suffix, title, dx) {
        const keep = new Set([
            "a_ip0v_in", "a_ip0v_out", "a_ip24_in", "a_ip24_out",
            "a_note1", "a_note3",
            ...nums.flatMap((n) => channelNodes[n]),
        ]);
        const nodes = base.nodes.filter((node) => keep.has(node.id)).map((node) => structuredClone(node));
        // 每页只保留两个母线 T 节点，并把末端中断点收在第二个支路之后。
        for (const node of nodes) {
            if (node.id === "a_ip0v_out" || node.id === "a_ip24_out") node.x = 560;
            if (dx && /^a_(tn|tp)[34]$/.test(node.id)) node.x -= 400;
            if (dx && /^(a_ft1|a_lt1|a_ai3|a_ai4)$/.test(node.id)) node.x -= 400;
            node.x += 140;
        }
        const edges = [];
        const pair = nums.map((n) => ({ n, nodes: channelNodes[n] }));
        const selectedIds = new Set(pair.flatMap((x) => x.nodes));
        // 保留本页两条传感器供电支线与各自的 S+/S- 信号线。
        base.edges.forEach((edge) => {
            const touchesSelectedChannel = selectedIds.has(edge.from) || selectedIds.has(edge.to);
            if (!touchesSelectedChannel) return;
            if (!edge.wireNumber || !/^(?:P24-(?:PT|FT|LT)|N-(?:PT|FT|LT)|AI[1-4][+-])/.test(edge.wireNumber)) return;
            const copy = structuredClone(edge);
            if (dx && Array.isArray(copy.vertices)) copy.vertices = copy.vertices.map((pt) => [pt[0] - 400, pt[1]]);
            if (Array.isArray(copy.vertices)) copy.vertices = copy.vertices.map((pt) => [pt[0] + 140, pt[1]]);
            edges.push(copy);
        });
        // 两根共用母线只需「入口 → 两个 T 节点 → 出口」三段，避免保留空支路。
        const taps = nums.map((n) => ({ tn: "a_tn" + n, tp: "a_tp" + n }));
        for (const [prefix, start, end] of [["N24", "a_ip0v_in", "a_ip0v_out"], ["P24", "a_ip24_in", "a_ip24_out"]]) {
            const port = prefix === "N24" ? "out" : "out";
            const endPort = "in";
            const coords = taps.map((tap) => tap[prefix === "N24" ? "tn" : "tp"]);
            edges.push(w(start, port, coords[0], "1", prefix + "-1", "auto"));
            edges.push(w(coords[0], "2", coords[1], "1", prefix + "-2", "auto"));
            edges.push(w(coords[1], "2", end, endPort, prefix + "-3", "auto"));
        }
        return Object.assign({}, base, {
            id: "demo-plc-ai-" + suffix,
            title,
            pageDesc: "压力 / 流量 / 液位变送器到分布式 PLC 模拟量输入点（通道 " + nums.join("、") + "）",
            frame: Object.assign({}, base.frame, { title, docNo: "HYS-AI-" + suffix }),
            nodes,
            edges,
        });
    }
    const first = makeSheet([1, 2], "01", "PLC 模拟量输入接线图（通道 1-2）", 0);
    const second = makeSheet([3, 4], "02", "PLC 模拟量输入接线图（通道 3-4）", 400);
    PAGES.splice(index, 1, first, second);
})();

// ★ 宏 PAGE_COUNT 必须与蓝图页数联动 —— 之前 MACRO_CTX 里硬编码 "22"，
//   拆页后封面上的"共 N 页"就会和实际页数对不上（这里改成从 PAGES 反推）。
MACRO_CTX.PAGE_COUNT = String(PAGES.length);

// ★★ Round 7：页号改为**全工程唯一流水号**（1..N，按蓝图顺序）。
//   原先 pageIndex 是「按文档类型各自从 1 开始」，于是 380V / 220V / 24V / 水泵 /
//   PLC 总览 五张原理图全是「&EFS1/1」—— 页标识不唯一，导致：
//     · 中断点的跨页关联参考一律显示成 "/1.x"，与"指回本页"完全无从区分
//       （用户报障："中断点的关联参考不正确"）；
//     · 图框标题栏「第 1 页 / 共 N 页」必须与全局页号及动态总页数一致。
//   改成全局流水号后页标识唯一、标题栏自洽、跨页参考 /9.0 真正指向别的页。
//   （与 UI「给页编号」对话框的「模式 B：全局流水号」一致。）
PAGES.forEach(function (p, i) { p.pageIndex = i + 1; });

// ══════════════════════════════════════════════════════════════════════════
//  母线 / 分支生成器（避免手抄坐标出错）
// ══════════════════════════════════════════════════════════════════════════

/**
 * 母线串联（只产出导线）：from → tn1.1 → tn1.2 → tn2.1 → ... → tnN.2 → to
 *   tapIds  = 已存在的 T 节点 id —— **由分支生成器创建**，母线与分支共用同一个节点，保证电气连通
 *   jumpers = 可选，与 tapIds 对齐；在对应 T 节点之前串入「导线跨接」的 H1→H2
 *             （L 分支竖线跨越 N 母线时，母线在该处被跨接符号打断，语义 = 相交不相连）
 */
function busEdges(fromId, fromPort, toId, toPort, tapIds, wirePrefix, jumpers) {
    const out = [];
    let prev = { id: fromId, port: fromPort };
    let n = 0;
    tapIds.forEach((tid, i) => {
        const jid = jumpers && jumpers[i];
        if (jid) {
            out.push(w(prev.id, prev.port, jid, "H1", `${wirePrefix}-${++n}`, "auto"));
            prev = { id: jid, port: "H2" };
        }
        out.push(w(prev.id, prev.port, tid, "1", `${wirePrefix}-${++n}`, "auto"));
        prev = { id: tid, port: "2" };
    });
    out.push(w(prev.id, prev.port, toId, toPort, `${wirePrefix}-${++n}`, "auto"));
    return out;
}

/**
 * 中断点「竖直向下」标准件（Round 5 需求 4：中断点方向必须在顶部垂直向下）。
 *
 *   母线在 y=BY 水平到达 x=X → 拐角（bottomLeft：右口进 / 下口出）→ 竖直下行 → 中断点 in。
 *   中断点一律 dir=bottom：顶点朝下、直线 x=10 竖直贯穿，in 在上、out 在下，
 *   与 24V / 220V 页已有的画法一致（"在顶部、垂直向下"）。
 *
 *   返回 [拐角节点, 中断点节点, 母线导线, 下行导线] ——
 *   toPageSpec 会按「是否含 from」自动分流到 nodes / edges。
 */
function ipDrop(idc, idip, X, BY, label, fromId, fromPort, wireNum) {
    return [
        n(idc, "Corner", X, BY - 10, "拐角", null, { dir: "bottomLeft" }),
        // ★ 同 ipFeed：中断点端口轴线 x+5 必须与拐角 2 号端口 x+10 重合
        n(idip, "InterruptionPoint", X + 5, BY + 30, label, null, { dir: "bottom" }),
        w(fromId, fromPort, idc, "1", wireNum, "auto"),
        w(idc, "2", idip, "in", wireNum + "-d", "auto"),
    ];
}

/**
 * 中断点「竖直向下」进线标准件（与 ipDrop 配对，用于"电源从本页顶部进来"的画法）。
 *
 *   中断点（dir=bottom，在顶部，顶点朝下）→ 竖直下行 → 拐角（topLeft：上口进 / 右口出）
 *   → 水平母线（接到 toId.toPort）。
 *
 *   返回 [拐角节点, 中断点节点, 下行导线, 母线导线]。
 */
function ipFeed(idc, idip, X, BY, label, toId, toPort, wireNum) {
    return [
        n(idc, "Corner", X, BY - 10, "拐角", null, { dir: "topLeft" }),
        // ★ 端口轴线对齐：中断点 dir=bottom 的 out 端口在 (x+5, y+7.5)，
        //   拐角 topLeft 的 1 号端口在 (x+10, y+0)。两者 x 必须重合，
        //   否则自动布线会先横后竖 → "中断点方向与导线走向不符"。
        n(idip, "InterruptionPoint", X + 5, BY - 60, label, null, { dir: "bottom" }),
        w(idip, "out", idc, "1", wireNum, "auto"),
        w(idc, "2", toId, toPort, wireNum + "-b", "auto"),
    ];
}

/**
 * 中断点「水平进线」标准件（与 ipFeed 对应，用于"电源自左端水平进入母线"的画法）。
 *
 *   中断点（dir=right，落在母线左端、顶点朝右）→ out 水平直达 toId.toPort。
 *
 *   ★ 用户 Round 7：中断点必须与导线**共线**。旧版用 ipFeed 把进线中断点摆在母线上方
 *     的竖直短线上、紧跟一个拐角折向水平母线 —— 于是中断点相对"母线"这一整根导线
 *     成了垂直的一小截，与 380V 页（中断点在水平母线端头、方向与母线一致）画法不一致。
 *     改成水平进线后：中断点 / 导线 / 母线三者共线，且省掉一个拐角。
 *
 *   返回 [中断点节点, 水平导线]。
 */
function ipFeedH(idip, X, Y, label, toId, toPort, wireNum) {
    return [
        // dir=right 的 out 端口在 (x+7.5, y+5) → 节点 y 取 Y-5，出线正好落在 Y 轴线上
        n(idip, "InterruptionPoint", X, Y - 5, label, null, { dir: "right" }),
        w(idip, "out", toId, toPort, wireNum, "auto"),
    ];
}

/**
 * 中断点「竖直向下」进线标准件（无需拐角，用显式折点锁定走线）。
 *
 *   中断点（dir=bottom，在顶部，顶点朝下）→ out 竖直下行到 y=BY → 水平行至 toId.toPort。
 *   与 ipDrop（出线）配对。整根线是「先竖后横」的锁定折线：
 *   · 贴中断点的那一段必定垂直 → 满足"方向 ↔ 走向一致"；
 *   · 路径可预期、可回归，不依赖 manhattan 避障。
 */
function ipIn(idip, IPX, IPY, label, BY, toId, toPort, wireNum) {
    return [
        n(idip, "InterruptionPoint", IPX, IPY, label, null, { dir: "bottom" }),
        // ★ 第一折点必须落在端口轴线上（IPX+5）→ 贴中断点的那段是纯竖直
        w(idip, "out", toId, toPort, wireNum, [[IPX + 5, BY]]),
    ];
}

/**
 * 220V 分支（一列一个支路）：
 *   母线 T 节点(L/N) → [导线跨接] → 双极断路器 → 双端子 → 双中断点
 *   L 分支竖线在 y=140 跨越 N 母线，跨接符号本体落在 (x-20,120)：
 *     V1(x,120)/V2(x,160) 走 L 竖线，H1(x-20,140)/H2(x+20,140) 串入 N 母线
 *
 *   ★ Round 6 规则④：最后一列（isLast=true）两条母线的**末端改用拐角收口** ——
 *     T 节点的贯通端口 1/2 必须两端都接线，母线走到底不能再挂一个"只接一端"的
 *     T 节点。拐角 leftBottom（Round 6 新增方向）的几何是 port1(左) → port2(下)，
 *     把它放在 (x-10,90)/(x+30,130) 时 port1 正好落在母线直线 y=100/140 上
 *     （来线自左端正好接在折臂起点，无重叠、无"过头"尾巴），
 *     而 port2 落在 (x,110)/(x+40,150) —— 直接接本列分支，母线"折向下"自然收口。
 */
function make220Branch(k, x, func, isLast) {
    return [
        isLast
            ? n(`u_cl${k}`, "Corner", x - 10, 90, "拐角", null, { dir: "leftBottom" })
            : n(`u_tn_l${k}`, "TNode", x - 10, 90, "T", null, { dir: "bottom" }),
        isLast
            ? n(`u_cn${k}`, "Corner", x + 30, 130, "拐角", null, { dir: "leftBottom" })
            : n(`u_tn_n${k}`, "TNode", x + 30, 130, "T", null, { dir: "bottom" }),
        n(`u_wj${k}`, "Wire_Jumper", x - 20, 120, "跨接"),
        n(`u_qf${k}`, "Breaker_2P", x - 20, 175, "QF2" + k, { 型号: "iC65N-C10", 额定电流: "10A" }),
        n(`u_xt_l${k}`, "Terminal", x - 10, 260, "1", { 端子排: `XT2${k}`, 功能: func }, { attrs: { stripTag: { text: `XT2${k}` } } }),
        n(`u_xt_n${k}`, "Terminal", x + 30, 260, "2", { 端子排: `XT2${k}`, 功能: func }, { attrs: { stripTag: { text: `XT2${k}` } } }),
        // ★ 中断点端口轴线 x+5 必须与端子 2 号端口 (x+10) 重合 → 出线纯竖直
        n(`u_ip_l${k}`, "InterruptionPoint", x - 5, 330, "L1", null, { dir: "bottom" }),
        n(`u_ip_n${k}`, "InterruptionPoint", x + 35, 330, "N", null, { dir: "bottom" }),
    ];
}
function branchEdges220(k, x, isLast) {
    return [
        isLast
            ? w(`u_cl${k}`, "2", `u_wj${k}`, "V1", `L-${k}`, "auto")
            : w(`u_tn_l${k}`, "3", `u_wj${k}`, "V1", `L-${k}`, "auto"),
        w(`u_wj${k}`, "V2", `u_qf${k}`, "1", `L-${k}a`, "auto"),
        isLast
            ? w(`u_cn${k}`, "2", `u_qf${k}`, "3", `N-${k}`, "auto")
            : w(`u_tn_n${k}`, "3", `u_qf${k}`, "3", `N-${k}`, "auto"),
        w(`u_qf${k}`, "2", `u_xt_l${k}`, "1", `L-${k}t`, "auto"),
        w(`u_qf${k}`, "4", `u_xt_n${k}`, "1", `N-${k}t`, "auto"),
        w(`u_xt_l${k}`, "2", `u_ip_l${k}`, "in", `L-${k}x`, "auto"),
        w(`u_xt_n${k}`, "2", `u_ip_n${k}`, "in", `N-${k}x`, "auto"),
    ];
}

/**
 * 24V 分支：+24V 走断路/端子/中断点，0V 走母线 T 节点/端子/中断点
 *
 *   ★ 纵向分层（同时满足两条硬规则）：
 *       规则① 同电位挂同一根母线（T 节点分接）；
 *       规则② **中断点 / 端子的方向必须和导线走向一致** ⇒ 本支路全部走竖直方向，
 *              所以中断点用 dir=bottom（顶点朝下，in 在上、out 在下）、端子用默认 vertical。
 *     纵向顺序（自上而下）：
 *       y=320 +24V 母线（T 节点）→ 345..405 单极断路器 → 425..445 端子 → 455..495 +24V 中断点
 *       y=520 0V 母线（T 节点）  → 545..565 端子 → 575..615 0V 中断点
 *     ★ +24V 中断点（含本体 40px 高）必须整体落在 0V 母线**之上**：
 *       一旦本体跨过 y=520，0V 母线就会从符号身上横穿过去（探针判"穿元件"）。
 */
function make24Branch(k, x) {
    return [
        n(`v_tn_p${k}`, "TNode", x - 10, 310, "T", null, { dir: "bottom" }),
        n(`v_qf${k}`, "Breaker_1P", x - 20, 345, "QF3" + k, { 型号: "iC65N-C6", 额定电流: "6A" }),
        n(`v_xt_p${k}`, "Terminal", x - 10, 425, "1", { 端子排: `XT3${k}`, 功能: "+24V" }, { attrs: { stripTag: { text: `XT3${k}` } } }),
        // ★ 中断点端口轴线 x+5 与端子 2 号端口 (x+10) 重合 → 出线纯竖直
        n(`v_ip_p${k}`, "InterruptionPoint", x - 5, 455, "+24V", null, { dir: "bottom" }),
        n(`v_tn_0${k}`, "TNode", x + 50, 510, "T", null, { dir: "bottom" }),
        n(`v_xt_0${k}`, "Terminal", x + 50, 545, "2", { 端子排: `XT3${k}`, 功能: "0V" }, { attrs: { stripTag: { text: `XT3${k}` } } }),
        n(`v_ip_0${k}`, "InterruptionPoint", x + 55, 575, "0V", null, { dir: "bottom" }),
    ];
}
function branchEdges24(k, x) {
    return [
        w(`v_tn_p${k}`, "3", `v_qf${k}`, "1", `P24-${k}`, "auto"),
        w(`v_qf${k}`, "2", `v_xt_p${k}`, "1", `P24-${k}t`, "auto"),
        w(`v_xt_p${k}`, "2", `v_ip_p${k}`, "in", `P24-${k}x`, "auto"),
        w(`v_tn_0${k}`, "3", `v_xt_0${k}`, "1", `N24-${k}`, "auto"),
        w(`v_xt_0${k}`, "2", `v_ip_0${k}`, "in", `N24-${k}x`, "auto"),
    ];
}

// ══════════════════════════════════════════════════════════════════════════
//  注入到页面的构建器
// ══════════════════════════════════════════════════════════════════════════

// 逐页体检器：真渲染 + 结构断言

// ══════════════════════════════════════════════════════════════════════════


/**
 * 关联参考回写（Node 侧）：与 js/16.crossref.js 的 buildIndex 同构。
 *   index = { [pageId]: { [cellId]: { kind, ref } } }
 *
 * ★ Round 10（R10-1）：与 16.crossref.js 的 writeRefAligned 同构 ——
 *   右侧边缘的中断点（x≈980）若把长参考往右铺，会越过图框内框右边界 1030
 *   （L1 那条 9 个 token 的参考能写到 x≈1080，压住标题栏）。这里同样按
 *   "右侧余量不足就翻到符号左侧"处理，且与前端逻辑逐字一致，避免两处漂移。
 */

/**
 * ★ R1 报表引擎桥接：把「第一遍真渲染得到的逐页 cell 集」交给 report-engine，
 *   产出 { perPage: { [pageId]: { tables, macros, formAttrs } }, stats }。
 *   · symbolNames 取自前端 11.shortcuts.js 的 window.__symbolNameFallback
 *     （与 WPF ElectricalCatalog 同源的中文名表），用于「部件汇总表」的描述列。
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
            higher: p.higher || "GP", location: p.location || "GPDB",
            docType: p.docType || "EFS1", pageIndex: p.pageIndex || 1,
            pageDesc: p.pageDesc || "", form: p.tableForm || "",
            cells,
        };
    });

    return buildReport(reportPages, {
        macros: MACRO_CTX,
        structureManager: defaultStructureManager(),
        symbolNames,
    });
}

async function main() {
    if (!existsSync(INDEX_HTML)) { console.error("找不到 " + INDEX_HTML); process.exit(2); }

    const browser = findBrowser();
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "demo-build-" + Date.now());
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
        console.log(`前端就绪：SYMBOL_DEFS ${symbolCount} 项，关联参考引擎 ${hasXref ? "已加载" : "缺失 ✗"}`);

        await ev(INJECT_BUILDER);
        await ev(INJECT_AUDIT);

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

        // ── --diag：逐页真渲染 + 全量结构断言（不出产物）────────────────
        if (DIAG) {
            // 第一遍：按蓝图逐页生成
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
                for (const b of built) {
                    const r = report.perPage[b.p.id];
                    if (!r || !b.res || !b.res.ok) continue;
                    b.p.__reportTables = r.tables || null;
                    b.p.__reportMacros = r.macros || null;
                    if (r.formAttrs) b.p.formAttrs = Object.assign({}, b.p.formAttrs, r.formAttrs);
                    b.res = await ev(`window.__demoBuildPage(${JSON.stringify(toPageSpec(b.p, { author: AUTHOR, company: COMPANY, created: CREATED, projectNo: MACRO_CTX.PROJECT_NO, pageCount: PAGES.length, macros: MACRO_CTX }))})`);
                }
            } catch (e) { console.error("报表引擎失败: " + (e && e.message || e)); process.exitCode = 5; }

            // 第二遍：逐页审计（此时表格页已带真实报表行）
            let bad = 0, totalNodes = 0, totalEdges = 0;
            for (const { p, res } of built) {
                const genErr = (res && res.errors) || [];
                if (!res || !res.ok) { bad++; console.error(`✗ ${String(p.title).padEnd(26, " ")} 生成失败: ${genErr.join("; ")}`); continue; }
                const audit = await ev(`window.__demoAuditPage(${JSON.stringify(res.json)})`);
                totalNodes += audit.nodes; totalEdges += audit.edges;
                const all = genErr.concat(audit.errors);
                const flag = all.length === 0 ? "✓" : "✗";
                if (all.length) bad++;
                console.log(`${flag} ${String(p.title).padEnd(26, " ")} nodes=${String(audit.nodes).padStart(3)} edges=${String(audit.edges).padStart(3)} 越界:${audit.outside} 压标题栏:${audit.titleBlockHit} 孤儿边:${audit.dangling} ${all.slice(0, 4).join("; ")}`);
            }
            console.log(`\n--diag：${PAGES.length} 页 / ${totalNodes} 节点 / ${totalEdges} 连线，异常 ${bad} 页（未写产物）。`);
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
                const flag = (audit.errors.length === 0) ? "✓" : "✗";
                if (audit.errors.length) bad++;
                console.log(`${flag} ${String(page.Title).padEnd(26, " ")} nodes=${String(audit.nodes).padStart(2)} edges=${String(audit.edges).padStart(2)} 越界:${audit.outside} 压标题栏:${audit.titleBlockHit} 孤儿边:${audit.dangling} ${audit.errors.slice(0, 3).join("; ")}`);
                const shot = await cdp.send("Page.captureScreenshot", { format: "png" }, sessionId);
                writeFileSync(resolve(SHOT_DIR, `demo-${page.Id.replace(/^demo-/, "")}.png`), Buffer.from(shot.data, "base64"));
            }
            console.log(`\n预览出图 → ${SHOT_DIR}/demo-*.png ；异常页 ${bad} 个`);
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
                higher: p.higher || "GP",
                location: p.location || "GPDB",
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
            Id: "demoproject00000000000000000001",
            ProjectName: "演示项目（内置）",
            ProjectFilePath: null,
            Pages: outPages,
            StructureManager: defaultStructureManager(),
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
        console.log(`\n演示项目：${outPages.length} 页，${failed} 页失败 → ${OUT_FILE} (${kb} KB)`);
        if (failed) process.exitCode = 1;
    } finally {
        try { ws && ws.close(); } catch { /* ignore */ }
        try { child.kill(); } catch { /* ignore */ }
        // ★ 必须回收 Chrome 临时 profile：headless Chrome 的 --user-data-dir 每次约 57MB，
        //   本脚本会被反复跑（build / --diag / --preview），不删就会把系统盘塞满
        //   （实测累积 40+ 个 → C 盘 0 字节可用，连 shell 都写不了临时文件）。
        for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
    }
}



main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
