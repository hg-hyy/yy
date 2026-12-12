# 生成/验证全链路手册

## 0. 目录坐标（全部在 skill 内，自包含，2026-10-23 起不依赖 TestStudio 仓库）

| 东西 | 路径（相对 skill 根） |
|---|---|
| 前端源码（真渲染目标） | `runtime/Electrical/index.html` |
| 符号库 | 同目录 `js/2.symboldef.js`（原理图符号）+ `3.graphdef.js`（布置页）+ `13.systemdef.js`（系统图） |
| 共享注入器 | `runtime/page-builder-inject.js` |
| 报表引擎 | `runtime/report-engine.mjs` |
| 审图探针 | `runtime/probe-wire-clearance.mjs` |
| 契约套件 | `runtime/verify-contract.js` |
| 离线符号表导出 | `runtime/dump-symbols.mjs` |
| **蓝本（照抄）** | `runtime/blueprint.mjs`（15 页电机正反转，scaffold 的底本，可直接跑） |
| 产物目录 | `<cwd 或 --out 指定>/out/*.elecproj` |

## 1. 生成脚本结构（= 蓝本结构，五段）
```js
import { buildReport } from "./report-engine.mjs";
import { INJECT_BUILDER, INJECT_AUDIT, INJECT_ALIASES, toPageSpec,
         applyCrossRefsToPageJson, TABLE_FORM_FILES } from "./page-builder-inject.js";
```
1. **常量**：AUTHOR/COMPANY/CREATED、MACRO_CTX（PROJECT_NAME/PROJECT_NO/INSTALL_SITE/DATE_*/PAGE_COUNT）
2. **helper**：`n(id,type,x,y,label,attributes,extra)`（Corner 自动刷导线蓝）、
   `w(from,fromPort,to,toPort,wireNumber,vertices,potential,spec,usage)`、`PDP()`、`XT()`、`railCenterY()`
   # w() 第 8/9 参 spec/usage：系统图电缆标识必填（2026-10-18），见 references/wire-iron-rules.md 第 7 节
3. **PAGES 蓝图**：`{id,title,docType,higher,location,pageType,pageDesc,sheetKind,frame,nodes,edges,tableForm}`
4. **CDP main()**：起 headless Chrome → 等 `window.graph && window.SYMBOL_DEFS` →
   注入 INJECT_BUILDER/AUDIT/IRON → 逐页 `__demoBuildPage(spec)` →
   报表回填第二遍 → `computeProjectCrossRefs` 回写 → **铁律终检** → 写 .elecproj
5. **收尾**：删 Chrome 临时 profile（每次约 57MB，不删会塞满系统盘）

## 2. spec 页格式（`__demoBuildPage` 的输入）
```js
{
  id, title, pageDesc, pageIndex, sheetKind, frame, tableForm, formAttrs,
  nodes: [{ id, type, x, y, label, attributes, attrs, width, height, dir }],
  edges: [{ from, fromPort, to, toPort, wireNumber, vertices: "auto"|[[x,y]…], potential, spec, usage }]
  # spec/usage（2026-10-18）：系统电缆连接图每根电缆必填 —— 规格取预设清单写法
  # （`5*10mm² (AC380V主电源)`…）+ 用途；构建期走 setEdgeCableSpec 挂完整标识
  # `W<编号>: <规格> (<用途>)`。见 references/wire-iron-rules.md 第 7 节。
}
```
- `vertices:"auto"` = 同轴取中点（**本技能一律用它**）
- `dir` 只对 TNode/Corner/InterruptionPoint/Terminal 有意义（生成期 rotate 到目标方向）
- `attrs` 局部覆盖（如 `{cableLine:{x2:360}}` 拉伸电缆定义线蓝线）
- `toPageSpec(p, ctx)` 会把 nodes/edges 按"有没有 from"自动分流

## 3. 产物 schema（.elecproj）
```jsonc
{
  "Id": "demoprojectrev0000000000000002",     // 固定 Id（播种/快照恢复靠它）
  "ProjectName": "电机正反转演示（内置）",
  "Pages": [{ "Id","Title","FilePath","PageName","SheetKind","JsonContent",
              "Metadata","IsDirty","IsSelected","HigherLevel","Location","DocType",
              "PageIndex","PageType","PageDescription","FrameName","Scale","GridSize",
              "Industry","TableFormName","TableFormFile" }],
  "StructureManager": { "HigherLevelFunctions":[…], "MountingLocations":[…], "DocumentTypes":[…] },
  "ProjectProperties": [], "IsExpanded": true, "IsClosed": false, "IsBuiltIn": true
}
```
- `JsonContent` = `exportDiagramSync()`（`graph.toJSON()`，过滤 junction-dot/ghost）
- 节点导出体：`{shape:"electrical-symbol", id, position, size, zIndex, data:{symbolType,label,attributes,…,portBase}, attrs, markup}`
- 边导出体：`{shape:"edge", id, source:{cell,port}, target:{cell,port}, vertices, router, connector, attrs, data:{wireNumber,manualRouting,potential?,cableSpec?,cableUsage?,isIndustrialCable?}}`
  （`cableSpec/cableUsage` 来自蓝图 `w(...,spec,usage)`；系统页加载时 `loadDiagram` 按它们水合出完整电缆标识）
