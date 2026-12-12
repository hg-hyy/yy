
# ⚡ NextGen Electrical Studio - 智能电气原理图设计与审查系统

> **下一代智能工业电气 CAD 设计平台**  
> 融合 **WPF 桌面生态**、**AntV X6 现代矢量图扑引擎** 与 **大语言模型（LLM）工业知识库**，提供从“CAD 资产逆向识别”、“AI 自然语言生成”、“电气容量校核”到“PLC 代码自动衍生”的全链路电气工程闭环。

---

## 一、 系统架构设计 (System Architecture)

系统采用 **“桌面原生宿主 (WPF) + 高性能矢量画布 (Chromium/WebView2) + 隔离式 CAD 驱动引擎 + LLM Agent 中枢”** 的现代化混合架构。

```
┌─────────────────────────────────────────────────────────────────────────────┐
│                       WPF Native Host (.NET 8 / C#)                         │
│   [Prism MVVM] · [EventAggregator] · [DialogService] · [LogService]         │
└───────┬───────────────────────────┬──────────────────────────┬──────────────┘
        │ Bidirectional RPC         │ Out-of-Process CLI/REST  │ System Prompt
        ▼                           ▼                          ▼
┌──────────────────┐    ┌─────────────────────────┐    ┌──────────────────────┐
│  WebView2 Canvas │    │   Open CAD Studio Core  │    │ LLM AI Agent Engine  │
│  · AntV X6 3.x   │    │   (Rust / Headless)     │    │ · Generation Agent   │
│  · Dagre Layout  │    │  · DWG / DXF Native I/O │    │ · Deep Audit Agent   │
│  · SVG Markup    │    │  · Osnap Point Picking  │    │ · Component Gen AI   │
│  · DOM Serializer│    │  · GPLv3 Isolation Pipe │    │ · Sizing Reasoning   │
└──────────────────┘    └─────────────────────────┘    └──────────────────────┘
```

