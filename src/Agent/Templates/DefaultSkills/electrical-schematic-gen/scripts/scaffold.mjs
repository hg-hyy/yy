#!/usr/bin/env node
// ============================================================
// 生成新的电气原理图 build 脚本骨架
//
//   策略：以 skill 自带蓝本 runtime/blueprint.mjs（15 页电机正反转，
//   已全量验证）为底本，做**外科手术式替换** —— 只换工程名/项目号/产物名/
//   蓝图页，其余（CDP 客户端、铁律注入、报表回填、关联参考、三道验证）
//   原样保留 ⇒ 生成的脚本天生就是验证过的实现。
//
//   ★ 自包含：蓝本 / 报表引擎 / 注入器 / 前端渲染页全部在 skill 的 runtime/ 下，
//     不依赖 TestStudio 仓库，任意机器拷贝即用。
//
//   用法：
//     node scaffold.mjs <输出.mjs> [--name "项目名"] [--no "PRJ-2026-001"]
//                                 [--author "演示工程师"] [--out <产物目录>]
//   例：
//     node scaffold.mjs build-star-delta.mjs --name "星三角启动演示（内置）" --no "SD-2026-001"
//
//   生成后：填 PAGES → node scripts/check-coords.mjs <输出.mjs>
//           → node <输出.mjs> --diag → node <输出.mjs>
// ============================================================
import { readFileSync, writeFileSync, existsSync, mkdirSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

// ★ 自包含运行时：蓝本与全部共享资产都在 skill 的 runtime/ 目录（2026-10-23 固化）
const HERE = dirname(fileURLToPath(import.meta.url));
const RUNTIME = resolve(HERE, "..", "runtime");
const BLUEPRINT = resolve(RUNTIME, "blueprint.mjs");
const REPORT_ENGINE = resolve(RUNTIME, "report-engine.mjs");
const PAGE_BUILDER_INJECT = resolve(RUNTIME, "page-builder-inject.js");
const ELECTRICAL_DIR = resolve(RUNTIME, "Electrical");

const argv = process.argv.slice(2);
const outArg = argv.find((a) => !a.startsWith("--"));
const opt = (k, d) => { const i = argv.indexOf("--" + k); return i >= 0 && argv[i + 1] ? argv[i + 1] : d; };
const NAME = opt("name", "电气演示工程（内置）");
const NO = opt("no", "PRJ-2026-001");
const AUTHOR = opt("author", "演示工程师");
const OUT = outArg ? resolve(outArg) : resolve(process.cwd(), "build-demo.mjs");
// 产物目录：--out 指定 > cwd/out（build 脚本会 mkdir -p）
const OUT_DIR = resolve(opt("out", resolve(process.cwd(), "out")));
const SLUG = (NAME.match(/[一-龥A-Za-z0-9]+/g) || ["demo"]).join("");

for (const [p, label] of [[BLUEPRINT, "蓝本 blueprint.mjs"], [REPORT_ENGINE, "报表引擎 report-engine.mjs"],
    [PAGE_BUILDER_INJECT, "共享注入器 page-builder-inject.js"], [ELECTRICAL_DIR, "前端渲染页 Electrical/"]]) {
    if (!existsSync(p)) { console.error(`skill runtime 不完整，找不到${label}：${p}\n  请确认整个 skill 目录（含 runtime/）被完整拷贝。`); process.exit(2); }
}
if (existsSync(OUT)) { console.error("已存在 " + OUT + "，先改名或删除"); process.exit(2); }
mkdirSync(OUT_DIR, { recursive: true });

let src = readFileSync(BLUEPRINT, "utf8");
// ★ 行尾归一（2026-10-18 实测踩坑）：仓库存 LF，但 Windows 检出（core.autocrlf=true）
//   是 CRLF，本脚本所有锚点都写 "\n" → 对 CRLF 永远匹配不上（报"蓝本缺少锚点"）。
//   先归一再打补丁，生成的脚本统一 LF。
src = src.replace(/\r\n/g, "\n");
const patch = (anchor, repl, label) => {
    const i = src.indexOf(anchor);
    if (i < 0) { console.error("蓝本缺少锚点：" + label); process.exit(2); }
    src = src.slice(0, i) + repl + src.slice(i + anchor.length);
};
const patchBlock = (startAnchor, endAnchor, repl, label) => {
    const i = src.indexOf(startAnchor);
    if (i < 0) { console.error("蓝本缺少锚点：" + label); process.exit(2); }
    const j = src.indexOf(endAnchor, i);
    if (j < 0) { console.error("蓝本缺少结束锚点：" + label); process.exit(2); }
    src = src.slice(0, i) + repl + src.slice(j + endAnchor.length);
};

// 1) 头部注释
patchBlock("// ============================================================\n// 内置演示工程",
    "\n// ============================================================",
    `// ============================================================
// 电气原理图工程生成器：${NAME}
//
//   由 skills/electrical-schematic-gen 的 scaffold.mjs 从 skill 自带蓝本
//   runtime/blueprint.mjs 生成（CDP/铁律/报表/关联参考原样保留）。
//   全部依赖都在 skill 的 runtime/ 目录，不依赖 TestStudio 仓库。
//
//   ★ 只填 PAGES 蓝图；坐标设计三份真源（skill 的 references/）：
//       references/symbol-ports.md    符号端口坐标
//       references/wire-iron-rules.md 合规画法模式（母排/分支/下绕/换相/跨接）
//       references/page-layout.md     版面几何与零交叉纪律
//   ★ 每条边两端端口必须同 x 或同 y（≤0.75）—— 导线铁律①。
//   ★ 流程：填 PAGES → node scripts/check-coords.mjs <本文件>
//           → node <本文件> --diag → node <本文件> [--preview]
// ============================================================`,
    "头部注释");

// 2) 导入与目录：改成指向 skill runtime 的绝对路径（脚本可放任何地方运行）
const fileUrl = (p) => "file:///" + p.replace(/\\/g, "/").replace(/^\/+/, "");
patch(`from "./report-engine.mjs"`, `from "${fileUrl(REPORT_ENGINE)}"`, "import report-engine");
patch(`from "./page-builder-inject.js"`, `from "${fileUrl(PAGE_BUILDER_INJECT)}"`, "import page-builder-inject");
patch(`const ELECTRICAL_DIR = resolve(__dirname, "Electrical");`,
    `const ELECTRICAL_DIR = ${JSON.stringify(ELECTRICAL_DIR)};`, "ELECTRICAL_DIR");
patch(`const OUT_DIR = resolve(process.env.SKILL_OUT_DIR || process.cwd(), "out");`,
    `const OUT_DIR = ${JSON.stringify(OUT_DIR)};`, "OUT_DIR");

// 3) 产物 / 出图路径
patch(`const OUT_FILE = resolve(OUT_DIR, "DemoProjectReversing.elecproj");`,
    `const OUT_FILE = resolve(OUT_DIR, "${SLUG}.elecproj");`, "OUT_FILE");
patch(`const PAGE_DUMP = resolve(OUT_DIR, "DemoProjectReversing.pages.json");`,
    `const PAGE_DUMP = resolve(OUT_DIR, "${SLUG}.pages.json");`, "PAGE_DUMP");

// 4) 工程常量（作者 / 公司 / 日期 / 宏上下文）
patch(`const AUTHOR = "演示工程师";`, `const AUTHOR = "${AUTHOR}";`, "AUTHOR");
patchBlock("const MACRO_CTX = {", "};",
    `const MACRO_CTX = {
    PROJECT_NAME: "${NAME}",
    PROJECT_NO: "${NO}",
    PROJECT_DESC: "${NAME}",
    PROJECT_TYPE: "电气设计演示",
    COMPANY: "南京富岛信息工程有限公司",
    MANUFACTURER: "南京富岛信息工程有限公司",
    AUTHOR: "${AUTHOR}",
    PROJECT_MANAGER: "${AUTHOR}",
    INSTALL_SITE: "=MC+MCB 电机控制柜",
    SOURCE_ABBR: "DEMO",
    DATE_CREATE: "2026/10/18",
    DATE_EDIT: "2026/10/18",
    DATE_TODAY: "2026/10/18",
    PAGE_COUNT: "0",   // ★ 由 PAGES.length 反推，不要手改
};`, "MACRO_CTX");

// 5) 蓝图：换成「6 张报表页 + 注释掉的原理图/布置/拓扑模板」
patchBlock("const PAGES = [", "\n];",
    `const PAGES = [
    // ═══════════ 图纸集合（报表页：行数据由报表引擎自动算） ═══════════════
    {
        id: "new-cover", title: "项目封面", docType: "Cover", pageIndex: 1,
        higher: "MC", location: "MCB",
        pageType: "封面", pageDesc: "工程封面扉页", sheetKind: "schematic",
        tableForm: "Table_Cover", nodes: [], edges: [],
    },
    {
        id: "new-toc", title: "图纸目录", docType: "Contents", pageIndex: 2,
        higher: "MC", location: "MCB",
        pageType: "目录", pageDesc: "图纸目录与工程清单", sheetKind: "schematic",
        tableForm: "Table_DrawingDirectory", nodes: [], edges: [],
    },
    {
        id: "new-bom", title: "部件汇总表", docType: "BOM", pageIndex: 3,
        higher: "MC", location: "MCB",
        pageType: "报表", pageDesc: "部件汇总表（采购 BOM）", sheetKind: "schematic",
        tableForm: "Table_PartSummary", nodes: [], edges: [],
    },
    // ★ 器件型号 >23 类时报表引擎自动续页 → 取消注释再加一张：
    // {
    //     id: "new-bom2", title: "部件汇总表（续）", docType: "BOM", pageIndex: 4,
    //     higher: "MC", location: "MCB", pageType: "报表", sheetKind: "schematic",
    //     tableForm: "Table_PartSummary", nodes: [], edges: [],
    // },
    {
        id: "new-mat", title: "材料规格表", docType: "BOM", pageIndex: 4,
        higher: "MC", location: "MCB",
        pageType: "报表", pageDesc: "材料规格清单", sheetKind: "schematic",
        tableForm: "Table_MaterialSpec", nodes: [], edges: [],
    },
    {
        id: "new-cables", title: "电缆总览", docType: "Cables", pageIndex: 5,
        higher: "MC", location: "MCB",
        pageType: "报表", pageDesc: "电缆总览表", sheetKind: "schematic",
        tableForm: "Table_CableOverview", nodes: [], edges: [],
    },
    {
        id: "new-cablediag", title: "电缆图表", docType: "Cables", pageIndex: 6,
        higher: "MC", location: "MCB",
        pageType: "报表", pageDesc: "电缆接线图表", sheetKind: "schematic",
        tableForm: "Table_CableDiagram", nodes: [], edges: [],
    },

    // ═══════════ 原理图页模板（复制这段改；端口查 references/symbol-ports.md） ══
    // {
    //     id: "new-power", title: "380V 主电源进线与分配", docType: "EFS1",
    //     higher: "GP", location: "GPDB", pageIndex: 7,
    //     pageType: "多线原理图 (交互式)", pageDesc: "三相五线进线、电位定义点接入与分配",
    //     sheetKind: "schematic",
    //     frame: { title: "380V 主电源进线与分配", description: "三相五线制 / 分配", docNo: "${NO}-01" },
    //     nodes: [
    //         // 电位定义点（全工程唯一定义源）：端口在圆心 (x+10, y+15)
    //         PDP("p_pdp_l1", 280, 100, "L1", "AC380V", "25mm²", "YE"),
    //         // 断路器 120×60：顶 1/3/5@(x+20/60/100) 底 2/4/6 —— 与 PDP 口逐列对齐
    //         n("p_qf", "Breaker_3P", 270, 190, "QF1", { 型号: "NSX100F", 额定电流: "100A" }),
    //         // 拐角转向（topLeft：上口进 / 右口出），要刷导线蓝（n() 已自动刷）
    //         n("p_c_l1", "Corner", 280, 270, "拐角", null, { dir: "topLeft" }),
    //         // ★ L1 母线中段 T 节点：分一路控制火线 —— 中断点必须成对！
    //         //       单只中断点会被审图探针判"未成对"（2026-10-18 实测）。
    //         //       T 与拐角同 y ⇒ 贯通口 1/2 落在母线(y+10)；3 号口(下)在 (x+10, y+20)
    //         n("p_t_l1c", "TNode", 760, 270, "T", null, { dir: "bottom" }),
    //         // 出线中断点：dir=right 与水平母线同向；in@(x, y+5) ⇒ y = 母线高 − 5
    //         n("p_ip_l1", "InterruptionPoint", 980, 275, "L1", null, { dir: "right" }),
    //         // 控制火线中断点：dir=bottom 与竖线同向；in 在顶心 (x+5, y) ⇒ x = T.x + 10 − 5
    //         n("p_ip_c_l1", "InterruptionPoint", 765, 335, "L1", null, { dir: "bottom" }),
    //     ],
    //     edges: [
    //         w("p_pdp_l1", "1", "p_qf", "1", "L1", "auto"),       // 同轴直落
    //         w("p_qf", "2", "p_c_l1", "1", "L1-a", "auto"),
    //         w("p_c_l1", "2", "p_t_l1c", "1", "L1-b", "auto"),
    //         w("p_t_l1c", "2", "p_ip_l1", "in", "L1-c", "auto"),
    //         w("p_t_l1c", "3", "p_ip_c_l1", "in", "L1-C", "auto"),
    //     ],
    // },

    // ═══════════ 安装板 / 系统拓扑模板 ═════════════════════════════════════
    // {
    //     id: "new-install", title: "控制柜安装板布置", docType: "Plate",
    //     higher: "MC", location: "MCB", pageIndex: 10,
    //     pageType: "安装板布局", pageDesc: "柜内器件物理布置图", sheetKind: "graphic",
    //     frame: { title: "控制柜安装板布置", description: "2D 安装板布局", docNo: "${NO}-PL1" },
    //     nodes: [
    //         n("bp1", "Panel_Backplate", 70, 70, "柜内安装底板", null, { width: 920, height: 540 }),
    //         n("cd1", "Panel_CableDuct", 180, 95, "线槽"),
    //         n("dr1", "Panel_DinRail", 180, 185, "导轨"),
    //         // 器件竖直中心骑跨导轨中心线：y = railY + 17.5 − 器件高/2
    //         n("g_km1", "Graph_KM_Contactor", 425, 160, "KM1", { 型号: "LC1D25" }),
    //     ],
    //     edges: [],
    // },
    // {
    //     id: "new-topo", title: "系统电缆连接图", docType: "Topology",
    //     higher: "MC", location: "FIELD", pageIndex: 15,
    //     pageType: "系统图", pageDesc: "全系统电缆拓扑", sheetKind: "system",
    //     frame: { title: "系统电缆连接图", description: "系统拓扑 / 电缆连接", docNo: "${NO}-SYS" },
    //     nodes: [
    //         n("s_gpdb", "Sys_Cabinet", 60, 110, "总配电箱 +GPDB"),
    //         n("s_cab", "Sys_Cabinet", 400, 110, "电机控制柜 +MCB"),
    //         n("s_m1", "Sys_Ex_Fan_Motor", 460, 330, "M1 电机 2.2kW", { 型号: "Y2-100L1-4", 功率: "2.2kW" }),
    //     ],
    //     edges: [
    //         // 箱间电缆：左口 C8(280,148) → 右口 C7(400,148)（等高直线）
    //         // ★ spec/usage 必填（铁律5）：系统图每根电缆都要有标识，规格取预设清单写法
    //         w("s_gpdb", "C8", "s_cab", "C7", "-W0", "auto", null,
    //           "5*10mm² (AC380V主电源)", "主电源进线"),
    //         // 现场电缆：控制柜底口 C3(490,186) → 电机顶口 cableIn(490,330)
    //         // 端口不对齐时写显式拐点走 Z 形（系统图允许正交弯折，铁律6）：
    //         //   w("s_cab", "C3", "s_m1", "cableIn", "-W1", [[490,258],[590,258]], null,
    //         //     "5*2.5mm² (电机动力)", "现场电机动力"),
    //         w("s_cab", "C3", "s_m1", "cableIn", "-W1", "auto", null,
    //           "5*2.5mm² (电机动力)", "现场电机动力"),
    //     ],
    // },
];`, "PAGES");

// 6) 工程头（Id / 项目名）
patch(`Id: "demoprojectrev0000000000000002",`, `Id: "demoprojectnew00000000000000001",`, "工程 Id");
patch(`ProjectName: "电机正反转演示（内置）",`, `ProjectName: "${NAME}",`, "工程名");

writeFileSync(OUT, src, "utf8");
console.log("✓ 已生成骨架：" + OUT);
console.log(`  项目名 ${NAME} / 项目号 ${NO} / 作者 ${AUTHOR}`);
console.log(`  产物目录 ${OUT_DIR}（.elecproj + 截图）`);
console.log("下一步：填 PAGES 蓝图 → node scripts/check-coords.mjs " + OUT + " → node " + OUT + " --diag → node " + OUT);