- `data.portBase` = **端口真源**（Node 侧校验直接读）

## 4. 报表引擎（R1，自动回填 9 张表单）
```js
buildReport(reportPages, { macros: MACRO_CTX, structureManager, symbolNames })
```
- `reportPages = [{id,title,higher,location,docType,pageIndex,pageDesc,form,cells}]`
- 自动算：图纸目录 / 结构标识符总览 / 部件汇总表（按 `型号` 或 `订货编号` 分组，
  **同型号合并计数**；>23 行自动续页 → 蓝图要放第二张 Table_PartSummary 页）/
  电缆总览 + 图表（Cable_Definition_Line 与导线求交，芯数=交点数，
  自动改规格 `Nx截面`）/ 端子排总览 + 端子图表 / 封面宏
- `symbolNames` 取自 `window.__symbolNameFallback`（中文名）
- BOM 跳过：TextNote / A3 / Panel_* / Corner / TNode / InterruptionPoint /
  Wire_Jumper / Cable_Marker / PDP / Cable_Definition_Line / Table_* / Sys_* / Graph_*
- **器件型号要合并的给同型号**：KM 主触点+线圈都写 `LC1D25` → BOM 合并成 1 行 n=4

## 5. 关联参考（跨页 ref / 器件 xref）
- `computeProjectCrossRefs(pagesJson)` → `{ok, count, pages:{pageId:{cellId:{kind,ref}}}}`
- 中断点按**电位名**（`attributes.电位` → `attributes.电位名称` → `attrs.label.text`）跨页分组
- 器件按**位号**（data.label）分组；`EPLAN_XREF_DEVICE_TYPES` 收录
  KM_Contactor_Coil/Main/Aux_LADN02/LADN11、FR_ThermalRelay/FR_Contact_NC、KA_*、KT_*
- 回写：`applyCrossRefsToPageJson(json, refs)`（中断点→`ref`，器件→`xref`；
  右侧空间不足自动翻左，防压图框）

## 6. 验证三道关卡（顺序固定）
| # | 关卡 | 命令 | 抓什么 |
|---|---|---|---|
| 1 | 静态同轴 | `node scripts/check-coords.mjs <build.mjs>` | 蓝图坐标错（端口列算错） |
| 2 | 构建期铁律 | `node <build.mjs> --diag` 再正式跑 | 符号白名单/越界/压标题栏/孤儿边/铁律/报表 |
| 3 | 审图探针 | `PROJ_PATH=<产物> node <skill>/runtime/probe-wire-clearance.mjs` | 穿元件/自穿透/共线/方向/扇出≤2/PDP唯一/配色/短路/悬空端子/成对/末端收口 |

探针输出行释义：`导线 N 障碍物 N 透明 N 路由 {manhattan:N} 穿元件 0 自穿透 0 共线 0
方向 ✗0 扇出 ✗0 电位 ✗0 短路 ✗0 悬空端子 ✗0 成对 ✗0 末端 ✗0 交叉 N(允许)`
（"交叉"只提示不判失败：异电位交叉 = EPLAN 常规画法）

## 7. 排错手册
| 现象 | 定位 |
|---|---|
| `未定义符号: X` | 蓝本用了前端没有的符号；查 `references/symbol-ports.md` 或 `Object.keys(SYMBOL_DEFS)` |
| 铁律① dx/dy 都大 | `check-coords.mjs` 会指出是哪条边；九成是 IP/WJ/TNode 的偏移量算错 |
| 探针"穿元件" | 导线穿过非透明节点盒；透明表 = Corner/TNode/Wire_Jumper/Line_Splitter_*/Cable_Marker/Jumper_Marker_Arrow/Diagonal_Cross_Joint/Cable_Shielding + Cable_Definition_Line/PDP/Device_Connection_Point/Connection_Def_Point + 图框/背景板件 |
| 探针"自穿透" | 端头 20px 之后仍插进自己节点的盒（Ground_Busbar 铜条、母排本体） |
| 探针"共线" | 两根线同走向落同一直线且区间交叠 >1px；多半是漏了 WJ 打断 |
| 探针"方向不符" | IP/Terminal 轴向与贴口那段导线走向不一致（bottom↔垂直 / right↔水平） |
| 探针"末端未收口" | 母排末尾挂了只接一端的 T 节点；换 Corner(leftBottom) 或中断点 |
| 电位色不对 | 检查 PDP 属性四件套 / IP label / 导线 `potential` 声明 / passthrough 白名单 |
| 报表行数不对 | 器件型号没合并（BOM 行数 = 型号去重数）；电缆芯数 = 定义线穿过的导线数 |
| 生成后图元残缺 | 别手改 .elecproj；改蓝图重跑（loadDiagram 会按 selector 深合并 attrs，手改会被冲掉） |

## 8. 交付清单
1. `.elecproj`（默认在 `out/`；若要随 TestStudio 程序发布，再拷进产品 `src/ElectricalModule/Resources/` 并加 csproj EmbeddedResource）
2. 三张核心原理图截图（`--preview` 产物）
3. 验证结论（三道关卡全绿的摘要数字）
4. 若要内置：`DemoProjectService` 模板清单加一项（固定 Id/资源名/缓存名三件套）——产品化可选动作