### 1. 技术栈选型
* **宿主框架**：.NET 8 WPF (C#), Prism 框架 (MVVM, 模块化, 弹窗服务).
* **嵌入式渲染内核**：Microsoft WebView2 (Chromium).
* **前端画布引擎**：AntV X6 3.x (无依赖 UMD 模式), Dagre (有向图正交排版算法).
* **CAD 数据处理**：`netDxf` 原生解析 + `OpenCADStudio` (Rust 无头子进程驱动，严格规避 GPL 许可证传染).
* **AI 基础设施**：Semantic Kernel / 自研 Agent Factory 驱动的结构化工业 JSON 交互.

### 2. 前后端双向桥接机制 (Bridge Mechanism)
* **WPF → 前端**：通过 `CoreWebView2.ExecuteScriptAsync` 执行原生无序脚本调用，下发元器件库（`loadSymbolLibrary`）、执行批量删除（`deleteSelectedCells`）、触发图片/矢量导出（`exportDiagramToPng` / `exportDiagramToSvg`）。
* **前端 → WPF**：利用 `window.chrome.webview.postMessage` 抛出标准 JSON-RPC 消息包（如 `nodeSelected`, `diagramPngExported`, `danglingReport`），C# 端采用 `System.Text.Json` 的 `TryGetProperty` 安全解包，彻底根除跨进程崩溃隐患。

---

## 二、 核心功能与特性 (Features & Capabilities)

### 1. 专业级工业电气绘图工作区
* **GB/T 4728 标准符号库**：
  * 内置三相断路器 (`QF`)、交流接触器 (`KM`)、热过载继电器 (`FR`)、三相电动机 (`M`)、S7-1200 PLC 模块、24V 开关电源 (`PS`)、急停按钮 (`SB`)、信号指示灯 (`HL`)、熔断器 (`FU`) 等。
  * 精确支持 **40px / 10px 网格对齐**，确保多相主回路垂直连线 100% 绝对正交无折弯。
* **专业状态正交旋转 (Tab 键无感切换)**：
  * 继电器线圈、常开 (`NO`) / 常闭 (`NC`) 触点、指示灯、接线端子 (`XT`) 均支持正交 90° 旋转，**引线端子自动移位，文字标签永久保持水平阅读视角**，杜绝反字、倒字。
* **EPLAN 标准连接逻辑**：
  * **智能 T 型接线汇合点**：3 根导线相交自动打实心电气连接点；双击导线任意处自动放置四方向分接点（`TNode`）。
  * **中断点 (电位箭头)**：支持图纸电位引出，自动关联参考跨页标注。
  * **线号自动递增标注**：新建导线自动挂载独立线号（如 `A101`、`A102`），支持双击/属性面板实时重命名。

### 2. 交互与编辑体验
* **项目树「单击切换 / 双击打开」**：左侧项目结构树上，**单击**已打开的图纸节点即可切到对应 Tab（不重载、不新开）；**双击**节点打开该图纸（未打开则挂进 Tab 栏并载入）。
  单击/双击的判定在 VM 内用时间戳完成（`ExecuteTreePageClickAsync`）—— `Border` 不是 `Control`，没有 `MouseDoubleClick` 事件，无法直接挂双击触发器。
* **关闭 Tab 即存盘**：关闭正在编辑的图纸 Tab 前，先把画布最新图元导出回写该页（`FlushActiveCanvasToTabAsync`）并落盘。
  修复「项目只有一张图纸时，画完图关闭 Tab 再打开，图形丢失」—— 关 Tab 只把它移出 Tab 栏，页仍保留在项目里，重开按同一 Tab 实例还原。
* **纯左键直接框选 (Rubberband)**：全面适配 X6 3.x 内部事件总线，平移让渡给鼠标右键/中键，释放左键实现空白处任意拉框框选。
* **批量对齐与级联清理**：
  * 提供顶对齐、底对齐、左对齐、右对齐、水平居中、垂直居中 6 种工业级对齐算法；
  * 删除元件自动关联级联切断导线，不留悬空垃圾线。
* **高保真导出引擎**：
  * 支持导出为无损矢量 **SVG** 或带暗黑主题背景的高清 **PNG** 图片；
  * 底层基于内容包围盒（`getContentBBox`）与 `XMLSerializer` 原生 DOM 抽取，导出自动剥离辅助选择框。

### 3. 多元化元器件库扩展（三轨并行）
1. **CAD 图纸逆向导入**：支持用户导入 `.dwg` / `.dxf` 文件，通过仿射变换矩阵（`Affine2D`）递归展开图块（`INSERT`），自动提取边界、文字注记及 PIN 端子图层。
2. **可视化手动创建**：提供 `ManualComponentDialog`，支持设置元器件名称、宽/高、主题颜色、型号/技术参数字典以及四周引脚分布。
3. **JSON 规范化文件导入**：支持通过导入外部标准 `.json` 元件描述包秒级扩充工具箱。

#### 3.1 JSON 驱动：导入即自动更新元件库（推荐用法）

Ribbon 上有两个导入按钮，**导入后无需改任何代码**，符号库对话框、左侧工具箱、图纸类型强限定、2D 机柜布局映射会全部自动刷新。

| 按钮 | 命令 | 作用 | 落盘位置 |
| --- | --- | --- | --- |
| `json` | `ImportComponentJsonCommand` | 导入**元件定义**（单条对象或数组批量） | `Components/library.json` |
| `清单` | `ImportSymbolManifestCommand` | 导入**符号库清单**（种类页签 / 分类排序 / 名称分类覆盖 / 2D 物理映射 / 电缆候选） | `Components/library.manifest.json` |

**元件定义 JSON** 字段（`ImportedComponentDto`）：

```jsonc
{
  "id": "MyPump_3P",              // 可选，缺省自动生成；是"覆盖/更新"的唯一键
  "name": "自定义三相水泵",
  "category": "负载类",
  "width": 80, "height": 60,
  "color": "#3B82F6",
  "svgMarkup": "",                 // 留空 → 通用矩形渲染；填 SVG 字符串 → 走绝对坐标端口
  "kind": "schematic",             // ★ 所属符号库：schematic / graphic / system（也接受 电气/图形/系统）
  "panelDevice": "Graph_KM_Contactor", // ★ 2D 地柜布局映射到的物理器件
  "panelRail": 2,                  // ★ 1=上导轨(电源/保护) 2=中导轨(控制) 3=下导轨(端子/接地)
  "panelIsDevice": false,          // ★ 面板操作器件（按钮/指示灯/选择开关）单独排一行
  "panelStrip": false,             // ★ 端子类：合并成一根端子排
  "ports": [ { "id": "L1", "group": "top" } ],
  "attributes": { "MODEL": "CDL-3" }
}
```

**符号库清单 JSON** 字段（`SymbolLibraryManifest`）：

```jsonc
{
  "kindTabs":      [ { "kind": "schematic", "glyph": "⚡", "title": "电气符号" } ],
  "categoryOrder": [ "安装类", "电源类", "保护类" ],   // 左栏分类排序
  "symbols":       [ { "id": "Fan", "name": "风机", "category": "负载类", "kind": "schematic",
                       "panel": { "def": "Graph_KM_Contactor", "rail": 2 } } ],
  "panelDeviceMap":{ "Breaker_1P": { "def": "Graph_Breaker_1P", "rail": 1 } },
  "cablePresets":  [ "5*10mm² (AC380V主电源)" ]
}
```

**取值优先级（从高到低）** —— 保证「清单没写就退回内置默认」，老图纸/离线永不回归：

| 维度 | ① 清单（JSON） | ② 自定义元件库 | ③ 内置硬编码兜底 |
| --- | --- | --- | --- |
| 所属符号库种类 | `symbols[].kind` | `library.json` 的 `kind` | Id 前缀（`Sys_`→系统、`Graph_`/`Panel_`/`Physical_`→图形、其余→电气） |
| 名称 / 分类 | `symbols[].name/category` | `library.json` | 前端 `NAME_MAP` / `GRAPH_NAME_MAP` |
| 2D 物理映射 | `panelDeviceMap` / `symbols[].panel` | 元件的 `panelDevice` | 前端 `PANEL_DEVICE_MAP` |
| 类型页签 / 分类排序 | `kindTabs` / `categoryOrder` | — | 前端 `KIND_TABS` / `CATEGORY_ORDER` |
| 电缆候选规格 | `cablePresets` | — | `CABLE_PRESET_FALLBACK` |

**实现要点（改这块前务必先看）**

* 清单真源在宿主 C#：`ElectricalCatalog.LoadManifest()/SaveManifest()/MergeManifest()`；
  首次运行自动生成 `Components/library.manifest.json`（`EnsureManifestSeeded()`），可手工编辑。
* 前端只有一处清单状态：`1.graph.js` 的 `window.SYMBOL_LIBRARY_STATE` + `window.applySymbolManifest()`；
  消费端一律走 `window.__symbolKindOf()` 与 `window.getPanelDeviceMapping()`，**禁止**再直接读硬编码表。
* 导入一条元件定义时，若它声明了 `kind` / `panel*`，会自动并入清单（`UpsertManifestForTemplate`）。
* 可导入的示例文件：`src/ElectricalModule/tools/samples/symbol-library.sample.json`、
  `component-batch.sample.json`。
* 回归：`verify-symbollib-contract.js`（静态契约）+ `symbollib-probe.html`（真实浏览器 41 项断言）。

---

## 三、 AI 工业智能中枢 (AI Capabilities)

系统彻底摒弃了“把 AI 当成对话框”的初级用法，将大模型深度嵌入到电气设计的工程生产力环节：

### 1. AI 智能创建元器件 (`AiCreateComponentDialog`)
* 用户仅需输入一段简短描述（如：“*欧姆龙 E5CC 智能温控器，AC 220V 供电，带热电偶输入、一路加热输出与报警输出*”）；
* 大模型自动按照工业规范推导：
  * 自动计算端子防重叠尺寸（`width` / `height`）；
  * 自动提取具体订货号与电气属性（`型号`, `输入电压`, `继电器规格`）；
  * 严格按照“上进、下出、左控、右报”的工程惯例自动排布引脚端子，一键加入工程元件库。

### 2. 自然语言驱动拓扑生成 (`AiGeneratePromptDialog`)
* 内置《三相电机启保停》、《正反转互锁》、《PLC 与中间继电器控制》等典型工业模版；
* **动态 Prompt 注入**：运行时将当前项目特有的 CAD 元件与自定义元件的端子表动态合并进指令；
* 大模型**仅生成无坐标的抽象逻辑连接拓扑**，彻底解决 AI 难以把握视觉像素坐标的痛点；由前端通过 **Dagre 有向图分层算法** 自动计算最优排版走线并打上接线线号。

### 3. 多维度标准智能审图 (`AiAuditConfigDialog`)
* **双模态检查链路**：
  * **第一阶段（本地硬规则）**：毫秒级扫描全图悬空未接线端口（Dangling Ports）；
  * **第二阶段（AI 深度逻辑）**：将电气语义层 JSON 喂给审图 Agent，结合用户勾选的 **GB/T 4728、IEC 60204-1** 标准及用户自定义规则（如“必须具备双重互锁”）进行推理。
* **精准高亮定位**：审查报告不仅输出具体的报错原因，还通过 `targetId` 联动在前端画布上闪烁红色呼吸灯高亮框。

---

## 四、 核心落地特色功能 (Implemented Features)

### 1. ⚡ 电气容量校核与线径安全验算
* **业务痛点**：传统绘图中，电机功率与断路器、接触器、导线截面积容易脱节，选型偏小导致跳闸发热，选型偏大导致造价浪费。
* **技术实现**：
  * 自动提取图纸上所有三相电动机（`Motor`）的标称功率（kW）；
  * 依据工业电工经验公式：$$I_e \approx P(\text{kW}) \times 1.95$$ 计算精确工作电流；
  * 自动推算电动机保护型断路器整定值（$1.2 \sim 1.5 I_e$）与接触器额定容量（$1.25 I_e$）；
  * 匹配国标 GB/T 安全载流量，自动给出各电机的**推荐铜芯导线安全线径**（如 `BVR 2.5 mm²`, `BVR 4.0 mm²`）。

### 2. 📋 采购级规范化 BOM 清单自动汇总
* **业务痛点**：人工统计图纸元器件不仅耗时耗力，而且容易遗漏辅助触点、规格混淆。
* **技术实现**：
  * 一键过滤掉无采购属性的注释框与辅助节点；
  * 根据【元器件分类】、【品牌/型号】、【核心规格参数】自动聚类汇总，去重合并数量，并按采购标准附带位号清单（例如：`KM1;KM2 | 数量: 2 | CJX2-1810 | AC220V`）；
  * 导出为带 UTF-8 BOM 头的标准 CSV 文件，适配 Excel 零乱码直接打开。

### 3. 💻 原理图接线拓扑 → PLC 初版程序 (IEC 61131-3) 一键衍生
* **业务痛点**：电气工程师画完 CAD 后，自控工程师仍需手动对着接线图在 PLC 软件里敲一遍 I/O 变量表和初版启保停代码。
* **技术实现**：
  * 自动扫描连接在 PLC 上的物理端子（`DI0`~`DI7` 与 `DQ0`~`DQ5`）；
  * 反查连线对端的外设，识别急停信号、热继保护触点、启停按钮和接触器执行机构；
  * 一键生成符合国际标准 IEC 61131-3 的 **结构化文本 (ST) / 西门子 SCL 代码** 文件，包含全局符号映射表（`VAR_GLOBAL`）与联锁急停控制主程序，可直接拖入 TIA Portal 或 Codesys 编译。

### 4. 📄 工程表格表单（EPLAN `*.f26`）随新建页自动落图
* **业务痛点**：EPLAN 工程里封面、目录、电缆/端子/部件报表都是「表单」，传统做法要手动从模板库拖进去，页面与表单容易错配。
* **技术实现**：
  * 左侧项目树右键 →「📄 新建 (N)」→ 页属性对话框的**「表格名称」下拉**，直接选用 9 张内置表单；
  * 选中并确定后，新页画布会**自动套用该表单**（A3 横向 1050 × 740，锁定不可拖动）；
  * 已有页打开「页属性」改表单也会即时重落（仅限当前正在编辑的页）。

| 下拉显示 | 表单编号 | 文件 | 符号定义 |
| --- | --- | --- | --- |
| 封面 | `F26_001` | `F26_001.f26` | `SYMBOL_DEFS.Table_Cover` |
| 材料规格 | `F26_006` | `F26_006.f26` | `SYMBOL_DEFS.Table_MaterialSpec` |
| 图纸目录 | `F06_001` | `F06_001.f26` | `SYMBOL_DEFS.Table_DrawingDirectory` |
| 结构标识符总览 | `F24_001` | `F24_001.f26` | `SYMBOL_DEFS.Table_StructureOverview` |
| 部件汇总表 | `F02_001` | `F02_001.f26` | `SYMBOL_DEFS.Table_PartSummary` |
| 电缆总览 | `F10_003` | `F10_003.f26` | `SYMBOL_DEFS.Table_CableOverview` |
| 电缆图表 | `F09_002` | `F09_002.f26` | `SYMBOL_DEFS.Table_CableDiagram` |
| 端子排总览 | `F14_001` | `F14_001.f26` | `SYMBOL_DEFS.Table_TerminalStripOverview` |
| 端子图表 | `F13_001` | `F13_001.f26` | `SYMBOL_DEFS.Table_TerminalDiagram` |

* **三处真源（必须一一对应，禁止手抄清单）**：
  1. 前端注册表 `js/1.graph.js` → `window.ELECTRICAL_TABLE_FORMS`（唯一真源）
  2. 符号定义 `js/15.table.js` → `SYMBOL_DEFS.Table_*`
  3. C# 目录表 `ElectricalCatalog.TableForms`（下拉数据源）
* **落图入口**：前端 `window.insertTableForm(SymbolType | 编号 | 文件名 | 中文名)`；宿主 `ElectricalDesignViewModel.ApplyTableFormToActiveTabAsync`。
* **回归**：`node tools/verify-tableforms-contract.js`（92 项静态契约 + 沙箱求值）；
  真实浏览器出图体检 `node tools/shot-tableform.mjs`（37 项：markup 全渲染 / 文字不越界 / 不压字，产物 `tools/shots/tableform-all.png`）。

### 5. 📦 内置演示项目「演示项目（内置）」—— 开箱即见的一站式功能样张

* **业务价值**：把全部功能（安装板布局 / 系统图 / 电气图 / 封面 / 图纸集合 / 电缆 / 端子 / PLC）
  和全部图元族（原理图符号 / 系统图符号 / 2D 布局符号 / 工程表格表单）落进**一个真实工程**里，
  用户打开工作台第一眼就能看到标准范例，产品也能靠它做端到端功能巡检。
* **三条行为契约（已由契约套件守住）**：

| 需求 | 实现 | 判据 |
| --- | --- | --- |
| **内置** | 随程序发布，以嵌入资源进 `ElectricalModule.dll`；启动时 `DemoProjectService.EnsureSeeded()` 播种到工作区**最前** | 老工作区也会被补种 |
| **无法删除** | 「关闭」走内置项目专属分支：置 `IsClosed = true` 归档（+ 落一份独立快照），**绝不 `WorkspaceProjects.Remove`**；树上显示灰色 `📦 …（已关闭 · 内置不可删除）` 节点，右键「重新打开」即恢复 | `IsBuiltIn = true` 是唯一判据；`Remove` 只出现在普通分支（契约断言：内置分支切片内不得出现 `WorkspaceProjects.Remove`） |
| **可以修改 / 可以关闭** | 就是普通项目：改名、增删页、画图都照常落盘；关闭时额外在 `<exe>/ElectricalProjects/<项目名>.elecproj` 落一份独立快照 | 工作区文件被清空/损坏时，`TryLoadArchivedCopy()` 按**内容里的 `IsBuiltIn`**（不是文件名）找回最近一份，保住用户改动 |
| **保持最新** | 内置模板更新后，`DemoProjectService` 按**内容指纹**（`ComputeContentHash` / `BuiltInTemplateHash`）把**用户没动过**的工作区副本自动刷新成最新模板（旧文件先进 `_backup_templateupgrade_*`）；改过的副本原样保留；无指纹的旧数据（2026-10-19 前播种）指路 `tools/reset-demo-workspace.sh` | 修复「工作区副本遮蔽新模板 → 重跑生成器 + 重新构建后应用仍显示旧演示」（实测 10-18 修复Commit 后依然复现） |

* **16 页内容蓝图**（`=GP/SYS` × 位置 `GPDB/ACB/ZYB` × 10 种文档类型）：

| # | 类型 | 页路径 | 内容 |
| --- | --- | --- | --- |
| 1–6 | 表单 | `=GP+GPDB&Cover/1` … `&Cables/6` | 封面 / 图纸目录 / 部件汇总表 / 材料规格表 / 电缆总览 / 电缆图表 |
| 7 | 电气图 | `=GP+GPDB&EFS1/1` | 380V 主回路与 24V 控制回路（11 图元 / 15 导线） |
| 8 | 电气图 | `=GP+ACB&EFS1/1` | 24V 控制电源与报警回路（7 / 7） |
| 9 | **安装板布局** | `=GP+GPDB&Plate/2` | 公用电源配电箱：底板 / 导轨 / 线槽 / 断路器 / 端子 |
| 10 | **系统图** | `=SYS+ZYB&Topology/1` | 分析小屋系统电缆连接图（气体探测器 / 风机 / 加热器） |
| 11 | 电气图 | `=SYS+ACB&EFA1/1` | PLC 硬件总览（CPU + 分布式 IO + 模拟量模块） |
| 12 | 电气图 | `=SYS+ACB&EFS1/2` | PLC 数字量输入接线图（8 / 7） |
| 13 | **安装板布局** | `=SYS+ACB&Plate/3` | 报警控制箱布置（19 图元） |
| 14–16 | 表单 | `&Terminals/4`、`&Terminals/5`、`&Structure/2` | 端子排总览 / 端子图表 / 结构标识符总览 |

  * 合计 **87 个图元 / 40 条导线 / 56 种符号**，四族图元全覆盖；7 张绘图页均插入 A3 标准图框。
  * 三张开关电源页（7 / 8 / 12）都用**中断点 `InterruptionPoint`** 画出 L1 / N 进线电位 ——
    不画的话开关电源就是"悬空"的。★ 中断点的跨页参考文字必须清空
    （`attrs.ref.text = ""`，与产品自己的 `createInterruptionNodeAt` 一致），否则 def 默认的 `/05.1` 会凭空出现。
  * **封面字段是填过的**（`formAttrs`）：表单字段文字就是 `attrs.<selector>.text`（见 `15.table.js` 的 `kvA/kvB/kvC`），
    构建器写完直接用产品 API `setAttrByPath` 落进符号。不填的话封面上会显示模板占位串 `hzsh_fxxw`。
    这同时是 `loadDiagram`「按 selector 合并 attrs」修复的**活体验证**：覆盖值必须挺过"导出 → 重载"。
* **产物怎么来的**：`node tools/build-demo-project.mjs` 用 **headless Chrome + CDP 打开真实 `index.html`**，
  逐页调产品的真实入口（`insertStandardA3Border` / `insertTableForm` / `manhattanWireRouter` /
  `formatSpecSummary`）造图，再 `exportDiagramSync()` 导出 ——
  与手工绘图产物**逐字节同源**，不是手写 JSON。
  * `--diag` 只体检蓝图；`--preview` 逐页真渲染 + 断言（越界 / 压标题栏 / 孤儿边）+ 出图到 `tools/shots/demo-*.png`。
  * **改演示内容请重跑该脚本，不要手改 `.elecproj`。**
* **回归**：
  * `node tools/verify-demo-project.js`（74 项：结构契约 + **跨源交叉校验**（每个 `symbolType` 必须真实存在于前端
    `SYMBOL_DEFS`，每张表单必须与 `window.ELECTRICAL_TABLE_FORMS` 逐字段一致）+ C# 侧契约 + 能力覆盖清单）；
  * C# 侧另有临时验收：用与 `ProjectWorkspaceService` **完全相同的 `JsonSerializerOptions`** 反序列化，
    并 `Assembly.LoadFrom` 打开 `ElectricalModule.dll` 做**嵌入资源 md5 逐字节比对**（防 `LogicalName` 写错导致静默不播种）。
* **git 管理与保持最新**（2026-10-19 用户需求）：
  * 演示产物（`Resources/DemoProject*.elecproj` + `*.pages.json`）**随仓库 git 管理**（origin: `gitee.com/loop1905/TestStudio`），
    打进 `ElectricalModule.dll` 嵌入资源的就是 HEAD 里的这一份 —— 演示数据与代码同仓、同版本；
  * 重跑生成器后必须 `git add src/ElectricalModule/Resources && git commit`：未提交 = 别人 pull 下去 / 重新构建后仍是旧演示；
  * 守卫：`node tools/verify-demo-in-sync.mjs [--workspace]` —— 核对演示产物无未提交改动、磁盘文件 == HEAD blob；
    `--workspace` 追加体检 `<exe>/ElectricalProjects` 里的工作区副本是否被旧模板遮蔽（无指纹旧数据提示 reset 脚本）；
  * 运行时自动刷新：`EnsureSeeded` 对**自播种后未被用户改动**的副本直接换成最新模板并落盘
    （判据 = 播种时记入 `.elecproj` 的 `BuiltInTemplateHash` 内容指纹，对应用侧附加字段 / 易变字段免疫），
    改过的副本（画图 / 改名 / 增删页）原样保留 ——「可以修改」契约不让位；
  * 极端兜底：`bash tools/reset-demo-workspace.sh`（应用关闭时执行）把持久化文件挪进 `_backup_<时间戳>/`，
    下次启动从最新内嵌模板重新播种。

---

## 五、 项目目录结构索引

```
ElectricalStudio/
├── Core/
│   └── Models/                       # 核心业务数据实体 (ComponentTemplate, SelectedComponentInfo 等)
├── ElectricalModule/
│   ├── Services/
│   │   ├── DxfToSvgConverter.cs      # DXF/DWG 几何实体提取与 SVG 矢量转化引擎
│   │   ├── ElectricalCalculationService.cs # 容量校核、BOM 汇总与 PLC ST 代码生成引擎
│   │   ├── OpenCadStudioClient.cs    # 隔离式 OpenCADStudio 进程驱动与 REST 客户端
│   │   ├── ProjectWorkspaceService.cs # 工作区/单项目持久化（JsonOptions 唯一真源 + 反序列化口）
│   │   ├── DemoProjectService.cs     # ★ 内置演示项目的播种与保活（不可删除 / 可修改 / 可关闭）
│   │   └── PromptBuilder.cs          # 动态上下文 Prompt 组装与元器件元数据拼装
│   ├── ViewModels/
│   │   ├── ElectricalDesignViewModel.cs      # 主界面交互中枢与 WebView2 事件分发
│   │   ├── AiCreateComponentDialogViewModel.cs # AI 元器件生成弹窗逻辑
│   │   ├── AiGeneratePromptDialogViewModel.cs# AI 原理图拓扑生成弹窗逻辑
│   │   ├── AiAuditConfigDialogViewModel.cs   # AI 审图配置与规则矩阵弹窗逻辑
│   │   └── ManualComponentDialogViewModel.cs # 手动元器件录入与属性回显逻辑
│   ├── Views/
│   │   ├── ElectricalDesignView.xaml         # 核心设计器主界面
│   │   ├── AiCreateComponentDialog.xaml      # AI 元器件创建视图
│   │   ├── AiGeneratePromptDialog.xaml       # AI 原理图生成视图
│   │   └── AiAuditConfigDialog.xaml          # AI 审图规则配置视图
│   └── Resources/
│       ├── DemoProject.elecproj      # ★ 内置演示项目模板（16 页，嵌入资源，由 build-demo-project.mjs 生成）
│       ├── DemoProject.pages.json    # 页清单 + md5（构建器产物校验用）
│       └── Prompts/
│           ├── generation.md                 # 拓扑生成系统级提示词规范
│           └── postrule.md                   # 深度电气审查系统级提示词规范
├── tools/                            # 离线契约套件 + 出图/构建脚本（verify-all.sh 为总入口）
│   ├── verify-all.sh                 # 12 套契约总入口
│   ├── verify-demo-project.js        # ★ 内置演示项目契约（70 项）
│   └── build-demo-project.mjs        # ★ 真实前端（headless Chrome）逐页生成演示项目
└── wwwroot/
    └── Electrical/
        ├── index.html                        # 电气画布主骨架与 X6 逻辑总线
        ├── x6.min.js                         # AntV X6 3.x 核心引擎
        └── dagre.min.js                      # 正交分层自动排版布局引擎
```

---

## 六、 未来规划与进阶路线 (Roadmap)

1. **局部电路 Copilot（增量设计模式）**：
   * 支持框选已有局部元器件，右键触发“*基于选中元件补全自锁控制回路*”或“*追加星三角降压启动支路*”，在不重排已有图面的前提下进行增量拼图。
2. **CAD 散线旧图纸智能反编译**：
   * 利用视觉大模型（Multimodal LLM）与几何空间聚类，将历史工程中扫描版/无语义的 DWG 散线图纸，自动识别为具备电气端子与网络表（Netlist）的智能原理图。
3. **三维控制柜布线预演 (3D Cabinet Routing)**：
   * 结合接线表与线径数据，联动 3D 引擎估算导线长度、线槽容积率及端子排压接负荷。

   ┌─────────────────────────────────────────────────────────────────────────────┐
│                    WPF 原理图主程序 (ElectricalStudio)                      │
│                                                                             │
│   [原理图 I/O 映射字典] ──(双向同步)── [PLC 通信中枢 PlcCommunicationEngine]  │
└──────────────┬──────────────────────────────────────────┬───────────────────┘
               │ 1. 变量驱动图元变色/动画                 │ 2. 工业总线读写
               ▼                                          ▼
   ┌───────────────────────┐                  ┌────────────────────────┐
   │ WebView2 电气画布     │                  │ 现场真实 PLC 控制器    │
   │  · 接触器吸合动画     │                  │  · Siemens S7 (S7Comm) │
   │  · 导线带电高亮变色   │                  │  · Modbus TCP/RTU      │
   │  · 点击图元强制置位   │                  │  · OPC UA / EthernetIP │
   └───────────────────────┘                  └────────────────────────┘


   ---

## 🚀 核心特色功能：真实 PLC 工业互联与在线虚拟调试 (Hardware-in-the-Loop)

本平台彻底打破了“电气原理图画完即归档、沦为死图纸”的传统局限，创新性地将**电气 CAD 与真实工业控制器（PLC）进行双向协议打通**，使图纸直接进化为 **实时数字孪生监控界面** 与 **虚拟调试中枢**。

### 1. 工业级协议栈支持
系统内置轻量化原生工业通信驱动，支持以下主流工业总线协议，无需额外安装繁琐的第三方 OPC 服务器：
* **Siemens S7Comm 专有协议**：原生适配西门子 S7-200 Smart、S7-1200、S7-1500，直连 TCP 102 端口，读写 I/Q/M/DB 块毫秒级响应。
* **Modbus TCP / RTU**：适配汇川 (Inovance)、信捷 (XINJE)、欧姆龙 (OMRON)、施耐德及各类工业远程 I/O 模块。
* **OPC UA (跨平台工业 4.0 标准)**：支持面向复杂自动化产线的大规模变量订阅与加密传输。

### 2. 原理图拓扑 ↔ PLC 变量地址自动对齐
* **免手动配置**：利用前面生成的《PLC 结构化文本》，系统自动将图纸中的元器件端子与 PLC I/O 表建立映射字典：
  * 例如：图纸中的急停按钮 `SB1` 自动关联 `%I0.0`；接触器 `KM1` 自动关联 `%Q0.0`；热过载继电器 `FR1` 触点关联 `%I0.1`。

### 3. 在线数字孪生动态监控 (Live Diagram Monitoring)
* **带电闭合物理仿真**：
  * 当现场 PLC 控制器输出 `Q0.0 = TRUE` 时，原理图中的交流接触器 `KM1` **动触点瞬间在画布上拉直闭合**，主回路导线同步点亮荧光绿色光效（`#22C55E` 带电发光）；
  * 当现场电机启动、PLC 模拟量模块检测到电流时，图纸上的电动机图标开始实时旋转；
  * 当现场发生过载跳闸（`FR1` 断开），图纸上的热继电器立即触发**红色高频闪烁警报**，直观定位故障点。

### 4. 软件在环虚拟调试与信号强制 (Virtual Commissioning & Force)
* **无设备联调测试**：
  * 在电柜尚未接线、现场工期紧张时，工程师可直接在图纸上**鼠标点击按钮或传感器图元**；
  * 系统通过工业协议直接对真实 PLC 对应输入位执行**物理强制置位（Force / Toggle）**，在办公室即可提前验证 PLC 逻辑程序的正确性，缩短 50% 以上的现场调试周期。

---